/* avifgpu.h — C ABI of libavifgpu.so: the on-device AVIF page encoder for
 * MangaIngestWithUpscaling.
 *
 * One opaque "accumulator" object owns the whole per-page path:
 *   1. avifgpu_acc_create() allocates the device buffers (ORT output tensor,
 *      page RGB8, row-strip RGB8, tile RGB8, non-finite flag, blend weights).
 *   2. The caller runs ONNX Runtime tile by tile, binding the model's output
 *      tensor to avifgpu_acc_output_buffer() (device memory, NCHW
 *      [1, 3, tensor_height*scale, tensor_width*scale], fp32 or fp16), then
 *      calls avifgpu_acc_add_tile() with that tile's geometry.  The library
 *      scans the FULL tensor for non-finite values, decodes the tile's
 *      top-left tile_out_w x tile_out_h region on device to RGB8 with the
 *      exact CPU semantics of OnnxTiler.DecodeOutputTensor /
 *      CreateFloat16ToByteLut / FloatToByte, and blends it into the page with
 *      the exact TileBlender state machine (half-sine overlap weights, two
 *      levels: horizontal row blender, vertical page blender).
 *   3. avifgpu_acc_finish_encode() converts the finished page RGB8 to YUV
 *      (the av1gpu CLI's 8-bit PNG path: double coefficients, round-to-nearest-
 *      even, edge-replicate padding to multiples of 64), encodes it with the
 *      pinned av1gpu v0.14.0 GpEncoder using the CLI's default settings
 *      (--quality <q> --tune iq --edge-filter --preset turbo --small-preset
 *      base --gpu-entropy) and returns malloc()'d AVIF bytes.
 *   4. avifgpu_acc_download_rgb() fetches the page RGB8 instead, for the
 *      NetVips/libvips CPU fallback.
 *   5. avifgpu_acc_destroy() releases everything (and trims the CUDA default
 *      memory pool of the accumulator's device so repeated pages plateau).
 *
 * Threading: the CUDA runtime (primary context) is thread-safe; one
 * accumulator must be used by one thread at a time (the av1gpu encoder inside
 * is not).  avifgpu_last_error() is thread-local and only meaningful right
 * after a non-AVIFGPU_OK return on the same thread.  Every entry point calls
 * cudaSetDevice(desc.device_id) first.
 *
 * Error contract: AVIFGPU_ERR_UNSUPPORTED means "safe to fall back to the CPU
 * path before any work was done"; AVIFGPU_ERR_CUDA is sticky (the caller
 * should disable the GPU path); AVIFGPU_ERR_NONFINITE maps to
 * NonFiniteModelOutputException; AVIFGPU_ERR_ENCODE is a deterministic
 * av1gpu config/encode failure (the caller may fall back, e.g. to NetVips on
 * the downloaded page RGB).  Any error in add_tile marks the accumulator
 * failed: later calls return AVIFGPU_ERR_INVALID until destroy.  In
 * finish_encode the argument-validation refusals (null pointers, bad
 * quality/mono/yuv444/palette, an incomplete page) leave the accumulator
 * usable — correct the arguments and call again — while its execution and
 * encode errors mark it failed the same way.  (download_rgb stays available
 * when the page itself is fully blended.)
 */
#ifndef AVIFGPU_H
#define AVIFGPU_H

#include <stddef.h>
#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

#define AVIFGPU_ABI_VERSION 1

/* Largest side av1gpu can code (its sequence header carries 16-bit sides):
 * GpFrameIn side <= GP_MAX_SIDE.  This caps the ENCODED PAGE sides only —
 * the ORT output tensor is never coded, so tensor_width/tensor_height (and
 * their scale-multiplied output) may exceed it. */
#define AVIFGPU_MAX_SIDE 65536
/* Largest page in pixels the wrapper encodes: 67,108,864 (8192x8192).  This is
 * a device-memory bound, not an AV1 level limit: pages above the AV1 level 6.x
 * MaxPicSize of 35,651,584 px (the AVIF Advanced profile's single-image cap;
 * level 6.3's maximum dimensions are 16384x8704) are accepted, and av1gpu
 * encodes them with seq_level_idx 31 (maximum parameters, no level
 * constraints) — matching the CPU NetVips/libaom path.  The encoded AVIF
 * carries no AVIF profile claim.  Keep equal to
 * AvifGpuSelection.MaxAvifOutputPixels (pinned by a managed test). */
#define AVIFGPU_MAX_PAGE_PIXELS 67108864

typedef enum {
    AVIFGPU_OK = 0,
    /* Bad argument or state (e.g. add_tile after finish_encode, a coverage
     * gap, a tile too narrow for its blend region, inconsistent row padding). */
    AVIFGPU_ERR_INVALID = -1,
    /* Device / architecture / dimensions not supported; safe to fall back
     * before any work was done. */
    AVIFGPU_ERR_UNSUPPORTED = -2,
    /* GPU or host allocation failure (recoverable as OOM by the caller). */
    AVIFGPU_ERR_OUT_OF_MEMORY = -3,
    /* CUDA runtime / kernel failure (sticky; the caller should disable the
     * GPU path). */
    AVIFGPU_ERR_CUDA = -4,
    /* av1gpu deterministic encode/config failure (the caller may fall back). */
    AVIFGPU_ERR_ENCODE = -5,
    /* NaN or Inf detected anywhere in the ORT output tensor (maps to
     * NonFiniteModelOutputException). */
    AVIFGPU_ERR_NONFINITE = -6
} avifgpu_status;

/* One accumulator = one page.  Geometry mirrors the CPU tiling path
 * (OnnxTiler.AutoSplit):
 *   page_width/page_height = the final output pixels (input side * scale).
 *   scale                   = the model's output scale (4 for MangaJaNai 4x).
 *   tensor_width/tensor_height = the UNIFORM padded tile input tensor dims
 *   every tile of the page is inferred at (OnnxTiler.UniformTileTensorShape);
 *   the ORT output tensor is therefore tensor_width*scale by
 *   tensor_height*scale.  Every add_tile of the accumulator must pass
 *   tensor_out_w/tensor_out_h equal to those output dims.
 *   output_dtype            = 0: float32 ORT output, 1: float16.
 *   device_id               = CUDA device ordinal (matches the ORT device). */
typedef struct {
    int page_width;
    int page_height;
    int scale;
    int tensor_width;
    int tensor_height;
    int output_dtype;
    int device_id;
} avifgpu_acc_desc;

/* Timing / size stats of one finish_encode (all optional; pass NULL to skip).
 * gpu_ms / entropy_ms are milliseconds; device_bytes is the encoder's device
 * allocation total for the frame (GpTimes.deviceBytes); blocks = coded blocks
 * (GpTimes.blocks). */
typedef struct {
    double gpu_ms;
    double entropy_ms;
    unsigned long long device_bytes;
    unsigned blocks;
} avifgpu_stats;

/* Verify that `device_id` is usable and that this library's CUDA kernels have
 * an image for it: checks the device count / cudaSetDevice and launches a
 * tiny kernel + synchronizes.  Results are cached per device (thread-safe).
 * Returns AVIFGPU_OK, AVIFGPU_ERR_UNSUPPORTED (absent device, or no kernel
 * image for its architecture) or AVIFGPU_ERR_CUDA; never poisons the CUDA
 * error state (a failed probe clears it). */
int avifgpu_probe(int device_id, char *err, int err_len);

/* Create the accumulator for one page.  Validates the descriptor and
 * allocates the ORT output tensor buffer, the page RGB8 buffer (zeroed) and
 * the non-finite flag on `device_id`.  Row-strip / tile / weight buffers are
 * allocated lazily by the first add_tile.  *out_acc is only written on
 * AVIFGPU_OK.
 *
 * Validation: page_width/page_height in [1, AVIFGPU_MAX_SIDE], scale >= 1,
 * page pixels <= AVIFGPU_MAX_PAGE_PIXELS, output_dtype in {0,1}, device
 * present.  The TENSOR sides are not capped by AVIFGPU_MAX_SIDE (the tensor
 * is never coded — only the page is); they must be >= 1, their scale-
 * multiplied output must fit in an int (add_tile's tensor_out_w/h) and the
 * output buffer (3 * tensor_out_w * tensor_out_h * elembytes) must fit in a
 * size_t.
 *
 * Dimension/limit refusals (page side or pixel count over the caps, tensor
 * output over the int/size_t bounds) return AVIFGPU_ERR_UNSUPPORTED — safe
 * to fall back on before any work was done.  Bad arguments (null pointers,
 * scale < 1, a side < 1, unknown output_dtype) return AVIFGPU_ERR_INVALID. */
int avifgpu_acc_create(const avifgpu_acc_desc *desc, void **out_acc, char *err, int err_len);

/* Device pointer the caller binds the ORT output tensor to.  Valid size:
 * 3 * (tensor_height*scale) * (tensor_width*scale) * elembytes, elembytes = 4
 * for output_dtype 0 (float32) and 2 for output_dtype 1 (float16).  NCHW:
 * plane p starts at p * tensor_width*scale * tensor_height*scale elements. */
void *avifgpu_acc_output_buffer(void *acc);
size_t avifgpu_acc_output_buffer_size(void *acc);

/* Blend one decoded tile into the page.  Call after the ORT run for this
 * tile has completed (the tensor buffer must hold this tile's output; the
 * CPU pipeline's Run is synchronous).
 *   tile_out_w/tile_out_h  the tile's decoded RGB size in output pixels
 *                          (CPU: PaddedW*scale x PaddedH*scale; the single
 *                          whole-page tile: page_width x page_height).
 *   tensor_out_w/tensor_out_h  the ORT output tensor dims for this tile
 *                          (desc.tensor_width*scale x desc.tensor_height*scale;
 *                          must match the descriptor).
 *   pad_left/pad_right     the tile's overlap padding in FINAL pixels
 *                          (CPU: PadLeft*scale / PadRight*scale).
 *   pad_top/pad_bottom     the row's overlap padding in final pixels; taken
 *                          from the FIRST tile of the row and used for the
 *                          vertical blend when the row closes.  Later tiles
 *                          of the row must pass the same values (the CPU
 *                          planner derives them per row, so they are constant
 *                          within a row).
 *   is_last_in_row         1 when this tile closes the row: the row strip is
 *                          then blended into the page vertically.
 * The tile's RGB is read from the top-left tile_out_w x tile_out_h region of
 * each tensor plane (stride tensor_out_w / tensor_out_h), exactly as
 * OnnxTiler.DecodeOutputTensor does.  The WHOLE tensor is scanned for
 * non-finite values first; a hit returns AVIFGPU_ERR_NONFINITE without
 * blending (the CPU path throws NonFiniteModelOutputException before
 * decoding). */
int avifgpu_acc_add_tile(void *acc, int tile_out_w, int tile_out_h, int tensor_out_w,
                         int tensor_out_h, int pad_left, int pad_right, int pad_top,
                         int pad_bottom, int is_last_in_row, char *err, int err_len);

/* Finish the page and encode it.  Requires full page coverage (every row
 * closed, every pixel written) and that this is the first (and only) call.
 *   quality  1..100 (the CLI's --quality scale; mapped through
 *            av1f_qindex_for_quality, q80 -> qindex 60).  Outside the range:
 *            AVIFGPU_ERR_INVALID.
 *   mono     1: monochrome frame (Y only, YUV400); yuv444 is forced to 0.
 *            The CPU path passes "the page is source-grayscale".
 *   yuv444   1: 4:4:4 (full-size chroma planes); 0: 4:2:0.
 *   palette  0: off, 1: auto (screen-content detection; the CLI default),
 *            2: every frame.
 * On success *out_avif receives malloc()'d AVIF bytes (*out_size bytes); free
 * them with avifgpu_free().  On error *out_avif is left untouched (NULL-safe:
 * nothing is allocated on a failed path).  `stats` may be NULL. */
int avifgpu_acc_finish_encode(void *acc, int quality, int mono, int yuv444, int palette,
                              unsigned char **out_avif, size_t *out_size,
                              avifgpu_stats *stats, char *err, int err_len);

/* Copy the blended page RGB8 (page_width*page_height*3 bytes, row-major,
 * interleaved) to host_dst.  Requires the page to be fully blended (all rows
 * closed); stays available after a failed finish_encode so the caller can fall
 * back to NetVips/libvips on the exact page the GPU path produced. */
int avifgpu_acc_download_rgb(void *acc, void *host_dst, size_t host_size, char *err, int err_len);

/* Release every device buffer and the stream, and trim the accumulator's
 * device's default CUDA memory pool (so repeated pages plateau instead of
 * growing).  NULL-safe; never throws. */
void avifgpu_acc_destroy(void *acc);

/* Free an AVIF buffer returned by avifgpu_acc_finish_encode.  NULL-safe. */
void avifgpu_free(void *p);

/* Thread-local text of the most recent error on this thread (empty string if
 * none yet).  Only meaningful right after a non-AVIFGPU_OK return. */
const char *avifgpu_last_error(void);

/* Convenience accessors (0 for a NULL accumulator). */
int avifgpu_acc_get_page_width(void *acc);
int avifgpu_acc_get_page_height(void *acc);

/* The ABI version this library was built with (compare against
 * AVIFGPU_ABI_VERSION at load time). */
int avifgpu_api_version(void);

#ifdef __cplusplus
}
#endif
#endif /* AVIFGPU_H */
