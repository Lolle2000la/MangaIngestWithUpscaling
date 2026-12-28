using System.Data;
using System.Linq.Expressions;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.ChapterManagement;
using MangaIngestWithUpscaling.Services.ChapterMerging;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging.Abstractions;

namespace MangaIngestWithUpscaling.Services.MangaManagement;

[RegisterScoped]
public class MangaLibraryMover(
    ILogger<MangaLibraryMover> logger,
    ApplicationDbContext dbContext,
    ITaskQueue taskQueue,
    IFileSystem fileSystem,
    IChapterMergePostCommitRecoveryService? postCommitRecoveryService = null,
    IDbContextFactory<ApplicationDbContext>? dbContextFactory = null,
    UnifiedTaskScheduler? taskScheduler = null
) : IMangaLibraryMover
{
    /// <summary>
    ///     Deterministic test seam invoked after every chapter file move completed and before the
    ///     database save batch/revalidation runs. Tests use it to simulate an external row change
    ///     between the file moves and the guarded save.
    /// </summary>
    internal Func<CancellationToken, Task>? BeforeDatabaseMutationForTests { get; set; }

    /// <summary>
    ///     Creates a fresh context for correctness-critical row validation and guarded writes.
    ///     Returns null when neither a supplied factory nor the current context's options can create
    ///     one, so callers fail closed instead of silently using the shared circuit context.
    /// </summary>
    private ApplicationDbContext? TryCreateFreshContext()
    {
        if (dbContextFactory is not null)
        {
            try
            {
                return dbContextFactory.CreateDbContext();
            }
            catch
            {
                // Fall through to the options-based helper.
            }
        }

        return ChapterMergePendingRecovery.TryCreateFreshDbContext(dbContext);
    }

    private async Task<OriginalArchiveIndex> LoadFreshOriginalArchiveIndexAsync(
        Library library,
        CancellationToken cancellationToken
    )
    {
        await using ApplicationDbContext? freshContext = TryCreateFreshContext();
        return freshContext is null
            ? await OriginalArchiveIndex.LoadForLibraryAsync(null!, library, cancellationToken)
            : await OriginalArchiveIndex.LoadForLibraryAsync(
                freshContext,
                library,
                cancellationToken
            );
    }

    private async Task<ChapterMergePendingRecoverySummary> RecoverPendingMergeJournalsFreshContextAsync(
        Library library,
        CancellationToken cancellationToken
    )
    {
        await using ApplicationDbContext? recoveryContext = TryCreateFreshContext();
        if (recoveryContext is null)
        {
            return new ChapterMergePendingRecoverySummary(
                false,
                true,
                [],
                "a fresh database context is unavailable for pending merge/revert journal recovery"
            );
        }

        return await ChapterMergePendingRecovery.RecoverLibraryAsync(
            recoveryContext,
            library,
            logger,
            cancellationToken,
            postCommitRecoveryService is null ? null : postCommitRecoveryService.HandleAsync
        );
    }

    public async Task MoveMangaAsync(
        Manga manga,
        Library targetLibrary,
        CancellationToken cancellationToken = default
    )
    {
        // A manga library change is very close to a rename in how it is handled.
        // But it is a bit simpler because we don't need to change any metadata.

        if (manga.LibraryId == targetLibrary.Id)
        {
            // The manga is already in the target library. Nothing to do.
            return;
        }

        // Preempt cancellable tasks overlapping this manga when the unified scheduler is
        // available. Existing DB/filesystem gates remain the authoritative barrier.
        using IDisposable? schedulerLease = taskScheduler is not null
            ? await taskScheduler.AcquireExclusiveOrPreemptAsync(
                [TaskLockRequest.Manga(manga.Id, TaskLockMode.Exclusive)],
                $"Moving manga {manga.Id} to library {targetLibrary.Id}",
                cancellationToken: cancellationToken
            )
            : null;

        // first, let's load the chapters and the library if they are not already loaded.
        if (!dbContext.Entry(manga).Collection(m => m.Chapters).IsLoaded)
        {
            await dbContext.Entry(manga).Collection(m => m.Chapters).LoadAsync(cancellationToken);
        }

        if (!dbContext.Entry(manga).Reference(m => m.Library).IsLoaded)
        {
            await dbContext.Entry(manga).Reference(m => m.Library).LoadAsync(cancellationToken);
        }

        // We should keep the old library for later use.
        var oldLibrary = manga.Library;
        if (oldLibrary is null)
        {
            logger.LogError(
                "Refusing to move manga {MangaId} ({PrimaryTitle}) to library {TargetLibraryId}: the source library is not available. No files or database rows were changed.",
                manga.Id,
                manga.PrimaryTitle,
                targetLibrary.Id
            );
            throw new InvalidOperationException(
                $"Refusing to move manga {manga.Id} ({manga.PrimaryTitle}): the source library is not available."
            );
        }

        // Refresh both library navigations from fresh rows so a stale tracked Library object after
        // another process changed its roots cannot resolve files from an old path.
        if (
            !await RefreshLibraryFromFreshAsync(oldLibrary, cancellationToken)
            || !await RefreshLibraryFromFreshAsync(targetLibrary, cancellationToken)
        )
        {
            logger.LogError(
                "Refusing to move manga {MangaId} ({PrimaryTitle}) from library {SourceLibraryId} to library {TargetLibraryId}: a fresh library row could not be loaded. No files or database rows were changed.",
                manga.Id,
                manga.PrimaryTitle,
                oldLibrary.Id,
                targetLibrary.Id
            );
            throw new InvalidOperationException(
                $"Refusing to move manga {manga.Id} ({manga.PrimaryTitle}): a fresh library row could not be loaded."
            );
        }

        // Moving originals between the same or aliased roots could move a file onto itself or write
        // through an upscaled/not-upscaled alias. Refuse before any database or file mutation.
        ArchiveDecision rootDecision = await ArchiveFileSafety.EvaluateLibraryRootAliasesAsync(
            oldLibrary.NotUpscaledLibraryPath,
            targetLibrary.NotUpscaledLibraryPath,
            logger,
            cancellationToken
        );
        if (rootDecision.Action != ArchiveMutationDecision.Proceed)
        {
            logger.LogError(
                "Refusing to move manga {MangaId} ({PrimaryTitle}) from library {SourceLibraryId} to library {TargetLibraryId}: the source and target not-upscaled roots are the same, aliased or unavailable: {Reason}. No files or database rows were changed.",
                manga.Id,
                manga.PrimaryTitle,
                oldLibrary.Id,
                targetLibrary.Id,
                rootDecision.Reason
            );
            throw new InvalidOperationException(
                $"Refusing to move manga {manga.Id} ({manga.PrimaryTitle}): the source and target not-upscaled roots are the same, aliased or unavailable: {rootDecision.Reason}."
            );
        }

        if (!string.IsNullOrWhiteSpace(oldLibrary.UpscaledLibraryPath))
        {
            ArchiveDecision oldRootsDecision =
                await ArchiveFileSafety.EvaluateLibraryRootAliasesAsync(
                    oldLibrary.NotUpscaledLibraryPath,
                    oldLibrary.UpscaledLibraryPath,
                    logger,
                    cancellationToken
                );
            if (oldRootsDecision.Action != ArchiveMutationDecision.Proceed)
            {
                logger.LogError(
                    "Refusing to move manga {MangaId} ({PrimaryTitle}): source library {SourceLibraryId} has equal, aliased or unavailable roots: {Reason}. No files or database rows were changed.",
                    manga.Id,
                    manga.PrimaryTitle,
                    oldLibrary.Id,
                    oldRootsDecision.Reason
                );
                throw new InvalidOperationException(
                    $"Refusing to move manga {manga.Id} ({manga.PrimaryTitle}): source library {oldLibrary.Id} has equal, aliased or unavailable roots: {oldRootsDecision.Reason}."
                );
            }
        }

        if (!string.IsNullOrWhiteSpace(targetLibrary.UpscaledLibraryPath))
        {
            ArchiveDecision targetRootsDecision =
                await ArchiveFileSafety.EvaluateLibraryRootAliasesAsync(
                    targetLibrary.NotUpscaledLibraryPath,
                    targetLibrary.UpscaledLibraryPath,
                    logger,
                    cancellationToken
                );
            if (targetRootsDecision.Action != ArchiveMutationDecision.Proceed)
            {
                logger.LogError(
                    "Refusing to move manga {MangaId} ({PrimaryTitle}): target library {TargetLibraryId} has equal, aliased or unavailable roots: {Reason}. No files or database rows were changed.",
                    manga.Id,
                    manga.PrimaryTitle,
                    targetLibrary.Id,
                    targetRootsDecision.Reason
                );
                throw new InvalidOperationException(
                    $"Refusing to move manga {manga.Id} ({manga.PrimaryTitle}): target library {targetLibrary.Id} has equal, aliased or unavailable roots: {targetRootsDecision.Reason}."
                );
            }
        }

        ChapterMergePendingRecoverySummary oldJournalRecovery = new(false, false, [], null);
        if (
            ChapterMergePendingRecovery.HasPendingJournalInDirectoryScopes(
                ChapterMergePendingRecovery.BuildRelevantJournalScopes(
                    oldLibrary,
                    manga.Chapters,
                    [manga.PrimaryTitle]
                )
            )
        )
        {
            oldJournalRecovery = await RecoverPendingMergeJournalsFreshContextAsync(
                oldLibrary,
                cancellationToken
            );
        }
        if (oldJournalRecovery.NeedsAttention)
        {
            logger.LogError(
                "Refusing to move manga {MangaId} ({PrimaryTitle}): pending merge/revert journal recovery needs attention in the source library ({Reason}). No files or database rows were changed.",
                manga.Id,
                manga.PrimaryTitle,
                oldJournalRecovery.ConflictReason ?? "unresolved journal conflict"
            );
            throw new InvalidOperationException(
                $"Refusing to move manga {manga.Id} ({manga.PrimaryTitle}): pending merge/revert journal recovery needs attention in the source library ({oldJournalRecovery.ConflictReason ?? "unresolved journal conflict"})."
            );
        }

        ChapterMergePendingRecoverySummary targetJournalRecovery = new(false, false, [], null);
        if (
            ChapterMergePendingRecovery.HasPendingJournalInDirectoryScopes(
                ChapterMergePendingRecovery.BuildRelevantJournalScopes(
                    targetLibrary,
                    manga.Chapters,
                    [manga.PrimaryTitle]
                )
            )
        )
        {
            targetJournalRecovery = await RecoverPendingMergeJournalsFreshContextAsync(
                targetLibrary,
                cancellationToken
            );
        }
        if (targetJournalRecovery.NeedsAttention)
        {
            logger.LogError(
                "Refusing to move manga {MangaId} ({PrimaryTitle}): pending merge/revert journal recovery needs attention in the target library ({Reason}). No files or database rows were changed.",
                manga.Id,
                manga.PrimaryTitle,
                targetJournalRecovery.ConflictReason ?? "unresolved journal conflict"
            );
            throw new InvalidOperationException(
                $"Refusing to move manga {manga.Id} ({manga.PrimaryTitle}): pending merge/revert journal recovery needs attention in the target library ({targetJournalRecovery.ConflictReason ?? "unresolved journal conflict"})."
            );
        }

        // Load the protected archive indexes of both libraries optimistically outside any
        // library gate, re-evaluating the refreshed library/manga/chapter rows (resolve runs before
        // the index loads and again after them so tracked rows and the loaded index/stamp cover the
        // same state), path resolution, root alias/equality validation and filesystem existence
        // probes on every bounded retry attempt, then briefly revalidate both indexes under a
        // shared read lease inside the helper. No exclusive planning batch is held across the index
        // load or the evaluation; writers serialize only against the brief post-validation and the
        // later mutation batches.
        OriginalArchivePreflightEvaluation<MovePreflightOutcome> preflight;
        await using (ApplicationDbContext? preflightContext = TryCreateFreshContext())
        {
            preflight = preflightContext is null
                ? OriginalArchivePreflightEvaluation<MovePreflightOutcome>.Failure(
                    OriginalArchiveProtectionPreflight.SessionUnavailableRefusalReason
                )
                : await OriginalArchiveProtectionPreflight.EvaluateManyAsync(
                    preflightContext,
                    async token =>
                    {
                        if (!await ReloadMangaFromFreshAsync(manga, oldLibrary, token))
                        {
                            return Array.Empty<Library>();
                        }

                        if (
                            !await RefreshLibraryFromFreshAsync(oldLibrary, token)
                            || !await RefreshLibraryFromFreshAsync(targetLibrary, token)
                        )
                        {
                            return Array.Empty<Library>();
                        }

                        manga.Library = oldLibrary;
                        return new Library[] { oldLibrary, targetLibrary };
                    },
                    logger,
                    (indexes, token) =>
                        EvaluateMovePreflightAsync(
                            manga,
                            oldLibrary,
                            targetLibrary,
                            indexes,
                            token
                        ),
                    cancellationToken
                );
        }

        if (!preflight.Succeeded || preflight.Value is null)
        {
            string refusalReason = preflight.RefusalReason
                ?? OriginalArchiveProtectionPreflight.SessionUnavailableRefusalReason;
            logger.LogError(
                "Refusing to move manga {MangaId} ({PrimaryTitle}) from library {SourceLibraryId} to library {TargetLibraryId}: the original archive index is incomplete or could not be validated as current ({Reason}). No files or database rows were changed.",
                manga.Id,
                manga.PrimaryTitle,
                oldLibrary.Id,
                targetLibrary.Id,
                refusalReason
            );
            throw new InvalidOperationException(
                $"Refusing to move manga {manga.Id} ({manga.PrimaryTitle}) from library {oldLibrary.Id} to library {targetLibrary.Id}: the original archive index is incomplete or could not be validated as current ({refusalReason})."
            );
        }

        MovePreflightOutcome moveOutcome = preflight.Value;
        if (!moveOutcome.Succeeded)
        {
            LogMovePreflightRefusal(moveOutcome, manga);
            throw new InvalidOperationException(
                $"Refusing to move manga {manga.Id} ({manga.PrimaryTitle}) from library {oldLibrary.Id} to library {targetLibrary.Id}: {moveOutcome.RefusalKind}"
                    + (moveOutcome.RefusalReason is null ? "." : $": {moveOutcome.RefusalReason}.")
            );
        }

        string?[] initialSourceRoots = moveOutcome.SourceRoots;
        string?[] initialTargetRoots = moveOutcome.TargetRoots;
        List<Chapter> freshChapters = moveOutcome.FreshChapters;
        List<ChapterMovePlan> movePlan = moveOutcome.MovePlan;
        string targetNotUpscaledLibraryPath = moveOutcome.TargetNotUpscaledLibraryPath;
        string? targetUpscaledLibraryPath = moveOutcome.TargetUpscaledLibraryPath;
        OriginalArchiveIndex sourceOriginals = preflight.Indexes[moveOutcome.SourceLibraryId];
        OriginalArchiveIndex targetOriginals = preflight.Indexes[moveOutcome.TargetLibraryId];

        const string sourceOriginalsSlot = "mover-source-originals";
        const string targetOriginalsSlot = "mover-target-originals";
        var indexWorkspace = new LibraryIndexWorkspace();

        // Seed the operation-scoped workspace with independent clones of the validated preflight
        // snapshots. The boundary invalidates the protected-parameter instances it is handed after
        // every move, so the stored snapshots must not share identity with them; the clones keep
        // the same version baseline while surviving the boundary's invalidation.
        indexWorkspace.Seed(
            sourceOriginalsSlot,
            LibraryRootSet.Create(initialSourceRoots),
            sourceOriginals.Clone()
        );
        indexWorkspace.Seed(
            targetOriginalsSlot,
            LibraryRootSet.Create(initialTargetRoots),
            targetOriginals.Clone()
        );

        // Create the target series directories under the target library's mutation gate only after
        // fresh validation, marking the mutation before the first directory write. The session is
        // released before the first boundary move so the boundary can acquire its own batch.
        if (
            !await EnsureTargetDirectoriesUnderGateAsync(
                targetLibrary,
                targetNotUpscaledLibraryPath,
                targetUpscaledLibraryPath,
                indexWorkspace,
                targetOriginalsSlot,
                cancellationToken
            )
        )
        {
            logger.LogError(
                "Refusing to move manga {MangaId} ({PrimaryTitle}) to library {TargetLibraryId}: a validated library mutation session could not create the target series directories. No files or database rows were changed.",
                manga.Id,
                manga.PrimaryTitle,
                targetLibrary.Id
            );
            throw new InvalidOperationException(
                $"Refusing to move manga {manga.Id} ({manga.PrimaryTitle}) to library {targetLibrary.Id}: a validated library mutation session could not create the target series directories."
            );
        }

        // The directory gate may have waited for a writer. Re-read both libraries from fresh rows
        // and refuse if any configured root changed while waiting, so files are never moved using a
        // stale root path resolved before the wait.
        if (
            !await RefreshLibraryFromFreshAsync(oldLibrary, cancellationToken)
            || !await RefreshLibraryFromFreshAsync(targetLibrary, cancellationToken)
        )
        {
            logger.LogError(
                "Refusing to move manga {MangaId} ({PrimaryTitle}) to library {TargetLibraryId}: a fresh library row could not be loaded while waiting for the library mutation gate. No files or database rows were changed.",
                manga.Id,
                manga.PrimaryTitle,
                targetLibrary.Id
            );
            throw new InvalidOperationException(
                $"Refusing to move manga {manga.Id} ({manga.PrimaryTitle}) to library {targetLibrary.Id}: a fresh library row could not be loaded."
            );
        }

        if (
            !LibraryMutationValidation
                .ConfiguredRoots(oldLibrary)
                .SequenceEqual(initialSourceRoots, StringComparer.Ordinal)
            || !LibraryMutationValidation
                .ConfiguredRoots(targetLibrary)
                .SequenceEqual(initialTargetRoots, StringComparer.Ordinal)
        )
        {
            logger.LogError(
                "Refusing to move manga {MangaId} ({PrimaryTitle}) to library {TargetLibraryId} because a library root changed while waiting for the library mutation gate. No files or database rows were changed.",
                manga.Id,
                manga.PrimaryTitle,
                targetLibrary.Id
            );
            throw new InvalidOperationException(
                $"Refusing to move manga {manga.Id} ({manga.PrimaryTitle}) to library {targetLibrary.Id}: a library root changed while waiting for the library mutation gate."
            );
        }

        if (
            !await AreMovePlanRowsCurrentAsync(
                manga.Id,
                oldLibrary.Id,
                moveOutcome.PrimaryTitle,
                movePlan,
                cancellationToken
            )
        )
        {
            logger.LogError(
                "Refusing to move manga {MangaId} ({PrimaryTitle}) to library {TargetLibraryId}: the chapter rows changed while waiting for the library mutation gate. No files or database rows were changed.",
                manga.Id,
                manga.PrimaryTitle,
                targetLibrary.Id
            );
            throw new InvalidOperationException(
                $"Refusing to move manga {manga.Id} ({manga.PrimaryTitle}) to library {targetLibrary.Id}: the chapter rows changed while waiting for the library mutation gate."
            );
        }

        // Perform every file move before touching the database. Each move runs through the guarded
        // cross-root original boundary (source proven this chapter's own original under the source
        // library root, target proven distinct from every original under the target library root,
        // never overwriting, verified after the move). The boundary invalidates the indexes it
        // evaluates with, so the workspace hands out clones and both slots are settled after every
        // committed move: the source slot keeps its entries (the database rows are unchanged until
        // the final save, exactly like a fresh reload would observe) and the target slot folds in
        // the chapter's moved path as an O(changed chapter) delta. The underlying loaders only run
        // when a slot was dropped, and then reload the complete index from the still-unchanged
        // database and fold in the targets already moved. On any failure attempt to move
        // already-moved files back to their source paths and abort, preserving both sides.
        var attemptedMoves = new List<ChapterMovePlan>();
        var movedTargetEntries = new List<OriginalArchiveEntry>();
        var sourceDirectoriesToClean = new List<string>();
        FreshOriginalArchiveIndexLoader freshSourceOriginalsLoader =
            indexWorkspace.CreateFreshLoaderAdapter(
                sourceOriginalsSlot,
                LibraryRootSet.Create(LibraryMutationValidation.ConfiguredRoots(oldLibrary)),
                ct => LoadFreshOriginalArchiveIndexAsync(oldLibrary, ct)
            );
        FreshOriginalArchiveIndexLoader freshTargetOriginalsLoader =
            indexWorkspace.CreateFreshLoaderAdapter(
                targetOriginalsSlot,
                LibraryRootSet.Create(LibraryMutationValidation.ConfiguredRoots(targetLibrary)),
                ct =>
                    ReloadTargetOriginalsWithMovedEntriesAsync(
                        targetLibrary,
                        movedTargetEntries,
                        ct
                    )
            );
        try
        {
            foreach (ChapterMovePlan plan in movePlan)
            {
                // Record the plan as attempted before invoking the boundary: a boundary Preserve
                // or exception may leave the file moved (or in an ambiguous state), so rollback
                // must consider it. RollBackMovesAsync skips a plan whose source still exists and
                // whose target is absent (it was never moved).
                attemptedMoves.Add(plan);
                ArchiveDecision moveDecision =
                    await ArchiveMutationBoundary.MoveOwnedOriginalFileAsync(
                        fileSystem,
                        plan.SourcePath,
                        plan.TargetPath,
                        oldLibrary.NotUpscaledLibraryPath,
                        targetLibrary.NotUpscaledLibraryPath,
                        logger,
                        sourceOriginals,
                        targetOriginals,
                        plan.Chapter.Id,
                        cancellationToken,
                        freshSourceOriginalsLoader: freshSourceOriginalsLoader,
                        freshTargetOriginalsLoader: freshTargetOriginalsLoader
                    );
                if (moveDecision.Action != ArchiveMutationDecision.Proceed)
                {
                    throw new InvalidOperationException(
                        $"Could not move chapter '{plan.Chapter.FileName}' from '{plan.SourcePath}' to '{plan.TargetPath}': {moveDecision.Reason}"
                    );
                }

                movedTargetEntries.Add(new OriginalArchiveEntry(plan.Chapter.Id, plan.TargetPath));
                sourceDirectoriesToClean.Add(Path.GetDirectoryName(plan.SourcePath)!);

                // Settle both slots under ONE validation batch over the union of both libraries'
                // configured roots, so no publication can land between the two verifications. The
                // committed move published exactly one mutation over the two not-upscaled roots;
                // every other captured gate key must be unchanged. Any deviation drops the slot
                // and aborts through the rollback path below (fail closed).
                string[] settleRoots = LibraryMutationValidation
                    .ConfiguredRoots(oldLibrary)
                    .Concat(LibraryMutationValidation.ConfiguredRoots(targetLibrary))
                    .Where(root => !string.IsNullOrWhiteSpace(root))
                    .Select(root => root!)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                bool sourceSettled;
                bool targetSettled;
                await using (
                    LibraryMutationBatch settleBatch =
                        await LibraryArchiveMutationGate.AcquireBatchAsync(
                            settleRoots,
                            cancellationToken
                        )
                )
                {
                    sourceSettled = await indexWorkspace.SettleAsync(
                        sourceOriginalsSlot,
                        LibraryRootSet.Create([oldLibrary.NotUpscaledLibraryPath]),
                        null,
                        settleBatch,
                        cancellationToken
                    );
                    targetSettled = await indexWorkspace.SettleAsync(
                        targetOriginalsSlot,
                        LibraryRootSet.Create([targetLibrary.NotUpscaledLibraryPath]),
                        index => index.TryAddChapterPaths(plan.Chapter.Id, [plan.TargetPath]),
                        settleBatch,
                        cancellationToken
                    );
                }

                if (!sourceSettled || !targetSettled)
                {
                    throw new InvalidOperationException(
                        $"Could not settle the source/target original-archive snapshots after moving chapter '{plan.Chapter.FileName}': the library mutation versions changed in an unexpected way. No further moves will run."
                    );
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Failed to move manga {MangaId} ({PrimaryTitle}) to library {TargetLibraryId}. Restoring {MovedCount} attempted chapter file(s) and leaving the database unchanged.",
                manga.Id,
                manga.PrimaryTitle,
                targetLibrary.Id,
                attemptedMoves.Count
            );
            await RollBackMovesAsync(attemptedMoves, oldLibrary, targetLibrary);
            throw new InvalidOperationException(
                $"Failed to move manga {manga.Id} ({manga.PrimaryTitle}) to library {targetLibrary.Id}: {ex.Message}",
                ex
            );
        }

        // All file moves succeeded; now update the database once through a dedicated fresh write
        // context under a held library mutation batch. Immediately before saving, the fresh rows
        // are revalidated against the plan and guarded conditional updates ensure a concurrent
        // external row change cannot be overwritten. The mutation version is published only after
        // the transaction commits, while the batch still holds both libraries' gates. On any
        // failure the moved files are rolled back and the original failure is surfaced; the caller
        // graph is only updated (cleanly) after a successful commit.
        string?[] graphRoots = LibraryGraphMutationVersioning.ConfiguredRoots(
            oldLibrary,
            targetLibrary
        );

        bool databaseCommitted = false;
        try
        {
            if (BeforeDatabaseMutationForTests is not null)
            {
                await BeforeDatabaseMutationForTests(cancellationToken);
            }

            await SaveMoveToDatabaseAsync(
                manga,
                oldLibrary,
                targetLibrary,
                moveOutcome.PrimaryTitle,
                initialSourceRoots,
                initialTargetRoots,
                movePlan,
                graphRoots,
                cancellationToken,
                () => databaseCommitted = true
            );
        }
        catch (Exception ex)
        {
            if (databaseCommitted)
            {
                // The database transaction committed before the failure (for example a post-commit
                // version publication or batch disposal); rolling the moved files back would
                // desynchronise them from the committed rows, so keep the committed state.
                logger.LogError(
                    ex,
                    "The library move of manga {MangaId} ({PrimaryTitle}) to library {TargetLibraryId} committed in the database but a post-commit step failed. Keeping the moved files and committed rows.",
                    manga.Id,
                    manga.PrimaryTitle,
                    targetLibrary.Id
                );
            }
            else
            {
                logger.LogError(
                    ex,
                    "Failed to save the database changes for moving manga {MangaId} ({PrimaryTitle}) to library {TargetLibraryId}. Restoring {MovedCount} moved chapter file(s) and leaving the row in source library {SourceLibraryId}.",
                    manga.Id,
                    manga.PrimaryTitle,
                    targetLibrary.Id,
                    attemptedMoves.Count,
                    oldLibrary.Id
                );
                await RollBackMovesAsync(attemptedMoves, oldLibrary, targetLibrary);
                throw new InvalidOperationException(
                    $"Failed to save the database changes for moving manga {manga.Id} ({manga.PrimaryTitle}) to library {targetLibrary.Id}: {ex.Message}",
                    ex
                );
            }
        }

        // Only after both the files moved and the database persisted may the old empty directories
        // be cleaned up and upscaled rename tasks enqueued.
        await DeleteEmptySourceDirectoriesUnderGateAsync(
            oldLibrary,
            sourceDirectoriesToClean,
            indexWorkspace,
            sourceOriginalsSlot,
            cancellationToken
        );

        foreach (var chapter in freshChapters)
        {
            // Now we should move the upscaled chapters. Here we have this quite annoying problem that we can't just move the files.
            // They may still be upscaling or have other tasks pending. So what we will do is to enqueue a task to "rename" the chapters.
            // "Renaming" here means to change the metadata to reflect the new title and move the file to the new location, though there is
            // no actual changing of the title so it is more like a move, but allows us to reuse the existing task.

            if (!chapter.IsUpscaled)
                continue; // phew, we don't have to do anything for this chapter.

            if (oldLibrary.UpscaledLibraryPath == null)
            {
                logger.LogWarning(
                    "Upscaled library path not set for library {LibraryId} even though chapter {ChapterId} is supposed to be upscaled within it.",
                    oldLibrary.Id,
                    chapter.Id
                );
                continue;
            }

            string sourceUpscaledPath = Path.Combine(
                oldLibrary.UpscaledLibraryPath,
                chapter.RelativePath
            ); // this is again only a calculated property.

            if (targetUpscaledLibraryPath == null)
            {
                logger.LogWarning(
                    "Target library {libraryId} does not have an upscaled library path. Skipping.",
                    targetLibrary.Id
                );
                continue;
            }

            if (!File.Exists(sourceUpscaledPath))
            {
                logger.LogWarning(
                    "Upscaled chapter file not found: {ChapterPath}",
                    sourceUpscaledPath
                );
                continue;
            }

            // Now we can enqueue the task to rename the chapter.
            await taskQueue.EnqueueAsync(
                new RenameUpscaledChaptersSeriesTask(
                    chapter.Id,
                    sourceUpscaledPath,
                    manga.PrimaryTitle
                )
            );
        }
    }

    /// <summary>
    ///     Reloads the target library's original archive index after the workspace dropped its
    ///     slot, and folds the chapter targets moved so far into the reloaded snapshot with
    ///     per-chapter deltas instead of a whole-set rebuild. The database rows are unchanged
    ///     until the final save, so the reload observes the pre-move rows and the folded deltas
    ///     are what make the committed moves visible to the boundary. The reload runs under the
    ///     boundary's held library gate, so a delta can only refuse when a moved path can no
    ///     longer be resolved; that fails closed by returning the reloaded snapshot invalidated,
    ///     which the workspace/boundary validation refuses rather than evaluating without the
    ///     moved entries.
    /// </summary>
    internal async Task<OriginalArchiveIndex> ReloadTargetOriginalsWithMovedEntriesAsync(
        Library targetLibrary,
        IReadOnlyList<OriginalArchiveEntry> movedSoFar,
        CancellationToken cancellationToken
    )
    {
        OriginalArchiveIndex reloaded = await LoadFreshOriginalArchiveIndexAsync(
            targetLibrary,
            cancellationToken
        );
        if (!reloaded.IsComplete || reloaded.IsStale || movedSoFar.Count == 0)
        {
            return reloaded;
        }

        OriginalArchiveIndex? folded = reloaded;
        foreach (OriginalArchiveEntry moved in movedSoFar)
        {
            folded = folded?.TryAddChapterPaths(moved.ChapterId, [moved.Path]);
            if (folded is null)
            {
                break;
            }
        }

        if (folded is null)
        {
            reloaded.Invalidate();
            return reloaded;
        }

        return folded;
    }

    private bool MovePathExists(string path)
    {
        try
        {
            return fileSystem.FileExists(path) || File.Exists(path);
        }
        catch
        {
            return false;
        }
    }

    private async Task RollBackMovesAsync(
        IReadOnlyList<ChapterMovePlan> attemptedMoves,
        Library oldLibrary,
        Library targetLibrary
    )
    {
        for (int i = attemptedMoves.Count - 1; i >= 0; i--)
        {
            ChapterMovePlan plan = attemptedMoves[i];
            try
            {
                if (MovePathExists(plan.SourcePath) && !MovePathExists(plan.TargetPath))
                {
                    // The attempted move never happened (source still in place, target absent).
                    continue;
                }

                // Rollback must complete even if the caller was cancelled, so it uses no token.
                await using ApplicationDbContext? rollbackContext = TryCreateFreshContext();
                if (rollbackContext is null)
                {
                    logger.LogError(
                        "Could not move chapter file {TargetPath} back to {SourcePath} after a failed library move because a fresh database context is unavailable; both paths were preserved for manual/integrity recovery.",
                        plan.TargetPath,
                        plan.SourcePath
                    );
                    continue;
                }

                OriginalArchiveIndex sourceOriginals =
                    await OriginalArchiveIndex.LoadForLibraryAsync(
                        rollbackContext,
                        oldLibrary,
                        CancellationToken.None
                    );
                OriginalArchiveIndex targetOriginals =
                    await OriginalArchiveIndex.LoadForLibraryAsync(
                        rollbackContext,
                        targetLibrary,
                        CancellationToken.None
                    );
                if (
                    !sourceOriginals.IsComplete
                    || !targetOriginals.IsComplete
                    || sourceOriginals.IsStale
                    || targetOriginals.IsStale
                )
                {
                    logger.LogError(
                        "Could not move chapter file {TargetPath} back to {SourcePath} after a failed library move because the original archive index could not be loaded completely (source: {SourceReason}, target: {TargetReason}); both paths were preserved for manual/integrity recovery.",
                        plan.TargetPath,
                        plan.SourcePath,
                        sourceOriginals.FailureReason ?? "complete",
                        targetOriginals.FailureReason ?? "complete"
                    );
                    continue;
                }

                ArchiveDecision restoreDecision =
                    await ArchiveMutationBoundary.RestoreMovedOriginalFileAsync(
                        fileSystem,
                        plan.TargetPath,
                        plan.SourcePath,
                        targetLibrary.NotUpscaledLibraryPath,
                        oldLibrary.NotUpscaledLibraryPath,
                        logger,
                        sourceOriginals,
                        targetOriginals,
                        plan.Chapter.Id,
                        CancellationToken.None,
                        freshOriginalOwnerOriginalsLoader: ct =>
                            OriginalArchiveIndex.LoadForLibraryAsync(
                                rollbackContext,
                                oldLibrary,
                                ct
                            ),
                        freshMovedOriginalsLoader: ct =>
                            OriginalArchiveIndex.LoadForLibraryAsync(
                                rollbackContext,
                                targetLibrary,
                                ct
                            )
                    );
                if (restoreDecision.Action != ArchiveMutationDecision.Proceed)
                {
                    logger.LogError(
                        "Could not move chapter file {TargetPath} back to {SourcePath} after a failed library move: {Reason}. Both paths were preserved for manual/integrity recovery.",
                        plan.TargetPath,
                        plan.SourcePath,
                        restoreDecision.Reason
                    );
                }
            }
            catch (Exception rollbackEx)
            {
                logger.LogError(
                    rollbackEx,
                    "Could not move chapter file {TargetPath} back to {SourcePath} after a failed library move; both paths were preserved for manual/integrity recovery.",
                    plan.TargetPath,
                    plan.SourcePath
                );
            }
        }
    }

    /// <summary>
    ///     Creates the target series directories under a target-library mutation session holding a
    ///     fresh complete versioned original archive index. Both directories are validated against
    ///     that index before the first write and the mutation is marked only when a directory will
    ///     actually be created. The session is disposed (publishing the version) before returning so
    ///     the caller's per-move boundaries can acquire their own batch.
    /// </summary>
    private async Task<bool> EnsureTargetDirectoriesUnderGateAsync(
        Library targetLibrary,
        string targetNotUpscaledDirectory,
        string? targetUpscaledDirectory,
        LibraryIndexWorkspace indexWorkspace,
        string targetOriginalsSlot,
        CancellationToken cancellationToken
    )
    {
        string?[] roots = LibraryMutationValidation.ConfiguredRoots(targetLibrary);
        if (
            string.IsNullOrWhiteSpace(targetLibrary.NotUpscaledLibraryPath)
            || !ArchiveFileSafety.IsStrictlyUnderDirectory(
                targetNotUpscaledDirectory,
                targetLibrary.NotUpscaledLibraryPath
            )
            || (
                targetUpscaledDirectory is not null
                && (
                    string.IsNullOrWhiteSpace(targetLibrary.UpscaledLibraryPath)
                    || !ArchiveFileSafety.IsStrictlyUnderDirectory(
                        targetUpscaledDirectory,
                        targetLibrary.UpscaledLibraryPath
                    )
                )
            )
        )
        {
            return false;
        }

        bool needNotUpscaled = !Directory.Exists(targetNotUpscaledDirectory);
        bool needUpscaled =
            targetUpscaledDirectory is not null && !Directory.Exists(targetUpscaledDirectory);
        if (!needNotUpscaled && !needUpscaled)
        {
            return true;
        }

        LibraryRootSet targetRoots = LibraryRootSet.Create(roots);
        LibraryMutationSession? session = await LibraryMutationSession.TryAcquireAsync(
            roots,
            snapshot: null,
            freshOriginalsLoader: indexWorkspace.CreateFreshLoaderAdapter(
                targetOriginalsSlot,
                targetRoots,
                ct => LoadFreshOriginalArchiveIndexAsync(targetLibrary, ct)
            ),
            logger,
            cancellationToken
        );
        if (session is null)
        {
            return false;
        }

        await using (session)
        {
            // Re-read the library row under the held gate: roots may have changed while this call
            // waited for the gate. Refuse before creating any directory using the stale root.
            if (!await RefreshLibraryFromFreshAsync(targetLibrary, cancellationToken))
            {
                indexWorkspace.Drop(targetOriginalsSlot);
                return false;
            }

            string?[] currentRoots = LibraryMutationValidation.ConfiguredRoots(targetLibrary);
            if (
                !currentRoots.SequenceEqual(roots, StringComparer.Ordinal)
                || string.IsNullOrWhiteSpace(targetLibrary.NotUpscaledLibraryPath)
                || !ArchiveFileSafety.IsStrictlyUnderDirectory(
                    targetNotUpscaledDirectory,
                    targetLibrary.NotUpscaledLibraryPath
                )
                || (
                    targetUpscaledDirectory is not null
                    && (
                        string.IsNullOrWhiteSpace(targetLibrary.UpscaledLibraryPath)
                        || !ArchiveFileSafety.IsStrictlyUnderDirectory(
                            targetUpscaledDirectory,
                            targetLibrary.UpscaledLibraryPath
                        )
                    )
                )
            )
            {
                indexWorkspace.Drop(targetOriginalsSlot);
                return false;
            }

            if (
                !EvaluateTargetDirectory(targetNotUpscaledDirectory, session.Index)
                || (
                    targetUpscaledDirectory is not null
                    && !EvaluateTargetDirectory(targetUpscaledDirectory, session.Index)
                )
            )
            {
                return false;
            }

            needNotUpscaled = !Directory.Exists(targetNotUpscaledDirectory);
            needUpscaled =
                targetUpscaledDirectory is not null && !Directory.Exists(targetUpscaledDirectory);
            if (!needNotUpscaled && !needUpscaled)
            {
                return true;
            }

            session.MarkMutationStarting();
            if (needNotUpscaled)
            {
                fileSystem.CreateDirectory(targetNotUpscaledDirectory);
            }

            if (needUpscaled)
            {
                fileSystem.CreateDirectory(targetUpscaledDirectory!);
            }
        }

        if (session.Batch.MutationVersionPublished)
        {
            bool settled = await indexWorkspace.SettleAsync(
                targetOriginalsSlot,
                targetRoots,
                null,
                null,
                cancellationToken
            );
            if (!settled)
            {
                logger.LogWarning(
                    "Could not settle the target original-archive workspace slot after creating the target series directories; the next operation will reload a fresh index."
                );
            }
        }

        return true;
    }

    private bool EvaluateTargetDirectory(string directoryPath, OriginalArchiveIndex index)
    {
        ArchiveDecision decision = index.Evaluate(
            directoryPath,
            ownerChapterId: 0,
            operationTargetsOwnOriginal: false,
            logger
        );
        if (decision.Action != ArchiveMutationDecision.Proceed)
        {
            logger.LogError(
                "Refusing to create target directory {DirectoryPath}: {Reason}. No files or database rows were changed.",
                directoryPath,
                decision.Reason
            );
            return false;
        }

        return true;
    }

    /// <summary>
    ///     Removes empty source directories after the database move persisted, under a source-library
    ///     mutation session with a fresh versioned index. Directories that are not empty are left
    ///     untouched without marking a mutation.
    /// </summary>
    private async Task DeleteEmptySourceDirectoriesUnderGateAsync(
        Library oldLibrary,
        IReadOnlyList<string> sourceDirectories,
        LibraryIndexWorkspace indexWorkspace,
        string sourceOriginalsSlot,
        CancellationToken cancellationToken
    )
    {
        if (sourceDirectories.Count == 0)
        {
            return;
        }

        string?[] roots = LibraryMutationValidation.ConfiguredRoots(oldLibrary);
        var deletable = new List<string>();
        foreach (string directory in sourceDirectories.Distinct(StringComparer.Ordinal))
        {
            if (EmptyDirectoryCleanup.IsDeletableEmptyDirectory(directory, roots))
            {
                deletable.Add(directory);
            }
        }

        if (deletable.Count == 0)
        {
            return;
        }

        LibraryRootSet sourceRoots = LibraryRootSet.Create(roots);
        LibraryMutationSession? session = await LibraryMutationSession.TryAcquireAsync(
            roots,
            snapshot: null,
            freshOriginalsLoader: indexWorkspace.CreateFreshLoaderAdapter(
                sourceOriginalsSlot,
                sourceRoots,
                ct => LoadFreshOriginalArchiveIndexAsync(oldLibrary, ct)
            ),
            logger,
            cancellationToken
        );
        if (session is null)
        {
            logger.LogWarning(
                "Could not acquire a validated library mutation session to clean {Count} empty source director(ies) after moving manga {MangaId}.",
                deletable.Count,
                oldLibrary.Id
            );
            return;
        }

        await using (session)
        {
            foreach (string directory in deletable)
            {
                if (!EvaluateTargetDirectory(directory, session.Index))
                {
                    continue;
                }

                EmptyDirectoryCleanup.DeleteIfEmpty(
                    directory,
                    logger,
                    roots,
                    session.MarkMutationStarting
                );
            }
        }

        if (session.Batch.MutationVersionPublished)
        {
            bool settled = await indexWorkspace.SettleAsync(
                sourceOriginalsSlot,
                sourceRoots,
                null,
                null,
                cancellationToken
            );
            if (!settled)
            {
                logger.LogWarning(
                    "Could not settle the source original-archive workspace slot after cleaning empty source directories for manga moved from library {LibraryId}; later operations will reload a fresh index.",
                    oldLibrary.Id
                );
            }
        }
    }

    private sealed record ChapterMovePlan(
        Chapter Chapter,
        string SourcePath,
        string TargetPath,
        string TargetRelativePath,
        int SourceMangaId,
        string FileName,
        string SourceRelativePath,
        bool IsUpscaled,
        int? UpscalerProfileId
    );

    private enum MovePreflightKind
    {
        None,
        FreshChaptersUnavailable,
        SourcePathUnresolved,
        TargetPathUnresolved,
        TargetExists,
        SourceMissing,
        SourceProtectionRefused,
        TargetProtectionRefused,
        IndexUnavailable,
        SourceTargetRootsAliased,
        SourceLibraryRootsAliased,
        TargetLibraryRootsAliased,
    }

    private sealed record MovePreflightOutcome(
        bool Succeeded,
        MovePreflightKind RefusalKind,
        Chapter? RefusalChapter,
        string? RefusalSourcePath,
        string? RefusalTargetPath,
        string? RefusalReason,
        List<ChapterMovePlan> MovePlan,
        List<Chapter> FreshChapters,
        string TargetNotUpscaledLibraryPath,
        string? TargetUpscaledLibraryPath,
        string?[] SourceRoots,
        string?[] TargetRoots,
        int SourceLibraryId,
        int TargetLibraryId,
        string PrimaryTitle
    );

    private async Task<MovePreflightOutcome> EvaluateMovePreflightAsync(
        Manga manga,
        Library oldLibrary,
        Library targetLibrary,
        IReadOnlyDictionary<int, OriginalArchiveIndex> indexes,
        CancellationToken cancellationToken
    )
    {
        string targetNotUpscaledLibraryPath = ChapterArchivePath.SeriesDirectory(
            targetLibrary.NotUpscaledLibraryPath,
            manga.PrimaryTitle
        );
        string? targetUpscaledLibraryPath =
            targetLibrary.UpscaledLibraryPath == null
                ? null
                : ChapterArchivePath.SeriesDirectory(
                    targetLibrary.UpscaledLibraryPath,
                    manga.PrimaryTitle
                );
        string?[] sourceRoots = LibraryMutationValidation.ConfiguredRoots(oldLibrary);
        string?[] targetRoots = LibraryMutationValidation.ConfiguredRoots(targetLibrary);

        MovePreflightOutcome Refuse(
            MovePreflightKind kind,
            Chapter? chapter,
            string? sourcePath,
            string? targetPath,
            string? reason
        ) =>
            new(
                false,
                kind,
                chapter,
                sourcePath,
                targetPath,
                reason,
                [],
                [],
                targetNotUpscaledLibraryPath,
                targetUpscaledLibraryPath,
                sourceRoots,
                targetRoots,
                oldLibrary.Id,
                targetLibrary.Id,
                manga.PrimaryTitle
            );

        // Re-run the root alias/equality validation on every retryable attempt using the refreshed
        // library rows: a root edit committed while a prior attempt waited/retried can make the
        // source/target not-upscaled roots equal or aliased, or make a library's upscaled root alias
        // its own not-upscaled root. A no-op logger keeps transient attempts silent; the outer flow
        // logs the accepted refusal outcome once.
        ArchiveDecision sourceTargetRootsDecision =
            await ArchiveFileSafety.EvaluateLibraryRootAliasesAsync(
                oldLibrary.NotUpscaledLibraryPath,
                targetLibrary.NotUpscaledLibraryPath,
                NullLogger.Instance,
                cancellationToken
            );
        if (sourceTargetRootsDecision.Action != ArchiveMutationDecision.Proceed)
        {
            return Refuse(
                MovePreflightKind.SourceTargetRootsAliased,
                null,
                null,
                null,
                sourceTargetRootsDecision.Reason
            );
        }

        if (!string.IsNullOrWhiteSpace(oldLibrary.UpscaledLibraryPath))
        {
            ArchiveDecision sourceLibraryRootsDecision =
                await ArchiveFileSafety.EvaluateLibraryRootAliasesAsync(
                    oldLibrary.NotUpscaledLibraryPath,
                    oldLibrary.UpscaledLibraryPath,
                    NullLogger.Instance,
                    cancellationToken
                );
            if (sourceLibraryRootsDecision.Action != ArchiveMutationDecision.Proceed)
            {
                return Refuse(
                    MovePreflightKind.SourceLibraryRootsAliased,
                    null,
                    null,
                    null,
                    sourceLibraryRootsDecision.Reason
                );
            }
        }

        if (!string.IsNullOrWhiteSpace(targetLibrary.UpscaledLibraryPath))
        {
            ArchiveDecision targetLibraryRootsDecision =
                await ArchiveFileSafety.EvaluateLibraryRootAliasesAsync(
                    targetLibrary.NotUpscaledLibraryPath,
                    targetLibrary.UpscaledLibraryPath,
                    NullLogger.Instance,
                    cancellationToken
                );
            if (targetLibraryRootsDecision.Action != ArchiveMutationDecision.Proceed)
            {
                return Refuse(
                    MovePreflightKind.TargetLibraryRootsAliased,
                    null,
                    null,
                    null,
                    targetLibraryRootsDecision.Reason
                );
            }
        }

        List<Chapter>? freshChapters = await LoadFreshChaptersForMoveAsync(
            manga,
            cancellationToken
        );
        if (freshChapters is null)
        {
            return Refuse(MovePreflightKind.FreshChaptersUnavailable, null, null, null, null);
        }

        // Resolve every chapter path and re-probe source/target existence on every attempt so a
        // file created/deleted or a row renamed while a previous attempt was loading its index is
        // observed by the retried planning.
        var movePlan = new List<ChapterMovePlan>();
        foreach (var chapter in freshChapters)
        {
            if (
                !ChapterArchivePath.TryResolveForMutation(
                    chapter,
                    oldLibrary.NotUpscaledLibraryPath,
                    out string sourcePath,
                    out string sourcePathError
                )
            )
            {
                return Refuse(
                    MovePreflightKind.SourcePathUnresolved,
                    chapter,
                    null,
                    null,
                    sourcePathError
                );
            }

            string targetRelativePath = ChapterArchivePath.Relative(
                manga.PrimaryTitle,
                chapter.FileName
            );
            if (
                !ChapterArchivePath.TryResolveForMutation(
                    targetLibrary.NotUpscaledLibraryPath,
                    targetRelativePath,
                    out string targetPath,
                    out string targetPathError
                )
            )
            {
                return Refuse(
                    MovePreflightKind.TargetPathUnresolved,
                    chapter,
                    sourcePath,
                    null,
                    targetPathError
                );
            }

            if (File.Exists(targetPath) || fileSystem.FileExists(targetPath))
            {
                return Refuse(
                    MovePreflightKind.TargetExists,
                    chapter,
                    sourcePath,
                    targetPath,
                    null
                );
            }

            if (!(File.Exists(sourcePath) || fileSystem.FileExists(sourcePath)))
            {
                return Refuse(MovePreflightKind.SourceMissing, chapter, sourcePath, null, null);
            }

            movePlan.Add(
                new ChapterMovePlan(
                    chapter,
                    sourcePath,
                    targetPath,
                    targetRelativePath,
                    chapter.MangaId,
                    chapter.FileName,
                    chapter.RelativePath,
                    chapter.IsUpscaled,
                    chapter.UpscalerProfileId
                )
            );
        }

        if (
            !indexes.TryGetValue(oldLibrary.Id, out OriginalArchiveIndex? sourceOriginals)
            || !indexes.TryGetValue(targetLibrary.Id, out OriginalArchiveIndex? targetOriginals)
        )
        {
            return Refuse(MovePreflightKind.IndexUnavailable, null, null, null, null);
        }

        // A source must be the chapter's own original in the source library and the target must be
        // distinct from every original in the target library; an existing target is never
        // overwritten. Evaluation uses a no-op logger so a transient retry attempt does not log
        // duplicate refusals; the outer flow logs the accepted outcome once.
        foreach (ChapterMovePlan plan in movePlan)
        {
            ArchiveDecision sourceDecision = sourceOriginals.Evaluate(
                plan.SourcePath,
                plan.Chapter.Id,
                operationTargetsOwnOriginal: true,
                NullLogger.Instance
            );
            if (sourceDecision.Action != ArchiveMutationDecision.Proceed)
            {
                return Refuse(
                    MovePreflightKind.SourceProtectionRefused,
                    plan.Chapter,
                    plan.SourcePath,
                    plan.TargetPath,
                    sourceDecision.Reason
                );
            }

            ArchiveDecision targetDecision = targetOriginals.Evaluate(
                plan.TargetPath,
                plan.Chapter.Id,
                operationTargetsOwnOriginal: false,
                NullLogger.Instance
            );
            if (targetDecision.Action != ArchiveMutationDecision.Proceed)
            {
                return Refuse(
                    MovePreflightKind.TargetProtectionRefused,
                    plan.Chapter,
                    plan.SourcePath,
                    plan.TargetPath,
                    targetDecision.Reason
                );
            }
        }

        return new MovePreflightOutcome(
            true,
            MovePreflightKind.None,
            null,
            null,
            null,
            null,
            movePlan,
            freshChapters,
            targetNotUpscaledLibraryPath,
            targetUpscaledLibraryPath,
            sourceRoots,
            targetRoots,
            oldLibrary.Id,
            targetLibrary.Id,
            manga.PrimaryTitle
        );
    }

    private void LogMovePreflightRefusal(MovePreflightOutcome outcome, Manga manga)
    {
        switch (outcome.RefusalKind)
        {
            case MovePreflightKind.FreshChaptersUnavailable:
                logger.LogError(
                    "Refusing to move manga {MangaId} ({PrimaryTitle}): its fresh chapter rows could not be loaded. No files or database rows were changed.",
                    manga.Id,
                    manga.PrimaryTitle
                );
                break;
            case MovePreflightKind.SourcePathUnresolved:
                logger.LogError(
                    "Refusing to move chapter {FileName} from library {SourceLibraryId}: {Error}. No files or database rows were changed.",
                    outcome.RefusalChapter!.FileName,
                    outcome.SourceLibraryId,
                    outcome.RefusalReason
                );
                break;
            case MovePreflightKind.TargetPathUnresolved:
                logger.LogError(
                    "Refusing to move chapter {FileName} to library {TargetLibraryId}: {Error}. No files or database rows were changed.",
                    outcome.RefusalChapter!.FileName,
                    outcome.TargetLibraryId,
                    outcome.RefusalReason
                );
                break;
            case MovePreflightKind.TargetExists:
                logger.LogError(
                    "Refusing to move chapter {FileName} to {TargetPath}: the target already exists and would be overwritten. No files or database rows were changed.",
                    outcome.RefusalChapter!.FileName,
                    outcome.RefusalTargetPath
                );
                break;
            case MovePreflightKind.SourceMissing:
                logger.LogError(
                    "Refusing to move chapter {FileName}: the source archive {SourcePath} does not exist. No files or database rows were changed.",
                    outcome.RefusalChapter!.FileName,
                    outcome.RefusalSourcePath
                );
                break;
            case MovePreflightKind.SourceProtectionRefused:
                logger.LogError(
                    "Refusing to move chapter {FileName} ({ChapterId}) from {SourcePath}: {Reason}. No files or database rows were changed.",
                    outcome.RefusalChapter!.FileName,
                    outcome.RefusalChapter.Id,
                    outcome.RefusalSourcePath,
                    outcome.RefusalReason
                );
                break;
            case MovePreflightKind.TargetProtectionRefused:
                logger.LogError(
                    "Refusing to move chapter {FileName} ({ChapterId}) to {TargetPath}: {Reason}. No files or database rows were changed.",
                    outcome.RefusalChapter!.FileName,
                    outcome.RefusalChapter.Id,
                    outcome.RefusalTargetPath,
                    outcome.RefusalReason
                );
                break;
            case MovePreflightKind.IndexUnavailable:
                logger.LogError(
                    "Refusing to move manga {MangaId} ({PrimaryTitle}) from library {SourceLibraryId} to library {TargetLibraryId}: the original archive index is incomplete or could not be validated as current ({Reason}). No files or database rows were changed.",
                    manga.Id,
                    manga.PrimaryTitle,
                    outcome.SourceLibraryId,
                    outcome.TargetLibraryId,
                    outcome.RefusalReason
                        ?? OriginalArchiveProtectionPreflight.SessionUnavailableRefusalReason
                );
                break;
            case MovePreflightKind.SourceTargetRootsAliased:
                logger.LogError(
                    "Refusing to move manga {MangaId} ({PrimaryTitle}) from library {SourceLibraryId} to library {TargetLibraryId}: the source and target not-upscaled roots are the same, aliased or unavailable: {Reason}. No files or database rows were changed.",
                    manga.Id,
                    manga.PrimaryTitle,
                    outcome.SourceLibraryId,
                    outcome.TargetLibraryId,
                    outcome.RefusalReason
                );
                break;
            case MovePreflightKind.SourceLibraryRootsAliased:
                logger.LogError(
                    "Refusing to move manga {MangaId} ({PrimaryTitle}): source library {SourceLibraryId} has equal, aliased or unavailable roots: {Reason}. No files or database rows were changed.",
                    manga.Id,
                    manga.PrimaryTitle,
                    outcome.SourceLibraryId,
                    outcome.RefusalReason
                );
                break;
            case MovePreflightKind.TargetLibraryRootsAliased:
                logger.LogError(
                    "Refusing to move manga {MangaId} ({PrimaryTitle}): target library {TargetLibraryId} has equal, aliased or unavailable roots: {Reason}. No files or database rows were changed.",
                    manga.Id,
                    manga.PrimaryTitle,
                    outcome.TargetLibraryId,
                    outcome.RefusalReason
                );
                break;
        }
    }

    /// <summary>
    ///     Refreshes a tracked entity's stored scalar values from a fresh row while preserving the
    ///     caller's pending edit state: Added/Deleted entities are left untouched, modified
    ///     properties keep their pending values, and only clean properties are refreshed and left
    ///     Unchanged. A detached entity is attached as Unchanged with the fresh scalar values.
    /// </summary>
    private static void ApplyFreshScalarsPreservingPendingState<TEntity>(
        ApplicationDbContext context,
        TEntity entity,
        TEntity fresh
    )
        where TEntity : class
    {
        EntityEntry<TEntity> entry = context.Entry(entity);
        if (entry.State is EntityState.Added or EntityState.Deleted)
        {
            return;
        }

        if (entry.State == EntityState.Detached)
        {
            entry.State = EntityState.Unchanged;
            foreach (PropertyEntry propertyEntry in entry.Properties)
            {
                var propertyInfo = propertyEntry.Metadata.PropertyInfo;
                if (propertyInfo is null)
                {
                    continue;
                }

                object? value = propertyInfo.GetValue(fresh);
                propertyEntry.CurrentValue = value;
                propertyEntry.OriginalValue = value;
                propertyEntry.IsModified = false;
            }

            return;
        }

        bool anyModified = false;
        foreach (PropertyEntry propertyEntry in entry.Properties)
        {
            if (propertyEntry.Metadata.IsKey())
            {
                continue;
            }

            if (propertyEntry.IsModified)
            {
                anyModified = true;
                continue;
            }

            var propertyInfo = propertyEntry.Metadata.PropertyInfo;
            if (propertyInfo is null)
            {
                continue;
            }

            object? value = propertyInfo.GetValue(fresh);
            if (
                Equals(propertyEntry.CurrentValue, value)
                && Equals(propertyEntry.OriginalValue, value)
            )
            {
                continue;
            }

            propertyEntry.CurrentValue = value;
            propertyEntry.OriginalValue = value;
            propertyEntry.IsModified = false;
        }

        if (entry.State == EntityState.Modified && !anyModified)
        {
            entry.State = EntityState.Unchanged;
        }
    }

    /// <summary>
    ///     Revalidates the fresh manga/chapter/library rows under the held library mutation batch,
    ///     performs row-guarded conditional updates on a dedicated fresh write context inside a
    ///     serializable transaction, publishes the single mutation version while the batch is held
    ///     only after the commit, and then maps the committed rows onto the caller's tracked graph
    ///     cleanly. Throws on any refusal/failure before the commit so the caller rolls the moved
    ///     files back and surfaces the failure; once the transaction commits nothing may throw into
    ///     that file-rollback path: the no-op SaveChanges observer and the post-commit read-back are
    ///     best effort with planned-value fallbacks, and the mutation version is always published.
    ///     No caller entities are mutated before the commit succeeds.
    /// </summary>
    private async Task SaveMoveToDatabaseAsync(
        Manga manga,
        Library oldLibrary,
        Library targetLibrary,
        string expectedPrimaryTitle,
        string?[] initialSourceRoots,
        string?[] initialTargetRoots,
        IReadOnlyList<ChapterMovePlan> movePlan,
        string?[] graphRoots,
        CancellationToken cancellationToken,
        Action? onDatabaseCommitted = null
    )
    {
        await using LibraryMutationBatch batch = await LibraryArchiveMutationGate.AcquireBatchAsync(
            graphRoots,
            cancellationToken
        );

        ApplicationDbContext? freshContext = TryCreateFreshContext();
        if (freshContext is null)
        {
            logger.LogError(
                "Refusing to save the library move for manga {MangaId} ({PrimaryTitle}) to library {TargetLibraryId}: a fresh database context is unavailable. No database rows were changed.",
                manga.Id,
                manga.PrimaryTitle,
                targetLibrary.Id
            );
            throw new InvalidOperationException(
                $"Refusing to save the library move for manga {manga.Id}: a fresh database context is unavailable."
            );
        }

        await using ApplicationDbContext writeContext = freshContext;
        await using IDbContextTransaction transaction =
            await writeContext.Database.BeginTransactionAsync(
                IsolationLevel.Serializable,
                cancellationToken
            );
        DateTime commitTimestamp = DateTime.UtcNow;
        string? refusalReason = null;
        try
        {
            refusalReason = await ValidateMoveSaveRowsAsync(
                writeContext,
                manga.Id,
                oldLibrary.Id,
                targetLibrary.Id,
                expectedPrimaryTitle,
                initialSourceRoots,
                initialTargetRoots,
                movePlan,
                cancellationToken
            );
            if (refusalReason is null)
            {
                DateTime now = commitTimestamp;
                int mangaAffected = await writeContext
                    .MangaSeries.Where(m =>
                        m.Id == manga.Id
                        && m.LibraryId == oldLibrary.Id
                        && m.PrimaryTitle == expectedPrimaryTitle
                    )
                    .ExecuteUpdateAsync(
                        setters =>
                            setters
                                .SetProperty(m => m.LibraryId, targetLibrary.Id)
                                .SetProperty(m => m.ModifiedAt, now),
                        cancellationToken
                    );
                if (mangaAffected != 1)
                {
                    throw new InvalidOperationException(
                        $"Refusing to save the library move: manga row {manga.Id} changed before it could be updated."
                    );
                }

                foreach (ChapterMovePlan plan in movePlan)
                {
                    int expectedChapterId = plan.Chapter.Id;
                    int expectedMangaId = plan.SourceMangaId;
                    string expectedFileName = plan.FileName;
                    string expectedSourceRelativePath = plan.SourceRelativePath;
                    bool expectedIsUpscaled = plan.IsUpscaled;
                    int? expectedProfileId = plan.UpscalerProfileId;
                    string targetRelativePath = plan.TargetRelativePath;
                    int chapterAffected = await writeContext
                        .Chapters.Where(c =>
                            c.Id == expectedChapterId
                            && c.MangaId == expectedMangaId
                            && c.FileName == expectedFileName
                            && c.RelativePath == expectedSourceRelativePath
                            && c.IsUpscaled == expectedIsUpscaled
                            && c.UpscalerProfileId == expectedProfileId
                        )
                        .ExecuteUpdateAsync(
                            setters =>
                                setters
                                    .SetProperty(c => c.RelativePath, targetRelativePath)
                                    .SetProperty(c => c.ModifiedAt, now),
                            cancellationToken
                        );
                    if (chapterAffected != 1)
                    {
                        throw new InvalidOperationException(
                            $"Refusing to save the library move: chapter row {expectedChapterId} changed before it could be updated."
                        );
                    }
                }

                await transaction.CommitAsync(cancellationToken);
                onDatabaseCommitted?.Invoke();
            }
            else
            {
                await transaction.RollbackAsync(CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            try
            {
                await transaction.RollbackAsync(CancellationToken.None);
            }
            catch
            {
                // Preserve the original failure; the transaction is disposed/rolled back by the
                // provider when the connection state is reset.
            }

            logger.LogError(
                ex,
                "Failed to save the library move for manga {MangaId} ({PrimaryTitle}) to library {TargetLibraryId}. Rolling back the database transaction.",
                manga.Id,
                manga.PrimaryTitle,
                targetLibrary.Id
            );
            throw;
        }

        if (refusalReason is not null)
        {
            logger.LogError(
                "Refusing to save the library move for manga {MangaId} ({PrimaryTitle}) to library {TargetLibraryId}: a database row changed after planning ({Reason}). No database rows were changed.",
                manga.Id,
                manga.PrimaryTitle,
                targetLibrary.Id,
                refusalReason
            );
            throw new InvalidOperationException(
                $"Refusing to save the library move for manga {manga.Id} to library {targetLibrary.Id}: {refusalReason}."
            );
        }

        // The transaction is committed. From here on nothing may throw into the caller's
        // file-rollback path: the move is durable in the database, so the files must stay at the
        // target and the caller must observe the committed state.

        // No-op save to run SaveChanges interceptors (the library save-gap observer test
        // captures the committed rows here, before the version publication while the batch is
        // still held, exactly like the previous graph save did).
        try
        {
            await writeContext.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "The post-commit SaveChanges observer for the library move of manga {MangaId} ({PrimaryTitle}) to library {TargetLibraryId} failed after the database commit. The committed move is kept and the mutation version is still published.",
                manga.Id,
                manga.PrimaryTitle,
                targetLibrary.Id
            );
        }

        try
        {
            batch.PublishMutationVersion();
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Failed to publish the library mutation version after committing the library move of manga {MangaId} ({PrimaryTitle}) to library {TargetLibraryId}. The committed move is kept.",
                manga.Id,
                manga.PrimaryTitle,
                targetLibrary.Id
            );
        }

        Manga? committedManga = null;
        List<Chapter>? committedChapters = null;
        try
        {
            committedManga = await writeContext
                .MangaSeries.AsNoTracking()
                .SingleOrDefaultAsync(m => m.Id == manga.Id, CancellationToken.None);
            committedChapters = await writeContext
                .Chapters.AsNoTracking()
                .Where(c => c.MangaId == manga.Id)
                .ToListAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            committedManga = null;
            committedChapters = null;
            logger.LogWarning(
                ex,
                "Could not read back the committed library move rows for manga {MangaId} ({PrimaryTitle}) to library {TargetLibraryId}; mapping the planned move values instead.",
                manga.Id,
                manga.PrimaryTitle,
                targetLibrary.Id
            );
        }

        try
        {
            // Property-targeted clean updates: only the columns this move changed (and the
            // navigation) are updated, leaving any unrelated pending edit on the same tracked
            // manga/chapter intact.
            manga.Library = targetLibrary;
            ApplyCleanProperty(dbContext, manga, m => m.LibraryId, targetLibrary.Id);
            ApplyCleanProperty(
                dbContext,
                manga,
                m => m.ModifiedAt,
                committedManga?.ModifiedAt ?? commitTimestamp
            );

            foreach (ChapterMovePlan plan in movePlan)
            {
                Chapter? committedChapter = committedChapters?.FirstOrDefault(c =>
                    c.Id == plan.Chapter.Id
                );
                plan.Chapter.Manga = manga;
                ApplyCleanProperty(
                    dbContext,
                    plan.Chapter,
                    c => c.RelativePath,
                    committedChapter?.RelativePath ?? plan.TargetRelativePath
                );
                ApplyCleanProperty(
                    dbContext,
                    plan.Chapter,
                    c => c.ModifiedAt,
                    committedChapter?.ModifiedAt ?? commitTimestamp
                );
            }
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "The library move of manga {MangaId} ({PrimaryTitle}) to library {TargetLibraryId} is committed in the database, but mapping the committed rows onto the caller's tracked graph failed. The moved files and committed rows are kept.",
                manga.Id,
                manga.PrimaryTitle,
                targetLibrary.Id
            );
        }
    }

    /// <summary>
    ///     Updates one property to a committed value and leaves it clean (current = original, not
    ///     modified), without touching any other property's pending edit or the entity's state.
    /// </summary>
    private static void ApplyCleanProperty<TEntity, TProperty>(
        ApplicationDbContext context,
        TEntity entity,
        Expression<Func<TEntity, TProperty>> propertyExpression,
        TProperty value
    )
        where TEntity : class
    {
        EntityEntry<TEntity> entry = context.Entry(entity);
        if (entry.State == EntityState.Detached)
        {
            entry.State = EntityState.Unchanged;
        }

        PropertyEntry<TEntity, TProperty> property = entry.Property(propertyExpression);
        property.CurrentValue = value;
        property.OriginalValue = value;
        property.IsModified = false;
    }

    private static async Task<string?> ValidateMoveSaveRowsAsync(
        ApplicationDbContext writeContext,
        int mangaId,
        int sourceLibraryId,
        int targetLibraryId,
        string expectedPrimaryTitle,
        string?[] initialSourceRoots,
        string?[] initialTargetRoots,
        IReadOnlyList<ChapterMovePlan> movePlan,
        CancellationToken cancellationToken
    )
    {
        Library? sourceLibraryRow = await writeContext
            .Libraries.AsNoTracking()
            .FirstOrDefaultAsync(library => library.Id == sourceLibraryId, cancellationToken);
        if (sourceLibraryRow is null)
        {
            return $"source library {sourceLibraryId} no longer exists";
        }

        if (
            !LibraryMutationValidation
                .ConfiguredRoots(sourceLibraryRow)
                .SequenceEqual(initialSourceRoots, StringComparer.Ordinal)
        )
        {
            return $"source library {sourceLibraryId} configured roots changed";
        }

        Library? targetLibraryRow = await writeContext
            .Libraries.AsNoTracking()
            .FirstOrDefaultAsync(library => library.Id == targetLibraryId, cancellationToken);
        if (targetLibraryRow is null)
        {
            return $"target library {targetLibraryId} no longer exists";
        }

        if (
            !LibraryMutationValidation
                .ConfiguredRoots(targetLibraryRow)
                .SequenceEqual(initialTargetRoots, StringComparer.Ordinal)
        )
        {
            return $"target library {targetLibraryId} configured roots changed";
        }

        Manga? mangaRow = await writeContext
            .MangaSeries.AsNoTracking()
            .FirstOrDefaultAsync(m => m.Id == mangaId, cancellationToken);
        if (mangaRow is null)
        {
            return $"manga {mangaId} no longer exists";
        }

        if (mangaRow.LibraryId != sourceLibraryId)
        {
            return $"manga {mangaId} changed library";
        }

        if (!string.Equals(mangaRow.PrimaryTitle, expectedPrimaryTitle, StringComparison.Ordinal))
        {
            return $"manga {mangaId} title changed";
        }

        List<Chapter> chapterRows = await writeContext
            .Chapters.AsNoTracking()
            .Where(c => c.MangaId == mangaId)
            .ToListAsync(cancellationToken);
        if (chapterRows.Count != movePlan.Count)
        {
            return $"chapters of manga {mangaId} changed";
        }

        foreach (ChapterMovePlan plan in movePlan)
        {
            Chapter? row = chapterRows.FirstOrDefault(c => c.Id == plan.Chapter.Id);
            if (
                row is null
                || row.MangaId != mangaId
                || !string.Equals(row.FileName, plan.FileName, StringComparison.Ordinal)
                || !string.Equals(
                    row.RelativePath,
                    plan.SourceRelativePath,
                    StringComparison.Ordinal
                )
                || row.IsUpscaled != plan.IsUpscaled
                || row.UpscalerProfileId != plan.UpscalerProfileId
            )
            {
                return $"chapter row {plan.Chapter.Id} of manga {mangaId} changed";
            }
        }

        return null;
    }

    private async Task<bool> ReloadMangaFromFreshAsync(
        Manga manga,
        Library sourceLibrary,
        CancellationToken cancellationToken
    )
    {
        await using ApplicationDbContext? freshContext = TryCreateFreshContext();
        if (freshContext is null)
        {
            return false;
        }

        Manga? fresh = await freshContext
            .MangaSeries.AsNoTracking()
            .Include(candidate => candidate.Library)
            .FirstOrDefaultAsync(candidate => candidate.Id == manga.Id, cancellationToken);
        if (fresh is null)
        {
            return false;
        }

        // A concurrent move to another library (or a deleted source library) makes the caller's
        // source library stale; fail closed instead of moving files with the wrong roots.
        if (fresh.Library is null || fresh.LibraryId != sourceLibrary.Id)
        {
            return false;
        }

        ApplyFreshScalarsPreservingPendingState(dbContext, manga, fresh);
        manga.Library = sourceLibrary;
        return true;
    }

    private async Task<List<Chapter>?> LoadFreshChaptersForMoveAsync(
        Manga manga,
        CancellationToken cancellationToken
    )
    {
        await using ApplicationDbContext? freshContext = TryCreateFreshContext();
        if (freshContext is null)
        {
            return null;
        }

        List<Chapter> freshRows = await freshContext
            .Chapters.AsNoTracking()
            .Where(c => c.MangaId == manga.Id)
            .ToListAsync(cancellationToken);

        var trackedChapters = new Dictionary<int, Chapter>();
        foreach (var entry in dbContext.ChangeTracker.Entries<Chapter>().ToList())
        {
            if (entry.Entity.Id != 0)
            {
                trackedChapters[entry.Entity.Id] = entry.Entity;
            }
        }

        foreach (Chapter chapter in manga.Chapters)
        {
            if (chapter.Id != 0)
            {
                trackedChapters.TryAdd(chapter.Id, chapter);
            }
        }

        var freshChapters = new List<Chapter>(freshRows.Count);
        foreach (Chapter fresh in freshRows)
        {
            if (!trackedChapters.TryGetValue(fresh.Id, out Chapter? tracked))
            {
                tracked = new Chapter { Id = fresh.Id, Manga = manga };
                trackedChapters[fresh.Id] = tracked;
            }

            ApplyFreshScalarsPreservingPendingState(dbContext, tracked, fresh);
            tracked.Manga = manga;
            freshChapters.Add(tracked);
        }

        return freshChapters;
    }

    private async Task<bool> RefreshLibraryFromFreshAsync(
        Library library,
        CancellationToken cancellationToken
    )
    {
        await using ApplicationDbContext? freshContext = TryCreateFreshContext();
        if (freshContext is null)
        {
            return false;
        }

        Library? fresh = await freshContext
            .Libraries.AsNoTracking()
            .FirstOrDefaultAsync(candidate => candidate.Id == library.Id, cancellationToken);
        if (fresh is null)
        {
            return false;
        }

        ApplyFreshScalarsPreservingPendingState(dbContext, library, fresh);
        return true;
    }

    private async Task<bool> AreMovePlanRowsCurrentAsync(
        int mangaId,
        int expectedSourceLibraryId,
        string expectedPrimaryTitle,
        IReadOnlyList<ChapterMovePlan> movePlan,
        CancellationToken cancellationToken
    )
    {
        await using ApplicationDbContext? freshContext = TryCreateFreshContext();
        if (freshContext is null)
        {
            return false;
        }

        Manga? mangaRow = await freshContext
            .MangaSeries.AsNoTracking()
            .FirstOrDefaultAsync(m => m.Id == mangaId, cancellationToken);
        if (
            mangaRow is null
            || mangaRow.LibraryId != expectedSourceLibraryId
            || !string.Equals(mangaRow.PrimaryTitle, expectedPrimaryTitle, StringComparison.Ordinal)
        )
        {
            return false;
        }

        List<Chapter> freshRows = await freshContext
            .Chapters.AsNoTracking()
            .Where(c => c.MangaId == mangaId)
            .ToListAsync(cancellationToken);
        if (freshRows.Count != movePlan.Count)
        {
            return false;
        }

        foreach (ChapterMovePlan plan in movePlan)
        {
            Chapter? row = freshRows.FirstOrDefault(c => c.Id == plan.Chapter.Id);
            if (
                row is null
                || row.MangaId != mangaId
                || !string.Equals(row.FileName, plan.FileName, StringComparison.Ordinal)
                || !string.Equals(
                    row.RelativePath,
                    plan.SourceRelativePath,
                    StringComparison.Ordinal
                )
                || row.IsUpscaled != plan.IsUpscaled
                || row.UpscalerProfileId != plan.UpscalerProfileId
            )
            {
                return false;
            }
        }

        return true;
    }
}
