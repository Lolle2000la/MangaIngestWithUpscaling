using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Shared.Helpers;

namespace MangaIngestWithUpscaling.Services.ImageFiltering;

/// <summary>
/// Result of applying image filters to a chapter
/// </summary>
public class ImageFilterResult
{
    public int FilteredCount { get; set; }
    public List<string> FilteredImageNames { get; set; } = [];
    public List<string> ErrorMessages { get; set; } = [];
}

/// <summary>
/// Library mutation context for a destructive image-filter rewrite of a chapter's original or
/// upscaled archive. Supplying this scope routes the rewrite through the library mutation gate
/// and validates the original archive index under that gate before any archive is written.
/// </summary>
public sealed class ImageFilterLibraryMutationScope
{
    /// <summary>Configured library roots owned by the mutation (original and upscaled roots).</summary>
    public IReadOnlyCollection<string?> LibraryRoots { get; init; } = [];

    /// <summary>
    /// Fresh complete versioned original archive loader, invoked under the held library gate when
    /// this scope acquires its own mutation session.
    /// </summary>
    public FreshOriginalArchiveIndexLoader? FreshOriginalsLoader { get; init; }

    /// <summary>
    /// Versioned original archive index. When <see cref="HeldLibraryMutationBatch" /> is supplied
    /// this is the snapshot validated under that held batch; otherwise it is an optional snapshot
    /// validated under a freshly acquired session.
    /// </summary>
    public OriginalArchiveIndex? Originals { get; init; }

    /// <summary>
    /// Already-held library mutation batch. The caller owns marking/publication; the filter
    /// rewrite shares the batch without re-acquiring or publishing it.
    /// </summary>
    public LibraryMutationBatch? HeldLibraryMutationBatch { get; init; }

    /// <summary>
    /// Owner chapter id of the original archive being rewritten. Required (positive) when
    /// <see cref="OriginalIsNewlyPlaced" /> is false; the original path is then evaluated as the
    /// chapter's own original and the upscaled path as distinct from every recorded original
    /// archive. May be 0 for a newly placed archive whose chapter row is not persisted yet.
    /// </summary>
    public int OwnerChapterId { get; init; }

    /// <summary>
    /// True when the original path is a newly placed or ingest archive that is not yet recorded in
    /// the original archive index (for example original placement before the chapter row exists).
    /// The original path is then evaluated as distinct from every recorded original archive instead
    /// of requiring a matching owned-original entry, and mutating it keeps the held session's
    /// snapshot of recorded originals valid for the rest of that session.
    /// </summary>
    public bool OriginalIsNewlyPlaced { get; init; }
}

/// <summary>
/// Service for applying image filters to CBZ chapters
/// </summary>
public interface IImageFilterService
{
    /// <summary>
    /// Applies the specified image filters to a CBZ chapter file
    /// </summary>
    /// <param name="cbzPath">Path to the CBZ file</param>
    /// <param name="filters">List of filtered images to apply</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Result containing information about filtered images</returns>
    Task<ImageFilterResult> ApplyFiltersToChapterAsync(
        string cbzPath,
        IEnumerable<FilteredImage> filters,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Applies the specified image filters to both original and upscaled CBZ chapter files.
    /// The filtering logic runs on the original file, and matching images are removed from both files.
    /// </summary>
    /// <param name="originalCbzPath">Path to the original CBZ file</param>
    /// <param name="upscaledCbzPath">Path to the upscaled CBZ file (optional)</param>
    /// <param name="filters">List of filtered images to apply</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Result containing information about filtered images</returns>
    Task<ImageFilterResult> ApplyFiltersToChapterAsync(
        string originalCbzPath,
        string? upscaledCbzPath,
        IEnumerable<FilteredImage> filters,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Applies the specified image filters to both original and upscaled CBZ chapter files while
    /// holding the library mutation gate (or sharing a held library mutation batch) and validating
    /// the original archive index under that gate before any destructive rewrite.
    /// </summary>
    /// <param name="originalCbzPath">Path to the original CBZ file</param>
    /// <param name="upscaledCbzPath">Path to the upscaled CBZ file (optional)</param>
    /// <param name="filters">List of filtered images to apply</param>
    /// <param name="libraryMutationScope">Library mutation context for the rewrite</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Result containing information about filtered images</returns>
    Task<ImageFilterResult> ApplyFiltersToChapterAsync(
        string originalCbzPath,
        string? upscaledCbzPath,
        IEnumerable<FilteredImage> filters,
        ImageFilterLibraryMutationScope libraryMutationScope,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Creates a filtered image entry from an image file, including thumbnail generation
    /// </summary>
    /// <param name="imagePath">Path to the image file</param>
    /// <param name="library">Library to associate the filter with</param>
    /// <param name="description">Optional description</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The created FilteredImage entity</returns>
    Task<FilteredImage> CreateFilteredImageFromFileAsync(
        string imagePath,
        Library library,
        string? description = null,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Creates a filtered image entry from an image within a CBZ file
    /// </summary>
    /// <param name="cbzPath">Path to the CBZ file</param>
    /// <param name="imageEntryName">Name of the image entry within the CBZ</param>
    /// <param name="library">Library to associate the filter with</param>
    /// <param name="description">Optional description</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The created FilteredImage entity</returns>
    Task<FilteredImage> CreateFilteredImageFromCbzAsync(
        string cbzPath,
        string imageEntryName,
        Library library,
        string? description = null,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Creates a filtered image entry from raw image bytes
    /// </summary>
    /// <param name="imageBytes">Raw image bytes</param>
    /// <param name="fileName">Original filename</param>
    /// <param name="library">Library to associate the filter with</param>
    /// <param name="mimeType">MIME type of the image</param>
    /// <param name="description">Optional description</param>
    /// <returns>The created FilteredImage entity</returns>
    Task<FilteredImage> CreateFilteredImageFromBytesAsync(
        byte[] imageBytes,
        string fileName,
        Library library,
        string? mimeType = null,
        string? description = null
    );

    /// <summary>
    /// Generates a thumbnail for display purposes
    /// </summary>
    /// <param name="imageBytes">Original image bytes</param>
    /// <param name="maxSize">Maximum thumbnail dimension</param>
    /// <returns>Base64 encoded thumbnail</returns>
    Task<string> GenerateThumbnailBase64Async(byte[] imageBytes, int maxSize = 150);

    /// <summary>
    /// Calculates MD5 hash of image content for duplicate detection
    /// </summary>
    /// <param name="imageBytes">Image bytes</param>
    /// <returns>MD5 hash string</returns>
    string CalculateContentHash(byte[] imageBytes);

    /// <summary>
    /// Calculates perceptual hash for finding visually similar images
    /// </summary>
    /// <param name="imageBytes">Image bytes</param>
    /// <returns>Perceptual hash as ulong value</returns>
    ulong CalculatePerceptualHash(byte[] imageBytes);

    /// <summary>
    /// Calculates similarity percentage between two perceptual hashes
    /// </summary>
    /// <param name="hash1">First hash</param>
    /// <param name="hash2">Second hash</param>
    /// <returns>Similarity percentage (0-100)</returns>
    double CalculateImageSimilarity(ulong hash1, ulong hash2);

    /// <summary>
    /// Calculates Hamming distance between two perceptual hashes (legacy method)
    /// </summary>
    /// <param name="hash1">First hash</param>
    /// <param name="hash2">Second hash</param>
    /// <returns>Approximate Hamming distance</returns>
    int CalculateHammingDistance(ulong hash1, ulong hash2);
}
