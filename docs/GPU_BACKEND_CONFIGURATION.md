# GPU Backend Configuration & Docker Flavors

> For a complete overview of all upscaler settings in one place, see
> [Upscaler Configuration](UPSCALER_CONFIGURATION.md).

MangaIngestWithUpscaling uses a pure C# machine learning inference engine powered by **Microsoft.ML.OnnxRuntime**. There is no Python environment, no PyTorch virtual environment, and no runtime pip wheel downloads required.

Hardware acceleration is achieved through native ONNX **Execution Providers (EP)** packaged inside two dedicated Docker images:

---

## Docker Image Flavors

| Image Tag | Execution Provider | Architectures | Target Hardware | Requirements | Pre-configured `PreferredGpuBackend` |
|---|---|---|---|---|---|
| `:latest` / `:latest-dev` | **WebGPU** (Vulkan via Mesa RADV / ANV) + CPU fallback | `linux/amd64`, `linux/arm64` | AMD Radeon (RX 5000/6000/7000/9000), Intel Arc / Iris Xe, CPU fallback | Host GPU device access (`/dev/dri`) | `WebGPU` *(built-in default)* |
| `:latest-cuda` / `:latest-dev-cuda` | **CUDA** | `linux/amd64` only | NVIDIA GeForce GTX/RTX, Quadro, Tesla | NVIDIA driver + `nvidia-container-toolkit` | `CUDA` *(built-in default)* |

Both flavor tags are published for both the main web application (`manga-ingest-with-upscaling`) and the standalone remote worker (`manga-ingest-with-upscaling-remote-worker`). Each container image already has `Ingest_Upscaler__PreferredGpuBackend` pre-set to its matching provider, so you do not need to configure it in Docker Compose unless overriding it.

The WebGPU image is published for `linux/amd64` and `linux/arm64`, and the `:latest`/`:latest-dev` manifest carries both, so an arm64 host pulls the right one automatically. The CUDA image is `linux/amd64` only, and that is not an oversight: `Microsoft.ML.OnnxRuntime.Gpu` 1.29.0 ships its native payload for `linux-x64` only, so an arm64 publish of that flavour **succeeds** and then contains neither `libonnxruntime.so` nor a CUDA provider — a failure that surfaces at the first inference rather than at build time. Microsoft does publish an official aarch64 CUDA build, but only as the Python `onnxruntime-gpu` wheel (since 1.29.0), which the .NET package cannot consume. An arm64 host therefore gets the WebGPU image and its CPU fallback; arm64 *with* CUDA means NVIDIA Grace/SBSA hardware, and that case is waiting on the upstream .NET package rather than on anything here.

The `:latest` default changed from CUDA to WebGPU with the ONNX migration, and the CUDA image moved to CUDA 13.4. See [Upgrading to the ONNX engine](UPGRADE_NOTES_ONNX_MIGRATION.md) if you are coming from a PyTorch release.

---

## Configuration

Upscaler hardware settings can be configured via environment variables or `appsettings.json`:

### `PreferredGpuBackend`

Controls which execution provider is attempted:

| Value | Description |
|---|---|
| `Auto` *(default)* | Automatically selects the best available accelerator for your image and platform (CUDA → WebGPU → CPU on Linux, WebGPU → DirectML → CUDA on Windows) |
| `WebGPU` | Universal GPU accelerator — Mesa RADV/ANV on Linux, Metal on macOS, Direct3D 12 on Windows (the primary path on `:latest`) |
| `CUDA` | NVIDIA — CUDA (in `:latest-cuda`) |
| `DirectML` | Windows — DirectX 12 machine learning execution provider |
| `OpenVINO` | Intel — OpenVINO execution provider |
| `MIGraphX` | AMD — MIGraphX execution provider (needs a build that ships the EP) |
| `CPU` | CPU-only fallback |

`CUDA`, `OpenVINO`, `MIGraphX` and `DirectML` are only selectable when the ONNX Runtime build ships
them; the default `:latest` image (the CPU/WebGPU build) ships none of them, so selecting one there
falls back to CPU (`:latest-cuda` is the build that ships CUDA). `ROCm`, `ROCm_GFX120X` and `XPU` are
accepted as legacy aliases and are treated as `WebGPU`, and `CUDA_12_8` as `CUDA` — on AMD cards the
ROCm EP could not compile the transformer models at all, so WebGPU is the path that works.

A provider that attaches cleanly can still be unable to run the models: it passes the 256 px probe and
fails on a real page — a kernel it does not implement at the operating shape, a driver bug. When every
candidate model fails that way, the engine abandons the provider **once for the process** and retries the
page on the next one in the order above, logging which provider it left and which it moved to. Without
that the chapter would be stuck for good: the per-model verdicts are stored per device fingerprint,
which includes the provider, so a later run lands on the same provider and the same verdicts. The
demotion is one-way and only fires when nothing in the ladder could run — a single broken *model* is
handled by trying the next candidate model instead, and a memory failure is a retryable page failure,
not a provider verdict.

Environment variable:
```bash
export Ingest_Upscaler__PreferredGpuBackend=Auto
```

### `SelectedDeviceIndex`

Index of the device to use:
- `0`: CPU
- `1`: First GPU (default)
- `2`: Second GPU (for multi-GPU systems)

Environment variable:
```bash
export Ingest_Upscaler__SelectedDeviceIndex=1
```

### `UseFp16`

Enables half-precision (FP16) inference:
- *(unset / null, default)*: Automatically detects hardware capability (enabled for modern GPUs, disabled on CPU or unsupported hardware)
- `true`: Forces half-precision FP16 models
- `false`: Forces single-precision FP32 models

Environment variable:
```bash
export Ingest_Upscaler__UseFp16=true
```

### `UseCPU`

Forces CPU execution regardless of hardware:
- `false` *(default)*
- `true`: Skips all GPU execution providers and uses CPU

Environment variable:
```bash
export Ingest_Upscaler__UseCPU=false
```

### `CudaPreferNhwc`

Controls the `prefer_nhwc` option passed to the CUDA execution provider:

- `true` *(default)*: `prefer_nhwc=1` — cuDNN convolution kernels run in NHWC layout; measured ~24–26% lower wall time and ~30% lower peak VRAM (15.0→10.5–10.9 GiB) on an RTX 5070 Ti with the FP16 upscaler.
- `false`: `prefer_nhwc=0` — the cuDNN NCHW default, preserving exact prior numerics.

This is a real numerical change from cuDNN's NHWC kernels, not only a speed-up: outputs are
structurally valid (same dimensions, format and page count) but decoded pixels differ slightly
from `prefer_nhwc=0` — measured PSNR 47.35 dB, MSE 1.196, max abs difference 76 against an
identical control. Set it to `false` only if exact prior numerics are required. Only the CUDA
backend is affected; the resolved value is part of the engine identity and the device-memory
calibration fingerprint, so switching re-spools chapters and re-calibrates device memory.

Environment variable:
```bash
export Ingest_Upscaler__CudaPreferNhwc=true
```

---

## Docker Compose Examples

### Universal Image (AMD Radeon / Intel / CPU)

The standard `:latest` image accelerates inference via WebGPU / Vulkan on AMD Radeon and Intel GPUs, with clean CPU fallback if no GPU is available. `PreferredGpuBackend` defaults to `WebGPU` inside this container:

```yaml
services:
  mangaingestwithupscaling:
    image: ghcr.io/lolle2000la/manga-ingest-with-upscaling:latest
    restart: unless-stopped
    environment:
      TZ: Europe/Berlin
      Ingest_Upscaler__SelectedDeviceIndex: 1
      Ingest_Upscaler__UseFp16: true
    volumes:
      - /path/to/store/appdata:/data
      - /path/to/store/models:/models
      - /path/to/ingest:/ingest
      - /path/to/target:/target
    ports:
      - 8080:8080
      - 8081:8081
    devices:
      - /dev/dri # GPU access for Vulkan (Mesa RADV / ANV)
```

`devices: - /dev/dri` is **required, not optional**: Compose has no "map it if it exists", so on a
host without a render node (a CPU-only NAS) a missing `/dev/dri` aborts `docker compose up` before
the container starts — the CPU fallback in the app cannot help. Merge the tracked
[`docker-compose.cpu-only.yml`](../docker-compose.cpu-only.yml) override to drop the mapping
(`docker compose -f docker-compose.yml -f docker-compose.cpu-only.yml up`), comment the mapping out,
or run the remote-only service in the tracked `docker-compose.yml`, which has no device mapping.

### NVIDIA GPU (CUDA)

Use the `:latest-cuda` (or `:latest-dev-cuda`) image for native NVIDIA CUDA acceleration. `PreferredGpuBackend` defaults to `CUDA` inside this container:

```yaml
services:
  mangaingestwithupscaling:
    image: ghcr.io/lolle2000la/manga-ingest-with-upscaling:latest-cuda
    restart: unless-stopped
    environment:
      TZ: Europe/Berlin
      Ingest_Upscaler__SelectedDeviceIndex: 1
      Ingest_Upscaler__UseFp16: true
    volumes:
      - /path/to/store/appdata:/data
      - /path/to/store/models:/models
      - /path/to/ingest:/ingest
      - /path/to/target:/target
    ports:
      - 8080:8080
    deploy:
      resources:
        reservations:
          devices:
            - driver: nvidia
              count: 1
              capabilities: [gpu]
```

---

## Automatic Fallback & Troubleshooting

If a configured execution provider cannot be initialized (for instance, if drivers are missing or incompatible), the application will:
1. Log a descriptive warning explaining why the accelerator failed to initialize.
2. Automatically fall back to CPU execution.
3. Continue processing tasks without crashing or dropping jobs.

### Black pages

**Symptom:** a page that is coloured in the source comes out of the upscaler entirely black.

**Cause:** every execution provider can run the conv models (all `*_ESRGAN_*`, `*_SPAN_*`), but the WebGPU EP has no kernels for the transformer architectures. Instead of reporting a missing kernel it returns a tensor of NaN for the whole page, and the fp16 output table turns each NaN into a `0` byte — a black page. Affected models: `4x_IllustrationJaNai_*FDAT_M*`, `*FDAT_XL*`, `*DAT2*` and `*HAT_L*`. The same files run correctly on CPU, on CUDA and on DirectML, so the symptom is backend-specific, not a corrupt download.
A page reaches one of those models when `IsGrayscale` classifies it as colour. A manga page with a single coloured panel, or a cover, picks the `IllustrationJaNai_*` family; a fully grayscale page picks `MangaJaNai_*` and is unaffected.

The grayscale classifier is deliberately lenient. It reports grayscale when the largest per-pixel difference between the first three bands is at most `2`, or at most `25` while the mean difference is at most `0.5`; that second rule exists to absorb JPEG chroma noise and paper tint in scanned manga, which a genuinely grey page can still show. The consequence is that a page classified as grayscale is written as monochrome out of the first band only, so a faintly tinted colour page — a flat sepia or blue wash whose divergence stays under those thresholds — loses its tint in the output.

**What the app does:** before a page is upscaled, each candidate model in the preference order is given a 256×256 tile through the real tiling path. A model whose output is not finite records **no** permanent verdict: the candidate loop moves to the next model for that page, and the 256 px probe is paid again on every later page for as long as the model keeps returning non-finite output. A provider failure that is not a device or memory fault is likewise not condemned on a single sighting — it latches into a process-lifetime "unusable on this device" verdict only once it recurs for the same model and scale — while a geometry or contract mismatch (an output at the wrong scale, a file the runtime cannot load) is deterministic and latches immediately; a device or memory fault never latches. Each tile of the page is still checked, because a few models only fail above a certain tile size. If no candidate works, the page fails loudly instead of being written black.

**The fix for this platform:** the same mechanism falls back to the *fp32 copy* of the same model. The 4x IllustrationJaNai transformer models ship twice, as an fp16 and an fp32 archive, and on WebGPU both are installed — the fp16 files keep their names, the fp32 ones gain a `_fp32` suffix (`4x_IllustrationJaNai_V3detail_FDAT_M_40k_fp16.onnx` → `…_40k_fp32.onnx`). The smaller fp16 file is preferred wherever it runs; on a device where it does not, the fp32 copy takes over at the same architecture, so a colour page is upscaled by `4x_IllustrationJaNai_V3detail_FDAT_M_40k_fp32.onnx` instead of falling back to an older ESRGAN. Everything the fp32 model costs is in the tile planner, which reads the precision off the session and halves the grid accordingly.

Two consequences of the doubled install:

- The models directory holds both precisions once WebGPU is the provider, roughly 0.8 GB plus 1.2 GB. Only the colour families need the fp32 copy in practice — all `MangaJaNai_*` models are conv nets and run in fp16 — but the rule is uniform so a future transformer in that set is covered too.
- The naming is taken from the archive, so a file that the release left in fp16 keeps its `_fp16` name *inside* the fp32 package and therefore ends up as `…_fp32.onnx` while still being fp16 (`2x_IllustrationJaNai_V3detail_SPAN_S_40k_fp32.onnx` is the known one). It is never selected: the fp16 original of that model runs on WebGPU, so the fallback is not reached.

**What you can do:**
- Nothing, if the warning is acceptable — colour pages are still upscaled, just by an older model.
- Set `Upscaler:PreferredGpuBackend` to a provider that has the kernels (`CPU` for correctness regardless of speed, or `CUDA` on an NVIDIA card).
- Run the upscaling on the [remote worker](./REMOTE_WORKER.md) on a machine whose accelerator can run those models, and set `Upscaler:RemoteOnly`.

The warning that names the rejected model looks like this:

```
Model 4x_IllustrationJaNai_V3detail_FDAT_M_40k_fp16.onnx produced non-finite output on device 0 with the WebGPU execution provider, so it would have written a black page. Trying the next model.
```

