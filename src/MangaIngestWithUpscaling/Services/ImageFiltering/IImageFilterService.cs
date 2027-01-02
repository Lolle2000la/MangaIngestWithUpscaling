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

    /// <summary>
    /// Entry names matched by a filter during the scan. This is the matched-name list; it can
    /// contain a name that was not actually removed when a rewrite failed partway, so callers that
    /// need to map deletions back to database rows must use <see cref="RemovedImageNames" />.
    /// </summary>
    public List<string> FilteredImageNames { get; set; } = [];

    /// <summary>
    /// Entry names actually removed from the original archive by the rewrite (a subset of
    /// <see cref="FilteredImageNames" />, in rewrite order, with one entry per removed archive
    /// entry). Empty when nothing was removed or the rewrite failed before removal. Deletion of
    /// <c>ChapterPages</c> rows must follow this list, never the matched-name list alone.
    /// </summary>
    public List<string> RemovedImageNames { get; set; } = [];

    public List<string> ErrorMessages { get; set; } = [];

    /// <summary>
    /// Subset of <see cref="ErrorMessages" /> caused by per-entry decode failures during filter
    /// scanning (as opposed to archive-open or removal failures). When all errors are decode-only,
    /// entries in <see cref="RemovedImageNames" /> were still removed cleanly from disk.
    /// </summary>
    public List<string> DecodeErrorMessages { get; set; } = [];

    /// <summary>
    /// Number of images matched by each <see cref="FilteredImage" /> during this call, keyed by
    /// reference identity (the filter instances passed to the service). The service never mutates
    /// the shared filter entities; the caller is responsible for persisting these occurrence-count
    /// increments on the owning tracked entities.
    /// </summary>
    public Dictionary<FilteredImage, int> FilterMatchCounts { get; } =
        new(ReferenceEqualityComparer.Instance);
}

/// <summary>
/// How a destructive image-filter rewrite is proven to target the archives it is allowed to
/// rewrite. Every public destructive call must supply a scope in one of these modes.
/// </summary>
public enum ImageFilterMutationScopeMode
{
    /// <summary>
    /// The rewritten archive paths lie strictly under the scope's role-correct library roots, so
    /// the rewrite runs under the library mutation gate (owned or held) with a validated versioned
    /// original archive index.
    /// </summary>
    Library,

    /// <summary>
    /// The rewritten archive paths are ingest scratch strictly outside every normalized configured
    /// library root. No library gate, index or mutation version is taken because no library archive
    /// is mutated.
    /// </summary>
    ScratchOutsideLibraryRoots,
}

/// <summary>
/// Library mutation context for a destructive image-filter rewrite of a chapter's original or
/// upscaled archive. Supplying this scope routes a <see cref="ImageFilterMutationScopeMode.Library" />
/// rewrite through the library mutation gate, validates the original archive index under that gate
/// and requires every rewritten path to lie strictly under the scope's role-correct library roots
/// before any archive is written. <see cref="ImageFilterMutationScopeMode.ScratchOutsideLibraryRoots" />
/// requires the configured library roots and proves every rewritten path lies strictly outside all
/// of them.
/// </summary>
public sealed class ImageFilterLibraryMutationScope
{
    /// <summary>
    /// The library mutation mode that governs the destructive rewrite.
    /// </summary>
    public ImageFilterMutationScopeMode Mode { get; init; } = ImageFilterMutationScopeMode.Library;

    /// <summary>
    /// Configured library roots owned by the mutation (original and upscaled roots). In
    /// <see cref="ImageFilterMutationScopeMode.Library" /> mode the mutation gate, held batch and
    /// versioned index must cover every configured root; in
    /// <see cref="ImageFilterMutationScopeMode.ScratchOutsideLibraryRoots" /> mode every rewritten
    /// path must be proven strictly outside every normalized root.
    /// </summary>
    public IReadOnlyCollection<string?> LibraryRoots { get; init; } = [];

    /// <summary>
    /// Library root(s) the rewritten original archive must lie strictly under in
    /// <see cref="ImageFilterMutationScopeMode.Library" /> mode (the library's not-upscaled root).
    /// Empty or mismatched roots fail closed without a write.
    /// </summary>
    public IReadOnlyCollection<string?> OriginalLibraryRoots { get; init; } = [];

    /// <summary>
    /// Library root(s) the rewritten upscaled archive must lie strictly under in
    /// <see cref="ImageFilterMutationScopeMode.Library" /> mode (the library's upscaled root) when
    /// an upscaled archive path is supplied. Empty or mismatched roots fail closed without a write.
    /// </summary>
    public IReadOnlyCollection<string?> UpscaledLibraryRoots { get; init; } = [];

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
    /// Operation-scoped workspace that can reuse a settled, validated original archive snapshot
    /// across consecutive chapter rewrites of one batch. Only consulted when this scope acquires
    /// its own mutation session (no <see cref="HeldLibraryMutationBatch" />). Internal: supplied
    /// by in-assembly batch tasks and tests, never by external callers.
    /// </summary>
    internal LibraryIndexWorkspace? OriginalsWorkspace { get; init; }

    /// <summary>Workspace slot key the operation stores its library snapshot under.</summary>
    internal string? OriginalsWorkspaceSlot { get; init; }

    /// <summary>
    /// Library roots the workspace snapshot must validate against (the library's configured
    /// roots, matching what the fresh loader captures).
    /// </summary>
    internal LibraryRootSet? OriginalsWorkspaceRoots { get; init; }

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
    /// Applies the specified image filters to both original and upscaled CBZ chapter files while
    /// either holding the library mutation gate (or sharing a held library mutation batch) and
    /// validating the original archive index and path containment under that gate, or proving the
    /// targets are ingest scratch strictly outside every configured library root. There is no
    /// un-scoped destructive overload.
    /// Per-filter match counts are returned on <see cref="ImageFilterResult.FilterMatchCounts" />
    /// for the caller to persist; this service does not mutate the shared <see cref="FilteredImage" />
    /// entities.
    /// </summary>
    /// <param name="originalCbzPath">Path to the original CBZ file</param>
    /// <param name="upscaledCbzPath">Path to the upscaled CBZ file (optional)</param>
    /// <param name="filters">List of filtered images to apply</param>
    /// <param name="libraryMutationScope">Library mutation context for the rewrite</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>
    /// Result containing filtered image names/counts and per-filter match counts to persist.
    /// </returns>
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
    /// Creates a filtered image entry from an image within a CBZ file.
    /// <para>
    /// When <paramref name="cbzPath" /> lies under the library's upscaled library root, the
    /// same relative archive path under the library's not-upscaled root is tried first and, when
    /// that original CBZ and its counterpart page exist, the filter is built from the ORIGINAL page
    /// (its bytes, entry name and extension MIME type). The upscaler re-encodes pages and shifts
    /// the perceptual hash, so sourcing the filter from the original page keeps exact
    /// <see cref="FilteredImage.ContentHash" /> matching working. The counterpart page is the same
    /// entry name, or the same filename stem ignoring the extension. If anything fails the supplied
    /// archive page is used unchanged. Loose/uploaded upscaled files have no original archive
    /// counterpart and are never resolved.
    /// </para>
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
    /// Creates a filtered image entry from raw image bytes.
    /// <see cref="FilteredImage.PerceptualHashProvenance" /> is set to
    /// <see cref="MangaIngestWithUpscaling.Data.LibraryManagement.PerceptualHashProvenance.Original" />
    /// because the hash is computed from the real image bytes. A non-empty
    /// <paramref name="mimeType" /> that is not a plausible <c>image/...</c> MIME type (for example
    /// note-like text) is discarded and inferred from <paramref name="fileName" /> instead.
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
    /// Computes the page-side indexing fingerprint from a single decode: the 64-bit perceptual hash
    /// plus the raw 258-byte coarse dense descriptor (<see cref="CoarseDescriptorCodec" />). Indexing
    /// uses this instead of separate pHash and descriptor decodes.
    /// </summary>
    /// <param name="imageBytes">Image bytes</param>
    /// <returns>Perceptual hash and coarse descriptor of the page.</returns>
    PageFingerprint CalculatePageFingerprint(byte[] imageBytes);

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
