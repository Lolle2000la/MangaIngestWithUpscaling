using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.Upscaling;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace MangaIngestWithUpscaling.Services.ChapterManagement;

[RegisterScoped]
public class ChapterDeletion(
    IDbContextFactory<ApplicationDbContext> dbContextFactory,
    IDeletionMarkerManager deletionMarkers,
    ChapterTaskCoordinator chapterTaskCoordinator,
    ILogger<ChapterDeletion> logger,
    IOriginalArchiveIndexCache? originalArchiveIndexCache = null
) : IChapterDeletion
{
    private const string AbsentRowFileReason =
        "the chapter row no longer exists; the archive was preserved because it cannot be attributed to a live chapter row";

    private const string AbsentMangaFileReason =
        "the manga and chapter rows no longer exist; the archive was preserved because it cannot be attributed to a live chapter row";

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
    ) =>
        DeleteMangaAsync(
            manga,
            deleteNormal,
            deleteUpscaled,
            recoverySnapshot: null,
            cancellationToken
        );

    /// <inheritdoc />
    public Task<MangaDeletionResult> DeleteMangaAsync(
        Manga manga,
        bool deleteNormal,
        bool deleteUpscaled,
        MangaDeletionRecoverySnapshot? recoverySnapshot,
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
                    recoverySnapshot,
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
        // needed; every row decision (file paths, roots) is made against the fresh load under
        // the gate below, so a concurrent rename/merge cannot move the files out from under this
        // flow between the pre-load and the gate acquisition.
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

        // Acquire the library gate FIRST when file deletion is needed, so the fresh row reload
        // and the file paths are all decided under the held gate. A publish (which needs the same
        // gate) therefore cannot slip between the guard and the deletion.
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
        IDisposable? chapterMarkerScope = null;
        bool chapterMarkerComplete = false;

        try
        {
            // Fresh reload under the (possibly held) gate. Even without a session the row is
            // reloaded fresh so the file paths reflect the committed state.
            Chapter? chapter = await db
                .Chapters.AsNoTracking()
                .Include(c => c.Manga)
                    .ThenInclude(m => m.Library)
                .FirstOrDefaultAsync(c => c.Id == chapterId, cancellationToken)
                .ConfigureAwait(false);
            if (chapter is null)
            {
                // The row vanished between the pre-load and the gate. The absent-row path does
                // not hold the gate, so the session is disposed before it runs to release the
                // held gate first.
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

            // Mark the chapter with an in-process deletion marker scope before any file deletion
            // or row removal (single-process assumption: the marker lives in this process only).
            // The marker (and the publish guard that reads it) is what keeps a concurrent publish
            // from recreating files for a chapter being deleted; the finally below disposes it
            // while the gate is still held only when the deletion verified complete, and retains
            // it otherwise. The scope cannot fail: it is in-memory.
            chapterMarkerScope = library is null
                ? null
                : deletionMarkers.BeginChapterDeletion(
                    chapter.Manga?.Id ?? chapter.MangaId,
                    chapterId,
                    library.Id
                );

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

            // The deletion is only verified complete when the row was removed and every
            // requested file is confirmed deleted or already absent. Anything else (a refused or
            // failed file, a surviving row, or an exception thrown before this point) leaves
            // chapterMarkerComplete false so the finally below retains the inline marker.
            chapterMarkerComplete =
                rowRemoved
                && files.All(file =>
                    file.Status
                        is ChapterFileDeletionStatus.Deleted
                            or ChapterFileDeletionStatus.AlreadyAbsent
                );
        }
        finally
        {
            // The in-process marker scope is disposed BEFORE the library session is released, so
            // the marker is cleared while the gate is still held (matching the old durable-marker
            // ordering: publish stays blocked until the gate itself is released). The scope is
            // only disposed when the deletion verified complete; an incomplete, refused or failed
            // inline deletion keeps the marker (publish/rename/merge stay blocked) until the
            // process restarts — inline deletion has no durable marker to recover through.
            if (chapterMarkerScope is not null)
            {
                if (chapterMarkerComplete)
                {
                    chapterMarkerScope.Dispose();
                }
                else
                {
                    logger.LogWarning(
                        "Chapter {ChapterId} deletion did not verify the row removed and every requested file absent; the in-process deletion marker is retained until the process restarts.",
                        chapterId
                    );
                }
            }

            if (session is not null)
            {
                await session.DisposeAsync().ConfigureAwait(false);
            }
        }

        return new ChapterDeletionResult(chapterId, rowRemoved, files, error);
    }

    /// <summary>
    ///     Resolves an already-absent chapter row: the existing preserve-the-files behaviour
    ///     stands — no file is deleted for an absent row because it cannot be attributed to a
    ///     live chapter row. Inline chapter deletion markers are process-local and die with the
    ///     process, so a crash interrupted deletion leaves nothing to recover here; recovery relies
    ///     on the orphan scan/user retry instead.
    /// </summary>
    private async Task<ChapterDeletionResult> ResolveAbsentChapterAsync(
        ApplicationDbContext db,
        int chapterId,
        bool deleteNormal,
        bool deleteUpscaled,
        CancellationToken cancellationToken
    ) => BuildAbsentChapterResult(chapterId, deleteNormal, deleteUpscaled);

    /// <summary>
    ///     Resolves an already-absent manga row. With no recovery snapshot the existing
    ///     preserve-the-files behaviour stands. With a snapshot (carried by the persisted
    ///     DeleteMangaTask payload — the source of truth, not a marker table) the flagged file
    ///     deletion is finished from the captured file identities under the snapshot library's
    ///     roots and any surviving chapter rows of the manga are removed. The caller must not hold
    ///     the library mutation gate here: the recovery re-acquires it.
    /// </summary>
    private async Task<MangaDeletionResult> ResolveAbsentMangaAsync(
        ApplicationDbContext db,
        int mangaId,
        int[] requestedChapterIds,
        bool deleteNormal,
        bool deleteUpscaled,
        MangaDeletionRecoverySnapshot? recoverySnapshot,
        CancellationToken cancellationToken
    )
    {
        if (recoverySnapshot is null)
        {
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

        return await RecoverMangaFromSnapshotAsync(
                db,
                mangaId,
                recoverySnapshot,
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

        // The pre-load only identifies the chapter and whether a library mutation session is
        // needed; every row decision (the IsUpscaled flag, file paths, roots) is made against the
        // fresh reload under the gate below, so a concurrent rename/merge cannot move the files
        // out from under this flow between the pre-load and the gate acquisition.
        Chapter? preloadedChapter = await db
            .Chapters.AsNoTracking()
            .Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .FirstOrDefaultAsync(c => c.Id == chapterId, cancellationToken)
            .ConfigureAwait(false);
        if (preloadedChapter is null)
        {
            return BuildAbsentUpscaledRowResult(chapterId);
        }

        Library? preloadedLibrary = preloadedChapter.Manga?.Library;

        // Coordinate chapter-scoped tasks before any file deletion or gate acquisition, the same
        // as DeleteChapter/DeleteManga: a queued upscale writing this chapter's archive must not
        // race the deletion. Best-effort: the coordinator never blocks the deletion.
        await chapterTaskCoordinator
            .CancelChapterTasksAsync([chapterId], cancellationToken)
            .ConfigureAwait(false);

        // Acquire the library gate FIRST when a library is known, so the fresh row reload and
        // every decision (flag, paths, roots) run under the held gate. A publish/rename/merge
        // (which need the same gate) therefore cannot slip between the guard and the deletion.
        // Without a library there is nothing to gate; the fresh reload still runs so the
        // decisions reflect the committed state.
        LibraryMutationSession? session = preloadedLibrary is null
            ? null
            : await AcquireDeletionSessionAsync(db, preloadedLibrary, cancellationToken)
                .ConfigureAwait(false);

        // Transient in-process deletion marker scope for the file deletion/flag clear below.
        // Unlike full chapter deletion (which retains the marker on an incomplete attempt because
        // the row is gone and there is no durable marker to recover through), this flow KEEPS the
        // chapter row — it stays upscaled-eligible — so the marker is always disposed in the
        // finally, including on refusal/failure, instead of being retained. The scope cannot
        // fail: it is in-memory.
        IDisposable? chapterMarkerScope = null;

        try
        {
            // Fresh reload under the (possibly held) gate: tracked, so the flag clear below
            // saves this entity. Even without a session the row is reloaded fresh so the
            // decisions reflect the committed state.
            Chapter? chapter = await db
                .Chapters.Include(c => c.Manga)
                    .ThenInclude(m => m.Library)
                .FirstOrDefaultAsync(c => c.Id == chapterId, cancellationToken)
                .ConfigureAwait(false);
            if (chapter is null)
            {
                return BuildAbsentUpscaledRowResult(chapterId);
            }

            if (!chapter.IsUpscaled)
            {
                // A chapter that is not marked upscaled can still carry stale per-page rows or sync
                // state (e.g. a transition that failed halfway through). There is no archive for this
                // metadata to describe, so clear it here instead of leaving it behind. A cleanup
                // failure must not fail the deletion: the rows self-heal on the chapter's next sync.
                try
                {
                    await ChapterUpscaleMetadataPersistence
                        .ClearChapterRowsAsync(db, chapterId, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(
                        ex,
                        "Chapter {ChapterId} is not marked as upscaled, but clearing its stale per-page metadata rows failed.",
                        chapterId
                    );
                }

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

            // Fail closed on a root-set change while the gate wait was pending: the session's
            // batch covers the roots captured from the PRE-LOADED library, but the fresh reload
            // above may have moved the chapter to a different library or the library's configured
            // roots may have changed while this flow waited for the exclusive gate. Deleting
            // under roots the held gate does not cover would mutate files outside the gated
            // root set, so refuse and preserve instead.
            if (
                session is not null
                && !LibraryMutationValidation.ConfiguredRoots(library).All(session.CoversRoot)
            )
            {
                string reason =
                    "the chapter's library or its configured roots changed while waiting for the library mutation gate; the held session does not cover the fresh roots";
                logger.LogError(
                    "Refusing to delete upscaled chapter archive for chapter {ChapterId}: {Reason}. The file was preserved.",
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

            // The fresh upscaled chapter with a library is about to be deleted: mark it with an
            // in-process deletion marker scope while the gate is held, so the publish/rename/merge
            // guards see the deletion for its duration. Single-process assumption: the marker
            // lives in this process only. Unlike DeleteChapter, the finally below disposes the
            // scope on EVERY outcome (success, refusal and failure alike) instead of retaining
            // it: the chapter row is kept by this flow and stays upscaled-eligible, so there is
            // no incomplete-deletion state to keep blocked.
            chapterMarkerScope = deletionMarkers.BeginChapterDeletion(
                chapter.Manga?.Id ?? chapter.MangaId,
                chapterId,
                library.Id
            );

            string?[] roots = LibraryMutationValidation.ConfiguredRoots(library);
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
                // The chapter is no longer marked upscaled: the per-page rows and the sync state
                // described the archive that was just deleted, so they go with it. This runs on
                // the short-lived context above — the scoped metadata service must not enter this
                // flow, whose context is shared with whatever else the circuit is doing. A
                // cleanup failure must not fail the deletion: the file is gone and the flag is
                // cleared, and the rows self-heal on the chapter's next sync or re-upscale.
                try
                {
                    await ChapterUpscaleMetadataPersistence
                        .ClearChapterRowsAsync(db, chapterId, cancellationToken)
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
                        "Deleted upscaled chapter archive {UpscaledPath} for chapter {ChapterId} and cleared IsUpscaled, but failed to clear its per-page metadata rows.",
                        upscaledPath,
                        chapterId
                    );
                }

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
            // The transient marker scope is disposed BEFORE the session is released, so the
            // marker clears while the gate is still held (publish stays blocked until the gate
            // itself is released). Unlike DeleteChapter, it is disposed on every outcome — the
            // chapter row survives this flow and stays upscaled-eligible, so a refused or failed
            // attempt must not keep the guards blocked.
            chapterMarkerScope?.Dispose();

            if (session is not null)
            {
                await session.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    ///     Builds the fail-closed result for an upscaled-archive deletion whose chapter row is
    ///     absent: the archive is preserved because it cannot be attributed to a live chapter row.
    /// </summary>
    private UpscaledFileDeletionResult BuildAbsentUpscaledRowResult(int chapterId)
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

    private async Task<MangaDeletionResult> DeleteMangaCoreAsync(
        int mangaId,
        int[] requestedChapterIds,
        bool deleteNormal,
        bool deleteUpscaled,
        MangaDeletionRecoverySnapshot? recoverySnapshot,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        await using ApplicationDbContext db = await dbContextFactory
            .CreateDbContextAsync(cancellationToken)
            .ConfigureAwait(false);

        // The pre-load only identifies the manga's library and its chapters (to coordinate the
        // chapter tasks and whether a library mutation session is needed); every row decision
        // (file paths, roots) is made against the fresh load under the gate below, so a
        // concurrent rename/merge cannot move the files out from under this flow between the
        // pre-load and the gate acquisition.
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
                    recoverySnapshot,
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

        // Acquire the library gate FIRST when file deletion is needed, so the fresh row reload
        // and the file paths are all decided under the held gate. A publish (which needs the same
        // gate) therefore cannot slip between the guard and the deletion.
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
            // reloaded fresh so the file paths reflect the committed state.
            Manga? manga = await db
                .MangaSeries.AsNoTracking()
                .Include(m => m.Library)
                .Include(m => m.Chapters)
                .FirstOrDefaultAsync(m => m.Id == mangaId, cancellationToken)
                .ConfigureAwait(false);
            if (manga is null)
            {
                // The row vanished between the pre-load and the gate. Recovery re-acquires the
                // gate, so the session is disposed before the absent-row/recovery logic runs to
                // avoid deadlocking against the held gate.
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
                        recoverySnapshot,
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
                    // between the fresh load and the save) means the removal did not finish.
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
    ///     Snapshot-recovery mode for a manga deletion whose manga row is already gone: the file
    ///     identities captured in the DeleteMangaTask payload (the source of truth, not a marker
    ///     table) finish the flagged file deletion under the snapshot library's roots and remove
    ///     any surviving chapter rows of the manga.
    /// </summary>
    private async Task<MangaDeletionResult> RecoverMangaFromSnapshotAsync(
        ApplicationDbContext db,
        int mangaId,
        MangaDeletionRecoverySnapshot recoverySnapshot,
        bool deleteNormal,
        bool deleteUpscaled,
        CancellationToken cancellationToken
    )
    {
        // The manga row is already gone; remove any chapter rows whose foreign key still points
        // at it (for example when the database does not enforce the cascade) so the deletion is
        // verified complete. Chapters that legitimately moved to another manga are not touched:
        // only rows whose MangaId is the deleted manga are removed. The removal is verified with
        // a fresh query; a failure returns false with an error instead of throwing. Every return
        // path of the recovery runs it, so RowRemoved only reports true when no chapter row of
        // the manga survived.
        async Task<(bool RowsRemoved, string? Error)> RemoveSurvivingChapterRowsAsync()
        {
            List<Chapter> survivingChapters = await db
                .Chapters.Where(c => c.MangaId == mangaId)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            if (survivingChapters.Count == 0)
            {
                return (true, null);
            }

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
                    string reason =
                        "chapter rows of the deleted manga remained after the row removal was saved";
                    logger.LogWarning(
                        "Deletion recovery snapshot for manga {MangaId}: {Reason}",
                        mangaId,
                        reason
                    );
                    return (false, reason);
                }

                return (true, null);
            }
            catch (Exception ex)
            {
                logger.LogWarning(
                    ex,
                    "Could not remove surviving chapter rows of deleted manga {MangaId} during deletion recovery snapshot recovery.",
                    mangaId
                );
                return (false, "the surviving chapter rows could not be removed");
            }
        }

        if (recoverySnapshot.Chapters.Count == 0)
        {
            // The manga row is already gone and no chapter files are known: nothing can be
            // deleted, an idempotent completion — but any surviving chapter rows of the manga
            // are still removed so the deletion is verified complete.
            (bool emptyRowsRemoved, string? emptyRowsError) =
                await RemoveSurvivingChapterRowsAsync().ConfigureAwait(false);
            return new MangaDeletionResult(mangaId, emptyRowsRemoved, [], emptyRowsError);
        }

        logger.LogWarning(
            "Recovering deletion of manga {MangaId} from the DeleteMangaTask payload snapshot: the manga row is already absent; finishing the flagged file deletion under the snapshot library's roots.",
            mangaId
        );

        var chapterResults = new List<ChapterDeletionResult>();
        var errors = new List<string>();

        Library? library = await db
            .Libraries.AsNoTracking()
            .FirstOrDefaultAsync(l => l.Id == recoverySnapshot.LibraryId, cancellationToken)
            .ConfigureAwait(false);
        if (library is null)
        {
            // Fail closed: without the snapshot library there are no configured roots to resolve
            // the flagged files under, so no file is touched and every snapshot entry reports its
            // requested file kinds as preserved.
            string reason =
                $"the recovery snapshot's library {recoverySnapshot.LibraryId} no longer exists, so the flagged files cannot be resolved under a configured root";
            errors.Add(reason);
            logger.LogError(
                "Deletion recovery snapshot for manga {MangaId}: no file was deleted. {Reason}",
                mangaId,
                reason
            );
            foreach (MangaDeletionRecoveryChapter entry in recoverySnapshot.Chapters)
            {
                var files = new List<ChapterFileDeletionResult>();
                if (deleteNormal)
                {
                    files.Add(
                        new ChapterFileDeletionResult(
                            ChapterDeletionFileKind.Normal,
                            null,
                            ChapterFileDeletionStatus.PreservedRefused,
                            reason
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
                            reason
                        )
                    );
                }

                chapterResults.Add(
                    new ChapterDeletionResult(entry.ChapterId, RowRemoved: true, files, null)
                );
            }

            // The flagged files could not be resolved, but any surviving chapter rows of the
            // manga are still removed so the row-level state is reported truthfully.
            (bool missingLibraryRowsRemoved, string? missingLibraryRowsError) =
                await RemoveSurvivingChapterRowsAsync().ConfigureAwait(false);
            if (missingLibraryRowsError is not null)
            {
                errors.Add(missingLibraryRowsError);
            }

            string? missingLibraryError =
                errors.Count == 0 ? null : string.Join("; ", errors.Distinct());
            return new MangaDeletionResult(
                mangaId,
                missingLibraryRowsRemoved,
                chapterResults,
                missingLibraryError
            );
        }

        SnapshotRecoveryOutcome outcome = await RecoverSnapshotFilesAsync(
            db,
            library,
            recoverySnapshot.Chapters,
            deleteNormal,
            deleteUpscaled,
            cancellationToken
        );
        if (outcome.Error is string filesError)
        {
            errors.Add(filesError);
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

        (bool survivingRowsRemoved, string? survivingRowsError) =
            await RemoveSurvivingChapterRowsAsync().ConfigureAwait(false);
        if (survivingRowsError is not null)
        {
            errors.Add(survivingRowsError);
        }

        string? error = errors.Count == 0 ? null : string.Join("; ", errors.Distinct());
        return new MangaDeletionResult(mangaId, survivingRowsRemoved, chapterResults, error);
    }

    private readonly record struct SnapshotRecoveryOutcome(
        IReadOnlyList<(
            MangaDeletionRecoveryChapter Entry,
            List<ChapterFileDeletionResult> Files
        )> PerEntry,
        string? Error
    );

    /// <summary>
    ///     Deletes the flagged snapshot files under the snapshot library's roots through a fresh
    ///     deletion session, reusing the same safe session/gate protocol as the live deletion.
    ///     Recovery mode resolves snapshot paths (not live rows): the rows are gone, so the
    ///     boundary runs in distinct-from-recorded-originals mode and the snapshot itself
    ///     attributes each file to its chapter. Fail closed on refusals: the error is reported and
    ///     the files are preserved.
    /// </summary>
    private async Task<SnapshotRecoveryOutcome> RecoverSnapshotFilesAsync(
        ApplicationDbContext db,
        Library library,
        IReadOnlyList<MangaDeletionRecoveryChapter> snapshot,
        bool deleteNormal,
        bool deleteUpscaled,
        CancellationToken cancellationToken
    )
    {
        string?[] roots = LibraryMutationValidation.ConfiguredRoots(library);
        if (roots.Length == 0)
        {
            // No configured root: no file can exist under one, so the flagged files are already
            // absent.
            return new SnapshotRecoveryOutcome(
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
        if (deleteUpscaled && snapshot.Any(entry => entry.IsUpscaled))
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
                "Deletion recovery snapshot for library {LibraryId}: no file was deleted. {Reason}",
                library.Id,
                reason
            );
            return new SnapshotRecoveryOutcome(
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
            new List<(MangaDeletionRecoveryChapter Entry, List<ChapterFileDeletionResult> Files)>();
        try
        {
            foreach (MangaDeletionRecoveryChapter entry in snapshot)
            {
                var files = new List<ChapterFileDeletionResult>();
                if (deleteNormal && !string.IsNullOrWhiteSpace(library.NotUpscaledLibraryPath))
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
                    deleteUpscaled
                    && entry.IsUpscaled
                    && !string.IsNullOrWhiteSpace(library.UpscaledLibraryPath)
                )
                {
                    if (upscaledRootRefusal is string refusal)
                    {
                        logger.LogError(
                            "Refusing recovery deletion of the upscaled archive for chapter {ChapterId}: {Reason}. The file was preserved.",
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
                return new SnapshotRecoveryOutcome(perEntry, null);
            }

            const string error =
                "one or more flagged files could not be deleted or were refused during deletion recovery snapshot recovery";
            logger.LogError(
                "Deletion recovery snapshot for the manga deletion did not complete: {Error}",
                error
            );
            return new SnapshotRecoveryOutcome(perEntry, error);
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
        MangaDeletionRecoveryChapter entry,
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
                "Refusing recovery deletion of the {Kind} archive for chapter {ChapterId}: {Error}. The file was preserved.",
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
                "Failed to delete the {Kind} archive {Path} during deletion recovery snapshot recovery for chapter {ChapterId}.",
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
                snapshot: originalArchiveIndexCache?.TryGetCurrent(library),
                freshOriginalsLoader: token =>
                    originalArchiveIndexCache is not null
                        ? originalArchiveIndexCache.GetOrLoadAsync(db, library, token)
                        : OriginalArchiveIndex.LoadForLibraryAsync(db, library, token),
                logger,
                cancellationToken,
                reuseValidatedSnapshot: originalArchiveIndexCache is not null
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
