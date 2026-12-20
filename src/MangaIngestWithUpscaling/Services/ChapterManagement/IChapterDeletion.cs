using MangaIngestWithUpscaling.Data.LibraryManagement;

namespace MangaIngestWithUpscaling.Services.ChapterManagement;

public interface IChapterDeletion
{
    /// <summary>
    /// Deletes a chapter from the library.
    /// </summary>
    /// <param name="chapter">The chapter to delete.</param>
    /// <param name="deleteNormal">Whether to delete the normal version of the chapter.</param>
    /// <param name="deleteUpscaled">Whether to delete the upscaled version of the chapter.</param>
    void DeleteChapter(Chapter chapter, bool deleteNormal, bool deleteUpscaled);

    /// <summary>
    /// Deletes a manga from the library, optionally deleting all chapters.
    /// </summary>
    /// <param name="manga">The manga to delete.</param>
    /// <param name="deleteNormal">Whether to delete all normal chapters.</param>
    /// <param name="deleteUpscaled">Whether to delete all upscaled chapters.</param>
    void DeleteManga(Manga manga, bool deleteNormal, bool deleteUpscaled);

    /// <summary>
    ///     Deletes a chapter through the validated library mutation session: the requested archive
    ///     files are removed through the central boundary under the library gate and the chapter row
    ///     is removed and saved while that gate is held so the mutation version is published on
    ///     disposal. A refused or failed file deletion preserves the file but the row is still
    ///     removed; the result reports each file outcome and whether the row was removed.
    /// </summary>
    Task<ChapterDeletionResult> DeleteChapterAsync(
        Chapter chapter,
        bool deleteNormal,
        bool deleteUpscaled,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    ///     Deletes only the chapter's upscaled archive through the validated library mutation
    ///     session, clears <see cref="Chapter.IsUpscaled" /> only when the boundary confirms the
    ///     deletion may proceed, and saves that graph change versioned under the same held gate.
    ///     Refuses and preserves everything (the flag stays set) when the roots cannot be proven
    ///     distinct/safe or the snapshot cannot be validated.
    /// </summary>
    Task<UpscaledFileDeletionResult> DeleteUpscaledFileAsync(
        Chapter chapter,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    ///     Deletes a manga and its chapters through one validated library mutation session, loading
    ///     <see cref="Manga.Chapters" /> when not already loaded, removing the chapter rows and the
    ///     manga row, and saving the graph change versioned while the library gate is held.
    /// </summary>
    Task<MangaDeletionResult> DeleteMangaAsync(
        Manga manga,
        bool deleteNormal,
        bool deleteUpscaled,
        CancellationToken cancellationToken = default
    );
}

public enum ChapterDeletionFileKind
{
    Normal,
    Upscaled,
}

public enum ChapterFileDeletionStatus
{
    Deleted,
    AlreadyAbsent,
    PreservedRefused,
    PreservedForRecovery,
    Failed,
}

public sealed record ChapterFileDeletionResult(
    ChapterDeletionFileKind Kind,
    string? Path,
    ChapterFileDeletionStatus Status,
    string? Reason
)
{
    public bool Deleted => Status == ChapterFileDeletionStatus.Deleted;
    public bool AlreadyAbsent => Status == ChapterFileDeletionStatus.AlreadyAbsent;
    public bool Preserved =>
        Status
            is ChapterFileDeletionStatus.PreservedRefused
                or ChapterFileDeletionStatus.PreservedForRecovery
                or ChapterFileDeletionStatus.Failed;
    public bool Refused =>
        Status
            is ChapterFileDeletionStatus.PreservedRefused
                or ChapterFileDeletionStatus.PreservedForRecovery;
    public bool Failed => Status == ChapterFileDeletionStatus.Failed;
}

public sealed record ChapterDeletionResult(
    int ChapterId,
    bool RowRemoved,
    IReadOnlyList<ChapterFileDeletionResult> Files,
    string? Error = null
)
{
    public bool Succeeded =>
        RowRemoved
        && Error is null
        && Files.All(file =>
            file.Status
                is ChapterFileDeletionStatus.Deleted
                    or ChapterFileDeletionStatus.AlreadyAbsent
        );
}

public sealed record UpscaledFileDeletionResult(
    int ChapterId,
    string? Path,
    ChapterFileDeletionStatus Status,
    bool IsUpscaledCleared,
    string? Reason
)
{
    public bool Succeeded =>
        Status is ChapterFileDeletionStatus.Deleted or ChapterFileDeletionStatus.AlreadyAbsent;
    public bool Preserved =>
        Status
            is ChapterFileDeletionStatus.PreservedRefused
                or ChapterFileDeletionStatus.PreservedForRecovery
                or ChapterFileDeletionStatus.Failed;
    public bool Refused =>
        Status
            is ChapterFileDeletionStatus.PreservedRefused
                or ChapterFileDeletionStatus.PreservedForRecovery;
    public bool Failed => Status == ChapterFileDeletionStatus.Failed;
}

public sealed record MangaDeletionResult(
    int MangaId,
    bool RowRemoved,
    IReadOnlyList<ChapterDeletionResult> Chapters,
    string? Error = null
);
