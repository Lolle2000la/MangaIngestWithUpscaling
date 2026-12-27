namespace MangaIngestWithUpscaling.Data.LibraryManagement;

/// <summary>
///     The file identity of one chapter at the moment a deletion was requested, captured in a
///     <see cref="DeletionMarker.RelativePathsJson" /> snapshot so recovery can still delete the
///     flagged files after the chapter/manga rows are gone.
/// </summary>
public sealed record DeletionMarkerChapterSnapshot(
    int ChapterId,
    string RelativePath,
    string FileName,
    bool IsUpscaled
);

/// <summary>
///     Durable marker that a manga/chapter deletion is in progress: it is committed before any file
///     deletion or row removal starts and only removed once the flagged files are verified absent
///     (or already absent) and the rows are gone. Publish flows consult active markers to discard
///     their output for an intentionally deleted chapter instead of recreating files for it.
///     <para>
///         Deliberately has no foreign keys to <see cref="Manga" /> or <see cref="Chapter" />: the
///         marker must survive the deletion of the rows it references (the manga row can be removed
///         while the files still exist), so the references are plain nullable ids and the file
///         identity lives in the JSON snapshot.
///     </para>
///     <para>
///         Single-process assumption: the marker is only a safety net coordinated through the
///         in-process library mutation gate; multiple app replicas sharing one database are not
///         covered.
///     </para>
/// </summary>
public class DeletionMarker
{
    public int Id { get; set; }

    /// <summary>Deleted manga, or null for a chapter-scoped deletion.</summary>
    public int? MangaId { get; set; }

    /// <summary>Deleted chapter, or null for a manga-scoped deletion.</summary>
    public int? ChapterId { get; set; }

    public int LibraryId { get; set; }

    /// <summary>Whether the not-upscaled (original) archive files are requested for deletion.</summary>
    public bool DeleteOriginalFiles { get; set; }

    /// <summary>Whether the upscaled archive files are requested for deletion.</summary>
    public bool DeleteUpscaledFiles { get; set; }

    /// <summary>
    ///     JSON array of <see cref="DeletionMarkerChapterSnapshot" />: every chapter the deletion
    ///     covers, with the relative path/file name/upscaled flag captured at marker time. Recovery
    ///     resolves these under the library roots even when the rows are already gone.
    /// </summary>
    public string? RelativePathsJson { get; set; }

    /// <summary>Manual UTC timestamp; deliberately not managed by the automatic timestamp hooks.</summary>
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
