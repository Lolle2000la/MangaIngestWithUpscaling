using MangaIngestWithUpscaling.Data.LibraryManagement;

namespace MangaIngestWithUpscaling.Services.ChapterManagement;

public interface IChapterDeletion
{
    /// <summary>
    ///     Deletes a chapter through the validated library mutation session: the requested archive
    ///     files are removed through the central boundary under the library gate and the chapter row
    ///     is removed and saved while that gate is held so the mutation version is published on
    ///     disposal. A refused or failed file deletion preserves the file but the row is still
    ///     removed; the result reports each file outcome and whether the row was removed.
    ///     <para>
    ///         Inline chapter deletion uses an in-process deletion marker scope
    ///         (<see cref="IDeletionMarkerManager.BeginChapterDeletion" />) for the duration of the
    ///         operation, so the publish/rename/merge guards block while it runs; chapters remain
    ///         inline (not task-queued). The scope is disposed only when the deletion verified
    ///         complete (the row removed and every requested file confirmed deleted or already
    ///         absent); a refused/failed file deletion or a failed row removal retains the marker,
    ///         so the guards stay blocked. Residual limitation: an inline chapter deletion has no
    ///         durable marker — an incomplete or interrupted attempt keeps the process-local
    ///         marker only until the process restarts (the marker dies with the process); recovery
    ///         relies on the orphan scan/user retry, and the publish guards are not blocked after
    ///         restart.
    ///     </para>
    ///     <para>
    ///         Single-process assumption: the deletion markers and the library mutation gate live
    ///         in this process only and are not coordinated across multiple app replicas.
    ///     </para>
    ///     <para>
    ///         The chapter is reloaded by <see cref="Chapter.Id" /> in a short-lived context owned by
    ///         this call (never the caller's context or tracked graph), and the fresh row's
    ///         <see cref="Chapter.IsUpscaled" />, <see cref="Chapter.RelativePath" />,
    ///         <see cref="Chapter.FileName" /> and library roots decide the file operations. When
    ///         the row is already absent at that load, no file is deleted: every requested file kind
    ///         is reported as <see cref="ChapterFileDeletionStatus.PreservedRefused" /> with a clear
    ///         reason, the result reports <see cref="ChapterDeletionResult.RowRemoved" /> true and
    ///         no error (so callers remove the stale UI row), and
    ///         <see cref="ChapterDeletionResult.Succeeded" /> is false when files were requested or
    ///         true for a no-file-request deletion (an idempotent success). A row removed concurrently
    ///         before the save commits is verified absent and treated as an idempotent removal.
    ///     </para>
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
    ///     distinct/safe or the snapshot cannot be validated. A chapter that is already not marked
    ///     upscaled is a successful no-op: <see cref="UpscaledFileDeletionResult.Succeeded" /> and
    ///     <see cref="UpscaledFileDeletionResult.IsUpscaledCleared" /> are both true and no flag or
    ///     version is changed. The chapter row itself is never removed: it remains upscaled-eligible
    ///     later.
    ///     <para>
    ///         Before any file deletion or gate acquisition the chapter's queued chapter-scoped
    ///         tasks are coordinated (cancelled) like <see cref="DeleteChapterAsync" />, so a
    ///         queued upscale cannot race the deletion. The library mutation gate is then acquired
    ///         for the chapter's library, and the chapter is reloaded by <see cref="Chapter.Id" />
    ///         in a short-lived context owned by this call (never the caller's context or tracked
    ///         graph) under that held gate: the fresh row's <see cref="Chapter.IsUpscaled" />,
    ///         path and library decide the operation, so a concurrent rename/merge cannot move the
    ///         files out from under the flow. When the row is already absent at that load the call
    ///         fails closed: no file is deleted, the result is
    ///         <see cref="ChapterFileDeletionStatus.PreservedRefused" /> with
    ///         <see cref="UpscaledFileDeletionResult.IsUpscaledCleared" /> false, and no flag or
    ///         version is touched. If the row is removed concurrently while the flag is being
    ///         cleared, the row is verified absent and the clear is treated as complete (the
    ///         chapter is no longer marked upscaled) while the reported file outcome stays the one
    ///         actually observed.
    ///     </para>
    ///     <para>
    ///         While the deletion runs, an in-process chapter deletion marker scope
    ///         (<see cref="IDeletionMarkerManager.BeginChapterDeletion" />) makes the publish/rename/
    ///         merge guards see the deletion. Unlike <see cref="DeleteChapterAsync" />, the scope
    ///         is transient and always disposed when the call finishes — success, refusal or
    ///         failure alike — because the chapter row is kept and stays upscaled-eligible, so an
    ///         incomplete attempt must not keep the guards blocked. Single-process assumption: the
    ///         deletion markers and the library mutation gate live in this process only and are not
    ///         coordinated across multiple app replicas.
    ///     </para>
    /// </summary>
    Task<UpscaledFileDeletionResult> DeleteUpscaledFileAsync(
        Chapter chapter,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    ///     Deletes a manga and its chapters through one validated library mutation session, removing
    ///     the chapter rows and the manga row, and saving the graph change versioned while the
    ///     library gate is held.
    ///     <para>
    ///         Manga deletion is queued as a <c>DeleteMangaTask</c>: the active task row is the
    ///         source of truth for the in-memory deletion marker (the task's presence and state
    ///         derive the marker), and the task payload carries a
    ///         <see cref="MangaDeletionRecoverySnapshot" /> used to finish file deletion when the
    ///         manga/chapter rows are already gone. Single-process assumption: the deletion
    ///         markers and the library mutation gate live in this process only and are not
    ///         coordinated across multiple app replicas.
    ///     </para>
    ///     <para>
    ///         The manga, its library and its chapters are reloaded by <see cref="Manga.Id" /> in a
    ///         short-lived context owned by this call (never the caller's context or tracked graph);
    ///         the fresh rows decide which files may be deleted. Requested chapter ids that are no
    ///         longer present in the fresh graph are verified per row: a row that is absent is
    ///         reported <see cref="ChapterDeletionResult.RowRemoved" /> true and any requested file
    ///         deletion for it is reported <see cref="ChapterFileDeletionStatus.PreservedRefused" />
    ///         (no unowned file is deleted), while a row that still exists is reported not removed
    ///         with an error. When the manga row itself is already absent, no file is deleted, the
    ///         result reports the row removed with no error, and the requested file deletions are
    ///         reported as preserved/refused per known chapter (or as a manga-level error when no
    ///         chapter rows are known). A row removed concurrently before the save commits is
    ///         verified absent and treated as an idempotent removal.
    ///     </para>
    /// </summary>
    Task<MangaDeletionResult> DeleteMangaAsync(
        Manga manga,
        bool deleteNormal,
        bool deleteUpscaled,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    ///     Deletes a manga and its chapters like <see cref="DeleteMangaAsync(Manga, bool, bool, CancellationToken)" />,
    ///     with an optional deletion recovery snapshot for the absent-row path.
    ///     <para>
    ///         <paramref name="recoverySnapshot" /> is only consulted when the manga row is already
    ///         absent (a crash or a failed attempt after row removal): it supplies the library id
    ///         and the chapter file identities so the flagged files can still be deleted under the
    ///         snapshot library's roots (same safety policy as live deletion) and any surviving
    ///         chapter rows of the manga are removed. Without a snapshot, the existing absent-row
    ///         preserve-the-files behaviour stands unchanged.
    ///     </para>
    ///     <para>
    ///         The row-removal and file-preserve semantics are otherwise unchanged: the result
    ///         reports the requested file outcomes per chapter, and the rows are removed even when
    ///         a file is refused or fails.
    ///     </para>
    /// </summary>
    Task<MangaDeletionResult> DeleteMangaAsync(
        Manga manga,
        bool deleteNormal,
        bool deleteUpscaled,
        MangaDeletionRecoverySnapshot? recoverySnapshot,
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

/// <summary>
///     Outcome of deleting only a chapter's upscaled archive. <see cref="IsUpscaledCleared" /> is
///     true whenever the chapter is known not to be marked upscaled after the call: a successful
///     deletion or flag clear, and also a no-op on a chapter that was already not marked upscaled.
///     It is false when the file was preserved, refused or failed and the flag therefore stayed set.
/// </summary>
public sealed record UpscaledFileDeletionResult(
    int ChapterId,
    string? Path,
    ChapterFileDeletionStatus Status,
    bool IsUpscaledCleared,
    string? Reason
)
{
    public bool Succeeded =>
        Status is ChapterFileDeletionStatus.Deleted or ChapterFileDeletionStatus.AlreadyAbsent
        && IsUpscaledCleared;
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
)
{
    public bool Succeeded =>
        RowRemoved && Error is null && Chapters.All(chapter => chapter.Succeeded);
}
