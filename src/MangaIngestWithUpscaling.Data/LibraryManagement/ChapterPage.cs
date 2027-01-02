namespace MangaIngestWithUpscaling.Data.LibraryManagement;

/// <summary>
/// Categorizes indexing or decode failures recorded on a <see cref="ChapterPage" /> so broken
/// entries are persisted once instead of failing every future integrity check.
/// </summary>
public enum ChapterPageErrorKind
{
    /// <summary>The archive entry contains 0 bytes.</summary>
    EmptyFile = 1,

    /// <summary>The image decoder could not load or decode the entry bytes.</summary>
    UnreadableImage = 2,
}

/// <summary>
/// Normalized identity and intrinsic metadata for one original page of a chapter, keyed by a
/// surrogate <see cref="Id" /> and uniquely indexed by <c>(ChapterId, PageIndex)</c>. Deleting a
/// chapter cascade-deletes its pages and any linked <see cref="ChapterPageUpscale" /> metadata.
/// </summary>
public class ChapterPage
{
    public int Id { get; set; }

    /// <summary>Owning chapter; cascade-deleted with it.</summary>
    public int ChapterId { get; set; }

    public Chapter Chapter { get; set; } = null!;

    /// <summary>Zero-based position of the page within the chapter.</summary>
    public int PageIndex { get; set; }

    /// <summary>
    /// Normalized relative archive entry name of the original page inside the original CBZ, or
    /// <c>null</c> when unknown.
    /// </summary>
    public string? EntryName { get; set; }

    /// <summary>64-bit DCT perceptual hash (pHash) of the original page, when computed.</summary>
    public ulong? PerceptualHash { get; set; }

    /// <summary>Optional hex digest (e.g. MD5/SHA-256) for exact dedup or change detection.</summary>
    public string? ContentHash { get; set; }

    /// <summary>
    /// Compact raw page-side dense descriptor: <c>[version byte][class byte][16x16 luminance]</c>
    /// (258 bytes, parsed by the web app's CoarseDescriptorCodec). Computed during indexing
    /// alongside the pHash. Null for pages indexed before dense matching existed until a library
    /// integrity scan re-indexes them; dense fast-path screening simply skips null rows.
    /// </summary>
    public byte[]? CoarseDescriptor { get; set; }

    /// <summary>Decoded width of the original page in pixels, when known.</summary>
    public int? Width { get; set; }

    /// <summary>Decoded height of the original page in pixels, when known.</summary>
    public int? Height { get; set; }

    /// <summary>Uncompressed byte size of the original page entry, when known.</summary>
    public long? FileSizeBytes { get; set; }

    /// <summary>Normalized lowercase extension or format token (e.g. <c>png</c>, <c>jpg</c>).</summary>
    public string? Format { get; set; }

    /// <summary>Whether the original page was detected as grayscale, <c>null</c> when unknown.</summary>
    public bool? IsGrayscale { get; set; }

    /// <summary>
    /// Recorded indexing/decode failure for this page, or <c>null</c> when the page is healthy.
    /// </summary>
    public ChapterPageErrorKind? ErrorKind { get; set; }

    /// <summary>
    /// Optional truncated technical error message when <see cref="ErrorKind" /> is set.
    /// </summary>
    public string? ErrorMessage { get; set; }

    /// <summary>Linked upscale metadata for this page, if the page has been upscaled.</summary>
    public ChapterPageUpscale? Upscale { get; set; }
}
