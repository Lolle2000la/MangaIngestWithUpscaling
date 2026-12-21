using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;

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

    Task DownloadModelsIfNecessary(CancellationToken cancellationToken);
}

/// <summary>
/// Disposable handle to the archive (temporary preprocessed CBZ, or the original path) that
/// should be upscaled. Disposing releases the temporary file when one was created.
/// </summary>
public interface IPreprocessedInput : IDisposable
{
    string InputPath { get; }
}

/// <summary>
///     Marks a preprocessed input that owns a private copy of the archive (for example a temporary
///     resized CBZ) rather than referencing a path the caller's library owns. Only a private input
///     may be handed straight to inference while library paths can still move: a plain
///     <see cref="IPreprocessedInput"/> (the pass-through wrapper around the original path) merely
///     references a live library path that a concurrent rename may relocate, so the consumer must
///     materialize it into a private snapshot first.
/// </summary>
public interface IPrivatePreprocessedInput : IPreprocessedInput { }

public sealed record UpscaleProgress(
    int? Total,
    int? Current,
    string? Phase,
    string? StatusMessage
);
