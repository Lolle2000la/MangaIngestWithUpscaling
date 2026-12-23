using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.ChapterManagement;
using MangaIngestWithUpscaling.Services.ChapterMerging;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using Microsoft.EntityFrameworkCore;

namespace MangaIngestWithUpscaling.Services.MangaManagement;

[RegisterScoped]
public class MangaLibraryMover(
    ILogger<MangaLibraryMover> logger,
    ApplicationDbContext dbContext,
    ITaskQueue taskQueue,
    IFileSystem fileSystem,
    IChapterMergePostCommitRecoveryService? postCommitRecoveryService = null
) : IMangaLibraryMover
{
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
            return;
        }

        // Refresh both library navigations from fresh rows so a stale tracked Library object after
        // another process changed its roots cannot resolve files from an old path.
        await RefreshLibraryFromFreshAsync(oldLibrary, cancellationToken);
        await RefreshLibraryFromFreshAsync(targetLibrary, cancellationToken);
        string?[] initialSourceRoots = LibraryMutationValidation.ConfiguredRoots(oldLibrary);
        string?[] initialTargetRoots = LibraryMutationValidation.ConfiguredRoots(targetLibrary);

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
            return;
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
                return;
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
                return;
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
            oldJournalRecovery = await ChapterMergePendingRecovery.RecoverLibraryAsync(
                dbContext,
                oldLibrary,
                logger,
                cancellationToken,
                postCommitRecoveryService is null ? null : postCommitRecoveryService.HandleAsync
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
            return;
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
            targetJournalRecovery = await ChapterMergePendingRecovery.RecoverLibraryAsync(
                dbContext,
                targetLibrary,
                logger,
                cancellationToken,
                postCommitRecoveryService is null ? null : postCommitRecoveryService.HandleAsync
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
            return;
        }

        List<Chapter>? freshChapters = await LoadFreshChaptersForMoveAsync(
            manga,
            cancellationToken
        );
        if (freshChapters is null)
        {
            logger.LogError(
                "Refusing to move manga {MangaId} ({PrimaryTitle}): its fresh chapter rows could not be loaded. No files or database rows were changed.",
                manga.Id,
                manga.PrimaryTitle
            );
            return;
        }

        // Let's get all the target paths we need and ensure they exist.
        // This is where we will move the chapters to.
        var targetNotUpscaledLibraryPath = ChapterArchivePath.SeriesDirectory(
            targetLibrary.NotUpscaledLibraryPath,
            manga.PrimaryTitle
        );

        var targetUpscaledLibraryPath =
            targetLibrary.UpscaledLibraryPath == null
                ? null
                : ChapterArchivePath.SeriesDirectory(
                    targetLibrary.UpscaledLibraryPath,
                    manga.PrimaryTitle
                );

        const string sourceOriginalsSlot = "mover-source-originals";
        const string targetOriginalsSlot = "mover-target-originals";
        var indexWorkspace = new LibraryIndexWorkspace();

        // Pre-flight: resolve every chapter path and probe source/target existence before taking
        // the exclusive library mutation gate. These checks read only filesystem metadata, so the
        // planning gate is held only across the index loads and pure protection evaluations.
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
                logger.LogError(
                    "Refusing to move chapter {FileName} from library {SourceLibraryId}: {Error}. No files or database rows were changed.",
                    chapter.FileName,
                    oldLibrary.Id,
                    sourcePathError
                );
                return;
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
                logger.LogError(
                    "Refusing to move chapter {FileName} to library {TargetLibraryId}: {Error}. No files or database rows were changed.",
                    chapter.FileName,
                    targetLibrary.Id,
                    targetPathError
                );
                return;
            }

            if (File.Exists(targetPath) || fileSystem.FileExists(targetPath))
            {
                logger.LogError(
                    "Refusing to move chapter {FileName} to {TargetPath}: the target already exists and would be overwritten. No files or database rows were changed.",
                    chapter.FileName,
                    targetPath
                );
                return;
            }

            if (!(File.Exists(sourcePath) || fileSystem.FileExists(sourcePath)))
            {
                logger.LogError(
                    "Refusing to move chapter {FileName}: the source archive {SourcePath} does not exist. No files or database rows were changed.",
                    chapter.FileName,
                    sourcePath
                );
                return;
            }

            movePlan.Add(new ChapterMovePlan(chapter, sourcePath, targetPath, targetRelativePath));
        }

        // One planning batch covers the union of both libraries' configured roots so a completed
        // library-wide mutation cannot stale either validated index between loading and the
        // planning evaluations; it is released before the target-directory session or any
        // boundary move acquires its own gate.
        string?[] planningRoots = LibraryMutationValidation
            .ConfiguredRoots(oldLibrary)
            .Concat(LibraryMutationValidation.ConfiguredRoots(targetLibrary))
            .Where(root => !string.IsNullOrWhiteSpace(root))
            .Select(root => root!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        OriginalArchiveIndex? sourceOriginals = null;
        OriginalArchiveIndex? targetOriginals = null;
        LibraryMutationBatch planningBatch = await LibraryArchiveMutationGate.AcquireBatchAsync(
            planningRoots,
            cancellationToken
        );
        try
        {
            sourceOriginals =
                await OriginalArchiveProtectionPreflight.TryLoadValidatedUnderHeldBatchAsync(
                    dbContext,
                    oldLibrary,
                    planningBatch,
                    logger,
                    cancellationToken
                );
            targetOriginals = sourceOriginals is null
                ? null
                : await OriginalArchiveProtectionPreflight.TryLoadValidatedUnderHeldBatchAsync(
                    dbContext,
                    targetLibrary,
                    planningBatch,
                    logger,
                    cancellationToken
                );
            if (sourceOriginals is null || targetOriginals is null)
            {
                logger.LogError(
                    "Refusing to move manga {MangaId} ({PrimaryTitle}) from library {SourceLibraryId} to library {TargetLibraryId}: the original archive index is incomplete or could not be validated (source: {SourceReason}, target: {TargetReason}). No files or database rows were changed.",
                    manga.Id,
                    manga.PrimaryTitle,
                    oldLibrary.Id,
                    targetLibrary.Id,
                    sourceOriginals is null
                        ? OriginalArchiveProtectionPreflight.SessionUnavailableRefusalReason
                        : "current",
                    targetOriginals is null
                        ? OriginalArchiveProtectionPreflight.SessionUnavailableRefusalReason
                        : "current"
                );
                return;
            }

            // Seed the operation-scoped workspace with independent clones of the validated
            // preflight snapshots. The boundary invalidates the protected-parameter instances it
            // is handed after every move, so the stored snapshots must not share identity with
            // them; the clones keep the same version baseline while surviving the boundary's
            // invalidation.
            indexWorkspace.Seed(
                sourceOriginalsSlot,
                LibraryRootSet.Create(LibraryMutationValidation.ConfiguredRoots(oldLibrary)),
                sourceOriginals.Clone()
            );
            indexWorkspace.Seed(
                targetOriginalsSlot,
                LibraryRootSet.Create(LibraryMutationValidation.ConfiguredRoots(targetLibrary)),
                targetOriginals.Clone()
            );

            // Pre-flight: validate every original move path and protected-original identity before
            // any file or database mutation. A source must be the chapter's own original in the
            // source library and the target must be distinct from every original in the target
            // library; an existing target is never overwritten.
            foreach (ChapterMovePlan plan in movePlan)
            {
                ArchiveDecision sourceDecision = sourceOriginals.Evaluate(
                    plan.SourcePath,
                    plan.Chapter.Id,
                    operationTargetsOwnOriginal: true,
                    logger
                );
                if (sourceDecision.Action != ArchiveMutationDecision.Proceed)
                {
                    logger.LogError(
                        "Refusing to move chapter {FileName} ({ChapterId}) from {SourcePath}: {Reason}. No files or database rows were changed.",
                        plan.Chapter.FileName,
                        plan.Chapter.Id,
                        plan.SourcePath,
                        sourceDecision.Reason
                    );
                    return;
                }

                ArchiveDecision targetDecision = targetOriginals.Evaluate(
                    plan.TargetPath,
                    plan.Chapter.Id,
                    operationTargetsOwnOriginal: false,
                    logger
                );
                if (targetDecision.Action != ArchiveMutationDecision.Proceed)
                {
                    logger.LogError(
                        "Refusing to move chapter {FileName} ({ChapterId}) to {TargetPath}: {Reason}. No files or database rows were changed.",
                        plan.Chapter.FileName,
                        plan.Chapter.Id,
                        plan.TargetPath,
                        targetDecision.Reason
                    );
                    return;
                }
            }
        }
        finally
        {
            planningBatch.Dispose();
        }

        if (sourceOriginals is null || targetOriginals is null)
        {
            return;
        }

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
            return;
        }

        // The directory gate may have waited for a writer. Re-read both libraries from fresh rows
        // and refuse if any configured root changed while waiting, so files are never moved using a
        // stale root path resolved before the wait.
        await RefreshLibraryFromFreshAsync(oldLibrary, cancellationToken);
        await RefreshLibraryFromFreshAsync(targetLibrary, cancellationToken);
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
            return;
        }

        if (!await AreMovePlanRowsCurrentAsync(manga, movePlan, cancellationToken))
        {
            logger.LogError(
                "Refusing to move manga {MangaId} ({PrimaryTitle}) to library {TargetLibraryId}: the chapter rows changed while waiting for the library mutation gate. No files or database rows were changed.",
                manga.Id,
                manga.PrimaryTitle,
                targetLibrary.Id
            );
            return;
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
        var completedMoves = new List<ChapterMovePlan>();
        var movedTargetEntries = new List<OriginalArchiveEntry>();
        var sourceDirectoriesToClean = new List<string>();
        FreshOriginalArchiveIndexLoader freshSourceOriginalsLoader =
            indexWorkspace.CreateFreshLoaderAdapter(
                sourceOriginalsSlot,
                LibraryRootSet.Create(LibraryMutationValidation.ConfiguredRoots(oldLibrary)),
                ct => OriginalArchiveIndex.LoadForLibraryAsync(dbContext, oldLibrary, ct)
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

                completedMoves.Add(plan);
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
                "Failed to move manga {MangaId} ({PrimaryTitle}) to library {TargetLibraryId}. Restoring {MovedCount} already-moved chapter file(s) and leaving the database unchanged.",
                manga.Id,
                manga.PrimaryTitle,
                targetLibrary.Id,
                completedMoves.Count
            );
            await RollBackMovesAsync(completedMoves, oldLibrary, targetLibrary);
            return;
        }

        // All file moves succeeded; now update the database and save once. The save runs under the
        // library mutation gate for both libraries and publishes its version only after it commits,
        // so a snapshot cannot capture the moved rows with a still-current pre-save version.
        // A save failure moves the files back and restores the entity values so the row is never
        // aimed at a missing target.
        var previousLibrary = oldLibrary;
        int previousLibraryId = manga.LibraryId;
        var previousRelativePaths = movePlan.ToDictionary(
            plan => plan.Chapter,
            plan => plan.Chapter.RelativePath
        );
        string?[] graphRoots = LibraryGraphMutationVersioning.ConfiguredRoots(
            oldLibrary,
            targetLibrary
        );

        try
        {
            manga.Library = targetLibrary;
            manga.LibraryId = targetLibrary.Id;
            foreach (ChapterMovePlan plan in movePlan)
            {
                plan.Chapter.RelativePath = plan.TargetRelativePath;
            }

            await LibraryGraphMutationVersioning.SaveGraphChangesAsync(
                dbContext,
                graphRoots,
                ct => dbContext.SaveChangesAsync(ct),
                cancellationToken
            );
        }
        catch (Exception ex)
        {
            manga.Library = previousLibrary;
            manga.LibraryId = previousLibraryId;
            foreach (ChapterMovePlan plan in movePlan)
            {
                plan.Chapter.RelativePath = previousRelativePaths[plan.Chapter];
            }

            logger.LogError(
                ex,
                "Failed to save the database changes for moving manga {MangaId} ({PrimaryTitle}) to library {TargetLibraryId}. Restoring {MovedCount} moved chapter file(s) and leaving the row in source library {SourceLibraryId}.",
                manga.Id,
                manga.PrimaryTitle,
                targetLibrary.Id,
                completedMoves.Count,
                oldLibrary.Id
            );
            await RollBackMovesAsync(completedMoves, oldLibrary, targetLibrary);
            return;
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
        OriginalArchiveIndex reloaded = await OriginalArchiveIndex.LoadForLibraryAsync(
            dbContext,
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

    private async Task RollBackMovesAsync(
        IReadOnlyList<ChapterMovePlan> completedMoves,
        Library oldLibrary,
        Library targetLibrary
    )
    {
        for (int i = completedMoves.Count - 1; i >= 0; i--)
        {
            ChapterMovePlan plan = completedMoves[i];
            try
            {
                // Rollback must complete even if the caller was cancelled, so it uses no token.
                OriginalArchiveIndex sourceOriginals =
                    await OriginalArchiveIndex.LoadForLibraryAsync(
                        dbContext,
                        oldLibrary,
                        CancellationToken.None
                    );
                OriginalArchiveIndex targetOriginals =
                    await OriginalArchiveIndex.LoadForLibraryAsync(
                        dbContext,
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
                            OriginalArchiveIndex.LoadForLibraryAsync(dbContext, oldLibrary, ct),
                        freshMovedOriginalsLoader: ct =>
                            OriginalArchiveIndex.LoadForLibraryAsync(dbContext, targetLibrary, ct)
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
                ct => OriginalArchiveIndex.LoadForLibraryAsync(dbContext, targetLibrary, ct)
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
            await RefreshLibraryFromFreshAsync(targetLibrary, cancellationToken);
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
                ct => OriginalArchiveIndex.LoadForLibraryAsync(dbContext, oldLibrary, ct)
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
        string TargetRelativePath
    );

    private async Task<List<Chapter>?> LoadFreshChaptersForMoveAsync(
        Manga manga,
        CancellationToken cancellationToken
    )
    {
        await using ApplicationDbContext? freshContext =
            ChapterMergePendingRecovery.TryCreateFreshDbContext(dbContext);
        ApplicationDbContext queryContext = freshContext ?? dbContext;
        List<Chapter> freshRows = await queryContext
            .Chapters.AsNoTracking()
            .Where(c => c.MangaId == manga.Id)
            .ToListAsync(cancellationToken);

        var trackedChapters = new Dictionary<int, Chapter>();
        foreach (var entry in dbContext.ChangeTracker.Entries<Chapter>())
        {
            if (entry.State is EntityState.Unchanged or EntityState.Modified)
            {
                trackedChapters[entry.Entity.Id] = entry.Entity;
            }
        }

        var freshChapters = new List<Chapter>(freshRows.Count);
        foreach (Chapter fresh in freshRows)
        {
            if (!trackedChapters.TryGetValue(fresh.Id, out Chapter? tracked))
            {
                tracked = await dbContext.Chapters.FirstOrDefaultAsync(
                    c => c.Id == fresh.Id,
                    cancellationToken
                );
                if (tracked is null)
                {
                    continue;
                }
            }

            tracked.FileName = fresh.FileName;
            tracked.RelativePath = fresh.RelativePath;
            tracked.IsUpscaled = fresh.IsUpscaled;
            tracked.UpscalerProfileId = fresh.UpscalerProfileId;
            tracked.MangaId = fresh.MangaId;
            tracked.Manga ??= manga;
            freshChapters.Add(tracked);
        }

        return freshChapters;
    }

    private async Task RefreshLibraryFromFreshAsync(
        Library library,
        CancellationToken cancellationToken
    )
    {
        await using ApplicationDbContext? freshContext =
            ChapterMergePendingRecovery.TryCreateFreshDbContext(dbContext);
        ApplicationDbContext queryContext = freshContext ?? dbContext;
        Library? fresh = await queryContext
            .Libraries.AsNoTracking()
            .FirstOrDefaultAsync(candidate => candidate.Id == library.Id, cancellationToken);
        if (fresh is null)
        {
            return;
        }

        if (dbContext.Entry(library).State == EntityState.Detached)
        {
            dbContext.Libraries.Attach(library);
        }

        dbContext.Entry(library).CurrentValues.SetValues(fresh);
    }

    private async Task<bool> AreMovePlanRowsCurrentAsync(
        Manga manga,
        IReadOnlyList<ChapterMovePlan> movePlan,
        CancellationToken cancellationToken
    )
    {
        await using ApplicationDbContext? freshContext =
            ChapterMergePendingRecovery.TryCreateFreshDbContext(dbContext);
        ApplicationDbContext queryContext = freshContext ?? dbContext;
        List<Chapter> freshRows = await queryContext
            .Chapters.AsNoTracking()
            .Where(c => c.MangaId == manga.Id)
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
                || !string.Equals(
                    row.RelativePath,
                    plan.Chapter.RelativePath,
                    StringComparison.Ordinal
                )
                || !string.Equals(row.FileName, plan.Chapter.FileName, StringComparison.Ordinal)
            )
            {
                return false;
            }
        }

        return true;
    }
}
