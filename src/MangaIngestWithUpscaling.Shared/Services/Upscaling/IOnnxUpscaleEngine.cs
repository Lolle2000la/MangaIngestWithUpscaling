using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Services.ImageProcessing;

namespace MangaIngestWithUpscaling.Shared.Services.Upscaling;

/// <summary>
///     Result of a staged single-page upscale: the deferred output-write task (completes once the
///     encoded file is published) and the per-page execution metadata captured when inference
///     completed. Null metadata means the implementation could not describe the run.
/// </summary>
public sealed record StagedUpscaleResult(Task Write, PageUpscaleMetadata? Metadata);

public interface IOnnxUpscaleEngine
{
    Task UpscaleFileAsync(
        string inputPath,
        string outputPath,
        int scale,
        CompressionFormat format,
        int? quality,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Like <see cref="UpscaleFileAsync"/>, but the outer task completes as soon as inference is done
    /// and the GPU is free. The returned inner task completes once the output file is written.
    /// Callers can start the next page's inference before awaiting it. The inner task must always
    /// be awaited so encode failures are observed.
    /// </summary>
    /// <param name="grayscaleDetectionThreshold">
    ///     Overrides <see
    ///     cref="MangaIngestWithUpscaling.Shared.Configuration.UpscalerConfig.GrayscaleDetectionThreshold"/>
    ///     for this page's
    ///     grayscale/colour routing (legacy GUI 0-24 units). Null uses the worker's own
    ///     configuration; the streamed-chapter path passes the threshold the server resolved for
    ///     the chapter, so pages are routed under the setting the server described instead of the
    ///     worker's.
    /// </param>
    Task<Task> UpscaleFileStagedAsync(
        string inputPath,
        string outputPath,
        int scale,
        CompressionFormat format,
        int? quality,
        CancellationToken cancellationToken,
        double? grayscaleDetectionThreshold = null
    );

    /// <summary>
    ///     Like <see cref="UpscaleFileStagedAsync"/>, but the outer task completes with the staged
    ///     result: the write task plus the per-page execution metadata captured when inference
    ///     finished (model actually selected including fallbacks, dimensions, routing decision,
    ///     version). The default implementation forwards to the plain staged call and describes the
    ///     run best-effort from <paramref name="preprocessing" /> and the scale, so implementations
    ///     (and test fakes) that do not capture metadata stay valid.
    /// </summary>
    /// <param name="grayscaleDetectionThreshold">
    ///     See <see cref="UpscaleFileStagedAsync" />.
    /// </param>
    /// <param name="preprocessing">
    ///     What preprocessing (max-dimension resize, format conversion) learned about this page, or
    ///     null when the page reached the engine unprocessed; the metadata copies the fields it
    ///     carries and leaves the rest unknown.
    /// </param>
    async Task<StagedUpscaleResult> UpscaleFileStagedWithMetadataAsync(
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
        Task write = await UpscaleFileStagedAsync(
            inputPath,
            outputPath,
            scale,
            format,
            quality,
            cancellationToken,
            grayscaleDetectionThreshold
        );

        return new StagedUpscaleResult(
            write,
            new PageUpscaleMetadata
            {
                PageIndex = 0,
                Model = UpscaleModel.Unknown,
                ModelFileName = null,
                UpscalerVersion = EngineIdentity.BuildVersion(),
                ExecutionSide = UpscaleExecutionSide.Unknown,
                UpscaledAtUtc = DateTime.UtcNow,
                OriginalWidth = preprocessing?.OriginalWidth,
                OriginalHeight = preprocessing?.OriginalHeight,
                PreprocessedWidth = preprocessing?.Width,
                PreprocessedHeight = preprocessing?.Height,
                UpscaledWidth = null,
                UpscaledHeight = null,
                ScaleFactor = scale is >= 1 and <= 4 ? (ScaleFactor)scale : ScaleFactor.Unknown,
                MaxDimension = preprocessing?.MaxDimension,
                MaxDimensionSelected = preprocessing?.MaxDimensionSelected,
                MaxDimensionApplied = preprocessing?.MaxDimensionApplied,
                SmartDownscaleFactor = preprocessing?.SmartDownscaleFactor,
                IsGrayscale = preprocessing?.IsGrayscale,
            }
        );
    }

    Task UpscaleCbzAsync(
        string inputCbzPath,
        string outputCbzPath,
        int scale,
        CompressionFormat format,
        int? quality,
        IProgress<UpscaleProgress>? progress,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Upscales <paramref name="inputCbzPath"/> into a CBZ at <paramref name="outputCbzPath"/>
    /// while keeping encoded pages in a semi-durable spool attempt addressed by
    /// <paramref name="spoolContext"/>. A default implementation forwards to the context-free
    /// overload so existing implementations (and test fakes) remain valid.
    /// </summary>
    Task UpscaleCbzAsync(
        string inputCbzPath,
        string outputCbzPath,
        int scale,
        CompressionFormat format,
        int? quality,
        IProgress<UpscaleProgress>? progress,
        PageUpscaleSpoolContext? spoolContext,
        CancellationToken cancellationToken
    ) =>
        UpscaleCbzAsync(
            inputCbzPath,
            outputCbzPath,
            scale,
            format,
            quality,
            progress,
            cancellationToken
        );

    /// <summary>
    ///     Like <see
    ///     cref="UpscaleCbzAsync(string, string, int, CompressionFormat, int?, IProgress{UpscaleProgress}, CancellationToken)" />,
    ///     but completes with the per-page execution metadata of every page of the chapter (sorted
    ///     by page index, adopted pages included) so the caller can persist it with the archive.
    ///     The default implementation runs the plain upscale and reports null metadata, so
    ///     implementations (and test fakes) that do not capture metadata stay valid.
    /// </summary>
    /// <param name="grayscaleDetectionThreshold">
    ///     Overrides <see
    ///     cref="MangaIngestWithUpscaling.Shared.Configuration.UpscalerConfig.GrayscaleDetectionThreshold"/>
    ///     for the chapter's grayscale/colour routing (legacy GUI 0-24 units). Null uses the
    ///     worker's own configuration; the forced legacy colour-route repair passes the snapshot
    ///     its analysis ran with. The default implementation cannot apply it — the plain upscale
    ///     it forwards to takes no threshold — and reports null metadata anyway.
    /// </param>
    async Task<IReadOnlyList<PageUpscaleMetadata>?> UpscaleCbzWithMetadataAsync(
        string inputCbzPath,
        string outputCbzPath,
        int scale,
        CompressionFormat format,
        int? quality,
        IProgress<UpscaleProgress>? progress,
        CancellationToken cancellationToken,
        double? grayscaleDetectionThreshold = null
    )
    {
        await UpscaleCbzAsync(
            inputCbzPath,
            outputCbzPath,
            scale,
            format,
            quality,
            progress,
            cancellationToken
        );
        return null;
    }

    /// <summary>
    ///     Spool-aware variant of <see cref="UpscaleCbzWithMetadataAsync" />; the default
    ///     implementation forwards to the context-free plain overload (threshold included) so
    ///     existing implementations (and test fakes) remain valid.
    /// </summary>
    /// <param name="grayscaleDetectionThreshold">
    ///     See <see
    ///     cref="UpscaleCbzWithMetadataAsync(string, string, int, CompressionFormat, int?, IProgress{UpscaleProgress}, CancellationToken, double?)" />.
    /// </param>
    Task<IReadOnlyList<PageUpscaleMetadata>?> UpscaleCbzWithMetadataAsync(
        string inputCbzPath,
        string outputCbzPath,
        int scale,
        CompressionFormat format,
        int? quality,
        IProgress<UpscaleProgress>? progress,
        PageUpscaleSpoolContext? spoolContext,
        CancellationToken cancellationToken,
        double? grayscaleDetectionThreshold = null
    ) =>
        UpscaleCbzWithMetadataAsync(
            inputCbzPath,
            outputCbzPath,
            scale,
            format,
            quality,
            progress,
            cancellationToken,
            grayscaleDetectionThreshold
        );
}
