using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;

namespace MangaIngestWithUpscaling.Shared.Services.Upscaling;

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
}
