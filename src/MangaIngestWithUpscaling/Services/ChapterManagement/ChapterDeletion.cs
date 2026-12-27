using System.Text.Json;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace MangaIngestWithUpscaling.Services.ChapterManagement;

[RegisterScoped]
public class ChapterDeletion(
    IDbContextFactory<ApplicationDbContext> dbContextFactory,
    ChapterTaskCoordinator chapterTaskCoordinator,
    ILogger<ChapterDeletion> logger
) : IChapterDeletion
{
    private const string AbsentRowFileReason =
        "the chapter row no longer exists; the archive was preserved because it cannot be attributed to a live chapter row";

    private const string AbsentMangaFileReason =
        "the manga and chapter rows no longer exist; the archive was preserved because it cannot be attributed to a live chapter row";

    private static readonly JsonSerializerOptions MarkerJsonOptions = new()
    {
        WriteIndented = false,
    };

    /// <inheritdoc />
    public Task<ChapterDeletionResult> DeleteChapterAsync(
        Chapter chapter,
        bool deleteNormal,
        bool deleteUpscaled,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(chapter);
        int chapterId = chapter.Id;
        cancellationToken.ThrowIfCancellationRequested();

        // Legacy callers (synchronous UI handlers) can block a renderer dispatcher thread waiting
        // for the result, so the operation runs on the thread pool and no EF continuation can be
        // posted back to that blocked synchronization context. The operation owns a fresh
        // short-lived context created and disposed inside it, so no circuit-scoped context is
        // ever touched from another thread.
        return Task.Run(
            () =>
                DeleteChapterCoreAsync(chapterId, deleteNormal, deleteUpscaled, cancellationToken),
            cancellationToken
        );
    }

    /// <inheritdoc />
    public Task<UpscaledFileDeletionResult> DeleteUpscaledFileAsync(
        Chapter chapter,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(chapter);
        int chapterId = chapter.Id;
        cancellationToken.ThrowIfCancellationRequested();

        // See DeleteChapterAsync: off-dispatcher dispatch wraps only a self-contained operation
        // using its own short-lived context.
        return Task.Run(
            () => DeleteUpscaledFileCoreAsync(chapterId, cancellationToken),
            cancellationToken
        );
    }

    /// <inheritdoc />
    public Task<MangaDeletionResult> DeleteMangaAsync(
        Manga manga,
        bool deleteNormal,
        bool deleteUpscaled,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(manga);
        int mangaId = manga.Id;
        // Only the requested chapter ids are read from the caller's graph (on the caller's
        // thread); every row decision is made against rows freshly loaded by id in the dedicated
        // context below.
        int[] requestedChapterIds = manga
            .Chapters?.Where(c => c.Id != 0)
            .Select(c => c.Id)
            .Distinct()
            .ToArray()
            ?? [];
        cancellationToken.ThrowIfCancellationRequested();

        // See DeleteChapterAsync: off-dispatcher dispatch wraps only a self-contained operation
        // using its own short-lived context.
        return Task.Run(
            () =>
                DeleteMangaCoreAsync(
                    mangaId,
                    requestedChapterIds,
                    deleteNormal,
                    deleteUpscaled,
                    cancellationToken
                ),
            cancellationToken
        );
    }

    private async Task<ChapterDeletionResult> DeleteChapterCoreAsync(
        int chapterId,
        bool deleteNormal,
        bool deleteUpscaled,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        await using ApplicationDbContext db = await dbContextFactory
            .CreateDbContextAsync(cancellationToken)
            .ConfigureAwait(false);

        // The pre-load only identifies the chapter and whether a library mutation session is
        // needed; every row decision (marker snapshot, file paths, roots) is made against the
        // fresh load under the gate below, so a concurrent rename/merge cannot move the files
        // out from under this flow between the pre-load and the gate acquisition.
        Chapter? preloadedChapter = await db
            .Chapters.AsNoTracking()
            .Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .FirstOrDefaultAsync(c => c.Id == chapterId, cancellationToken)
            .ConfigureAwait(false);
        if (preloadedChapter is null)
        {
            return await ResolveAbsentChapterAsync(
                    db,
                    chapterId,
                    deleteNormal,
                    deleteUpscaled,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        Library? preloadedLibrary = preloadedChapter.Manga?.Library;

        // Coordinate chapter-scoped tasks before any file deletion or gate acquisition.
        await chapterTaskCoordinator
            .CancelChapterTasksAsync([chapterId], cancellationToken)
            .ConfigureAwait(false);

        // Acquire the library gate FIRST when file deletion is needed, so the fresh row reload,
        // the marker snapshot and the file paths are all decided under the held gate. A publish
        // (which needs the same gate) therefore cannot slip between the guard and the deletion.
        LibraryMutationSession? session = null;
        if (
            preloadedLibrary is not null
            && (deleteNormal || (deleteUpscaled && preloadedChapter.IsUpscaled))
        )
        {
            session = await AcquireDeletionSessionAsync(db, preloadedLibrary, cancellationToken)
                .ConfigureAwait(false);
        }

        var files = new List<ChapterFileDeletionResult>();
        bool rowRemoved = false;
        string? error = null;

        try
        {
            // Fresh reload under the (possibly held) gate. Even without a session the row is
            // reloaded fresh so the marker snapshot and paths reflect the committed state.
            Chapter? chapter = await db
                .Chapters.AsNoTracking()
                .Include(c => c.Manga)
                    .ThenInclude(m => m.Library)
                .FirstOrDefaultAsync(c => c.Id == chapterId, cancellationToken)
                .ConfigureAwait(false);
            if (chapter is null)
            {
                // The row vanished between the pre-load and the gate. Recovery re-acquires the
                // gate (RecoverMarkerFilesAsync), so the session is disposed before the
                // absent-row/recovery logic runs to avoid deadlocking against the held gate.
                if (session is not null)
                {
                    await session.DisposeAsync().ConfigureAwait(false);
                    session = null;
                }

                return await ResolveAbsentChapterAsync(
                        db,
                        chapterId,
                        deleteNormal,
                        deleteUpscaled,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }

            Library? library = chapter.Manga?.Library;
            bool deleteNormalRequested = deleteNormal && library is not null;
            bool deleteUpscaledRequested =
                deleteUpscaled && chapter.IsUpscaled && library is not null;
            string?[] roots = library is null
                ? []
                : LibraryMutationValidation.ConfiguredRoots(library);
            ArchiveDecision? upscaledRootDecision = null;
            if (deleteUpscaledRequested)
            {
                upscaledRootDecision = await EvaluateRootAliasPolicyAsync(
                        library!,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }

            // Commit the durable deletion marker from the fresh snapshot while the gate is held,
            // before any file deletion or row removal. The marker (and the publish guard that
            // reads it) is what keeps a concurrent publish from recreating files for a chapter
            // being deleted. Even a no-file deletion writes the marker while the row is removed,
            // so publish stays blocked until the row is verified gone.
            DeletionMarker? marker = null;
            if (library is not null)
            {
                marker = await UpsertDeletionMarkerAsync(
                        db,
                        library.Id,
                        chapter.Manga?.Id ?? chapter.MangaId,
                        chapterId,
                        deleteNormal,
                        deleteUpscaled,
                        [
                            new DeletionMarkerChapterSnapshot(
                                chapter.Id,
                                chapter.RelativePath,
                                chapter.FileName,
                                chapter.IsUpscaled
                            ),
                        ],
                        cancellationToken
                    )
                    .ConfigureAwait(false);
                if (marker is null)
                {
                    // Fail closed: without a committed marker a concurrent publish would not be
                    // blocked for this chapter, so no file is deleted and the row is kept. The
                    // held session is released by the finally below.
                    return new ChapterDeletionResult(
                        chapterId,
                        RowRemoved: false,
                        [],
                        "the deletion marker could not be committed, so the deletion was refused before any file or row change"
                    );
                }
            }

            if (library is not null)
            {
                if (deleteNormalRequested)
                {
                    files.Add(
                        await DeleteNormalArchiveAsync(
                                chapter,
                                library,
                                session,
                                roots,
                                cancellationToken
                            )
                            .ConfigureAwait(false)
                    );
                }

                if (deleteUpscaledRequested)
                {
                    files.Add(
                        await DeleteUpscaledArchiveAsync(
                                chapter,
                                library,
                                upscaledRootDecision,
                                session,
                                roots,
                                cancellationToken
                            )
                            .ConfigureAwait(false)
                    );
                }
            }
            else
            {
                logger.LogWarning(
                    "Skipping file deletion for chapter {ChapterId}: the chapter has no library. The chapter row is still removed from the context.",
                    chapterId
                );
            }

            db.Chapters.Remove(chapter);
            (rowRemoved, error) = await CompleteRowRemovalAsync(
                    db,
                    session,
                    roots,
                    token => MarkChapterRowForRemovalAsync(db, chapterId, token),
                    async token =>
                        !await db
                            .Chapters.AsNoTracking()
                            .AnyAsync(c => c.Id == chapterId, token)
                            .ConfigureAwait(false),
                    targetRowCount: 1,
                    $"chapter {chapterId}",
                    cancellationToken
                )
                .ConfigureAwait(false);

            // The marker is removed only after the row removal committed and every requested file
            // outcome is verified absent/deleted, while the gate is still held (session disposal
            // happens in the finally below). A refused/failed file or a surviving row keeps the
            // marker: publish stays blocked and recovery retries the deletion.
            if (
                marker is not null
                && rowRemoved
                && files.All(file =>
                    file.Status
                        is ChapterFileDeletionStatus.Deleted
                            or ChapterFileDeletionStatus.AlreadyAbsent
                )
            )
            {
                await TryRemoveDeletionMarkerAsync(
                        db,
                        marker.MangaId,
                        marker.ChapterId,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }
            else if (marker is not null)
            {
                logger.LogWarning(
                    "Leaving the deletion marker for chapter {ChapterId} in place: the deletion did not verify every requested file absent (row removed: {RowRemoved}). Recovery will retry.",
                    chapterId,
                    rowRemoved
                );
            }
        }
        finally
        {
            if (session is not null)
            {
                await session.DisposeAsync().ConfigureAwait(false);
            }
        }

        return new ChapterDeletionResult(chapterId, rowRemoved, files, error);
    }

    /// <summary>
    ///     Resolves an already-absent chapter row: an active marker for this chapter means a
    ///     deletion is already in progress (it committed the marker before removing the row), so
    ///     the flagged file deletion is finished from the marker snapshot instead of preserving
    ///     files for an absent row. With no marker the existing preserve-the-files behaviour
    ///     stands. The caller must not hold the library mutation gate here: recovery re-acquires
    ///     it through <see cref="RecoverMarkerFilesAsync" />.
    /// </summary>
    private async Task<ChapterDeletionResult> ResolveAbsentChapterAsync(
        ApplicationDbContext db,
        int chapterId,
        bool deleteNormal,
        bool deleteUpscaled,
        CancellationToken cancellationToken
    )
    {
        DeletionMarker? existingMarker = await db
            .DeletionMarkers.AsNoTracking()
            .FirstOrDefaultAsync(m => m.ChapterId == chapterId, cancellationToken)
            .ConfigureAwait(false);
        if (existingMarker is not null)
        {
            return await RecoverMarkerChapterAsync(db, existingMarker, cancellationToken)
                .ConfigureAwait(false);
        }

        return BuildAbsentChapterResult(chapterId, deleteNormal, deleteUpscaled);
    }

    /// <summary>
    ///     Resolves an already-absent manga row: active manga-scoped markers mean a deletion is
    ///     already in progress (they committed before the row was removed), so the flagged file
    ///     deletions are finished from the marker snapshots instead of preserving the files. With
    ///     no marker the existing preserve-the-files behaviour stands. The caller must not hold the
    ///     library mutation gate here: recovery re-acquires it through
    ///     <see cref="RecoverMarkerFilesAsync" />.
    /// </summary>
    private async Task<MangaDeletionResult> ResolveAbsentMangaAsync(
        ApplicationDbContext db,
        int mangaId,
        int[] requestedChapterIds,
        bool deleteNormal,
        bool deleteUpscaled,
        CancellationToken cancellationToken
    )
    {
        List<DeletionMarker> markers = await db
            .DeletionMarkers.AsNoTracking()
            .Where(m => m.MangaId == mangaId && m.ChapterId == null)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        if (markers.Count > 0)
        {
            return await RecoverMarkerMangaAsync(db, mangaId, markers, cancellationToken)
                .ConfigureAwait(false);
        }

        return await BuildAbsentMangaResultAsync(
                db,
                mangaId,
                requestedChapterIds,
                deleteNormal,
                deleteUpscaled,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    private async Task<UpscaledFileDeletionResult> DeleteUpscaledFileCoreAsync(
        int chapterId,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        await using ApplicationDbContext db = await dbContextFactory
            .CreateDbContextAsync(cancellationToken)
            .ConfigureAwait(false);

        Chapter? chapter = await db
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .FirstOrDefaultAsync(c => c.Id == chapterId, cancellationToken)
            .ConfigureAwait(false);
        if (chapter is null)
        {
            const string reason =
                "the chapter row no longer exists; the upscaled archive was preserved because it cannot be attributed to a live chapter row";
            logger.LogWarning(
                "Refusing to delete upscaled archive for chapter {ChapterId}: {Reason}",
                chapterId,
                reason
            );
            return new UpscaledFileDeletionResult(
                chapterId,
                null,
                ChapterFileDeletionStatus.PreservedRefused,
                false,
                reason
            );
        }

        if (!chapter.IsUpscaled)
        {
            return new UpscaledFileDeletionResult(
                chapterId,
                null,
                ChapterFileDeletionStatus.AlreadyAbsent,
                true,
                "the chapter is not marked as upscaled"
            );
        }

        Library? library = chapter.Manga?.Library;
        if (library is null)
        {
            logger.LogWarning(
                "Refusing to delete upscaled archive for chapter {ChapterId}: the chapter has no library.",
                chapterId
            );
            return new UpscaledFileDeletionResult(
                chapterId,
                null,
                ChapterFileDeletionStatus.PreservedRefused,
                false,
                "the chapter has no library"
            );
        }

        if (string.IsNullOrWhiteSpace(library.UpscaledLibraryPath))
        {
            return new UpscaledFileDeletionResult(
                chapterId,
                null,
                ChapterFileDeletionStatus.PreservedRefused,
                false,
                "the upscaled library root is not configured"
            );
        }

        string upscaledRoot = library.UpscaledLibraryPath;
        ArchiveDecision rootDecision = await EvaluateRootAliasPolicyAsync(
                library,
                cancellationToken
            )
            .ConfigureAwait(false);
        if (rootDecision.Action != ArchiveMutationDecision.Proceed)
        {
            logger.LogError(
                "Refusing to delete upscaled chapter archive for chapter {ChapterId}: {Reason}. The file was preserved.",
                chapterId,
                rootDecision.Reason
            );
            return new UpscaledFileDeletionResult(
                chapterId,
                null,
                ChapterFileDeletionStatus.PreservedRefused,
                false,
                rootDecision.Reason
            );
        }

        if (
            !ChapterArchivePath.TryResolveForMutation(
                chapter,
                upscaledRoot,
                out string upscaledPath,
                out string pathError
            )
        )
        {
            logger.LogError(
                "Refusing to delete upscaled chapter archive for chapter {ChapterId}: {Error}. The file was preserved.",
                chapterId,
                pathError
            );
            return new UpscaledFileDeletionResult(
                chapterId,
                null,
                ChapterFileDeletionStatus.PreservedRefused,
                false,
                pathError
            );
        }

        string?[] roots = LibraryMutationValidation.ConfiguredRoots(library);
        LibraryMutationSession? session = await AcquireDeletionSessionAsync(
                db,
                library,
                cancellationToken
            )
            .ConfigureAwait(false);
        if (session is null)
        {
            const string reason =
                "a current complete versioned original archive index could not be loaded under the library mutation gate";
            logger.LogError(
                "Refusing to delete upscaled chapter archive {UpscaledPath} for chapter {ChapterId}: {Reason}. The file was preserved.",
                upscaledPath,
                chapterId,
                reason
            );
            return new UpscaledFileDeletionResult(
                chapterId,
                upscaledPath,
                ChapterFileDeletionStatus.PreservedRefused,
                false,
                reason
            );
        }

        try
        {
            bool existed = File.Exists(upscaledPath);
            ArchiveDecision decision;
            try
            {
                decision = await session
                    .DeleteFileWithHeldGateAsync(
                        upscaledPath,
                        upscaledRoot,
                        logger,
                        chapterId,
                        operationTargetsOwnOriginal: false,
                        cancellationToken: cancellationToken,
                        invalidateProtectedOriginals: false
                    )
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogError(
                    ex,
                    "Failed to delete upscaled archive {UpscaledPath} for chapter {ChapterId}. The file was preserved.",
                    upscaledPath,
                    chapterId
                );
                return new UpscaledFileDeletionResult(
                    chapterId,
                    upscaledPath,
                    ChapterFileDeletionStatus.Failed,
                    false,
                    ex.Message
                );
            }

            if (decision.Action != ArchiveMutationDecision.Proceed)
            {
                logger.LogError(
                    "Upscaled chapter archive {UpscaledPath} for chapter {ChapterId} was preserved: {Reason}",
                    upscaledPath,
                    chapterId,
                    decision.Reason
                );
                return new UpscaledFileDeletionResult(
                    chapterId,
                    upscaledPath,
                    MapDeletionDecision(decision.Action),
                    false,
                    decision.Reason
                );
            }

            if (existed)
            {
                string? cleanupDirectory = Path.GetDirectoryName(upscaledPath);
                if (cleanupDirectory is not null)
                {
                    EmptyDirectoryCleanup.DeleteIfEmpty(
                        cleanupDirectory,
                        logger,
                        roots,
                        session.MarkMutationStarting
                    );
                }
            }

            IsUpscaledClearOutcome clearOutcome;
            try
            {
                clearOutcome = await ClearIsUpscaledAsync(db, chapter, chapterId, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogError(
                    ex,
                    "Deleted upscaled chapter archive {UpscaledPath} for chapter {ChapterId} but failed to clear IsUpscaled.",
                    upscaledPath,
                    chapterId
                );
                return new UpscaledFileDeletionResult(
                    chapterId,
                    upscaledPath,
                    ChapterFileDeletionStatus.Failed,
                    false,
                    ex.Message
                );
            }

            if (clearOutcome == IsUpscaledClearOutcome.Cleared)
            {
                session.MarkMutationStarting();
            }
            else
            {
                logger.LogWarning(
                    "The chapter row {ChapterId} was removed concurrently while clearing IsUpscaled; treating the flag clear as complete.",
                    chapterId
                );
            }

            return new UpscaledFileDeletionResult(
                chapterId,
                upscaledPath,
                existed
                    ? ChapterFileDeletionStatus.Deleted
                    : ChapterFileDeletionStatus.AlreadyAbsent,
                true,
                clearOutcome == IsUpscaledClearOutcome.RowAlreadyAbsent
                    ? "the chapter row was removed concurrently; the chapter is no longer marked as upscaled"
                    : decision.Reason
            );
        }
        finally
        {
            await session.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task<MangaDeletionResult> DeleteMangaCoreAsync(
        int mangaId,
        int[] requestedChapterIds,
        bool deleteNormal,
        bool deleteUpscaled,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        await using ApplicationDbContext db = await dbContextFactory
            .CreateDbContextAsync(cancellationToken)
            .ConfigureAwait(false);

        // The pre-load only identifies the manga's library and its chapters (to coordinate the
        // chapter tasks and whether a library mutation session is needed); every row decision
        // (marker snapshot, file paths, roots) is made against the fresh load under the gate
        // below, so a concurrent rename/merge cannot move the files out from under this flow
        // between the pre-load and the gate acquisition.
        Manga? preloadedManga = await db
            .MangaSeries.AsNoTracking()
            .Include(m => m.Library)
            .Include(m => m.Chapters)
            .FirstOrDefaultAsync(m => m.Id == mangaId, cancellationToken)
            .ConfigureAwait(false);
        if (preloadedManga is null)
        {
            return await ResolveAbsentMangaAsync(
                    db,
                    mangaId,
                    requestedChapterIds,
                    deleteNormal,
                    deleteUpscaled,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        Library? preloadedLibrary = preloadedManga.Library;

        // Coordinate every chapter-scoped task of this manga before any file deletion or gate
        // acquisition.
        await chapterTaskCoordinator
            .CancelChapterTasksAsync(
                preloadedManga.Chapters.Select(chapter => chapter.Id).ToList(),
                cancellationToken
            )
            .ConfigureAwait(false);

        // Acquire the library gate FIRST when file deletion is needed, so the fresh row reload,
        // the marker snapshot and the file paths are all decided under the held gate. A publish
        // (which needs the same gate) therefore cannot slip between the guard and the deletion.
        LibraryMutationSession? session = null;
        if (preloadedLibrary is not null && (deleteNormal || deleteUpscaled))
        {
            session = await AcquireDeletionSessionAsync(db, preloadedLibrary, cancellationToken)
                .ConfigureAwait(false);
        }

        var chapterFiles = new List<(int ChapterId, List<ChapterFileDeletionResult> Files)>();
        bool rowRemoved = false;
        string? error = null;
        List<int> staleRequestedChapterIds = [];

        try
        {
            // Fresh reload under the (possibly held) gate. Even without a session the row is
            // reloaded fresh so the marker snapshot and paths reflect the committed state.
            Manga? manga = await db
                .MangaSeries.AsNoTracking()
                .Include(m => m.Library)
                .Include(m => m.Chapters)
                .FirstOrDefaultAsync(m => m.Id == mangaId, cancellationToken)
                .ConfigureAwait(false);
            if (manga is null)
            {
                // The row vanished between the pre-load and the gate. Recovery re-acquires the
                // gate (RecoverMarkerFilesAsync), so the session is disposed before the
                // absent-row/recovery logic runs to avoid deadlocking against the held gate.
                if (session is not null)
                {
                    await session.DisposeAsync().ConfigureAwait(false);
                    session = null;
                }

                return await ResolveAbsentMangaAsync(
                        db,
                        mangaId,
                        requestedChapterIds,
                        deleteNormal,
                        deleteUpscaled,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }

            Library? library = manga.Library;
            List<Chapter> freshChapters = manga.Chapters.ToList();
            HashSet<int> freshChapterIds = freshChapters.Select(chapter => chapter.Id).ToHashSet();
            staleRequestedChapterIds = requestedChapterIds
                .Where(chapterId => !freshChapterIds.Contains(chapterId))
                .ToList();

            string?[] roots = library is null
                ? []
                : LibraryMutationValidation.ConfiguredRoots(library);
            ArchiveDecision? upscaledRootDecision = null;
            if (
                deleteUpscaled
                && library is not null
                && freshChapters.Any(chapter => chapter.IsUpscaled)
            )
            {
                upscaledRootDecision = await EvaluateRootAliasPolicyAsync(
                        library,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }

            // Commit the durable deletion marker from the fresh snapshot while the gate is held,
            // before any file deletion or row removal. The marker (and the publish guard that
            // reads it) is what keeps a concurrent publish from recreating files for a manga being
            // deleted. Even a no-file deletion writes the marker while the rows are removed, so
            // publish stays blocked until the rows are verified gone.
            DeletionMarker? marker = null;
            if (library is not null)
            {
                marker = await UpsertDeletionMarkerAsync(
                        db,
                        library.Id,
                        mangaId,
                        null,
                        deleteNormal,
                        deleteUpscaled,
                        freshChapters
                            .Select(chapter => new DeletionMarkerChapterSnapshot(
                                chapter.Id,
                                chapter.RelativePath,
                                chapter.FileName,
                                chapter.IsUpscaled
                            ))
                            .ToList(),
                        cancellationToken
                    )
                    .ConfigureAwait(false);
                if (marker is null)
                {
                    // Fail closed: without a committed marker a concurrent publish would not be
                    // blocked for this manga, so no file is deleted and the rows are kept. The
                    // held session is released by the finally below.
                    return new MangaDeletionResult(
                        mangaId,
                        RowRemoved: false,
                        [],
                        "the deletion marker could not be committed, so the deletion was refused before any file or row change"
                    );
                }
            }

            foreach (Chapter chapter in freshChapters)
            {
                var files = new List<ChapterFileDeletionResult>();
                if (library is not null && deleteNormal)
                {
                    files.Add(
                        await DeleteNormalArchiveAsync(
                                chapter,
                                library,
                                session,
                                roots,
                                cancellationToken
                            )
                            .ConfigureAwait(false)
                    );
                }

                if (library is not null && deleteUpscaled && chapter.IsUpscaled)
                {
                    files.Add(
                        await DeleteUpscaledArchiveAsync(
                                chapter,
                                library,
                                upscaledRootDecision,
                                session,
                                roots,
                                cancellationToken
                            )
                            .ConfigureAwait(false)
                    );
                }

                chapterFiles.Add((chapter.Id, files));
            }

            db.Chapters.RemoveRange(freshChapters);
            db.MangaSeries.Remove(manga);
            (rowRemoved, error) = await CompleteRowRemovalAsync(
                    db,
                    session,
                    roots,
                    token => MarkMangaRowsForRemovalAsync(db, mangaId, token),
                    // The deletion is only verified complete when the manga row AND every chapter
                    // row of it are gone: a surviving chapter (for example one added concurrently
                    // between the fresh load and the save) must keep the marker so publish stays
                    // blocked and recovery retries.
                    async token =>
                        !await db
                            .MangaSeries.AsNoTracking()
                            .AnyAsync(m => m.Id == mangaId, token)
                            .ConfigureAwait(false)
                        && !await db
                            .Chapters.AsNoTracking()
                            .AnyAsync(c => c.MangaId == mangaId, token)
                            .ConfigureAwait(false),
                    targetRowCount: freshChapters.Count + 1,
                    $"manga {mangaId}",
                    cancellationToken
                )
                .ConfigureAwait(false);

            // Remove the marker only after the row removal committed and every requested file
            // outcome is verified absent/deleted, while the gate is still held. A refused/failed
            // file or surviving rows keep the marker: publish stays blocked and recovery retries.
            bool allFilesAbsent = chapterFiles.All(entry =>
                entry.Files.All(file =>
                    file.Status
                        is ChapterFileDeletionStatus.Deleted
                            or ChapterFileDeletionStatus.AlreadyAbsent
                )
            );
            if (marker is not null && rowRemoved && allFilesAbsent)
            {
                await TryRemoveDeletionMarkerAsync(
                        db,
                        marker.MangaId,
                        marker.ChapterId,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }
            else if (marker is not null)
            {
                logger.LogWarning(
                    "Leaving the deletion marker for manga {MangaId} in place: the deletion did not verify every requested file absent (rows removed: {RowRemoved}). Recovery will retry.",
                    mangaId,
                    rowRemoved
                );
            }
        }
        finally
        {
            if (session is not null)
            {
                await session.DisposeAsync().ConfigureAwait(false);
            }
        }

        // Verify every chapter row's absence after the call so each chapter result reports its
        // own verified state instead of inheriting the manga-level outcome.
        int[] allChapterIds = chapterFiles
            .Select(item => item.ChapterId)
            .Concat(staleRequestedChapterIds)
            .Distinct()
            .ToArray();
        HashSet<int> remainingChapterIds =
            allChapterIds.Length == 0
                ? []
                : (
                    await db
                        .Chapters.AsNoTracking()
                        .Where(c => allChapterIds.Contains(c.Id))
                        .Select(c => c.Id)
                        .ToListAsync(cancellationToken)
                        .ConfigureAwait(false)
                ).ToHashSet();

        var chapterResults = new List<ChapterDeletionResult>(
            chapterFiles.Count + staleRequestedChapterIds.Count
        );
        foreach ((int chapterId, List<ChapterFileDeletionResult> files) in chapterFiles)
        {
            bool chapterAbsent = !remainingChapterIds.Contains(chapterId);
            chapterResults.Add(
                new ChapterDeletionResult(
                    chapterId,
                    chapterAbsent,
                    files,
                    chapterAbsent ? null
                        : rowRemoved ? "the chapter row could not be removed"
                        : null
                )
            );
        }

        foreach (int chapterId in staleRequestedChapterIds)
        {
            bool chapterAbsent = !remainingChapterIds.Contains(chapterId);
            var files = new List<ChapterFileDeletionResult>();
            if (deleteNormal)
            {
                files.Add(
                    new ChapterFileDeletionResult(
                        ChapterDeletionFileKind.Normal,
                        null,
                        ChapterFileDeletionStatus.PreservedRefused,
                        AbsentRowFileReason
                    )
                );
            }

            if (deleteUpscaled)
            {
                files.Add(
                    new ChapterFileDeletionResult(
                        ChapterDeletionFileKind.Upscaled,
                        null,
                        ChapterFileDeletionStatus.PreservedRefused,
                        AbsentRowFileReason
                    )
                );
            }

            chapterResults.Add(
                new ChapterDeletionResult(
                    chapterId,
                    chapterAbsent,
                    files,
                    chapterAbsent
                        ? null
                        : "the chapter row still exists but does not belong to the deleted manga"
                )
            );
        }

        return new MangaDeletionResult(mangaId, rowRemoved, chapterResults, error);
    }

    private ChapterDeletionResult BuildAbsentChapterResult(
        int chapterId,
        bool deleteNormal,
        bool deleteUpscaled
    )
    {
        var files = new List<ChapterFileDeletionResult>();
        if (deleteNormal)
        {
            files.Add(
                new ChapterFileDeletionResult(
                    ChapterDeletionFileKind.Normal,
                    null,
                    ChapterFileDeletionStatus.PreservedRefused,
                    AbsentRowFileReason
                )
            );
        }

        if (deleteUpscaled)
        {
            files.Add(
                new ChapterFileDeletionResult(
                    ChapterDeletionFileKind.Upscaled,
                    null,
                    ChapterFileDeletionStatus.PreservedRefused,
                    AbsentRowFileReason
                )
            );
        }

        logger.LogWarning(
            "Chapter {ChapterId} was already removed before deletion; requested files ({RequestedFiles}) were preserved.",
            chapterId,
            files.Count == 0
                ? "none"
                : string.Join(", ", files.Select(file => file.Kind.ToString()))
        );
        return new ChapterDeletionResult(chapterId, RowRemoved: true, files, Error: null);
    }

    private async Task<MangaDeletionResult> BuildAbsentMangaResultAsync(
        ApplicationDbContext db,
        int mangaId,
        int[] requestedChapterIds,
        bool deleteNormal,
        bool deleteUpscaled,
        CancellationToken cancellationToken
    )
    {
        // The manga row is verified absent. The files are never touched: without a live manga row
        // there is no fresh library attribution for them. Each chapter row is verified instead.
        List<int> remainingChapterIds = await db
            .Chapters.AsNoTracking()
            .Where(c => c.MangaId == mangaId || requestedChapterIds.Contains(c.Id))
            .Select(c => c.Id)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        HashSet<int> remaining = remainingChapterIds.ToHashSet();
        List<int> chapterIds = requestedChapterIds.Concat(remainingChapterIds).Distinct().ToList();

        var chapterResults = new List<ChapterDeletionResult>(chapterIds.Count);
        foreach (int chapterId in chapterIds)
        {
            bool chapterAbsent = !remaining.Contains(chapterId);
            var files = new List<ChapterFileDeletionResult>();
            if (deleteNormal)
            {
                files.Add(
                    new ChapterFileDeletionResult(
                        ChapterDeletionFileKind.Normal,
                        null,
                        ChapterFileDeletionStatus.PreservedRefused,
                        AbsentMangaFileReason
                    )
                );
            }

            if (deleteUpscaled)
            {
                files.Add(
                    new ChapterFileDeletionResult(
                        ChapterDeletionFileKind.Upscaled,
                        null,
                        ChapterFileDeletionStatus.PreservedRefused,
                        AbsentMangaFileReason
                    )
                );
            }

            chapterResults.Add(
                new ChapterDeletionResult(
                    chapterId,
                    chapterAbsent,
                    files,
                    chapterAbsent
                        ? null
                        : "the chapter row still exists although its manga row no longer exists"
                )
            );
        }

        string? error = null;
        if (chapterIds.Count == 0 && (deleteNormal || deleteUpscaled))
        {
            error =
                "the manga row no longer exists and no chapter rows were reported, so the requested archives were preserved and not deleted";
        }

        logger.LogWarning(
            "Manga {MangaId} was already removed before deletion; {ChapterCount} requested chapter row(s) verified and requested files were preserved.",
            mangaId,
            chapterIds.Count
        );
        return new MangaDeletionResult(mangaId, RowRemoved: true, chapterResults, error);
    }

    /// <summary>
    ///     Commits the durable deletion marker for an in-progress deletion before any file deletion
    ///     or row removal starts, so a concurrent publish (which validates markers under the library
    ///     gate) discards its output instead of recreating files for a chapter being deleted.
    ///     Replaces the flags/snapshot of an already-active marker for the same target (a retry
    ///     after a partial failure carries the newest request). The write is committed here and
    ///     deliberately separate from the row removal below.
    ///     <para>
    ///         The write goes through direct relational commands instead of the tracked
    ///         <c>SaveChanges</c> pipeline: the marker has no foreign keys and must commit
    ///         independently of the target rows, a concurrency conflict on those rows must never
    ///         surface from the marker write, and the row removal has to stay the flow's first and
    ///         only <c>SaveChanges</c> so its conflict-retry behaviour is unchanged. Every statement
    ///         autocommits immediately, so the marker is durably committed before this method
    ///         returns. Returns <c>null</c> (logged) only when the marker could not be committed;
    ///         the caller then fails closed instead of deleting files or rows unmarked.
    ///     </para>
    /// </summary>
    private async Task<DeletionMarker?> UpsertDeletionMarkerAsync(
        ApplicationDbContext db,
        int libraryId,
        int mangaId,
        int? chapterId,
        bool deleteOriginalFiles,
        bool deleteUpscaledFiles,
        IReadOnlyList<DeletionMarkerChapterSnapshot> snapshot,
        CancellationToken cancellationToken
    )
    {
        DeletionMarker? existing = chapterId is int scopedChapterId
            ? await db
                .DeletionMarkers.AsNoTracking()
                .FirstOrDefaultAsync(m => m.ChapterId == scopedChapterId, cancellationToken)
                .ConfigureAwait(false)
            : await db
                .DeletionMarkers.AsNoTracking()
                .FirstOrDefaultAsync(
                    m => m.MangaId == mangaId && m.ChapterId == null,
                    cancellationToken
                )
                .ConfigureAwait(false);

        string snapshotJson = JsonSerializer.Serialize(snapshot, MarkerJsonOptions);
        try
        {
            if (existing is not null)
            {
                await db
                    .DeletionMarkers.Where(m => m.Id == existing.Id)
                    .ExecuteUpdateAsync(
                        setters =>
                            setters
                                .SetProperty(m => m.LibraryId, libraryId)
                                .SetProperty(m => m.DeleteOriginalFiles, deleteOriginalFiles)
                                .SetProperty(m => m.DeleteUpscaledFiles, deleteUpscaledFiles)
                                .SetProperty(m => m.RelativePathsJson, snapshotJson),
                        cancellationToken
                    )
                    .ConfigureAwait(false);
                existing.LibraryId = libraryId;
                existing.DeleteOriginalFiles = deleteOriginalFiles;
                existing.DeleteUpscaledFiles = deleteUpscaledFiles;
                existing.RelativePathsJson = snapshotJson;
                return existing;
            }

            // EF Core has no non-SaveChanges insert, so the new marker row is written with a
            // parameterized statement. Double-quoted identifiers are valid on both supported
            // providers (SQLite and PostgreSQL) and Id stays store-generated.
            await db
                .Database.ExecuteSqlInterpolatedAsync(
                    $"INSERT INTO \"DeletionMarkers\" (\"MangaId\", \"ChapterId\", \"LibraryId\", \"DeleteOriginalFiles\", \"DeleteUpscaledFiles\", \"RelativePathsJson\", \"CreatedAt\") VALUES ({mangaId}, {chapterId}, {libraryId}, {deleteOriginalFiles}, {deleteUpscaledFiles}, {snapshotJson}, {DateTime.UtcNow})",
                    cancellationToken
                )
                .ConfigureAwait(false);
            return new DeletionMarker
            {
                MangaId = mangaId,
                ChapterId = chapterId,
                LibraryId = libraryId,
                DeleteOriginalFiles = deleteOriginalFiles,
                DeleteUpscaledFiles = deleteUpscaledFiles,
                RelativePathsJson = snapshotJson,
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Could not commit the deletion marker for manga {MangaId}/chapter {ChapterId}.",
                mangaId,
                chapterId
            );
            return null;
        }
    }

    /// <summary>
    ///     Removes the marker once the rows are gone and every requested file outcome is verified
    ///     absent/deleted. Called while the deletion session is still held so no publish can slip
    ///     between the row commit and the marker removal. A failed marker removal is logged and the
    ///     marker stays: recovery is idempotent and will retry (the files are already absent, so
    ///     the next pass only has to remove the marker).
    ///     <para>
    ///         The removal is a direct relational delete instead of the tracked <c>SaveChanges</c>
    ///         pipeline, for the same reason as the marker commit: it must not join the row
    ///         removal's save pipeline. Every marker of the target is removed, so a duplicate
    ///         marker (two concurrent deletions racing before the upsert) cannot keep publish
    ///         blocked after a verified completion.
    ///     </para>
    /// </summary>
    private async Task TryRemoveDeletionMarkerAsync(
        ApplicationDbContext db,
        int? mangaId,
        int? chapterId,
        CancellationToken cancellationToken
    )
    {
        try
        {
            int removed = chapterId is int scopedChapterId
                ? await db
                    .DeletionMarkers.Where(m => m.ChapterId == scopedChapterId)
                    .ExecuteDeleteAsync(cancellationToken)
                    .ConfigureAwait(false)
                : await db
                    .DeletionMarkers.Where(m => m.MangaId == mangaId && m.ChapterId == null)
                    .ExecuteDeleteAsync(cancellationToken)
                    .ConfigureAwait(false);
            if (removed > 0)
            {
                logger.LogInformation(
                    "Removed the deletion marker for manga {MangaId}/chapter {ChapterId}: the rows are gone and every requested file was verified absent or deleted.",
                    mangaId,
                    chapterId
                );
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Deleted the files/rows for the deletion marker of manga {MangaId}/chapter {ChapterId} but failed to remove the marker; it stays in place and recovery will retry (idempotent).",
                mangaId,
                chapterId
            );
        }
    }

    private IReadOnlyList<DeletionMarkerChapterSnapshot>? TryParseMarkerSnapshot(
        DeletionMarker marker
    )
    {
        if (string.IsNullOrWhiteSpace(marker.RelativePathsJson))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<List<DeletionMarkerChapterSnapshot>>(
                marker.RelativePathsJson,
                MarkerJsonOptions
            );
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    ///     Marker-recovery mode for an already-absent chapter row: finishes the flagged file
    ///     deletion from the marker snapshot under the marker library's roots. The row is verified
    ///     absent by the caller, so the result reports it removed; the marker is removed by
    ///     <see cref="RecoverMarkerFilesAsync" /> only when every flagged file is verified absent.
    /// </summary>
    private async Task<ChapterDeletionResult> RecoverMarkerChapterAsync(
        ApplicationDbContext db,
        DeletionMarker marker,
        CancellationToken cancellationToken
    )
    {
        int chapterId = marker.ChapterId ?? 0;
        logger.LogWarning(
            "Recovering deletion marker {MarkerId} for chapter {ChapterId}: the chapter row is already absent; finishing the flagged file deletion from the marker snapshot.",
            marker.Id,
            chapterId
        );

        IReadOnlyList<DeletionMarkerChapterSnapshot>? snapshot = TryParseMarkerSnapshot(marker);
        if (snapshot is null || snapshot.Count == 0)
        {
            const string reason =
                "the deletion marker carries no parsable chapter snapshot, so the flagged files cannot be attributed to a path under the marker's library roots";
            logger.LogError(
                "Deletion marker {MarkerId} kept in place: {Reason} Publish stays blocked until the marker is resolved.",
                marker.Id,
                reason
            );
            return new ChapterDeletionResult(chapterId, RowRemoved: true, [], reason);
        }

        Library? library = await db
            .Libraries.AsNoTracking()
            .FirstOrDefaultAsync(l => l.Id == marker.LibraryId, cancellationToken)
            .ConfigureAwait(false);
        if (library is null)
        {
            string reason =
                $"the marker's library {marker.LibraryId} no longer exists, so the flagged files cannot be resolved under a configured root";
            logger.LogError(
                "Deletion marker {MarkerId} kept in place: {Reason}",
                marker.Id,
                reason
            );
            return new ChapterDeletionResult(chapterId, RowRemoved: true, [], reason);
        }

        // Chapter-scoped: the chapter row is verified absent by the caller, so the marker is
        // removed as soon as every flagged file is verified absent.
        MarkerRecoveryOutcome outcome = await RecoverMarkerFilesAsync(
            db,
            library,
            marker,
            snapshot,
            removeMarkerWhenVerified: true,
            cancellationToken
        );
        List<ChapterFileDeletionResult> files = outcome.PerEntry.SelectMany(e => e.Files).ToList();
        return new ChapterDeletionResult(chapterId, RowRemoved: true, files, outcome.Error);
    }

    /// <summary>
    ///     Marker-recovery mode for an already-absent manga row: finishes the flagged file deletion
    ///     from every marker's snapshot, removes any surviving chapter rows of the manga and
    ///     reports the aggregated outcome. With no active marker the caller keeps the existing
    ///     preserve-the-files behaviour.
    ///     <para>
    ///         A manga-scoped marker covers every chapter of the manga, so it may only be removed
    ///         once the surviving chapter rows are removed AND verified gone as well: removing it
    ///         earlier would unblock publish for a chapter row that still exists. The file
    ///         outcomes are collected first, the rows are removed and verified, and only then are
    ///         the file-verified markers removed. A failed row removal keeps every marker (publish
    ///         stays blocked) and reports the error.
    ///     </para>
    /// </summary>
    private async Task<MangaDeletionResult> RecoverMarkerMangaAsync(
        ApplicationDbContext db,
        int mangaId,
        List<DeletionMarker> markers,
        CancellationToken cancellationToken
    )
    {
        logger.LogWarning(
            "Recovering {MarkerCount} deletion marker(s) for manga {MangaId}: the manga row is already absent; finishing the flagged file deletion from the marker snapshots.",
            markers.Count,
            mangaId
        );

        var chapterResults = new List<ChapterDeletionResult>();
        var errors = new List<string>();
        // Markers whose flagged files are all verified absent/deleted. They are removed only after
        // the surviving chapter rows below are removed and verified, because the marker also gates
        // publish for those rows' chapters.
        var verifiedMarkers = new List<DeletionMarker>();

        foreach (DeletionMarker marker in markers)
        {
            IReadOnlyList<DeletionMarkerChapterSnapshot>? snapshot = TryParseMarkerSnapshot(marker);
            if (snapshot is null || snapshot.Count == 0)
            {
                string reason =
                    $"deletion marker {marker.Id} carries no parsable chapter snapshot, so the flagged files cannot be attributed";
                errors.Add(reason);
                logger.LogError(
                    "Deletion marker {MarkerId} kept in place: {Reason} Publish stays blocked until the marker is resolved.",
                    marker.Id,
                    reason
                );
                continue;
            }

            Library? library = await db
                .Libraries.AsNoTracking()
                .FirstOrDefaultAsync(l => l.Id == marker.LibraryId, cancellationToken)
                .ConfigureAwait(false);
            if (library is null)
            {
                string reason =
                    $"the marker's library {marker.LibraryId} no longer exists, so the flagged files cannot be resolved under a configured root";
                errors.Add(reason);
                logger.LogError(
                    "Deletion marker {MarkerId} kept in place: {Reason}",
                    marker.Id,
                    reason
                );
                continue;
            }

            // Manga-scoped: the marker is NOT removed here. Its files are recovered, but the
            // surviving chapter rows of the manga must be removed and verified first.
            MarkerRecoveryOutcome outcome = await RecoverMarkerFilesAsync(
                db,
                library,
                marker,
                snapshot,
                removeMarkerWhenVerified: false,
                cancellationToken
            );
            if (outcome.Error is string markerError)
            {
                errors.Add(markerError);
            }
            else
            {
                verifiedMarkers.Add(marker);
            }

            foreach (var perEntry in outcome.PerEntry)
            {
                bool chapterFilesOk = perEntry.Files.All(file =>
                    file.Status
                        is ChapterFileDeletionStatus.Deleted
                            or ChapterFileDeletionStatus.AlreadyAbsent
                );
                chapterResults.Add(
                    new ChapterDeletionResult(
                        perEntry.Entry.ChapterId,
                        RowRemoved: true,
                        perEntry.Files,
                        chapterFilesOk ? null : outcome.Error
                    )
                );
            }
        }

        // The manga row is gone; remove any chapter rows whose foreign key still points at it
        // (for example when the database does not enforce the cascade) so the "rows absent"
        // marker precondition holds. Chapters that legitimately moved to another manga are not
        // touched: only rows whose MangaId is the deleted manga are removed. The removal is
        // verified with a fresh query: rows that survive (or a failed save) keep every collected
        // marker in place, because the marker also gates publish for those chapter rows.
        string? rowsError = null;
        List<Chapter> survivingChapters = await db
            .Chapters.Where(c => c.MangaId == mangaId)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        if (survivingChapters.Count > 0)
        {
            db.Chapters.RemoveRange(survivingChapters);
            try
            {
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                bool rowsStillPresent = await db
                    .Chapters.AsNoTracking()
                    .AnyAsync(c => c.MangaId == mangaId, cancellationToken)
                    .ConfigureAwait(false);
                if (rowsStillPresent)
                {
                    rowsError =
                        "chapter rows of the deleted manga remained after the row removal was saved";
                    logger.LogWarning(
                        "Deletion markers for manga {MangaId} kept in place: {Reason} Publish stays blocked until the marker is resolved.",
                        mangaId,
                        rowsError
                    );
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(
                    ex,
                    "Could not remove surviving chapter rows of deleted manga {MangaId} during marker recovery.",
                    mangaId
                );
                rowsError ??= "the surviving chapter rows could not be removed";
            }
        }

        if (rowsError is null)
        {
            // Only now remove the collected markers: every flagged file is verified absent AND the
            // manga's chapter rows are verified gone. A marker whose file recovery failed was never
            // collected and stays in place.
            foreach (DeletionMarker marker in verifiedMarkers)
            {
                await TryRemoveDeletionMarkerAsync(
                        db,
                        marker.MangaId,
                        marker.ChapterId,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }
        }
        else
        {
            errors.Add(rowsError);
        }

        string? error = errors.Count == 0 ? null : string.Join("; ", errors.Distinct());
        return new MangaDeletionResult(mangaId, RowRemoved: true, chapterResults, error);
    }

    private readonly record struct MarkerRecoveryOutcome(
        IReadOnlyList<(
            DeletionMarkerChapterSnapshot Entry,
            List<ChapterFileDeletionResult> Files
        )> PerEntry,
        string? Error
    );

    /// <summary>
    ///     Deletes the flagged snapshot files under the marker library's roots through a fresh
    ///     deletion session. Recovery mode resolves snapshot paths (not live rows): the row is
    ///     gone, so the boundary runs in distinct-from-recorded-originals mode and the snapshot
    ///     itself attributes each file to its chapter. Fail closed on refusals: the error is
    ///     reported and the caller keeps the marker.
    ///     <para>
    ///         <paramref name="removeMarkerWhenVerified" /> decides who removes the marker once
    ///         every flagged file is verified absent/deleted: a chapter-scoped marker removes it
    ///         right here (its row is verified absent by the caller, and the removal happens while
    ///         the gate is still held); a manga-scoped marker must NOT be removed here — surviving
    ///         chapter rows of the manga still have to be removed and verified first, so the caller
    ///         collects the verified markers and removes them after the row removal.
    ///     </para>
    /// </summary>
    private async Task<MarkerRecoveryOutcome> RecoverMarkerFilesAsync(
        ApplicationDbContext db,
        Library library,
        DeletionMarker marker,
        IReadOnlyList<DeletionMarkerChapterSnapshot> snapshot,
        bool removeMarkerWhenVerified,
        CancellationToken cancellationToken
    )
    {
        string?[] roots = LibraryMutationValidation.ConfiguredRoots(library);
        if (roots.Length == 0)
        {
            // No configured root: no file can exist under one, so the flagged files are already
            // absent. A chapter-scoped marker is removed here (its row is verified absent); a
            // manga-scoped marker waits until the surviving chapter rows are removed/verified.
            if (removeMarkerWhenVerified)
            {
                await TryRemoveDeletionMarkerAsync(
                        db,
                        marker.MangaId,
                        marker.ChapterId,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }

            return new MarkerRecoveryOutcome(
                snapshot
                    .Select(entry =>
                        (
                            entry,
                            new List<ChapterFileDeletionResult>
                            {
                                new(
                                    ChapterDeletionFileKind.Normal,
                                    null,
                                    ChapterFileDeletionStatus.AlreadyAbsent,
                                    "the library has no configured root, so no file can exist under it"
                                ),
                            }
                        )
                    )
                    .ToList(),
                null
            );
        }

        ArchiveDecision? upscaledRootDecision = null;
        string? upscaledRootRefusal = null;
        if (marker.DeleteUpscaledFiles && snapshot.Any(entry => entry.IsUpscaled))
        {
            upscaledRootDecision = await EvaluateRootAliasPolicyAsync(library, cancellationToken)
                .ConfigureAwait(false);
            if (upscaledRootDecision.Value.Action != ArchiveMutationDecision.Proceed)
            {
                upscaledRootRefusal = upscaledRootDecision.Value.Reason
                    ?? "the upscaled library root could not be verified as safe";
            }
        }

        LibraryMutationSession? session = await AcquireDeletionSessionAsync(
                db,
                library,
                cancellationToken
            )
            .ConfigureAwait(false);
        if (session is null)
        {
            const string reason =
                "a current complete versioned original archive index could not be loaded under the library mutation gate";
            logger.LogError(
                "Deletion marker {MarkerId} kept in place: {Reason}. No file was deleted.",
                marker.Id,
                reason
            );
            return new MarkerRecoveryOutcome(
                snapshot
                    .Select(entry =>
                        (
                            entry,
                            new List<ChapterFileDeletionResult>
                            {
                                new(
                                    ChapterDeletionFileKind.Normal,
                                    null,
                                    ChapterFileDeletionStatus.PreservedRefused,
                                    reason
                                ),
                            }
                        )
                    )
                    .ToList(),
                reason
            );
        }

        var perEntry =
            new List<(
                DeletionMarkerChapterSnapshot Entry,
                List<ChapterFileDeletionResult> Files
            )>();
        try
        {
            foreach (DeletionMarkerChapterSnapshot entry in snapshot)
            {
                var files = new List<ChapterFileDeletionResult>();
                if (
                    marker.DeleteOriginalFiles
                    && !string.IsNullOrWhiteSpace(library.NotUpscaledLibraryPath)
                )
                {
                    files.Add(
                        await DeleteSnapshotFileAsync(
                                session,
                                library.NotUpscaledLibraryPath!,
                                entry,
                                ChapterDeletionFileKind.Normal,
                                cancellationToken
                            )
                            .ConfigureAwait(false)
                    );
                }

                if (
                    marker.DeleteUpscaledFiles
                    && entry.IsUpscaled
                    && !string.IsNullOrWhiteSpace(library.UpscaledLibraryPath)
                )
                {
                    if (upscaledRootRefusal is string refusal)
                    {
                        logger.LogError(
                            "Refusing recovery deletion of the upscaled archive for chapter {ChapterId}: {Reason}. The file was preserved and the marker kept.",
                            entry.ChapterId,
                            refusal
                        );
                        files.Add(
                            new ChapterFileDeletionResult(
                                ChapterDeletionFileKind.Upscaled,
                                null,
                                ChapterFileDeletionStatus.PreservedRefused,
                                refusal
                            )
                        );
                    }
                    else
                    {
                        files.Add(
                            await DeleteSnapshotFileAsync(
                                    session,
                                    library.UpscaledLibraryPath!,
                                    entry,
                                    ChapterDeletionFileKind.Upscaled,
                                    cancellationToken
                                )
                                .ConfigureAwait(false)
                        );
                    }
                }

                perEntry.Add((entry, files));
            }

            bool allAbsent = perEntry.All(pair =>
                pair.Files.All(file =>
                    file.Status
                        is ChapterFileDeletionStatus.Deleted
                            or ChapterFileDeletionStatus.AlreadyAbsent
                )
            );
            if (allAbsent)
            {
                if (removeMarkerWhenVerified)
                {
                    // Marker removal happens while the gate is still held (session disposal is in
                    // the finally below), so no publish can slip in between. A manga-scoped marker
                    // is left for the caller: its surviving chapter rows must be removed and
                    // verified before the marker may go.
                    await TryRemoveDeletionMarkerAsync(
                            db,
                            marker.MangaId,
                            marker.ChapterId,
                            cancellationToken
                        )
                        .ConfigureAwait(false);
                }

                return new MarkerRecoveryOutcome(perEntry, null);
            }

            const string error =
                "one or more flagged files could not be deleted or were refused; the deletion marker was kept for recovery";
            logger.LogError("Deletion marker {MarkerId} kept in place: {Error}", marker.Id, error);
            return new MarkerRecoveryOutcome(perEntry, error);
        }
        finally
        {
            await session.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    ///     Deletes one snapshot file under one library root through the held deletion session.
    ///     The chapter row is gone, so the path cannot be matched against a live original-archive
    ///     index entry: the boundary runs in distinct mode (refusing only on a collision with a
    ///     recorded live original) and the snapshot attributes the file to its chapter.
    /// </summary>
    private async Task<ChapterFileDeletionResult> DeleteSnapshotFileAsync(
        LibraryMutationSession session,
        string libraryRoot,
        DeletionMarkerChapterSnapshot entry,
        ChapterDeletionFileKind kind,
        CancellationToken cancellationToken
    )
    {
        if (
            !ChapterArchivePath.TryResolveForMutation(
                libraryRoot,
                entry.RelativePath,
                out string fullPath,
                out string pathError
            )
        )
        {
            logger.LogError(
                "Refusing recovery deletion of the {Kind} archive for chapter {ChapterId}: {Error}. The file was preserved and the marker kept.",
                kind,
                entry.ChapterId,
                pathError
            );
            return new ChapterFileDeletionResult(
                kind,
                null,
                ChapterFileDeletionStatus.PreservedRefused,
                pathError
            );
        }

        bool existed = File.Exists(fullPath);
        try
        {
            ArchiveDecision decision = await session
                .DeleteFileWithHeldGateAsync(
                    fullPath,
                    libraryRoot,
                    logger,
                    entry.ChapterId,
                    operationTargetsOwnOriginal: false,
                    cancellationToken: cancellationToken,
                    invalidateProtectedOriginals: false
                )
                .ConfigureAwait(false);
            if (decision.Action != ArchiveMutationDecision.Proceed)
            {
                logger.LogError(
                    "Recovery deletion of the {Kind} archive {Path} for chapter {ChapterId} was preserved: {Reason}",
                    kind,
                    fullPath,
                    entry.ChapterId,
                    decision.Reason
                );
                return new ChapterFileDeletionResult(
                    kind,
                    fullPath,
                    MapDeletionDecision(decision.Action),
                    decision.Reason
                );
            }

            if (existed)
            {
                string? cleanupDirectory = Path.GetDirectoryName(fullPath);
                if (cleanupDirectory is not null)
                {
                    EmptyDirectoryCleanup.DeleteIfEmpty(
                        cleanupDirectory,
                        logger,
                        [libraryRoot],
                        session.MarkMutationStarting
                    );
                }
            }

            return new ChapterFileDeletionResult(
                kind,
                fullPath,
                existed
                    ? ChapterFileDeletionStatus.Deleted
                    : ChapterFileDeletionStatus.AlreadyAbsent,
                decision.Reason
            );
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Failed to delete the {Kind} archive {Path} during deletion-marker recovery for chapter {ChapterId}.",
                kind,
                fullPath,
                entry.ChapterId
            );
            return new ChapterFileDeletionResult(
                kind,
                fullPath,
                ChapterFileDeletionStatus.Failed,
                ex.Message
            );
        }
    }

    private async Task MarkChapterRowForRemovalAsync(
        ApplicationDbContext db,
        int chapterId,
        CancellationToken cancellationToken
    )
    {
        Chapter? current = await db
            .Chapters.FirstOrDefaultAsync(c => c.Id == chapterId, cancellationToken)
            .ConfigureAwait(false);
        if (current is not null)
        {
            db.Chapters.Remove(current);
        }
    }

    private async Task MarkMangaRowsForRemovalAsync(
        ApplicationDbContext db,
        int mangaId,
        CancellationToken cancellationToken
    )
    {
        Manga? current = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .FirstOrDefaultAsync(m => m.Id == mangaId, cancellationToken)
            .ConfigureAwait(false);
        if (current is not null)
        {
            db.Chapters.RemoveRange(current.Chapters);
            db.MangaSeries.Remove(current);
            return;
        }

        // The manga row is already gone; remove any chapter rows of it that survived (for example
        // when the database does not enforce the cascade).
        List<Chapter> orphanChapters = await db
            .Chapters.Where(c => c.MangaId == mangaId)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        if (orphanChapters.Count > 0)
        {
            db.Chapters.RemoveRange(orphanChapters);
        }
    }

    /// <summary>
    ///     Saves the pending tracked removal, retrying the remaining target rows when EF reports
    ///     <see cref="DbUpdateConcurrencyException" /> because another context removed a target row
    ///     between the fresh load and <c>SaveChanges</c>. The transaction is rolled back, the dirty
    ///     target entries are detached and the removal delegate reloads and marks whatever rows
    ///     remain, mirroring <c>TaskQueue.DeleteExistingRowsAsync</c>. The outcome is always based
    ///     on a fresh absence query: only verified-absent targets are reported as removed.
    /// </summary>
    private async Task<(bool Removed, string? Error)> CompleteRowRemovalAsync(
        ApplicationDbContext db,
        LibraryMutationSession? session,
        IReadOnlyCollection<string?> roots,
        Func<CancellationToken, Task> reapplyRemovalAsync,
        Func<CancellationToken, Task<bool>> areTargetsAbsentAsync,
        int targetRowCount,
        string targetDescription,
        CancellationToken cancellationToken
    )
    {
        bool saveCompleted = false;
        bool retriesExhausted = false;
        Exception? failure = null;

        async Task SaveUntilDoneOrExhaustedAsync(CancellationToken token)
        {
            // Each conflict proves at least one target row was concurrently removed, so the
            // budget is bounded by the number of target rows (plus the final successful attempt).
            int maxAttempts = Math.Max(1, targetRowCount) + 1;
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    await db.SaveChangesAsync(token).ConfigureAwait(false);
                    saveCompleted = true;
                    return;
                }
                catch (DbUpdateConcurrencyException ex)
                {
                    logger.LogWarning(
                        ex,
                        "One or more target rows for {Target} were already removed by a concurrent operation before the save committed.",
                        targetDescription
                    );
                    DetachPendingTargetEntries(db);
                    if (attempt >= maxAttempts)
                    {
                        retriesExhausted = true;
                        return;
                    }

                    await reapplyRemovalAsync(token).ConfigureAwait(false);
                }
            }
        }

        try
        {
            if (session is not null)
            {
                await SaveUntilDoneOrExhaustedAsync(cancellationToken).ConfigureAwait(false);
                if (saveCompleted)
                {
                    session.MarkMutationStarting();
                }
            }
            else
            {
                await LibraryGraphMutationVersioning
                    .SaveGraphChangesAsync(
                        db,
                        roots,
                        async token =>
                        {
                            await SaveUntilDoneOrExhaustedAsync(token).ConfigureAwait(false);
                            if (!saveCompleted)
                            {
                                // Fail closed before the versioning helper publishes the batch:
                                // rows may still exist, so this save must not look committed.
                                throw new InvalidOperationException(
                                    $"Failed to remove {targetDescription}: the target rows remained after repeated concurrency conflicts."
                                );
                            }
                        },
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            failure = ex;
        }

        bool absent;
        try
        {
            absent = await areTargetsAbsentAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            failure ??= ex;
            absent = false;
        }

        if (absent)
        {
            if (!saveCompleted || retriesExhausted)
            {
                logger.LogWarning(
                    failure,
                    "Target rows for {Target} were verified absent after {Outcome}; treating the removal as complete.",
                    targetDescription,
                    retriesExhausted ? "repeated concurrency conflicts" : "a failed save"
                );
            }

            return (true, null);
        }

        string error =
            failure is not null ? failure.Message
            : retriesExhausted
                ? $"Failed to remove {targetDescription}: the target rows remained after repeated concurrency conflicts."
            : $"The target rows for {targetDescription} were not removed.";
        logger.LogError(failure, "Failed to remove {Target}: {Error}", targetDescription, error);
        return (false, error);
    }

    private static void DetachPendingTargetEntries(ApplicationDbContext db)
    {
        foreach (
            EntityEntry entry in db
                .ChangeTracker.Entries()
                .Where(candidate =>
                    candidate.State
                        is EntityState.Added
                            or EntityState.Modified
                            or EntityState.Deleted
                )
                .ToList()
        )
        {
            entry.State = EntityState.Detached;
        }
    }

    private enum IsUpscaledClearOutcome
    {
        Cleared,
        RowAlreadyAbsent,
    }

    /// <summary>
    ///     Clears the fresh chapter row's <see cref="Chapter.IsUpscaled" /> flag and saves it. A
    ///     <see cref="DbUpdateConcurrencyException" /> here means the row was removed (or changed)
    ///     concurrently: the transaction rolled back, so the dirty entries are detached and the row
    ///     is checked again. A verified-absent row is treated as cleared (it is no longer marked
    ///     upscaled); a row that is still present is retried a bounded number of times and then the
    ///     error propagates so the caller fails closed instead of claiming the flag was cleared.
    ///     Only <see cref="DeleteUpscaledFileCoreAsync" /> calls this and it never removes the row:
    ///     after a conflict the old <paramref name="chapter" /> reference is detached and dropped,
    ///     and the retry operates on the reloaded tracked entity assigned to <c>current</c>.
    /// </summary>
    private async Task<IsUpscaledClearOutcome> ClearIsUpscaledAsync(
        ApplicationDbContext db,
        Chapter chapter,
        int chapterId,
        CancellationToken cancellationToken
    )
    {
        const int maxAttempts = 2;
        Chapter current = chapter;
        for (int attempt = 1; ; attempt++)
        {
            current.IsUpscaled = false;
            try
            {
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                return IsUpscaledClearOutcome.Cleared;
            }
            catch (DbUpdateConcurrencyException ex)
            {
                logger.LogWarning(
                    ex,
                    "Clearing IsUpscaled for chapter {ChapterId} conflicted with a concurrent change; checking the current row.",
                    chapterId
                );
                DetachPendingTargetEntries(db);
                Chapter? reloaded = await db
                    .Chapters.FirstOrDefaultAsync(c => c.Id == chapterId, cancellationToken)
                    .ConfigureAwait(false);
                if (reloaded is null)
                {
                    return IsUpscaledClearOutcome.RowAlreadyAbsent;
                }

                if (attempt >= maxAttempts)
                {
                    throw;
                }

                current = reloaded;
            }
        }
    }

    private async Task<LibraryMutationSession?> AcquireDeletionSessionAsync(
        ApplicationDbContext db,
        Library library,
        CancellationToken cancellationToken
    )
    {
        string?[] roots = LibraryMutationValidation.ConfiguredRoots(library);
        if (roots.Length == 0)
        {
            return null;
        }

        // Runs inside the self-contained operation on its dedicated context, so the loader needs
        // no separate off-thread dispatch and never touches a shared context.
        return await LibraryMutationSession
            .TryAcquireAsync(
                roots,
                snapshot: null,
                freshOriginalsLoader: token =>
                    OriginalArchiveIndex.LoadForLibraryAsync(db, library, token),
                logger,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    private async Task<ArchiveDecision> EvaluateRootAliasPolicyAsync(
        Library library,
        CancellationToken cancellationToken
    )
    {
        string? notUpscaledRoot = library.NotUpscaledLibraryPath;
        string? upscaledRoot = library.UpscaledLibraryPath;
        if (string.IsNullOrWhiteSpace(notUpscaledRoot) || string.IsNullOrWhiteSpace(upscaledRoot))
        {
            return new ArchiveDecision(
                ArchiveMutationDecision.Refuse,
                "the not-upscaled and upscaled library roots are not both configured, so they cannot be proven distinct"
            );
        }

        try
        {
            return await Task.Run(
                    () =>
                        ArchiveFileSafety.EvaluateLibraryRootAliasesAsync(
                            notUpscaledRoot,
                            upscaledRoot,
                            logger,
                            cancellationToken
                        ),
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new ArchiveDecision(
                ArchiveMutationDecision.Refuse,
                $"the not-upscaled root '{notUpscaledRoot}' and upscaled root '{upscaledRoot}' could not be verified as distinct ({ex.Message})"
            );
        }
    }

    private async Task<ChapterFileDeletionResult> DeleteNormalArchiveAsync(
        Chapter chapter,
        Library library,
        LibraryMutationSession? session,
        IReadOnlyCollection<string?> roots,
        CancellationToken cancellationToken
    )
    {
        if (string.IsNullOrWhiteSpace(library.NotUpscaledLibraryPath))
        {
            return new ChapterFileDeletionResult(
                ChapterDeletionFileKind.Normal,
                null,
                ChapterFileDeletionStatus.PreservedRefused,
                "the not-upscaled library root is not configured"
            );
        }

        if (
            !ChapterArchivePath.TryResolveForMutation(
                chapter,
                library.NotUpscaledLibraryPath,
                out string normalPath,
                out string pathError
            )
        )
        {
            logger.LogError(
                "Refusing to delete normal chapter archive for chapter {ChapterId}: {Error}. The file was preserved.",
                chapter.Id,
                pathError
            );
            return new ChapterFileDeletionResult(
                ChapterDeletionFileKind.Normal,
                null,
                ChapterFileDeletionStatus.PreservedRefused,
                pathError
            );
        }

        if (session is null)
        {
            const string reason =
                "a current complete versioned original archive index could not be loaded under the library mutation gate";
            return new ChapterFileDeletionResult(
                ChapterDeletionFileKind.Normal,
                normalPath,
                ChapterFileDeletionStatus.PreservedRefused,
                reason
            );
        }

        bool existed = File.Exists(normalPath);
        try
        {
            ArchiveDecision decision = await session
                .DeleteFileWithHeldGateAsync(
                    normalPath,
                    library.NotUpscaledLibraryPath,
                    logger,
                    chapter.Id,
                    operationTargetsOwnOriginal: true,
                    cancellationToken: cancellationToken,
                    invalidateProtectedOriginals: false
                )
                .ConfigureAwait(false);
            if (decision.Action != ArchiveMutationDecision.Proceed)
            {
                logger.LogError(
                    "Normal chapter archive {NormalPath} for chapter {ChapterId} was preserved: {Reason}",
                    normalPath,
                    chapter.Id,
                    decision.Reason
                );
                return new ChapterFileDeletionResult(
                    ChapterDeletionFileKind.Normal,
                    normalPath,
                    MapDeletionDecision(decision.Action),
                    decision.Reason
                );
            }

            if (existed)
            {
                string? cleanupDirectory = Path.GetDirectoryName(normalPath);
                if (cleanupDirectory is not null)
                {
                    EmptyDirectoryCleanup.DeleteIfEmpty(
                        cleanupDirectory,
                        logger,
                        roots,
                        session.MarkMutationStarting
                    );
                }
            }

            return new ChapterFileDeletionResult(
                ChapterDeletionFileKind.Normal,
                normalPath,
                existed
                    ? ChapterFileDeletionStatus.Deleted
                    : ChapterFileDeletionStatus.AlreadyAbsent,
                decision.Reason
            );
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Failed to delete normal chapter archive {NormalPath} for chapter {ChapterId}. The file was preserved.",
                normalPath,
                chapter.Id
            );
            return new ChapterFileDeletionResult(
                ChapterDeletionFileKind.Normal,
                normalPath,
                ChapterFileDeletionStatus.Failed,
                ex.Message
            );
        }
    }

    private async Task<ChapterFileDeletionResult> DeleteUpscaledArchiveAsync(
        Chapter chapter,
        Library library,
        ArchiveDecision? rootDecision,
        LibraryMutationSession? session,
        IReadOnlyCollection<string?> roots,
        CancellationToken cancellationToken
    )
    {
        if (string.IsNullOrWhiteSpace(library.UpscaledLibraryPath))
        {
            return new ChapterFileDeletionResult(
                ChapterDeletionFileKind.Upscaled,
                null,
                ChapterFileDeletionStatus.PreservedRefused,
                "the upscaled library root is not configured"
            );
        }

        string upscaledRoot = library.UpscaledLibraryPath;
        if (rootDecision is null || rootDecision.Value.Action != ArchiveMutationDecision.Proceed)
        {
            string reason = rootDecision?.Reason
                ?? "the upscaled library root aliases the not-upscaled root or could not be verified as distinct";
            logger.LogError(
                "Refusing to delete upscaled chapter archive for chapter {ChapterId}: {Reason}. The file was preserved.",
                chapter.Id,
                reason
            );
            return new ChapterFileDeletionResult(
                ChapterDeletionFileKind.Upscaled,
                null,
                ChapterFileDeletionStatus.PreservedRefused,
                reason
            );
        }

        if (
            !ChapterArchivePath.TryResolveForMutation(
                chapter,
                upscaledRoot,
                out string upscaledPath,
                out string pathError
            )
        )
        {
            logger.LogError(
                "Refusing to delete upscaled chapter archive for chapter {ChapterId}: {Error}. The file was preserved.",
                chapter.Id,
                pathError
            );
            return new ChapterFileDeletionResult(
                ChapterDeletionFileKind.Upscaled,
                null,
                ChapterFileDeletionStatus.PreservedRefused,
                pathError
            );
        }

        if (session is null)
        {
            const string reason =
                "a current complete versioned original archive index could not be loaded under the library mutation gate";
            return new ChapterFileDeletionResult(
                ChapterDeletionFileKind.Upscaled,
                upscaledPath,
                ChapterFileDeletionStatus.PreservedRefused,
                reason
            );
        }

        bool existed = File.Exists(upscaledPath);
        try
        {
            ArchiveDecision decision = await session
                .DeleteFileWithHeldGateAsync(
                    upscaledPath,
                    upscaledRoot,
                    logger,
                    chapter.Id,
                    operationTargetsOwnOriginal: false,
                    cancellationToken: cancellationToken,
                    invalidateProtectedOriginals: false
                )
                .ConfigureAwait(false);
            if (decision.Action != ArchiveMutationDecision.Proceed)
            {
                logger.LogError(
                    "Upscaled chapter archive {UpscaledPath} for chapter {ChapterId} was preserved: {Reason}",
                    upscaledPath,
                    chapter.Id,
                    decision.Reason
                );
                return new ChapterFileDeletionResult(
                    ChapterDeletionFileKind.Upscaled,
                    upscaledPath,
                    MapDeletionDecision(decision.Action),
                    decision.Reason
                );
            }

            if (existed)
            {
                string? cleanupDirectory = Path.GetDirectoryName(upscaledPath);
                if (cleanupDirectory is not null)
                {
                    EmptyDirectoryCleanup.DeleteIfEmpty(
                        cleanupDirectory,
                        logger,
                        roots,
                        session.MarkMutationStarting
                    );
                }
            }

            return new ChapterFileDeletionResult(
                ChapterDeletionFileKind.Upscaled,
                upscaledPath,
                existed
                    ? ChapterFileDeletionStatus.Deleted
                    : ChapterFileDeletionStatus.AlreadyAbsent,
                decision.Reason
            );
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Failed to delete upscaled chapter archive {UpscaledPath} for chapter {ChapterId}. The file was preserved.",
                upscaledPath,
                chapter.Id
            );
            return new ChapterFileDeletionResult(
                ChapterDeletionFileKind.Upscaled,
                upscaledPath,
                ChapterFileDeletionStatus.Failed,
                ex.Message
            );
        }
    }

    private static ChapterFileDeletionStatus MapDeletionDecision(ArchiveMutationDecision action) =>
        action switch
        {
            ArchiveMutationDecision.Refuse or ArchiveMutationDecision.Unavailable =>
                ChapterFileDeletionStatus.PreservedRefused,
            ArchiveMutationDecision.Preserve or ArchiveMutationDecision.NeedsRecovery =>
                ChapterFileDeletionStatus.PreservedForRecovery,
            _ => ChapterFileDeletionStatus.Failed,
        };
}
