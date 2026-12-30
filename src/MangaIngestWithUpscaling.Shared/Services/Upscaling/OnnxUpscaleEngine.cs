using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using AutoRegisterInject;
using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Constants;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.GPU;
using MangaIngestWithUpscaling.Shared.Services.ImageProcessing;
using MangaIngestWithUpscaling.Shared.Services.Inference;
using MangaIngestWithUpscaling.Shared.Services.Upscaling.AvifGpu;
using MangaIngestWithUpscaling.Shared.Services.Upscaling.Spool;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using NetVips;

namespace MangaIngestWithUpscaling.Shared.Services.Upscaling;

[RegisterSingleton]
public class OnnxUpscaleEngine(
    IOnnxSessionFactory sessionFactory,
    IOptions<UpscalerConfig> config,
    IDeviceMemoryCalibrator deviceCalibrator,
    ILogger<OnnxUpscaleEngine> logger,
    PageSpoolStore? pageSpoolStore = null
) : IOnnxUpscaleEngine
{
    private readonly PageSpoolStore _pageSpoolStore = pageSpoolStore
        ?? new PageSpoolStore(config, NullLogger<PageSpoolStore>.Instance);

    private string ModelsDirectory => config.Value.ResolvedModelsDirectory;

    /// <summary>
    /// Set when the native avifgpu encoder reports a CUDA fault: the device context is poisoned for
    /// every later page, so the GPU AVIF path is disabled for the rest of the process (the engine is a
    /// singleton, so "process-wide" and "engine-wide" are the same scope here) and pages fall back to
    /// the CPU tiler with the NetVips writer. Never cleared — a restart is the only reset.
    /// </summary>
    private volatile bool _avifGpuDisabled;

    /// <summary>
    /// Whether the one-shot warning an explicit <see cref="AvifEncoder.Av1Gpu"/> gets for a page that
    /// cannot use the GPU encoder has already been logged. The warning exists so an operator who asked
    /// for the GPU encoder learns it is not being used; repeating it per page would be noise.
    /// </summary>
    private bool _avifGpuFallbackWarned;

    /// <summary>
    /// Whether the one-shot warning for a GPU AVIF page that cannot run because live free device
    /// memory is too low (even after evicting idle sessions) has already been logged. Separate from
    /// <see cref="_avifGpuFallbackWarned"/> so an earlier config-level warning for an explicit
    /// <see cref="AvifEncoder.Av1Gpu"/> does not swallow the memory-driven fallback notice.
    /// </summary>
    private bool _avifGpuVramFallbackWarned;

    /// <summary>
    /// Side length of the tile used to find out whether a model can run on this device.
    /// <para>
    /// 256 px is the smallest size at which every one of the shipped transformer models that the
    /// WebGPU EP cannot run already reports the failure — several of them only produce valid
    /// output up to 128 px — while still costing well under a second of inference. A model that
    /// only breaks at a larger tile is still caught, by the per-tile guard on the page itself.
    /// </para>
    /// </summary>
    private const int ModelProbeTilePixels = 256;

    /// <summary>
    /// Upper bound on the probe-verdict cache. The number of models times the scales in play is
    /// small, but candidate selection also probes unrelated <c>.onnx</c> files as a last resort, so
    /// the cache is capped rather than trusted to stay bounded. Overflow clears it and restarts,
    /// which only costs the next page a re-probe — never a wrong answer.
    /// </summary>
    private const int ModelUsableCacheCapacity = 256;

    /// <summary>
    /// Upper bound on the bytes decompressed out of a single archive entry when a CBZ is read or
    /// copied, so a crafted archive with a highly compressible entry cannot exhaust temp disk and,
    /// when libvips decodes a giant image, process memory. Re-exported from
    /// <see cref="ArchiveSizeLimits.MaxEntryBytes"/>, which the streamed path and <c>ImageController</c>
    /// reference directly, so the per-entry cap is stated once.
    /// </summary>
    public const long MaxArchiveEntryBytes = ArchiveSizeLimits.MaxEntryBytes;

    /// <summary>
    /// Fixed upper bound on the total decompressed bytes read from one source archive, so a chapter
    /// whose entries each pass <see cref="MaxArchiveEntryBytes"/> cannot fill the disk either. The
    /// page-streamed spool's <c>PageStreamSpool.MaxTaskBytes</c> shares the same default value
    /// but is operator-configurable, so this whole-CBZ bound is not tied to that setting.
    /// </summary>
    public const long MaxArchiveBytes = ArchiveSizeLimits.DefaultMaxArchiveBytes;

    /// <summary>
    /// Failures at one (model, scale) that must be observed before the process-lifetime "unusable"
    /// verdict is recorded. A single provider failure is not evidence about the model: a driver
    /// reset, a lost device or a stalled WebGPU/Dawn queue produces exactly the same
    /// <see cref="OnnxRuntimeException"/> once ("Non-zero status code returned…"), and condemning a
    /// working model on it is what took a whole chapter's models out of service for a transient
    /// event. A deterministic fault (a contract mismatch, a file ONNX Runtime cannot load) latches
    /// on its first observation and does not use this.
    /// </summary>
    private const int ModelFailureRecurrenceThreshold = 2;

    /// <summary>
    /// GTT growth during one page above which the cached session is dropped after the page. The
    /// per-shape buffer cache is handled proactively (see <see cref="_sessionShape"/>), so this is a
    /// safety net for anything that still grows; a page on a clean session measures under 100 MB of
    /// growth, and a second page at a new shape measured 3.9 GB.
    /// </summary>
    private const long ElevatedGttGrowthBytes = 512L * 1024 * 1024;

    /// <summary>
    /// Verdict per model <em>and scale</em> for this device, keyed by path and scale. Scoped to the
    /// process: whether a model runs is a property of the execution provider and the accelerator,
    /// neither of which changes while the process runs. The scale is part of the key because the
    /// probe runs through the decode, which rejects an output whose geometry does not match the
    /// requested scale: a 4x page can probe a 2x model (candidate selection appends every
    /// <c>.onnx</c> as a last resort), and that verdict must not disable the model for a 2x page.
    /// A <c>false</c> is a process-lifetime verdict, so it is only recorded for a deterministic
    /// fault or after <see cref="ModelFailureRecurrenceThreshold"/> failures — see
    /// <see cref="_modelFailureCount"/>.
    /// </summary>
    private readonly Dictionary<ModelScaleKey, bool> _modelUsable = new(
        ModelScaleKeyComparer.Instance
    );

    /// <summary>
    /// Consecutive failures at one (model, scale) that have not reached the permanent verdict yet,
    /// keyed like <see cref="_modelUsable"/> and guarded by the same lock. A failure only removes a
    /// model from service once it has been seen twice without an intervening success, so a one-off
    /// provider/driver error skips the candidate for the page but leaves the model usable. Cleared by
    /// a successful run (see <see cref="ClearModelFailure"/>), so two failures that straddle a healthy
    /// page are not read as a model that cannot run.
    /// </summary>
    private readonly Dictionary<ModelScaleKey, int> _modelFailureCount = new(
        ModelScaleKeyComparer.Instance
    );

    /// <summary>Path and scale a probe verdict applies to.</summary>
    private readonly record struct ModelScaleKey(string Path, int Scale);

    /// <summary>
    /// Compares keys on the path ordinally. Case-insensitive comparison would conflate two distinct
    /// model files on a case-sensitive filesystem — every path here comes from the same candidate
    /// string it is looked up with, so no normalisation is needed — and it would disagree with the
    /// session factory and the detector, which key ordinal.
    /// </summary>
    private sealed class ModelScaleKeyComparer : IEqualityComparer<ModelScaleKey>
    {
        public static readonly ModelScaleKeyComparer Instance = new();

        public bool Equals(ModelScaleKey x, ModelScaleKey y) =>
            x.Scale == y.Scale && string.Equals(x.Path, y.Path, StringComparison.Ordinal);

        public int GetHashCode(ModelScaleKey obj) =>
            HashCode.Combine(StringComparer.Ordinal.GetHashCode(obj.Path), obj.Scale);
    }

    /// <summary>
    /// Padded tensor shape the cached session was last used at, and the model it belonged to. The
    /// WebGPU EP caches its buffers per tensor shape and exposes no API to release them, so a page
    /// whose tile shape differs from the previous one adds a second set to the cache instead of
    /// reusing the first. Measured on an RX 9070 XT with the fp16 ESRGAN at a 13 GB budget: the
    /// second page in a session, at a different shape, spilled 3.9 GB into GTT and took 25 s, while
    /// five same-shape pages in one session stayed at 82-89 MB and 7 s each. Dropping the session
    /// first costs a ~300 ms rebuild and keeps the page on the clean path.
    /// </summary>
    private readonly Lock _sessionShapeGate = new();
    private string? _sessionShapeModel;
    private (int Width, int Height) _sessionShape;

    /// <summary>
    /// Whether the single-session path (effective session capacity ≤ 1) is known to be holding the
    /// default-namespace session whose arena corresponds to <see cref="_sessionShapeModel"/> /
    /// <see cref="_sessionShape"/>, guarded by <see cref="_sessionShapeGate"/>. The registered shape
    /// alone is not enough evidence: it survives a flush, invalidation, provider demotion, a
    /// chapter/GTT release or a default-namespace LRU eviction by the detector/calibrator, any of
    /// which leaves the next fetch rebuilding a session with no arena yet. Set only after a page's
    /// attempt loop actually ran on the session, and cleared on every path that can release,
    /// invalidate or recreate that session. Only read by the capacity ≤ 1 headroom check.
    /// </summary>
    private bool _singleSessionShapeResident;

    private readonly Lock _stickyPlanGate = new();

    /// <summary>
    /// The plan the last page was inferred with, so a run of pages of the same size keeps one plan —
    /// and therefore one session — instead of re-planning each of them against a budget that moves by a
    /// few megabytes as the engine's own arena grows.
    /// <para>
    /// Measured on an RTX 5070 Ti with CUDA, 1125x1600 pages, fp16 4x ESRGAN: two consecutive pages of
    /// the same size planned 1x3 of 1125x534 (predicted peak 8342 MB) and then 2x2 of 563x800, because
    /// the budget had fallen from 8407 MB to 8333 MB — 74 MB, under 1%. That flip changed the padded
    /// tensor shape, which released the cached session and rebuilt it: about 5 s of a chapter that
    /// otherwise runs 3.6 s per page, and the falls and climbs in the VRAM plot. Pages that differ by a
    /// few pixels are not affected either way — the padded shape rounds up to a multiple of 64
    /// (<see cref="OnnxTiler.UniformTileTensorShape"/>), so a run of them shares a shape already.
    /// </para>
    /// </summary>
    private (
        string Model,
        int Width,
        int Height,
        int Scale,
        bool IsFp16,
        GpuBackend Backend,
        OnnxTiler.TileSplit Split
    ) _stickyPlan;

    /// <summary>
    /// How far the sticky plan's predicted peak may exceed the current budget before the page is
    /// re-planned instead. The wobble this exists for measured under 1%; the bound is what stops a
    /// genuinely shrinking budget from being ignored, and the memory-pressure descent remains the
    /// backstop for anything the bound lets through.
    /// </summary>
    private const double StickyPlanBudgetTolerance = 0.05;

    /// <summary>
    /// How far the budget must grow above the budget at which a padded tile shape hit memory
    /// pressure before that shape is planned again. Same 5% reasoning as
    /// <see cref="StickyPlanBudgetTolerance"/>: budgets wobble by a few megabytes between pages
    /// (and pressure can be transient), so retrying at essentially the same budget would repeat the
    /// failure. Only a meaningful increase makes the shape plausible again, and if it fails there
    /// the recorded budget is raised to the larger value.
    /// </summary>
    private const double FailedTileShapeBudgetMargin = 0.05;

    /// <summary>
    /// Upper bound on the failed-tile-shape memory. The number of distinct model/backend/shape
    /// combinations a process meets is small, but it is not trusted to stay bounded on a host that
    /// churns models or tile shapes; overflow clears the map and restarts, which only costs one
    /// repeated failed attempt per shape — never a wrong answer.
    /// </summary>
    private const int FailedTileShapeCacheCapacity = 64;

    /// <summary>
    /// Padded tile shapes that hit an allocation-type memory failure and the largest memory budget
    /// each failed at, for this process. The engine is a registered singleton, so this is
    /// process-lifetime state rather than a persistent calibration: it is the in-process memory of
    /// what actually failed, which the planner's estimate cannot know. A grid the engine had to
    /// halve away from is therefore not planned again at the same budget on the next page.
    /// <para>
    /// Keyed by model path, backend, scale, dtype precision and padded tensor shape, because the
    /// same padded shape is a different allocation problem on another model/provider/precision.
    /// Only allocation failures (<see cref="OnnxTiler.IsAllocationMemoryFailure"/>) are recorded —
    /// never device-lost/reset faults, configuration faults, cancellations or non-finite output.
    /// Guarded by <see cref="_failedTileShapeGate"/>; only this dictionary is touched under that
    /// lock, so no planner or session-factory call runs under it and it cannot invert the
    /// <see cref="_stickyPlanGate"/> / <see cref="_sessionShapeGate"/> pairing.
    /// </para>
    /// </summary>
    private readonly Dictionary<FailedTileShapeKey, long> _failedTileShapes = new();

    /// <summary>
    /// Lowest padded tile area (<c>paddedWidth * paddedHeight</c>) rejected by a provider kernel
    /// index-range overflow (e.g. ONNX Runtime's CUDA Resize signed 32-bit output pitch limit).
    /// Keyed per model/backend/scale/precision and checked independently of VRAM budget so any equal
    /// or larger tile area is skipped immediately on subsequent pages.
    /// Guarded by <see cref="_failedTileShapeGate"/>.
    /// </summary>
    private readonly Dictionary<KernelBoundKey, long> _kernelRejectedMinArea = new();

    private readonly Lock _failedTileShapeGate = new();

    private readonly record struct KernelBoundKey(
        string ModelPath,
        GpuBackend Backend,
        int Scale,
        bool IsFp16
    );

    private readonly record struct FailedTileShapeKey(
        string ModelPath,
        GpuBackend Backend,
        int Scale,
        bool IsFp16,
        int PaddedWidth,
        int PaddedHeight
    );

    /// <summary>
    /// Whether a shape whose largest observed failure was <paramref name="failedBudgetBytes"/>
    /// should still be rejected at <paramref name="budgetBytes"/>. At or below the failed budget
    /// plus the headroom margin the shape stays blocked; above it the shape may be retried. The
    /// comparison goes through double so a huge failed budget cannot overflow the multiplication.
    /// </summary>
    internal static bool IsFailedTileShapeBlockedAtBudget(
        long failedBudgetBytes,
        long budgetBytes
    ) => budgetBytes <= failedBudgetBytes * (1 + FailedTileShapeBudgetMargin);

    /// <summary>
    /// Device memory the engine's own cached session holds once it has run a page, as the planner
    /// predicted it for the tile grid that ran.
    /// <para>
    /// This is the fallback discount, used when the driver cannot answer for this process. The
    /// discount the budget normally takes is the driver's per-process figure (see
    /// <see cref="OwnSessionFootprintBytes"/>), because a prediction describes one grid: after a
    /// shape change it drops to the new grid's cost while the previous grid's arena is still
    /// resident, and it cannot see the arena growing from page to page.
    /// </para>
    /// </summary>
    private long _ownSessionPeakBytes;

    /// <summary>
    /// Device memory this process's own work added across a page (vramAfter − vramBefore), kept at
    /// its largest; the second input to the fallback discount above.
    /// </summary>
    private long _ownSessionMeasuredDeltaBytes;

    /// <summary>
    /// The predicted peak of every upscale-namespace session the engine has run a page on and the
    /// factory still holds, keyed by (model full path, variant) so the same variant on two models
    /// is accounted separately. With multi-session caching the fallback discount (used only where
    /// the driver has no per-process figure) has to cover every resident grid, not just the last
    /// one that ran, so the fallback sums these. The figures are reconciled against
    /// <see cref="IOnnxSessionFactory.GetResidentUpscaleSessionVariants"/> both after every page
    /// and when the budget is read: the factory can drop a variant on its own (an LRU eviction,
    /// a demotion flush, a capacity drop), and a stale figure would keep being charged and
    /// over-discount the budget. Guarded by <see cref="_sessionShapeGate"/>.
    /// <para>
    /// Empty while the effective capacity is 1 — the single-session behaviour keeps using
    /// <see cref="_ownSessionPeakBytes"/> alone, exactly as before.
    /// </para>
    /// </summary>
    private readonly Dictionary<(string ModelPath, string Variant), long> _residentPeakBytes =
        new();

    /// <summary>
    /// The input dtype each model resolved to, keyed by model path and the backend the session
    /// would be built on. Read by the page's dtype probe above capacity one, where fetching the
    /// upscaler through the default namespace would keep a duplicate resident. Bounded like the
    /// verdict cache: overflow clears it and restarts, which only costs the next page one
    /// temporary session — never a wrong answer.
    /// </summary>
    private readonly ConcurrentDictionary<
        (string ModelPath, GpuBackend Backend),
        bool
    > _modelInputFp16 = new();

    private readonly record struct UpscaledPage(
        byte[] Bytes,
        int Width,
        int Height,
        bool IsGrayscale,
        bool PreEncoded
    );

    /// <summary>
    ///     The upscale-namespace session a page actually ran on: the model full path and the variant
    ///     key the factory caches it under (for the single-session path, the variant the same grid
    ///     would use once multi-session caching is active). The whole-CBZ scheduler feeds this back
    ///     into replanning, next-use hints and optional preloading.
    /// </summary>
    internal readonly record struct ObservedUpscaleSession(string ModelPath, string Variant);

    private ObservedUpscaleSession? _lastObservedUpscaleSession;

    /// <summary>
    ///     The session the most recent page inference resolved to, exposed for the scheduler and tests.
    /// </summary>
    internal ObservedUpscaleSession? LastObservedUpscaleSession => _lastObservedUpscaleSession;

    public async Task UpscaleFileAsync(
        string inputPath,
        string outputPath,
        int scale,
        CompressionFormat format,
        int? quality,
        CancellationToken cancellationToken
    )
    {
        Task writeTask = await UpscaleFileStagedAsync(
            inputPath,
            outputPath,
            scale,
            format,
            quality,
            cancellationToken
        );
        await writeTask;
    }

    public async Task<Task> UpscaleFileStagedAsync(
        string inputPath,
        string outputPath,
        int scale,
        CompressionFormat format,
        int? quality,
        CancellationToken cancellationToken,
        double? grayscaleDetectionThreshold = null
    ) =>
        (
            await UpscaleFileStagedWithSessionAsync(
                inputPath,
                outputPath,
                scale,
                format,
                quality,
                cancellationToken,
                grayscaleDetectionThreshold ?? config.Value.GrayscaleDetectionThreshold
            )
        ).Write;

    /// <summary>
    ///     Like <see cref="UpscaleFileStagedAsync"/>, but also reports the model/variant session the
    ///     page's inference resolved to so the whole-CBZ scheduler can observe it, plus the per-page
    ///     execution metadata captured when inference completed.
    /// </summary>
    /// <param name="preprocessing">
    ///     What preprocessing learned about this page, or null when it reached the engine
    ///     unprocessed; the metadata copies the fields it carries.
    /// </param>
    /// <param name="pageIndex">
    ///     Page position to record on the metadata: the descriptor index in the whole-CBZ path, 0
    ///     for a standalone page (the streamed caller stamps its manifest index at emit).
    /// </param>
    private async Task<(
        Task Write,
        ObservedUpscaleSession Session,
        PageUpscaleMetadata Metadata
    )> UpscaleFileStagedWithSessionAsync(
        string inputPath,
        string outputPath,
        int scale,
        CompressionFormat format,
        int? quality,
        CancellationToken cancellationToken,
        double grayscaleDetectionThreshold,
        PreprocessedPageMetadata? preprocessing = null,
        int pageIndex = 0
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!File.Exists(inputPath))
        {
            throw new FileNotFoundException($"Input image not found: {inputPath}", inputPath);
        }

        (
            UpscaledPage Upscaled,
            ObservedUpscaleSession Session,
            PageUpscaleMetadata Metadata
        ) inferred = await Task.Run(
            async () =>
            {
                cancellationToken.ThrowIfCancellationRequested();

                using var vipsImage = NetVips.Image.NewFromFile(
                    inputPath,
                    access: NetVips.Enums.Access.Random
                );
                bool isGrayscale = IsGrayscale(vipsImage, grayscaleDetectionThreshold);
                int origWidth = vipsImage.Width;
                int origHeight = vipsImage.Height;

                // A page resolves to a preference list rather than one model: whether the most
                // preferred model can run at all is a property of the execution provider and
                // the device, and is only discovered when it returns valid output. The architecture
                // order inside that list is the configured one. It is a function rather than a value
                // because a provider demotion changes the answer — the precision comes from the
                // backend's own probe — and the retry has to rank the models for the provider that
                // will actually run.
                IReadOnlyList<string> SelectCandidates() =>
                    SelectModelCandidates(
                        ModelsDirectory,
                        isGrayscale,
                        origHeight,
                        scale,
                        ModelArchitecturePreference.Resolve(
                            config.Value.PreferredModelArchitectures
                        ),
                        // The precision the operator asked for (or the backend's own answer when the
                        // setting is unset). Which copy runs is decided here, while EngineIdentity
                        // records that same precision: with fp16 switched off but the fp16 copy ranked
                        // first anyway, the engine would run fp16 while the identity said fp32 —
                        // contradicting the setting and letting two workers that agree on the
                        // identity disagree on the pixels.
                        config.Value.ResolveUseFp16(sessionFactory.GetEffectiveBackend())
                    );

                // The alpha band is dropped, not composited. This is the same choice the detector
                // makes (SplitDetectionService) for the same reason: the reference keeps the colour
                // stored under a transparent pixel and simply discards the band, while libvips'
                // Flatten() composites onto black. The output is re-created as a 3-band image, so
                // alpha is gone either way — but flattening would bake that black into the RGB, and
                // the model would then upscale a black region where the page stored a colour.
                using var opaque = vipsImage.HasAlpha()
                    ? vipsImage.ExtractBand(0, vipsImage.Bands - 1)
                    : vipsImage.Copy();
                using var rgb =
                    opaque.Bands == 3 && opaque.Interpretation == NetVips.Enums.Interpretation.Srgb
                        ? opaque.Copy()
                        : opaque.Colourspace(NetVips.Enums.Interpretation.Srgb);
                using var ucharRgb =
                    rgb.Format == NetVips.Enums.BandFormat.Uchar
                        ? rgb.Copy()
                        : rgb.Cast(NetVips.Enums.BandFormat.Uchar);

                byte[] inputBytes = ucharRgb.WriteToMemory<byte>();

                cancellationToken.ThrowIfCancellationRequested();

                int deviceId = Math.Max(0, config.Value.SelectedDeviceIndex - 1);

                // The budget is read inside UpscaleWithModelAsync, after the first-use benchmark: that
                // benchmark and the model probe allocate device memory of their own, and a budget read
                // before them plans the page as if that memory were free.
                var (vramBefore, gttBefore) = ReadDeviceMemoryUsage(deviceId);
                // This process's own figure, from the same two points, so the discount below is what the
                // page cost *us* and not what the whole card did.
                long? processVramBefore = ReadProcessMemoryBytes(deviceId);

                (string model, string variant, byte[] upscaledBytes, bool preEncoded) =
                    await UpscaleWithFirstWorkingModelAsync(
                        inputPath,
                        SelectCandidates,
                        inputBytes,
                        origWidth,
                        origHeight,
                        scale,
                        deviceId,
                        processVramBefore,
                        allowProviderDemotion: true,
                        format,
                        isGrayscale,
                        quality,
                        cancellationToken
                    );

                UpscaledPage page = new(
                    upscaledBytes,
                    origWidth * scale,
                    origHeight * scale,
                    isGrayscale,
                    preEncoded
                );
                ObservedUpscaleSession session = new(model, variant);

                // Captured the moment inference completed, from the model path the ladder actually
                // resolved to — including the fp32/fallback/demotion outcomes, because that is the
                // file the pixels came from. The execution side is stamped by whoever persists the
                // page (the server for its local runs, the worker client for streamed pages); this
                // engine runs on both sides and cannot know which.
                PageUpscaleMetadata metadata = new()
                {
                    PageIndex = pageIndex,
                    Model = UpscaleModelMapping.FromFileNameOrUnknown(model),
                    ModelFileName = Path.GetFileName(model),
                    UpscalerVersion = EngineIdentity.BuildVersion(),
                    ExecutionSide = UpscaleExecutionSide.Unknown,
                    UpscaledAtUtc = DateTime.UtcNow,
                    OriginalWidth = preprocessing?.OriginalWidth ?? origWidth,
                    OriginalHeight = preprocessing?.OriginalHeight ?? origHeight,
                    PreprocessedWidth = preprocessing?.Width ?? origWidth,
                    PreprocessedHeight = preprocessing?.Height ?? origHeight,
                    UpscaledWidth = page.Width,
                    UpscaledHeight = page.Height,
                    ScaleFactor = scale is >= 1 and <= 4 ? (ScaleFactor)scale : ScaleFactor.Unknown,
                    MaxDimension = preprocessing?.MaxDimension,
                    MaxDimensionSelected = preprocessing?.MaxDimensionSelected,
                    MaxDimensionApplied = preprocessing?.MaxDimensionApplied,
                    SmartDownscaleFactor = preprocessing?.SmartDownscaleFactor,
                    IsGrayscale = isGrayscale,
                    // The encoding snapshot is the run's own: the format/quality parameters are
                    // exactly what the write below encodes with (quality may itself be null). The
                    // entry names stay null here — only the whole-CBZ path and the streamed worker
                    // know the archive/manifest context that fills them.
                    CompressionFormat = format,
                    Quality = quality,
                };

                // Compared against the reading taken before the page, not an absolute threshold: the
                // GTT baseline alone already sits near 1 GB on a desktop, so an absolute figure fires
                // on every page and turns the per-shape buffer cache's own reuse into a rebuild per
                // page. The per-shape growth is handled proactively in UpscaleWithModelAsync; this is
                // the safety net for anything that still grows.
                var (vramAfter, gttAfter) = ReadDeviceMemoryUsage(deviceId);
                long? processVramAfter = ReadProcessMemoryBytes(deviceId);

                // What the device charged this process for the page — the arena, a benchmark's leftover
                // session, a retry's. The next page's budget discounts it, and the figure is kept at its
                // largest rather than reassigned: a page that reuses the session adds nothing, so a
                // reassignment would drop the discount back to the prediction on every reused page and
                // the budget would wobble again. See _ownSessionMeasuredDeltaBytes.
                //
                // The driver's per-process figure is preferred for the same reason the recording prefers
                // it: the system-wide one includes every other tenant, and this figure is kept at its
                // largest, so one page on which another process allocated would inflate the budget for
                // the rest of the process.
                lock (_sessionShapeGate)
                {
                    long delta =
                        processVramBefore is { } ownBefore && processVramAfter is { } ownAfter
                            ? ownAfter - ownBefore
                            : vramAfter - vramBefore;
                    _ownSessionMeasuredDeltaBytes = Math.Max(
                        _ownSessionMeasuredDeltaBytes,
                        Math.Max(0, delta)
                    );
                }

                if (gttAfter - gttBefore > ElevatedGttGrowthBytes)
                {
                    logger.LogWarning(
                        "Elevated GPU memory growth after upscaling {InputPath}: VRAM {VramMb} MB, GTT {GttMb} MB (+{GttGrowthMb} MB). Flushing session cache to release memory.",
                        Path.GetFileName(inputPath),
                        vramAfter / (1024 * 1024),
                        gttAfter / (1024 * 1024),
                        (gttAfter - gttBefore) / (1024 * 1024)
                    );
                    // Synchronous release, not InvalidateSession: the log says the cache is flushed to
                    // free memory, and the deferred retire only marks the session for a background
                    // drain — the footprint would stay up through the next page, which then budgets
                    // against it. No inference scope is held here (the page's own ended with
                    // UpscaleWithModelAsync), which is what makes the write lock safe to take.
                    ReleaseFactorySessionsAndForgetPeaks();
                    GC.Collect();
                }

                cancellationToken.ThrowIfCancellationRequested();

                return (page, session, metadata);
            },
            cancellationToken
        );

        UpscaledPage upscaled = inferred.Upscaled;
        _lastObservedUpscaleSession = inferred.Session;

        // Encoding is CPU-only (and takes seconds for a 4x page). Handing it back as a separate
        // task lets the caller start the next page's inference instead of leaving the GPU idle.
        Task write = Task.Run(
            async () =>
            {
                cancellationToken.ThrowIfCancellationRequested();

                // Encode to a sibling temp and move only once it is complete. vips writes the file
                // incrementally, so a codec or disk failure part-way would otherwise leave a
                // truncated image where the destination should be. The CBZ path stages its archive
                // the same way for the same reason.
                string partial = PartialPath(outputPath);
                try
                {
                    if (upscaled.PreEncoded)
                    {
                        // The GPU encoder already produced the final file bytes; this is a copy, not
                        // an encode, and the staged publish below is unchanged.
                        await File.WriteAllBytesAsync(partial, upscaled.Bytes, cancellationToken);
                    }
                    else
                    {
                        WriteUpscaledPage(upscaled, partial, format, quality);
                    }
                    // Acquire only for the publish move: encoding must not hold the chapter gate.
                    using IDisposable publishGate = await ChapterArchiveWriteGate
                        .AcquireAsync(outputPath, cancellationToken)
                        .ConfigureAwait(false);
                    File.Move(partial, outputPath, overwrite: true);
                }
                finally
                {
                    if (File.Exists(partial))
                    {
                        try
                        {
                            File.Delete(partial);
                        }
                        catch { }
                    }
                }
            },
            cancellationToken
        );

        return (write, inferred.Session, inferred.Metadata);
    }

    /// <summary>
    ///     Staged single-page upscale that also reports the per-page execution metadata captured at
    ///     inference completion, alongside the deferred write task.
    /// </summary>
    public async Task<StagedUpscaleResult> UpscaleFileStagedWithMetadataAsync(
        string inputPath,
        string outputPath,
        int scale,
        CompressionFormat format,
        int? quality,
        CancellationToken cancellationToken,
        double? grayscaleDetectionThreshold = null,
        PreprocessedPageMetadata? preprocessing = null
    )
    {
        (Task Write, ObservedUpscaleSession Session, PageUpscaleMetadata Metadata) staged =
            await UpscaleFileStagedWithSessionAsync(
                inputPath,
                outputPath,
                scale,
                format,
                quality,
                cancellationToken,
                grayscaleDetectionThreshold ?? config.Value.GrayscaleDetectionThreshold,
                preprocessing
            );

        return new StagedUpscaleResult(staged.Write, staged.Metadata);
    }

    /// <summary>
    /// A sibling path the encoder writes to before the finished file is moved onto
    /// <paramref name="outputPath"/>. Kept in the same directory so the final <c>File.Move</c> stays
    /// on one volume and is atomic.
    /// </summary>
    /// <remarks>
    /// The dot prefix and the <c>.tmp</c> suffix are what <c>TempSiblingPath.IsReplacementName</c>
    /// matches, so a hard kill — which skips the delete-on-failure paths — leaves behind a file the
    /// stale-temp sweep reclaims. Ending in <c>.tmp</c> also keeps it out of the ingest scanner, which
    /// looks for <c>.cbz</c>.
    /// </remarks>
    internal static string PartialPath(string outputPath)
    {
        string directory = Path.GetDirectoryName(outputPath) ?? string.Empty;
        string name = Path.GetFileNameWithoutExtension(outputPath);
        string extension = Path.GetExtension(outputPath);
        return Path.Combine(directory, $".{name}.{Guid.NewGuid():N}{extension}.tmp");
    }

    private static void WriteUpscaledPage(
        UpscaledPage page,
        string outputPath,
        CompressionFormat format,
        int? quality
    )
    {
        using var outImage = NetVips.Image.NewFromMemory(
            page.Bytes,
            page.Width,
            page.Height,
            3,
            NetVips.Enums.BandFormat.Uchar
        );
        using var srgbImg = outImage.Copy(interpretation: NetVips.Enums.Interpretation.Srgb);

        if (page.IsGrayscale)
        {
            // True luminance, not the red plane. A grayscale page can fall back to a colour model
            // (the ladder's last rung is an IllustrationJaNai model), and that model's three
            // channels then differ slightly: keeping band 0 turns any residual channel imbalance
            // into a brightness/tint error. Colourspace(Bw) computes the weighted luminance the
            // reference uses, so the imbalance is averaged away instead of surfacing as red.
            using var bwImg = srgbImg.Colourspace(NetVips.Enums.Interpretation.Bw);
            SaveImage(bwImg, outputPath, format, quality);
        }
        else
        {
            SaveImage(srgbImg, outputPath, format, quality);
        }
    }

    public Task UpscaleCbzAsync(
        string inputCbzPath,
        string outputCbzPath,
        int scale,
        CompressionFormat format,
        int? quality,
        IProgress<UpscaleProgress>? progress,
        CancellationToken cancellationToken
    ) =>
        UpscaleCbzAsync(
            inputCbzPath,
            outputCbzPath,
            scale,
            format,
            quality,
            progress,
            (PageUpscaleSpoolContext?)null,
            cancellationToken
        );

    public Task UpscaleCbzAsync(
        string inputCbzPath,
        string outputCbzPath,
        int scale,
        CompressionFormat format,
        int? quality,
        IProgress<UpscaleProgress>? progress,
        PageUpscaleSpoolContext? spoolContext,
        CancellationToken cancellationToken
    ) =>
        // The metadata the rewrite collects is for callers that persist it; this overload's
        // contract is the archive alone, so the list is dropped here.
        DiscardPagesAsync(
            RewriteCbzAsync(
                inputCbzPath,
                outputCbzPath,
                scale,
                format,
                quality,
                progress,
                MaxArchiveEntryBytes,
                MaxArchiveBytes,
                spoolContext,
                cancellationToken
            )
        );

    /// <summary>
    ///     Whole-CBZ upscale that also reports the per-page execution metadata of every page of the
    ///     chapter, sorted by page index. Pages adopted from an existing spool carry the metadata
    ///     their journal records hold; pages whose records hold none get a degraded entry (page
    ///     index and the run's scale) rather than being left out.
    /// </summary>
    public Task<IReadOnlyList<PageUpscaleMetadata>?> UpscaleCbzWithMetadataAsync(
        string inputCbzPath,
        string outputCbzPath,
        int scale,
        CompressionFormat format,
        int? quality,
        IProgress<UpscaleProgress>? progress,
        CancellationToken cancellationToken
    ) =>
        UpscaleCbzWithMetadataAsync(
            inputCbzPath,
            outputCbzPath,
            scale,
            format,
            quality,
            progress,
            (PageUpscaleSpoolContext?)null,
            cancellationToken
        );

    public async Task<IReadOnlyList<PageUpscaleMetadata>?> UpscaleCbzWithMetadataAsync(
        string inputCbzPath,
        string outputCbzPath,
        int scale,
        CompressionFormat format,
        int? quality,
        IProgress<UpscaleProgress>? progress,
        PageUpscaleSpoolContext? spoolContext,
        CancellationToken cancellationToken
    ) =>
        await RewriteCbzAsync(
            inputCbzPath,
            outputCbzPath,
            scale,
            format,
            quality,
            progress,
            MaxArchiveEntryBytes,
            MaxArchiveBytes,
            spoolContext,
            cancellationToken
        );

    private static async Task DiscardPagesAsync(Task<IReadOnlyList<PageUpscaleMetadata>?> rewrite)
    {
        await rewrite;
    }

    /// <summary>
    /// The whole-CBZ implementation with the decompression caps as parameters.
    /// <see cref="UpscaleCbzAsync"/> passes the production constants; a test passes small values to
    /// exercise the caps against a crafted archive without generating a half-gigabyte entry.
    /// </summary>
    internal Task<IReadOnlyList<PageUpscaleMetadata>?> RewriteCbzAsync(
        string inputCbzPath,
        string outputCbzPath,
        int scale,
        CompressionFormat format,
        int? quality,
        IProgress<UpscaleProgress>? progress,
        long maxEntryBytes,
        long maxArchiveBytes,
        CancellationToken cancellationToken
    ) =>
        RewriteCbzAsync(
            inputCbzPath,
            outputCbzPath,
            scale,
            format,
            quality,
            progress,
            maxEntryBytes,
            maxArchiveBytes,
            (PageUpscaleSpoolContext?)null,
            cancellationToken
        );

    /// <summary>
    /// Whole-CBZ rewrite with an optional caller-supplied spool identity. Encoded pages live in the
    /// semi-durable <see cref="PageSpoolStore"/> attempt so a retry of the same source and pipeline
    /// adopts the committed pages; decode/extract scratch and the assembled archive stay ephemeral.
    /// Completes with the per-page execution metadata of the chapter (see
    /// <see cref="UpscaleCbzWithMetadataAsync" />); callers that only want the archive drop it.
    /// </summary>
    internal async Task<IReadOnlyList<PageUpscaleMetadata>?> RewriteCbzAsync(
        string inputCbzPath,
        string outputCbzPath,
        int scale,
        CompressionFormat format,
        int? quality,
        IProgress<UpscaleProgress>? progress,
        long maxEntryBytes,
        long maxArchiveBytes,
        PageUpscaleSpoolContext? spoolContext,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!File.Exists(inputCbzPath))
        {
            throw new FileNotFoundException($"Input CBZ not found: {inputCbzPath}", inputCbzPath);
        }

        string tempDir = Path.Combine(Path.GetTempPath(), $"cbz_upscale_{Guid.NewGuid():N}");
        // Owner-only at creation: the per-page scratch holds the chapter's private page bytes.
        DirectoryPermissions.CreateDirectoryRestricted(tempDir, logger);

        // The archive is staged next to its destination, not in tempDir: the library and /tmp are
        // different volumes in the common container/NAS layout, so publishing it out of tempDir would
        // be a cross-device copy, and a crash part-way would leave a truncated CBZ where the chapter
        // should be. A sibling path makes the publish an atomic rename on one volume. The per-page
        // scratch stays in tempDir, which is never published.
        string? finalDir = Path.GetDirectoryName(outputCbzPath);
        if (!string.IsNullOrEmpty(finalDir))
        {
            Directory.CreateDirectory(finalDir);
        }
        string tempOutCbz = PartialPath(outputCbzPath);

        PageSpoolAttempt? spoolAttempt = null;
        PageSpoolState failureState = PageSpoolState.Interrupted;
        bool published = false;

        try
        {
            string targetExt = MangaJaNaiWorkerClient.ToExtension(format);

            UpscalerConfig cfg = config.Value;
            GpuBackend resolvedBackend = sessionFactory.GetEffectiveBackend();
            bool useFp16 = cfg.ResolveUseFp16(resolvedBackend);
            string engineIdentity = EngineIdentity.ForUpscaler(cfg, resolvedBackend);
            string pipelineFingerprint = spoolContext?.PipelineFingerprint
                is { Length: > 0 } suppliedPipeline
                ? suppliedPipeline
                : ComputePipelineFingerprint(
                    cfg,
                    engineIdentity,
                    scale,
                    format,
                    quality,
                    spoolContext?.PreprocessingFingerprint
                );

            string sourceFingerprint = spoolContext?.SourceFingerprint
                is { Length: > 0 } suppliedSource
                ? suppliedSource
                : await ComputeFileSha256HexAsync(inputCbzPath, cancellationToken);

            string taskKey = !string.IsNullOrWhiteSpace(spoolContext?.TaskKey)
                ? spoolContext!.TaskKey
                : "local-"
                    + Sha256Hex(
                        NormalizeSpoolPath(inputCbzPath) + "|" + NormalizeSpoolPath(outputCbzPath)
                    );
            string destinationIdentity = !string.IsNullOrWhiteSpace(
                spoolContext?.DestinationIdentity
            )
                ? spoolContext!.DestinationIdentity!
                : NormalizeSpoolPath(outputCbzPath);

            long configuredMaxSpool = cfg.ResolvedMaxSpoolBytesPerTask;
            long maxTaskBytes = Math.Min(
                configuredMaxSpool > 0 ? configuredMaxSpool : MaxArchiveBytes,
                maxArchiveBytes
            );

            PageSpoolAttempt? openedAttempt = null;
            List<PageSpoolPageDescriptor> descriptors = [];
            using (ZipArchive inArchive = ZipFile.OpenRead(inputCbzPath))
            {
                List<PlannedPage> plannedPages = BuildPagePlan(inArchive, targetExt, inputCbzPath);
                descriptors = plannedPages.Select(page => page.Descriptor).ToList();

                string identity = ComputeSpoolIdentity(
                    sourceFingerprint,
                    scale,
                    format,
                    quality,
                    pipelineFingerprint,
                    descriptors.Count
                );

                PageSpoolOpenRequest request = new(
                    taskKey,
                    null,
                    identity,
                    engineIdentity,
                    pipelineFingerprint,
                    sourceFingerprint,
                    destinationIdentity,
                    descriptors,
                    maxTaskBytes,
                    string.IsNullOrWhiteSpace(spoolContext?.SourcePath)
                        ? inputCbzPath
                        : spoolContext!.SourcePath
                );

                PageSpoolAttempt attempt = _pageSpoolStore.OpenOrAdopt(request);
                openedAttempt = attempt;
                spoolAttempt = attempt;

                ReconcileAdoptedPages(attempt);

                int total = descriptors.Count;
                int current = 0;

                var adoptedIndexes = new HashSet<int>(attempt.Completed);
                foreach (PageSpoolPageDescriptor descriptor in descriptors)
                {
                    if (!adoptedIndexes.Contains(descriptor.Index))
                    {
                        continue;
                    }

                    current++;
                    progress?.Report(
                        new UpscaleProgress(
                            total,
                            current,
                            "Upscaling",
                            $"Upscaled {Path.GetFileName(descriptor.SourceName)}"
                        )
                    );
                }

                var metadataLookup = new PageMetadataLookup(spoolContext?.PageMetadata);
                var plannedByIndex = plannedPages.ToDictionary(page => page.Descriptor.Index);
                List<int> missingIndexes = plannedPages
                    .Where(page => !attempt.Completed.Contains(page.Descriptor.Index))
                    .Select(page => page.Descriptor.Index)
                    .ToList();

                // Provisional model hint per (grayscale, height): the first candidate the engine's
                // own selection would pick for that page shape. It makes two pages with the same
                // metadata group together before any page has run; the observed model replaces it
                // as soon as a page resolves, and a difference triggers a replan for the rest. The
                // shared resolver and key builder are the same ones the streamed worker uses, so the
                // two planning paths cannot drift.
                var planContext = new PagePlanContext(
                    scale,
                    targetExt,
                    useFp16,
                    resolvedBackend.ToString(),
                    ProvisionalModelHintResolver.Create(
                        ModelsDirectory,
                        scale,
                        useFp16,
                        cfg.PreferredModelArchitectures,
                        logger
                    )
                );

                var planEntries = new Dictionary<int, PagePlanEntry>(missingIndexes.Count);
                foreach (int pageIndex in missingIndexes)
                {
                    PlannedPage page = plannedByIndex[pageIndex];
                    PageImageMetadata? metadata;
                    if (
                        metadataLookup.TryGet(
                            page.Descriptor.SourceName,
                            out PreprocessedPageMetadata? found
                        )
                    )
                    {
                        metadata = PagePlanBuilder.FromPreprocessed(found);
                    }
                    else
                    {
                        // The local engine deliberately treats a header-only fallback read as low
                        // confidence even when the header is definitive grayscale; preprocessing
                        // metadata is the trusted source.
                        metadata = PageImageHeaderReader.ReadFromZipEntry(
                            page.Entry,
                            logger,
                            definitiveGrayscaleIsConfident: false
                        );
                    }

                    planEntries[pageIndex] = PagePlanBuilder.BuildEntry(
                        pageIndex,
                        metadata,
                        planContext
                    );
                }

                List<SessionUseHint>? lastHints = null;
                long lastHintEpoch = -1;
                ObservedUpscaleSession? currentObserved = null;
                int deviceId = Math.Max(0, cfg.SelectedDeviceIndex - 1);

                var tracker = new PagePlanTracker<ObservedUpscaleSession>(
                    planEntries.Values.OrderBy(entry => entry.PageIndex),
                    cfg.PageGrouping
                );

                // Next-use hints are advisory: only upcoming pages whose session has already been
                // observed earlier in this chapter contribute; an unknown key is skipped rather than
                // guessed. The list is only pushed when it actually changes (or the factory bumped
                // its epoch, e.g. after an internal flush that dropped the previous hints).
                void UpdateSessionHints()
                {
                    List<SessionUseHint> hints = [];
                    var seen = new HashSet<(string ModelPath, string Variant)>();
                    foreach (int pageIndex in tracker.Order)
                    {
                        if (tracker.IsProcessed(pageIndex))
                        {
                            continue;
                        }

                        if (
                            !tracker.TryGetEntry(pageIndex, out PagePlanEntry? entry)
                            || !tracker.TryGetObserved(
                                entry.Key,
                                out ObservedUpscaleSession observed
                            )
                        )
                        {
                            continue;
                        }

                        if (seen.Add((observed.ModelPath, observed.Variant)))
                        {
                            hints.Add(
                                new SessionUseHint(
                                    observed.ModelPath,
                                    observed.Variant,
                                    hints.Count
                                )
                            );
                        }
                    }

                    long epoch = sessionFactory.UpscaleSessionHintEpoch;
                    if (
                        lastHints is not null
                        && epoch == lastHintEpoch
                        && HintsEqual(lastHints, hints)
                    )
                    {
                        return;
                    }

                    sessionFactory.SetUpscaleSessionHints(hints);
                    lastHints = hints;
                    lastHintEpoch = sessionFactory.UpscaleSessionHintEpoch;
                }

                UpdateSessionHints();

                // Pipelined: while the next page runs its inference, the previous page's encode is
                // awaited and committed to the spool. Only this loop drives the pending tuple.
                (
                    PlannedPage Page,
                    string TempIn,
                    string TempOut,
                    Task Write,
                    PageUpscaleMetadata Metadata
                )? pending = null;

                async Task FinalizePendingAsync()
                {
                    if (pending is not { } p)
                    {
                        return;
                    }
                    pending = null;

                    try
                    {
                        await p.Write;
                        PageSpoolCommitResult commitResult = await _pageSpoolStore.ImportPageAsync(
                            attempt,
                            p.Page.Descriptor.Index,
                            p.TempOut,
                            deleteSource: true,
                            maxTaskBytes,
                            cancellationToken,
                            // Journaled with the page so an adoption of this attempt — by a later
                            // run or a restart — recovers the metadata instead of degrading it.
                            p.Metadata
                        );
                        switch (commitResult)
                        {
                            case PageSpoolCommitResult.Committed:
                            case PageSpoolCommitResult.Duplicate:
                                break;
                            case PageSpoolCommitResult.OverBudget:
                                throw new InvalidDataException(
                                    $"Upscaled page {p.Page.Descriptor.Index} ('{p.Page.Descriptor.OutputName}') exceeds the per-task spool budget of {maxTaskBytes} bytes."
                                );
                            case PageSpoolCommitResult.CapacityExceeded:
                                throw new PageSpoolCapacityException(
                                    "The page spool reached its capacity while committing an upscaled page."
                                );
                            case PageSpoolCommitResult.AttemptClosed:
                                throw new IOException(
                                    "The page spool attempt was closed while committing an upscaled page."
                                );
                            case PageSpoolCommitResult.IdentityMismatch:
                                throw new InvalidOperationException(
                                    $"The page spool attempt no longer matches page {p.Page.Descriptor.Index} ('{p.Page.Descriptor.OutputName}')."
                                );
                            default:
                                throw new InvalidOperationException(
                                    $"Unexpected page spool commit result {commitResult}."
                                );
                        }
                    }
                    finally
                    {
                        TryDeleteFile(p.TempIn);
                        TryDeleteFile(p.TempOut);
                    }

                    current++;
                    progress?.Report(
                        new UpscaleProgress(
                            total,
                            current,
                            "Upscaling",
                            $"Upscaled {p.Page.Entry.Name}"
                        )
                    );
                }

                try
                {
                    // Total decompressed bytes read out of source pages for extraction: bounded by
                    // the per-entry and per-archive ceilings exactly like the old path. The
                    // assembler applies the archive ceiling to the output archive as a whole
                    // (pass-through entries plus the committed page bytes).
                    long sourceArchiveBytes = 0;
                    while (true)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        int? nextIndex = tracker.NextUpcomingIndex();
                        if (nextIndex is not { } pageIndex)
                        {
                            break;
                        }

                        PlannedPage page = plannedByIndex[pageIndex];
                        PagePlanEntry plannedEntry = tracker.GetEntry(pageIndex);
                        PagePlanKey predictedKey = plannedEntry.Key;

                        UpdateSessionHints();

                        progress?.Report(
                            new UpscaleProgress(
                                total,
                                current,
                                "Upscaling",
                                $"Upscaling {page.Entry.Name}"
                            )
                        );

                        // Index-only input name: a source entry's stem can contain characters the
                        // host OS cannot put in a filename ("a:b.jpg" is legal on Linux and not on
                        // Windows), and building that path would fail the chapter permanently. The
                        // extension is kept so the decoder still gets a format hint; it is always a
                        // supported image extension because the entry was filtered on it.
                        string tempInPage = Path.Combine(
                            tempDir,
                            $"in_{page.Descriptor.Index}{Path.GetExtension(page.Entry.Name)}"
                        );
                        string tempOutPage = Path.Combine(
                            tempDir,
                            $"out_{page.Descriptor.Index}{targetExt}"
                        );

                        // Bounded decompression: the entry's declared length is not trusted (it can
                        // be unavailable, and a crafted archive can misdeclare it), so the bytes that
                        // actually pass through are counted. An oversized page fails the whole
                        // chapter — the same deterministic failure the streamed path applies to a
                        // page over its cap — instead of filling temp disk or process memory.
                        using (Stream entryStream = page.Entry.Open())
                        using (
                            FileStream pageFile = new(
                                tempInPage,
                                FileMode.Create,
                                FileAccess.Write,
                                FileShare.None
                            )
                        )
                        {
                            sourceArchiveBytes += ArchiveEntryCopier.CopyWithLimits(
                                entryStream,
                                pageFile,
                                maxEntryBytes,
                                maxArchiveBytes,
                                sourceArchiveBytes,
                                page.Entry.FullName
                            );
                        }

                        // The page's preprocessing metadata, when preprocessing recorded one: the
                        // execution metadata copies the fields it carries, and the engine's own
                        // decode remains the source for anything it does not.
                        metadataLookup.TryGet(
                            page.Descriptor.SourceName,
                            out PreprocessedPageMetadata? pagePreprocessing
                        );

                        Task<(
                            Task Write,
                            ObservedUpscaleSession Session,
                            PageUpscaleMetadata Metadata
                        )> inference = UpscaleFileStagedWithSessionAsync(
                            tempInPage,
                            tempOutPage,
                            scale,
                            format,
                            quality,
                            cancellationToken,
                            // The whole-CBZ path has no server-resolved preprocessing to
                            // honour: the archive is upscaled under the worker's own
                            // configuration, exactly as before the streamed threshold existed.
                            config.Value.GrayscaleDetectionThreshold,
                            pagePreprocessing,
                            page.Descriptor.Index
                        );

                        try
                        {
                            await FinalizePendingAsync();
                        }
                        catch
                        {
                            // Never leave inference or an encode in flight while the temp dir is
                            // torn down.
                            await ObserveStagedWithSessionAsync(inference);
                            TryDeleteFile(tempInPage);
                            TryDeleteFile(tempOutPage);
                            throw;
                        }

                        (
                            Task Write,
                            ObservedUpscaleSession Session,
                            PageUpscaleMetadata Metadata
                        ) inferred;
                        try
                        {
                            inferred = await inference;
                        }
                        catch
                        {
                            TryDeleteFile(tempInPage);
                            TryDeleteFile(tempOutPage);
                            throw;
                        }
                        pending = (
                            page,
                            tempInPage,
                            tempOutPage,
                            inferred.Write,
                            // The engine's record carries the run facts; the archive context the
                            // engine cannot know — which source entry this page came from and which
                            // output entry it becomes — is stamped here, before the journal commit.
                            StampPageIdentity(inferred.Metadata, pagePreprocessing, page.Descriptor)
                        );
                        tracker.MarkProcessed(pageIndex);
                        currentObserved = inferred.Session;

                        // Observed session feedback: the page resolved to a concrete model/variant.
                        // Record it for hints and, when it contradicts the predicted model, the shared
                        // tracker corrects the matching keys and re-plans only the pages that have not
                        // run yet; committed pages are untouched.
                        ObservedUpscaleSession observed = inferred.Session;
                        var observedKey = predictedKey with
                        {
                            ModelHint = Path.GetFileName(observed.ModelPath),
                        };
                        tracker.UpdateObserved(pageIndex, observedKey, observed);
                        UpdateSessionHints();

                        if (cfg.PreloadSessions)
                        {
                            int? upcoming = tracker.NextUpcomingIndex();
                            if (
                                upcoming is { } upcomingIndex
                                && tracker.TryGetEntry(
                                    upcomingIndex,
                                    out PagePlanEntry? upcomingEntry
                                )
                                && tracker.TryGetObserved(
                                    upcomingEntry.Key,
                                    out ObservedUpscaleSession nextObserved
                                )
                            )
                            {
                                TryPreloadSessionForNextUse(
                                    currentObserved,
                                    nextObserved,
                                    resolvedBackend,
                                    deviceId,
                                    cancellationToken
                                );
                            }
                        }
                    }

                    await FinalizePendingAsync();
                }
                finally
                {
                    if (pending is { } leftover)
                    {
                        pending = null;
                        await ObserveAsync(leftover.Write);
                        TryDeleteFile(leftover.TempIn);
                        TryDeleteFile(leftover.TempOut);
                    }
                }
            }

            // The output archive is assembled only after every page is committed to the spool.
            // Assembly also validates that the source archive's image entry set still matches the
            // resolved descriptors, throwing PageStreamRestartException if the source changed.
            PageSpoolAttempt committedAttempt = openedAttempt!;
            PageSpoolArchiveAssembler.Assemble(
                inputCbzPath,
                descriptors,
                index => committedAttempt.PagePath(index),
                tempOutCbz,
                maxEntryBytes,
                maxArchiveBytes,
                // Pass 0: the assembler counts the copied page bytes itself against maxArchiveBytes.
                precomputedPageBytes: 0
            );

            // Overwrite in one step: deleting the destination first would leave a window in which the
            // chapter does not exist at all, and the move itself is atomic because the staged archive
            // is a sibling on the same volume. The gate covers only the publish move, not the encoding.
            using (
                IDisposable publishGate = await ChapterArchiveWriteGate
                    .AcquireAsync(outputCbzPath, cancellationToken)
                    .ConfigureAwait(false)
            )
            {
                File.Move(tempOutCbz, outputCbzPath, overwrite: true);
                published = true;
            }

            _pageSpoolStore.MarkState(committedAttempt, PageSpoolState.Published);
            _pageSpoolStore.CloseAttempt(committedAttempt, PageSpoolState.Published);

            // Every page is committed: report the metadata the spool holds for each, in page
            // order. A page whose journal record carries none (a spool committed before per-page
            // metadata existed, or a duplicate re-commit that kept the old record) gets a degraded
            // entry — page index and this run's scale — rather than being left out, so the caller
            // can describe every page of the chapter. Adopted records and degraded fallbacks are
            // additionally completed with the page identity and the encoding snapshot: the
            // attempt's identity pins the scale/format/quality of this run, so a record predating
            // those fields is completed from the descriptor's names and this run's format/quality
            // instead of staying unknown — every returned page carries a name and an encoding.
            return
            [
                .. descriptors
                    .OrderBy(descriptor => descriptor.Index)
                    .Select(descriptor =>
                        committedAttempt.PageMetadata.TryGetValue(
                            descriptor.Index,
                            out PageUpscaleMetadata? stored
                        )
                            ? CompleteAdoptedPageMetadata(stored, descriptor, format, quality)
                            : new PageUpscaleMetadata
                            {
                                PageIndex = descriptor.Index,
                                ScaleFactor = scale is >= 1 and <= 4
                                    ? (ScaleFactor)scale
                                    : ScaleFactor.Unknown,
                                SourceEntryName = NormalizeEntryNameOrNull(descriptor.SourceName),
                                OutputEntryName = NormalizeEntryNameOrNull(descriptor.OutputName),
                                CompressionFormat = format,
                                Quality = quality,
                            }
                    ),
            ];
        }
        catch (OperationCanceledException)
        {
            failureState = PageSpoolState.Interrupted;
            throw;
        }
        catch (IOException)
        {
            // Includes PageSpoolException (contention/capacity) and disk/network transient errors:
            // the committed pages stay resumable.
            failureState = PageSpoolState.Interrupted;
            throw;
        }
        catch (UnauthorizedAccessException)
        {
            failureState = PageSpoolState.Interrupted;
            throw;
        }
        catch (Exception ex) when (IsTransientSpoolFailure(ex))
        {
            failureState = PageSpoolState.Interrupted;
            throw;
        }
        catch
        {
            // Deterministic terminal failures (InvalidDataException/archive limits, unsupported
            // input, source/descriptor mismatch) abandon the attempt so it is never adopted.
            failureState = PageSpoolState.Abandoned;
            throw;
        }
        finally
        {
            if (spoolAttempt is not null)
            {
                try
                {
                    if (published)
                    {
                        if (!spoolAttempt.Closed)
                        {
                            _pageSpoolStore.CloseAttempt(spoolAttempt, PageSpoolState.Published);
                        }

                        if (!RetainTerminalAttemptsForTests)
                        {
                            _pageSpoolStore.DeleteAttemptDirectory(spoolAttempt.Directory);
                        }
                    }
                    else
                    {
                        if (!spoolAttempt.Closed)
                        {
                            _pageSpoolStore.CloseAttempt(spoolAttempt, failureState);
                        }

                        if (
                            failureState == PageSpoolState.Abandoned
                            && !RetainTerminalAttemptsForTests
                        )
                        {
                            _pageSpoolStore.DeleteAttemptDirectory(spoolAttempt.Directory);
                        }
                    }
                }
                catch (Exception ex)
                {
                    logger.LogWarning(
                        ex,
                        "Failed to record terminal state for page spool attempt {Attempt}.",
                        spoolAttempt.AttemptId
                    );
                }
            }

            // Released whether the chapter succeeded, failed or was cancelled, exactly as the streamed
            // path does in its own finally. On the success-only path a chapter that failed (or timed
            // out) kept its session — and every buffer the provider grew for it — alive into its own
            // retry, and the next chapter planned its budget against memory the process did not
            // actually own. The flush is synchronous because the deferred InvalidateAllSessions drain
            // would still be waiting on a scope when the next chapter began. No inference scope is
            // held here (every page's inference and encode was awaited above), so taking the write
            // lock on this thread is safe.
            try
            {
                // Hints and any in-flight preload belong to this chapter's plan; drop them before the
                // synchronous session flush so a preload cannot race the teardown.
                sessionFactory.ClearUpscaleSessionHints();
                ReleaseFactorySessionsAndForgetPeaks();
                GC.Collect();
            }
            catch (ObjectDisposedException)
            {
                // Shutdown raced the chapter; the factory is already freeing what it owns.
            }

            try
            {
                // The staged archive is a sibling of the destination, so it is not inside tempDir.
                if (File.Exists(tempOutCbz))
                {
                    File.Delete(tempOutCbz);
                }

                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
            catch { }
        }
    }

    private readonly record struct PlannedPage(
        ZipArchiveEntry Entry,
        PageSpoolPageDescriptor Descriptor
    );

    /// <summary>
    ///     Stamps the per-page identity onto the metadata a page's inference captured: the source
    ///     entry is the preprocessed page's original entry when preprocessing recorded one (a
    ///     format conversion renames the page, and the original entry is the pairing key), else
    ///     the descriptor's source name; the output entry is the descriptor's output name. Both
    ///     normalize to the archive entry form.
    /// </summary>
    private static PageUpscaleMetadata StampPageIdentity(
        PageUpscaleMetadata metadata,
        PreprocessedPageMetadata? preprocessing,
        PageSpoolPageDescriptor descriptor
    ) =>
        metadata with
        {
            SourceEntryName = NormalizeEntryNameOrNull(
                preprocessing?.OriginalEntryName ?? descriptor.SourceName
            ),
            OutputEntryName = NormalizeEntryNameOrNull(descriptor.OutputName),
        };

    /// <summary>
    ///     Completes a journal-adopted record with the page identity and the encoding snapshot it
    ///     lacks. The attempt's identity pins the scale/format/quality of the run that adopted it,
    ///     so a record predating those fields is completed from the descriptor's names and the
    ///     current run's format/quality rather than left unknown; fields the record already
    ///     carries (including a defined 0 = Avif) are kept.
    /// </summary>
    private static PageUpscaleMetadata CompleteAdoptedPageMetadata(
        PageUpscaleMetadata stored,
        PageSpoolPageDescriptor descriptor,
        CompressionFormat format,
        int? quality
    ) =>
        stored with
        {
            SourceEntryName = stored.SourceEntryName
                ?? NormalizeEntryNameOrNull(descriptor.SourceName),
            OutputEntryName = stored.OutputEntryName
                ?? NormalizeEntryNameOrNull(descriptor.OutputName),
            CompressionFormat = stored.CompressionFormat ?? format,
            Quality = stored.Quality ?? quality,
        };

    /// <summary>
    ///     Normalizes a relative archive entry name to the canonical form (forward slashes, no
    ///     leading <c>./</c> or <c>/</c>), or null when empty.
    /// </summary>
    private static string? NormalizeEntryNameOrNull(string? entryName)
    {
        if (string.IsNullOrWhiteSpace(entryName))
        {
            return null;
        }

        string normalized = PreprocessedPageMetadata.NormalizeEntryName(entryName);
        return normalized.Length == 0 ? null : normalized;
    }

    /// <summary>
    /// Resolves the source archive's image entries into spool page descriptors using the shared
    /// <see cref="ArchivePageEnumerator"/> selection/naming rules also used by the streamed manifest
    /// path: supported, safe image entries in natural name order, first occurrence of a duplicate
    /// entry name winning, with same-stem output-name collisions disambiguated through the shared
    /// helper.
    /// </summary>
    private List<PlannedPage> BuildPagePlan(
        ZipArchive inArchive,
        string targetExt,
        string inputCbzPath
    )
    {
        // Shared selection/order/naming with the server's streamed manifest builders; an entry name
        // that escapes the archive (absolute or parent-traversing) must never be written into the
        // output.
        List<ZipArchiveEntry> ordered = ArchivePageEnumerator.SelectOrderedImageEntries(
            inArchive,
            entryName =>
                logger.LogWarning(
                    "Skipping archive entry {Entry} of {InputPath}: its name could escape the output archive.",
                    entryName,
                    Path.GetFileName(inputCbzPath)
                )
        );

        var outputNames = new HashSet<string>(StringComparer.Ordinal);
        var pages = new List<PlannedPage>(ordered.Count);
        int index = 0;
        foreach (ZipArchiveEntry entry in ordered)
        {
            // Resolve the output name per entry, preserving the entry's folder. Two entries in
            // one folder can share a stem (001.jpg + 001.png) and thus an output name; disambiguate
            // so both pages survive.
            string outputName = ArchivePageEnumerator.UniqueOutputName(
                ArchivePageEnumerator.ReplaceExtension(entry.FullName, targetExt),
                outputNames
            );

            pages.Add(
                new PlannedPage(
                    entry,
                    new PageSpoolPageDescriptor(index, entry.FullName, outputName)
                )
            );
            index++;
        }

        return pages;
    }

    /// <summary>
    /// Re-checks adopted pages against the files on disk. The store validates and truncates the
    /// journal when it adopts an attempt; this also covers a handle already held by this store
    /// whose page file was removed since the commit.
    /// </summary>
    private static void ReconcileAdoptedPages(PageSpoolAttempt attempt)
    {
        lock (attempt.CommitGate)
        {
            foreach (int index in attempt.Completed.ToArray())
            {
                string pagePath = attempt.PagePath(index);
                bool present = File.Exists(pagePath);
                if (present && attempt.PageSizes.TryGetValue(index, out long expectedLength))
                {
                    present = new FileInfo(pagePath).Length == expectedLength;
                }

                if (!present)
                {
                    attempt.Completed.Remove(index);
                    attempt.PageSizes.Remove(index);
                    // The metadata described a page that is no longer on disk; keeping it would
                    // report a page the spool does not hold.
                    attempt.PageMetadata.Remove(index);
                }
            }

            attempt.RecalculateTotalBytes();
        }
    }

    private static bool IsTransientSpoolFailure(Exception ex) =>
        ExceptionChain.Contains(ex, current =>
            current
                is OperationCanceledException
                    or IOException
                    or UnauthorizedAccessException
                    or TimeoutException
                    or ObjectDisposedException
                    or NonFiniteModelOutputException
            || OnnxTiler.IsMemoryException(current)
        );

    /// <summary>
    ///     Looks up preprocessing metadata for a page by its normalized archive entry name, with a
    ///     filename fallback when the caller's keys were produced for a different directory prefix.
    /// </summary>
    private sealed class PageMetadataLookup
    {
        private readonly Dictionary<string, PreprocessedPageMetadata> _byEntry = new(
            StringComparer.Ordinal
        );
        private readonly Dictionary<string, List<PreprocessedPageMetadata>> _byFileName = new(
            StringComparer.Ordinal
        );

        public PageMetadataLookup(IReadOnlyDictionary<string, PreprocessedPageMetadata>? metadata)
        {
            if (metadata is null)
            {
                return;
            }

            foreach (KeyValuePair<string, PreprocessedPageMetadata> pair in metadata)
            {
                PreprocessedPageMetadata value = pair.Value;
                string normalizedValue = PreprocessedPageMetadata.NormalizeEntryName(
                    string.IsNullOrEmpty(value.EntryName) ? pair.Key : value.EntryName
                );
                value = value with { EntryName = normalizedValue };
                string key = PreprocessedPageMetadata.NormalizeEntryName(pair.Key);
                _byEntry[key] = value;

                string fileName = Path.GetFileName(normalizedValue);
                if (string.IsNullOrEmpty(fileName))
                {
                    continue;
                }

                if (!_byFileName.TryGetValue(fileName, out List<PreprocessedPageMetadata>? list))
                {
                    list = [];
                    _byFileName[fileName] = list;
                }

                list.Add(value);
            }
        }

        public bool TryGet(string sourceName, out PreprocessedPageMetadata? metadata)
        {
            string normalized = PreprocessedPageMetadata.NormalizeEntryName(sourceName);
            if (_byEntry.TryGetValue(normalized, out PreprocessedPageMetadata? exact))
            {
                metadata = exact;
                return true;
            }

            string fileName = Path.GetFileName(normalized);
            if (
                !string.IsNullOrEmpty(fileName)
                && _byFileName.TryGetValue(fileName, out List<PreprocessedPageMetadata>? matches)
                && matches.Count > 0
            )
            {
                PreprocessedPageMetadata first = matches[0];
                // Only an unambiguous filename match is trusted; two different entries sharing a
                // basename cannot be told apart without the full relative path.
                if (
                    matches.All(match =>
                        string.Equals(match.EntryName, first.EntryName, StringComparison.Ordinal)
                    )
                )
                {
                    metadata = first;
                    return true;
                }
            }

            metadata = null;
            return false;
        }
    }

    private static bool HintsEqual(
        IReadOnlyList<SessionUseHint> first,
        IReadOnlyList<SessionUseHint> second
    )
    {
        if (first.Count != second.Count)
        {
            return false;
        }

        for (int i = 0; i < first.Count; i++)
        {
            if (
                !string.Equals(first[i].ModelPath, second[i].ModelPath, StringComparison.Ordinal)
                || !string.Equals(first[i].Variant, second[i].Variant, StringComparison.Ordinal)
                || first[i].Distance != second[i].Distance
            )
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    ///     Optionally preloads the next page's already-observed session between pages, when the
    ///     operator enabled preloading, the effective backend is CUDA, the cache can hold more than one
    ///     session, the session is known and not resident, and the measured VRAM budget has room for
    ///     the estimated footprint. Best-effort: a failure never fails the page or chapter.
    /// </summary>
    private void TryPreloadSessionForNextUse(
        ObservedUpscaleSession? current,
        ObservedUpscaleSession next,
        GpuBackend resolvedBackend,
        int deviceId,
        CancellationToken cancellationToken
    )
    {
        if (resolvedBackend != GpuBackend.CUDA)
        {
            return;
        }

        if (sessionFactory.GetEffectiveSessionCapacity() <= 1)
        {
            return;
        }

        if (
            current is { } currentSession
            && string.Equals(currentSession.ModelPath, next.ModelPath, StringComparison.Ordinal)
            && string.Equals(currentSession.Variant, next.Variant, StringComparison.Ordinal)
        )
        {
            return;
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(next.ModelPath);
        }
        catch (Exception ex)
            when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return;
        }

        IReadOnlyList<(string ModelPath, string Variant)> resident =
            sessionFactory.GetResidentUpscaleSessionVariants();
        if (resident.Contains((fullPath, next.Variant)))
        {
            return;
        }

        long estimate;
        lock (_sessionShapeGate)
        {
            if (
                _residentPeakBytes.TryGetValue((fullPath, next.Variant), out long knownPeak)
                && knownPeak > 0
            )
            {
                estimate = knownPeak;
            }
            else
            {
                estimate = _ownSessionPeakBytes;
            }
        }

        // Unknown footprint: never speculate against a card we cannot size the session for.
        if (estimate <= 0 || !HasVramSlackForPreload(estimate, deviceId))
        {
            return;
        }

        try
        {
            bool preloaded = sessionFactory.TryPreloadUpscaleSession(
                next.ModelPath,
                next.Variant,
                cancellationToken
            );
            logger.LogDebug(
                "Optional upscale session preload for {Model} (variant {Variant}, estimated {EstimateMb} MB) {Outcome}.",
                Path.GetFileName(next.ModelPath),
                next.Variant,
                estimate / (1024 * 1024),
                preloaded ? "built" : "skipped"
            );
        }
        catch (Exception ex)
        {
            logger.LogDebug(
                ex,
                "Optional upscale session preload for {Model} failed; continuing without it.",
                Path.GetFileName(next.ModelPath)
            );
        }
    }

    /// <summary>
    ///     Whether the measured VRAM budget has room for a preload of <paramref name="estimatedBytes" />.
    ///     Uses the same automatic budget (free VRAM less utilization fraction and safety margin) the
    ///     page planner uses; an unknown/zero estimate never qualifies. Isolated as a seam so the
    ///     preload gate can be tested without a GPU.
    /// </summary>
    protected internal virtual bool HasVramSlackForPreload(long estimatedBytes, int deviceId)
    {
        if (estimatedBytes <= 0)
        {
            return false;
        }

        long budget = ReadAutoVramBudget(deviceId, ownSessionBytes: 0);
        return budget >= estimatedBytes;
    }

    private static string ComputePipelineFingerprint(
        UpscalerConfig cfg,
        string engineIdentity,
        int scale,
        CompressionFormat format,
        int? quality,
        string? preprocessingFingerprintOverride = null
    )
    {
        string preprocessingFingerprint = !string.IsNullOrEmpty(preprocessingFingerprintOverride)
            ? preprocessingFingerprintOverride
            : ImagePreprocessingFingerprint.Compute(ImagePreprocessingOptions.FromConfig(cfg));
        var material = new StringBuilder("local-cbz-pipeline|v1|");
        material.Append("input=cbz|");
        material.Append("format=").Append((int)format).Append('|');
        material.Append("ext=").Append(MangaJaNaiWorkerClient.ToExtension(format)).Append('|');
        material.Append("scale=").Append(scale.ToString(CultureInfo.InvariantCulture)).Append('|');
        material
            .Append("quality=")
            .Append(quality?.ToString(CultureInfo.InvariantCulture) ?? "default")
            .Append('|');
        // Preprocessing is deliberately separate from the engine identity: the local whole-CBZ path
        // owns preprocessing while the worker engine identity excludes server-owned preprocessing.
        material.Append("preprocessing=").Append(preprocessingFingerprint).Append('|');
        // Everything engine-specific (backend, precision, tiling, architectures, memory budget,
        // AVIF encoder/chroma, models/build/runtime and CudaPreferNhwc) comes from the canonical
        // engine identity so these inputs cannot drift from what a worker hashes.
        material.Append("engineIdentity=").Append(engineIdentity);
        return Sha256Hex(material.ToString());
    }

    private static string ComputeSpoolIdentity(
        string sourceFingerprint,
        int scale,
        CompressionFormat format,
        int? quality,
        string pipelineFingerprint,
        int pageCount
    )
    {
        var material = new StringBuilder("local-cbz-source|v1|");
        material.Append("source=").Append(sourceFingerprint).Append('|');
        material.Append("format=").Append((int)format).Append('|');
        material.Append("scale=").Append(scale.ToString(CultureInfo.InvariantCulture)).Append('|');
        material
            .Append("quality=")
            .Append(quality?.ToString(CultureInfo.InvariantCulture) ?? "default")
            .Append('|');
        material.Append("pipeline=").Append(pipelineFingerprint).Append('|');
        material.Append("pages=").Append(pageCount.ToString(CultureInfo.InvariantCulture));
        return Sha256Hex(material.ToString());
    }

    private static string NormalizeSpoolPath(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception ex)
            when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path;
        }
    }

    private static string Sha256Hex(string material) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(material)));

    private static async Task<string> ComputeFileSha256HexAsync(
        string path,
        CancellationToken cancellationToken
    )
    {
        await using FileStream stream = new(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 81920,
            FileOptions.Asynchronous | FileOptions.SequentialScan
        );
        using var sha256 = SHA256.Create();
        byte[] hash = await sha256.ComputeHashAsync(stream, cancellationToken);
        return Convert.ToHexStringLower(hash);
    }

    private static async Task ObserveAsync(Task task)
    {
        try
        {
            await task;
        }
        catch { }
    }

    private static async Task ObserveStagedAsync(Task<Task> staged)
    {
        try
        {
            await await staged;
        }
        catch { }
    }

    private static async Task ObserveStagedWithSessionAsync(
        Task<(Task Write, ObservedUpscaleSession Session, PageUpscaleMetadata Metadata)> staged
    )
    {
        try
        {
            (Task write, _, _) = await staged;
            await write;
        }
        catch { }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch { }
    }

    /// <summary>
    ///     Classifies a page as grayscale or colour for model routing, with the legacy Python
    ///     detector's area-averaged channel-divergence rule: over the first three bands of the
    ///     sRGB-8-bit page, each pixel contributes
    ///     <c>max(0, |r-g|-t) + max(0, |r-b|-t) + max(0, |g-b|-t)</c> (saturating subtract,
    ///     integer arithmetic), pure black and pure white pixels are skipped, and the page is
    ///     grayscale when the sum over counted pixels divided by <c>3 × counted</c> is at most
    ///     <c>threshold / 12</c>.
    ///     <para>
    ///     <paramref name="threshold"/> is the legacy GUI's 0-24 slider deadband (default 12):
    ///     per-pixel channel differences up to it are free, and the averaged remainder must stay
    ///     within <c>threshold / 12</c> of zero. It is a <c>double</c> for configuration
    ///     fidelity; the per-pixel deadband uses its integer part.
    ///     </para>
    ///     <para>
    ///     Deliberate deviation from the Python original: a page with no countable pixel (all
    ///     pure black/white) is grayscale. The Python code returned <c>False</c> there — a
    ///     division-by-zero guard rather than a decision — which would route blank pages to the
    ///     colour model.
    ///     </para>
    /// </summary>
    public static bool IsGrayscale(NetVips.Image image, double threshold = 12.0)
    {
        if (
            image.Bands == 1
            || image.Interpretation
                is NetVips.Enums.Interpretation.Bw
                    or NetVips.Enums.Interpretation.Grey16
        )
        {
            return true;
        }

        if (image.Bands < 3)
        {
            return false;
        }

        using NetVips.Image normalized = NormalizeForGrayscaleDetection(image);

        // The per-pixel deadband is the integer part of the threshold; byte differences cap at
        // 255, so clamp before the cast — a huge or non-finite value must not wrap. The final
        // ratio compares the raw threshold, which is what the configuration validated.
        int deadband =
            double.IsFinite(threshold) && threshold > 0 ? (int)Math.Min(threshold, 255.0) : 0;

        // Horizontal strips so a scanned page never materialises its full pixel buffer at once.
        const int stripRows = 512;
        long diffSum = 0;
        long counted = 0;

        for (int top = 0; top < normalized.Height; top += stripRows)
        {
            int rows = Math.Min(stripRows, normalized.Height - top);
            using NetVips.Image strip = normalized.Crop(0, top, normalized.Width, rows);
            byte[] pixels = strip.WriteToMemory<byte>();

            // A 3-band Uchar image writes r,g,b per pixel, row-major.
            for (int i = 0; i + 2 < pixels.Length; i += 3)
            {
                int r = pixels[i];
                int g = pixels[i + 1];
                int b = pixels[i + 2];

                // Pure black and pure white carry no colour signal worth weighing.
                if ((r == 0 && g == 0 && b == 0) || (r == 255 && g == 255 && b == 255))
                {
                    continue;
                }

                counted++;
                diffSum +=
                    Math.Max(0, Math.Abs(r - g) - deadband)
                    + Math.Max(0, Math.Abs(r - b) - deadband)
                    + Math.Max(0, Math.Abs(g - b) - deadband);
            }
        }

        // counted == 0 is the deviation documented above: blank pages have no colour to route on.
        return counted == 0 || (double)diffSum / (3.0 * counted) <= threshold / 12.0;
    }

    /// <summary>
    ///     Brings a page to the sRGB-8-bit, three-band form the detector measures: alpha dropped
    ///     (the reference keeps the colour stored under a transparent pixel and simply discards
    ///     the band, as <see cref="UpscaleFileStagedWithSessionAsync"/> does for the model
    ///     input), converted to sRGB whenever the interpretation is neither already sRGB nor
    ///     untagged 8-bit — Rgb16, Scrgb, Cmyk and Lab all go through libvips' colourspace, which
    ///     rescales 16-bit and linear-light values to genuine 8-bit sRGB (a bare Cast would
    ///     saturate 16-bit channels to 255 or truncate float to 0, every pixel would then be
    ///     skipped as pure white or black, and a colour page would count as colourless). Then
    ///     cast to Uchar if still needed and cut to the first three bands. Untagged/Multiband
    ///     images carry no interpretation to honour: 8-bit bytes stay raw (they are already
    ///     sRGB-ordered), and 16-bit Ushort samples go through the same colourspace the
    ///     model-input path applies to them — a bare Cast would saturate every channel above
    ///     255, reading any non-black page as uniform white. Float, signed and 5+-band untagged
    ///     images keep the bare Cast: untagged data carries no range to scale against and
    ///     libvips' colourspace throws on 5+ bands. Srgb images already are sRGB bytes. The
    ///     returned image is always one the caller owns (a transform of the input or a copy of
    ///     it), never the input itself. If a transformation throws halfway, the partially built
    ///     image is disposed before the exception propagates: the caller receives no image on the
    ///     failure path, and the intermediate never leaks to the finalizer.
    /// </summary>
    private static NetVips.Image NormalizeForGrayscaleDetection(NetVips.Image image)
    {
        NetVips.Image current = image.HasAlpha()
            ? image.ExtractBand(0, image.Bands - 1)
            : image.Copy();

        try
        {
            // Colourspace is the same conversion the model-input path uses, so the detector and
            // the model see the same bytes: it rescales Rgb16/Scrgb/Cmyk/Lab to 8-bit sRGB
            // instead of the saturating or truncating Cast below. The legacy detector's
            // icc_transform("srgb") would additionally apply an embedded profile, which the
            // engine does not do anywhere else, so the detector and the model input stay
            // consistent with each other instead.
            //
            // Untagged (Multiband) pages are skipped — except 16-bit Ushort ones. Their samples
            // are raw values, not sRGB bytes: the Cast below would saturate every channel above
            // 255 to 255 and read any non-black page as uniform white, and the model-input path
            // puts these through Colourspace too (it only skips 3-band Srgb). The 3- and 4-band
            // shapes rescale exactly (verified against the bundled libvips); 5+ bands make
            // Colourspace throw, and float/signed untagged data carries no range to scale against
            // — a float could hold 0..1 or 0..255, a signed sample either sign convention — so
            // those keep the Cast and stay a documented limitation.
            NetVips.Enums.Interpretation interpretation = current.Interpretation;
            bool needsColourspace =
                interpretation
                    is not (
                        NetVips.Enums.Interpretation.Srgb
                        or NetVips.Enums.Interpretation.Multiband
                    )
                || (
                    interpretation == NetVips.Enums.Interpretation.Multiband
                    && current.Format == NetVips.Enums.BandFormat.Ushort
                    && current.Bands is 3 or 4
                );
            if (current.Bands >= 3 && needsColourspace)
            {
                NetVips.Image srgb = current.Colourspace(NetVips.Enums.Interpretation.Srgb);
                current.Dispose();
                current = srgb;
            }

            if (current.Format != NetVips.Enums.BandFormat.Uchar)
            {
                NetVips.Image uchar = current.Cast(NetVips.Enums.BandFormat.Uchar);
                current.Dispose();
                current = uchar;
            }

            if (current.Bands > 3)
            {
                // The detector weighs the first three bands only, like the reference's [:, :, :3].
                // ExtractBand's second argument is the number of bands to take, not an end index,
                // and this branch guarantees at least four bands, so the result is exactly three —
                // the stride the pixel loop in IsGrayscale assumes.
                NetVips.Image firstThree = current.ExtractBand(0, 3);
                current.Dispose();
                current = firstThree;
            }
        }
        catch
        {
            // Every successful step above disposes the image it replaces and reassigns
            // <paramref name="current"/>, so the catch only ever sees the most recent
            // intermediate — disposing it here cannot double-dispose one already freed.
            current.Dispose();
            throw;
        }

        return current;
    }

    /// <summary>
    /// Infers the upscale factor from a model file name (<c>2x_...</c> / <c>4x_...</c>). Returns 0
    /// when the name does not declare one, so callers can treat that as "unknown".
    /// </summary>
    public static int InferScaleFromModelName(string modelNameOrPath)
    {
        string name = Path.GetFileNameWithoutExtension(modelNameOrPath);
        if (
            name.Length >= 2
            && name[1] == 'x'
            && char.IsDigit(name[0])
            && int.TryParse(name[0..1], out int scale)
        )
        {
            return scale;
        }

        return 0;
    }

    /// <summary>
    /// Models that can upscale a page, most preferred first.
    /// <para>
    /// A page's classification resolves to a preference list rather than a single model because
    /// the preference is a guess about quality only: whether a model actually runs is a property
    /// of the execution provider and the device, and is only known once that model has produced
    /// finite output there. <see cref="SelectModel"/> remains the first choice.
    /// </para>
    /// <para>
    /// The file set is ordered by name, which puts the fp16 copy of a model before its fp32 one:
    /// the smaller file wins wherever it can run, and the fp32 copy is what the WebGPU EP falls
    /// back to for the architectures it cannot run in fp16.
    /// </para>
    /// <para>
    /// <paramref name="architecturePreference"/> re-orders the architectures, most preferred first;
    /// it defaults to <see cref="ModelArchitecturePreference.Default"/> and is what
    /// <c>Upscaler:PreferredModelArchitectures</c> feeds. The model <em>version</em> order
    /// (V3detail, V3denoise, V2standard, V1) stays the outer one, so promoting an architecture
    /// re-ranks it within each version. A grayscale page has no version ladder, so the preference is
    /// the only architecture order it applies, over its resolution rungs. Every file in the
    /// directory is still somewhere in the result: a file whose architecture is not in the list is
    /// reached by the trailing additions.
    /// </para>
    /// </summary>
    public static IReadOnlyList<string> SelectModelCandidates(
        string modelsDirectory,
        bool isGrayscale,
        int height,
        int scale,
        IReadOnlyList<ModelArchitecture>? architecturePreference = null,
        bool useFp16 = true
    )
    {
        if (!Directory.Exists(modelsDirectory))
        {
            throw new DirectoryNotFoundException($"Models directory not found: {modelsDirectory}");
        }

        string[] onnxFiles = Directory
            .GetFiles(modelsDirectory, "*.onnx")
            .OrderBy(Path.GetFileName, StringComparer.Ordinal)
            .ToArray();
        if (onnxFiles.Length == 0)
        {
            throw new FileNotFoundException(
                $"No ONNX models found in models directory: {modelsDirectory}"
            );
        }

        string scalePrefix = $"{scale}x_";
        var candidates = new List<string>();

        // Which of two precision copies of the same architecture leads. The engine runs whichever file
        // it picks, so this is where UseFp16 is honoured for inference (the download step only decides
        // which copies exist).
        bool preferFp32 = !useFp16;

        IReadOnlyList<ModelArchitecture> preferredArchs = architecturePreference
            ?? ModelArchitecturePreference.Default;

        if (isGrayscale)
        {
            string res;
            if (height <= 1250)
                res = "1200p";
            else if (height <= 1350)
                res = "1300p";
            else if (height <= 1450)
                res = "1400p";
            else if (height <= 1550)
                res = "1500p";
            else if (height <= 1760)
                res = "1600p";
            else if (height <= 1984)
                res = "1920p";
            else
                res = "2048p";

            // The configured architecture preference leads, then the precision copy matching
            // UseFp16 (the same ArchRank the colour branch applies). The first level is what makes a
            // grayscale page honour Upscaler:PreferredModelArchitectures the way the colour branch and
            // EngineIdentity do: without it a pinned architecture was ignored here while it decided
            // the colour path, so the two kinds of page in one chapter could run models the operator
            // ranked differently. The second level keeps the precision choice consistent with UseFp16
            // — the raw ordinal order would run the fp16 copy (its name sorts first) while the colour
            // path and EngineIdentity recorded fp32.
            string[] rankedFiles = onnxFiles
                .OrderBy(f => ArchitecturePreferenceRank(f, preferredArchs))
                .ThenBy(f => ArchRank(f, preferFp32))
                .ThenBy(Path.GetFileName, StringComparer.Ordinal)
                .ToArray();

            AddMatch(candidates, rankedFiles, $"{scalePrefix}MangaJaNai_{res}");
            AddMatch(candidates, rankedFiles, $"{scalePrefix}MangaJaNai_");

            // A grayscale page still upscales fine with an illustration model: that is a model
            // trained on colour, not a model that only accepts colour input.
            AddMatch(candidates, rankedFiles, $"{scalePrefix}IllustrationJaNai_");
        }
        else
        {
            string colorKey = $"{scalePrefix}IllustrationJaNai_";
            string[] preferredVersions =
            [
                $"{colorKey}V3detail_",
                $"{colorKey}V3denoise_",
                $"{colorKey}V2standard_",
                $"{colorKey}V1_",
            ];

            // Architectures ordered by cost on this engine's typical device; the order is the
            // configurable one (Upscaler:PreferredModelArchitectures), defaulting to FDAT_M, ESRGAN,
            // SPAN, FDAT_XL, DAT2, HAT_L. Each file resolves to exactly one architecture, so it is
            // added at most once here and a model the list does not name is still reached by the
            // AddAll below. ArchRank then orders an architecture's own copies: fp16 before fp32, and
            // a model the WebGPU EP cannot run natively (_bf16) last.
            foreach (var pref in preferredVersions)
            {
                // Ranked by the requested precision: the arch loop below filters within this order,
                // and the AddAll of files no preferred architecture claims appends the rest in it,
                // so both honor UseFp16 the way the per-arch ranking does.
                var versionCandidates = onnxFiles
                    .Where(f =>
                        Path.GetFileName(f).StartsWith(pref, StringComparison.OrdinalIgnoreCase)
                    )
                    .OrderBy(f => ArchRank(f, preferFp32))
                    .ToList();

                foreach (ModelArchitecture arch in preferredArchs)
                {
                    foreach (
                        var file in versionCandidates
                            .Where(f => OnnxTiler.DetectArchitecture(f) == arch)
                            .OrderBy(f => ArchRank(f, preferFp32))
                    )
                    {
                        AddCandidate(candidates, file);
                    }
                }

                AddAll(candidates, versionCandidates);
            }

            AddMatch(candidates, onnxFiles, colorKey);
        }

        // Last resort: anything else at this scale, then anything at all. Both prefer the
        // requested precision, then the file name, so the choice neither depends on the order the
        // file system happens to return nor quietly contradicts UseFp16.
        AddAll(
            candidates,
            onnxFiles
                .Where(f =>
                    Path.GetFileName(f).StartsWith(scalePrefix, StringComparison.OrdinalIgnoreCase)
                )
                .OrderBy(f => ArchRank(f, preferFp32))
                .ThenBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
        );
        AddAll(
            candidates,
            onnxFiles
                .OrderBy(f => ArchRank(f, preferFp32))
                .ThenBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
        );

        return candidates;
    }

    private static bool NotBf16(string path) =>
        !Path.GetFileName(path).Contains("bf16", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Order of two copies of the same architecture. The copy matching the requested precision leads:
    /// with fp16 in use the fp32 copy comes last (it is the larger file, only needed where fp16 does
    /// not run), and with fp16 switched off the fp32 copy comes first instead — the operator asked for
    /// it, and <see cref="EngineIdentity"/> records that precision, so quietly running fp16 would
    /// contradict both. Within one precision, a file WebGPU cannot run natively comes after one it can,
    /// which is what the bf16 models need.
    /// </summary>
    private static int ArchRank(string path, bool preferFp32) =>
        (ModelFileNames.IsFp32(path) == preferFp32 ? 0 : 2) + (NotBf16(path) ? 0 : 1);

    /// <summary>
    /// Position of a file's architecture in <paramref name="preferredArchs"/>, so a page can order
    /// its candidates the way the operator ranked the architectures. An architecture the preference
    /// does not name sorts after every named one, which is how the colour branch also appends the
    /// files no preferred architecture claims.
    /// </summary>
    private static int ArchitecturePreferenceRank(
        string path,
        IReadOnlyList<ModelArchitecture> preferredArchs
    )
    {
        ModelArchitecture architecture = OnnxTiler.DetectArchitecture(path);
        for (int i = 0; i < preferredArchs.Count; i++)
        {
            if (preferredArchs[i] == architecture)
            {
                return i;
            }
        }

        return preferredArchs.Count;
    }

    private static void AddCandidate(List<string> candidates, string file)
    {
        // Ordinal: every caller passes the same full path string that the directory listing produced,
        // so a duplicate is the same string; comparing case-insensitively would drop a genuinely
        // distinct file (two names differing only in case) on a case-sensitive filesystem.
        if (!candidates.Contains(file, StringComparer.Ordinal))
        {
            candidates.Add(file);
        }
    }

    public static string SelectModel(
        string modelsDirectory,
        bool isGrayscale,
        int height,
        int scale,
        IReadOnlyList<ModelArchitecture>? architecturePreference = null,
        bool useFp16 = true
    ) =>
        SelectModelCandidates(
            modelsDirectory,
            isGrayscale,
            height,
            scale,
            architecturePreference,
            useFp16
        )[0];

    private static void AddMatch(
        List<string> candidates,
        IEnumerable<string> files,
        string keyPrefix
    ) => AddMatch(candidates, files, keyPrefix, _ => true);

    private static void AddMatch(
        List<string> candidates,
        IEnumerable<string> files,
        string keyPrefix,
        Func<string, bool> filter
    )
    {
        foreach (var file in files)
        {
            if (
                Path.GetFileName(file).StartsWith(keyPrefix, StringComparison.OrdinalIgnoreCase)
                && filter(file)
                && !candidates.Contains(file, StringComparer.Ordinal)
            )
            {
                candidates.Add(file);
            }
        }
    }

    private static void AddAll(List<string> candidates, IEnumerable<string> files)
    {
        foreach (var file in files)
        {
            AddCandidate(candidates, file);
        }
    }

    /// <summary>
    /// Upscales a page with the first model in <paramref name="candidates"/> that actually works
    /// on this device, and skips the rest for the lifetime of the process once a model is known
    /// not to.
    /// <para>
    /// This is what stops an unusable model from becoming a black page: the WebGPU EP does not
    /// implement the transformer kernels and returns NaN instead of failing, so the only way to
    /// find out is to run it and check.
    /// </para>
    /// </summary>
    private async Task<(
        string Model,
        string Variant,
        byte[] Bytes,
        bool PreEncoded
    )> UpscaleWithFirstWorkingModelAsync(
        string inputPath,
        Func<IReadOnlyList<string>> selectCandidates,
        byte[] inputBytes,
        int width,
        int height,
        int scale,
        int deviceId,
        long? processVramBefore,
        bool allowProviderDemotion,
        CompressionFormat format,
        bool isGrayscale,
        int? quality,
        CancellationToken cancellationToken
    )
    {
        IReadOnlyList<string> candidates = selectCandidates();
        var unusable = new List<string>();
        Exception? firstTransientProbeFailure = null;
        int nonFiniteCandidates = 0;
        // Whether the ladder failed for the provider's reasons (it could not run these models) or for
        // ours (a tiler config fault, a bug). Only the former justifies abandoning the provider.
        bool sawProviderFault = false;
        bool sawNonProviderFault = false;

        foreach (string modelPath in candidates)
        {
            (bool usable, Exception? transientFailure, Exception? structuralFailure) =
                await ModelUsableOnThisDeviceAsync(modelPath, scale, deviceId, cancellationToken);
            if (!usable)
            {
                // Keep the first transient failure even when a later structural failure follows:
                // the transient one is the one a retry could get past, and losing its type is what
                // turns a recoverable resource hiccup into a permanent chapter failure upstream.
                firstTransientProbeFailure ??= transientFailure;
                if (structuralFailure is not null)
                {
                    sawProviderFault = true;
                }

                continue;
            }

            try
            {
                (byte[] upscaled, bool preEncoded, string variant) = await UpscaleWithModelAsync(
                    inputPath,
                    modelPath,
                    inputBytes,
                    width,
                    height,
                    scale,
                    deviceId,
                    processVramBefore,
                    format,
                    isGrayscale,
                    quality,
                    cancellationToken
                );
                // A success clears the recurrence counter, so two failures separated by an
                // otherwise healthy page are not read as a model that cannot run.
                ClearModelFailure(new ModelScaleKey(modelPath, scale));
                return (modelPath, variant, upscaled, preEncoded);
            }
            catch (Exception ex) when (ex is AvifGpuNativeException or AvifGpuUnavailableException)
            {
                // An avifgpu encoder failure says nothing about the model or the provider: it is
                // rethrown as-is so the page fails on it, without marking the candidate unusable,
                // invalidating the session or demoting the provider. (An Unavailable that reaches
                // here escaped UpscaleWithModelAsync's whole-page CPU retry; rethrowing keeps the
                // "never a model fault" property on every path.)
                throw;
            }
            catch (NonFiniteModelOutputException ex)
            {
                // Deliberately no permanent verdict here. Non-finite output is the transient failure
                // this type exists for — a driver reset or a mis-executing provider produces it once,
                // which is why it is classified retryable upstream. Recording it disabled every
                // candidate for the process, so the retry skipped them all and threw the generic
                // "already known to be unusable" InvalidOperationException: the first attempt was
                // transient, the second terminal, and the spool of already-upscaled pages was gone —
                // exactly what the rethrow below exists to prevent. The retry is bounded by the
                // server's soft-failure cap, so a provider that really cannot run the models still
                // ends in a visible failure.
                unusable.Add(Path.GetFileName(modelPath));
                nonFiniteCandidates++;
                logger.LogWarning(
                    ex,
                    "Model {Model} produced non-finite output on device {Device} with the {Provider} execution provider, so it would have written a black page. Trying the next model.",
                    Path.GetFileName(modelPath),
                    deviceId,
                    sessionFactory.GetEffectiveBackend()
                );
            }
            catch (Exception ex) when (IsCandidateModelFailure(ex))
            {
                // The probe only runs a 256 px tile, so a model can pass it and still fail on the real
                // grid — a shape the EP's kernel does not implement, an output whose geometry does not
                // match the scale. That is the same "one bad file must not abort the page while a
                // working candidate follows" property the probe exists to provide, so it is handled
                // the same way: try the next candidate. A transient failure (memory, a lost device,
                // IO) is deliberately not caught here — it says nothing about the model, and it is
                // rethrown so the caller can retry the page.
                if (IsModelFault(ex))
                {
                    sawProviderFault = true;

                    // Only a failure that is plausibly the model's is eligible for the permanent
                    // verdict, and even then MarkModelUnusable records it only for a deterministic
                    // fault or a repeated one: a single provider status (a driver reset, a stalled
                    // queue phrased as "Non-zero status code returned…") says as much about the
                    // timing as about the model. A programming error that happens to surface here
                    // skips the candidate — the page still falls through — but must not take a
                    // working model out of service for the rest of the process on the strength of a
                    // bug in our own code.
                    MarkModelUnusable(modelPath, scale, ex);
                }
                else
                {
                    // The tiler's own contract (a TileSize it rejects, a blend region wider than a
                    // tile) — a rebuild or another provider changes nothing about it.
                    sawNonProviderFault = true;
                }

                unusable.Add(Path.GetFileName(modelPath));
                logger.LogWarning(
                    ex,
                    "Model {Model} failed on device {Device} with the {Provider} execution provider while upscaling; trying the next model.",
                    Path.GetFileName(modelPath),
                    deviceId,
                    sessionFactory.GetEffectiveBackend()
                );
            }
        }

        // A transient probe failure is rethrown with its original type so the caller (via
        // IsInfrastructureFailure and ClassifyStreamingFailure) can treat it as retryable instead of
        // a deterministic "no model can do this". Only a run where every candidate failed
        // structurally is genuinely a model-selection failure.
        if (firstTransientProbeFailure is not null)
        {
            throw firstTransientProbeFailure;
        }

        if (nonFiniteCandidates > 0)
        {
            // Every candidate produced non-finite output, which is the same failure a single candidate
            // produces and is classified as retryable there (ClassifyStreamingFailure treats
            // NonFiniteModelOutputException as transient, deliberately: a driver reset can produce it
            // once). Reported as a plain InvalidOperationException it would be classified permanent, and
            // the spool — the pages that did upscale — would be dropped for what may have been a
            // one-off. The retry is bounded by the server's soft-failure cap, so a genuinely unusable
            // provider still ends in a visible failure.
            throw new NonFiniteModelOutputException(
                $"Every candidate model in {ModelsDirectory} produced non-finite output for a "
                    + $"{width}x{height} page at {scale}x on the {sessionFactory.GetEffectiveBackend()} "
                    + "execution provider. This is the provider not being able to run these models, not "
                    + "a property of the page."
            );
        }

        // Nothing in the ladder could run. Before failing the page — and with it the chapter, because
        // the verdicts are recorded per device fingerprint and a later process lands on the same
        // provider — try the next provider once. A broken *model* does not reach here (another
        // candidate would have worked), so every candidate failing structurally is the provider's
        // answer rather than the page's.
        GpuBackend failedOn = sessionFactory.GetEffectiveBackend();
        if (allowProviderDemotion && sawProviderFault && !sawNonProviderFault)
        {
            GpuBackend next = sessionFactory.DemoteBackend(failedOn);
            if (next != failedOn)
            {
                // DemoteBackend released the sessions built on the abandoned backend, so the
                // per-variant figures the budget fallback discounts are stale the moment it
                // returns. Clear them here rather than let the next budget read discover it:
                // the demotion is the factory's own flush, which the engine cannot intercept.
                lock (_sessionShapeGate)
                {
                    _residentPeakBytes.Clear();
                    _singleSessionShapeResident = false;
                }

                // The verdicts above were recorded on the provider that has just been abandoned; a
                // model that cannot run there is exactly what the next provider is being tried for.
                lock (_modelUsable)
                {
                    _modelUsable.Clear();
                    _modelFailureCount.Clear();
                }

                logger.LogWarning(
                    "No candidate model could upscale a {Width}x{Height} page at {Scale}x on the {Failed} execution provider; retrying the page on {Next}.",
                    width,
                    height,
                    scale,
                    failedOn,
                    next
                );

                return await UpscaleWithFirstWorkingModelAsync(
                    inputPath,
                    selectCandidates,
                    inputBytes,
                    width,
                    height,
                    scale,
                    deviceId,
                    processVramBefore,
                    allowProviderDemotion: false,
                    format,
                    isGrayscale,
                    quality,
                    cancellationToken
                );
            }
        }

        throw new InvalidOperationException(
            $"No model in {ModelsDirectory} can upscale {width}x{height} at {scale}x: "
                + (
                    unusable.Count > 0
                        ? $"{string.Join(", ", unusable)} failed on this device — a load, kernel or output-geometry fault, or non-finite output."
                        : "every candidate model is already known to be unusable on this device."
                )
        );
    }

    /// <summary>
    /// Runs one model over the whole page, halving the tiles as often as the driver asks for more
    /// memory. The tile plan follows the model, because a grid that is affordable for one is not
    /// necessarily affordable for another.
    /// </summary>
    private async Task<(byte[] Bytes, bool PreEncoded, string Variant)> UpscaleWithModelAsync(
        string inputPath,
        string modelPath,
        byte[] inputBytes,
        int width,
        int height,
        int scale,
        int deviceId,
        long? processVramBefore,
        CompressionFormat format,
        bool isGrayscale,
        int? quality,
        CancellationToken cancellationToken
    )
    {
        // The per-pixel cost is a property of the model and the execution provider together, so the
        // benchmark is run for this model (once per device) instead of reusing a device-wide factor
        // that cannot represent the spread between an fp16 conv net and an fp32 transformer.
        DeviceMemoryProfile? profile = await deviceCalibrator.GetOrCalibrateForModelAsync(
            deviceId,
            ModelsDirectory,
            modelPath,
            scale,
            cancellationToken
        );

        // Read after that benchmark, not before the page: the benchmark runs two inferences on their
        // own sessions, and the model probe below creates a third, and ONNX Runtime's arenas keep
        // their high-water mark — so the memory they leave is resident while this page runs. A budget
        // read before them plans the page as if it were free. Measured on an RX 9070 XT, 1125x1600
        // page, fp16 4x ESRGAN: the pre-benchmark figure planned 2x2 of 563x800 (predicted 10.5 GB)
        // and the page peaked at 15.2 GB of the 16.3 GB card, spilling 2.4 GB into GTT; the GTT safety
        // net answered by flushing the session, the memory did not come back, and the pages after that
        // planned against a nearly full card and fell below the 256 px quality floor.
        // Whether this page's AVIF encode can run on the GPU encoder. The probe is reached only for
        // AVIF pages on CUDA that want the GPU encoder (see AvifGpuSelection), and a sticky CUDA fault
        // disables the path for every later page.
        bool gpuAvifEligible = AvifGpuSelection.IsEligible(
            format,
            sessionFactory.GetEffectiveBackend(),
            config.Value.AvifEncoder,
            _avifGpuDisabled,
            deviceId,
            width,
            height,
            scale,
            AvifGpuNative.IsDeviceSupported,
            out string? gpuFallbackReason
        );
        if (
            !gpuAvifEligible
            && format == CompressionFormat.Avif
            && config.Value.AvifEncoder == AvifEncoder.Av1Gpu
            && !_avifGpuFallbackWarned
        )
        {
            _avifGpuFallbackWarned = true;
            logger.LogWarning(
                "The GPU AVIF encoder was requested but cannot be used for this page ({Reason}); the page falls back to the NetVips encoder. This warning is logged once per process.",
                gpuFallbackReason
            );
        }

        long ownSessionBytes = OwnSessionFootprintBytes(processVramBefore);
        long baseBudget =
            config.Value.ResolvedMemoryBudgetBytes > 0
                ? config.Value.ResolvedMemoryBudgetBytes
                : ReadAutoVramBudget(deviceId, ownSessionBytes);
        logger.LogDebug(
            "Automatic VRAM budget {BudgetMb} MB for {InputPath}; {OwnMb} MB of it discounted as this engine's own cached session.",
            baseBudget / (1024 * 1024),
            Path.GetFileName(inputPath),
            ownSessionBytes / (1024 * 1024)
        );

        return await Task.Run(
            () =>
            {
                cancellationToken.ThrowIfCancellationRequested();

                long modelSizeBytes = 0;
                try
                {
                    modelSizeBytes = new FileInfo(modelPath).Length;
                }
                catch { }

                bool isFp16;
                if (sessionFactory.GetEffectiveSessionCapacity() > 1)
                {
                    // Multi-session caching: the pages run on variant-keyed sessions in the
                    // upscale namespace, and the default namespace's single slot belongs to the
                    // detector and the calibrator. Fetching the upscaler there for the dtype
                    // would keep a second copy of the model's weights resident beside the
                    // variants — unaccounted in the budget fallback, and evictable by the
                    // detector's next fetch. The answer is a property of the model file, so it
                    // is cached per (model, backend) and read from a temporary un-cached
                    // session on a miss: one build per process, never a duplicate resident.
                    isFp16 = ResolveInputIsFp16(modelPath);
                }
                else
                {
                    // Leased like the inference path below: with MaxCachedSessions == 1 a
                    // concurrent job could evict and dispose this session between the fetch
                    // and the metadata read, and reading InputMetadata off a disposed session
                    // is a native call. A Created lease also means the default-namespace session
                    // was just rebuilt (it was evicted by the detector/calibrator or invalidated
                    // and re-created here) and has not allocated this shape's arena yet, so the
                    // single-session residency marker must be cleared and the next headroom check
                    // must count the session peak again. Both the Created flag and the metadata
                    // read are taken inside the lease, and the clear runs after the using block:
                    // a concurrent flush holds the shape gate and waits for the inference scope
                    // this lease holds, so taking the gate while the scope is still held would
                    // invert the lock order and deadlock.
                    bool probeCreated;
                    using (SessionLease probeLease = sessionFactory.AcquireSession(modelPath))
                    {
                        probeCreated = probeLease.Created;
                        isFp16 =
                            probeLease.Session.InputMetadata.TryGetValue("input", out var inputMeta)
                            && inputMeta.ElementType == typeof(Float16);
                    }

                    if (probeCreated)
                    {
                        ForgetSingleSessionResidency();
                    }
                }

                // The accumulator holds the page's RGB buffer and the per-tile scratch on the device
                // for the whole page; reserve that out of the inference budget so the planner does
                // not size tiles against memory the encoder already owns. The planner starts with
                // the tiled estimate and, if it picks a single whole-page tile, replans once under
                // the larger whole-page estimate. The final budget below reflects the grid that
                // actually runs.
                long outputPixels = AvifGpuSelection.OutputPixelCount(width, height, scale);
                long planningBudget = gpuAvifEligible
                    ? ApplyGpuAvifReservation(
                        baseBudget,
                        gpuActive: true,
                        outputPixels,
                        wholePage: false
                    )
                    : baseBudget;
                bool forcedTileSize = config.Value.TileSize != 0;
                OnnxTiler.TileSplit split =
                    config.Value.TileSize > 0
                        ? OnnxTiler.TileSplit.For(width, height, config.Value.TileSize)
                    : config.Value.TileSize < 0 ? OnnxTiler.TileSplit.For(width, height, 0)
                    : ReuseOrPlanTileSplit(
                        modelPath,
                        width,
                        height,
                        scale,
                        planningBudget,
                        modelSizeBytes,
                        isFp16,
                        profile
                    );

                if (gpuAvifEligible && !forcedTileSize && split.Columns <= 1 && split.Rows <= 1)
                {
                    long wholeBudget = ApplyGpuAvifReservation(
                        baseBudget,
                        gpuActive: true,
                        outputPixels,
                        wholePage: true
                    );
                    if (wholeBudget != planningBudget)
                    {
                        planningBudget = wholeBudget;
                        // Bypass sticky-plan reuse for this second pass: the first pass may have
                        // stored/returned the 1x1 plan, and reusing it would defeat the whole-page
                        // replan. Accept this result as final — no further oscillation.
                        split = ReuseOrPlanTileSplit(
                            modelPath,
                            width,
                            height,
                            scale,
                            planningBudget,
                            modelSizeBytes,
                            isFp16,
                            profile,
                            ignoreStickyPlan: true
                        );
                    }
                }

                bool finalWholePage = split.Columns <= 1 && split.Rows <= 1;
                long budget = gpuAvifEligible
                    ? ApplyGpuAvifReservation(
                        baseBudget,
                        gpuActive: true,
                        outputPixels,
                        wholePage: finalWholePage
                    )
                    : baseBudget;

                if (gpuAvifEligible)
                {
                    GpuAvifHeadroomResult headroom = EnsureGpuAvifHeadroom(
                        deviceId,
                        modelPath,
                        isFp16,
                        scale,
                        split,
                        outputPixels,
                        modelSizeBytes,
                        profile
                    );
                    if (headroom.Decision == GpuAvifHeadroomDecision.Insufficient)
                    {
                        // The encode cannot fit even after freeing every idle session: abort the
                        // GPU path here rather than attempt an encode that would run out of memory
                        // and descend to a failed floor. Plan the page on the CPU tiler instead; a
                        // configured TileSize keeps its forced grid rather than being replanned.
                        string reason = headroom.FreeBytesKnown
                            ? $"free device memory after evicting idle sessions ({headroom.FreeBytes / (1024 * 1024)} MB) is below the {headroom.NeedBytes / (1024 * 1024)} MB the GPU encode needs for this page"
                            : $"free device memory could not be re-read after evicting idle sessions to confirm the {headroom.NeedBytes / (1024 * 1024)} MB the GPU encode needs for this page";
                        WarnGpuAvifVramFallbackOnce(reason);
                        gpuAvifEligible = false;
                        budget = baseBudget;
                        if (!forcedTileSize)
                        {
                            split = ReuseOrPlanTileSplit(
                                modelPath,
                                width,
                                height,
                                scale,
                                baseBudget,
                                modelSizeBytes,
                                isFp16,
                                profile,
                                ignoreStickyPlan: true
                            );
                        }
                        logger.LogDebug(
                            "GPU AVIF headroom insufficient for {Model}; continuing the page on the CPU tiler with budget {BudgetMb} MB and {Columns}x{Rows} tiles.",
                            Path.GetFileName(modelPath),
                            budget / (1024 * 1024),
                            split.Columns,
                            split.Rows
                        );
                    }
                }

                // The execution provider caches its buffers per tensor shape, so a page at a shape
                // this session has not run yet would add a second set instead of reusing the first.
                // The registration and release happen per attempt inside AcquireSessionForShape;
                // see _sessionShape for the measurement behind this.

                var (vramBefore, gttBefore) = ReadDeviceMemoryUsage(deviceId);
                // This process's own figure, taken at the same point, so the footprint recorded after
                // the page measures what the page cost *us* rather than the whole card.
                long? processVramBefore = ReadProcessMemoryBytes(deviceId);
                logger.LogDebug(
                    "Upscaling {InputPath} ({Width}x{Height}, scale {Scale}) using model {Model} in {Columns}x{Rows} tiles of {TileWidth}x{TileHeight} (predicted peak: {PredictedMb} MB, budget: {BudgetMb} MB, VRAM: {VramMb} MB, GTT: {GttMb} MB)",
                    Path.GetFileName(inputPath),
                    width,
                    height,
                    scale,
                    Path.GetFileName(modelPath),
                    split.Columns,
                    split.Rows,
                    split.TileWidth,
                    split.TileHeight,
                    OnnxTiler.PredictTilePeakBytes(
                        split,
                        scale,
                        modelPath,
                        modelSizeBytes,
                        isFp16,
                        profile
                    ) / (1024 * 1024),
                    budget / (1024 * 1024),
                    vramBefore / (1024 * 1024),
                    gttBefore / (1024 * 1024)
                );

                byte[] upscaledBytes;
                // Whether the attempt that ran produced the final file bytes on the GPU encoder
                // (PreEncoded) rather than RGB the NetVips writer still has to encode.
                bool preEncoded;
                AvifGpuStats gpuStats = default;
                OnnxTiler.TileSplit attempt = split;
                // Whether the attempt that ran built its session's tensor shape fresh. Only such a
                // page measures the shape's footprint: a page that reused a cached shape allocates
                // nothing, so whatever the device shows it gaining while it ran belongs to something
                // else. A descent is not fresh either — the halving path registers the halved shape
                // before it retries, so the attempt that finally runs finds its shape already
                // registered (see ReleaseAndRegisterSessionShape).
                bool shapeBuiltFresh = false;
                // The baseline the page's footprint is measured from. Normally the pre-page reading;
                // on a page whose shape changed it is re-read below, because the gate releases the
                // previous grid's session first (see there).
                long observedVramBefore = vramBefore;
                long? observedProcessBefore = processVramBefore;
                // The variant the attempt that ran acquired under, null on the single-session path
                // (see AcquireSessionForShape).
                string? acquiredVariant = null;
                // One reactive eviction attempt per grid: a retry that fails again at the same split
                // must fall through to the halving/floor descent instead of evicting in a loop. Reset
                // when the descent moves to a new split.
                bool partialEvictionTriedForAttempt = false;
                while (true)
                {
                    bool attemptedGpuAvifPath = false;
                    try
                    {
                        // Registration, flush and fetch are one critical section against other pages
                        // (see AcquireSessionForShape). The release is a write-lock operation that
                        // waits for every in-flight scope, so a caller that decided under the gate
                        // and released outside it could be interleaved with another page's fetch,
                        // which would then run on a session cached for the previous shape.
                        (SessionLease sessionLease, bool shapeChanged, string? variant) =
                            AcquireSessionForShape(modelPath, attempt, isFp16, scale);
                        shapeBuiltFresh = shapeChanged;
                        acquiredVariant = variant;
                        using (sessionLease)
                        {
                            if (shapeChanged)
                            {
                                // The release above is what makes this page a measurement of its own
                                // shape: the previous grid's arena is gone, so what the process grows
                                // by is this grid's cost. A baseline taken before the release measures
                                // the *difference* between two arenas instead. Measured on an RTX 5070
                                // Ti, switching from 1216x576 (under the earlier two-sided padding)
                                // to 1408x512 recorded 250 MB for a shape
                                // that had cost 8418 MB a quarter of an hour earlier — the arena being
                                // freed was the larger one — and the same switch was recorded at 1952
                                // and 2050 MB elsewhere. The band in the planner rejected those, so
                                // they never reached a plan, but they polluted the store and the log.
                                (observedVramBefore, _) = ReadDeviceMemoryUsage(deviceId);
                                observedProcessBefore = ReadProcessMemoryBytes(deviceId);
                            }

                            if (gpuAvifEligible)
                            {
                                attemptedGpuAvifPath = true;
                                try
                                {
                                    (upscaledBytes, preEncoded, gpuStats) = UpscaleViaTilerGpu(
                                        inputBytes,
                                        width,
                                        height,
                                        scale,
                                        sessionLease.Session,
                                        attempt,
                                        deviceId,
                                        new AvifGpuEncodeOptions(
                                            quality ?? 80,
                                            isGrayscale,
                                            ResolveGpuYuv444(
                                                config.Value.AvifGpuChroma,
                                                isGrayscale
                                            )
                                        ),
                                        cancellationToken
                                    );
                                }
                                catch (AvifGpuUnavailableException ex)
                                {
                                    // The GPU path could not be set up before producing anything (no
                                    // accumulator, no binding): retry the whole page on the CPU tiler
                                    // with the NetVips writer. The page is not failed over a capability
                                    // gap.
                                    logger.LogDebug(
                                        ex,
                                        "GPU AVIF path unavailable for {InputPath}; upscaling the page on the CPU tiler instead.",
                                        Path.GetFileName(inputPath)
                                    );
                                    // The CPU fallback is not a GPU AVIF attempt: an out-of-memory
                                    // from it must not trigger GPU eviction or a same-grid retry.
                                    attemptedGpuAvifPath = false;
                                    preEncoded = false;
                                    upscaledBytes = UpscaleViaTiler(
                                        inputBytes,
                                        width,
                                        height,
                                        scale,
                                        sessionLease.Session,
                                        attempt,
                                        cancellationToken
                                    );
                                }
                            }
                            else
                            {
                                preEncoded = false;
                                upscaledBytes = UpscaleViaTiler(
                                    inputBytes,
                                    width,
                                    height,
                                    scale,
                                    sessionLease.Session,
                                    attempt,
                                    cancellationToken
                                );
                            }
                        }
                        break;
                    }
                    catch (Exception ex)
                        when (OnnxTiler.IsMemoryException(ex)
                            || OnnxTiler.IsKernelIndexRangeFailure(ex)
                        )
                    {
                        // Reactive backstop: a GPU AVIF encode that failed for memory may have run
                        // out of device memory only because other idle upscale sessions are still
                        // resident. Try freeing them once and retrying the same grid on the GPU
                        // before descending; the detector's default namespace is never touched.
                        // Only allocation failures are candidates for the reactive eviction retry:
                        // IsMemoryException also covers lost/reset devices and illegal-address
                        // faults, which freeing idle sessions cannot fix and which must descend as
                        // before without touching the cache.
                        if (attemptedGpuAvifPath && OnnxTiler.IsAllocationMemoryFailure(ex))
                        {
                            if (!partialEvictionTriedForAttempt)
                            {
                                partialEvictionTriedForAttempt = true;
                                GpuAvifVramOutcome outcome = TryFreeVramForGpuAvifRetry(
                                    deviceId,
                                    modelPath,
                                    attempt,
                                    isFp16,
                                    scale,
                                    outputPixels
                                );
                                if (outcome.Decision == GpuAvifVramDecision.Retry)
                                {
                                    logger.LogWarning(
                                        ex,
                                        "GPU AVIF encode for {InputPath} hit memory pressure in {Columns}x{Rows} tiles; idle session eviction freed device memory — retrying the same grid once.",
                                        Path.GetFileName(inputPath),
                                        attempt.Columns,
                                        attempt.Rows
                                    );
                                    // The retry runs after the eviction, so the footprint baseline must
                                    // be re-read rather than measured from the pre-eviction reading.
                                    (observedVramBefore, _) = ReadDeviceMemoryUsage(deviceId);
                                    observedProcessBefore = ReadProcessMemoryBytes(deviceId);
                                    continue;
                                }

                                if (outcome.Decision == GpuAvifVramDecision.FallbackToCpu)
                                {
                                    // Eviction ran, but live free VRAM is still below the encode's
                                    // need: another GPU attempt would only run out of memory again.
                                    // Fall back to the CPU tiler with the same grid rather than start
                                    // halving toward a failed floor.
                                    WarnGpuAvifVramFallbackOnce(
                                        $"free device memory after evicting idle sessions ({outcome.FreeBytes / (1024 * 1024)} MB) remains below the {outcome.RequiredBytes / (1024 * 1024)} MB the GPU encode needs for this page"
                                    );
                                    gpuAvifEligible = false;
                                    attemptedGpuAvifPath = false;
                                    budget = baseBudget;
                                    (observedVramBefore, _) = ReadDeviceMemoryUsage(deviceId);
                                    observedProcessBefore = ReadProcessMemoryBytes(deviceId);
                                    logger.LogDebug(
                                        "GPU AVIF encode for {InputPath} still lacks device memory after eviction; continuing the page on the CPU tiler with the same {Columns}x{Rows} tiles.",
                                        Path.GetFileName(inputPath),
                                        attempt.Columns,
                                        attempt.Rows
                                    );
                                    continue;
                                }
                            }
                            else
                            {
                                // The one reactive GPU retry already failed at this split. Halving
                                // cannot create much missing memory (the page-sized accumulator and
                                // encoder tables dominate), so when live NVML free is still below the
                                // encode need, fall back to the CPU tiler instead of walking the
                                // halving descent to the floor. Unreadable NVML keeps the descent.
                                bool attemptWholePage = attempt.Columns <= 1 && attempt.Rows <= 1;
                                long required = SaturatingAdd(
                                    AvifGpuSelection.EstimateGpuAvifEncodeBytes(
                                        outputPixels,
                                        attemptWholePage
                                    ),
                                    AvifGpuSelection.EvictionHeadroomBytes
                                );
                                if (
                                    TryReadNvmlFreeBytes(deviceId, out long freeNow)
                                    && freeNow < required
                                )
                                {
                                    WarnGpuAvifVramFallbackOnce(
                                        $"free device memory remains ({freeNow / (1024 * 1024)} MB) below the {required / (1024 * 1024)} MB the GPU encode needs for this page"
                                    );
                                    gpuAvifEligible = false;
                                    attemptedGpuAvifPath = false;
                                    budget = baseBudget;
                                    (observedVramBefore, _) = ReadDeviceMemoryUsage(deviceId);
                                    observedProcessBefore = ReadProcessMemoryBytes(deviceId);
                                    logger.LogDebug(
                                        "GPU AVIF retry for {InputPath} failed with free device memory still below the encode need; continuing the page on the CPU tiler with the same {Columns}x{Rows} tiles.",
                                        Path.GetFileName(inputPath),
                                        attempt.Columns,
                                        attempt.Rows
                                    );
                                    continue;
                                }
                            }
                        }

                        if (
                            OnnxTiler.CanHalveWithinFloor(
                                width,
                                height,
                                attempt,
                                OnnxTiler.EmergencyTileFloor
                            )
                        )
                        {
                            bool isKernelIndexRange = OnnxTiler.IsKernelIndexRangeFailure(ex);
                            if (isKernelIndexRange)
                            {
                                logger.LogWarning(
                                    ex,
                                    "Provider kernel index range exceeded upscaling in {Columns}x{Rows} tiles of {TileWidth}x{TileHeight}. Halving tile size and recreating session.",
                                    attempt.Columns,
                                    attempt.Rows,
                                    attempt.TileWidth,
                                    attempt.TileHeight
                                );
                            }
                            else
                            {
                                logger.LogWarning(
                                    ex,
                                    "Memory pressure encountered upscaling in {Columns}x{Rows} tiles of {TileWidth}x{TileHeight}. Halving tile size and recreating session.",
                                    attempt.Columns,
                                    attempt.Rows,
                                    attempt.TileWidth,
                                    attempt.TileHeight
                                );
                            }
                            // Remember the shape that actually failed so the next page does not
                            // plan it again. Allocation failures are budget-scoped; kernel
                            // index-range overflows learn a budget-independent area ceiling per
                            // model/backend/scale/precision. Device-lost/reset faults are never
                            // recorded as shape evidence.
                            if (isKernelIndexRange)
                            {
                                RecordKernelIndexRangeFailure(modelPath, scale, isFp16, attempt);
                            }
                            else if (OnnxTiler.IsAllocationMemoryFailure(ex))
                            {
                                RecordTileShapeMemoryFailure(
                                    modelPath,
                                    scale,
                                    isFp16,
                                    attempt,
                                    budget
                                );
                            }
                            // Synchronous flush, not InvalidateSession: the deferred drain waits for
                            // every read scope, and the halved retry takes a new one immediately, so the
                            // OOM-causing session would stay resident for the whole retry and double peak
                            // VRAM in the very path meant to reduce it. This catch runs after the scope
                            // above has been disposed (the using wraps the try body), so the caller holds
                            // no scope and the write lock cannot deadlock.
                            // This is also the only halving loop: the tiler used to halve internally on
                            // the same session, which hid the failure from here and kept the arena
                            // resident, so the two descended through the same sizes twice.
                            try
                            {
                                attempt = OnnxTiler.HalveSplit(width, height, attempt);
                                // The halved grid is a new attempt and gets its own one-shot
                                // reactive eviction retry.
                                partialEvictionTriedForAttempt = false;
                                // The flush and the registration are one critical section against other
                                // pages, exactly as in AcquireSessionForShape: releasing outside the gate
                                // would let another page register its own shape and fetch between them,
                                // and this registration would then overwrite that page's shape while its
                                // session stayed cached — the accumulation the gate exists to prevent.
                                // The next AcquireSessionForShape sees the halved shape already
                                // registered, so it does not flush a third time.
                                ReleaseAndRegisterSessionShape(modelPath, attempt);

                                GC.Collect();
                                GC.WaitForPendingFinalizers();
                            }
                            catch (ObjectDisposedException)
                            {
                                // Shutdown raced the retry: the factory is already freeing what it owns, so
                                // there is nothing left to do here. The memory failure is what the caller's
                                // classification should describe, not the teardown artefact — surfaced
                                // as-is it would be neither transient nor restartable.
                                System
                                    .Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex)
                                    .Throw();
                            }
                        }
                        else
                        {
                            // The descent has bottomed out: halving again would leave a tile below
                            // EmergencyTileFloor, where the model has no receptive-field context left and
                            // the page would be upscaled in postage stamps — saving nothing but the failure
                            // itself. Surfaced as the memory failure it is (the worker classifies that as
                            // retryable) with a line that says which floor stopped it, so the log explains
                            // the outcome rather than only reporting memory pressure.
                            logger.LogWarning(
                                ex,
                                "Memory pressure upscaling {InputPath} with {Model} persists at {Columns}x{Rows} tiles of {TileWidth}x{TileHeight}, which is the smallest this engine will run ({Floor}px floor); failing the page instead of descending further.",
                                Path.GetFileName(inputPath),
                                Path.GetFileName(modelPath),
                                attempt.Columns,
                                attempt.Rows,
                                attempt.TileWidth,
                                attempt.TileHeight,
                                OnnxTiler.EmergencyTileFloor
                            );
                            // Even the floor shape failed at this budget; remembering it keeps the next
                            // page from planning it and hitting the same failure first — but only for
                            // an allocation or kernel index-range failure, not a device fault that
                            // says nothing about the shape.
                            if (OnnxTiler.IsKernelIndexRangeFailure(ex))
                            {
                                RecordKernelIndexRangeFailure(modelPath, scale, isFp16, attempt);
                            }
                            else if (OnnxTiler.IsAllocationMemoryFailure(ex))
                            {
                                RecordTileShapeMemoryFailure(
                                    modelPath,
                                    scale,
                                    isFp16,
                                    attempt,
                                    budget
                                );
                            }
                            ForgetSingleSessionResidency();
                            sessionFactory.InvalidateSession(modelPath);
                            throw;
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        if (ex is AvifGpuNativeException { Status: AvifGpuStatus.Cuda })
                        {
                            // Sticky: a CUDA fault from the encoder poisons the device context for
                            // every later page. Disable the GPU AVIF path for the rest of the process
                            // and surface the fault. It is deliberately not a model fault (see
                            // IsModelFault), so the session stays cached.
                            _avifGpuDisabled = true;
                            logger.LogWarning(
                                ex,
                                "The avifgpu encoder reported a CUDA fault on device {Device}; the GPU AVIF path is disabled for the rest of this process and pages fall back to the CPU tiler with NetVips.",
                                deviceId
                            );
                        }

                        // A cancelled page says nothing about the model, and dropping the session
                        // would make the next page rebuild it for nothing. The same holds for this
                        // code's own configuration faults — a TileSize the tiler rejects, a blend
                        // region wider than a manual tile — the same types IsModelFault refuses to
                        // condemn a model for; invalidating here would tear down a healthy cached
                        // session (a ~300 ms rebuild) for every page until the config is fixed.
                        // Only a failure of the model's own execution can leave the session or its
                        // arena in a state a rebuild can change.
                        if (IsModelFault(ex))
                        {
                            ForgetSingleSessionResidency();
                            sessionFactory.InvalidateSession(modelPath);
                        }

                        throw;
                    }
                }

                // The session has run this grid, so it now holds this grid's footprint until the shape
                // changes, and the next page's budget discounts it (see ReadAutoVramBudget). Stored
                // after the loop so it is the attempt that actually ran — a descent that halved arrives
                // here with the halved split.
                string observedVariant;
                lock (_sessionShapeGate)
                {
                    long predictedPeak = OnnxTiler.PredictTilePeakBytes(
                        attempt,
                        scale,
                        modelPath,
                        modelSizeBytes,
                        isFp16,
                        profile
                    );
                    _ownSessionPeakBytes = predictedPeak;
                    if (
                        acquiredVariant is null
                        && sessionFactory.GetEffectiveSessionCapacity() <= 1
                    )
                    {
                        // The page actually ran its attempt on the single-session path's
                        // default-namespace session, so the registered shape's arena is resident
                        // until something flushes, invalidates or replaces that session. Requiring
                        // the null variant keeps a mid-page capacity flip to multi-session from
                        // marking default-namespace residency for a variant-run page.
                        _singleSessionShapeResident = true;
                    }
                    if (acquiredVariant is not null)
                    {
                        // Multi-session path: the variant's predicted peak joins the per-variant
                        // figures the budget fallback sums, keyed by (model full path, variant) —
                        // the same normalization the factory keys its cache with — so the same
                        // variant on two models is accounted separately, and variants the factory
                        // no longer holds are dropped from it.
                        _residentPeakBytes[(Path.GetFullPath(modelPath), acquiredVariant)] =
                            predictedPeak;
                        PruneResidentPeakBytesLocked();
                    }

                    if (acquiredVariant is not null)
                    {
                        observedVariant = acquiredVariant;
                    }
                    else
                    {
                        (int paddedWidth, int paddedHeight) = OnnxTiler.UniformTileTensorShape(
                            attempt
                        );
                        observedVariant = SessionKey.ForUpscale(
                            sessionFactory.GetEffectiveBackend(),
                            isFp16,
                            paddedWidth,
                            paddedHeight,
                            scale
                        );
                    }
                }

                RecordObservedTileFootprint(
                    deviceId,
                    modelPath,
                    scale,
                    attempt,
                    observedVramBefore,
                    observedProcessBefore,
                    shapeBuiltFresh
                );

                if (preEncoded)
                {
                    logger.LogDebug(
                        "GPU AVIF encode for {InputPath}: {GpuMs:F1} ms encode, {EntropyMs:F1} ms entropy, {DeviceMb:F1} MB device, {Blocks} blocks.",
                        Path.GetFileName(inputPath),
                        gpuStats.GpuMs,
                        gpuStats.EntropyMs,
                        gpuStats.DeviceBytes / (1024.0 * 1024.0),
                        gpuStats.Blocks
                    );
                }

                return (upscaledBytes, preEncoded, observedVariant);
            },
            cancellationToken
        );
    }

    /// <summary>
    /// Records what this page's padded tile shape actually cost the device, so the next plan for that
    /// shape is sized from a measurement instead of the calibration's extrapolation from two small
    /// benchmark tiles (see <see cref="OnnxTiler.PredictTilePeakBytes"/>).
    /// <para>
    /// The figure is this process's own growth across the page, taken from the driver's per-process
    /// figure when it has one (<see cref="OnnxTiler.TryGetProcessMemoryBytes"/>) and from the
    /// system-wide reading otherwise. The difference matters: the system-wide figure counts every other
    /// tenant, so another process allocating or freeing while the page runs lands in the measurement —
    /// the same padded shape was measured at 8406 MB once and 9683 MB another time, 1.3 GB apart, and
    /// the lower one reached a plan. The per-process figure cannot do that.
    /// </para>
    /// <para>
    /// What it covers is that shape's own footprint: the model weights if this page uploaded them, the
    /// execution provider's buffers for the shape, and its arena. Whatever the process already held —
    /// the probe's and the benchmark's arenas, a previous shape's buffers — is inside the baseline and
    /// stays out of it, which is what the plan that baseline's budget sized also assumed.
    /// </para>
    /// <para>
    /// Only a page that built its session's tensor shape fresh measures this: a reused shape allocates
    /// nothing of its own, so whatever the device shows it gaining while it ran belongs to something
    /// else, and recording that would size the next plan from noise. A page that descended through
    /// halved shapes is not fresh either: the halving path registers the shape it retries at, so the
    /// attempt that finally runs finds it already registered (see
    /// <c>ReleaseAndRegisterSessionShape</c>). Nothing here is allowed to fail the page — the
    /// measurement is an optimisation for the next plan, and the calibrator logs and swallows a store it
    /// cannot write.
    /// </para>
    /// </summary>
    private void RecordObservedTileFootprint(
        int deviceId,
        string modelPath,
        int scale,
        OnnxTiler.TileSplit split,
        long vramBefore,
        long? processVramBefore,
        bool shapeBuiltFresh
    )
    {
        if (!shapeBuiltFresh)
        {
            return;
        }

        long growth =
            processVramBefore is { } ownBefore && ReadProcessMemoryBytes(deviceId) is { } ownAfter
                ? ownAfter - ownBefore
                : ReadDeviceMemoryUsage(deviceId).VramUsed - vramBefore;
        if (growth <= 0)
        {
            return;
        }

        (int paddedWidth, int paddedHeight) = OnnxTiler.UniformTileTensorShape(split);
        deviceCalibrator.RecordObservedTilePeak(
            deviceId,
            ModelsDirectory,
            modelPath,
            scale,
            paddedWidth,
            paddedHeight,
            growth
        );
        logger.LogDebug(
            "Measured tile footprint for {Model} at {Width}x{Height}: {GrowthMb} MB; the next plan for this shape uses it instead of the analytic estimate.",
            Path.GetFileName(modelPath),
            paddedWidth,
            paddedHeight,
            growth / (1024 * 1024)
        );
    }

    /// <summary>
    /// The engine-to-tiler call, isolated as the one seam the memory-descent tests inject through. The
    /// OOM regression this descent exists for lived exactly at this boundary — the tiler used to
    /// swallow the failure and halve internally on the same session, hiding it from the engine — so
    /// the tests throw from here rather than only from the scope acquisition, and any wrapper that
    /// stops this call's exception from reaching the descent has to get past a test that watches
    /// this method fail.
    /// </summary>
    protected internal virtual byte[] UpscaleViaTiler(
        byte[] rgbBytes,
        int width,
        int height,
        int scale,
        InferenceSession session,
        OnnxTiler.TileSplit split,
        CancellationToken cancellationToken
    ) =>
        // One thread for every page, not whichever pool thread is free: the CUDA provider allocates a
        // per-thread context the first time a thread runs a session, and a page per pool thread paid
        // that 74 MB again (measured; see SingleThreadInferenceExecutor).
        SingleThreadInferenceExecutor.Run(() =>
            OnnxTiler.UpscaleRgb(
                rgbBytes,
                width,
                height,
                scale,
                session,
                split,
                cancellationToken: cancellationToken
            )
        );

    /// <summary>
    /// The GPU AVIF seam: the engine-to-avifgpu call, isolated like <see cref="UpscaleViaTiler"/> so
    /// the engine's GPU-path behaviour (the pre-encoded write, the whole-page CPU retry on a setup
    /// failure, the descent on out-of-memory, the sticky disable on a CUDA fault) can be tested with an
    /// injected fake instead of a GPU. The production path runs the accumulator loop on the single
    /// inference thread: the CUDA provider keeps a per-thread context, and the accumulator's device
    /// buffers are created and consumed by the thread that runs the inference.
    /// </summary>
    protected internal virtual (
        byte[] Bytes,
        bool PreEncoded,
        AvifGpuStats Stats
    ) UpscaleViaTilerGpu(
        byte[] rgbBytes,
        int width,
        int height,
        int scale,
        InferenceSession session,
        OnnxTiler.TileSplit split,
        int deviceId,
        AvifGpuEncodeOptions encode,
        CancellationToken cancellationToken
    ) =>
        SingleThreadInferenceExecutor.Run(() =>
            AvifGpuTiler.RunGpu(
                rgbBytes,
                width,
                height,
                scale,
                session,
                split,
                deviceId,
                encode,
                cancellationToken
            )
        );

    /// <summary>
    /// The slice of the page's budget the GPU AVIF accumulator reserves. Isolated as a seam so the
    /// reservation can be asserted without a GPU: the accumulator holds the page's RGB buffer and the
    /// per-tile scratch on the device for the whole page, and the tile planner must not size tiles
    /// against memory the encoder already owns.
    /// <para>
    /// The reservation is size-aware rather than a fixed 1280 MiB floor: it is the larger of that
    /// floor and <see cref="AvifGpuSelection.EstimateGpuAvifEncodeBytes"/> for the page's output
    /// pixel count, using the tiled estimate for the first plan and the larger whole-page estimate
    /// when the plan is a single whole-page tile (the planner replans once in that case). Clamped —
    /// the reservation can never make the budget negative, so a page with a tiny explicit budget
    /// still plans something.
    /// </para>
    /// </summary>
    protected internal virtual long ApplyGpuAvifReservation(
        long budget,
        bool gpuActive,
        long outputPixels,
        bool wholePage
    )
    {
        if (!gpuActive)
        {
            return budget;
        }

        long reserved = Math.Min(
            AvifGpuSelection.EstimateGpuAvifEncodeBytes(outputPixels, wholePage),
            Math.Max(0, budget)
        );
        logger.LogDebug(
            "Reserving {ReservedMb} MB of the {TotalMb} MB page budget for the GPU AVIF accumulator.",
            reserved / (1024.0 * 1024.0),
            budget / (1024.0 * 1024.0)
        );
        return budget - reserved;
    }

    /// <summary>
    /// The free device memory NVML reports for <paramref name="deviceId"/>, isolated as a seam so
    /// the proactive eviction decision can be driven deterministically in tests. Never spawns
    /// <c>nvidia-smi</c>: this is a guarded direct NVML query and returns false when the driver or
    /// figure is unavailable (including the sentinel values), which the engine treats as "do not
    /// evict" rather than guessing.
    /// </summary>
    protected internal virtual bool TryReadNvmlFreeBytes(int deviceId, out long freeBytes) =>
        NvmlMemoryProvider.TryGetFreeBytes(deviceId, out freeBytes);

    private void WarnGpuAvifVramFallbackOnce(string reason)
    {
        if (_avifGpuVramFallbackWarned)
        {
            return;
        }

        _avifGpuVramFallbackWarned = true;
        logger.LogWarning(
            "The GPU AVIF encoder cannot be used for this page because {Reason}; the page falls back to the NetVips encoder. This warning is logged once per process.",
            reason
        );
    }

    private enum GpuAvifHeadroomDecision
    {
        /// <summary>Free device memory meets the page's need (after any eviction).</summary>
        Sufficient,

        /// <summary>
        /// Free device memory is still below the need after maximal idle-session eviction; the
        /// caller should fall back to the CPU tiler / NetVips writer instead of attempting the GPU
        /// encode.
        /// </summary>
        Insufficient,

        /// <summary>
        /// NVML was unavailable or the check failed; the caller continues with the GPU path as
        /// though there were no figure to act on.
        /// </summary>
        Unknown,
    }

    private readonly record struct GpuAvifHeadroomResult(
        GpuAvifHeadroomDecision Decision,
        long FreeBytes,
        long NeedBytes,
        bool FreeBytesKnown
    );

    /// <summary>
    /// Proactively frees idle upscale-namespace sessions before a GPU AVIF page starts when live
    /// free device memory is below the page's encode estimate plus
    /// <see cref="AvifGpuSelection.EvictionHeadroomBytes"/>, and reports whether free memory suffices.
    /// When the planned session is not already resident the planned session's predicted tile peak is
    /// added to the need, because that session will allocate alongside the other residents and the
    /// encoder's accumulator; a resident planned session allocates nothing new and needs only the
    /// encode estimate. Above capacity one residency is a matching upscale-namespace cache variant;
    /// at capacity one (no upscale-namespace cache entries) the single-session path is resident only
    /// when the engine's registered tensor shape matches this model and split and its single-session
    /// residency marker is set (set only after a completed page ran on that default-namespace
    /// session and shape, cleared on flush, invalidation or rebuild — a registered shape alone can
    /// outlive the session). The current planned session
    /// variant (if resident) is protected and counted as the floor to keep; otherwise unrelated idle
    /// sessions are evicted so the session about to be built has room.
    /// <para>
    /// Returns <see cref="GpuAvifHeadroomDecision.Insufficient"/> when free memory remains below the
    /// need after maximal eviction, so the caller can fall back to the CPU tiler; a free-memory
    /// re-read that fails after an eviction is treated as insufficient too (conservative fallback).
    /// Returns <see cref="GpuAvifHeadroomDecision.Unknown"/> when the initial NVML read is unavailable
    /// or fails — proactive eviction is skipped and the page continues on the GPU path as before.
    /// Failures other than shutdown's <see cref="ObjectDisposedException"/> are logged at debug and
    /// return Unknown.
    /// </para>
    /// </summary>
    private GpuAvifHeadroomResult EnsureGpuAvifHeadroom(
        int deviceId,
        string modelPath,
        bool isFp16,
        int scale,
        OnnxTiler.TileSplit split,
        long outputPixels,
        long modelSizeBytes,
        DeviceMemoryProfile? profile
    )
    {
        try
        {
            bool wholePage = split.Columns <= 1 && split.Rows <= 1;
            long baseNeed = SaturatingAdd(
                AvifGpuSelection.EstimateGpuAvifEncodeBytes(outputPixels, wholePage),
                AvifGpuSelection.EvictionHeadroomBytes
            );
            long sessionPeak = Math.Max(
                0,
                OnnxTiler.PredictTilePeakBytes(
                    split,
                    scale,
                    modelPath,
                    modelSizeBytes,
                    isFp16,
                    profile
                )
            );
            long maxNeed = SaturatingAdd(baseNeed, sessionPeak);

            if (!TryReadNvmlFreeBytes(deviceId, out long freeBytes))
            {
                logger.LogDebug(
                    "NVML free memory is unavailable for device {Device}; skipping proactive GPU AVIF session eviction for {Model}.",
                    deviceId,
                    Path.GetFileName(modelPath)
                );
                return new(GpuAvifHeadroomDecision.Unknown, 0, 0, false);
            }

            // Upper bound on the need: if free memory covers the encode plus a fresh planned session
            // there is nothing to rethink, so the resident query is skipped entirely.
            if (freeBytes >= maxNeed)
            {
                return new(GpuAvifHeadroomDecision.Sufficient, freeBytes, baseNeed, true);
            }

            (int paddedWidth, int paddedHeight) = OnnxTiler.UniformTileTensorShape(split);
            string plannedVariant = SessionKey.ForUpscale(
                sessionFactory.GetEffectiveBackend(),
                isFp16,
                paddedWidth,
                paddedHeight,
                scale
            );
            string fullModelPath = NormalizeFailureMemoryModelPath(modelPath);
            IReadOnlyList<(string ModelPath, string Variant)> resident =
                sessionFactory.GetResidentUpscaleSessionVariants();
            bool plannedResident;
            if (sessionFactory.GetEffectiveSessionCapacity() > 1)
            {
                plannedResident = resident.Any(r =>
                    string.Equals(r.ModelPath, fullModelPath, StringComparison.Ordinal)
                    && string.Equals(r.Variant, plannedVariant, StringComparison.Ordinal)
                );
            }
            else
            {
                // Capacity 1 reports no upscale-namespace cache entries, so residency is the
                // engine's own marker plus the registered tensor shape: only a session that ran a
                // page of this model and shape (and has not since been flushed, invalidated or
                // rebuilt) holds the shape's arena. A fresh or recreated session allocates its
                // arena this page, so the session peak belongs in the need.
                lock (_sessionShapeGate)
                {
                    plannedResident =
                        _singleSessionShapeResident
                        && _sessionShapeModel is not null
                        && string.Equals(_sessionShapeModel, modelPath, StringComparison.Ordinal)
                        && _sessionShape == (paddedWidth, paddedHeight);
                }
            }
            long need = plannedResident ? baseNeed : maxNeed;
            if (freeBytes >= need)
            {
                return new(GpuAvifHeadroomDecision.Sufficient, freeBytes, need, true);
            }

            int keepAtLeast = plannedResident ? 1 : 0;
            int maxEvictions = Math.Max(0, resident.Count - keepAtLeast);
            if (maxEvictions == 0)
            {
                logger.LogDebug(
                    "GPU AVIF free memory {FreeMb} MB is below the {NeedMb} MB needed for {Model}, but there are no idle sessions to evict (resident {Resident}, keep {Keep}).",
                    freeBytes / (1024 * 1024),
                    need / (1024 * 1024),
                    Path.GetFileName(modelPath),
                    resident.Count,
                    keepAtLeast
                );
                return new(GpuAvifHeadroomDecision.Insufficient, freeBytes, need, true);
            }

            int evictionsDone = 0;
            bool rereadFailed = false;
            while (freeBytes < need && evictionsDone < maxEvictions)
            {
                int evicted = sessionFactory.EvictIdleUpscaleSessions(
                    1,
                    keepAtLeast,
                    fullModelPath,
                    plannedVariant
                );
                if (evicted <= 0)
                {
                    break;
                }

                evictionsDone += evicted;
                if (!TryReadNvmlFreeBytes(deviceId, out long reread))
                {
                    // The initial NVML read said there was not enough memory and an eviction just
                    // ran; without a figure proving the eviction freed enough, do not gamble on the
                    // GPU encode. The page falls back to the CPU tiler conservatively.
                    freeBytes = 0;
                    rereadFailed = true;
                    break;
                }
                freeBytes = reread;
            }

            if (rereadFailed)
            {
                logger.LogDebug(
                    "NVML free memory re-read for {Model} failed after evicting idle sessions; treating headroom as insufficient and falling back to the CPU tiler.",
                    Path.GetFileName(modelPath)
                );
            }

            if (evictionsDone > 0)
            {
                lock (_sessionShapeGate)
                {
                    PruneResidentPeakBytesLocked();
                }

                if (rereadFailed)
                {
                    logger.LogInformation(
                        "Evicted {Evicted} idle upscale session(s) for GPU AVIF encoding of {Model}; free memory re-read failed, treating headroom as insufficient.",
                        evictionsDone,
                        Path.GetFileName(modelPath)
                    );
                }
                else
                {
                    logger.LogInformation(
                        "Evicted {Evicted} idle upscale session(s) for GPU AVIF encoding of {Model}; {FreeMb} MB free, {NeedMb} MB needed.",
                        evictionsDone,
                        Path.GetFileName(modelPath),
                        freeBytes / (1024 * 1024),
                        need / (1024 * 1024)
                    );
                }
            }

            if (freeBytes < need)
            {
                if (!rereadFailed)
                {
                    logger.LogDebug(
                        "GPU AVIF free memory for {Model} remains {FreeMb} MB below the {NeedMb} MB needed after proactive eviction; falling back to the CPU tiler.",
                        Path.GetFileName(modelPath),
                        freeBytes / (1024 * 1024),
                        need / (1024 * 1024)
                    );
                }
                return new(GpuAvifHeadroomDecision.Insufficient, freeBytes, need, !rereadFailed);
            }

            return new(GpuAvifHeadroomDecision.Sufficient, freeBytes, need, true);
        }
        catch (ObjectDisposedException)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogDebug(
                ex,
                "Proactive GPU AVIF eviction for {Model} failed; continuing with the planned grid.",
                Path.GetFileName(modelPath)
            );
            return new(GpuAvifHeadroomDecision.Unknown, 0, 0, false);
        }
    }

    private enum GpuAvifVramDecision
    {
        /// <summary>No retry: descend the existing halving/floor path.</summary>
        None,

        /// <summary>Eviction (or freed memory) makes a same-grid GPU retry worth one attempt.</summary>
        Retry,

        /// <summary>
        /// After eviction the live free memory is still below the encode need (or NVML says so):
        /// the page falls back to the CPU tiler / NetVips writer instead of retrying or halving.
        /// </summary>
        FallbackToCpu,
    }

    private readonly record struct GpuAvifVramOutcome(
        GpuAvifVramDecision Decision,
        int Evicted,
        long FreeBytes,
        long RequiredBytes
    );

    /// <summary>
    /// The reactive one-shot eviction backstop after a GPU AVIF encode hit memory pressure: evicts
    /// every idle upscale-namespace session above the current attempt's protected variant (or above
    /// zero when that variant is not resident) in one factory call and then decides from live NVML
    /// free memory. When the post-eviction NVML read succeeds, free below the encode need is
    /// <see cref="GpuAvifVramDecision.FallbackToCpu"/> (regardless of whether the pre-eviction read
    /// succeeded) so the page can move to the CPU tiler instead of halving toward a failed floor,
    /// and free at or above the need is <see cref="GpuAvifVramDecision.Retry"/> only when something
    /// was evicted or the before figure (when readable) was short. When the post-eviction NVML read
    /// fails, it falls back to the old evidence — retry only when something was evicted — so a card
    /// without NVML keeps the existing descent. Never touches the detector's default namespace.
    /// </summary>
    private GpuAvifVramOutcome TryFreeVramForGpuAvifRetry(
        int deviceId,
        string modelPath,
        OnnxTiler.TileSplit split,
        bool isFp16,
        int scale,
        long outputPixels
    )
    {
        try
        {
            bool wholePage = split.Columns <= 1 && split.Rows <= 1;
            long required = SaturatingAdd(
                AvifGpuSelection.EstimateGpuAvifEncodeBytes(outputPixels, wholePage),
                AvifGpuSelection.EvictionHeadroomBytes
            );

            IReadOnlyList<(string ModelPath, string Variant)> resident =
                sessionFactory.GetResidentUpscaleSessionVariants();
            (int paddedWidth, int paddedHeight) = OnnxTiler.UniformTileTensorShape(split);
            string variant = SessionKey.ForUpscale(
                sessionFactory.GetEffectiveBackend(),
                isFp16,
                paddedWidth,
                paddedHeight,
                scale
            );
            string fullModelPath = NormalizeFailureMemoryModelPath(modelPath);
            bool currentResident = resident.Any(r =>
                string.Equals(r.ModelPath, fullModelPath, StringComparison.Ordinal)
                && string.Equals(r.Variant, variant, StringComparison.Ordinal)
            );
            int keepAtLeast = currentResident ? 1 : 0;
            int maxToEvict = resident.Count - keepAtLeast;

            bool hasBefore = TryReadNvmlFreeBytes(deviceId, out long before);
            int evicted = 0;
            if (maxToEvict > 0)
            {
                evicted = sessionFactory.EvictIdleUpscaleSessions(
                    maxToEvict,
                    keepAtLeast,
                    fullModelPath,
                    variant
                );
                if (evicted > 0)
                {
                    lock (_sessionShapeGate)
                    {
                        PruneResidentPeakBytesLocked();
                    }

                    logger.LogInformation(
                        "Evicted {Evicted} idle upscale session(s) after GPU AVIF memory pressure for {Model}.",
                        evicted,
                        Path.GetFileName(modelPath)
                    );
                }
            }

            bool hasAfter = TryReadNvmlFreeBytes(deviceId, out long after);
            if (!hasAfter)
            {
                // No post-eviction figure to judge by: keep the old evidence-based heuristic, so a
                // card without NVML retries only when something was actually evicted and otherwise
                // descends as before.
                return new(
                    evicted > 0 ? GpuAvifVramDecision.Retry : GpuAvifVramDecision.None,
                    evicted,
                    after,
                    required
                );
            }

            if (after < required)
            {
                // The post-eviction reading alone is enough to know a retry cannot fit, even when
                // the pre-eviction read failed.
                return new(GpuAvifVramDecision.FallbackToCpu, evicted, after, required);
            }

            return new(
                evicted > 0 || (hasBefore && before < required)
                    ? GpuAvifVramDecision.Retry
                    : GpuAvifVramDecision.None,
                evicted,
                after,
                required
            );
        }
        catch (ObjectDisposedException)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogDebug(
                ex,
                "Reactive GPU AVIF session eviction for {Model} failed; falling through to the memory descent.",
                Path.GetFileName(modelPath)
            );
            return new(GpuAvifVramDecision.None, 0, 0, 0);
        }
    }

    private static long SaturatingAdd(long left, long right)
    {
        if (left < 0)
        {
            left = 0;
        }

        if (right < 0)
        {
            right = 0;
        }

        return left > long.MaxValue - right ? long.MaxValue : left + right;
    }

    /// <summary>
    /// The chroma the GPU encoder writes for a colour page: Auto and Yuv444 are 4:4:4, Yuv420 is 4:2:0.
    /// A grayscale page is encoded mono (YUV400) whatever this says — there is no chroma to subsample.
    /// </summary>
    private static bool ResolveGpuYuv444(AvifGpuChroma chroma, bool isGrayscale) =>
        chroma != AvifGpuChroma.Yuv420;

    /// <summary>
    /// The automatic VRAM budget one page is planned with, with the engine's own cached session
    /// discounted from it.
    /// <para>
    /// The device figure counts the memory this process already holds: ONNX Runtime's arenas keep
    /// their high-water mark, so right after a page the card still shows the memory that page's tiles
    /// peaked at, and the next page's budget would be read against a card that looked full. That is
    /// what made the plan walk — measured on an RX 9070 XT, 1125x1600 page, fp16 4x ESRGAN: page 1
    /// planned 2x2 of 563x800 (512 px context, predicted 10.5 GB), page 2's budget was read as the
    /// 1.3 GB the device had left and planned 5x7 of 225x229 — below the 256 px quality floor — and
    /// the pages after that oscillated between 512 and 375 px context with a session rebuild each.
    /// </para>
    /// <para>
    /// What is discounted is what the driver reports for this process, not the tile grid's predicted
    /// cost, so the figure stays right while the arena grows from page to page and while a shape
    /// change leaves the previous grid's arena behind. Measured on an RTX 5070 Ti with the 1600p
    /// ESRGAN model at 2x2 of 563x800: the process held 7712 MB on the second page and 8738 MB on the
    /// twenty-fourth while the other tenants stayed at ~3.0 GB throughout; the grid's predicted cost
    /// (7416 MB) froze, so up to 1.6 GB of the engine's own memory was charged to those tenants and
    /// the budget fell from 10211 to 9184 MB over one chapter with nothing else on the card changing.
    /// The same figure makes the release paths self-correcting: once a session is dropped the
    /// process's usage drops with it, so a stale discount cannot inflate the budget. An explicit
    /// <c>MemoryBudgetBytes</c> is the operator's own number for the whole session and is never
    /// discounted.
    /// </para>
    /// </summary>
    /// <param name="ownSessionBytes">
    /// The footprint to discount, from <see cref="OwnSessionFootprintBytes"/>.
    /// </param>
    protected internal virtual long ReadAutoVramBudget(int deviceId, long ownSessionBytes) =>
        OnnxTiler.GetAvailableVramBudget(
            deviceId,
            config.Value.VramUtilizationFraction,
            config.Value.ResolvedVramSafetyMarginBytes,
            config.Value.ResolvedVramExclusiveThresholdBytes,
            ownSessionBytes
        );

    /// <summary>
    /// The device memory to add back to the budget because this process already holds it: the
    /// driver's per-process figure, or — where the driver has none — the cost predicted for the grid
    /// that last ran, whichever of its two sources is larger.
    /// <para>
    /// The reading is taken just before the page (see <c>processVramBefore</c> in
    /// <see cref="UpscaleFileStagedAsync"/>), so it describes the same moment as the device's used
    /// figure the budget is derived from, and it costs no extra query.
    /// </para>
    /// </summary>
    private long OwnSessionFootprintBytes(long? measuredThisProcess)
    {
        // The driver's per-process figure is what the device's used figure charges *this* process, so
        // discounting it leaves exactly the other tenants' share — the quantity the budget is allowed
        // to ignore. It is also the only source that survives a shape change: the prediction describes
        // one grid, so after the plan changes it drops immediately while the previous grid's arena is
        // still resident.
        if (measuredThisProcess is { } measured && measured > 0)
        {
            return measured;
        }

        // No per-process figure (a Vulkan implementation without the extension's per-process answer,
        // an unavailable nvidia-smi): the grid's cost is the best available figure, as it always was.
        // Returning zero instead would shrink the budget rather than merely make it less precise.
        // With multi-session caching several grids may be resident at once, and each holds its own
        // arena, so the fallback also sums the predicted peaks of every variant the factory still
        // holds — discounting only the last grid would charge the other residents to the other
        // tenants and shrink the budget below what the card can actually spare.
        lock (_sessionShapeGate)
        {
            // Reconcile against the factory's resident state before summing: the factory can
            // drop variants on its own between pages (an LRU eviction, a demotion flush, a
            // capacity drop), and a stale figure would keep being charged — over-discounting
            // the budget the other tenants are entitled to. The post-page prune covers the
            // page's own acquires; this covers everything the factory did since.
            PruneResidentPeakBytesLocked();

            long fallback = Math.Max(_ownSessionPeakBytes, _ownSessionMeasuredDeltaBytes);
            if (_residentPeakBytes.Count > 0)
            {
                long residentSum = 0;
                foreach (long predictedPeak in _residentPeakBytes.Values)
                {
                    residentSum += predictedPeak;
                }

                fallback = Math.Max(fallback, residentSum);
            }

            return fallback;
        }
    }

    /// <summary>
    /// Drops the per-variant footprint figures for sessions the factory no longer holds, so the
    /// fallback discount cannot keep charging for an evicted grid. Called under
    /// <see cref="_sessionShapeGate"/>; the factory call inside it takes only the factory's own
    /// lock, which never reaches back into the engine's gate.
    /// </summary>
    private void PruneResidentPeakBytesLocked()
    {
        if (_residentPeakBytes.Count == 0)
        {
            return;
        }

        IReadOnlyList<(string ModelPath, string Variant)> resident =
            sessionFactory.GetResidentUpscaleSessionVariants();
        // Tuple equality compares the two strings with the default (ordinal) string equality,
        // the same the dictionary's keys use.
        List<(string ModelPath, string Variant)> evicted =
        [
            .. _residentPeakBytes.Keys.Where(key => !resident.Contains(key)),
        ];
        foreach ((string ModelPath, string Variant) key in evicted)
        {
            _residentPeakBytes.Remove(key);
        }
    }

    /// <summary>
    /// Current device memory usage, isolated as a seam so the footprint the budget discounts can be
    /// pinned in a test without a device.
    /// </summary>
    protected internal virtual (long VramUsed, long GttUsed) ReadDeviceMemoryUsage(int deviceId) =>
        OnnxTiler.GetGpuMemoryUsage(deviceId);

    /// <summary>
    /// This process's own device memory as the driver reports it, isolated as a seam so the recording's
    /// source can be pinned without a device. Null when the driver exposes no per-process figure, in
    /// which case the recording falls back to the system-wide reading; see
    /// <see cref="OnnxTiler.TryGetProcessMemoryBytes"/> for why the per-process figure is the right one.
    /// </summary>
    protected internal virtual long? ReadProcessMemoryBytes(int deviceId) =>
        OnnxTiler.TryGetProcessMemoryBytes(deviceId);

    /// <summary>
    /// Registers the padded tensor shape the caller is about to run and returns the session to run it
    /// on, releasing the cached session first when that shape changed — or is still unknown, which the
    /// device probe's small tile leaves it as — so the execution provider's per-shape buffer cache
    /// cannot accumulate across a chapter. See <see cref="_sessionShape"/> for the measurement.
    /// <para>
    /// That release-on-shape-change is the single-session behaviour, taken when
    /// <see cref="IOnnxSessionFactory.GetEffectiveSessionCapacity"/> is 1. Above it the engine
    /// acquires under a variant keyed by model, backend, dtype, padded tensor shape and scale
    /// (<see cref="SessionKey.ForUpscale"/>): a shape change adds a cache entry instead of
    /// flushing, the factory's LRU decides what leaves, and the lease protects the session from
    /// eviction while the page runs on it.
    /// </para>
    /// <para>
    /// The shape gate is held across the decision, the release and the fetch. Releasing is a
    /// write-lock operation that waits for every in-flight inference scope to drain, so a caller that
    /// only took the gate for the decision and released after it could interleave with another page:
    /// that page's fetch would still find the previous shape's session cached and run on it, which is
    /// the accumulation this exists to prevent. Holding the gate through the fetch makes the whole
    /// registration/release/fetch sequence atomic, and the second page's release then waits for the
    /// first page's scope to end, so the session it retires is one the first page has finished with —
    /// no session ever carries two shapes. The cost is a brief serialisation of session acquisition.
    /// </para>
    /// <para>
    /// <see cref="ShapeChanged"/> is the decision itself, reported to the caller because it is also
    /// the only page that measures anything about the shape's footprint: a fresh shape allocates its
    /// buffers now, a reused one allocates nothing (see <c>RecordObservedTileFootprint</c>). In the
    /// multi-session path it is the lease's <see cref="SessionLease.Created"/>: a miss means the
    /// grid's buffers are being allocated by this page, a hit means they are already held.
    /// </para>
    /// </summary>
    /// <summary>
    /// The sticky plan for <paramref name="modelPath"/> at this page size and scale/backend/precision
    /// context, or a fresh one when the last plan was for a different model, page size or context, no
    /// longer fits the budget within <see cref="StickyPlanBudgetTolerance"/>, or its padded tile shape
    /// hit memory pressure at this budget (see <see cref="_failedTileShapes"/>). When a failed-shape
    /// entry for the same model/backend/scale/precision is now unblocked at this budget and has a
    /// different padded shape from the sticky plan, the plan is re-planned so the previously failed
    /// shape can be reconsidered; the retained entry still blocks it again if the budget returns to the
    /// failed value. The replanned split replaces the sticky one, so a descent the engine had to
    /// perform does not become the plan for the next page by default. Internal so the reuse rule can
    /// be exercised without a device.
    /// </summary>
    internal OnnxTiler.TileSplit ReuseOrPlanTileSplit(
        string modelPath,
        int width,
        int height,
        int scale,
        long budget,
        long modelSizeBytes,
        bool isFp16,
        DeviceMemoryProfile? profile,
        bool ignoreStickyPlan = false
    )
    {
        lock (_stickyPlanGate)
        {
            GpuBackend backend = GetEffectiveBackendForStickyPlan(modelPath);

            if (
                !ignoreStickyPlan
                && string.Equals(_stickyPlan.Model, modelPath, StringComparison.Ordinal)
                && _stickyPlan.Width == width
                && _stickyPlan.Height == height
                && _stickyPlan.Scale == scale
                && _stickyPlan.IsFp16 == isFp16
                && _stickyPlan.Backend == backend
            )
            {
                // Predicted now rather than remembered: the shape this plan runs may have been measured
                // since it was chosen, and PredictTilePeakBytes prefers that measurement to the analytic
                // estimate. Comparing the remembered figure against the budget would test a plan against
                // a cost it no longer has — the log showed exactly that, the sticky line reporting the
                // 3356 MB the plan was chosen with while the page itself reported the 4386 MB the shape
                // had since been measured at.
                long peak = OnnxTiler.PredictTilePeakBytes(
                    _stickyPlan.Split,
                    scale,
                    modelPath,
                    modelSizeBytes,
                    isFp16,
                    profile
                );
                bool shapeRejected = IsTileShapeRejected(
                    modelPath,
                    scale,
                    isFp16,
                    backend,
                    _stickyPlan.Split,
                    budget
                );
                // A failed shape is kept forever (until cache overflow), so budget growth can make
                // it unblocked again. If the sticky plan is a different shape than one that is now
                // retryable, replan so the planner can reconsider it. When the sticky plan already is
                // that shape, keep returning it instead of replanning on every page.
                bool unblockedDifferentShape =
                    !shapeRejected
                    && HasUnblockedDifferentFailedTileShape(
                        modelPath,
                        scale,
                        isFp16,
                        backend,
                        _stickyPlan.Split,
                        budget
                    );
                if (
                    !shapeRejected
                    && !unblockedDifferentShape
                    && peak <= (long)(budget * (1 + StickyPlanBudgetTolerance))
                )
                {
                    logger.LogDebug(
                        "Keeping the previous page's plan for {Model} at {Width}x{Height}: {Columns}x{Rows} tiles of {TileWidth}x{TileHeight} (predicted peak: {PeakMb} MB, budget: {BudgetMb} MB).",
                        Path.GetFileName(modelPath),
                        width,
                        height,
                        _stickyPlan.Split.Columns,
                        _stickyPlan.Split.Rows,
                        _stickyPlan.Split.TileWidth,
                        _stickyPlan.Split.TileHeight,
                        peak / (1024 * 1024),
                        budget / (1024 * 1024)
                    );
                    return _stickyPlan.Split;
                }
            }

            OnnxTiler.TileSplit planned = OnnxTiler.PlanTileSplit(
                width,
                height,
                scale,
                modelPath,
                budget,
                modelSizeBytes,
                isFp16,
                profile,
                (paddedWidth, paddedHeight) =>
                    IsTileShapeRejected(
                        modelPath,
                        scale,
                        isFp16,
                        backend,
                        paddedWidth,
                        paddedHeight,
                        budget
                    )
            );
            _stickyPlan = (modelPath, width, height, scale, isFp16, backend, planned);
            return planned;
        }
    }

    /// <summary>
    /// Records that a padded tile shape actually hit an allocation memory failure at
    /// <paramref name="budget"/>, keeping the largest budget it failed at. Internal so the
    /// sticky/replan rule can be exercised without a GPU. Only the failed-shape dictionary is
    /// locked; the backend lookup happens before the lock and no planner or session-factory call
    /// runs under it. Best-effort: a bookkeeping exception is logged at debug and swallowed so it
    /// can never replace the original memory exception being handled.
    /// </summary>
    internal void RecordTileShapeMemoryFailure(
        string modelPath,
        int scale,
        bool isFp16,
        int paddedWidth,
        int paddedHeight,
        long budget
    )
    {
        try
        {
            GpuBackend backend = sessionFactory.GetEffectiveBackend();
            var key = new FailedTileShapeKey(
                NormalizeFailureMemoryModelPath(modelPath),
                backend,
                scale,
                isFp16,
                paddedWidth,
                paddedHeight
            );
            lock (_failedTileShapeGate)
            {
                if (_failedTileShapes.TryGetValue(key, out long recorded) && recorded >= budget)
                {
                    return;
                }

                if (
                    _failedTileShapes.Count >= FailedTileShapeCacheCapacity
                    && !_failedTileShapes.ContainsKey(key)
                )
                {
                    _failedTileShapes.Clear();
                }

                _failedTileShapes[key] = budget;
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(
                ex,
                "Could not record the failed tile shape {Width}x{Height} for {Model}; ignoring.",
                paddedWidth,
                paddedHeight,
                Path.GetFileName(modelPath)
            );
        }
    }

    private void RecordTileShapeMemoryFailure(
        string modelPath,
        int scale,
        bool isFp16,
        OnnxTiler.TileSplit split,
        long budget
    )
    {
        try
        {
            (int paddedWidth, int paddedHeight) = OnnxTiler.UniformTileTensorShape(split);
            RecordTileShapeMemoryFailure(
                modelPath,
                scale,
                isFp16,
                paddedWidth,
                paddedHeight,
                budget
            );
        }
        catch (Exception ex)
        {
            logger.LogDebug(
                ex,
                "Could not compute or record the failed tile shape for {Model}; ignoring.",
                Path.GetFileName(modelPath)
            );
        }
    }

    /// <summary>
    /// Reads the effective backend for sticky-plan identity and failed-shape bookkeeping. Best-effort:
    /// a failure returns the default backend rather than breaking planning.
    /// </summary>
    private GpuBackend GetEffectiveBackendForStickyPlan(string modelPath)
    {
        try
        {
            return sessionFactory.GetEffectiveBackend();
        }
        catch (Exception ex)
        {
            logger.LogDebug(
                ex,
                "Could not read the effective backend for {Model}; continuing with the default backend.",
                Path.GetFileName(modelPath)
            );
            return default;
        }
    }

    /// <summary>
    /// Whether there is a failed-shape entry for the same model, backend, scale and precision whose
    /// padded shape differs from <paramref name="stickySplit"/> and is no longer blocked at
    /// <paramref name="budget"/> (see <see cref="IsFailedTileShapeBlockedAtBudget"/>). Entries are
    /// retained until cache overflow, so the caller uses this to discard a sticky fallback plan and
    /// let the planner reconsider the previously failed shape now that the budget grew past the
    /// margin. A sticky plan that already is that shape returns false, avoiding a replan on every
    /// page at the higher budget. Best-effort: a failure here returns false rather than breaking
    /// planning. Callers hold <see cref="_stickyPlanGate"/>; this method only takes
    /// <see cref="_failedTileShapeGate"/> (sticky -> failure locking order), and it makes no planner
    /// or session-factory call under the failure lock.
    /// </summary>
    private bool HasUnblockedDifferentFailedTileShape(
        string modelPath,
        int scale,
        bool isFp16,
        GpuBackend backend,
        OnnxTiler.TileSplit stickySplit,
        long budget
    )
    {
        try
        {
            (int stickyWidth, int stickyHeight) = OnnxTiler.UniformTileTensorShape(stickySplit);
            string normalizedPath = NormalizeFailureMemoryModelPath(modelPath);
            lock (_failedTileShapeGate)
            {
                foreach ((FailedTileShapeKey key, long failedBudget) in _failedTileShapes)
                {
                    if (
                        key.Scale == scale
                        && key.IsFp16 == isFp16
                        && key.Backend == backend
                        && string.Equals(key.ModelPath, normalizedPath, StringComparison.Ordinal)
                        && (key.PaddedWidth != stickyWidth || key.PaddedHeight != stickyHeight)
                        && !IsFailedTileShapeBlockedAtBudget(failedBudget, budget)
                    )
                    {
                        return true;
                    }
                }

                return false;
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(
                ex,
                "Could not inspect failed tile shapes for {Model}; keeping the sticky plan.",
                Path.GetFileName(modelPath)
            );
            return false;
        }
    }

    private static string NormalizeFailureMemoryModelPath(string modelPath)
    {
        try
        {
            return Path.GetFullPath(modelPath);
        }
        catch
        {
            return modelPath;
        }
    }

    /// <summary>
    /// Whether <paramref name="paddedWidth"/> x <paramref name="paddedHeight"/> failed at a budget
    /// this page is still at (see <see cref="IsFailedTileShapeBlockedAtBudget"/>). The backend is
    /// read before the lock, and this helper is the only thing the planner callback calls.
    /// Best-effort like the recording side: a bookkeeping failure answers false so planning
    /// continues. Internal so the bookkeeping rules can be exercised without a GPU.
    /// </summary>
    internal bool IsTileShapeRejected(
        string modelPath,
        int scale,
        bool isFp16,
        int paddedWidth,
        int paddedHeight,
        long budget
    )
    {
        try
        {
            GpuBackend backend = sessionFactory.GetEffectiveBackend();
            return IsTileShapeRejected(
                modelPath,
                scale,
                isFp16,
                backend,
                paddedWidth,
                paddedHeight,
                budget
            );
        }
        catch (Exception ex)
        {
            logger.LogDebug(
                ex,
                "Could not query the failed tile shape {Width}x{Height} for {Model}; treating it as allowed.",
                paddedWidth,
                paddedHeight,
                Path.GetFileName(modelPath)
            );
            return false;
        }
    }

    internal void RecordKernelIndexRangeFailure(
        string modelPath,
        int scale,
        bool isFp16,
        OnnxTiler.TileSplit split
    )
    {
        try
        {
            (int paddedWidth, int paddedHeight) = OnnxTiler.UniformTileTensorShape(split);
            if (paddedWidth <= 0 || paddedHeight <= 0)
            {
                return;
            }

            GpuBackend backend = sessionFactory.GetEffectiveBackend();
            RecordKernelIndexRangeFailure(
                modelPath,
                scale,
                isFp16,
                backend,
                paddedWidth,
                paddedHeight
            );
        }
        catch (Exception ex)
        {
            logger.LogDebug(
                ex,
                "Could not record kernel index-range upper bound for {Model}.",
                Path.GetFileName(modelPath)
            );
        }
    }

    internal void RecordKernelIndexRangeFailure(
        string modelPath,
        int scale,
        bool isFp16,
        GpuBackend backend,
        int paddedWidth,
        int paddedHeight
    )
    {
        long area = (long)paddedWidth * paddedHeight;
        if (area <= 0)
        {
            return;
        }

        var key = new KernelBoundKey(
            NormalizeFailureMemoryModelPath(modelPath),
            backend,
            scale,
            isFp16
        );
        bool tightened;
        long? previousMinArea = null;
        lock (_failedTileShapeGate)
        {
            if (!_kernelRejectedMinArea.TryGetValue(key, out long existing))
            {
                _kernelRejectedMinArea[key] = area;
                tightened = true;
            }
            else if (area < existing)
            {
                previousMinArea = existing;
                _kernelRejectedMinArea[key] = area;
                tightened = true;
            }
            else
            {
                tightened = false;
            }
        }

        if (tightened)
        {
            logger.LogInformation(
                "Learned kernel index-range tile area ceiling for {Model} ({Backend}, {Scale}x, fp16={IsFp16}): rejecting padded tiles with area >= {Area} px (triggered by {Width}x{Height}, previous={PreviousArea}).",
                Path.GetFileName(modelPath),
                backend,
                scale,
                isFp16,
                area,
                paddedWidth,
                paddedHeight,
                previousMinArea?.ToString() ?? "none"
            );
        }
    }

    private bool IsTileShapeRejected(
        string modelPath,
        int scale,
        bool isFp16,
        GpuBackend backend,
        int paddedWidth,
        int paddedHeight,
        long budget
    )
    {
        try
        {
            string normalizedModel = NormalizeFailureMemoryModelPath(modelPath);
            long area = (long)paddedWidth * paddedHeight;
            var boundKey = new KernelBoundKey(normalizedModel, backend, scale, isFp16);
            var key = new FailedTileShapeKey(
                normalizedModel,
                backend,
                scale,
                isFp16,
                paddedWidth,
                paddedHeight
            );
            lock (_failedTileShapeGate)
            {
                if (
                    area > 0
                    && _kernelRejectedMinArea.TryGetValue(boundKey, out long minRejectedArea)
                    && area >= minRejectedArea
                )
                {
                    return true;
                }

                return _failedTileShapes.TryGetValue(key, out long failedBudget)
                    && IsFailedTileShapeBlockedAtBudget(failedBudget, budget);
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(
                ex,
                "Could not query the failed tile shape {Width}x{Height} for {Model}; treating it as allowed.",
                paddedWidth,
                paddedHeight,
                Path.GetFileName(modelPath)
            );
            return false;
        }
    }

    private bool IsTileShapeRejected(
        string modelPath,
        int scale,
        bool isFp16,
        GpuBackend backend,
        OnnxTiler.TileSplit split,
        long budget
    )
    {
        try
        {
            (int paddedWidth, int paddedHeight) = OnnxTiler.UniformTileTensorShape(split);
            return IsTileShapeRejected(
                modelPath,
                scale,
                isFp16,
                backend,
                paddedWidth,
                paddedHeight,
                budget
            );
        }
        catch (Exception ex)
        {
            logger.LogDebug(
                ex,
                "Could not query the failed tile shape for {Model}; treating it as allowed.",
                Path.GetFileName(modelPath)
            );
            return false;
        }
    }

    private (SessionLease Lease, bool ShapeChanged, string? Variant) AcquireSessionForShape(
        string modelPath,
        OnnxTiler.TileSplit split,
        bool isFp16,
        int scale
    )
    {
        lock (_sessionShapeGate)
        {
            (int paddedWidth, int paddedHeight) = OnnxTiler.UniformTileTensorShape(split);

            if (sessionFactory.GetEffectiveSessionCapacity() > 1)
            {
                // Multi-session caching: the variant carries everything that makes this grid's
                // session distinct, so a shape change adds a cache entry instead of flushing the
                // whole cache, and the factory's LRU decides what leaves. The registration still
                // happens, so a backend demotion that drops the capacity back to 1 between pages
                // finds the single-session path comparing against the shape that last ran.
                RegisterSessionShapeLocked(modelPath, split);
                string variant = SessionKey.ForUpscale(
                    sessionFactory.GetEffectiveBackend(),
                    isFp16,
                    paddedWidth,
                    paddedHeight,
                    scale
                );
                SessionLease lease = sessionFactory.AcquireSession(modelPath, variant);
                return (lease, lease.Created, variant);
            }

            // Single-session path: the fallback discount uses _ownSessionPeakBytes alone. Drop
            // any per-variant figures left from a multi-session era — a backend demotion between
            // pages can drop the capacity to 1 while the factory's flush retires the old
            // variants — so the discount cannot charge grids this path will never run.
            if (_residentPeakBytes.Count > 0)
            {
                _residentPeakBytes.Clear();
            }

            bool shapeChanged = RegisterSessionShapeLocked(modelPath, split);
            if (shapeChanged)
            {
                logger.LogDebug(
                    "Tile shape for {Model} changed to {Width}x{Height}; releasing the cached session so the execution provider's per-shape buffer cache cannot accumulate across the chapter.",
                    Path.GetFileName(modelPath),
                    paddedWidth,
                    paddedHeight
                );
                // The flush frees every resident session, so the per-variant figures the budget
                // fallback discounts go with them.
                _residentPeakBytes.Clear();
                _singleSessionShapeResident = false;
                sessionFactory.ReleaseCachedSessions();
                GC.Collect();
            }

            // Scope before fetch, so an eviction on another thread cannot free the session between
            // the two statements; the drain that disposes evicted sessions takes the write lock and
            // therefore waits for this scope to end.
            IDisposable scope = sessionFactory.EnterInferenceScope();
            try
            {
                InferenceSession session = sessionFactory.GetOrCreateSession(modelPath);
                return (
                    new SessionLease(session, created: false, scope.Dispose),
                    shapeChanged,
                    null
                );
            }
            catch
            {
                scope.Dispose();
                throw;
            }
        }
    }

    /// <summary>
    /// Frees the cached session and registers <paramref name="split"/> as the shape the next fetch
    /// will run, as one critical section under <see cref="_sessionShapeGate"/>. Used by the
    /// memory-pressure descent, which has just decided to halve: the release is unconditional — the
    /// session being dropped is the one whose arena failed the allocation, and a rebuild is the
    /// point — unlike <see cref="AcquireSessionForShape"/>, which releases only when the shape it is
    /// about to run differs from the registered one. The registration is what keeps the descent's
    /// next <see cref="AcquireSessionForShape"/> from flushing again for a shape it just chose, and
    /// doing both under the gate is what keeps another page from registering its own shape and
    /// fetching between the release and this registration.
    /// </summary>
    private void ReleaseAndRegisterSessionShape(string modelPath, OnnxTiler.TileSplit split)
    {
        lock (_sessionShapeGate)
        {
            RegisterSessionShapeLocked(modelPath, split);
            // The flush frees every resident session in every namespace — the OOM backstop, which
            // the multi-session cache does not soften — so the per-variant figures the budget
            // fallback discounts go with them.
            _residentPeakBytes.Clear();
            _singleSessionShapeResident = false;
            sessionFactory.ReleaseCachedSessions();
        }
    }

    /// <summary>
    /// Clears the single-session residency marker: invalidating, flushing or rebuilding the
    /// default-namespace session drops the arena the registered shape depended on, so the next
    /// headroom check must count the session peak again. Callers run this without an inference
    /// scope or lease held, to keep the gate/scope lock order.
    /// </summary>
    private void ForgetSingleSessionResidency()
    {
        lock (_sessionShapeGate)
        {
            _singleSessionShapeResident = false;
        }
    }

    /// <summary>
    /// Synchronously flushes the factory's whole cache and drops the per-variant footprint figures
    /// the budget fallback discounts, for the call sites where the engine provably holds no
    /// inference scope and needs the memory gone before its next step (the GTT safety net, the
    /// chapter boundary).
    /// </summary>
    private void ReleaseFactorySessionsAndForgetPeaks()
    {
        lock (_sessionShapeGate)
        {
            _residentPeakBytes.Clear();
            _singleSessionShapeResident = false;
        }

        sessionFactory.ReleaseCachedSessions();
    }

    /// <summary>
    /// Registers the padded tensor shape <paramref name="split"/> will be inferred at and reports
    /// whether that differs from the shape the cached session was last used at (or the model changed,
    /// or no shape is known yet). The caller must hold <see cref="_sessionShapeGate"/>, which is what
    /// makes the decision, the release that follows and the fetch that follows both atomic against
    /// other pages.
    /// </summary>
    private bool RegisterSessionShapeLocked(string modelPath, OnnxTiler.TileSplit split)
    {
        (int paddedWidth, int paddedHeight) = OnnxTiler.UniformTileTensorShape(split);
        bool changed =
            _sessionShapeModel is null
            || !string.Equals(_sessionShapeModel, modelPath, StringComparison.Ordinal)
            || _sessionShape != (paddedWidth, paddedHeight);
        _sessionShapeModel = modelPath;
        _sessionShape = (paddedWidth, paddedHeight);
        return changed;
    }

    /// <summary>
    /// The model input's dtype, remembered per (model path, backend) so the page's plan does not
    /// rebuild a session to read it. A miss builds a temporary un-cached session: above capacity
    /// one the default namespace's single slot belongs to the detector and the calibrator, and a
    /// resident upscaler copy there would double the weights beside the variant cache — which is
    /// why this path exists only above capacity one. The session is in no cache, so nothing
    /// evicts it and no inference scope is needed around the metadata read; this method disposes
    /// it. The answer is the model file's, so the one-time build is paid once per process, not
    /// per page.
    /// </summary>
    private bool ResolveInputIsFp16(string modelPath)
    {
        GpuBackend backend = sessionFactory.GetEffectiveBackend();
        var cacheKey = (modelPath, backend);
        if (_modelInputFp16.TryGetValue(cacheKey, out bool cached))
        {
            return cached;
        }

        using InferenceSession probeSession = sessionFactory.CreateSession(modelPath);
        bool isFp16 =
            probeSession.InputMetadata.TryGetValue("input", out var inputMeta)
            && inputMeta.ElementType == typeof(Float16);

        if (_modelInputFp16.Count >= ModelUsableCacheCapacity)
        {
            _modelInputFp16.Clear();
        }

        _modelInputFp16[cacheKey] = isFp16;
        return isFp16;
    }

    /// <summary>
    /// Whether this model can run on the configured device at this scale, remembered for the
    /// process after the first answer.
    /// <para>
    /// The question is asked with one small tile through the real path, because there is no other
    /// way to know: an execution provider that does not implement a model's kernels does not say
    /// so at session creation, it returns NaN from the first inference. Running that check on a
    /// <see cref="ModelProbeTilePixels"/> tile costs milliseconds, while running it on the page costs
    /// the whole page.
    /// </para>
    /// </summary>
    private async Task<(
        bool Usable,
        Exception? TransientFailure,
        Exception? StructuralFailure
    )> ModelUsableOnThisDeviceAsync(
        string modelPath,
        int scale,
        int deviceId,
        CancellationToken cancellationToken
    )
    {
        var key = new ModelScaleKey(modelPath, scale);

        lock (_modelUsable)
        {
            if (_modelUsable.TryGetValue(key, out bool known))
            {
                return (known, null, null);
            }
        }

        // What an earlier process already learned about this model on this device. The probe below
        // costs a 256 px inference whose device memory ONNX Runtime's WebGPU buffer cache never
        // returns — measured at ~4.9 GB resident for the rest of the process — so it is only run when
        // the answer is genuinely unknown. A driver change that invalidates it is caught by the
        // per-tile guard on the page itself, which reports the model fault and condemns the model
        // through RecordModelFailure.
        bool? remembered = deviceCalibrator.TryGetModelUsableVerdict(
            deviceId,
            ModelsDirectory,
            modelPath,
            scale
        );
        if (remembered is { } verdict)
        {
            logger.LogDebug(
                "Model {Model} was already probed on this device ({Verdict}); skipping the probe inference.",
                Path.GetFileName(modelPath),
                verdict ? "usable" : "unusable"
            );
            lock (_modelUsable)
            {
                _modelUsable[key] = verdict;
            }

            return (verdict, null, null);
        }

        bool usable;
        bool cacheVerdict = true;
        Exception? transientFailure = null;
        Exception? structuralFailure = null;
        try
        {
            usable = await Task.Run(
                () =>
                {
                    if (sessionFactory.GetEffectiveSessionCapacity() > 1)
                    {
                        // Temporary un-cached session, for the dtype probe's reason: above
                        // capacity one the default namespace's single slot belongs to the
                        // detector and the calibrator, and a resident upscaler copy there
                        // would double the model's weights beside the variant cache —
                        // unaccounted in the budget fallback and evictable by the detector's
                        // next fetch. The verdict is cached per (model, scale), so the
                        // one-time rebuild is paid once per verdict, not per page. The probe
                        // still runs on the single inference thread, so it does not allocate a
                        // second per-thread provider context on a pool thread; the session
                        // itself goes away with the probe.
                        using InferenceSession session = sessionFactory.CreateSession(modelPath);
                        _ = SingleThreadInferenceExecutor.Run(() =>
                            OnnxTiler.UpscaleTile(
                                CreateProbeTile(ModelProbeTilePixels),
                                ModelProbeTilePixels,
                                ModelProbeTilePixels,
                                scale,
                                session,
                                cancellationToken
                            )
                        );
                    }
                    else
                    {
                        try
                        {
                            // The scope is taken before the fetch so an eviction cannot dispose the
                            // session between the lookup and the Run below.
                            using (sessionFactory.EnterInferenceScope())
                            {
                                InferenceSession session = sessionFactory.GetOrCreateSession(
                                    modelPath
                                );

                                // The decode is what rejects a broken model, so the probe goes
                                // through it. It runs on the pages' thread, so the provider's
                                // per-thread context for this session is the one the pages then
                                // reuse instead of a second one.
                                _ = SingleThreadInferenceExecutor.Run(() =>
                                    OnnxTiler.UpscaleTile(
                                        CreateProbeTile(ModelProbeTilePixels),
                                        ModelProbeTilePixels,
                                        ModelProbeTilePixels,
                                        scale,
                                        session,
                                        cancellationToken
                                    )
                                );
                            }
                        }
                        finally
                        {
                            // A capacity-1 usability probe runs on the default-namespace session
                            // and can rebuild it for the probe tile, so whatever arena the
                            // registered page shape held is no longer guaranteed resident; the
                            // next headroom check must count the session peak again. Cleared
                            // after the inference scope has ended (a flush waits for scopes), so
                            // the gate is never taken while a factory read scope is held.
                            ForgetSingleSessionResidency();
                        }
                    }

                    return true;
                },
                cancellationToken
            );
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (ObjectDisposedException)
        {
            // Shutdown raced the probe: the singleton factory is already disposing, so
            // EnterInferenceScope/GetOrCreateSession throw ObjectDisposedException. That says
            // nothing about the model — the same reasoning IsCandidateModelFailure applies to the
            // real-tile path — so it must not fall into the structural catch below, which would
            // report the candidate unusable and then surface the generic permanent "no model can
            // upscale" InvalidOperationException, dropping the chapter's spool for a teardown
            // artefact. Rethrown as-is so the infrastructure classification upstream
            // (MangaJaNaiWorkerClient.IsInfrastructureFailure walks the chain for it) treats the
            // page as retryable rather than terminal.
            throw;
        }
        catch (NonFiniteModelOutputException ex)
        {
            // Transient, not structural: the provider ran the model but produced NaN/Inf, the
            // failure a driver reset or a mis-executing provider produces once — the reason the
            // type is classified retryable upstream. Caching it made the *first* attempt terminal
            // already: the candidate loop skips a cached-unusable model and then throws the generic
            // permanent "no model can upscale" error, so the probe path defeated the retry before
            // the real page was ever reached. The type is handed to the caller instead, so a probe
            // that only failed this way surfaces as the retryable failure it is.
            ForgetSingleSessionResidency();
            sessionFactory.InvalidateSession(modelPath);
            logger.LogWarning(
                ex,
                "Model {Model} produced non-finite output during the device probe; it will be retried.",
                Path.GetFileName(modelPath)
            );
            usable = false;
            cacheVerdict = false;
            transientFailure = ex;
        }
        catch (Exception ex) when (IsTransientProbeFailure(ex))
        {
            // Transient: a resource hiccup (out of memory, a lost device) or an IO error, not a
            // property of the model. Skip the model for this attempt but do NOT cache the verdict,
            // so a later page retries it once the resource is available again. The exception is
            // returned to the caller so that, when no candidate can be probed, its type survives
            // instead of being flattened into a permanent "no model works" error.
            ForgetSingleSessionResidency();
            sessionFactory.InvalidateSession(modelPath);
            logger.LogWarning(
                ex,
                "Model {Model} could not be probed because of a transient failure; it will be retried.",
                Path.GetFileName(modelPath)
            );
            usable = false;
            cacheVerdict = false;
            transientFailure = ex;
        }
        catch (Exception ex)
        {
            // Structural: a graph that does not expose "input"/"output", a corrupt or non-ONNX
            // file, an output at a different scale, or a provider that refuses it — the model
            // cannot serve this scale here. Candidate selection deliberately appends every .onnx as
            // a last resort, so a single bad file must be skipped rather than abort the page while
            // a working candidate follows. The verdict is cached only once it is conclusive —
            // deterministic by construction, or a repeated failure (see RecordModelFailure) — so a
            // provider that refused the graph once is probed again rather than taken out for the
            // process, and a non-model fault (this code's own config error) records no verdict at
            // all. Skipping this attempt is unaffected either way.
            //
            // The session is invalidated only when the failure is the model's own, exactly as the
            // real-tile path does (see UpscaleWithModelAsync): a tiler config fault — a TileSize the
            // tiler rejects, an invalid blend region — is not something a rebuild changes, and
            // invalidating for it tore down a healthy cached session (~300 ms) once per candidate
            // per page until the config was fixed.
            if (IsModelFault(ex))
            {
                ForgetSingleSessionResidency();
                sessionFactory.InvalidateSession(modelPath);
            }

            bool permanentVerdict = IsModelFault(ex) && RecordModelFailure(key, ex);
            if (permanentVerdict)
            {
                // The verdict is cached for the process, so this failure is not transient and will not
                // be retried: an operator must see why a model dropped out of service.
                logger.LogWarning(
                    ex,
                    "Model {Model} cannot run on this device; it is unusable for this process and will be skipped.",
                    Path.GetFileName(modelPath)
                );
            }
            else
            {
                logger.LogDebug(
                    ex,
                    "Model {Model} could not be probed on this device; skipping it.",
                    Path.GetFileName(modelPath)
                );
            }

            usable = false;
            cacheVerdict = permanentVerdict;
            // Only a failure the provider reports for the model itself is a reason to blame the
            // provider; this code's own config fault leaves this null and must not demote anything.
            structuralFailure = IsModelFault(ex) ? ex : null;
        }

        if (cacheVerdict)
        {
            RecordUsable(key, usable);
            deviceCalibrator.SetModelUsableVerdict(
                deviceId,
                ModelsDirectory,
                modelPath,
                scale,
                usable
            );
        }

        return (usable, transientFailure, structuralFailure);
    }

    /// <summary>
    /// True for a probe failure that says nothing about the model itself: a resource error (memory,
    /// a lost device) or an IO error. Such a failure must not become a permanent "unusable" verdict.
    /// </summary>
    private static bool IsTransientProbeFailure(Exception ex) =>
        OnnxTiler.IsMemoryException(ex) || ex is IOException;

    /// <summary>
    /// True for a real-tile failure that means the model cannot serve this scale on this device, as
    /// opposed to something a retry could get past. Mirrors how the probe classifies its own failures
    /// (<see cref="IsTransientProbeFailure"/>), so a model that passes the 256 px probe and then fails
    /// on the real grid is skipped rather than aborting the page while a working candidate follows.
    /// Cancellation and a disposed session factory are not the model's fault and are never treated as
    /// a model failure.
    /// </summary>
    internal static bool IsCandidateModelFailure(Exception ex) =>
        ex is not OperationCanceledException
        && ex is not ObjectDisposedException
        && !IsTransientProbeFailure(ex);

    /// <summary>
    /// True for a failure the execution provider reports for the model itself — a graph it cannot
    /// load, an operator or shape it does not implement, an output whose geometry does not match the
    /// requested scale, an input it does not name the way the engine requires. Only such a failure can
    /// leave the session or its arena in a state a rebuild changes, so this is what invalidates the
    /// cached session (see <see cref="UpscaleWithModelAsync"/>).
    /// <para>
    /// It is also the eligibility gate for the process-lifetime "unusable on this device" verdict,
    /// not the verdict itself: <see cref="RecordModelFailure"/> records that verdict only for a
    /// deterministic fault or after a repeated failure. A failure this returns false for skips the
    /// candidate for this page but leaves the model usable, so a tiler bug or a misconfigured
    /// <c>TileSize</c> cannot disable a model that works.
    /// </para>
    /// </summary>
    internal static bool IsModelFault(Exception ex) =>
        ex
            is OnnxRuntimeException
                or NonFiniteModelOutputException
                or ModelContractMismatchException;

    /// <summary>
    /// A deterministic RGB gradient. Content does not matter for the probe — it only asks whether
    /// the model returns numbers at all — but a flat tile would not exercise a kernel that needs
    /// variation.
    /// </summary>
    private static byte[] CreateProbeTile(int size)
    {
        byte[] tile = new byte[size * size * 3];
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                int idx = (y * size + x) * 3;
                tile[idx] = (byte)(x * 255 / (size - 1));
                tile[idx + 1] = (byte)(y * 255 / (size - 1));
                tile[idx + 2] = (byte)((x + y) * 255 / (2 * size - 2));
            }
        }

        return tile;
    }

    /// <summary>
    /// Records a failure that <see cref="IsModelFault"/> attributed to the model and reports whether
    /// it has now become a process-lifetime unusable verdict, recording that verdict in
    /// <see cref="_modelUsable"/> when it has.
    /// <para>
    /// A deterministic fault — the engine's own contract mismatch, or a model file ONNX Runtime
    /// cannot load — latches on the first observation: no retry makes a corrupt graph load or gives a
    /// model a geometry it does not produce. Every other failure is counted and only the second
    /// consecutive one at the same (model, scale) condemns the model, because the first is
    /// indistinguishable from a driver reset or a stalled provider queue. The count is per key rather
    /// than global so a model that works at 2x is not taken out by a 4x probe.
    /// </para>
    /// </summary>
    private bool RecordModelFailure(ModelScaleKey key, Exception ex)
    {
        lock (_modelUsable)
        {
            if (IsDeterministicallyUnusable(ex))
            {
                _modelFailureCount.Remove(key);
                _modelUsable[key] = false;
                return true;
            }

            if (
                _modelFailureCount.Count >= ModelUsableCacheCapacity
                && !_modelFailureCount.ContainsKey(key)
            )
            {
                _modelFailureCount.Clear();
            }

            _modelFailureCount.TryGetValue(key, out int count);
            count++;
            _modelFailureCount[key] = count;
            if (count < ModelFailureRecurrenceThreshold)
            {
                return false;
            }

            _modelFailureCount.Remove(key);
            _modelUsable[key] = false;
            return true;
        }
    }

    /// <summary>
    /// Clears a model's failure count after it has actually upscaled a page, so a failure either
    /// side of the success does not accumulate into a process-lifetime verdict.
    /// </summary>
    private void ClearModelFailure(ModelScaleKey key)
    {
        lock (_modelUsable)
        {
            _modelFailureCount.Remove(key);
        }
    }

    /// <summary>
    /// True for a model failure that is deterministic by construction and so may condemn the model on
    /// a single observation: the engine's own contract mismatch (a geometry or element type the model
    /// cannot satisfy), and a file ONNX Runtime cannot load or parse. No retry makes a corrupt file
    /// load or a graph acquire the fixed input the engine requires.
    /// </summary>
    internal static bool IsDeterministicallyUnusable(Exception ex) =>
        ex is ModelContractMismatchException
        || (ex is OnnxRuntimeException onnx && IsModelLoadFailure(onnx.Message));

    /// <summary>
    /// The status text ONNX Runtime returns when it cannot load or parse the model file (a non-ONNX
    /// file, a truncated protobuf, a graph with no model). Deliberately narrow: a provider failure on
    /// the same exception type must stay subject to the recurrence rule.
    /// </summary>
    private static bool IsModelLoadFailure(string message) =>
        message.Contains("Load model", StringComparison.OrdinalIgnoreCase)
        || message.Contains("Protobuf parsing", StringComparison.OrdinalIgnoreCase)
        || message.Contains("does not have a graph", StringComparison.OrdinalIgnoreCase);

    private void MarkModelUnusable(string modelPath, int scale, Exception ex) =>
        RecordModelFailure(new ModelScaleKey(modelPath, scale), ex);

    /// <summary>
    /// Stores a probe verdict, clearing the cache first when it is full so an unbounded set of
    /// unrelated <c>.onnx</c> files cannot grow it without limit.
    /// </summary>
    private void RecordUsable(ModelScaleKey key, bool usable)
    {
        lock (_modelUsable)
        {
            if (_modelUsable.Count >= ModelUsableCacheCapacity && !_modelUsable.ContainsKey(key))
            {
                _modelUsable.Clear();
            }

            _modelUsable[key] = usable;
        }
    }

    private static void SaveImage(
        NetVips.Image image,
        string outputPath,
        CompressionFormat format,
        int? quality
    )
    {
        string? dir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
        {
            Directory.CreateDirectory(dir);
        }

        switch (format)
        {
            case CompressionFormat.Avif:
                image.Heifsave(
                    outputPath,
                    q: quality ?? 80,
                    compression: NetVips.Enums.ForeignHeifCompression.Av1
                );
                break;
            case CompressionFormat.Webp:
                image.Webpsave(outputPath, q: quality ?? 80);
                break;
            case CompressionFormat.Jpg:
                image.Jpegsave(outputPath, q: quality ?? 85);
                break;
            case CompressionFormat.Png:
                image.Pngsave(outputPath);
                break;
            default:
                image.WriteToFile(outputPath);
                break;
        }
    }

    /// <summary>
    ///     Test seam: retains terminal (Published/Abandoned) spool attempt directories on disk
    ///     after closing so spool-lifecycle tests can inspect STATE and manifest contents.
    /// </summary>
    internal bool RetainTerminalAttemptsForTests { get; set; }
}
