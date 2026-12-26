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
    ILogger<ChapterDeletion> logger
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

        Chapter? chapter = await db
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .FirstOrDefaultAsync(c => c.Id == chapterId, cancellationToken)
            .ConfigureAwait(false);
        if (chapter is null)
        {
            return BuildAbsentChapterResult(chapterId, deleteNormal, deleteUpscaled);
        }

        Library? library = chapter.Manga?.Library;
        var files = new List<ChapterFileDeletionResult>();
        bool rowRemoved = false;
        string? error = null;

        bool deleteNormalRequested = deleteNormal && library is not null;
        bool deleteUpscaledRequested = deleteUpscaled && chapter.IsUpscaled && library is not null;
        string?[] roots = library is null ? [] : LibraryMutationValidation.ConfiguredRoots(library);
        ArchiveDecision? upscaledRootDecision = null;
        if (deleteUpscaledRequested)
        {
            upscaledRootDecision = await EvaluateRootAliasPolicyAsync(library!, cancellationToken)
                .ConfigureAwait(false);
        }

        LibraryMutationSession? session = null;
        if (
            library is not null
            && roots.Length > 0
            && (deleteNormalRequested || deleteUpscaledRequested)
        )
        {
            session = await AcquireDeletionSessionAsync(db, library, cancellationToken)
                .ConfigureAwait(false);
        }

        try
        {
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

        Manga? manga = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .FirstOrDefaultAsync(m => m.Id == mangaId, cancellationToken)
            .ConfigureAwait(false);
        if (manga is null)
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

        Library? library = manga.Library;
        List<Chapter> freshChapters = manga.Chapters.ToList();
        HashSet<int> freshChapterIds = freshChapters.Select(chapter => chapter.Id).ToHashSet();
        List<int> staleRequestedChapterIds = requestedChapterIds
            .Where(chapterId => !freshChapterIds.Contains(chapterId))
            .ToList();

        string?[] roots = library is null ? [] : LibraryMutationValidation.ConfiguredRoots(library);
        ArchiveDecision? upscaledRootDecision = null;
        if (
            deleteUpscaled
            && library is not null
            && freshChapters.Any(chapter => chapter.IsUpscaled)
        )
        {
            upscaledRootDecision = await EvaluateRootAliasPolicyAsync(library, cancellationToken)
                .ConfigureAwait(false);
        }

        LibraryMutationSession? session = null;
        if (library is not null && roots.Length > 0 && (deleteNormal || deleteUpscaled))
        {
            session = await AcquireDeletionSessionAsync(db, library, cancellationToken)
                .ConfigureAwait(false);
        }

        var chapterFiles = new List<(int ChapterId, List<ChapterFileDeletionResult> Files)>();
        bool rowRemoved = false;
        string? error = null;
        try
        {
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
                    async token =>
                        !await db
                            .MangaSeries.AsNoTracking()
                            .AnyAsync(m => m.Id == mangaId, token)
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
