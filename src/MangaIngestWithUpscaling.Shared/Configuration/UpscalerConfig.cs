using System.ComponentModel;
using System.Globalization;
using MangaIngestWithUpscaling.Shared.Constants;
using MangaIngestWithUpscaling.Shared.Services.GPU;

namespace MangaIngestWithUpscaling.Shared.Configuration;

public enum GpuBackend
{
    Auto,
    WebGPU,
    CUDA,
    DirectML,
    OpenVINO,
    MIGraphX,
    CPU,

    // Legacy PyTorch aliases retained for backwards compatibility with existing configuration files
    [Obsolete("Use WebGPU or Auto instead")]
    ROCm = 100,

    [Obsolete("Use WebGPU or Auto instead")]
    ROCm_GFX120X = 101,

    [Obsolete("Use CUDA or Auto instead")]
    CUDA_12_8 = 102,

    [Obsolete("Use WebGPU instead: this alias is remapped to it")]
    XPU = 103,
}

/// <summary>
///     Which encoder produces the AVIF file for an upscaled page.
///     <para>
///     <see cref="Auto"/> (the default) uses the GPU encoder (<see cref="Av1Gpu"/>) whenever the page
///     resolves to the CUDA backend, the native <c>avifgpu</c> library probes OK on that device, and the
///     page fits the encoder's limits; otherwise it falls back to <see cref="NetVips"/>. <see cref="NetVips"/>
///     always encodes on the CPU (libvips/AV1) and never touches the GPU encoder. <see cref="Av1Gpu"/>
///     asks for the GPU encoder and, when it cannot be used, logs one warning and falls back to
///     <see cref="NetVips"/> so pages keep being produced.
///     </para>
///     <para>
///     Only AVIF pages are ever encoded by the GPU path; every other format uses the existing libvips
///     writer regardless of this setting.
///     </para>
/// </summary>
public enum AvifEncoder
{
    Auto,
    NetVips,
    Av1Gpu,
}

/// <summary>
///     The chroma subsampling the GPU AVIF encoder writes for a colour page.
///     <para>
///     <see cref="Auto"/> (the default) writes 4:4:4 for a colour page — the user prioritises line-art
///     quality, and 4:4:4 measures +2.7-3.2 dB PSNR over 4:2:0 for +0.6-0.9% bytes — and a mono YUV400
///     page for a grayscale source. <see cref="Yuv444"/> forces 4:4:4 colour; <see cref="Yuv420"/> forces
///     4:2:0 colour (smaller files, softer colour edges). A grayscale page is always encoded mono
///     (YUV400) whatever this is set to, because there is no chroma to subsample.
///     </para>
/// </summary>
public enum AvifGpuChroma
{
    Auto,
    Yuv420,
    Yuv444,
}

/// <summary>
/// The list of <see cref="ImageFormatConversionRule"/>s a <see cref="UpscalerConfig"/> carries, with
/// a type converter that maps the empty scalar the configuration binder emits for a JSON empty array
/// to an empty list.
/// <para>
/// The binder leaves a collection property untouched when its section has no children, so without
/// this <c>"ImageFormatConversionRules": []</c> would be indistinguishable from an absent key and
/// would keep the built-in defaults. An empty JSON array is surfaced as an empty string, which the
/// converter turns into an empty list, so "explicitly no rules" and "unset" stay distinct.
/// </para>
/// </summary>
[TypeConverter(typeof(ImageFormatConversionRuleListConverter))]
public class ImageFormatConversionRuleList : List<ImageFormatConversionRule> { }

/// <summary>
/// Converts the empty-string value the binder produces for an empty array into an empty
/// <see cref="ImageFormatConversionRuleList"/>. Only that scalar case reaches here: a non-empty array
/// has children and binds through the normal collection path. Any other scalar is rejected rather
/// than silently swallowed.
/// </summary>
public sealed class ImageFormatConversionRuleListConverter : TypeConverter
{
    public override bool CanConvertFrom(ITypeDescriptorContext? context, Type sourceType) =>
        sourceType == typeof(string) || base.CanConvertFrom(context, sourceType);

    public override object? ConvertFrom(
        ITypeDescriptorContext? context,
        CultureInfo? culture,
        object value
    ) =>
        value is string { Length: 0 }
            ? new ImageFormatConversionRuleList()
            : base.ConvertFrom(context, culture, value);
}

public record UpscalerConfig
{
    public const string Position = "Upscaler";

    /// <summary>
    ///     Index of the device to use for upscaling, bound from
    ///     <c>Upscaler:SelectedDeviceIndex</c> (or <c>Ingest_Upscaler__SelectedDeviceIndex</c>).
    ///     <para>
    ///     The index is relative to the accelerators the runtime discovers for
    ///     <see cref="PreferredGpuBackend"/>: 0 is the CPU switch, 1 is the first accelerator,
    ///     2 the second, and so on.
    ///     </para>
    ///     Defaults to 1 (the first available accelerator).
    ///     Set to 0 to force CPU mode (equivalent to <see cref="UseCPU"/>); any value below 0
    ///     is treated as 0.
    /// </summary>
    public int SelectedDeviceIndex { get; set; } = 1;

    /// <summary>
    ///     When enabled, the upscaler will only run on the remote worker. No local consumption will be attempted.
    ///     As a side effect, this will also disable automatic attempts to download models locally.
    /// </summary>
    public bool RemoteOnly { get; set; } = false;

    /// <summary>
    ///     Specifies which GPU backend / execution provider to use for ONNX Runtime. Auto will attempt to detect the best available option.
    /// </summary>
    public GpuBackend PreferredGpuBackend { get; set; } = GpuBackend.Auto;

    /// <summary>
    ///     When true (the default), the CUDA execution provider is configured with
    ///     <c>prefer_nhwc=1</c>, asking cuDNN to run its convolution kernels in NHWC layout;
    ///     when false it is configured explicitly with <c>prefer_nhwc=0</c> (the cuDNN default).
    ///     <para>
    ///     On an RTX 5070 Ti with the FP16 upscaler this measured ~24–26% lower wall time
    ///     (355→269 s and 168→128 s) and ~30% lower peak VRAM (15.0→10.5–10.9 GiB), stable across
    ///     the two workloads. It is a real numerical change, not just a speed-up: cuDNN's NHWC
    ///     kernels produce slightly different decoded pixels than the NCHW path (measured PSNR
    ///     47.35 dB, MSE 1.196, max abs difference 76 against <c>prefer_nhwc=0</c>), while output
    ///     structure (dimensions, format) is unchanged. Disable this only if exact prior
    ///     numerics are required.
    ///     </para>
    ///     <para>
    ///     Only affects sessions on the CUDA backend; other providers ignore it. The resolved value
    ///     is part of both the engine identity and the device-memory calibration fingerprint, so
    ///     spools and stored calibration from the other value are not reused.
    ///     </para>
    /// </summary>
    public bool CudaPreferNhwc { get; set; } = true;

    /// <summary>
    ///     Which encoder writes the AVIF file for an upscaled page. Bound from
    ///     <c>Upscaler:AvifEncoder</c> (or <c>Ingest_Upscaler__AvifEncoder</c>). See <see cref="AvifEncoder"/>.
    /// </summary>
    public AvifEncoder AvifEncoder { get; set; } = AvifEncoder.Auto;

    /// <summary>
    ///     The chroma subsampling the GPU AVIF encoder writes for a colour page. Bound from
    ///     <c>Upscaler:AvifGpuChroma</c> (or <c>Ingest_Upscaler__AvifGpuChroma</c>). See <see cref="AvifGpuChroma"/>.
    /// </summary>
    public AvifGpuChroma AvifGpuChroma { get; set; } = AvifGpuChroma.Auto;

    /// <summary>
    ///     When true, uses 16-bit floating point (FP16) half-precision models.
    ///     When false, uses 32-bit floating point (FP32) single-precision models.
    ///     When null (default), automatically detects whether FP16 inference is supported
    ///     by the active hardware/GPU backend.
    /// </summary>
    public bool? UseFp16 { get; set; } = null;

    /// <summary>
    ///     The effective FP16 setting for an execution provider that has already been resolved, e.g.
    ///     from <c>IOnnxSessionFactory.GetEffectiveBackend()</c>: an explicit <see cref="UseFp16"/>
    ///     wins, otherwise the probe answers for that provider. Resolve against the provider that will
    ///     actually run, not <see cref="PreferredGpuBackend"/>, which <see cref="GpuBackend.Auto"/> and
    ///     a device fallback can leave different from the effective one.
    /// </summary>
    /// <param name="resolvedBackend">
    ///     The provider in use. Pass it unresolved (<see cref="GpuBackend.Auto"/>) only when it has
    ///     not been probed yet.
    /// </param>
    public bool ResolveUseFp16(GpuBackend resolvedBackend) =>
        UseFp16
        ?? Fp16CapabilityDetector.IsFp16Supported(
            resolvedBackend,
            Math.Max(0, SelectedDeviceIndex - 1),
            UseCPU || SelectedDeviceIndex <= 0
        );

    public bool UseCPU { get; set; } = false;

    /// <summary>
    ///     Tile size for ONNX upscaling in pixels.
    ///     0 = Auto-estimate from the model's activation footprint and available VRAM (default).
    ///     &gt; 0 = Explicit maximum tile size (e.g. 512, 768, 1024).
    ///     Any negative value = force single pass (no tiling); -1 is the conventional one.
    ///     The automatic value is derived, not clamped: see docs/UPSCALING_MEMORY_MODEL.md.
    /// </summary>
    public int TileSize { get; set; } = 0;

    /// <summary>
    ///     Maximum number of upscale sessions the session cache keeps resident, keyed by model
    ///     and padded tile shape (the upscaler's namespace; the detector's and calibrator's
    ///     sessions are a separate namespace and are not counted).
    ///     <para>
    ///     0 (the default) is automatic: 3 on CUDA — the one backend whose per-shape buffer
    ///     accumulation a multi-session cache turns into measured rebuild savings instead of GTT
    ///     spills — and 1 on every other resolved backend. An explicit value in
    ///     1..<see cref="MaxCachedSessionsSupported"/> is honoured on CUDA and clamped to 1
    ///     elsewhere (a second resident session doubles the per-shape buffer cache's cost there
    ///     for no measured gain). The value must be within 0..<see cref="MaxCachedSessionsSupported"/>;
    ///     anything else fails startup in <see cref="UpscalerConfigValidator"/>.
    ///     </para>
    ///     <para>
    ///     The multi-session cache trades device memory for fewer session rebuilds when pages
    ///     alternate shapes or models: every resident session holds its own arena, and the
    ///     engine's budget fallback discounts the sum of the resident grids' predicted footprints.
    ///     Eviction is least-recently-used, skips entries a lease is held on, and consults the
    ///     advisory next-use hints when present (evicting entries with no upcoming use first, then
    ///     the farthest next-use, with LRU order breaking ties). Out-of-memory descent and the
    ///     chapter boundary release everything regardless of the capacity. Optional preloading is
    ///     off by default; see <see cref="PreloadSessions"/>.
    ///     </para>
    /// </summary>
    public int MaxCachedSessions { get; set; } = 0;

    /// <summary>
    ///     The largest <see cref="MaxCachedSessions"/> the validator accepts. Above it the per-resident-session
    ///     arenas stop being a bounded trade and start being a guarantee of out-of-memory descent on
    ///     any card smaller than the sum of the grids.
    /// </summary>
    public const int MaxCachedSessionsSupported = 8;

    /// <summary>
    ///     Memory budget for automatic tile size estimation, as a byte count or a size string
    ///     (<c>1GiB</c>, <c>12 GiB</c>, <c>12288MiB</c>). Unset or empty means 0
    ///     (<see cref="ResolvedMemoryBudgetBytes"/>), which tells tile sizing to detect the budget
    ///     from the device instead. A configured value that cannot be parsed is rejected at startup
    ///     by <see cref="UpscalerConfigValidator"/>, so it never reaches
    ///     <see cref="ResolvedMemoryBudgetBytes"/>.
    /// </summary>
    public string? MemoryBudgetBytes { get; set; }

    /// <summary>
    ///     Gets the parsed memory budget. 0 when nothing usable is configured, which is the signal
    ///     for tile sizing to detect the budget from the device instead.
    /// </summary>
    public long ResolvedMemoryBudgetBytes =>
        ByteSize.TryParse(MemoryBudgetBytes, out ByteSize parsed) ? parsed.Bytes : 0;

    /// <summary>
    ///     Optional fraction of free GPU VRAM to utilize for automatic tile budgeting.
    ///     Unset (or exactly 0.0) means automatic adaptive budgeting: ~97% when headless/NAS, ~95% with
    ///     a 512MB-1GB safety margin on desktop. A positive value must be at least 0.1 — the budget it
    ///     computes is clamped to that floor, so anything below it would apply a different fraction
    ///     than the one configured and is rejected at startup instead. Set to 1.0 on dedicated
    ///     machines (like a NAS) to utilize 100% of free VRAM.
    /// </summary>
    public double? VramUtilizationFraction { get; set; } = null;

    /// <summary>
    ///     Forces the one-off per-device memory benchmark to run again on the next upscale, replacing
    ///     the stored calibration for this device. The benchmark itself is automatic: it runs the
    ///     first time a device is seen and is cached per device in <c>device-memory-profile.json</c>
    ///     next to the models. Only set this to re-measure, e.g. after a driver or model-set change.
    ///     <para>
    ///     The calibration is honoured once, not continuously: configuration is read-only and never
    ///     written back, so the benchmark runs on the next upscale and then stays out of the way for
    ///     the rest of the process — the flag does not need clearing, and clearing it while the app
    ///     runs does not stop that one re-measurement.
    ///     </para>
    /// </summary>
    public bool RecalibrateDeviceMemory { get; set; } = false;

    /// <summary>
    ///     Optional safety margin subtracted from free VRAM when estimating tile budget, as a byte
    ///     count or a size string (<c>512MiB</c>, <c>1.5 GiB</c>). Unset means the margin is chosen
    ///     automatically (256 MiB headless, 1.5-3.0 GiB with a desktop attached).
    /// </summary>
    public string? VramSafetyMarginBytes { get; set; }

    public long? ResolvedVramSafetyMarginBytes =>
        ByteSize.TryParse(VramSafetyMarginBytes, out ByteSize parsed) ? parsed.Bytes : null;

    /// <summary>
    ///     VRAM usage below which the GPU is treated as quasi-exclusive to the upscaler, as a byte
    ///     count or a size string (<c>700MiB</c>, <c>1 GiB</c>). Unset means 350 MiB (driver plus a
    ///     display server or a couple of light helpers).
    ///     <para>
    ///     At or below it the budget keeps only a minimal reserve (256 MiB); above it the budget keeps
    ///     a desktop-sized safety margin (15% of total VRAM, clamped to 1.5-3.0 GiB), because drivers
    ///     start evicting into GTT near 85-90% utilisation. Raise this when another process reliably
    ///     shares the card but stays bounded — e.g. a video transcoder holding 700 MiB: at
    ///     <c>1GiB</c> the upscaler budgets the card as if exclusive again.
    ///     </para>
    /// </summary>
    public string? VramExclusiveThresholdBytes { get; set; }

    public long? ResolvedVramExclusiveThresholdBytes =>
        ByteSize.TryParse(VramExclusiveThresholdBytes, out ByteSize parsed) ? parsed.Bytes : null;

    public string ModelsDirectory { get; set; } =
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "MangaIngestWithUpscaling",
            "Models"
        );

    /// <summary>
    /// The models directory as an absolute path. A relative configured value is resolved against the process CWD.
    /// </summary>
    public string ResolvedModelsDirectory
    {
        get
        {
            try
            {
                return Path.GetFullPath(ModelsDirectory);
            }
            catch (Exception)
            {
                return ModelsDirectory;
            }
        }
    }

    /// <summary>
    ///     Order in which model architectures are preferred when several are available for the same
    ///     scale and model version, most preferred first, as a comma-separated list of architecture
    ///     names: <c>FDAT_XL,FDAT_M,ESRGAN</c>.
    ///     <para>
    ///     Recognised names are <c>ESRGAN</c>, <c>SPAN</c>, <c>FDAT_M</c>, <c>FDAT_XL</c>,
    ///     <c>DAT2</c> and <c>HAT_L</c> (case-insensitive; <c>FDAT_M</c>/<c>FDATM</c> and
    ///     <c>FDAT_XL</c>/<c>FDATXL</c> are equivalent). An unrecognised name fails startup.
    ///     Architectures the value does not name keep their built-in relative order after the listed
    ///     ones, so a partial list re-ranks without dropping models.
    ///     </para>
    ///     <para>
    ///     The default (<c>FDAT_M,ESRGAN,SPAN,FDAT_XL,DAT2,HAT_L</c>) puts the fast, GPU-native
    ///     architectures ahead of the transformers, which are considerably slower. Promote
    ///     <c>FDAT_XL</c> — the most useful candidate to promote — when its quality is worth the time
    ///     on this device.
    ///     </para>
    ///     <para>
    ///     The model <em>version</em> order (V3detail, V3denoise, V2standard, V1) is not configurable
    ///     and stays the outer one, so a promoted architecture is preferred within every version.
    ///     </para>
    /// </summary>
    public string? PreferredModelArchitectures { get; set; }

    /// <summary>
    /// Dedicated, app-owned directory the semi-durable page spool is written under, shared by the
    /// server's page-streaming spool and the local whole-CBZ path. Each task gets a stable,
    /// sanitized task-key directory (<c>k-{taskKey}</c> for safe keys, <c>h-{sha256}</c> for unsafe
    /// ones; logical keys are <c>server-{taskId}</c> on the server and <c>chapter-{chapterId}</c> or
    /// a path-hash fallback locally) containing <c>attempt-{utcTicks}-{guid}</c> directories with
    /// the manifest, journal, state, lock and page files, plus a root <c>.page-spool.lock</c>. The
    /// app creates and sweeps only its own task/attempt directories, so do not point it at a
    /// directory that holds unrelated data. Defaults to
    /// <c>{temp}/mangaingestwithupscaling/page_spool</c>. Total spool size is bounded by
    /// <see cref="SpoolSoftLimitBytes"/> (which evicts idle attempts but never active locked ones);
    /// set this to a path on a real disk when <c>/tmp</c> is a RAM-backed tmpfs, so spooling large
    /// chapters cannot exhaust memory.
    /// </summary>
    public string? SpoolDirectory { get; set; }

    /// <summary>
    /// Hard upper bound on the bytes spooled for one task (the streamed server spool and the local
    /// whole-CBZ spool), so a single chapter cannot fill the disk. Defaults to
    /// <see cref="ArchiveSizeLimits.DefaultMaxArchiveBytes"/> (8 GiB), the same value the
    /// whole-CBZ path applies as a fixed bound; unlike that bound, this one is configurable. A
    /// resolved value of 0 falls back to that 8 GiB default; an unparseable configured value is
    /// rejected at startup by <see cref="UpscalerConfigValidator"/>. The process-wide ceiling is
    /// the soft limit in <see cref="SpoolSoftLimitBytes"/>; see
    /// <c>docs/PAGE_STREAMING_KNOWN_LIMITATIONS.md</c>.
    /// </summary>
    public string? MaxSpoolBytesPerTask { get; set; } =
        ((ByteSize)ArchiveSizeLimits.DefaultMaxArchiveBytes).ToString();

    public long ResolvedMaxSpoolBytesPerTask =>
        ByteSize.TryParse(MaxSpoolBytesPerTask, out ByteSize parsed)
            ? parsed.Bytes
            : ArchiveSizeLimits.DefaultMaxArchiveBytes;

    /// <summary>
    ///     Soft upper bound on the bytes the whole page spool holds at once, as a byte count or a
    ///     size string (<c>16 GiB</c>, <c>512 MiB</c>). When the spool grows past it, a sweep
    ///     evicts idle attempts (Interrupted, Committed, Published, Abandoned) oldest-touched first
    ///     down to 80% of the limit; active attempts (locked by another owner) are never evicted,
    ///     and while every remaining attempt is active new work is refused rather than evicting it.
    ///     Set to <c>0</c> to disable soft-limit cleanup entirely. Defaults to
    ///     <see cref="DefaultSpoolSoftLimitBytes"/>.
    /// </summary>
    public string? SpoolSoftLimitBytes { get; set; } = "16 GiB";

    /// <summary>
    ///     The default soft spool limit (16 GiB) used when <see cref="SpoolSoftLimitBytes"/> is
    ///     unset. A configured value that cannot be parsed is rejected at startup by
    ///     <see cref="UpscalerConfigValidator"/> rather than silently using this default.
    /// </summary>
    public const long DefaultSpoolSoftLimitBytes = 16L * 1024 * 1024 * 1024;

    /// <summary>
    ///     Gets the parsed soft spool limit. Unset falls back to
    ///     <see cref="DefaultSpoolSoftLimitBytes"/>; 0 means soft-limit cleanup is disabled. A
    ///     configured unparseable value never reaches this property — it fails startup in
    ///     <see cref="UpscalerConfigValidator"/>.
    /// </summary>
    public long ResolvedSpoolSoftLimitBytes =>
        ByteSize.TryParse(SpoolSoftLimitBytes, out ByteSize parsed)
            ? parsed.Bytes
            : DefaultSpoolSoftLimitBytes;

    /// <summary>
    ///     How many pages ahead of the current one the streamed remote worker may fetch and
    ///     preprocess as one bounded grouping window. Applies only to the worker's streaming
    ///     lookahead; the local whole-CBZ planner ignores it and plans the entire chapter in one
    ///     plan. 1 disables worker windowing (the worker keeps the legacy single <c>GetPages</c>
    ///     stream in manifest order). Must be within 1..<see cref="MaxPageLookaheadSupported"/>;
    ///     anything else fails startup in <see cref="UpscalerConfigValidator"/>.
    /// </summary>
    public int PageLookahead { get; set; } = 12;

    /// <summary>
    ///     The largest <see cref="PageLookahead"/> the validator accepts.
    /// </summary>
    public const int MaxPageLookaheadSupported = 256;

    /// <summary>
    ///     When enabled (the default), pages whose provisional upscaling plan keys match
    ///     (grayscale/mode, dimensions, scale, output format/backend/precision, model hint) are
    ///     executed contiguously so they can share one session; low-confidence pages stay
    ///     singletons, and the output archive keeps the original page order and names. Disabling it
    ///     keeps the legacy sequential execution order.
    /// </summary>
    public bool PageGrouping { get; set; } = true;

    /// <summary>
    ///     When enabled, an upcoming upscaling session (from the engine's observed next-use hints)
    ///     may be preloaded before the page that needs it, hiding session-rebuild cost behind the
    ///     previous page's work. Disabled by default: preloading holds device memory for sessions
    ///     the chapter may never reach. Only takes effect on CUDA with an effective session
    ///     capacity above 1; one preload runs at a time and only when a free or evictable unhinted
    ///     slot exists, never evicting hinted or leased sessions. Gated by measured VRAM slack
    ///     (skipped when the estimate is unknown or insufficient), cancellable, best-effort, and
    ///     never delays a foreground acquire.
    /// </summary>
    public bool PreloadSessions { get; set; } = false;

    /// <summary>
    /// How long a worker waits for a page manifest. The manifest normally returns immediately, but
    /// when a chapter is already fully spooled the server assembles the CBZ before answering, which
    /// can exceed a short deadline for a large chapter on slow storage — the worker would then
    /// re-stream (and eventually fail) a chapter that was already complete.
    /// </summary>
    public TimeSpan ManifestTimeout { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>
    ///     Per-million-pixel inactivity timeout used to guard long-running upscaling operations.
    ///     The effective timeout is scaled by the largest image in the archive:
    ///     <c>effectiveTimeout = UpscaleTimeout × max(1, maxImagePixelCount / 1_000_000)</c>.
    ///     For example, with the default of 1 minute, an archive whose largest image is 2 MP
    ///     gets a 2-minute inactivity budget; an archive with only 0.5 MP images still gets
    ///     the full 1 minute.
    ///     The timeout fires when the upscaling process produces no output for the computed duration.
    /// </summary>
    public TimeSpan UpscaleTimeout { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>
    ///     Maximum dimension (width or height) for images before upscaling.
    ///     Images larger than this will be resized to fit within this boundary while maintaining aspect ratio.
    ///     Set to null or 0 to disable this feature.
    /// </summary>
    public int? MaxDimensionBeforeUpscaling { get; set; } = null;

    /// <summary>
    ///     The built-in image format conversion rules, used when
    ///     <see cref="ImageFormatConversionRules"/> is unset: PNG and AVIF images are converted to
    ///     JPG with quality 98 to ensure compatibility with the upscaler.
    /// </summary>
    public static IReadOnlyList<ImageFormatConversionRule> DefaultImageFormatConversionRules { get; } =
    [
        new ImageFormatConversionRule
        {
            FromFormat = ".png",
            ToFormat = ".jpg",
            Quality = 98,
        },
        new ImageFormatConversionRule
        {
            FromFormat = ".avif",
            ToFormat = ".jpg",
            Quality = 98,
        },
    ];

    /// <summary>
    ///     Optional image format conversion rules to apply during preprocessing.
    ///     Images matching the FromFormat will be converted to ToFormat before upscaling.
    ///     This only affects the temporary working copy, not the original files.
    ///     <para>
    ///     Unset (<see langword="null"/>) means the built-in
    ///     <see cref="DefaultImageFormatConversionRules"/>; an explicit empty list disables conversion.
    ///     The default is <see langword="null"/> rather than the built-in list because the
    ///     configuration binder appends to a non-null collection, which would make
    ///     <c>"ImageFormatConversionRules": []</c> silently keep the built-in rules. Read
    ///     <see cref="EffectiveImageFormatConversionRules"/> instead of this property.
    ///     </para>
    /// </summary>
    public ImageFormatConversionRuleList? ImageFormatConversionRules { get; set; }

    /// <summary>
    ///     <see cref="ImageFormatConversionRules"/> with the built-in defaults substituted when it is
    ///     unset. An explicit empty list stays empty.
    /// </summary>
    public IReadOnlyList<ImageFormatConversionRule> EffectiveImageFormatConversionRules =>
        ImageFormatConversionRules ?? DefaultImageFormatConversionRules;

    /// <summary>
    ///     When enabled, images that appear to have been cheaply upscaled (e.g. bicubic/bilinear) are
    ///     detected via a Laplacian-variance sharpness check and downscaled back toward their likely
    ///     native resolution before AI upscaling. This prevents double-upscaling artefacts and lets
    ///     the model see clean, high-contrast edges.
    ///     Default: true.
    /// </summary>
    public bool EnableSmartDownscale { get; set; } = true;

    /// <summary>
    ///     Sharpness threshold used by the smart downscale check. A standard deviation of the
    ///     Laplacian below this value is treated as evidence of a cheap upscale.
    ///     Lower values make detection stricter (fewer images downscaled);
    ///     higher values are more aggressive. Default is 15.0 – calibrate against your sources.
    /// </summary>
    public double SmartDownscaleThreshold { get; set; } = 15.0;

    /// <summary>
    ///     Scale factor applied when a cheap upscale is detected. 0.75 means the image is
    ///     reduced to 75 % of its current dimensions before being passed to the AI model.
    ///     Must be in the range (0, 1).
    /// </summary>
    public double SmartDownscaleFactor { get; set; } = 0.75;

    /// <summary>
    ///     Minimum <see cref="GrayscaleDetectionThreshold"/> the validator accepts.
    /// </summary>
    public const int MinGrayscaleDetectionThreshold = 0;

    /// <summary>
    ///     Maximum <see cref="GrayscaleDetectionThreshold"/> the validator accepts — the top of
    ///     the legacy GUI's slider range.
    /// </summary>
    public const int MaxGrayscaleDetectionThreshold = 24;

    /// <summary>
    ///     Deadband the grayscale/colour detector applies to per-pixel channel differences, in
    ///     the legacy GUI's 0-24 slider units. Bound from <c>Upscaler:GrayscaleDetectionThreshold</c>
    ///     (or <c>Ingest_Upscaler__GrayscaleDetectionThreshold</c>).
    ///     <para>
    ///     A page is classified grayscale when its area-averaged channel divergence, after each
    ///     per-pixel channel difference has the deadband subtracted from it (saturating), is at
    ///     most <c>threshold / 12</c>. 0 is strict — any coloured pixel counts against the page —
    ///     and 24 is the loosest the legacy slider offered. Must be within
    ///     <see cref="MinGrayscaleDetectionThreshold"/>..<see cref="MaxGrayscaleDetectionThreshold"/>;
    ///     anything else fails startup in <see cref="UpscalerConfigValidator"/>. The default 12
    ///     is the value the legacy <c>appstate2.json</c> shipped.
    ///     </para>
    /// </summary>
    public double GrayscaleDetectionThreshold { get; set; } = 12.0;
}
