/* avifgpu_internal.h — shared declarations between the host wrapper
 * (avifgpu.cpp) and the CUDA kernels (avifgpu_kernels.cu).  Not part of the
 * public ABI. */
#ifndef AVIFGPU_INTERNAL_H
#define AVIFGPU_INTERNAL_H

#include <cuda_runtime.h>
#include <stddef.h>
#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

/* Scan `n` elements of an fp16 (ushort bits) or fp32 tensor for NaN/Inf and
 * atomicOr 1 into *flag.  The CPU path (OnnxTiler.ContainsNonFinite) scans
 * the WHOLE tensor, including the region cropped away to the tile's decoded
 * size; the wrapper does the same. */
cudaError_t av1g_scan_nonfinite_f16(const void *tensor, size_t n, int *flag, cudaStream_t st);
cudaError_t av1g_scan_nonfinite_f32(const void *tensor, size_t n, int *flag, cudaStream_t st);

/* Decode the top-left tile_w x tile_h region of an NCHW tensor into
 * interleaved RGB8 (`rgb`, tile_w*3 bytes per row).  `dtype` 0: float32,
 * 1: float16 (ushort bits).  Bit-exact with OnnxTiler.DecodeOutputTensor:
 * fp16 follows CreateFloat16ToByteLut, fp32 follows FloatToByte. */
cudaError_t av1g_decode_tile(const void *tensor, int dtype, size_t plane_size, int tensor_w, int tensor_h,
                             int tile_w, int tile_h, uint8_t *rgb, cudaStream_t st);

/* Horizontal blend of one tile row-strip into the page: for each of `rows`
 * rows and each x in [0, blend_size), per channel c:
 *   val = dst * (1 - w[x]) + src * w[x]   (float, no FMA contraction)
 *   dst = clamp((int)(val + 0.5f), 0, 255) (truncate toward zero)
 * `dst` points at row_buffer + (dst_x*3 + c) of row 0 (row pitch in bytes);
 * `src` at tile_buffer + (src_x*3 + c) of row 0.  Matches TileBlender's
 * horizontal AddTile blend loop operand order exactly. */
cudaError_t av1g_hblend(uint8_t *row_buffer, size_t row_pitch, const uint8_t *tile_buffer, size_t tile_pitch,
                        const float *weights, int blend_size, int rows, int dst_x, int src_x, cudaStream_t st);

/* Vertical blend of one row strip into the page: same arithmetic as
 * av1g_hblend, but the blend weight is indexed by the ROW (y) and the whole
 * row (row_bytes bytes) is blended — TileBlender's vertical AddTile.
 * `dst`/`src` point at row 0 of the blend region (pitches in bytes). */
cudaError_t av1g_vblend(uint8_t *page_buffer, size_t page_pitch, const uint8_t *row_buffer, size_t row_pitch,
                        const float *weights, int blend_size, int row_bytes, int dst_y, int src_y, cudaStream_t st);

/* RGB8 (W x H interleaved) -> edge-replicate-padded Y plane (aw x ah), the
 * av1gpu CLI 8-bit PNG path (encoder/src/imageio.cpp gp_decode_cpu):
 *   Y = cl(0.299*r + 0.587*g + 0.114*b),  cl(v) = v<0 ? 0 : v>255 ? 255 : lrint(v)
 * with double coefficients and round-to-nearest-even.  Padded pixels sample
 * the clamped source pixel (edge replication), recomputing the same
 * deterministic value. */
cudaError_t av1g_y_plane(const uint8_t *rgb, int w, int h, uint8_t *y_plane, int aw, int ah, cudaStream_t st);

/* RGB8 -> padded 4:4:4 chroma planes (Cb, Cr; aw x ah), same coefficients:
 *   Cb = cl(-0.168735892*r - 0.331264108*g + 0.5*b + 128)
 *   Cr = cl(0.5*r - 0.418687589*g - 0.081312411*b + 128) */
cudaError_t av1g_chroma444(const uint8_t *rgb, int w, int h, uint8_t *cb, uint8_t *cr, int aw, int ah,
                           cudaStream_t st);

/* RGB8 -> padded 4:2:0 chroma planes: visible chroma is (cw, ch) =
 * ((W+1)/2, (H+1)/2); each sample averages the FOUR rounded 8-bit Cb/Cr of
 * its 2x2 block (clamped at the edges) with (sum + 2) >> 2, then edge-
 * replicates to (caw, cah) = (aw/2, ah/2) — exactly imageio.cpp's 8-bit
 * 4:2:0 path. */
cudaError_t av1g_chroma420(const uint8_t *rgb, int w, int h, int cw, int ch, uint8_t *cb, uint8_t *cr,
                           int caw, int cah, cudaStream_t st);

/* Tiny kernel used by avifgpu_probe to verify a kernel image exists for the
 * device's architecture. */
cudaError_t av1g_probe_launch(cudaStream_t st);

#ifdef __cplusplus
}
#endif
#endif /* AVIFGPU_INTERNAL_H */
