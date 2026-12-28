# Upscaler Configuration

This page is the single reference for all upscaler settings.
Because the expected primary deployment is via **Docker / docker-compose**, every setting is shown
first as an **environment variable** and then as the equivalent `appsettings.json` key.

> **See also:** detailed deep-dives in
> [GPU Backend Configuration](GPU_BACKEND_CONFIGURATION.md) ·
> [Upscaling Memory Model](UPSCALING_MEMORY_MODEL.md) ·
> [Image Format Conversion](IMAGE_FORMAT_CONVERSION.md) ·
> [Smart Downscale](SMART_DOWNSCALE.md) ·
> [Upscaling Timeout](UPSCALING_TIMEOUT.md) ·
> [Remote-Only Variant](REMOTE_ONLY_VARIANT.md)

---

## Quick-start docker-compose snippets

### NVIDIA GPU (CUDA)

```yaml
services:
  mangaingestwithupscaling:
    image: ghcr.io/lolle2000la/manga-ingest-with-upscaling:latest-cuda
    restart: unless-stopped
    environment:
      TZ: Europe/Berlin                              # your timezone
      Ingest_Upscaler__UseFp16: "true"              # recommended for modern GPUs
      Ingest_Upscaler__SelectedDeviceIndex: "1"     # device index (0 = CPU, 1 = first GPU)
    volumes:
      - ./data:/data       # database and logs
      - ./models:/models   # upscaling models
      - ./ingest:/ingest
      - ./library:/library
    ports:
      - "8080:8080"
    deploy:
      resources:
        reservations:
          devices:
            - driver: nvidia
              count: 1
              capabilities: [gpu]
```

### Universal (AMD Radeon / Intel / CPU)

```yaml
services:
  mangaingestwithupscaling:
    image: ghcr.io/lolle2000la/manga-ingest-with-upscaling:latest
    restart: unless-stopped
    environment:
      Ingest_Upscaler__UseFp16: "true"
      Ingest_Upscaler__SelectedDeviceIndex: "1"
    devices:
      - /dev/dri # GPU access for Vulkan (Mesa RADV / ANV)
```

### CPU-only (no GPU)

```yaml
    environment:
      Ingest_Upscaler__UseCPU: "true"
```

### Remote-only (delegate all upscaling to a remote worker)

```yaml
    environment:
      Ingest_Upscaler__RemoteOnly: "true"
    ports:
      - "8080:8080"
      - "8081:8081"   # gRPC — remote workers connect here
```

---

## Complete settings reference

The environment variable for each setting follows the ASP.NET Core convention:
`Ingest_Upscaler__<PropertyName>` (double underscore between segments).

### GPU & hardware settings

| Setting | ENV variable | Default | Description |
|---|---|---|---|
| `PreferredGpuBackend` | `Ingest_Upscaler__PreferredGpuBackend` | `Auto` | Which GPU execution provider to use. See [values](#preferredgpubackend-values). |
| `CudaPreferNhwc` | `Ingest_Upscaler__CudaPreferNhwc` | `true` | On the CUDA backend, passes `prefer_nhwc` to the CUDA execution provider (`1` when true, `0` when false — always explicit). The default NHWC cuDNN kernels measured ~24–26% lower wall time and ~30% lower peak VRAM (15.0→10.5–10.9 GiB) on an RTX 5070 Ti. This is a real numerical change: decoded pixels differ slightly from `prefer_nhwc=0` (measured PSNR 47.35 dB, MSE 1.196, max abs difference 76; output dimensions/format are unchanged). Set to `false` only if exact prior numerics are required. Other backends ignore it; the resolved value is part of the engine identity and the device-memory calibration fingerprint, so switching re-spools and re-calibrates. See [CUDA NHWC preference](#cuda-nhwc-preference). |
| `SelectedDeviceIndex` | `Ingest_Upscaler__SelectedDeviceIndex` | `1` | Device index: `0` selects CPU, `1` is the first GPU, `2` the second, and so on. The index is resolved against the *Vulkan* device list for the memory budget and against the execution provider's own list for inference, which agree on a single-GPU host; see the known limitation in [Upscaling Memory Model](UPSCALING_MEMORY_MODEL.md). |
| `UseFp16` | `Ingest_Upscaler__UseFp16` | *(auto)* | Use half-precision (FP16) inference. Defaults to auto-detecting hardware capabilities (enabled on modern GPUs, disabled on CPU or unsupported hardware). Set to `true` or `false` to override. It decides which precision copy the engine *runs*, not only which copies are downloaded: with it switched off, an installed fp32 copy is preferred over the fp16 one (and the engine identity records that precision, so two workers cannot disagree about it). With `Auto`/`true` on the WebGPU provider, the fp32 copies of the models are downloaded alongside the fp16 ones as a fallback for the architectures WebGPU cannot run in fp16 — see [GPU Backend Configuration](GPU_BACKEND_CONFIGURATION.md#black-pages). |
| `UseCPU` | `Ingest_Upscaler__UseCPU` | `false` | Force CPU inference even when a GPU is available. |
| `TileSize` | `Ingest_Upscaler__TileSize` | `0` | Tile size in pixels for ONNX inference. `0` = plan the grid from the model's activation footprint and the VRAM budget (default — see [Upscaling Memory Model](UPSCALING_MEMORY_MODEL.md)); `> 0` = manual maximum tile size, which must be at least `64` px because the blend region alone needs `32` px and the grid can shrink the tiles below the bound; `-1` = force single pass (no tiling). |
| `MaxCachedSessions` | `Ingest_Upscaler__MaxCachedSessions` | `0` | Maximum number of upscale sessions the cache keeps resident, keyed by (model, padded tile shape); the detector's and calibrator's sessions live in a separate namespace and are not counted. `0` = automatic: `3` on CUDA, `1` on every other resolved backend. An explicit `1`–`8` is honoured on CUDA and clamped to `1` elsewhere; anything outside `0`–`8` fails startup validation. Every resident session holds its own arena, so the cache trades device memory for fewer session rebuilds when pages alternate shape or model. Eviction is least-recently-used, skips leased entries, and consults advisory next-use hints when present (no upcoming use first, then the farthest next-use, LRU tiebreak); hints are cleared and the hint epoch bumped on cache invalidation/release, backend demotion, capacity change and disposal. On top of that capacity eviction, idle least-recently-used entries are also partially evicted synchronously to make room for the GPU AVIF encoder's reserved headroom when live free VRAM falls short (see [AVIF encoder](#avif-encoder)); leased and protected-planned entries are never evicted, and if free remains below the need after maximal eviction the page falls back to the CPU tiler with NetVips. Out-of-memory descent and the chapter boundary release everything regardless. |
| `PreloadSessions` | `Ingest_Upscaler__PreloadSessions` | `false` | Optional best-effort preloading of an upcoming upscale session from the engine's observed next-use hints, hiding session rebuilds behind the previous page's work. Only active on CUDA with an effective `MaxCachedSessions` above `1`; one preload runs at a time, builds outside the cache lock and never delays a foreground acquire. It only uses a free or evictable unhinted slot (never evicts hinted or leased sessions) and is skipped when measured VRAM slack is unknown or insufficient. Cancellable; a preload failure never fails inference. |
| `MemoryBudgetBytes` | `Ingest_Upscaler__MemoryBudgetBytes` | *(unset)* | VRAM memory budget for tile estimation, as a byte count or a size string (`4GiB`, `12288MiB`, `4294967296`). Unset means auto-detect free VRAM (default); a value that cannot be parsed fails startup. |
| `VramUtilizationFraction` | `Ingest_Upscaler__VramUtilizationFraction` | *(unset)* | Fraction of free VRAM to budget when auto-detecting. Unset (or exactly `0`) means adaptive (~97% headless, ~95% with a desktop attached); a positive value must be at least `0.1` (the computed budget is clamped to that floor, so a smaller fraction is rejected at startup rather than applied as `0.1`). Set `1.0` on a dedicated host. Used for the tile budget *and* the memory benchmark, so it also caps what the benchmark may allocate. |
| `VramSafetyMarginBytes` | `Ingest_Upscaler__VramSafetyMarginBytes` | *(unset)* | Safety margin subtracted from free VRAM, as a byte count or a size string (`512MiB`, `1.5 GiB`). Unset means automatic (256 MiB headless, 1.5–3.0 GiB with a desktop attached). A value that cannot be parsed fails startup. |
| `VramExclusiveThresholdBytes` | `Ingest_Upscaler__VramExclusiveThresholdBytes` | `350 MiB` | Usage at or below which the card is treated as quasi-exclusive (minimal 256 MiB reserve), as a byte count or a size string (`700MiB`, `1 GiB`). Raise it when another process reliably shares the GPU but stays bounded — e.g. a video transcoder holding 700 MiB: at `1GiB` the budget again treats the card as exclusive. A value that cannot be parsed fails startup, like the other size settings; the default applies only while the setting is unset. See [Upscaling Memory Model](UPSCALING_MEMORY_MODEL.md). |
| `RecalibrateDeviceMemory` | `Ingest_Upscaler__RecalibrateDeviceMemory` | `false` | Force the one-off per-device memory benchmark to run again on the next upscale. Normally unnecessary: the benchmark runs automatically the first time a device is seen and is cached in `device-memory-profile.json` next to the models. See [Upscaling Memory Model](UPSCALING_MEMORY_MODEL.md#6-per-model-calibration-per-device). |
| `AvifEncoder` | `Ingest_Upscaler__AvifEncoder` | `Auto` | Which encoder writes the AVIF file. See [AVIF encoder](#avif-encoder). Set by name — a numeric value that names no encoder fails startup. |
| `AvifGpuChroma` | `Ingest_Upscaler__AvifGpuChroma` | `Auto` | Chroma subsampling the GPU AVIF encoder writes for a colour page: `Auto`/`Yuv444` = 4:4:4, `Yuv420` = 4:2:0. Grayscale pages are always encoded mono (YUV400). Set by name. |

#### AVIF encoder

Only AVIF pages are affected; every other format uses the libvips writer regardless of these settings.

| `AvifEncoder` value | Behaviour |
|---|---|
| `Auto` (default) | GPU encoder (`av1gpu`) for AVIF pages when the page resolves to the CUDA backend, the native library probes OK on that device, and the page fits the encoder's limits (65536 px per side, 67,108,864 output pixels — 8192x8192); otherwise the NetVips/libvips writer. |
| `NetVips` | Always encodes on the CPU (libvips/AV1); never touches the GPU encoder. |
| `Av1Gpu` | Asks for the GPU encoder; when it cannot be used (not CUDA, probe failure, page too large), logs one warning and falls back to NetVips so pages keep being produced. |

The 67,108,864-pixel cap is a device-memory bound rather than an AV1 level limit: pages above the AV1 level 6.x MaxPicSize of 35,651,584 px (e.g. 5704x8192 = 46.7 MP) are still encoded on the GPU with `seq_level_idx 31` (maximum parameters, no level constraints), matching the CPU NetVips/libaom output; the encoded AVIF carries no AVIF profile claim, and decoders that enforce AV1 level limits may reject such pages.

The GPU path accumulates every tile's inference output in device memory and encodes the page on the GPU inside the inference lease; a setup failure before the first tile retries the whole page on the CPU tiler, an encode failure after a complete page re-encodes the downloaded RGB with NetVips, an out-of-memory joins the existing halve-and-retry descent, a memory failure with live free VRAM still short of the encode need falls back to the CPU tiler, and a CUDA fault from the encoder disables the GPU path for the rest of the process (pages fall back to NetVips; the session itself is not condemned — an encoder failure is never read as a model fault). While the GPU path is active, a size-aware reservation of its GPU encode need is taken out of the page's inference budget so the tile planner does not size tiles against memory the encoder already owns: a floor of 1280 MiB, otherwise ~512 MiB + 32 B per output pixel for tiled splits and ~256 MiB + 53 B per output pixel for whole-page 1×1 splits, plus a 256 MiB safety margin (measured isolated peaks: ~1.83 GiB at 46.7 MP and ~2.43 GiB at 67.1 MP tiled, ~2.5/3.5 GiB whole-page). The planner may be replanned once under the whole-page reservation when the first plan is 1×1 (conservative when that replan splits). Proactive eviction runs before acquiring the page's session: live NVML free VRAM is checked against the encoder estimate plus 256 MiB headroom plus the planned session's predicted tile peak when the planned variant is not already resident (a resident planned variant allocates nothing new and needs only the estimate plus headroom), and when free is below that need, idle least-recently-used upscale-namespace sessions are evicted synchronously (hint-aware order: unhinted first, then the farthest next-use, LRU tiebreak; leased, protected-planned and detector/calibrator default-namespace sessions are never touched; the floor is the resident planned session when present and counts it, otherwise 0; the `MaxCachedSessions=1` single-session path has no upscale-namespace entries to evict) until free suffices or nothing remains to evict. When the initial NVML read is unavailable or fails, proactive eviction is skipped and the page continues on the GPU path as before; a free-memory re-read that fails after an eviction is treated as insufficient and the page falls back to the CPU tiler. If free remains below the need after maximal eviction, the page falls back to the CPU tiler with the NetVips writer and logs a one-shot warning instead of attempting the GPU encode. Reactive backstop: on GPU AVIF memory pressure the engine gets one same-split retry only when the post-eviction NVML reading reaches the encode need and either something was evicted or the pre-eviction reading (when readable) was short (or, when the post-eviction NVML read fails, only when something was evicted); if post-eviction free is still below the need — including after that retry fails — the page falls back to the CPU tiler and NetVips instead of halving to a failed floor, and otherwise it falls through to the existing halve-tile/full-flush descent. The need is the encode estimate plus 256 MiB headroom plus the planned session's peak when that session is not already resident; a 12 GB card meets it for a 46.7 MP tiled page (encode estimate ~2.2 GiB) when idle sessions can be evicted or the resident session leaves room, and otherwise the page falls back cleanly to the CPU tiler. Native limitation: wrapper-owned CUDA allocation failures map to out-of-memory and join the descent, while allocation failures inside the upstream encoder (`GpEncoder::init`/`encode`/`gp_entropy_gpu`) surface as `AVIFGPU_ERR_ENCODE` and take the existing accumulated-RGB NetVips fallback (not a memory descent); lazy table-upload failures can lose the CUDA error token. The native library (`libavifgpu`) is optional: the CUDA images ship a prebuilt portable release asset built from the `native/av1gpu` submodule ([MangaIngestWithUpscaling.AvifGpu](https://github.com/Lolle2000la/MangaIngestWithUpscaling.AvifGpu)) and pinned by SHA-256 in both CUDA Dockerfiles, and a host without it simply never qualifies for the GPU path.

Both `AvifEncoder` and `AvifGpuChroma` are hashed into `EngineIdentity.ForUpscaler` as configured values (they are worker-local settings not sent in the job request, and they change the encoded bytes), so changing either invalidates existing spools and two workers *configured* differently do not share a chapter. The hash is conservative: it applies across every output format and encoder path (changing these settings for a WebP/PNG/JPG job or a NetVips worker also invalidates its spool). The runtime resolution of `Auto` is not separately hashed — a worker without the native `libavifgpu` library, a page that exceeds the encoder's size limits, or a worker after the sticky CUDA encoder fault can fall back to NetVips per page under the same configured identity (a config-level limitation like the auto tile plan).

#### `PreferredGpuBackend` values

| Value | Backend |
|---|---|
| `Auto` | Select best available execution provider automatically (default) |
| `WebGPU` | Universal GPU accelerator — Vulkan (Mesa RADV/ANV on Linux), Metal (macOS), D3D12 (Windows) |
| `CUDA` | NVIDIA — CUDA |
| `DirectML` | Windows — DirectX 12 machine learning execution provider |
| `OpenVINO` | Intel — OpenVINO execution provider |
| `MIGraphX` | AMD — MIGraphX execution provider |
| `CPU` | CPU-only fallback |

#### CUDA NHWC preference

`CudaPreferNhwc` (default `true`) configures the CUDA execution provider with `prefer_nhwc=1`,
letting cuDNN run its convolution kernels in NHWC layout; `false` passes `prefer_nhwc=0` (the
cuDNN default) so the previous numerics are reproduced exactly. Passing the option explicitly in
both directions keeps a session's numerics and memory footprint independent of the cuDNN default.

Measured on an RTX 5070 Ti with the FP16 upscaler: ~24–26% lower wall time (355→269 s and
168→128 s) and ~30% lower peak VRAM (15.0→10.5–10.9 GiB), stable across the two workloads.
Outputs remain structurally valid (same dimensions, format and page count), but decoded pixels
are **not** bit-identical to `prefer_nhwc=0`: measured PSNR 47.35 dB, MSE 1.196, max abs
difference 76 against an identical control. Disable the setting only if exact prior numerics are
required.

The resolved boolean is hashed into both the engine identity and the device-memory calibration
fingerprint, so switching between `true` and `false` invalidates existing chapter spools and
re-runs device-memory calibration (observed peaks and per-model profiles are not reused across
values), and two workers configured with different values never share a chapter.

### Storage settings

| Setting | ENV variable | Default | Description |
|---|---|---|---|
| `ModelsDirectory` | `Ingest_Upscaler__ModelsDirectory` | `/models/MangaJaNai` (Docker) | Directory where upscaling models are stored. |

#### Model integrity and the verification marker

Every downloaded model package is verified against the SHA-256 hashes pinned in the application, and a
marker file `.verified_<zipHash>` is written next to the models once that verification passes. The
marker does **not** mean "trust these files blindly": it stores each model file's size and last-write
time, and on every startup those fingerprints are compared with the files on disk.

- **Files unchanged** (size and mtime match the marker): the SHA-256 pass is skipped, so a models
  directory holding several gigabytes does not get re-hashed on every start.
- **Any file changed** (different size or mtime — e.g. corrupted, truncated, or swapped after the
  first download): every file in the package is re-hashed before the package is used. A mismatch
  triggers a re-download instead of silently loading a broken model.
- **Legacy markers** written by older versions contain only the bare zip hash. They are treated as
  stale: the package is re-verified once and the marker is rewritten in the fingerprint format.

Residual trust boundary: a modification that preserves **both** the file size and its mtime (for
example, deliberately restoring the original timestamp after editing bytes in place, or silent bit
rot that never updates metadata) is not detected without re-hashing. Re-run with an empty models
directory, or delete the `.verified_*` markers, to force a full re-verification if you suspect
tampering that deliberately preserved metadata.

### Model selection

| Setting | ENV variable | Default | Description |
|---|---|---|---|
| `PreferredModelArchitectures` | `Ingest_Upscaler__PreferredModelArchitectures` | `FDAT_M,ESRGAN,SPAN,FDAT_XL,DAT2,HAT_L` | Order in which model architectures are preferred when several are available for the same scale, most preferred first, as a comma-separated list. An unrecognised name fails startup. |

The recognised names are `ESRGAN`, `SPAN`, `FDAT_M`, `FDAT_XL`, `DAT2` and `HAT_L` (case-insensitive;
`FDAT_M`/`FDATM` and `FDAT_XL`/`FDATXL` are equivalent). Architectures the value does not name keep
their built-in relative order *after* the listed ones, so a partial list re-ranks without dropping
models — naming one architecture cannot lock the others out.

The default puts the fast, GPU-native architectures ahead of the transformers, which are
considerably slower. The most useful thing to change is promoting `FDAT_XL`, which otherwise sits
behind `FDAT_M`, `ESRGAN` and `SPAN` and is only reached when all three are missing:

```yaml
environment:
  - Ingest_Upscaler__PreferredModelArchitectures=FDAT_XL,FDAT_M,ESRGAN,SPAN,DAT2,HAT_L
```

Two caveats. The **model version** order (V3detail, V3denoise, V2standard, V1) is *not* configurable
and stays the outer one, so a promoted architecture is preferred **within** each version: with
`FDAT_XL` first, the order is V3detail's `FDAT_XL`, then V3detail's `FDAT_M`, …, then V3denoise's
`FDAT_XL`. And this changes the *preference*, not the fallback: a model the execution provider cannot
run is still skipped for the next candidate, so a promoted architecture that fails everywhere costs
one probe per page, not a failure.

### Preprocessing settings

| Setting | ENV variable | Default | Description |
|---|---|---|---|
| `MaxDimensionBeforeUpscaling` | `Ingest_Upscaler__MaxDimensionBeforeUpscaling` | *(disabled)* | Downscale images so that neither width nor height exceeds this value before upscaling. Helps limit VRAM usage. Leave unset or set to `0` to disable. |
| `UpscaleTimeout` | `Ingest_Upscaler__UpscaleTimeout` | `00:01:00` | Per-million-pixel inactivity timeout (`hh:mm:ss`), scaled by the largest image in the archive — see [Upscaling Timeout](UPSCALING_TIMEOUT.md). |
| `EnableSmartDownscale` | `Ingest_Upscaler__EnableSmartDownscale` | `true` | Detect and downscale cheaply-upscaled images before AI upscaling — see [Smart Downscale](SMART_DOWNSCALE.md). |
| `SmartDownscaleThreshold` | `Ingest_Upscaler__SmartDownscaleThreshold` | `15.0` | Laplacian std-dev below which an image is considered cheaply upscaled. Lower = stricter; higher = more aggressive. |
| `SmartDownscaleFactor` | `Ingest_Upscaler__SmartDownscaleFactor` | `0.75` | Fallback scale factor (e.g. `0.75` = 75 %) used when the FFT cliff detector finds no clear cutoff frequency. |
| `GrayscaleDetectionThreshold` | `Ingest_Upscaler__GrayscaleDetectionThreshold` | `12` | Deadband of the grayscale/colour model-routing detector, in the legacy GUI's 0-24 units. A page is routed to the grayscale model when its area-averaged per-pixel channel divergence, after subtracting this deadband, is at most `threshold / 12`. `0` is strict (any coloured pixel counts), `24` is the loosest. Must be 0-24; anything else fails startup. |

```yaml
    environment:
      Ingest_Upscaler__MaxDimensionBeforeUpscaling: "2048"
      Ingest_Upscaler__UpscaleTimeout: "00:02:00"   # 2 min/MP for a slow GPU
```

#### Image format conversion rules

The `ImageFormatConversionRules` setting converts image formats during preprocessing (before
upscaling). The original files are never modified.

**Default behaviour:** PNG and AVIF images are converted to JPG at quality 98 for upscaler
compatibility. This can be disabled or overridden.

Because this is a JSON array, it cannot be expressed as simple environment variables. The intended
override is a mounted `appsettings.override.json`, but the container does **not** currently load one
— nothing in the app calls `AddJsonFile` for it, so mounting that file has no effect. Set the rules
in the image's own `appsettings.json` instead (or run from source):

```json
{
  "Upscaler": {
    "ImageFormatConversionRules": [
      { "FromFormat": ".png",  "ToFormat": ".jpg", "Quality": 98 },
      { "FromFormat": ".avif", "ToFormat": ".jpg", "Quality": 98 }
    ]
  }
}
```

Set to an empty array (`[]`) to disable all format conversion.

See [Image Format Conversion](IMAGE_FORMAT_CONVERSION.md) for a full reference including
supported formats and use-case examples.

### Operational settings

| Setting | ENV variable | Default | Description |
|---|---|---|---|
| `RemoteOnly` | `Ingest_Upscaler__RemoteOnly` | `false` | Disable local upscaling entirely; all tasks are forwarded to remote workers. Also suppresses local model downloading. |

### Page-streaming and spool settings

These apply to the spool used by the streamed remote-worker path and the local whole-CBZ path; `PageGrouping` applies to both and `PageLookahead` applies only to the streamed worker lookahead (see [Page Streaming](PAGE_STREAMING_KNOWN_LIMITATIONS.md)).

| Setting | ENV variable | Default | Description |
|---|---|---|---|
| `SpoolDirectory` | `Ingest_Upscaler__SpoolDirectory` | *(temp)* | App-owned directory the semi-durable page spool is written under, shared by the server page spool and the local whole-CBZ path. Layout is `<sanitizedTaskKey>/attempt-<utcTicks>-<guid>/{manifest.json,STATE,journal.jsonl,attempt.lock,pages/page_*.bin}` plus a root `.page-spool.lock`; task directories use a `k-` prefix for safe literal keys and an `h-`-prefixed SHA-256 for unsafe keys so they never collide with reserved names or each other. Creating a fresh attempt prunes unlocked terminal attempts (`Abandoned`/`Published`/`Quarantined`) for that task key beyond 8 retained (newest kept; up to 16 oldest excess per open, preselected and measured outside the root lock, renamed and byte-accounted atomically under it, deleted recursively outside it; non-terminal, locked and non-attempt entries untouched), bounding directory growth under repeated identity churn. The default is `{temp}/mangaingestwithupscaling/page_spool`. The app creates and sweeps only its own task/attempt directories, so do not point it at a directory with unrelated data. Total size is bounded by `SpoolSoftLimitBytes`. Set it to a path on a real disk when `/tmp` is a RAM-backed tmpfs. |
| `MaxSpoolBytesPerTask` | `Ingest_Upscaler__MaxSpoolBytesPerTask` | `8 GiB` | Hard per-task ceiling on spooled bytes (server streamed task and local whole-CBZ), as a byte count or a size string. An unparseable value fails startup. Note that `"0"` parses to 0 and then falls back to the 8 GiB default. The process-wide ceiling is the soft limit in `SpoolSoftLimitBytes`. |
| `SpoolSoftLimitBytes` | `Ingest_Upscaler__SpoolSoftLimitBytes` | `16 GiB` | Soft process-wide ceiling on the bytes the whole page spool holds at once, as a byte count or a size string. When exceeded, a sweep evicts idle attempts (`Interrupted`/`Committed`/`Published`/`Abandoned`) oldest-touched first down to 80% of the limit; active locked attempts are never evicted, and one unrenamable candidate does not stop later evictions. If every remaining attempt is active and the spool is still over target, a warning is logged and new attempts are refused (the server returns gRPC `Unavailable`). `0` disables soft-limit cleanup. An unparseable value fails startup. |
| `PageLookahead` | `Ingest_Upscaler__PageLookahead` | `12` | Maximum pages ahead the streamed remote worker fetches and preprocesses as one grouping window; ignored by the local whole-CBZ planner, which plans the entire chapter in one plan. Must be within `1`–`256`; anything else fails startup. `1` disables worker windowing (the worker keeps the legacy single `GetPages` stream in manifest order). |
| `PageGrouping` | `Ingest_Upscaler__PageGrouping` | `true` | When enabled, pages whose provisional plan keys match (grayscale/mode, dimensions, scale, format/backend/precision, model hint) execute contiguously so they can share one session; low-confidence pages stay singletons and the output keeps the original page order and names. `false` keeps the legacy sequential execution order. |
| `ManifestTimeout` | `Ingest_Upscaler__ManifestTimeout` | `00:10:00` | How long a worker waits for a page manifest. Raise it when a large chapter on slow storage has to be assembled server-side before the manifest is answered. |

---

## appsettings.json reference

If you prefer file-based configuration (e.g. when running from source), add an `Upscaler` section
to your `appsettings.json`:

```json
{
  "Upscaler": {
    "PreferredGpuBackend": "CUDA",
    "SelectedDeviceIndex": 1,
    "UseFp16": null,
    "UseCPU": false,
    "ModelsDirectory": "/models/MangaJaNai",
    "PreferredModelArchitectures": "FDAT_XL,FDAT_M,ESRGAN,SPAN,DAT2,HAT_L",
    "RemoteOnly": false,
    "UpscaleTimeout": "00:01:00",
    "MaxDimensionBeforeUpscaling": null,
    "EnableSmartDownscale": true,
    "SmartDownscaleThreshold": 15.0,
    "SmartDownscaleFactor": 0.75,
    "GrayscaleDetectionThreshold": 12,
    "ImageFormatConversionRules": [
      { "FromFormat": ".png",  "ToFormat": ".jpg", "Quality": 98 },
      { "FromFormat": ".avif", "ToFormat": ".jpg", "Quality": 98 }
    ]
  }
}
```

`UseFp16: null` is the default (`Auto`): the hardware capability decides, exactly as in the table
above. `EnableSmartDownscale` now defaults to `true`; it defaulted to `false` before this release.

Environment variables always take precedence over `appsettings.json` values.

---

## Upgrading from the Python workflow

The deleted Python worker shipped its base behaviour in `appstate2.json`. Two of its post-processing
behaviours were **not** carried over to the ONNX engine, so output changes on upgrade:

- **`AutoAdjustLevels: true`** (automatic levels adjustment on the ESRGAN chains) is gone; there is
  no equivalent setting.
- **A 3840×2160 post-upscale resize** (`ResizeWidthAfterUpscale` / `ResizeHeightAfterUpscale`) is
  gone; output keeps the upscaled resolution.

Both belonged to the removed Python backend, not to the ONNX model set.

---

## Library integrity scanning and upscaler profiles

The library integrity scanner groups discovered original and upscaled archives by canonical chapter path. For groups whose persisted chapter rows already match the files on disk ("known healthy" groups), the scan skips profile archive probing: it does not call `DetectUpscaledFileAsync` and does not read `upscaler.json` from the upscaled archive just to detect a profile. Archive enumeration and ComicInfo metadata reads still happen elsewhere in the scan (for example when enumerating files with `FindAllChaptersAt`), so a healthy scan is not completely free of archive reads. If such a healthy upscaled row has a `null` stored upscaler profile (for example an imported archive or a row created without a profile), profile detection is deferred until that group actually enters the slow drift-repair/detection path; the read-only healthy scan leaves the row and archive untouched.

Groups that are drifted or unknown still use the normal detection path, which reads `upscaler.json` from the upscaled archive. An upscaled archive with no `upscaler.json` or no detectable profile yields a null profile; it is not treated as orphaned merely because the profile is missing. Profile detection and repair happen only when a group needs slow-path reconciliation. Repeated drifted or failed orphan groups update the scanner's chapter snapshot incrementally (targeted keys/rows) instead of reloading the full chapter table for each group, so reconciliation work scales with the number of groups rather than groups multiplied by library size.

The `upscaler.json` marker also carries optional per-page upscale metadata beyond the five profile fields in the strict nested schema v2 (`schemaVersion: 2`, root `grayscaleDetectionThreshold` and `modelsUsed` model identity, ordered `pages` with entry identity, dimensions, preprocessing and encoding snapshot), mirrored by queryable database rows that resolve model identity through the shared model-file lookup. Legacy schema-1 five-field markers remain valid; reads and backfill never retroactively rewrite or upgrade them, partial/incomplete rewrites leave a valid v1 marker untouched, and profile-only updates preserve the existing marker's version and content (a full metadata-complete, archive-aligned rewrite emits schema 2, preserving unknown root fields). See [Per-page upscale metadata](PER_PAGE_UPSCALE_METADATA.md) and the marker's JSON Schema ([`upscaler.schema.json`](upscaler.schema.json)).

---

## See Also

- [GPU Backend Configuration](GPU_BACKEND_CONFIGURATION.md) — auto-detection details and supported execution providers
- [Image Format Conversion](IMAGE_FORMAT_CONVERSION.md) — supported formats, quality settings, troubleshooting
- [Smart Downscale](SMART_DOWNSCALE.md) — detecting and correcting cheaply-upscaled source images
- [Upscaling Timeout](UPSCALING_TIMEOUT.md) — per-pixel scaling formula and how to tune it
- [Remote-Only Variant](REMOTE_ONLY_VARIANT.md) — running without local ML dependencies
- [Remote Worker](REMOTE_WORKER.md) — setting up a dedicated upscaling machine
- [Per-page upscale metadata](PER_PAGE_UPSCALE_METADATA.md) — the `upscaler.json` marker's per-page records, their database mirror and backfill
