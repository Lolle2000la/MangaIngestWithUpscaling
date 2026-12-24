# native/av1gpu — the on-device AVIF page encoder

`libavifgpu.so` is a thin C-ABI shared library that runs MangaIngestWithUpscaling's
entire AVIF page path **on the GPU**: it takes the ONNX Runtime output tensor(s) the
upscaler already produces, decodes/blends them into the finished page, converts RGB to
YUV, and encodes a single-frame AVIF with [av1gpu](https://github.com/maddog107/av1gpu)
(pinned v0.14.0). It exists so the CUDA image can produce AVIF without a CPU round-trip
through libvips/NetVips, while staying bit-faithful to the CPU tiler so the two paths are
interchangeable.

The managed side (`src/MangaIngestWithUpscaling.Shared/Services/Upscaling/AvifGpu/`)
P/Invokes this library; this directory is everything native.

## Layout

```
native/av1gpu/
  build.sh                 one-shot builder: fetches + patches av1gpu, builds the
                           static libs, compiles the wrapper, emits libavifgpu.so
  wrapper/
    avifgpu.h              the public C ABI (the contract the managed worker codes against)
    avifgpu_internal.h     shared internals (kernel launch declarations)
    avifgpu.cpp            host side: accumulator, blend state machine, encoder glue, C API
    avifgpu_kernels.cu     device kernels: non-finite scan, tile decode, h/v blend, RGB->YUV, probe
  patches/                 the three patches build.sh applies to the pinned av1gpu tree
    0001-shared-cuda-runtime.patch
    0002-memory-pool.patch
    0003-entropy-walk-stack-per-device.patch
  test/
    parity_test.cpp        the parity harness (164 checks) — see "Parity harness" below
  LICENSE                  av1gpu's BSD-2-Clause license (copied verbatim from upstream)
  THIRD_PARTY_NOTICES.md   upstream notices (copied verbatim)
```

## Building

`build.sh` is the only supported build entry point. It is used both locally and by the
`av1gpu-build` stage of `cuda.Dockerfile` / `src/MangaIngestWithUpscaling.RemoteWorker/cuda.Dockerfile`,
which forward `ARG AV1GPU_CUDA_ARCHITECTURES` (default `89`) and `ARG AV1GPU_BUILD_JOBS`
(default `3`) into that stage.

```
build.sh <source-dir> <build-dir> <install-dir>
```

- `<source-dir>` — where the av1gpu tarball is extracted (reused if already extracted+patched).
- `<build-dir>`   — the CMake/Ninja build tree.
- `<install-dir>` — where `libavifgpu.so` is copied (mode `0644`).

What it does, in order:

1. Downloads the pinned av1gpu commit tarball into a cache (`AV1GPU_CACHE_DIR`, default
   `/tmp/av1gpu-cache`) and verifies its SHA-256 against the pin. A mismatch is fatal.
2. Extracts (idempotent) and applies `patches/*.patch` with `patch -p1` (idempotent: a
   patch that is already applied is detected via `patch -R --dry-run` and skipped).
3. Configures + builds the av1gpu static libraries with CMake/Ninja
   (`-DAV1GPU_TESTS=OFF -DAV1GPU_RECON_JOBS=1`).  `AV1GPU_CUDA_ARCHITECTURES` is
   normalized first (spaces/commas/semicolons → the semicolon list CMake wants), and the
   same parsed list drives the kernels' `-gencode` pairs.
4. Compiles `wrapper/avifgpu_kernels.cu` with `nvcc` (one `-gencode` pair per requested
   architecture) and links `wrapper/avifgpu.cpp` + the kernels + the av1gpu static libs
   into `libavifgpu.so` (`-Wl,-soname,libavifgpu.so -Wl,-z,defs`).
5. Copies the result to `<install-dir>` and prints `ldd`.

### Environment

| Variable                    | Default             | Meaning                                                        |
|-----------------------------|---------------------|----------------------------------------------------------------|
| `AV1GPU_CUDA_ARCHITECTURES` | `89`                | CUDA arch list for **both** the av1gpu build and the kernels (separated by spaces, commas or semicolons, e.g. `"80 89"` or `"80,89"`; normalized to the semicolon list CMake wants). |
| `AV1GPU_BUILD_JOBS`         | `3`                 | Parallel compile jobs. `k_recon`'s translation units peak at ~18 GB RSS each, so this is deliberately low. |
| `AV1GPU_CACHE_DIR`          | `/tmp/av1gpu-cache` | Tarball cache.                                                  |
| `CUDA_HOME`                 | `/usr/local/cuda`   | Toolkit root (nvcc, headers, libcudart).                        |

The default architecture `89` (Ada / RTX 2000 Ada / RTX 4090-class) matches the NAS and
the `cuda.Dockerfile` `ARG AV1GPU_CUDA_ARCHITECTURES`. Upstream av1gpu defaults to seven
architectures; we narrow it to keep the build time and image size down.

### Runtime dependencies

`libavifgpu.so` links only against `libcudart.so.13`, `libstdc++.so.6`, `libm`, `libgcc_s`,
`libc`, `libdl`, `libpthread`, `librt` — all present in the `nvidia/cuda:13.5.0-...-runtime-ubuntu24.04`
final image (CUDA runtime + `libstdc++6`). No av1gpu static library is left as a runtime
dependency (they are linked in).

## The C ABI (`wrapper/avifgpu.h`)

`AVIFGPU_ABI_VERSION` is `1`. The managed worker compares `avifgpu_api_version()` against
it at load and treats a mismatch as "unavailable" (never as a probe).

One opaque **accumulator** owns one page:

1. `avifgpu_acc_create(desc, &acc, err, len)` — validates the descriptor and allocates the
   device buffers (ORT output tensor, zeroed page RGB8, non-finite flag). Row/tile/weight
   buffers are grown lazily by the first `add_tile`.
2. The caller binds ONNX Runtime's output tensor to `avifgpu_acc_output_buffer(acc)`
   (device memory, NCHW `[1, 3, tensor_h*scale, tensor_w*scale]`, fp32 or fp16), runs the
   tile, then calls `avifgpu_acc_add_tile(...)` with that tile's geometry. The library scans
   the **whole** tensor for NaN/Inf, decodes the tile's top-left crop to RGB8 with the exact
   CPU semantics, and blends it into the page with the exact `TileBlender` state machine
   (half-sine overlap weights, horizontal row blender then vertical page blender).
3. `avifgpu_acc_finish_encode(acc, quality, mono, yuv444, palette, &out, &size, &stats, err, len)`
   — converts the finished page RGB8 to YUV (the av1gpu CLI's 8-bit path: double coefficients,
   round-to-nearest-even, edge-replicate padding to multiples of 64), encodes with the pinned
   `GpEncoder` at the CLI's defaults, and returns `malloc()`'d AVIF bytes (free with
   `avifgpu_free`).
4. `avifgpu_acc_download_rgb(acc, host, size, err, len)` — fetches the page RGB8 instead, for
   the NetVips/libvips CPU fallback. Stays available after a failed `finish_encode`.
5. `avifgpu_acc_destroy(acc)` — releases everything and trims the device's default CUDA memory
   pool so repeated pages plateau.

Status codes (`avifgpu_status`): `OK=0`, `ERR_INVALID=-1`, `ERR_UNSUPPORTED=-2`,
`ERR_OUT_OF_MEMORY=-3`, `ERR_CUDA=-4` (sticky), `ERR_ENCODE=-5`, `ERR_NONFINITE=-6`. The
error contract is documented in the header: `ERR_UNSUPPORTED` is safe to fall back on before
any work; `ERR_CUDA` is sticky (disable the GPU path); `ERR_NONFINITE` maps to
`NonFiniteModelOutputException`. Any error in `add_tile` marks the accumulator failed: later
calls return `ERR_INVALID` until destroy. In `finish_encode` the argument-validation refusals
(null pointers, bad quality/mono/yuv444/palette, an incomplete page) leave the accumulator
usable — correct the arguments and call again — while its execution and encode errors mark it
failed the same way.

Allocation failures split by owner: wrapper-owned CUDA allocations fail with
`ERR_OUT_OF_MEMORY` (`-3`), while allocation failures inside the upstream encoder
(`GpEncoder::init` / `encode` / `gp_entropy_gpu`) currently return `ERR_ENCODE` (`-5`) — direct
upstream CUDA allocation errors format `CUDA: out of memory at ...`, but lazy table-upload failures
can lose the CUDA error token. Managed callers handle non-CUDA encode failures by downloading the
accumulated RGB for the NetVips fallback rather than treating them as a memory descent.

`page_width`/`page_height` in `avifgpu_acc_desc` are the **final output pixels** (input side ×
`scale`). `tensor_width`/`tensor_height` are the uniform padded *input* tensor dims; every
`add_tile` must pass `tensor_out_w/h == tensor_side * scale`.

`avifgpu_acc_create` splits its refusals by kind: **dimension/limit refusals** return
`ERR_UNSUPPORTED` (safe to fall back on before any work was done) — a page side over
`AVIFGPU_MAX_SIDE` (65536, the encoder's 16-bit sequence-header sides), a page over
`AVIFGPU_MAX_PAGE_PIXELS` (67,108,864 px = 8192x8192 — a device-memory bound, not an AV1
level limit: pages above the AV1 level 6.x MaxPicSize of 35,651,584 px are encoded with
`seq_level_idx 31`, no level constraints, matching the CPU NetVips/libaom path; the
encoded AVIF carries no AVIF profile claim), or a tensor output (`tensor side * scale`) that does not fit an
int (`add_tile`'s `tensor_out_w/h`) or the output buffer's `size_t` allocation.  **Bad
arguments** return `ERR_INVALID` — null pointers, `scale < 1`, a side `< 1`, unknown
`output_dtype`.  `AVIFGPU_MAX_SIDE` caps the *encoded page* sides only: the ORT output
tensor is never coded, so tensor sides may exceed it (bounded only by the int/size_t checks
above).

### Threading and stream ordering

The CUDA primary context is thread-safe, but one accumulator must be used by one thread at a
time (the av1gpu encoder inside is not). `avifgpu_last_error()` is thread-local. Every entry
point calls `cudaSetDevice(desc.device_id)` first.

The accumulator does its device work on a dedicated `cudaStreamNonBlocking` stream. That
choice has one consequence the wrapper must handle explicitly: **the legacy default stream
does not synchronize with a non-blocking stream.** Callers fill the ORT output buffer on their
own stream — typically a `cudaMemcpy` on the legacy default stream, or ONNX Runtime's IoBinding
write. Without an ordering barrier, `add_tile`'s scan/decode kernels (on the non-blocking
stream) could read `tensor_buf` while the caller's host-to-device copy is still in flight — the
synchronous `cudaMemcpy` returns to the host before the DMA lands, and the scan would see stale
bytes from the recycled `cudaMalloc` block (a silent wrong-pixel / missed-NaN race). So
`add_tile` drains the legacy stream (`cudaStreamSynchronize(0)`) before its first kernel touches
the tensor. For the IoBinding path ONNX Runtime's synchronous `Run()` has already drained its
own stream, so the barrier is a no-op there; it is the `cudaMemcpy` path that needs it. The same
asymmetry is handled in reverse in `download_rgb` (which syncs the accumulator stream before its
device-to-host copy) and in `grow_buffer`/`free_acc_buffers` (which drain the accumulator stream
before `cudaFree`, since `cudaFree` does not wait for in-flight stream work).

## Patches

Three small patches are applied to the pinned av1gpu tree (v0.14.0, commit
`a35d0d135228bc6bbfaf1135b0907fe8d87260df`). Each is idempotent.

- **`0001-shared-cuda-runtime.patch`** — switches the av1gpu CUDA runtime from static to
  shared (`CMAKE_CUDA_RUNTIME_LIBRARY` Static → Shared, and the five `cudart_static`
  references → `cudart`). A static runtime would bloat `libavifgpu.so` and risk symbol
  collisions with the ONNX Runtime CUDA runtime already loaded in the same process; the
  shared `libcudart.so.13` is present in the runtime image anyway.
- **`0002-memory-pool.patch`** — removes av1gpu's `UINT64_MAX` release-threshold block on
  its device memory pool. Left in place, the pool would never release memory back, so
  repeated pages would grow without bound. The wrapper trims the pool explicitly on
  `destroy` (`cudaDeviceGetDefaultMemPool` + `cudaMemPoolTrimTo(pool, 0)`), which is the
  controlled point for plateauing.
- **`0003-entropy-walk-stack-per-device.patch`** — changes the entropy coder's
  `ensure_walk_stack` from a `std::once_flag` (initialized once, on whatever device first
  ran it) to a check-and-raise of the *current* device on every call, mirroring the
  idiom already used in av1gpu's `batch.cpp:340`. The `once_flag` would allocate the
  walk stack on device 0 and then reuse it on other devices, which is wrong for
  multi-device runs.

## Parity harness

`test/parity_test.cpp` is the correctness gate. It embeds CPU references — `RefBlender`
(a verbatim port of `TileBlender.AddTile`), `RefDecode` (the float16/float32 → byte LUT
semantics), the `OnnxTiler.AutoSplit` geometry planner, and imageio.cpp's 8-bit RGB→YUV
path — and drives the wrapper through **164 checks** comparing device output to the
reference byte-for-byte:

- accumulation parity across grids `1x1, 2x1, 1x2, 2x2, 3x2`, uneven pads, scales 1/2/3,
  fp16 and fp32;
- the error contract (invalid create/add/finish args, the create dimension/limit split —
  `ERR_UNSUPPORTED` for over-cap dimensions, `ERR_INVALID` for bad arguments, a 40 MP page
  accepted, a page at the exact pixel cap accepted and an over-cap page beside it rejected,
  tensor sides above `AVIFGPU_MAX_SIDE` accepted, non-finite in cropped padding and in the
  kept region, incomplete page, inconsistent row, double finish, add-after-finish,
  download-too-small);
- the YUV kernels bit-exactly on an odd-dimensioned pattern with clamp-boundary patches
  (coefficients, round-to-nearest-even, the 4:2:0 two-stage average of *rounded* samples,
  edge replication, Cb/Cr roles — a swap or a wrong coefficient fails here, where an
  end-to-end PSNR check would only see it as noise);
- encode smokes (64x64 in five modes incl. mono/4:4:4/palette, a 1024x1024 main-preset
  page with stats and size-sanity checks, the three chroma modes of a pattern page
  producing three *different* AVIFs, size sanity bounds);
- a decode round-trip when `avifdec` (libavif-tools) is on PATH: the AVIF decodes back to
  YUV planes that PSNR-match the reference (Y ≥ 30 dB), the asymmetric U~Cb / V~Cr checks
  pin the chroma roles, the mono encode's plane is the page luma, and the coded CICP is
  av1core's default (BT.709 primaries / sRGB / BT.601 matrix — what the CLI's lossy PNG
  path codes too).  Absent `avifdec`, the decode checks are skipped with a notice.

This is a **GPU development harness, not a CI gate**: it needs a CUDA device the kernels
have an image for (`avifgpu_probe` reports `ERR_UNSUPPORTED` otherwise — a build for other
architectures is the normal way to see that), and the decode checks need `avifdec`
(optional).  The harness must be compiled with `-ffp-contract=off` (the reference uses
plain float arithmetic; host FMA contraction would diverge from the wrapper's explicit
`__f*_rn` intrinsics). `build.sh` does not build the harness — build it against the
installed `libavifgpu.so`:

```sh
# after build.sh has produced <install-dir>/libavifgpu.so
g++ -O2 -std=c++17 -ffp-contract=off \
    test/parity_test.cpp \
    -I wrapper -I "$CUDA_HOME/include" \
    -L <install-dir> -lavifgpu -Wl,-rpath,<install-dir> \
    -L "$CUDA_HOME/lib64" -lcudart -lpthread -ldl \
    -o parity_test

./parity_test        # prints "164 checks, 0 failures" + "PARITY OK" on success
```
