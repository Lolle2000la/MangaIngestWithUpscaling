using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Services.ImageProcessing;

namespace MangaIngestWithUpscaling.Shared.Services.Upscaling;

/// <summary>
/// Drives upscale execution. The worker is an in-process ONNX runtime rather than a separate
/// process: a job and a chapter are the two shapes a caller can submit, and each keeps exactly one
/// model session cached while it runs. The session cache is deliberately bounded
/// (<see cref="OnnxSessionFactory.MaxCachedSessions"/>) and released when the job or chapter ends,
/// so caching is per-unit-of-work rather than across units — holding a second model resident would
/// double the device memory budget for no gain, since consecutive chapters are the common case and
/// reloading one session is a couple of seconds.
/// <para>
/// <see cref="ReleaseGpuCacheAsync"/> is what performs that release for the streamed-chapter path.
/// The whole-CBZ path drops its session the same way, so both end up in the same state; only the
/// code that gets there differs.
/// </para>
/// </summary>
public interface IMangaJaNaiWorkerClient
{
    /// <summary>
    /// Runs one upscale job (a whole CBZ or a single image) in the in-process ONNX engine and
    /// returns when it has finished.
    /// </summary>
    /// <param name="request">The job to run.</param>
    /// <param name="progress">Optional sink for per-file progress events.</param>
    /// <param name="cancellationToken">Cancels the in-flight job. Cancellation is cooperative: the running tile finishes and no further tile is started.</param>
    /// <param name="timeout">Optional inactivity timeout; when exceeded the job is cancelled. The
    /// clock resets on the job's own progress — per page of a CBZ — rather than on whether a
    /// progress sink was passed, so a job submitted without one is not a hard wall-clock limit.</param>
    Task<UpscaleJobResult> RunJobAsync(
        UpscaleJobRequest request,
        IProgress<UpscaleProgress>? progress,
        CancellationToken cancellationToken,
        TimeSpan? timeout
    );

    /// <summary>
    /// Runs a chapter as a stream of pages: <paramref name="pages"/> is consumed and sent to the
    /// worker as it is produced, and <paramref name="onPageDone"/> is invoked as each page finishes
    /// so the caller can stream it back immediately. The call returns when the last page is done.
    /// </summary>
    /// <param name="request">Chapter output settings.</param>
    /// <param name="pages">The pages to process, in order.</param>
    /// <param name="progress">Optional sink for progress events.</param>
    /// <param name="onPageDone">Invoked for every finished page (upscaled or failed).</param>
    /// <param name="cancellationToken">Cancels the chapter. Cooperative as for <see cref="RunJobAsync"/>: an in-flight tile finishes, then no further tile is started.</param>
    /// <param name="timeout">Optional inactivity timeout; when exceeded the chapter is cancelled.</param>
    Task<UpscaleJobResult> RunChapterAsync(
        ChapterJobRequest request,
        IAsyncEnumerable<ChapterPage> pages,
        IProgress<UpscaleProgress>? progress,
        Action<UpscaleJobFile> onPageDone,
        CancellationToken cancellationToken,
        TimeSpan? timeout
    );

    /// <summary>
    /// Releases the device memory the worker holds, and returns it to the driver. This is what the
    /// streamed-chapter path calls when a chapter ends; the whole-CBZ path drops its own session
    /// instead. Reloading a session afterwards costs a couple of seconds, so this is not something
    /// to call between pages — only between chapters.
    /// </summary>
    Task<bool> ReleaseGpuCacheAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Describes a single upscale job: a whole CBZ or a single image to upscale into a folder.
/// </summary>
public sealed record UpscaleJobRequest
{
    public required string Id { get; init; }
    public required string InputPath { get; init; }
    public required string OutputFolder { get; init; }
    public string OutputFilename { get; init; } = "%filename%";
    public required CompressionFormat Format { get; init; }
    public required ScaleFactor Scale { get; init; }

    /// <summary>Lossy compression quality; null uses the worker's workflow default.</summary>
    public int? Quality { get; init; }

    /// <summary>
    ///     Stable spool identity supplied by the local caller (chapter task key, raw source content
    ///     fingerprint and final destination); null lets the engine derive a path-keyed fallback.
    /// </summary>
    public PageUpscaleSpoolContext? SpoolContext { get; init; }

    /// <summary>
    ///     The grayscale-detection threshold (legacy GUI 0-24 units) the caller resolved for this
    ///     job; null lets the engine fall back to its own configuration. The forced legacy
    ///     color-route repair passes the snapshot its analysis ran with, so the re-upscale routes
    ///     pages under the setting the analysis described instead of whatever the configuration
    ///     holds now.
    /// </summary>
    public double? GrayscaleDetectionThreshold { get; init; }
}

/// <summary>
/// Outcome of a single page in an upscale job, as reported by <see cref="UpscaleJobFile.Status"/>.
/// <para>
/// The distinction is the contract between the producer that runs the engine and the streamed-chapter
/// consumer that decides what to upload: only <see cref="Success"/> means
/// <see cref="UpscaleJobFile.Output"/> holds upscaled pixels. Note that <see cref="Output"/> is set
/// even for a failure — the engine writes the fallback copy to the page's destination as it goes — so
/// the status, not the presence of a path, is what separates the two.
/// </para>
/// </summary>
public enum UpscaleJobStatus
{
    /// <summary>The page was decoded and upscaled; <see cref="UpscaleJobFile.Output"/> is the result.</summary>
    Success,

    /// <summary>The page could not be upscaled; the caller fails the chapter rather than substituting the source page.</summary>
    Error,
}

/// <summary>
///     One page's outcome in a job. <see cref="Metadata" /> carries the per-page execution metadata
///     the engine captured when inference completed (model actually selected, dimensions, routing
///     decision, version), stamped with this page's index; null when the page failed or the
///     producer could not describe the run.
/// </summary>
public sealed record UpscaleJobFile(
    string Input,
    string Output,
    UpscaleJobStatus Status,
    PageUpscaleMetadata? Metadata = null
);

/// <summary>Output settings for a streamed chapter. Pages arrive later via the page stream.</summary>
public sealed record ChapterJobRequest
{
    public required string Id { get; init; }
    public required string OutputFolder { get; init; }
    public required CompressionFormat Format { get; init; }
    public required ScaleFactor Scale { get; init; }
    public int TotalPages { get; init; }

    /// <summary>Lossy compression quality; null uses the worker's workflow default.</summary>
    public int? Quality { get; init; }

    /// <summary>
    ///     The grayscale-detection threshold (legacy GUI 0-24 units) the server resolved for this
    ///     chapter; null lets the engine fall back to the worker's own configuration. The streamed
    ///     path sets it from the manifest's preprocessing options, because the server hashed those
    ///     options into the chapter identity: routing pages under the worker's own threshold would
    ///     upscale them under a setting the server never described.
    /// </summary>
    public double? GrayscaleDetectionThreshold { get; init; }
}

/// <summary>
///     One page of a streamed chapter. <see cref="PreprocessedMetadata" /> carries what the server's
///     preprocessing learned about the page (dimensions, max-dimension and smart-downscale
///     decisions); the worker copies it into the page's execution metadata. Null when no
///     preprocessing payload was sent.
/// </summary>
public sealed record ChapterPage(
    int Index,
    string Name,
    string Path,
    PreprocessedPageMetadata? PreprocessedMetadata = null
);

/// <summary>
///     Outcome of a job or streamed chapter. <see cref="Pages" /> carries the per-page execution
///     metadata of a whole-CBZ run (every page, sorted by page index, so a consumer can persist it
///     with the archive); null for single-image jobs and for producers that do not capture
///     metadata. The streamed-chapter path reports metadata per <see cref="UpscaleJobFile" />
///     instead, leaving this null.
/// </summary>
public sealed record UpscaleJobResult(
    string Id,
    string Status,
    IReadOnlyList<UpscaleJobFile> Files,
    double ElapsedSeconds,
    IReadOnlyList<PageUpscaleMetadata>? Pages = null
);
