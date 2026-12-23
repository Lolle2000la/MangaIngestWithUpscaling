/* avifgpu.cpp — host side of libavifgpu.so.
 *
 * Implements the C ABI of avifgpu.h on top of the pinned av1gpu v0.14.0 static
 * libraries (GpEncoder / gp_entropy_gpu) and the CUDA kernels of
 * avifgpu_kernels.cu.
 *
 * Parity contract — every step reproduces the CPU path of the app exactly
 * (verified bit-exact; see native/av1gpu/test/parity_test.cpp):
 *  - tile decode:   OnnxTiler.DecodeOutputTensor / CreateFloat16ToByteLut /
 *                   FloatToByte (OnnxTiler.cs:583-614, 2873-2981, 3033-3039)
 *  - blending:      TileBlender.AddTile / GetBlendWeights / HalfSinBlend
 *                   (OnnxTiler.cs:32-303), driven in the AutoSplit order
 *                   (OnnxTiler.cs:2305-2488): tiles blend into a per-row
 *                   horizontal strip blender, each closed row blends into the
 *                   vertical page blender with the row's first tile's
 *                   (PadTop*scale, PadBottom*scale) overlap.
 *  - blend weights: computed on the HOST with glibc sinf (bit-identical to
 *                   .NET's MathF.Sin, which is sinf(x) on Linux) and uploaded;
 *                   never computed on the device.
 *  - RGB -> YUV + padding: the av1gpu CLI's 8-bit PNG path
 *                   (encoder/src/imageio.cpp gp_decode_cpu): double
 *                   coefficients in the source's exact operand order,
 *                   round-to-nearest-even (lrint), 4:2:0 chroma averaged over
 *                   the ROUNDED 8-bit samples, edge replication to multiples
 *                   of 64.
 *  - encode:        GpEncoder with the CLI's default settings for a lossy
 *                   PNG input (--tune iq --edge-filter --preset turbo
 *                   --small-preset base --gpu-entropy; qindex = max(1,
 *                   av1f_qindex_for_quality(q))), wantRecon off, depth 8,
 *                   colorMatrix -1 (av1core's default CICP), then
 *                   gp_entropy_gpu (GPU entropy + AVIF mux, orientation 1,
 *                   no ICC profile).
 */
#include "avifgpu.h"
#include "avifgpu_internal.h"

#include <cuda_runtime.h>

#include <av1f/tuneiq.h> // av1f_qindex_for_quality (the CLI's --quality mapping)
#include "pipeline.h"    // GpConfig, GpEncoder, GpFrameIn, GpTimes, gp_entropy_gpu

#include <algorithm>
#include <cmath>
#include <climits>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <map>
#include <mutex>
#include <string>
#include <utility>
#include <vector>

namespace {

// ---------------------------------------------------------------------------
// errors
// ---------------------------------------------------------------------------

thread_local std::string t_last_error;

void set_error(const std::string &msg) { t_last_error = msg; }

int fail(char *err, int err_len, const std::string &msg, int status) {
    set_error(msg);
    if (err && err_len > 0) {
        std::snprintf(err, (size_t)err_len, "%s", msg.c_str());
    }
    return status;
}

// Map a CUDA error to the wrapper's status. Allocation failures are OOM (the
// caller may retry with a smaller page); everything else is sticky ERR_CUDA.
int cuda_status(cudaError_t rc, const char *what) {
    if (rc == cudaSuccess) return AVIFGPU_OK;
    char buf[256];
    std::snprintf(buf, sizeof buf, "%s: %s", what, cudaGetErrorString(rc));
    return rc == cudaErrorMemoryAllocation ? AVIFGPU_ERR_OUT_OF_MEMORY : AVIFGPU_ERR_CUDA;
}

// ---------------------------------------------------------------------------
// blend weights (TileBlender.GetBlendWeights / HalfSinBlend, bit-exact)
// ---------------------------------------------------------------------------

// MathF.PI (float). MathF.PI / 2f folds to the same float whether C# computes
// the constant expression in float or in double-then-round (verified).
const float kPi = 3.1415927410125732f;
const float kHalfPi = kPi / 2.0f; // exact: division by two

// TileBlender.GetBlendWeights(blendSize): size 1 -> [0.5f]; else
// t = i / (size - 1) in float, HalfSinBlend(t). All arithmetic in float, in
// the source's operand order; sinf is glibc's, bit-identical to .NET's
// MathF.Sin on Linux (the app's CoreCLR calls sinf(x)).
void fill_blend_weights(float *dst, int size) {
    if (size <= 0) return;
    if (size == 1) {
        dst[0] = 0.5f;
        return;
    }
    const float denom = (float)(size - 1);
    for (int i = 0; i < size; i++) {
        const float t = (float)i / denom;
        float clipped = t * 2.0f - 0.5f;
        clipped = clipped < 0.0f ? 0.0f : (clipped > 1.0f ? 1.0f : clipped);
        const float s = sinf(clipped * kPi - kHalfPi);
        dst[i] = (s + 1.0f) / 2.0f;
    }
}

// ---------------------------------------------------------------------------
// probe cache (thread-safe, per device)
// ---------------------------------------------------------------------------

std::mutex g_probe_mutex;
std::map<int, std::pair<int, std::string> > g_probe_cache; // device_id -> (status, message)

// ---------------------------------------------------------------------------
// memory pool trim (the accumulator's device)
// ---------------------------------------------------------------------------

void trim_default_mem_pool(int device_id) {
    cudaMemPool_t pool;
    if (cudaDeviceGetDefaultMemPool(&pool, device_id) == cudaSuccess) {
        cudaMemPoolTrimTo(pool, 0);
        cudaGetLastError(); // never poison the error state from a trim
    }
}

// ---------------------------------------------------------------------------
// the accumulator
// ---------------------------------------------------------------------------

struct Acc {
    avifgpu_acc_desc desc;

    // device buffers (all on desc.device_id, work ordered on `stream`)
    void *tensor_buf = nullptr;  // ORT output tensor: 3 * tensor_out_h * tensor_out_w elements
    size_t tensor_bytes = 0;
    uint8_t *page_rgb = nullptr; // page_width * page_height * 3, zeroed
    int *flag = nullptr;         // non-finite flag (1 element)
    cudaStream_t stream = nullptr;

    // lazily grown scratch
    uint8_t *tile_buf = nullptr;   // tile_out_w * tile_out_h * 3
    size_t tile_cap = 0;
    uint8_t *row_buf = nullptr;    // page_width * row_height * 3
    size_t row_cap = 0;
    float *d_weights = nullptr;    // blend weights (float)
    size_t weights_cap = 0;
    std::map<int, std::vector<float> > weight_cache; // blend size -> host weights

    // horizontal (row) blender state — TileBlender(port width = page_width, height = row height)
    bool row_open = false;
    bool row_first_tile = true;
    int row_height = 0;
    int row_pad_top = 0, row_pad_bottom = 0; // the row's vertical overlap (first tile's)
    int row_offset = 0;                      // _offset
    int row_last_end = 0;                    // _lastEndOverlap
    int row_cover_end = 0;                   // contiguous coverage [0, row_cover_end)

    // vertical (page) blender state
    bool page_first_row = true;
    int page_offset = 0;
    int page_last_end = 0;
    int page_cover_end = 0;

    int tiles_added = 0;
    bool failed = false;    // sticky: any error marks the accumulator
    bool finished = false;  // finish_encode called
};

// Grow a device buffer to at least `need` bytes (cudaFree + cudaMalloc on
// growth).  `st` is the accumulator's stream: cudaFree does NOT wait for
// in-flight stream work, and the previous tile's blend kernels may still be
// reading the old buffer (add_tile grows tile_buf/row_buf before its own
// stream sync), so drain the stream before releasing the old pointer.
// Returns AVIFGPU_OK or a failure status (with the message set).
int grow_buffer(void **ptr, size_t *cap, size_t need, cudaStream_t st, const char *what) {
    if (*cap >= need) return AVIFGPU_OK;
    if (*ptr) {
        cudaStreamSynchronize(st); // best-effort: a failed sync means the
                                   // device is already in trouble; the free
                                   // below is the lesser hazard.
        cudaFree(*ptr);
    }
    *ptr = nullptr;
    cudaError_t rc = cudaMalloc(ptr, need);
    if (rc != cudaSuccess) {
        *cap = 0;
        return fail(nullptr, 0, std::string(what) + ": " + cudaGetErrorString(rc),
                    rc == cudaErrorMemoryAllocation ? AVIFGPU_ERR_OUT_OF_MEMORY : AVIFGPU_ERR_CUDA);
    }
    *cap = need;
    return AVIFGPU_OK;
}

// Copy the thread-local error text into the caller's buffer (internal helpers
// only set_error; the public entry points copy at the end).
int fail_with(char *err, int err_len, int status) {
    if (err && err_len > 0) {
        std::snprintf(err, (size_t)err_len, "%s", t_last_error.c_str());
    }
    return status;
}

// ---------------------------------------------------------------------------
// blend state machine — verbatim port of TileBlender.AddTile
// (OnnxTiler.cs:59-216).  The C# class tracks no coverage; the wrapper does,
// so inconsistent caller geometry is rejected instead of silently corrupting
// the page.  For a well-formed page (the planner's own output) every check
// below passes and the arithmetic is the C# arithmetic, step for step.
// ---------------------------------------------------------------------------

const std::vector<float> &weights_for(Acc *acc, int size) {
    std::map<int, std::vector<float> >::iterator it = acc->weight_cache.find(size);
    if (it == acc->weight_cache.end()) {
        std::vector<float> w((size_t)size);
        fill_blend_weights(w.data(), size);
        it = acc->weight_cache.emplace(size, std::move(w)).first;
    }
    return it->second;
}

// Horizontal AddTile: blend one decoded tile (in tile_buf, tile_out_w wide,
// row_height tall) into the open row strip (row_buf, page_width wide).
int row_blend_tile(Acc *acc, int tile_out_w, int pad_left, int pad_right) {
    const int page_w = acc->desc.page_width;
    int oStart = pad_left, oEnd = pad_right;
    int tileXStart = 0, curW = tile_out_w;

    if (acc->row_first_tile) {
        // C#: copy the whole tile row, _offset += tileWidth - o.End.
        cudaError_t rc = cudaMemcpy2DAsync(acc->row_buf, (size_t)page_w * 3, acc->tile_buf,
                                           (size_t)tile_out_w * 3, (size_t)tile_out_w * 3,
                                           acc->row_height, cudaMemcpyDeviceToDevice, acc->stream);
        if (rc != cudaSuccess)
            return fail(nullptr, 0, std::string("row copy: ") + cudaGetErrorString(rc), AVIFGPU_ERR_CUDA);
        acc->row_offset += tile_out_w - oEnd;
        acc->row_last_end = oEnd;
        if (tile_out_w > acc->row_cover_end) acc->row_cover_end = tile_out_w;
        acc->row_first_tile = false;
        return AVIFGPU_OK;
    }

    // C#: narrow the overlap when the previous tile's End is smaller than
    // this tile's Start (the tile's leading columns then duplicate the
    // previous tile's region and are dropped from the walk).
    if (acc->row_last_end < oStart) {
        const int diff = oStart - acc->row_last_end;
        tileXStart = diff;
        curW -= diff;
        oStart = acc->row_last_end;
    }
    if (curW < oStart * 2) {
        return fail(nullptr, 0,
                    "tile too narrow for its blend region: the tile is " + std::to_string(curW) +
                        " px wide but the blend region is " + std::to_string(oStart * 2) + " px",
                    AVIFGPU_ERR_INVALID);
    }
    const int nonBlend = curW - oStart * 2;
    const int blendStart = acc->row_offset - oStart; // dst start of the blended region
    const int dstStart = acc->row_offset + oStart;   // dst start of the copied region
    if (blendStart < 0) {
        return fail(nullptr, 0, "row blend region starts before the page (" + std::to_string(blendStart) + ")",
                    AVIFGPU_ERR_INVALID);
    }
    if (oStart > 0 && blendStart + oStart * 2 > page_w) {
        return fail(nullptr, 0, "row blend region runs past the page width", AVIFGPU_ERR_INVALID);
    }
    if (nonBlend > 0 && dstStart + nonBlend > page_w) {
        return fail(nullptr, 0, "row tile runs past the page width", AVIFGPU_ERR_INVALID);
    }
    if (blendStart > acc->row_cover_end) {
        return fail(nullptr, 0,
                    "coverage gap in the row: the tile's blend region starts at " +
                        std::to_string(blendStart) + " but the row is only covered up to " +
                        std::to_string(acc->row_cover_end),
                    AVIFGPU_ERR_INVALID);
    }

    if (nonBlend > 0) {
        cudaError_t rc = cudaMemcpy2DAsync(
            acc->row_buf + (size_t)dstStart * 3, (size_t)page_w * 3,
            acc->tile_buf + (size_t)(tileXStart + oStart * 2) * 3, (size_t)tile_out_w * 3,
            (size_t)nonBlend * 3, acc->row_height, cudaMemcpyDeviceToDevice, acc->stream);
        if (rc != cudaSuccess)
            return fail(nullptr, 0, std::string("row copy: ") + cudaGetErrorString(rc), AVIFGPU_ERR_CUDA);
    }
    if (oStart > 0) {
        const int blendSize = oStart * 2;
        const int grc = grow_buffer((void **)&acc->d_weights, &acc->weights_cap,
                                    (size_t)blendSize * sizeof(float), acc->stream, "blend weights alloc");
        if (grc != AVIFGPU_OK) return grc;
        const std::vector<float> &w = weights_for(acc, blendSize);
        cudaError_t cre = cudaMemcpyAsync(acc->d_weights, w.data(), (size_t)blendSize * sizeof(float),
                                          cudaMemcpyHostToDevice, acc->stream);
        if (cre != cudaSuccess)
            return fail(nullptr, 0, std::string("weight upload: ") + cudaGetErrorString(cre), AVIFGPU_ERR_CUDA);
        cre = av1g_hblend(acc->row_buf, (size_t)page_w * 3, acc->tile_buf, (size_t)tile_out_w * 3,
                          acc->d_weights, blendSize, acc->row_height, blendStart, tileXStart,
                          acc->stream);
        if (cre != cudaSuccess)
            return fail(nullptr, 0, std::string("row blend kernel: ") + cudaGetErrorString(cre), AVIFGPU_ERR_CUDA);
    }

    acc->row_offset += curW - (oStart + oEnd);
    acc->row_last_end = oEnd;
    const int writeEnd = dstStart + nonBlend; // == blendStart + blendSize when nonBlend == 0
    if (writeEnd > acc->row_cover_end) acc->row_cover_end = writeEnd;
    return AVIFGPU_OK;
}

// Vertical AddTile: blend the closed row strip (row_buf) into the page
// (page_rgb) with the row's overlap (row_pad_top / row_pad_bottom).
int page_blend_row(Acc *acc) {
    const int page_w = acc->desc.page_width, page_h = acc->desc.page_height;
    const size_t rowBytes = (size_t)page_w * 3;
    int vStart = acc->row_pad_top, vEnd = acc->row_pad_bottom;
    int tileYStart = 0, curH = acc->row_height;

    if (acc->page_first_row) {
        cudaError_t rc = cudaMemcpy2DAsync(acc->page_rgb, rowBytes, acc->row_buf, rowBytes, rowBytes,
                                           acc->row_height, cudaMemcpyDeviceToDevice, acc->stream);
        if (rc != cudaSuccess)
            return fail(nullptr, 0, std::string("page row copy: ") + cudaGetErrorString(rc), AVIFGPU_ERR_CUDA);
        acc->page_offset += acc->row_height - vEnd;
        acc->page_last_end = vEnd;
        if (acc->row_height > acc->page_cover_end) acc->page_cover_end = acc->row_height;
        acc->page_first_row = false;
        return AVIFGPU_OK;
    }

    if (acc->page_last_end < vStart) {
        const int diff = vStart - acc->page_last_end;
        tileYStart = diff;
        curH -= diff;
        vStart = acc->page_last_end;
    }
    if (curH < vStart * 2) {
        return fail(nullptr, 0,
                    "row strip too short for its blend region: the strip is " +
                        std::to_string(curH) + " px tall but the blend region is " +
                        std::to_string(vStart * 2) + " px",
                    AVIFGPU_ERR_INVALID);
    }
    const int nonBlend = curH - vStart * 2;
    const int blendStart = acc->page_offset - vStart;
    const int dstStart = acc->page_offset + vStart;
    if (blendStart < 0) {
        return fail(nullptr, 0,
                    "page blend region starts before the page top (" + std::to_string(blendStart) + ")",
                    AVIFGPU_ERR_INVALID);
    }
    if (vStart > 0 && blendStart + vStart * 2 > page_h) {
        return fail(nullptr, 0, "page blend region runs past the page height", AVIFGPU_ERR_INVALID);
    }
    if (nonBlend > 0 && dstStart + nonBlend > page_h) {
        return fail(nullptr, 0, "row strip runs past the page height", AVIFGPU_ERR_INVALID);
    }
    if (blendStart > acc->page_cover_end) {
        return fail(nullptr, 0,
                    "coverage gap in the page: the strip's blend region starts at " +
                        std::to_string(blendStart) + " but the page is only covered up to " +
                        std::to_string(acc->page_cover_end),
                    AVIFGPU_ERR_INVALID);
    }

    if (nonBlend > 0) {
        // C#: BlockCopy of nonBlendHeight contiguous strip rows starting at
        // strip row (tileYStart + o.Start * 2).
        cudaError_t rc = cudaMemcpy2DAsync(
            acc->page_rgb + (size_t)dstStart * rowBytes, rowBytes,
            acc->row_buf + (size_t)(tileYStart + vStart * 2) * rowBytes, rowBytes, rowBytes,
            nonBlend, cudaMemcpyDeviceToDevice, acc->stream);
        if (rc != cudaSuccess)
            return fail(nullptr, 0, std::string("page row copy: ") + cudaGetErrorString(rc), AVIFGPU_ERR_CUDA);
    }
    if (vStart > 0) {
        const int blendSize = vStart * 2;
        const int grc = grow_buffer((void **)&acc->d_weights, &acc->weights_cap,
                                    (size_t)blendSize * sizeof(float), acc->stream, "blend weights alloc");
        if (grc != AVIFGPU_OK) return grc;
        const std::vector<float> &w = weights_for(acc, blendSize);
        cudaError_t cre = cudaMemcpyAsync(acc->d_weights, w.data(), (size_t)blendSize * sizeof(float),
                                          cudaMemcpyHostToDevice, acc->stream);
        if (cre != cudaSuccess)
            return fail(nullptr, 0, std::string("weight upload: ") + cudaGetErrorString(cre), AVIFGPU_ERR_CUDA);
        cre = av1g_vblend(acc->page_rgb, rowBytes, acc->row_buf, rowBytes, acc->d_weights, blendSize,
                          (int)rowBytes, blendStart, tileYStart, acc->stream);
        if (cre != cudaSuccess)
            return fail(nullptr, 0, std::string("page blend kernel: ") + cudaGetErrorString(cre), AVIFGPU_ERR_CUDA);
    }

    acc->page_offset += curH - (vStart + vEnd);
    acc->page_last_end = vEnd;
    const int writeEnd = dstStart + nonBlend;
    if (writeEnd > acc->page_cover_end) acc->page_cover_end = writeEnd;
    return AVIFGPU_OK;
}

void free_acc_buffers(Acc *acc) {
    // cudaFree does not wait for in-flight stream work: a page that failed
    // mid-way (e.g. a coverage error after row_blend_tile enqueued its
    // kernels) can still have kernels reading these buffers.  Drain first.
    if (acc->stream) cudaStreamSynchronize(acc->stream);
    if (acc->tensor_buf) cudaFree(acc->tensor_buf);
    if (acc->page_rgb) cudaFree(acc->page_rgb);
    if (acc->flag) cudaFree(acc->flag);
    if (acc->tile_buf) cudaFree(acc->tile_buf);
    if (acc->row_buf) cudaFree(acc->row_buf);
    if (acc->d_weights) cudaFree(acc->d_weights);
    if (acc->stream) cudaStreamDestroy(acc->stream);
}

} // namespace

// ---------------------------------------------------------------------------
// public ABI
// ---------------------------------------------------------------------------

extern "C" {

int avifgpu_probe(int device_id, char *err, int err_len) {
    if (device_id < 0) return fail(err, err_len, "device_id must be >= 0", AVIFGPU_ERR_INVALID);
    {
        std::lock_guard<std::mutex> lock(g_probe_mutex);
        std::map<int, std::pair<int, std::string> >::const_iterator it = g_probe_cache.find(device_id);
        if (it != g_probe_cache.end()) {
            if (it->second.first != AVIFGPU_OK) return fail(err, err_len, it->second.second, it->second.first);
            return AVIFGPU_OK;
        }
    }

    int status = AVIFGPU_OK;
    std::string msg;
    int prev = -1;
    const bool have_prev = cudaGetDevice(&prev) == cudaSuccess;
    int count = 0;
    cudaError_t rc = cudaGetDeviceCount(&count);
    if (rc != cudaSuccess) {
        status = AVIFGPU_ERR_CUDA;
        msg = "cudaGetDeviceCount: " + std::string(cudaGetErrorString(rc));
        cudaGetLastError();
    } else if (device_id >= count) {
        status = AVIFGPU_ERR_UNSUPPORTED;
        msg = "no CUDA device " + std::to_string(device_id) + " on this machine (it has " +
              std::to_string(count) + ")";
    } else if (cudaSetDevice(device_id) != cudaSuccess) {
        status = AVIFGPU_ERR_CUDA;
        msg = "cudaSetDevice(" + std::to_string(device_id) + ") failed";
        cudaGetLastError();
    } else {
        // Launch the probe kernel: verifies this library has a kernel image
        // for the device's architecture (a build for other architectures
        // fails here with cudaErrorNoKernelImageForDevice, which the caller
        // may fall back on).  Never poisons the error state.
        //
        // The launch error MUST be taken from av1g_probe_launch's return
        // value: its post() helper consumes the CUDA error state, so a
        // cudaGetLastError() here would always read cudaSuccess and the
        // no-kernel-image branch below would be dead code.
        const cudaError_t lrc = av1g_probe_launch(0);
        const cudaError_t src = cudaStreamSynchronize(0);
        cudaGetLastError(); // never poison the error state
        if (lrc != cudaSuccess || src != cudaSuccess) {
            const cudaError_t e = lrc != cudaSuccess ? lrc : src;
            if (e == cudaErrorNoKernelImageForDevice) {
                status = AVIFGPU_ERR_UNSUPPORTED;
                msg = "libavifgpu has no CUDA kernel image for device " + std::to_string(device_id) +
                      " (built for the configured architectures)";
            } else {
                status = AVIFGPU_ERR_CUDA;
                msg = "probe kernel: " + std::string(cudaGetErrorString(e));
            }
        }
    }
    if (have_prev) cudaSetDevice(prev); // leave the caller's device as it was

    std::lock_guard<std::mutex> lock(g_probe_mutex);
    g_probe_cache[device_id] = std::make_pair(status, msg);
    if (status != AVIFGPU_OK) return fail(err, err_len, msg, status);
    return AVIFGPU_OK;
}

int avifgpu_acc_create(const avifgpu_acc_desc *desc, void **out_acc, char *err, int err_len) {
    try {
        if (!desc || !out_acc) return fail(err, err_len, "null descriptor or output pointer", AVIFGPU_ERR_INVALID);
        *out_acc = nullptr;
        const int W = desc->page_width, H = desc->page_height;
        if (W < 1 || H < 1) {
            return fail(err, err_len,
                        "page sides must be >= 1, got " + std::to_string(W) + "x" + std::to_string(H),
                        AVIFGPU_ERR_INVALID);
        }
        // Dimension/limit refusals are AVIFGPU_ERR_UNSUPPORTED (not INVALID):
        // they mean "this page does not fit the GPU encoder", which the caller
        // can safely fall back on before any work was done.
        if (W > AVIFGPU_MAX_SIDE || H > AVIFGPU_MAX_SIDE) {
            return fail(err, err_len,
                        "page sides must be <= " + std::to_string(AVIFGPU_MAX_SIDE) + ", got " +
                            std::to_string(W) + "x" + std::to_string(H),
                        AVIFGPU_ERR_UNSUPPORTED);
        }
        if (desc->scale < 1) {
            return fail(err, err_len, "scale must be >= 1, got " + std::to_string(desc->scale),
                        AVIFGPU_ERR_INVALID);
        }
        if ((long long)W * H > AVIFGPU_MAX_PAGE_PIXELS) {
            return fail(err, err_len,
                        "page of " + std::to_string(W) + "x" + std::to_string(H) + " exceeds the " +
                            std::to_string(AVIFGPU_MAX_PAGE_PIXELS) + "-pixel limit (AV1 level 6.3, "
                            "the most the AVIF Advanced profile allows)",
                        AVIFGPU_ERR_UNSUPPORTED);
        }
        if (desc->tensor_width < 1 || desc->tensor_height < 1) {
            return fail(err, err_len,
                        "tensor sides must be >= 1, got " + std::to_string(desc->tensor_width) +
                            "x" + std::to_string(desc->tensor_height),
                        AVIFGPU_ERR_INVALID);
        }
        if (desc->output_dtype != 0 && desc->output_dtype != 1) {
            return fail(err, err_len,
                        "output_dtype must be 0 (float32) or 1 (float16), got " +
                            std::to_string(desc->output_dtype),
                        AVIFGPU_ERR_INVALID);
        }
        // The ORT output tensor is never coded by av1gpu — only the page is —
        // so its sides are NOT capped by AVIFGPU_MAX_SIDE: a uniform padded
        // tile input wider than the encoder's max side (e.g. 65600 against a
        // 65536 page side) is legal.  They are bounded by what add_tile's int
        // tensor_out_w/tensor_out_h can express and by what the output buffer
        // allocation can hold.
        const long long tow = (long long)desc->tensor_width * desc->scale;
        const long long toh = (long long)desc->tensor_height * desc->scale;
        if (tow > INT_MAX || toh > INT_MAX) {
            return fail(err, err_len,
                        "tensor output sides (tensor side * scale) must fit in an int (they are "
                        "add_tile's tensor_out_w/tensor_out_h), got " +
                            std::to_string(tow) + "x" + std::to_string(toh),
                        AVIFGPU_ERR_UNSUPPORTED);
        }
        const size_t elem_chk = desc->output_dtype == 1 ? 2u : 4u;
        // 3 planes of tow x toh x elem must fit size_t (the caller writes the
        // whole tensor into avifgpu_acc_output_buffer's allocation).  tow/toh
        // are <= INT_MAX here, so only the product can overflow.
        const size_t k3 = 3ull * elem_chk;
        const size_t limit = SIZE_MAX / k3;
        const size_t stw = (size_t)tow, sth = (size_t)toh;
        if (sth > limit / stw) {
            return fail(err, err_len,
                        "the ORT output tensor (3 planes of " + std::to_string(tow) + "x" +
                            std::to_string(toh) + " at " + std::to_string(elem_chk) +
                            " bytes per element) does not fit in one allocation",
                        AVIFGPU_ERR_UNSUPPORTED);
        }

        const int pr = avifgpu_probe(desc->device_id, nullptr, 0);
        if (pr != AVIFGPU_OK) return fail_with(err, err_len, pr);

        cudaError_t rc = cudaSetDevice(desc->device_id);
        if (rc != cudaSuccess) {
            return fail(err, err_len, std::string("cudaSetDevice: ") + cudaGetErrorString(rc),
                        AVIFGPU_ERR_CUDA);
        }

        Acc *acc = new (std::nothrow) Acc();
        if (!acc) return fail(err, err_len, "out of memory (host)", AVIFGPU_ERR_OUT_OF_MEMORY);
        acc->desc = *desc;

        acc->tensor_bytes = 3ull * (size_t)tow * (size_t)toh * elem_chk;
        rc = cudaMalloc(&acc->tensor_buf, acc->tensor_bytes);
        if (rc != cudaSuccess) {
            delete acc;
            return fail(err, err_len, std::string("ORT output buffer alloc: ") + cudaGetErrorString(rc),
                        rc == cudaErrorMemoryAllocation ? AVIFGPU_ERR_OUT_OF_MEMORY : AVIFGPU_ERR_CUDA);
        }
        const size_t page_bytes = (size_t)W * (size_t)H * 3u;
        rc = cudaMalloc(&acc->page_rgb, page_bytes);
        if (rc != cudaSuccess) {
            free_acc_buffers(acc);
            delete acc;
            return fail(err, err_len, std::string("page buffer alloc: ") + cudaGetErrorString(rc),
                        rc == cudaErrorMemoryAllocation ? AVIFGPU_ERR_OUT_OF_MEMORY : AVIFGPU_ERR_CUDA);
        }
        rc = cudaMemset(acc->page_rgb, 0, page_bytes); // the CPU blender's result array starts zeroed
        if (rc != cudaSuccess) {
            free_acc_buffers(acc);
            delete acc;
            return fail(err, err_len, std::string("page buffer zeroing: ") + cudaGetErrorString(rc),
                        AVIFGPU_ERR_CUDA);
        }
        rc = cudaMalloc(&acc->flag, sizeof(int));
        if (rc != cudaSuccess) {
            free_acc_buffers(acc);
            delete acc;
            return fail(err, err_len, std::string("flag alloc: ") + cudaGetErrorString(rc),
                        rc == cudaErrorMemoryAllocation ? AVIFGPU_ERR_OUT_OF_MEMORY : AVIFGPU_ERR_CUDA);
        }
        rc = cudaStreamCreateWithFlags(&acc->stream, cudaStreamNonBlocking);
        if (rc != cudaSuccess) {
            free_acc_buffers(acc);
            delete acc;
            return fail(err, err_len, std::string("stream create: ") + cudaGetErrorString(rc), AVIFGPU_ERR_CUDA);
        }
        *out_acc = acc;
        return AVIFGPU_OK;
    } catch (const std::bad_alloc &) {
        return fail(err, err_len, "out of memory (host)", AVIFGPU_ERR_OUT_OF_MEMORY);
    } catch (...) {
        return fail(err, err_len, "unexpected internal exception", AVIFGPU_ERR_INVALID);
    }
}

void *avifgpu_acc_output_buffer(void *acc) {
    Acc *a = (Acc *)acc;
    return a ? a->tensor_buf : nullptr;
}

size_t avifgpu_acc_output_buffer_size(void *acc) {
    Acc *a = (Acc *)acc;
    return a ? a->tensor_bytes : 0;
}

int avifgpu_acc_get_page_width(void *acc) {
    Acc *a = (Acc *)acc;
    return a ? a->desc.page_width : 0;
}

int avifgpu_acc_get_page_height(void *acc) {
    Acc *a = (Acc *)acc;
    return a ? a->desc.page_height : 0;
}

int avifgpu_api_version(void) { return AVIFGPU_ABI_VERSION; }

void avifgpu_free(void *p) { std::free(p); }

const char *avifgpu_last_error(void) { return t_last_error.c_str(); }

void avifgpu_acc_destroy(void *acc_) {
    Acc *acc = (Acc *)acc_;
    if (!acc) return;
    try {
        cudaSetDevice(acc->desc.device_id);
        free_acc_buffers(acc);
        trim_default_mem_pool(acc->desc.device_id);
    } catch (...) {
        // destroy never throws and never fails: best-effort cleanup only
    }
    delete acc;
}

int avifgpu_acc_download_rgb(void *acc_, void *host_dst, size_t host_size, char *err, int err_len) {
    try {
        Acc *acc = (Acc *)acc_;
        if (!acc) return fail(err, err_len, "null accumulator", AVIFGPU_ERR_INVALID);
        if (!host_dst) return fail(err, err_len, "null host destination", AVIFGPU_ERR_INVALID);
        if (acc->row_open || acc->page_cover_end != acc->desc.page_height) {
            return fail(err, err_len,
                        "the page is not fully blended (an open row or a coverage gap remains)",
                        AVIFGPU_ERR_INVALID);
        }
        const size_t need = (size_t)acc->desc.page_width * (size_t)acc->desc.page_height * 3u;
        if (host_size < need) {
            return fail(err, err_len,
                        "host buffer too small: " + std::to_string(need) + " bytes needed, " +
                            std::to_string(host_size) + " given",
                        AVIFGPU_ERR_INVALID);
        }
        cudaError_t rc = cudaSetDevice(acc->desc.device_id);
        if (rc != cudaSuccess)
            return fail(err, err_len, std::string("cudaSetDevice: ") + cudaGetErrorString(rc), AVIFGPU_ERR_CUDA);
        // The page was last written by work ordered on the accumulator's
        // NON-BLOCKING stream, which the legacy default stream does not
        // synchronize with: order the download behind it explicitly.
        rc = cudaStreamSynchronize(acc->stream);
        if (rc != cudaSuccess)
            return fail(err, err_len, std::string("page sync: ") + cudaGetErrorString(rc), AVIFGPU_ERR_CUDA);
        rc = cudaMemcpy(host_dst, acc->page_rgb, need, cudaMemcpyDeviceToHost);
        if (rc != cudaSuccess)
            return fail(err, err_len, std::string("page download: ") + cudaGetErrorString(rc),
                        rc == cudaErrorMemoryAllocation ? AVIFGPU_ERR_OUT_OF_MEMORY : AVIFGPU_ERR_CUDA);
        return AVIFGPU_OK;
    } catch (const std::bad_alloc &) {
        return fail(err, err_len, "out of memory (host)", AVIFGPU_ERR_OUT_OF_MEMORY);
    } catch (...) {
        return fail(err, err_len, "unexpected internal exception", AVIFGPU_ERR_INVALID);
    }
}

} // extern "C"

namespace {

// The av1gpu CLI's configuration for a lossy PNG input with its defaults
// (--quality <q> --tune iq --edge-filter --preset turbo --small-preset base,
// --small-mp defaulting to 1 MP).  GpConfig's defaults ARE the base preset's
// speed knobs, so a default-constructed config plus the turbo overrides plus
// the base/turbo analysis switches is exactly apply_preset("turbo") on a
// fresh config; the small-image preset is apply_preset("base")'s P/an.
GpConfig make_encoder_config(int quality, int palette, int yuv444) {
    GpConfig cfg;
    // --tune iq (av1gpu.cpp:466)
    cfg.tuneIq = 1;
    cfg.vb = 1;
    cfg.fLf = 1;
    cfg.fCdef = 1;
    cfg.qm = -2;
    cfg.P.qmRnd = 1;
    cfg.P.qmDist = 1;
    // --edge-filter
    cfg.edgeFilter = 1;
    // --preset turbo (apply_preset's turbo branch)
    cfg.P.shapeMask = 0x13FF;
    cfg.P.K = 1;
    cfg.P.Krecheck = 1;
    cfg.P.txSearch = 0;
    cfg.P.pruneFlat = 1.0f;
    cfg.P.screenSub = 2;
    cfg.tileMinMp = 2.f;
    cfg.tileColsLog2 = 2;
    cfg.tileRowsLog2 = 2;
    // staged analysis + open-loop shortlists: on in base and turbo
    cfg.an.topdown = 1;
    cfg.an.prune41 = 10.f;
    cfg.P.uvShortlist = 3;
    cfg.P.txShortlist = 4;
    // --small-preset base: the CLI applies it to a COPY of the main config
    // (av1gpu.cpp:636 `GpConfig cs = cfg`), and apply_preset's reset list
    // covers only the speed knobs — so the small preset CARRIES OVER the
    // --tune iq fields that live in P (qmRnd/qmDist), while its speed knobs
    // reset to the defaults and base's switches are added.  The CLI applies
    // it to --small-mp (default 1 MP) of the page.
    const GpConfig d;
    cfg.Psmall = d.P;
    cfg.Psmall.qmRnd = 1; // carried over from --tune iq (apply_preset does not reset it)
    cfg.Psmall.qmDist = 1; // ditto
    cfg.Psmall.uvShortlist = 3;
    cfg.Psmall.txShortlist = 4;
    cfg.anSmall = d.an;
    cfg.anSmall.topdown = 1;
    cfg.anSmall.prune41 = 10.f;
    cfg.smallMp = 1.0;
    // --quality -> base qindex (the CLI: max(1, av1f_qindex_for_quality(q));
    // q80 -> 60).
    cfg.qindex = std::max(1, av1f_qindex_for_quality(quality));
    cfg.palette = palette;
    cfg.wantRecon = false; // the reconstruction is only for debug/check outputs
    cfg.depth = 8;
    cfg.yuv444 = yuv444;
    return cfg;
}

} // namespace

extern "C" {

int avifgpu_acc_add_tile(void *acc_, int tile_out_w, int tile_out_h, int tensor_out_w,
                         int tensor_out_h, int pad_left, int pad_right, int pad_top,
                         int pad_bottom, int is_last_in_row, char *err, int err_len) {
    // `acc` is visible to the catch handlers below: an error that escapes as
    // an exception must still mark the accumulator failed (the header's error
    // contract), not just return a status.
    Acc *acc = nullptr;
    try {
        acc = (Acc *)acc_;
        if (!acc) return fail(err, err_len, "null accumulator", AVIFGPU_ERR_INVALID);
        int rc = AVIFGPU_OK;
        if (acc->failed) {
            rc = fail(nullptr, 0,
                      "the accumulator failed earlier (" + t_last_error +
                          "); destroy it and create a new one",
                      AVIFGPU_ERR_INVALID);
        } else if (acc->finished) {
            rc = fail(nullptr, 0, "finish_encode was already called", AVIFGPU_ERR_INVALID);
        } else if (tile_out_w < 1 || tile_out_h < 1) {
            rc = fail(nullptr, 0, "tile output dims must be >= 1", AVIFGPU_ERR_INVALID);
        } else if (tile_out_w > acc->desc.page_width || tile_out_h > acc->desc.page_height) {
            rc = fail(nullptr, 0, "tile output dims exceed the page", AVIFGPU_ERR_INVALID);
        } else {
            const long long utw = (long long)acc->desc.tensor_width * acc->desc.scale;
            const long long uth = (long long)acc->desc.tensor_height * acc->desc.scale;
            if (tensor_out_w != utw || tensor_out_h != uth) {
                rc = fail(nullptr, 0,
                          "tensor output dims must be the descriptor's uniform output size " +
                              std::to_string(utw) + "x" + std::to_string(uth) + ", got " +
                              std::to_string(tensor_out_w) + "x" + std::to_string(tensor_out_h),
                          AVIFGPU_ERR_INVALID);
            } else if (tile_out_w > tensor_out_w || tile_out_h > tensor_out_h) {
                rc = fail(nullptr, 0, "the tile's crop exceeds the ORT output plane", AVIFGPU_ERR_INVALID);
            } else if (pad_left < 0 || pad_right < 0 || pad_top < 0 || pad_bottom < 0) {
                rc = fail(nullptr, 0, "padding must be >= 0", AVIFGPU_ERR_INVALID);
            } else if (pad_left > tile_out_w || pad_right > tile_out_w || pad_top > tile_out_h ||
                       pad_bottom > tile_out_h) {
                rc = fail(nullptr, 0, "a padding exceeds the tile's output dims", AVIFGPU_ERR_INVALID);
            } else if (pad_left + pad_right > tile_out_w || pad_top + pad_bottom > tile_out_h) {
                rc = fail(nullptr, 0, "the tile's paddings together exceed its output dims", AVIFGPU_ERR_INVALID);
            } else if (is_last_in_row != 0 && is_last_in_row != 1) {
                rc = fail(nullptr, 0, "is_last_in_row must be 0 or 1", AVIFGPU_ERR_INVALID);
            } else if (acc->row_open && (tile_out_h != acc->row_height || pad_top != acc->row_pad_top ||
                                         pad_bottom != acc->row_pad_bottom)) {
                rc = fail(nullptr, 0,
                          "inconsistent row: the row was opened with height " +
                              std::to_string(acc->row_height) + " and vertical pads (" +
                              std::to_string(acc->row_pad_top) + ", " + std::to_string(acc->row_pad_bottom) +
                              "), this tile has " + std::to_string(tile_out_h) + " and (" +
                              std::to_string(pad_top) + ", " + std::to_string(pad_bottom) + ")",
                          AVIFGPU_ERR_INVALID);
            } else {
                cudaError_t cre = cudaSetDevice(acc->desc.device_id);
                if (cre != cudaSuccess) {
                    rc = fail(nullptr, 0, std::string("cudaSetDevice: ") + cudaGetErrorString(cre),
                              AVIFGPU_ERR_CUDA);
                }
            }
        }
        if (rc != AVIFGPU_OK) {
            acc->failed = true;
            return fail_with(err, err_len, rc);
        }

        // The caller fills the ORT output buffer (avifgpu_acc_output_buffer) on its own stream.  The
        // two supported upload paths are a cudaMemcpy / cudaMemcpyAsync on the LEGACY default stream,
        // or ONNX Runtime's IoBinding writing straight into the pointer.  The accumulator's stream is
        // cudaStreamNonBlocking, which the legacy stream does NOT synchronize with, so without an
        // explicit ordering barrier the scan/decode below can read tensor_buf while the caller's
        // host-to-device copy is still in flight — the synchronous cudaMemcpy returns to the host
        // before the DMA lands, and the scan then sees stale bytes from the recycled cudaMalloc block
        // (a silent wrong-pixel / missed-NaN race).  Draining the legacy stream here orders every
        // prior default-stream upload ahead of the first kernel that touches the tensor.  For the
        // IoBinding path ONNX Runtime's synchronous Run() has already drained its own stream, so this
        // is a no-op; it is the cudaMemcpy path that needs the barrier.
        cudaError_t syncRc = cudaStreamSynchronize(0);
        if (syncRc != cudaSuccess) {
            acc->failed = true;
            return fail(err, err_len, std::string("pre-scan stream sync: ") + cudaGetErrorString(syncRc),
                        syncRc == cudaErrorMemoryAllocation ? AVIFGPU_ERR_OUT_OF_MEMORY : AVIFGPU_ERR_CUDA);
        }

        if (!acc->row_open) {
            acc->row_open = true;
            acc->row_first_tile = true;
            acc->row_height = tile_out_h;
            acc->row_pad_top = pad_top;
            acc->row_pad_bottom = pad_bottom;
            acc->row_offset = 0;
            acc->row_last_end = 0;
            acc->row_cover_end = 0;
        }

        rc = grow_buffer((void **)&acc->tile_buf, &acc->tile_cap,
                         (size_t)tile_out_w * (size_t)tile_out_h * 3u, acc->stream, "tile buffer alloc");
        if (rc == AVIFGPU_OK) {
            rc = grow_buffer((void **)&acc->row_buf, &acc->row_cap,
                             (size_t)acc->desc.page_width * (size_t)acc->row_height * 3u, acc->stream,
                             "row buffer alloc");
        }
        if (rc != AVIFGPU_OK) {
            acc->failed = true;
            return fail_with(err, err_len, rc);
        }

        // Non-finite scan of the WHOLE tensor (the CPU path throws
        // NonFiniteModelOutputException before decoding, scanning the full
        // buffer including the region cropped away), then the decode of the
        // tile's top-left crop.  One sync reads the flag before any blend.
        const size_t plane = (size_t)tensor_out_w * (size_t)tensor_out_h;
        cudaError_t cre = cudaMemsetAsync(acc->flag, 0, sizeof(int), acc->stream);
        if (cre == cudaSuccess) {
            cre = acc->desc.output_dtype == 1
                      ? av1g_scan_nonfinite_f16(acc->tensor_buf, 3 * plane, acc->flag, acc->stream)
                      : av1g_scan_nonfinite_f32(acc->tensor_buf, 3 * plane, acc->flag, acc->stream);
        }
        if (cre == cudaSuccess) {
            cre = av1g_decode_tile(acc->tensor_buf, acc->desc.output_dtype, plane, tensor_out_w,
                                   tensor_out_h, tile_out_w, tile_out_h, acc->tile_buf, acc->stream);
        }
        if (cre == cudaSuccess) cre = cudaStreamSynchronize(acc->stream);
        int hit = 0;
        if (cre == cudaSuccess) cre = cudaMemcpy(&hit, acc->flag, sizeof(int), cudaMemcpyDeviceToHost);
        if (cre != cudaSuccess) {
            acc->failed = true;
            return fail(err, err_len,
                        std::string(cre == cudaErrorMemoryAllocation ? "scan/decode: " : "scan/decode: ") +
                            cudaGetErrorString(cre),
                        cre == cudaErrorMemoryAllocation ? AVIFGPU_ERR_OUT_OF_MEMORY : AVIFGPU_ERR_CUDA);
        }
        if (hit) {
            acc->failed = true;
            return fail(err, err_len,
                        "model output tensor contains NaN or Inf (tile " +
                            std::to_string(acc->tiles_added + 1) + " of the page)",
                        AVIFGPU_ERR_NONFINITE);
        }

        rc = row_blend_tile(acc, tile_out_w, pad_left, pad_right);
        if (rc == AVIFGPU_OK && is_last_in_row) {
            if (acc->row_cover_end != acc->desc.page_width) {
                rc = fail(nullptr, 0,
                          "row closed without covering the page width: covered [0, " +
                              std::to_string(acc->row_cover_end) + ") of " +
                              std::to_string(acc->desc.page_width),
                          AVIFGPU_ERR_INVALID);
            } else {
                rc = page_blend_row(acc);
            }
            if (rc == AVIFGPU_OK) {
                acc->row_open = false;
                acc->row_first_tile = true;
            }
        }
        if (rc != AVIFGPU_OK) {
            acc->failed = true;
            return fail_with(err, err_len, rc);
        }
        acc->tiles_added++;
        return AVIFGPU_OK;
    } catch (const std::bad_alloc &) {
        if (acc) acc->failed = true;
        return fail(err, err_len, "out of memory (host)", AVIFGPU_ERR_OUT_OF_MEMORY);
    } catch (...) {
        if (acc) acc->failed = true;
        return fail(err, err_len, "unexpected internal exception", AVIFGPU_ERR_INVALID);
    }
}

int avifgpu_acc_finish_encode(void *acc_, int quality, int mono, int yuv444, int palette,
                              unsigned char **out_avif, size_t *out_size, avifgpu_stats *stats,
                              char *err, int err_len) {
    // `acc` is visible to the catch handlers below: any error that escapes as
    // an exception must still mark the accumulator failed (the header's error
    // contract), not just return a status.
    Acc *acc = nullptr;
    try {
        acc = (Acc *)acc_;
        if (!acc || !out_avif || !out_size) {
            return fail(err, err_len, "null accumulator, output pointer or size pointer", AVIFGPU_ERR_INVALID);
        }
        *out_avif = nullptr;
        *out_size = 0;
        if (acc->failed) {
            return fail(err, err_len,
                        "the accumulator failed earlier (" + t_last_error + ")", AVIFGPU_ERR_INVALID);
        }
        if (acc->finished) {
            return fail(err, err_len, "finish_encode was already called", AVIFGPU_ERR_INVALID);
        }
        if (quality < 1 || quality > 100) {
            return fail(err, err_len,
                        "quality must be in [1, 100] (the av1gpu CLI's --quality scale), got " +
                            std::to_string(quality),
                        AVIFGPU_ERR_INVALID);
        }
        if ((mono != 0 && mono != 1) || (yuv444 != 0 && yuv444 != 1)) {
            return fail(err, err_len, "mono and yuv444 must be 0 or 1", AVIFGPU_ERR_INVALID);
        }
        if (palette < 0 || palette > 2) {
            return fail(err, err_len,
                        "palette must be 0 (off), 1 (screen-content detection) or 2 (every frame), got " +
                            std::to_string(palette),
                        AVIFGPU_ERR_INVALID);
        }
        if (acc->row_open || acc->page_cover_end != acc->desc.page_height) {
            return fail(err, err_len,
                        "the page is not complete: an open row or a coverage gap remains (covered "
                        "[0, " +
                            std::to_string(acc->page_cover_end) + ") of " +
                            std::to_string(acc->desc.page_height),
                        AVIFGPU_ERR_INVALID);
        }
        acc->finished = true;

        const int W = acc->desc.page_width, H = acc->desc.page_height;
        // imageio.cpp's 8-bit path: MiW = 2 * ((W + 7) >> 3) * 4 rounded up
        // to 64 == ceil64(W) (proved equal for every W >= 1).
        const int aw = ((W + 63) / 64) * 64, ah = ((H + 63) / 64) * 64;
        const bool m = mono != 0;
        const bool y444 = !m && yuv444 != 0; // mono forces 4:2:0-less Y-only
        const int caw = y444 ? aw : aw / 2, cah = y444 ? ah : ah / 2;
        const size_t ybytes = (size_t)aw * (size_t)ah;
        const size_t cbytes = y444 ? ybytes : (size_t)(aw / 2) * (size_t)(ah / 2);

        cudaError_t cre = cudaSetDevice(acc->desc.device_id);
        if (cre != cudaSuccess) {
            acc->failed = true;
            return fail(err, err_len, std::string("cudaSetDevice: ") + cudaGetErrorString(cre),
                        AVIFGPU_ERR_CUDA);
        }
        // RAII for the YUV planes: EVERY exit from here frees them exactly
        // once — the error paths below, a throwing bad_alloc / ... from the
        // encoder or the vector allocations (the destructor runs during
        // unwinding), and the success path.  release() keeps the CLI's
        // timing on success (the CLI frees the input planes right after
        // encode() returns); the destructor is the safety net for everything
        // else.
        struct PlaneGuard {
            uint8_t *y = nullptr, *cb = nullptr, *cr = nullptr;
            void release() {
                if (y) cudaFree(y);
                if (cb) cudaFree(cb);
                if (cr) cudaFree(cr);
                y = cb = cr = nullptr;
            }
            ~PlaneGuard() { release(); }
        } planes;
        cre = cudaMalloc(&planes.y, ybytes);
        if (cre == cudaSuccess && !m) cre = cudaMalloc(&planes.cb, cbytes);
        if (cre == cudaSuccess && !m) cre = cudaMalloc(&planes.cr, cbytes);
        if (cre != cudaSuccess) {
            trim_default_mem_pool(acc->desc.device_id);
            acc->failed = true;
            return fail(err, err_len, std::string("plane alloc: ") + cudaGetErrorString(cre),
                        cre == cudaErrorMemoryAllocation ? AVIFGPU_ERR_OUT_OF_MEMORY : AVIFGPU_ERR_CUDA);
        }

        // RGB8 -> edge-replicate-padded planes, the CLI's 8-bit PNG path.
        cre = av1g_y_plane(acc->page_rgb, W, H, planes.y, aw, ah, acc->stream);
        if (cre == cudaSuccess && !m) {
            cre = y444 ? av1g_chroma444(acc->page_rgb, W, H, planes.cb, planes.cr, aw, ah, acc->stream)
                       : av1g_chroma420(acc->page_rgb, W, H, (W + 1) / 2, (H + 1) / 2, planes.cb,
                                        planes.cr, caw, cah, acc->stream);
        }
        if (cre == cudaSuccess) cre = cudaStreamSynchronize(acc->stream);
        if (cre != cudaSuccess) {
            acc->failed = true;
            return fail(err, err_len, std::string("YUV kernels: ") + cudaGetErrorString(cre),
                        AVIFGPU_ERR_CUDA);
        }

        // GpFrameIn: device planes, padded (the CLI's PNG path fills them the
        // same way; mono: Y only).
        GpFrameIn fin;
        fin.W = W;
        fin.H = H;
        fin.aw = aw;
        fin.ah = ah;
        fin.mono = m ? 1 : 0;
        fin.yuv444 = y444 ? 1 : 0;
        fin.bitDepth = 8;
        fin.colorMatrix = -1; // av1core's default CICP (the CLI's lossy PNG path)
        fin.dsrc[0] = planes.y;
        fin.spitch[0] = aw;
        if (!m) {
            fin.dsrc[1] = planes.cb;
            fin.dsrc[2] = planes.cr;
            fin.spitch[1] = fin.spitch[2] = caw;
        }

        GpConfig cfg = make_encoder_config(quality, palette, y444 ? 1 : 0);
        GpEncoder encMain, encSmall;
        GpEncoder *E = &encMain;
        std::string eerr;
        if ((double)W * H < cfg.smallMp * 1e6) {
            GpConfig cs = cfg; // the CLI's small-image encoder: P/an = the small preset
            cs.P = cfg.Psmall;
            cs.an = cfg.anSmall;
            if (encSmall.init(cs, eerr)) {
                trim_default_mem_pool(acc->desc.device_id);
                acc->failed = true;
                return fail(err, err_len, "encoder init (small preset): " + eerr, AVIFGPU_ERR_ENCODE);
            }
            E = &encSmall;
        } else if (encMain.init(cfg, eerr)) {
            trim_default_mem_pool(acc->desc.device_id);
            acc->failed = true;
            return fail(err, err_len, "encoder init: " + eerr, AVIFGPU_ERR_ENCODE);
        }

        std::vector<GpFrameIn> in = {fin};
        std::vector<GpFrameOut> outs;
        GpTimes t;
        const int encRc = E->encode(in, outs, t, eerr);
        if (encRc || outs.empty()) {
            trim_default_mem_pool(acc->desc.device_id);
            acc->failed = true;
            return fail(err, err_len, "encode: " + (eerr.empty() ? "no output frame" : eerr),
                        AVIFGPU_ERR_ENCODE);
        }
        // The CLI frees the input planes right after encode() returns (the
        // guard's destructor is the safety net for every other exit).
        planes.release();

        // GPU entropy + AVIF mux (orientation 1, no ICC profile — the CLI's
        // --gpu-entropy path for a PNG input).
        GpFrameOut &f = outs[0];
        f.orientation = 1;
        std::vector<uint8_t> emptyIcc;
        std::vector<const std::vector<uint8_t> *> icc = {&emptyIcc};
        std::vector<GpFrameOut *> frames = {&f};
        std::vector<std::vector<uint8_t>> obu, avif;
        double entMs = 0;
        const int entRc = gp_entropy_gpu(frames, icc, obu, avif, &entMs, eerr);
        if (entRc || avif.empty() || avif[0].empty()) {
            trim_default_mem_pool(acc->desc.device_id);
            acc->failed = true;
            return fail(err, err_len, "entropy: " + (eerr.empty() ? "no AVIF produced" : eerr),
                        AVIFGPU_ERR_ENCODE);
        }
        const size_t n = avif[0].size();
        unsigned char *buf = (unsigned char *)std::malloc(n);
        if (!buf) {
            trim_default_mem_pool(acc->desc.device_id);
            acc->failed = true;
            return fail(err, err_len, "out of memory (host, output buffer)", AVIFGPU_ERR_OUT_OF_MEMORY);
        }
        std::memcpy(buf, avif[0].data(), n);
        *out_avif = buf;
        *out_size = n;
        if (stats) {
            stats->gpu_ms = (double)t.total;
            stats->entropy_ms = entMs;
            stats->device_bytes = (unsigned long long)t.deviceBytes;
            stats->blocks = t.blocks;
        }
        return AVIFGPU_OK;
    } catch (const std::bad_alloc &) {
        if (acc) {
            acc->failed = true;
            trim_default_mem_pool(acc->desc.device_id);
        }
        return fail(err, err_len, "out of memory (host)", AVIFGPU_ERR_OUT_OF_MEMORY);
    } catch (...) {
        if (acc) {
            acc->failed = true;
            trim_default_mem_pool(acc->desc.device_id);
        }
        return fail(err, err_len, "unexpected internal exception", AVIFGPU_ERR_INVALID);
    }
}

} // extern "C"