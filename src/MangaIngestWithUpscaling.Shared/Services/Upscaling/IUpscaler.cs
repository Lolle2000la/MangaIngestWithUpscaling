using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.ImageProcessing;

namespace MangaIngestWithUpscaling.Shared.Services.Upscaling;

public interface IUpscaler
{
    Task Upscale(
        string inputPath,
        string outputPath,
        UpscalerProfile profile,
        CancellationToken cancellationToken
    );

    Task Upscale(
        string inputPath,
        string outputPath,
        UpscalerProfile profile,
        IProgress<UpscaleProgress> progress,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Upscales a chapter with a stable page-spool identity. The default implementation forwards to
    /// the context-free overload so existing implementations (and test doubles) stay valid.
    /// </summary>
    Task Upscale(
        string inputPath,
        string outputPath,
        UpscalerProfile profile,
        IProgress<UpscaleProgress>? progress,
        PageUpscaleSpoolContext? spoolContext,
        CancellationToken cancellationToken
    ) => Upscale(inputPath, outputPath, profile, progress!, cancellationToken);

    /// <summary>
    /// Preprocesses the input (resize/format conversion) if configured and returns a disposable
    /// handle to the archive that should be fed to <see cref="UpscalePreprocessedAsync"/>. The
    /// handle is a no-op wrapper around the original path when preprocessing is not needed. The
    /// handle is an <see cref="IPrivatePreprocessedInput"/> when it owns a private copy of the
    /// archive; a plain <see cref="IPreprocessedInput"/> only references the given path and must
    /// not be assumed stable while library paths can still move.
    /// </summary>
    Task<IPreprocessedInput> PreprocessAsync(
        string inputPath,
        UpscalerProfile profile,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Upscales a previously preprocessed input to the output path.
    /// </summary>
    Task UpscalePreprocessedAsync(
        IPreprocessedInput preprocessed,
        string outputPath,
        UpscalerProfile profile,
        IProgress<UpscaleProgress>? progress,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Upscales a preprocessed chapter with a stable page-spool identity. The default implementation
    /// forwards to the context-free overload so existing implementations stay valid.
    /// </summary>
    Task UpscalePreprocessedAsync(
        IPreprocessedInput preprocessed,
        string outputPath,
        UpscalerProfile profile,
        IProgress<UpscaleProgress>? progress,
        PageUpscaleSpoolContext? spoolContext,
        CancellationToken cancellationToken
    ) => UpscalePreprocessedAsync(preprocessed, outputPath, profile, progress, cancellationToken);

    Task DownloadModelsIfNecessary(CancellationToken cancellationToken);
}

/// <summary>
///     Marker for an <see cref="IUpscaler"/> that actually honours the page-spool context overloads
///     (rather than only satisfying them through the default forwarding implementation). Callers
///     pass <see cref="PageUpscaleSpoolContext"/> only when the resolved upscaler advertises this
///     capability, so test doubles of <see cref="IUpscaler"/> continue to receive the context-free
///     calls they configure.
/// </summary>
public interface ISpoolContextUpscaler : IUpscaler { }

/// <summary>
///     Result of a whole-chapter upscale whose engine captured per-page execution metadata.
///     <see cref="Pages" /> is null when the run produced no per-page metadata (the output already
///     existed, or the producer could not describe the run); otherwise it holds one entry per
///     upscaled page, sorted by page index.
/// </summary>
public sealed record UpscaledChapterResult(IReadOnlyList<PageUpscaleMetadata>? Pages);

/// <summary>
///     Marker for an <see cref="IUpscaler" /> whose upscale path returns the per-page execution
///     metadata the engine captured, so a caller can persist it with the archive (full marker
///     write). The plain <see cref="IUpscaler" /> members are unchanged; callers that need the
///     metadata resolve this capability and call the metadata overloads.
/// </summary>
public interface IUpscalerWithMetadata : IUpscaler
{
    /// <summary>
    ///     Preprocesses and upscales <paramref name="inputPath" />, returning the per-page execution
    ///     metadata of the upscaled chapter.
    /// </summary>
    Task<UpscaledChapterResult> UpscaleWithMetadataAsync(
        string inputPath,
        string outputPath,
        UpscalerProfile profile,
        IProgress<UpscaleProgress>? progress,
        PageUpscaleSpoolContext? spoolContext,
        CancellationToken cancellationToken
    );

    /// <summary>
    ///     Upscales a previously preprocessed input, returning the per-page execution metadata of
    ///     the upscaled chapter.
    /// </summary>
    Task<UpscaledChapterResult> UpscalePreprocessedWithMetadataAsync(
        IPreprocessedInput preprocessed,
        string outputPath,
        UpscalerProfile profile,
        IProgress<UpscaleProgress>? progress,
        PageUpscaleSpoolContext? spoolContext,
        CancellationToken cancellationToken
    );
}

/// <summary>
///     Marker for an <see cref="IUpscalerWithMetadata" /> that can run the whole-chapter upscale
///     with an explicit <see cref="ImagePreprocessingOptions" /> set supplied per call instead of
///     the options resolved from the shared configuration. The one-time legacy colour-routing
///     repair re-executes a chapter with the settings it inferred, which differ from whatever the
///     configuration currently holds, so the caller passes them directly; the existing
///     configuration-driven members are unchanged.
/// </summary>
public interface IPreprocessingOverrideUpscaler : IUpscalerWithMetadata
{
    /// <summary>
    ///     Preprocesses and upscales <paramref name="inputPath" /> applying exactly
    ///     <paramref name="preprocessingOptions" /> (the shared configuration's preprocessing
    ///     settings are bypassed, not merged), returning the per-page execution metadata of the
    ///     upscaled chapter. Options that request no preprocessing pass the input through
    ///     untouched, exactly as the configuration-driven path does.
    /// </summary>
    Task<UpscaledChapterResult> UpscaleWithMetadataAsync(
        string inputPath,
        string outputPath,
        UpscalerProfile profile,
        ImagePreprocessingOptions preprocessingOptions,
        IProgress<UpscaleProgress>? progress,
        PageUpscaleSpoolContext? spoolContext,
        CancellationToken cancellationToken
    );
}

/// <summary>
/// Disposable handle to the archive (temporary preprocessed CBZ, or the original path) that
/// should be upscaled. Disposing releases the temporary file when one was created.
/// </summary>
public interface IPreprocessedInput : IDisposable
{
    string InputPath { get; }

    /// <summary>
    ///     Metadata learned for each page while preprocessing built the private archive, keyed by the
    ///     normalized relative entry name in <see cref="InputPath" />. Null when preprocessing did not
    ///     run or did not collect metadata; the engine then falls back to a cheap header read per page.
    /// </summary>
    IReadOnlyDictionary<string, PreprocessedPageMetadata>? PageMetadata => null;
}

/// <summary>
///     Marks a preprocessed input that owns a private copy of the archive (for example a temporary
///     resized CBZ) rather than referencing a path the caller's library owns. Only a private input
///     may be handed straight to inference while library paths can still move: a plain
///     <see cref="IPreprocessedInput"/> (the pass-through wrapper around the original path) merely
///     references a live library path that a concurrent rename may relocate, so the consumer must
///     materialize it into a private snapshot first.
/// </summary>
public interface IPrivatePreprocessedInput : IPreprocessedInput
{
    /// <summary>
    ///     Identity of the source archive the private copy was produced from, when the producer
    ///     captured one. The consumer compares it against the chapter's current source before
    ///     inference and discards the prefetched bytes when they no longer match (a concurrent
    ///     rewrite/replacement moved the source on). The default is null, meaning the producer
    ///     captured no fingerprint and the consumer cannot verify staleness; it then falls back to
    ///     its existing behaviour.
    /// </summary>
    SourceArchiveFingerprint? SourceFingerprint => null;
}

public sealed record UpscaleProgress(
    int? Total,
    int? Current,
    string? Phase,
    string? StatusMessage
);
