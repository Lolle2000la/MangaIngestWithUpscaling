namespace MangaIngestWithUpscaling.Shared.Services.ImageProcessing;

/// <summary>
/// Disposable wrapper for a temporary resized CBZ file that automatically cleans up when disposed
/// </summary>
public sealed class TempResizedCbz : IDisposable
{
    private readonly IImageResizeService _imageResizeService;
    private bool _disposed;

    public string FilePath { get; }

    /// <summary>
    ///     Metadata learned for each page while the preprocessed archive was built, keyed by the
    ///     normalized relative entry name in <see cref="FilePath"/>. Null for the legacy resized-CBZ
    ///     path and for callers that did not collect metadata.
    /// </summary>
    public IReadOnlyDictionary<string, PreprocessedPageMetadata>? PageMetadata { get; }

    internal TempResizedCbz(
        string filePath,
        IImageResizeService imageResizeService,
        IReadOnlyDictionary<string, PreprocessedPageMetadata>? pageMetadata = null
    )
    {
        FilePath = filePath ?? throw new ArgumentNullException(nameof(filePath));
        _imageResizeService = imageResizeService
            ?? throw new ArgumentNullException(nameof(imageResizeService));
        PageMetadata = pageMetadata;
    }

    public void Dispose()
    {
        if (!_disposed)
        {
            _imageResizeService.CleanupTempFile(FilePath);
            _disposed = true;
            GC.SuppressFinalize(this);
        }
    }
}
