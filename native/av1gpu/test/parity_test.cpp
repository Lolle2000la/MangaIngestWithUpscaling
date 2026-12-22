// parity_test.cpp — libavifgpu accumulation-parity harness.
//
// Verifies the wrapper's on-device path against a CPU reference transcribed
// from the app's CPU path (OnnxTiler.cs):
//   - tile decode:  DecodeOutputTensor's top-left crop of each NCHW plane +
//                   CreateFloat16ToByteLut / FloatToByte semantics
//                   (OnnxTiler.cs:583-614, 2873-2981, 3033-3039)
//   - blending:     TileBlender.AddTile's state machine, GetBlendWeights /
//                   HalfSinBlend (OnnxTiler.cs:32-303), driven in the
//                   AutoSplit order (row strip blender per row, each closed
//                   row into the vertical page blender with the row's first
//                   tile's vertical overlap; OnnxTiler.cs:2305-2488)
//   - tile geometry: the AutoSplit job plan (OnnxTiler.cs:2214-2249) and
//                   UniformTileTensorShape (OnnxTiler.cs:873-880)
//
// Both sides consume the SAME synthetic tensors (a host copy feeds the
// reference, an upload feeds the wrapper), so a byte-exact page comparison
// isolates porting errors: crop regions, plane offsets, blend operand order,
// offset narrowing, coverage, row/page bookkeeping.
//
// Also exercises the error contract (invalid args, non-finite-in-cropped-
// padding, incomplete pages, double finish) and a small encode smoke test.
//
// Build (see native/av1gpu/README.md):
//   g++ -O2 -std=c++17 -I<repo>/native/av1gpu/wrapper -I$CUDA_HOME/include \
//       parity_test.cpp -o parity_test \
//       -L<build> -lavifgpu -Wl,-rpath,<build> -L$CUDA_HOME/lib64 -lcudart
#include "avifgpu.h"

#include <cuda_runtime.h>
#include <cuda_fp16.h> // host-side half conversions (exact IEEE)

#include <cmath>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <limits>
#include <string>
#include <vector>

// ---------------------------------------------------------------------------
// tiny deterministic PRNG (splitmix64) + float/half generation
// ---------------------------------------------------------------------------
struct Rng {
    uint64_t s;
    explicit Rng(uint64_t seed) : s(seed) {}
    uint64_t next() {
        s += 0x9E3779B97F4A7C15ull;
        uint64_t z = s;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9ull;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBull;
        return z ^ (z >> 31);
    }
    float unit() { return (float)((next() >> 11) * (1.0 / 9007199254740992.0)); } // [0, 1)
};

// Model-output-like values: mostly in [0, 1] with legitimate overshoot
// outside it, plus the exact clamp/tie boundaries of the byte LUTs.
static float gen_value(Rng &rng) {
    const float u = rng.unit();
    if (u < 0.05f) return 0.0f;                       // exact black
    if (u < 0.10f) return 1.0f;                       // exact white
    if (u < 0.14f) return -0.05f * rng.unit();        // slightly below black
    if (u < 0.18f) return 1.0f + 0.3f * rng.unit();   // overshoot above white
    if (u < 0.22f) {                                  // LUT tie/step boundaries:
        const int k = (int)(rng.next() % 256);        // (k + 0.5) / 255 maps to k or k+1
        return ((float)k + 0.5f) / 255.0f;
    }
    return -0.3f + 1.6f * rng.unit(); // the bulk
}

static __half gen_half(Rng &rng) {
    // Exact round-to-nearest-even float -> half of a generated value, plus
    // the special patterns the LUT's finite branch must handle identically.
    const float u = rng.unit();
    if (u < 0.03f) return __half(0.0f);          // +0
    if (u < 0.06f) return -__half(0.0f);         // -0 (val <= 0 -> black)
    if (u < 0.09f) return __half(1.0f);          // exact white
    if (u < 0.11f) return __half(6.1035156e-5f); // smallest subnormal
    if (u < 0.13f) return __half(-0.05f * rng.unit());
    if (u < 0.15f) return __half(1.0f + 0.3f * rng.unit());
    return __half(gen_value(rng));
}

// ---------------------------------------------------------------------------
// reference decode (OnnxTiler.DecodeOutputTensor's inner loops)
// ---------------------------------------------------------------------------

// CreateFloat16ToByteLut's finite branch, computed inline.  (Non-finite
// inputs never reach the reference: the harness only feeds them to the
// wrapper, which must reject the whole tensor first.)
static inline uint8_t ref_half_to_byte(__half h) {
    const float val = (float)h * 255.0f;
    if (val <= 0.0f) return 0;
    if (val >= 255.0f) return 255;
    return (uint8_t)(int)(val + 0.5f);
}

// FloatToByte (OnnxTiler.cs:3033-3039).
static inline uint8_t ref_float_to_byte(float value) {
    const float scaled = value * 255.0f;
    if (scaled <= 0.0f) return 0;
    if (scaled >= 255.0f) return 255;
    return (uint8_t)(int)(scaled + 0.5f);
}

// Decode the top-left cropW x cropH region of an NCHW tensor (plane stride
// tensorW) into interleaved RGB8 — DecodeOutputTensor with tileW=PaddedW,
// tileH=PaddedH, paddedW/H = the uniform tensor dims, scale.
static void ref_decode(const void *tensor, int dtype, size_t plane_size, int tensor_w, int crop_w,
                       int crop_h, std::vector<uint8_t> &out) {
    out.assign((size_t)crop_w * crop_h * 3, 0);
    if (dtype == 1) {
        const __half *pl = (const __half *)tensor;
        for (int oy = 0; oy < crop_h; oy++) {
            const int row = oy * tensor_w;
            for (int ox = 0; ox < crop_w; ox++) {
                const int p = row + ox;
                out[((size_t)oy * crop_w + ox) * 3 + 0] = ref_half_to_byte(pl[p]);
                out[((size_t)oy * crop_w + ox) * 3 + 1] = ref_half_to_byte(pl[plane_size + p]);
                out[((size_t)oy * crop_w + ox) * 3 + 2] = ref_half_to_byte(pl[2 * plane_size + p]);
            }
        }
    } else {
        const float *pl = (const float *)tensor;
        for (int oy = 0; oy < crop_h; oy++) {
            const int row = oy * tensor_w;
            for (int ox = 0; ox < crop_w; ox++) {
                const int p = row + ox;
                out[((size_t)oy * crop_w + ox) * 3 + 0] = ref_float_to_byte(pl[p]);
                out[((size_t)oy * crop_w + ox) * 3 + 1] = ref_float_to_byte(pl[plane_size + p]);
                out[((size_t)oy * crop_w + ox) * 3 + 2] = ref_float_to_byte(pl[2 * plane_size + p]);
            }
        }
    }
}

// ---------------------------------------------------------------------------
// reference blend weights + TileBlender (verbatim ports)
// ---------------------------------------------------------------------------

static const float kRefPi = 3.1415927410125732f;

// GetBlendWeights + HalfSinBlend (OnnxTiler.cs:268-303).
static std::vector<float> ref_get_blend_weights(int size) {
    std::vector<float> w;
    if (size <= 0) return w;
    if (size == 1) {
        w.push_back(0.5f);
        return w;
    }
    const float denom = (float)(size - 1);
    w.assign((size_t)size, 0.0f);
    for (int i = 0; i < size; i++) {
        const float t = (float)i / denom;
        float clipped = t * 2.0f - 0.5f;
        clipped = clipped < 0.0f ? 0.0f : (clipped > 1.0f ? 1.0f : clipped);
        w[i] = (sinf(clipped * kRefPi - kRefPi / 2.0f) + 1.0f) / 2.0f;
    }
    return w;
}

// TileBlender.AddTile, both directions, verbatim (OnnxTiler.cs:59-216).  The
// C# class throws on RequireBlendRegion violations and on a width/height
// mismatch; the harness's inputs are well-formed by construction, so the
// ports keep the arithmetic and drop the throws.
struct RefBlender {
    int width = 0, height = 0;
    bool horizontal = true;
    std::vector<uint8_t> result;
    int offset = 0;
    int last_end_overlap = 0;

    RefBlender(int w, int h, bool horiz) : width(w), height(h), horizontal(horiz) {
        result.assign((size_t)w * h * 3, 0);
    }

    void add_tile(const uint8_t *tile_bytes, int tile_width, int tile_height, int o_start, int o_end) {
        if (horizontal) {
            // tile_height == height guaranteed by the driver
            int tile_x_start = 0;
            int current_tile_width = tile_width;
            if (offset == 0) {
                for (int y = 0; y < height; y++) {
                    memcpy(&result[((size_t)y * width) * 3], tile_bytes + (size_t)(y * tile_width) * 3,
                           (size_t)current_tile_width * 3);
                }
                offset += current_tile_width - o_end;
                last_end_overlap = o_end;
            } else {
                if (last_end_overlap < o_start) {
                    const int diff = o_start - last_end_overlap;
                    tile_x_start = diff;
                    current_tile_width -= diff;
                    o_start = last_end_overlap; // o = (lastEndOverlap, o.End)
                }
                // RequireBlendRegion(current_tile_width, o): guaranteed by the driver
                const int non_blend_width = current_tile_width - o_start * 2;
                if (non_blend_width > 0) {
                    for (int y = 0; y < height; y++) {
                        memcpy(&result[((size_t)y * width + offset + o_start) * 3],
                               tile_bytes + ((size_t)y * tile_width + tile_x_start + o_start * 2) * 3,
                               (size_t)non_blend_width * 3);
                    }
                }
                const int blend_size = o_start * 2;
                if (blend_size > 0) {
                    const std::vector<float> blend = ref_get_blend_weights(blend_size);
                    for (int y = 0; y < height; y++) {
                        const int dst_row = (size_t)(offset - o_start) * 3;
                        const int src_row = (size_t)tile_x_start * 3;
                        for (int x = 0; x < blend_size; x++) {
                            const float b = blend[x];
                            const float inv_b = 1.0f - b;
                            for (int c = 0; c < 3; c++) {
                                const size_t dst_idx = (size_t)y * width * 3 + dst_row + (size_t)x * 3 + c;
                                const size_t src_idx = (size_t)y * tile_width * 3 + src_row + (size_t)x * 3 + c;
                                const float val = (float)result[dst_idx] * inv_b + (float)tile_bytes[src_idx] * b;
                                int iv = (int)(val + 0.5f);
                                result[dst_idx] = (uint8_t)(iv < 0 ? 0 : iv > 255 ? 255 : iv);
                            }
                        }
                    }
                }
                offset += current_tile_width - (o_start + o_end);
                last_end_overlap = o_end;
            }
        } else {
            // vertical: tile_width == width guaranteed by the driver
            int tile_y_start = 0;
            int current_tile_height = tile_height;
            if (offset == 0) {
                memcpy(result.data(), tile_bytes, (size_t)width * current_tile_height * 3);
                offset += current_tile_height - o_end;
                last_end_overlap = o_end;
            } else {
                if (last_end_overlap < o_start) {
                    const int diff = o_start - last_end_overlap;
                    tile_y_start = diff;
                    current_tile_height -= diff;
                    o_start = last_end_overlap;
                }
                const int non_blend_height = current_tile_height - o_start * 2;
                if (non_blend_height > 0) {
                    memcpy(&result[(size_t)(offset + o_start) * width * 3],
                           tile_bytes + (size_t)(tile_y_start + o_start * 2) * width * 3,
                           (size_t)non_blend_height * width * 3);
                }
                const int blend_size = o_start * 2;
                if (blend_size > 0) {
                    const std::vector<float> blend = ref_get_blend_weights(blend_size);
                    const int row_bytes = width * 3;
                    for (int y = 0; y < blend_size; y++) {
                        const float b = blend[y];
                        const float inv_b = 1.0f - b;
                        const size_t dst_row = (size_t)(offset - o_start + y) * row_bytes;
                        const size_t src_row = (size_t)(tile_y_start + y) * row_bytes;
                        for (int i = 0; i < row_bytes; i++) {
                            const float val = (float)result[dst_row + i] * inv_b + (float)tile_bytes[src_row + i] * b;
                            int iv = (int)(val + 0.5f);
                            result[dst_row + i] = (uint8_t)(iv < 0 ? 0 : iv > 255 ? 255 : iv);
                        }
                    }
                }
                offset += current_tile_height - (o_start + o_end);
                last_end_overlap = o_end;
            }
        }
    }
};

// ---------------------------------------------------------------------------
// tile geometry (AutoSplit's job plan + UniformTileTensorShape)
// ---------------------------------------------------------------------------
struct TileJob {
    int tile_x = 0, tile_y = 0, tile_w = 0, tile_h = 0;
    int pad_l = 0, pad_r = 0, pad_t = 0, pad_b = 0;
    int padded_w = 0, padded_h = 0;
    bool is_last_in_row = false;
};

// OnnxTiler.cs:2214-2249 (the planner's tile jobs for an explicit grid).
static std::vector<TileJob> plan_jobs(int W, int H, int cols, int rows, int step_w, int step_h,
                                      int overlap) {
    std::vector<TileJob> jobs;
    for (int y = 0; y < rows; y++) {
        const int tile_y = y * step_h;
        const int tile_h = std::min(step_h, H - tile_y);
        const int pad_t = std::min(tile_y, overlap);
        const int pad_b = std::min(H - (tile_y + tile_h), overlap);
        for (int x = 0; x < cols; x++) {
            const int tile_x = x * step_w;
            const int tile_w = std::min(step_w, W - tile_x);
            TileJob j;
            j.tile_x = tile_x;
            j.tile_y = tile_y;
            j.tile_w = tile_w;
            j.tile_h = tile_h;
            j.pad_l = std::min(tile_x, overlap);
            j.pad_r = std::min(W - (tile_x + tile_w), overlap);
            j.pad_t = pad_t;
            j.pad_b = pad_b;
            j.padded_w = tile_w + j.pad_l + j.pad_r;
            j.padded_h = tile_h + pad_t + pad_b;
            j.is_last_in_row = (x == cols - 1);
            jobs.push_back(j);
        }
    }
    return jobs;
}

// UniformTileTensorShape (OnnxTiler.cs:873-880): TileAlignment 64, rounded up
// to multiples of 64, of the split's tile size + 2*overlap.
static void uniform_shape(int step_w, int step_h, int overlap, int &uw, int &uh) {
    uw = std::max(64, ((step_w + 2 * overlap + 63) / 64) * 64);
    uh = std::max(64, ((step_h + 2 * overlap + 63) / 64) * 64);
}

// ---------------------------------------------------------------------------
// test infrastructure
// ---------------------------------------------------------------------------
static int g_failures = 0;
static int g_checks = 0;

static void check(bool ok, const std::string &what) {
    g_checks++;
    if (!ok) {
        g_failures++;
        printf("  FAIL: %s\n", what.c_str());
    }
}

static void expect_status(int got, int want, const std::string &what) {
    g_checks++;
    if (got != want) {
        g_failures++;
        printf("  FAIL: %s: status %d, want %d (%s)\n", what.c_str(), got, want,
               avifgpu_last_error());
    }
}

static void fill_tensor(void *buf, size_t elems, int dtype, Rng &rng) {
    if (dtype == 1) {
        __half *h = (__half *)buf;
        for (size_t i = 0; i < elems; i++) h[i] = gen_half(rng);
    } else {
        float *f = (float *)buf;
        for (size_t i = 0; i < elems; i++) f[i] = gen_value(rng);
    }
}

// ---------------------------------------------------------------------------
// one parity case: synthetic tensors -> wrapper accumulation vs CPU reference
// ---------------------------------------------------------------------------
static void run_parity_case(int W, int H, int scale, int cols, int rows, int step_w, int step_h,
                            int overlap, int dtype, uint64_t seed, const char *name) {
    int uw, uh;
    uniform_shape(step_w, step_h, overlap, uw, uh);
    const std::vector<TileJob> jobs = plan_jobs(W, H, cols, rows, step_w, step_h, overlap);
    const int out_w = W * scale, out_h = H * scale;
    const int tensor_w = uw * scale, tensor_h = uh * scale;
    const size_t plane = (size_t)tensor_w * (size_t)tensor_h;
    const size_t tensor_elems = 3 * plane;
    const size_t elem = dtype == 1 ? 2 : 4;

    // The CPU reference, driven in AutoSplit's order.
    RefBlender page(out_w, out_h, false);
    bool have_row = false;
    RefBlender row(0, 0, true);
    int row_ov_t = 0, row_ov_b = 0;

    // The wrapper.  page_width/page_height are the FINAL output pixels
    // (input side * scale), per avifgpu.h's descriptor contract.
    char err[512] = {0};
    avifgpu_acc_desc desc = {};
    desc.page_width = out_w;
    desc.page_height = out_h;
    desc.scale = scale;
    desc.tensor_width = uw;
    desc.tensor_height = uh;
    desc.output_dtype = dtype;
    desc.device_id = 0;
    void *acc = nullptr;
    int rc = avifgpu_acc_create(&desc, &acc, err, sizeof err);
    if (rc != AVIFGPU_OK) {
        check(false, std::string(name) + ": create: " + err);
        return;
    }
    check(avifgpu_acc_output_buffer(acc) != nullptr, std::string(name) + ": output buffer");
    check(avifgpu_acc_output_buffer_size(acc) == tensor_elems * elem,
          std::string(name) + ": output buffer size");
    check(avifgpu_acc_get_page_width(acc) == out_w && avifgpu_acc_get_page_height(acc) == out_h,
          std::string(name) + ": page getters");

    void *d_tensor = avifgpu_acc_output_buffer(acc);
    std::vector<uint8_t> host_tensor(tensor_elems * elem);
    std::vector<uint8_t> page_rgb((size_t)out_w * out_h * 3);
    std::vector<uint8_t> tile_rgb;
    Rng rng(seed);

    for (size_t i = 0; i < jobs.size(); i++) {
        const TileJob &j = jobs[i];
        fill_tensor(host_tensor.data(), tensor_elems, dtype, rng);

        ref_decode(host_tensor.data(), dtype, plane, tensor_w, j.padded_w * scale, j.padded_h * scale,
                   tile_rgb);
        if (!have_row) {
            row = RefBlender(out_w, j.padded_h * scale, true);
            row_ov_t = j.pad_t * scale;
            row_ov_b = j.pad_b * scale;
            have_row = true;
        }
        row.add_tile(tile_rgb.data(), j.padded_w * scale, j.padded_h * scale, j.pad_l * scale,
                     j.pad_r * scale);
        if (j.is_last_in_row) {
            page.add_tile(row.result.data(), out_w, j.padded_h * scale, row_ov_t, row_ov_b);
            have_row = false;
        }

        cudaMemcpy(d_tensor, host_tensor.data(), tensor_elems * elem, cudaMemcpyHostToDevice);
        rc = avifgpu_acc_add_tile(acc, j.padded_w * scale, j.padded_h * scale, tensor_w, tensor_h,
                                  j.pad_l * scale, j.pad_r * scale, j.pad_t * scale, j.pad_b * scale,
                                  j.is_last_in_row ? 1 : 0, err, sizeof err);
        if (rc != AVIFGPU_OK) {
            check(false, std::string(name) + ": add_tile " + std::to_string(i) + ": " + err);
            avifgpu_acc_destroy(acc);
            return;
        }
    }

    rc = avifgpu_acc_download_rgb(acc, page_rgb.data(), page_rgb.size(), err, sizeof err);
    if (rc != AVIFGPU_OK) {
        check(false, std::string(name) + ": download: " + err);
        avifgpu_acc_destroy(acc);
        return;
    }
    bool same = page_rgb == page.result;
    size_t n_diff = 0;
    if (!same) {
        for (size_t k = 0; k < page_rgb.size() && k < page.result.size(); k++) {
            if (page_rgb[k] != page.result[k]) {
                if (n_diff < 8) {
                    printf("  %s: diff at byte %zu (row %zu, col %zu): wrapper %u vs ref %u\n", name,
                           k, k / (out_w * 3), (k / 3) % out_w, page_rgb[k], page.result[k]);
                }
                n_diff++;
            }
        }
        printf("  %s: %zu differing bytes of %zu\n", name, n_diff, page_rgb.size());
    }
    check(same, std::string(name) + ": page bytes");
    avifgpu_acc_destroy(acc);
}

// ---------------------------------------------------------------------------
// error-contract helpers
// ---------------------------------------------------------------------------
static void *make_acc(int W, int H, int scale, int tw, int th, int dtype) {
    avifgpu_acc_desc desc = {};
    desc.page_width = W;
    desc.page_height = H;
    desc.scale = scale;
    desc.tensor_width = tw;
    desc.tensor_height = th;
    desc.output_dtype = dtype;
    desc.device_id = 0;
    char err[512] = {0};
    void *acc = nullptr;
    int rc = avifgpu_acc_create(&desc, &acc, err, sizeof err);
    if (rc != AVIFGPU_OK) {
        printf("  make_acc(%dx%d) failed: %s\n", W, H, err);
        exit(2);
    }
    return acc;
}

// Fill the whole tensor with finite values (0.25 + 0.5*pattern) so a parity
// page is fully determined by the blend, not by the data.
static void fill_finite(void *acc, float pattern) {
    const size_t n = avifgpu_acc_output_buffer_size(acc) / 4;
    std::vector<float> host(n);
    for (size_t i = 0; i < n; i++) host[i] = pattern + 0.5f * (float)((i * 2654435761u) % 1000) / 1000.0f;
    cudaMemcpy(avifgpu_acc_output_buffer(acc), host.data(), n * 4, cudaMemcpyHostToDevice);
}

static void test_invalid_args() {
    char err[512];
    printf("error contract: invalid arguments\n");

    // probe
    expect_status(avifgpu_probe(-1, err, sizeof err), AVIFGPU_ERR_INVALID, "probe(-1)");
    int dev_count = 0;
    cudaGetDeviceCount(&dev_count);
    expect_status(avifgpu_probe(dev_count, err, sizeof err), AVIFGPU_ERR_UNSUPPORTED,
                  "probe(absent device)");
    expect_status(avifgpu_probe(0, err, sizeof err), AVIFGPU_OK, "probe(0)");
    check(err[0] == '\0' || avifgpu_last_error()[0] != '\0', "last_error reachable");

    // create
    void *acc = nullptr;
    avifgpu_acc_desc d = {};
    expect_status(avifgpu_acc_create(nullptr, &acc, err, sizeof err), AVIFGPU_ERR_INVALID, "create(null)");
    d.page_width = 0;
    d.page_height = 64;
    d.scale = 1;
    d.tensor_width = 64;
    d.tensor_height = 64;
    expect_status(avifgpu_acc_create(&d, &acc, err, sizeof err), AVIFGPU_ERR_INVALID, "create(w=0)");
    d.page_width = 64;
    d.scale = 0;
    expect_status(avifgpu_acc_create(&d, &acc, err, sizeof err), AVIFGPU_ERR_INVALID, "create(scale=0)");
    d.scale = 1;
    d.page_width = 65537;
    expect_status(avifgpu_acc_create(&d, &acc, err, sizeof err), AVIFGPU_ERR_INVALID, "create(w=65537)");
    d.page_width = 8000;
    d.page_height = 5000; // 40 MP > the 35,651,584 cap
    expect_status(avifgpu_acc_create(&d, &acc, err, sizeof err), AVIFGPU_ERR_INVALID, "create(40MP)");
    d.page_width = 64;
    d.page_height = 64;
    d.output_dtype = 2;
    expect_status(avifgpu_acc_create(&d, &acc, err, sizeof err), AVIFGPU_ERR_INVALID, "create(dtype=2)");
    d.output_dtype = 0;
    d.tensor_width = 65536;
    d.tensor_height = 64; // 65536 * scale(1) is fine, but with scale 2 it exceeds
    d.scale = 2;
    expect_status(avifgpu_acc_create(&d, &acc, err, sizeof err), AVIFGPU_ERR_INVALID, "create(tensor*scale)");

    // accessors on null
    check(avifgpu_acc_output_buffer(nullptr) == nullptr, "output_buffer(null)");
    check(avifgpu_acc_output_buffer_size(nullptr) == 0, "output_buffer_size(null)");
    check(avifgpu_acc_get_page_width(nullptr) == 0, "get_page_width(null)");
    avifgpu_acc_destroy(nullptr); // must not crash
    avifgpu_free(nullptr);        // must not crash

    // add_tile / finish / download on null or bad
    expect_status(avifgpu_acc_add_tile(nullptr, 1, 1, 1, 1, 0, 0, 0, 0, 1, err, sizeof err),
                  AVIFGPU_ERR_INVALID, "add_tile(null)");
    expect_status(avifgpu_acc_finish_encode(nullptr, 80, 0, 0, 0, nullptr, nullptr, nullptr, err, sizeof err),
                  AVIFGPU_ERR_INVALID, "finish(null)");
    expect_status(avifgpu_acc_download_rgb(nullptr, nullptr, 0, err, sizeof err), AVIFGPU_ERR_INVALID,
                  "download(null)");

    // a real acc, then bad add_tile arguments
    void *a = make_acc(64, 64, 1, 64, 64, 0);
    expect_status(avifgpu_acc_add_tile(a, 0, 64, 64, 64, 0, 0, 0, 0, 1, err, sizeof err),
                  AVIFGPU_ERR_INVALID, "add_tile(tile_w=0)");
    expect_status(avifgpu_acc_add_tile(a, 65, 64, 64, 64, 0, 0, 0, 0, 1, err, sizeof err),
                  AVIFGPU_ERR_INVALID, "add_tile(tile_w>page)");
    expect_status(avifgpu_acc_add_tile(a, 64, 64, 32, 64, 0, 0, 0, 0, 1, err, sizeof err),
                  AVIFGPU_ERR_INVALID, "add_tile(wrong tensor dims)");
    expect_status(avifgpu_acc_add_tile(a, 64, 64, 64, 64, -1, 0, 0, 0, 1, err, sizeof err),
                  AVIFGPU_ERR_INVALID, "add_tile(negative pad)");
    expect_status(avifgpu_acc_add_tile(a, 64, 64, 64, 64, 65, 0, 0, 0, 1, err, sizeof err),
                  AVIFGPU_ERR_INVALID, "add_tile(pad>tile)");
    expect_status(avifgpu_acc_add_tile(a, 64, 64, 64, 64, 0, 0, 0, 0, 2, err, sizeof err),
                  AVIFGPU_ERR_INVALID, "add_tile(is_last=2)");
    // the acc is now failed; every later call must say so
    expect_status(avifgpu_acc_add_tile(a, 64, 64, 64, 64, 0, 0, 0, 0, 1, err, sizeof err),
                  AVIFGPU_ERR_INVALID, "add_tile after failure");
    expect_status(avifgpu_acc_finish_encode(a, 80, 0, 0, 0, nullptr, nullptr, nullptr, err, sizeof err),
                  AVIFGPU_ERR_INVALID, "finish after failure");
    avifgpu_acc_destroy(a);
}

static void test_nonfinite() {
    char err[512];
    printf("error contract: non-finite tensors\n");

    // A NaN inside the CROPPED-AWAY region (the part of the tensor the tile
    // discards) must still reject the whole add_tile: the CPU path scans the
    // full buffer before decoding (OnnxTiler.ContainsNonFinite).
    for (int dtype = 0; dtype <= 1; dtype++) {
        void *a = make_acc(100, 100, 1, 128, 128, dtype);
        const size_t plane = 128 * 128;
        std::vector<uint8_t> host(3 * plane * (dtype == 1 ? 2 : 4), 0);
        // finite everywhere first
        if (dtype == 1) {
            __half *h = (__half *)host.data();
            for (size_t i = 0; i < 3 * plane; i++) h[i] = __half(0.5f);
        } else {
            float *f = (float *)host.data();
            for (size_t i = 0; i < 3 * plane; i++) f[i] = 0.5f;
        }
        // plant a NaN at the very last element of plane 0: row 127, col 127 —
        // outside the 100x100 crop, inside the tensor.
        if (dtype == 1) {
            unsigned short bits = 0x7E00; // NaN
            memcpy(host.data() + 2 * (plane - 1), &bits, 2);
        } else {
            float nan = std::numeric_limits<float>::quiet_NaN();
            memcpy(host.data() + 4 * (plane - 1), &nan, 4);
        }
        cudaMemcpy(avifgpu_acc_output_buffer(a), host.data(), host.size(), cudaMemcpyHostToDevice);
        expect_status(avifgpu_acc_add_tile(a, 100, 100, 128, 128, 0, 0, 0, 0, 1, err, sizeof err),
                      AVIFGPU_ERR_NONFINITE, dtype == 1 ? "nonfinite f16 (cropped padding)"
                                                        : "nonfinite f32 (cropped padding)");
        // and the accumulator is sticky-failed
        expect_status(avifgpu_acc_add_tile(a, 100, 100, 128, 128, 0, 0, 0, 0, 1, err, sizeof err),
                      AVIFGPU_ERR_INVALID, "nonfinite: acc failed");
        avifgpu_acc_destroy(a);
    }

    // A NaN inside the kept region is rejected the same way.
    {
        void *a = make_acc(64, 64, 1, 64, 64, 0);
        float inf = std::numeric_limits<float>::infinity();
        cudaMemcpy(avifgpu_acc_output_buffer(a), &inf, 4, cudaMemcpyHostToDevice); // element 0
        expect_status(avifgpu_acc_add_tile(a, 64, 64, 64, 64, 0, 0, 0, 0, 1, err, sizeof err),
                      AVIFGPU_ERR_NONFINITE, "nonfinite f32 (kept region)");
        avifgpu_acc_destroy(a);
    }
}

static void test_incomplete_page() {
    char err[512];
    printf("error contract: incomplete pages\n");
    void *a = make_acc(64, 64, 1, 64, 64, 0);
    fill_finite(a, 0.25f);
    // one tile, not last-in-row: the row stays open
    expect_status(avifgpu_acc_add_tile(a, 64, 32, 64, 64, 0, 0, 0, 0, 0, err, sizeof err),
                  AVIFGPU_OK, "incomplete: add_tile(open row)");
    expect_status(avifgpu_acc_download_rgb(a, nullptr, 0, err, sizeof err), AVIFGPU_ERR_INVALID,
                  "incomplete: download");
    unsigned char *out = nullptr;
    size_t osz = 0;
    expect_status(avifgpu_acc_finish_encode(a, 80, 0, 0, 0, &out, &osz, nullptr, err, sizeof err),
                  AVIFGPU_ERR_INVALID, "incomplete: finish");
    // inconsistent row: a different height mid-row
    void *b = make_acc(64, 64, 1, 64, 64, 0);
    fill_finite(b, 0.25f);
    expect_status(avifgpu_acc_add_tile(b, 64, 32, 64, 64, 0, 0, 0, 0, 0, err, sizeof err),
                  AVIFGPU_OK, "inconsistent row: first tile");
    expect_status(avifgpu_acc_add_tile(b, 64, 33, 64, 64, 0, 0, 0, 0, 1, err, sizeof err),
                  AVIFGPU_ERR_INVALID, "inconsistent row: second tile");
    avifgpu_acc_destroy(a);
    avifgpu_acc_destroy(b);
}

static void test_finish_args() {
    char err[512];
    printf("error contract: finish_encode arguments\n");
    void *a = make_acc(64, 64, 1, 64, 64, 0);
    fill_finite(a, 0.25f);
    expect_status(avifgpu_acc_add_tile(a, 64, 64, 64, 64, 0, 0, 0, 0, 1, err, sizeof err),
                  AVIFGPU_OK, "finish args: single tile");
    unsigned char *out = nullptr;
    size_t osz = 0;
    expect_status(avifgpu_acc_finish_encode(a, 0, 0, 0, 0, &out, &osz, nullptr, err, sizeof err),
                  AVIFGPU_ERR_INVALID, "finish(quality=0)");
    expect_status(avifgpu_acc_finish_encode(a, 101, 0, 0, 0, &out, &osz, nullptr, err, sizeof err),
                  AVIFGPU_ERR_INVALID, "finish(quality=101)");
    expect_status(avifgpu_acc_finish_encode(a, 80, 2, 0, 0, &out, &osz, nullptr, err, sizeof err),
                  AVIFGPU_ERR_INVALID, "finish(mono=2)");
    expect_status(avifgpu_acc_finish_encode(a, 80, 0, 0, 3, &out, &osz, nullptr, err, sizeof err),
                  AVIFGPU_ERR_INVALID, "finish(palette=3)");
    // download with a too-small host buffer
    std::vector<uint8_t> small(10);
    expect_status(avifgpu_acc_download_rgb(a, small.data(), small.size(), err, sizeof err),
                  AVIFGPU_ERR_INVALID, "download(too small)");
    // a real encode, then double-finish and add-after-finish
    avifgpu_stats stats;
    expect_status(avifgpu_acc_finish_encode(a, 80, 0, 0, 0, &out, &osz, &stats, err, sizeof err),
                  AVIFGPU_OK, "finish(q80)");
    check(out != nullptr && osz > 0, "finish produced bytes");
    check(osz >= 12 && std::memcmp(out + 4, "ftyp", 4) == 0, "output is an AVIF (ftyp)");
    avifgpu_free(out);
    expect_status(avifgpu_acc_finish_encode(a, 80, 0, 0, 0, &out, &osz, nullptr, err, sizeof err),
                  AVIFGPU_ERR_INVALID, "finish twice");
    expect_status(avifgpu_acc_add_tile(a, 64, 64, 64, 64, 0, 0, 0, 0, 1, err, sizeof err),
                  AVIFGPU_ERR_INVALID, "add_tile after finish");
    avifgpu_acc_destroy(a);
}

// One small encode per colour mode: exercises the encoder config, the YUV
// kernels, gp_entropy_gpu and the AVIF mux end to end.
static void test_encode_modes() {
    char err[512];
    printf("encode smoke: 64x64, q80\n");
    const int modes[][3] = {{0, 0, 0}, {1, 0, 0}, {0, 1, 0}, {0, 0, 1}, {0, 0, 2}};
    const char *names[] = {"420", "mono", "444", "420 palette1", "420 palette2"};
    for (int i = 0; i < 5; i++) {
        void *a = make_acc(64, 64, 1, 64, 64, 0);
        fill_finite(a, 0.3f);
        expect_status(avifgpu_acc_add_tile(a, 64, 64, 64, 64, 0, 0, 0, 0, 1, err, sizeof err),
                      AVIFGPU_OK, std::string(names[i]) + ": tile");
        unsigned char *out = nullptr;
        size_t osz = 0;
        expect_status(
            avifgpu_acc_finish_encode(a, 80, modes[i][0], modes[i][1], modes[i][2], &out, &osz,
                                      nullptr, err, sizeof err),
            AVIFGPU_OK, std::string(names[i]) + ": encode");
        check(osz >= 12 && std::memcmp(out + 4, "ftyp", 4) == 0, std::string(names[i]) + ": ftyp");
        avifgpu_free(out);
        avifgpu_acc_destroy(a);
    }
}

// A >= 1 MP page takes the encoder's MAIN preset branch (the small-preset
// branch is what 64x64 exercises); 1024x1024 is the smallest square that
// crosses the CLI's --small-mp 1 MP threshold.
static void test_encode_main_preset() {
    char err[512];
    printf("encode smoke: 1024x1024 (main preset), q60\n");
    void *a = make_acc(1024, 1024, 1, 1024, 1024, 0);
    // deterministic gradient, finite everywhere
    const size_t n = avifgpu_acc_output_buffer_size(a) / 4;
    std::vector<float> host(n);
    for (size_t i = 0; i < n; i++) host[i] = (float)((i % 997) / 996.0);
    cudaMemcpy(avifgpu_acc_output_buffer(a), host.data(), n * 4, cudaMemcpyHostToDevice);
    expect_status(avifgpu_acc_add_tile(a, 1024, 1024, 1024, 1024, 0, 0, 0, 0, 1, err, sizeof err),
                  AVIFGPU_OK, "main preset: tile");
    unsigned char *out = nullptr;
    size_t osz = 0;
    avifgpu_stats stats = {};
    expect_status(avifgpu_acc_finish_encode(a, 60, 0, 0, 0, &out, &osz, &stats, err, sizeof err),
                  AVIFGPU_OK, "main preset: encode");
    check(osz >= 12 && std::memcmp(out + 4, "ftyp", 4) == 0, "main preset: ftyp");
    check(stats.device_bytes > 0, "main preset: stats device_bytes");
    avifgpu_free(out);
    avifgpu_acc_destroy(a);
}

int main() {
    printf("libavifgpu parity harness (ABI v%d)\n", avifgpu_api_version());
    check(avifgpu_api_version() == 1, "api version == 1");

    // Grid parity matrix: every combination of grid shape, dtype, scale and
    // padding profile the CPU tiler can produce, including the uneven-edge
    // cases (last column/row narrower, zero pads at the page edge).
    run_parity_case(256, 256, 2, 1, 1, 256, 256, 16, 0, 101, "1x1 fp32");
    run_parity_case(256, 256, 2, 1, 1, 256, 256, 16, 1, 102, "1x1 fp16");
    run_parity_case(512, 256, 2, 2, 1, 256, 256, 16, 0, 103, "2x1 fp32");
    run_parity_case(512, 256, 2, 2, 1, 256, 256, 16, 1, 104, "2x1 fp16");
    run_parity_case(256, 512, 2, 1, 2, 256, 256, 16, 0, 105, "1x2 fp32");
    run_parity_case(256, 512, 2, 1, 2, 256, 256, 16, 1, 106, "1x2 fp16");
    run_parity_case(512, 512, 2, 2, 2, 256, 256, 16, 0, 107, "2x2 fp32");
    run_parity_case(512, 512, 2, 2, 2, 256, 256, 16, 1, 108, "2x2 fp16");
    run_parity_case(768, 512, 2, 3, 2, 256, 256, 16, 0, 109, "3x2 fp32");
    run_parity_case(768, 512, 2, 3, 2, 256, 256, 16, 1, 110, "3x2 fp16");
    // Uneven pads: page not a multiple of the step, so the last column and
    // row are narrower and carry zero edge pads.
    run_parity_case(600, 400, 2, 3, 2, 256, 256, 16, 0, 111, "uneven 3x2 fp32");
    run_parity_case(600, 400, 2, 3, 2, 256, 256, 16, 1, 112, "uneven 3x2 fp16");
    // Scale 1 and a larger overlap.
    run_parity_case(300, 300, 1, 2, 2, 192, 192, 32, 0, 113, "scale1 2x2 fp32");
    run_parity_case(300, 300, 3, 2, 2, 192, 192, 32, 1, 114, "scale3 2x2 fp16");

    test_invalid_args();
    test_nonfinite();
    test_incomplete_page();
    test_finish_args();
    test_encode_modes();

    printf("\n%d checks, %d failures\n", g_checks, g_failures);
    if (g_failures) {
        printf("PARITY FAILED\n");
        return 1;
    }
    printf("PARITY OK\n");
    return 0;
}