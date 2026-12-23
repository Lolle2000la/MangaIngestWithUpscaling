/* avifgpu_kernels.cu — the CUDA kernels of the libavifgpu wrapper.
 *
 * Parity contract (all verified bit-exact against the CPU path, see
 * native/av1gpu/test):
 *  - decode: OnnxTiler.CreateFloat16ToByteLut (fp16) / FloatToByte (fp32),
 *    OnnxTiler.cs:583-608 and :3033-3039.
 *  - blend: TileBlender.AddTile / GetBlendWeights / HalfSinBlend,
 *    OnnxTiler.cs:59-303.
 *  - RGB->YUV + padding: av1gpu v0.14.0 encoder/src/imageio.cpp gp_decode_cpu
 *    8-bit path (double coefficients, lrint round-to-nearest-even, 4:2:0
 *    averaging of the ROUNDED 8-bit chroma samples, edge replication).
 *
 * Floating-point rules: every operation that the CPU reference performs as a
 * separate IEEE-754 step is an explicit rounding intrinsic here (__fmul_rn,
 * __fadd_rn, __dsub_rn, ...) so nvcc can never contract it into an FMA, and
 * this file is compiled WITHOUT -use_fast_math.  Float->int conversions use
 * __float2int_rz (truncate toward zero, as C#'s (int) / C++'s (int) do).
 */
#include "avifgpu_internal.h"

#include <cuda_fp16.h>

#include <algorithm>
#include <cstring>

namespace {

// Round to nearest, ties to even — x86 lrint() under FE_TONEAREST, as
// imageio.cpp's cl() uses.  |v| <= ~400 here, so floor(v) and v - floor(v)
// (the exact fraction, <= 2^-43 granularity) are exact in double.
__device__ __forceinline__ long long lrint_even(double v) {
    const double fl = floor(v);
    const double d = v - fl; // exact
    if (d < 0.5)
        return (long long)fl;
    if (d > 0.5)
        return (long long)fl + 1;
    const long long i = (long long)fl; // tie: the even neighbour
    return (i & 1LL) ? i + 1 : i;
}

// imageio.cpp cl(): v < 0 -> 0, v > 255 -> 255, else (int)lrint(v).
__device__ __forceinline__ uint8_t clamp_lrint(double v) {
    if (v < 0.0)
        return 0;
    if (v > 255.0)
        return 255;
    const long long r = lrint_even(v);
    return (uint8_t)(int)r;
}

// The three imageio.cpp 8-bit conversions, as double expressions in the
// source's exact operand order, with non-contracted multiplications/additions.
__device__ __forceinline__ double y_of(double r, double g, double b) {
    return __dadd_rn(__dadd_rn(__dmul_rn(0.299, r), __dmul_rn(0.587, g)), __dmul_rn(0.114, b));
}
__device__ __forceinline__ double cb_of(double r, double g, double b) {
    const double t1 = __dmul_rn(-0.168735892, r);
    const double t2 = __dmul_rn(0.331264108, g);
    const double t3 = __dsub_rn(t1, t2);
    const double t4 = __dmul_rn(0.5, b);
    return __dadd_rn(__dadd_rn(t3, t4), 128.0);
}
__device__ __forceinline__ double cr_of(double r, double g, double b) {
    const double t1 = __dmul_rn(0.5, r);
    const double t2 = __dmul_rn(0.418687589, g);
    const double t3 = __dsub_rn(t1, t2);
    const double t4 = __dmul_rn(0.081312411, b);
    return __dadd_rn(__dsub_rn(t3, t4), 128.0);
}

// CreateFloat16ToByteLut's finite branch, computed inline: val = (float)h *
// 255.0f; val <= 0 -> 0; val >= 255 -> 255; else (byte)(val + 0.5f).  (The
// non-finite half branches are unreachable: the scan kernel rejects the whole
// tensor first, exactly as ContainsNonFinite does before the LUT is consulted.)
__device__ __forceinline__ uint8_t half_to_byte(unsigned short bits) {
    __half h;
    memcpy(&h, &bits, sizeof h);
    const float v = __half2float(h); // exact (IEEE half -> float)
    const float scaled = __fmul_rn(v, 255.0f);
    if (scaled <= 0.0f)
        return 0;
    if (scaled >= 255.0f)
        return 255;
    return (uint8_t)__float2int_rz(__fadd_rn(scaled, 0.5f));
}

// FloatToByte: scaled = value * 255.0f; <= 0 -> 0; >= 255 -> 255; else
// (byte)(scaled + 0.5f).  Unreachable for non-finite inputs (scan first).
__device__ __forceinline__ uint8_t float_to_byte(float value) {
    const float scaled = __fmul_rn(value, 255.0f);
    if (scaled <= 0.0f)
        return 0;
    if (scaled >= 255.0f)
        return 255;
    return (uint8_t)__float2int_rz(__fadd_rn(scaled, 0.5f));
}

// TileBlender blend step, per channel: val = dst*invB + src*b; out =
// clamp((int)(val + 0.5f), 0, 255).  invB = 1.0f - b computed once per weight
// (C#: `float invB = 1.0f - b;`).
__device__ __forceinline__ uint8_t blend_byte(uint8_t dst, uint8_t src, float b, float invB) {
    const float val = __fadd_rn(__fmul_rn((float)dst, invB), __fmul_rn((float)src, b));
    const int iv = __float2int_rz(__fadd_rn(val, 0.5f));
    return (uint8_t)(iv < 0 ? 0 : iv > 255 ? 255 : iv);
}

__global__ void scan_f16_k(const unsigned short *__restrict__ t, size_t n, int *__restrict__ flag) {
    const size_t stride = (size_t)gridDim.x * blockDim.x;
    for (size_t i = (size_t)blockIdx.x * blockDim.x + threadIdx.x; i < n; i += stride) {
        const unsigned short bits = t[i];
        if ((bits & 0x7C00u) == 0x7C00u) // IsNonFiniteHalf: NaN or Infinity
            atomicOr(flag, 1);
    }
}

__global__ void scan_f32_k(const float *__restrict__ t, size_t n, int *__restrict__ flag) {
    const size_t stride = (size_t)gridDim.x * blockDim.x;
    for (size_t i = (size_t)blockIdx.x * blockDim.x + threadIdx.x; i < n; i += stride) {
        const unsigned int bits = __float_as_uint(t[i]);
        if ((bits & 0x7F800000u) == 0x7F800000u) // float.IsNaN || float.IsInfinity
            atomicOr(flag, 1);
    }
}

__global__ void decode_tile_k(const void *__restrict__ tensor, int dtype, size_t plane_size,
                              int tensor_w, int tile_w, int tile_h, uint8_t *__restrict__ rgb) {
    const int x = blockIdx.x * blockDim.x + threadIdx.x;
    const int y = blockIdx.y * blockDim.y + threadIdx.y;
    if (x >= tile_w || y >= tile_h)
        return;
    const long long pidx = (long long)y * tensor_w + x; // row-major within a plane
    const uint8_t *base = (const uint8_t *)tensor;
    uint8_t r, g, b;
    if (dtype == 1) {
        const unsigned short *pl = (const unsigned short *)base;
        r = half_to_byte(pl[pidx]);
        g = half_to_byte(pl[plane_size + pidx]);
        b = half_to_byte(pl[2 * plane_size + pidx]);
    } else {
        const float *pl = (const float *)base;
        r = float_to_byte(pl[pidx]);
        g = float_to_byte(pl[plane_size + pidx]);
        b = float_to_byte(pl[2 * plane_size + pidx]);
    }
    uint8_t *out = rgb + ((size_t)y * tile_w + x) * 3;
    out[0] = r;
    out[1] = g;
    out[2] = b;
}

__global__ void hblend_k(uint8_t *__restrict__ row, size_t row_pitch, const uint8_t *__restrict__ tile,
                         size_t tile_pitch, const float *__restrict__ w, int blend_size, int rows,
                         int dst_x, int src_x) {
    const int x = blockIdx.x * blockDim.x + threadIdx.x;
    const int y = blockIdx.y * blockDim.y + threadIdx.y;
    if (x >= blend_size || y >= rows)
        return;
    const float b = w[x];
    const float invB = __fsub_rn(1.0f, b);
    uint8_t *d = row + (size_t)y * row_pitch + (size_t)(dst_x + x) * 3;
    const uint8_t *s = tile + (size_t)y * tile_pitch + (size_t)(src_x + x) * 3;
    d[0] = blend_byte(d[0], s[0], b, invB);
    d[1] = blend_byte(d[1], s[1], b, invB);
    d[2] = blend_byte(d[2], s[2], b, invB);
}

__global__ void vblend_k(uint8_t *__restrict__ page, size_t page_pitch, const uint8_t *__restrict__ rowsrc,
                         size_t row_pitch, const float *__restrict__ w, int blend_size, int row_bytes,
                         int dst_y, int src_y) {
    const int x = blockIdx.x * blockDim.x + threadIdx.x;
    const int y = blockIdx.y * blockDim.y + threadIdx.y;
    if (x >= row_bytes || y >= blend_size)
        return;
    const float b = w[y]; // vertical: the weight is indexed by the row
    const float invB = __fsub_rn(1.0f, b);
    uint8_t *d = page + (size_t)(dst_y + y) * page_pitch + x;
    const uint8_t *s = rowsrc + (size_t)(src_y + y) * row_pitch + x;
    *d = blend_byte(*d, *s, b, invB);
}

__global__ void y_plane_k(const uint8_t *__restrict__ rgb, int w, int h, uint8_t *__restrict__ y_plane,
                          int aw, int ah) {
    const int x = blockIdx.x * blockDim.x + threadIdx.x;
    const int y = blockIdx.y * blockDim.y + threadIdx.y;
    if (x >= aw || y >= ah)
        return;
    const int sx = min(x, w - 1), sy = min(y, h - 1); // edge replication
    const uint8_t *p = rgb + ((size_t)sy * w + sx) * 3;
    y_plane[(size_t)y * aw + x] = clamp_lrint(y_of(p[0], p[1], p[2]));
}

__global__ void chroma444_k(const uint8_t *__restrict__ rgb, int w, int h, uint8_t *__restrict__ cb,
                            uint8_t *__restrict__ cr, int aw, int ah) {
    const int x = blockIdx.x * blockDim.x + threadIdx.x;
    const int y = blockIdx.y * blockDim.y + threadIdx.y;
    if (x >= aw || y >= ah)
        return;
    const int sx = min(x, w - 1), sy = min(y, h - 1);
    const uint8_t *p = rgb + ((size_t)sy * w + sx) * 3;
    cb[(size_t)y * aw + x] = clamp_lrint(cb_of(p[0], p[1], p[2]));
    cr[(size_t)y * aw + x] = clamp_lrint(cr_of(p[0], p[1], p[2]));
}

__global__ void chroma420_k(const uint8_t *__restrict__ rgb, int w, int h, int cw, int ch,
                            uint8_t *__restrict__ cb, uint8_t *__restrict__ cr, int caw, int cah) {
    const int x = blockIdx.x * blockDim.x + threadIdx.x;
    const int y = blockIdx.y * blockDim.y + threadIdx.y;
    if (x >= caw || y >= cah)
        return;
    const int sx = min(x, cw - 1), sy = min(y, ch - 1); // edge replication of the chroma samples
    int sb = 0, sr = 0;
    for (int dy = 0; dy < 2; dy++)
        for (int dx = 0; dx < 2; dx++) {
            const int px = min(2 * sx + dx, w - 1), py = min(2 * sy + dy, h - 1);
            const uint8_t *p = rgb + ((size_t)py * w + px) * 3;
            // imageio sums the ROUNDED 8-bit Cb/Cr of the 2x2 block, then
            // (sum + 2) >> 2.
            sb += (int)clamp_lrint(cb_of(p[0], p[1], p[2]));
            sr += (int)clamp_lrint(cr_of(p[0], p[1], p[2]));
        }
    cb[(size_t)y * caw + x] = (uint8_t)((sb + 2) >> 2);
    cr[(size_t)y * caw + x] = (uint8_t)((sr + 2) >> 2);
}

__global__ void probe_k(int *out) {
    if (out)
        *out = 1;
}

// 2D (32, 8) tiling: grid.x <= 65536/32, grid.y <= 65536/8 for any legal side.
inline dim3 grid2(int w, int h) { return dim3((w + 31) / 32, (h + 7) / 8); }
const dim3 BLOCK2 = dim3(32, 8);

cudaError_t post() { return cudaGetLastError(); }

} // namespace

extern "C" {

// The grid is capped at 65535 blocks either way (the kernels grid-stride),
// but the intermediate count is computed in size_t: a tensor large enough
// for (n + 255) / 256 to leave the int range would make the cast
// implementation-defined.  Identical block counts for every allocatable n.
cudaError_t av1g_scan_nonfinite_f16(const void *tensor, size_t n, int *flag, cudaStream_t st) {
    if (n == 0)
        return cudaSuccess;
    const int blocks = (int)std::min((n + 255) / 256, (size_t)65535);
    scan_f16_k<<<blocks, 256, 0, st>>>((const unsigned short *)tensor, n, flag);
    return post();
}

cudaError_t av1g_scan_nonfinite_f32(const void *tensor, size_t n, int *flag, cudaStream_t st) {
    if (n == 0)
        return cudaSuccess;
    const int blocks = (int)std::min((n + 255) / 256, (size_t)65535);
    scan_f32_k<<<blocks, 256, 0, st>>>((const float *)tensor, n, flag);
    return post();
}

cudaError_t av1g_decode_tile(const void *tensor, int dtype, size_t plane_size, int tensor_w, int tensor_h,
                             int tile_w, int tile_h, uint8_t *rgb, cudaStream_t st) {
    (void)tensor_h;
    decode_tile_k<<<grid2(tile_w, tile_h), BLOCK2, 0, st>>>(tensor, dtype, plane_size, tensor_w, tile_w,
                                                            tile_h, rgb);
    return post();
}

cudaError_t av1g_hblend(uint8_t *row_buffer, size_t row_pitch, const uint8_t *tile_buffer, size_t tile_pitch,
                        const float *weights, int blend_size, int rows, int dst_x, int src_x,
                        cudaStream_t st) {
    if (blend_size <= 0 || rows <= 0)
        return cudaSuccess;
    hblend_k<<<grid2(blend_size, rows), BLOCK2, 0, st>>>(row_buffer, row_pitch, tile_buffer, tile_pitch,
                                                         weights, blend_size, rows, dst_x, src_x);
    return post();
}

cudaError_t av1g_vblend(uint8_t *page_buffer, size_t page_pitch, const uint8_t *row_buffer, size_t row_pitch,
                        const float *weights, int blend_size, int row_bytes, int dst_y, int src_y,
                        cudaStream_t st) {
    if (blend_size <= 0 || row_bytes <= 0)
        return cudaSuccess;
    vblend_k<<<grid2(row_bytes, blend_size), BLOCK2, 0, st>>>(page_buffer, page_pitch, row_buffer,
                                                             row_pitch, weights, blend_size, row_bytes,
                                                             dst_y, src_y);
    return post();
}

cudaError_t av1g_y_plane(const uint8_t *rgb, int w, int h, uint8_t *y_plane, int aw, int ah,
                         cudaStream_t st) {
    y_plane_k<<<grid2(aw, ah), BLOCK2, 0, st>>>(rgb, w, h, y_plane, aw, ah);
    return post();
}

cudaError_t av1g_chroma444(const uint8_t *rgb, int w, int h, uint8_t *cb, uint8_t *cr, int aw, int ah,
                           cudaStream_t st) {
    chroma444_k<<<grid2(aw, ah), BLOCK2, 0, st>>>(rgb, w, h, cb, cr, aw, ah);
    return post();
}

cudaError_t av1g_chroma420(const uint8_t *rgb, int w, int h, int cw, int ch, uint8_t *cb, uint8_t *cr,
                           int caw, int cah, cudaStream_t st) {
    chroma420_k<<<grid2(caw, cah), BLOCK2, 0, st>>>(rgb, w, h, cw, ch, cb, cr, caw, cah);
    return post();
}

cudaError_t av1g_probe_launch(cudaStream_t st) {
    probe_k<<<1, 32, 0, st>>>(nullptr);
    return post();
}

} // extern "C"
