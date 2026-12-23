using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Shared.Helpers;

namespace MangaIngestWithUpscaling.Services.MetadataHandling;

/// <summary>
/// Interface for changing metadata of a manga series.
/// </summary>
public interface IMangaMetadataChanger
{
    /// <summary>
    /// Checks whether another manga already uses <paramref name="newTitle"/> and, when one does,
    /// asks the user whether to merge into it. Returns <c>null</c> when the rename can proceed,
    /// otherwise <see cref="RenameResult.Merged"/> (a merge task was queued) or
    /// <see cref="RenameResult.Cancelled"/>.
    /// </summary>
    /// <remarks>
    /// This awaits an interactive confirmation dialog, so callers holding the circuit-scoped
    /// <c>CircuitDbContextGate</c> must run this check before acquiring that gate. The state is
    /// revalidated by <see cref="ChangeMangaTitle"/> when the rename is applied.
    /// </remarks>
    Task<RenameResult?> ResolveTitleCollisionAsync(
        int mangaId,
        string newTitle,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Changes the primary title of a manga series.
    /// This also moves all the files into new directories and changes the metadata in the chapter files accordingly.
    /// Call <see cref="ResolveTitleCollisionAsync"/> outside any circuit-wide DbContext gate first;
    /// this method revalidates that the title is still free and returns
    /// <see cref="RenameResult.Cancelled"/> without prompting or modifying data if another manga
    /// claimed it in the meantime.
    /// </summary>
    /// <param name="manga">The manga of which to change the title.</param>
    /// <param name="newTitle">The new title to change the manga title to.</param>
    /// <param name="addOldToAlternative">
    /// If <c>true</c>, this will add the old title to the list of other titles.
    /// This is useful to recognize ingested chapters of the same series with different titles (i.e english and japanese).
    /// </param>
    /// <param name="cancellationToken">The token to cancel the operation.</param>
    /// <param name="progress">
    /// Optional progress reporter used to surface per-chapter rename progress to the UI.
    /// </param>
    /// <exception cref="TitleAlreadyUsedException">Indicates that the title has already been used.</exception>
    /// <returns></returns>
    Task<RenameResult> ChangeMangaTitle(
        Manga manga,
        string newTitle,
        bool addOldToAlternative = true,
        CancellationToken cancellationToken = default,
        IProgress<MangaRenameProgress>? progress = null
    );

    /// <summary>
    /// Updates the title of a upscaled chapter file and moves it to the correct directory.
    /// </summary>
    /// <param name="chapter"></param>
    /// <param name="newTitle"></param>
    /// <param name="origChapterPath"></param>
    /// <param name="protectedOriginals">
    /// Optional caller-validated original-archive index to reuse instead of reloading the library's
    /// index. It is re-validated under the library mutation gate held for the move, so a stale or
    /// incomplete snapshot fails closed to a fresh load; reuse never weakens the safety checks.
    /// </param>
    /// <param name="heldLibraryBatch">
    /// Optional caller-held library mutation batch covering every involved library root. When
    /// supplied the relocation shares that batch instead of acquiring its own: a mutation marks
    /// and the caller publishes its single version bump (and settles any operation workspace)
    /// after the call returns. <paramref name="protectedOriginals" /> is validated under the held
    /// batch and reused when current; anything stale still falls back to a fresh load.
    /// </param>
    /// <remarks>
    /// This is mainly used outside of <see cref="MangaMetadataChanger"/> to ensure that the Metadata changes are applied to the currently upscaled chapters as well.
    /// If the upscaling takes too long, then the metadata might be stale and not reflect the current state of the manga series.
    /// </remarks>
    Task ApplyMangaTitleToUpscaledAsync(
        Chapter chapter,
        string newTitle,
        string origChapterPath,
        OriginalArchiveIndex? protectedOriginals = null,
        LibraryMutationBatch? heldLibraryBatch = null
    );

    /// <summary>
    /// Changes the title of a chapter in the ComicInfo.xml metadata file.
    /// </summary>
    /// <param name="chapter">The chapter whose metadata to change.</param>
    /// <param name="newTitle">The new title to apply.</param>
    /// <param name="cancellationToken">The token to cancel the operation.</param>
    Task ChangeChapterTitle(
        Chapter chapter,
        string newTitle,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Renames a chapter's archive file inside its library through the library mutation gate,
    /// validating containment, aliasing and protected-original identity, moving the original via
    /// the boundary, reconciling the upscaled archive when present, rolling the original back via
    /// the boundary if the upscaled move fails, cleaning empty source directories safely, and only
    /// then persisting the new relative path and file name versioned under the held gate.
    /// </summary>
    Task<ChapterRenameResult> RenameChapterFileAsync(
        Chapter chapter,
        string newFileName,
        CancellationToken cancellationToken = default
    );
}

public enum ChapterRenameStatus
{
    Succeeded,
    InvalidFileName,
    MissingLibrary,
    DetachedEntity,
    UpscaledPathNotConfigured,
    Refused,
    OriginalMoveFailed,
    UpscaledMoveFailed,
    Failed,
}

public sealed record ChapterRenameResult(
    ChapterRenameStatus Status,
    string? Reason = null,
    bool OriginalMoved = false,
    bool UpscaledMoved = false,
    bool RolledBack = false,
    bool RollbackFailed = false,
    bool UpscaledRolledBack = false,
    bool UpscaledRollbackFailed = false,
    bool RowUpdated = false,
    string? OriginalPath = null,
    string? TargetPath = null,
    string? UpscaledOriginalPath = null,
    string? UpscaledTargetPath = null
)
{
    public bool Succeeded => Status == ChapterRenameStatus.Succeeded;
}

public enum RenameResult
{
    Ok,
    Merged,
    Cancelled,
}

/// <summary>
/// Phase of a manga title rename.
/// </summary>
public enum RenamePhase
{
    Preparing,
    WaitingForGate,
    Checking,
    Moving,
    Completed,
}

/// <summary>
/// Progress payload reported while a manga title rename is running.
/// </summary>
/// <param name="Total">Total number of chapters being processed, if known.</param>
/// <param name="Current">Number of chapters processed so far.</param>
/// <param name="Phase">Current phase.</param>
/// <param name="StatusMessage">Optional detail, such as the current chapter file name.</param>
public sealed record MangaRenameProgress(
    int? Total,
    int? Current,
    RenamePhase Phase,
    string? StatusMessage
);
