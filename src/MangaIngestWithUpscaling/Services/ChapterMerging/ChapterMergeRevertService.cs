using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.Integrations;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.ChapterRecognition;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace MangaIngestWithUpscaling.Services.ChapterMerging;

[RegisterScoped]
public class ChapterMergeRevertService(
    ApplicationDbContext dbContext,
    IChapterPartMerger chapterPartMerger,
    IChapterChangedNotifier chapterChangedNotifier,
    IUpscalerJsonHandlingService upscalerJsonHandlingService,
    ITaskQueue taskQueue,
    IStringLocalizer<ChapterMergeRevertService> localizer,
    ILogger<ChapterMergeRevertService> logger
) : IChapterMergeRevertService
{
    public async Task<List<Chapter>> RevertMergedChapterAsync(
        Chapter chapter,
        CancellationToken cancellationToken = default
    )
    {
        // Load chapter dependencies
        if (!dbContext.Entry(chapter).Reference(c => c.Manga).IsLoaded)
        {
            await dbContext.Entry(chapter).Reference(c => c.Manga).LoadAsync(cancellationToken);
        }

        if (!dbContext.Entry(chapter.Manga).Reference(m => m.Library).IsLoaded)
        {
            await dbContext
                .Entry(chapter.Manga)
                .Reference(m => m.Library)
                .LoadAsync(cancellationToken);
        }

        Library library = chapter.Manga.Library;
        if (!string.IsNullOrWhiteSpace(library.UpscaledLibraryPath))
        {
            ArchiveDecision rootDecision = await ArchiveFileSafety.EvaluateLibraryRootAliasesAsync(
                library.NotUpscaledLibraryPath,
                library.UpscaledLibraryPath,
                logger,
                cancellationToken
            );
            if (rootDecision.Action != ArchiveMutationDecision.Proceed)
            {
                string reason =
                    $"Refusing to revert merged chapter {chapter.FileName}: library {library.Id} roots are equal, aliased or unavailable ({rootDecision.Reason}). No files or database rows were changed.";
                logger.LogError(reason);
                throw new InvalidOperationException(reason);
            }
        }
        else if (
            string.IsNullOrWhiteSpace(library.NotUpscaledLibraryPath)
            || !Directory.Exists(library.NotUpscaledLibraryPath)
        )
        {
            string reason =
                $"Refusing to revert merged chapter {chapter.FileName}: the not-upscaled library root '{library.NotUpscaledLibraryPath}' is not configured or unavailable. No files or database rows were changed.";
            logger.LogError(reason);
            throw new InvalidOperationException(reason);
        }

        if (
            !ChapterArchivePath.TryResolveForMutation(
                chapter,
                library.NotUpscaledLibraryPath,
                out string mergedChapterPath,
                out string mergedPathError
            )
        )
        {
            string reason =
                $"Refusing to revert merged chapter {chapter.FileName}: {mergedPathError}. No files or database rows were changed.";
            logger.LogError(reason);
            throw new InvalidOperationException(reason);
        }

        OriginalArchiveIndex protectedOriginals = await OriginalArchiveIndex.LoadForLibraryAsync(
            dbContext,
            library,
            cancellationToken
        );
        if (!protectedOriginals.IsComplete)
        {
            string reason =
                $"Refusing to revert merged chapter {chapter.FileName}: the original archive index is incomplete ({protectedOriginals.FailureReason}). No files or database rows were changed.";
            logger.LogError(reason);
            throw new InvalidOperationException(reason);
        }

        // Canonical lock order: acquire the library mutation gate for the owning library roots
        // before the chapter path gate. The session validates a versioned, current, root-covering
        // index under the held library gate (reloading through a fresh loader when the supplied
        // index is stale or pre-epoch) and publishes the mutation version while the library gate is
        // still held on completion or partial failure. Nested restore/delete helpers share this
        // held batch instead of re-acquiring the non-reentrant library gate.
        string?[] libraryRoots = ChapterMergeLibraryMutation.Roots(library);
        LibraryMutationSession? acquiredRevertSession =
            await LibraryMutationSession.TryAcquireAsync(
                libraryRoots,
                protectedOriginals,
                ct =>
                    ChapterMergeLibraryMutation.LoadFreshUnderHeldGateAsync(
                        protectedOriginals,
                        libraryRoots,
                        async reloadCt =>
                            await OriginalArchiveIndex.LoadForLibraryAsync(
                                dbContext,
                                library,
                                reloadCt
                            ),
                        "revert merged chapter",
                        logger,
                        ct
                    ),
                logger,
                cancellationToken
            );
        if (acquiredRevertSession is null)
        {
            string reason =
                $"Refusing to revert merged chapter {chapter.FileName}: no complete fresh original archive index is available under the library mutation gate. No files or database rows were changed.";
            logger.LogError(reason);
            throw new InvalidOperationException(reason);
        }

        await using LibraryMutationSession revertSession = acquiredRevertSession;
        protectedOriginals = revertSession.Index;

        // Held from here until the restored parts are persisted: the parts are restored from that
        // file and its part list is read below, so a merge appending pages between the read and the
        // save would have them dropped with it. The merge takes the same key before it reads the
        // chapter. The held library session keeps the library gate across the later boundary delete.
        IDisposable chapterLock = await ChapterArchiveWriteGate.AcquireAsync(
            mergedChapterPath,
            cancellationToken
        );

        MergedChapterInfo? mergeInfo = null;
        List<Chapter> restoredChapterEntities = [];
        int partCount = 0;

        try
        {
            mergeInfo = await GetMergeInfoAsync(chapter, cancellationToken);
            if (mergeInfo == null)
            {
                throw new InvalidOperationException(
                    localizer["Error_NotAMergedChapter", chapter.FileName]
                );
            }

            if (!File.Exists(mergedChapterPath))
            {
                throw new FileNotFoundException(
                    localizer["Error_MergedChapterFileNotFound", mergedChapterPath]
                );
            }

            // If a partial upscaling repair task was scheduled for this merged chapter, cancel it now to avoid wasted work
            await CancelPendingRepairTaskForChapterAsync(chapter.Id, cancellationToken);

            // Get original parts information from strongly typed property
            List<OriginalChapterPart>? originalParts = mergeInfo.OriginalParts;
            if (originalParts == null || !originalParts.Any())
            {
                throw new InvalidOperationException(localizer["Error_InvalidMergeInfo"]);
            }

            partCount = originalParts.Count;
            logger.LogInformation(
                "Reverting merged chapter {ChapterFile} to {PartCount} original parts",
                chapter.FileName,
                originalParts.Count
            );

            // Restore the parts next to the merged archive the row points at, so the restored rows
            // and the bytes they describe stay in one directory.
            string seriesDirectory = ChapterArchivePath.DirectoryIn(
                chapter,
                library.NotUpscaledLibraryPath
            );

            // Chapters of this manga with the restored filenames are removed by the same save
            // (CleanupExistingChaptersAsync), so their rows do not protect those exact output paths.
            HashSet<string> restoredFileNames = originalParts
                .Select(part => part.FileName)
                .ToHashSet(StringComparer.Ordinal);
            List<int> replacedChapterIds = await dbContext
                .Chapters.Where(c =>
                    c.MangaId == chapter.MangaId && restoredFileNames.Contains(c.FileName)
                )
                .Select(c => c.Id)
                .ToListAsync(cancellationToken);
            OriginalArchiveIndex restoreGuardIndex =
                replacedChapterIds.Count == 0
                    ? protectedOriginals
                    : protectedOriginals.WithEntries(
                        protectedOriginals.Entries.Where(entry =>
                            !replacedChapterIds.Contains(entry.ChapterId)
                        )
                    );

            // Never write a restored part over a protected original (including an internal symlink
            // resolving at another chapter's original).
            GuardRestoreOutputPathsAgainstOriginals(
                restoreGuardIndex,
                chapter,
                seriesDirectory,
                originalParts,
                library.NotUpscaledLibraryPath,
                "Restored original chapter part"
            );

            MergePublishGuard restoreGuard = new(
                library.NotUpscaledLibraryPath,
                restoreGuardIndex,
                OwnerChapterId: chapter.Id,
                OperationTargetsOwnOriginal: false,
                ReloadProtectedOriginals: ct =>
                    OriginalArchiveIndex.LoadForLibraryAsync(dbContext, library, ct),
                LibraryRoots: libraryRoots
            );

            // Restore the original parts through the library-gate/version-aware path so writes are
            // validated against the fresh versioned index under the held library and chapter gates,
            // marked before the first write and version-published while the library gate is held.
            List<FoundChapter> restoredChapters = await (
                chapterPartMerger is IChapterPartMergerGuarded guardedMerger
                    ? guardedMerger.RestoreChapterPartsAsync(
                        mergedChapterPath,
                        originalParts,
                        seriesDirectory,
                        cancellationToken,
                        restoreGuard,
                        revertSession.Batch,
                        restoreGuardIndex
                    )
                    : chapterPartMerger.RestoreChapterPartsAsync(
                        mergedChapterPath,
                        originalParts,
                        seriesDirectory,
                        cancellationToken
                    )
            );

            // Clean up any existing chapters with the same filenames to avoid constraint violations.
            // The removals are persisted in the same SaveChangesAsync as the restored rows.
            await CleanupExistingChaptersAsync(
                restoredChapters,
                chapter.MangaId,
                chapter.IsUpscaled,
                cancellationToken
            );

            // Create Chapter entities for the restored parts
            foreach (FoundChapter restoredChapter in restoredChapters)
            {
                // Create chapter entity
                var chapterEntity = new Chapter
                {
                    FileName = restoredChapter.FileName,
                    Manga = chapter.Manga,
                    MangaId = chapter.MangaId,
                    RelativePath = Path.GetRelativePath(
                        library.NotUpscaledLibraryPath,
                        Path.Combine(seriesDirectory, restoredChapter.FileName)
                    ),
                    IsUpscaled = chapter.IsUpscaled,
                    UpscalerProfileId = chapter.UpscalerProfileId,
                    UpscalerProfile = chapter.UpscalerProfile,
                };

                dbContext.Chapters.Add(chapterEntity);
                restoredChapterEntities.Add(chapterEntity);

                // Notify about the new chapter
                _ = chapterChangedNotifier.Notify(chapterEntity, false);
            }

            // Remove the merged chapter (but keep merge info for upscaled restoration)
            dbContext.Chapters.Remove(chapter);

            // Persist cleanup, restored rows and merged removal in one save. The merged archive is
            // deleted only after this succeeds, so a failed save leaves it recoverable.
            await dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to revert merged chapter {ChapterFile}", chapter.FileName);
            throw;
        }
        finally
        {
            chapterLock.Dispose();
        }

        // Delete the merged archive through the mutation boundary only after the database changes
        // persisted. The restored rows are now recorded originals, so reload the index from the
        // database before validating any further mutation; a failed reload preserves everything.
        OriginalArchiveIndex? reloadedOriginals = await ReloadProtectedOriginalsAsync(
            library,
            chapter.FileName,
            cancellationToken
        );
        if (reloadedOriginals is null)
        {
            logger.LogError(
                "Merged chapter archive {MergedPath} was preserved after revert because a complete fresh original archive index could not be loaded.",
                mergedChapterPath
            );
            return restoredChapterEntities;
        }

        ArchiveDecision mergedDeleteDecision =
            await ArchiveMutationBoundary.DeleteFileWithHeldLibraryGateAsync(
                revertSession.Batch,
                mergedChapterPath,
                library.NotUpscaledLibraryPath,
                logger,
                reloadedOriginals,
                chapter.Id,
                // The merged chapter row was removed by the save, so it is no longer a recorded original;
                // the merged archive must be proven distinct from every restored/other original.
                operationTargetsOwnOriginal: false,
                cancellationToken: cancellationToken
            );
        if (mergedDeleteDecision.Action != ArchiveMutationDecision.Proceed)
        {
            logger.LogError(
                "Merged chapter archive {MergedPath} was preserved after revert because it could not be safely deleted: {Reason}",
                mergedChapterPath,
                mergedDeleteDecision.Reason
            );
        }
        else
        {
            EmptyDirectoryCleanup.DeleteIfEmpty(
                Path.GetDirectoryName(mergedChapterPath),
                logger,
                libraryRoots,
                revertSession.MarkMutationStarting
            );
        }

        // Now create upscaled versions if needed
        if (chapter.IsUpscaled && chapter.UpscalerProfile != null && mergeInfo is not null)
        {
            OriginalArchiveIndex? upscaledRestoreOriginals = reloadedOriginals;
            if (upscaledRestoreOriginals is null || upscaledRestoreOriginals.IsStale)
            {
                upscaledRestoreOriginals = await ReloadProtectedOriginalsAsync(
                    library,
                    chapter.FileName,
                    cancellationToken
                );
            }

            if (
                upscaledRestoreOriginals is null
                || upscaledRestoreOriginals.IsStale
                || !upscaledRestoreOriginals.IsComplete
            )
            {
                logger.LogError(
                    "Preserving upscaled archives while reverting {ChapterFile}: a complete fresh original archive index could not be loaded.",
                    chapter.FileName
                );
            }
            else
            {
                await CreateUpscaledRestoredChaptersAsync(
                    chapter,
                    library,
                    mergeInfo,
                    restoredChapterEntities,
                    upscaledRestoreOriginals,
                    cancellationToken,
                    revertSession,
                    libraryRoots
                );
            }
        }

        logger.LogInformation(
            "Successfully reverted merged chapter {ChapterFile} to {PartCount} original parts",
            chapter.FileName,
            partCount
        );

        return restoredChapterEntities;
    }

    private async Task<OriginalArchiveIndex?> ReloadProtectedOriginalsAsync(
        Library library,
        string chapterFile,
        CancellationToken cancellationToken
    )
    {
        OriginalArchiveIndex reloaded = await OriginalArchiveIndex.LoadForLibraryAsync(
            dbContext,
            library,
            cancellationToken
        );
        if (
            !reloaded.IsComplete
            || reloaded.IsStale
            || !ChapterMergeLibraryMutation.IsVersionedAndCurrentCovering(
                reloaded,
                ChapterMergeLibraryMutation.Roots(library)
            )
        )
        {
            logger.LogError(
                "Refusing further revert mutations for merged chapter {ChapterFile}: the reloaded original archive index is incomplete, stale or pre-epoch ({Reason}). All files were preserved.",
                chapterFile,
                reloaded.IsStale ? "the reloaded index is stale" : reloaded.FailureReason
            );
            return null;
        }

        return reloaded;
    }

    private void GuardRestoreOutputPathsAgainstOriginals(
        OriginalArchiveIndex protectedOriginals,
        Chapter ownerChapter,
        string outputDirectory,
        IEnumerable<OriginalChapterPart> parts,
        string libraryRoot,
        string label
    )
    {
        foreach (OriginalChapterPart part in parts)
        {
            GuardProtectedOriginalPath(
                protectedOriginals,
                ownerChapter.Id,
                Path.Combine(outputDirectory, part.FileName),
                libraryRoot,
                label
            );
        }
    }

    private void GuardProtectedOriginalPath(
        OriginalArchiveIndex protectedOriginals,
        int ownerChapterId,
        string candidatePath,
        string libraryRoot,
        string label
    )
    {
        if (!ArchiveFileSafety.IsStrictlyUnderDirectory(candidatePath, libraryRoot))
        {
            string reason =
                $"{label} '{candidatePath}' is not strictly inside the library root '{libraryRoot}'";
            logger.LogError("Refusing archive operation: {Reason}. No files were changed.", reason);
            throw new InvalidOperationException(reason);
        }

        ArchiveDecision decision = protectedOriginals.Evaluate(
            candidatePath,
            ownerChapterId,
            operationTargetsOwnOriginal: false,
            logger
        );
        if (decision.Action != ArchiveMutationDecision.Proceed)
        {
            string reason =
                $"{label} '{candidatePath}' conflicts with a protected original archive: {decision.Reason}";
            logger.LogError("Refusing archive operation: {Reason}. No files were changed.", reason);
            throw new InvalidOperationException(reason);
        }
    }

    public async Task<bool> CanRevertChapterAsync(
        Chapter chapter,
        CancellationToken cancellationToken = default
    )
    {
        MergedChapterInfo? mergeInfo = await GetMergeInfoAsync(chapter, cancellationToken);
        return mergeInfo != null;
    }

    public async Task<MergedChapterInfo?> GetMergeInfoAsync(
        Chapter chapter,
        CancellationToken cancellationToken = default
    )
    {
        return await dbContext.MergedChapterInfos.FirstOrDefaultAsync(
            m => m.ChapterId == chapter.Id,
            cancellationToken
        );
    }

    private async Task CreateUpscaledRestoredChaptersAsync(
        Chapter originalChapter,
        Library library,
        MergedChapterInfo? mergeInfo,
        List<Chapter> restoredChapters,
        OriginalArchiveIndex protectedOriginals,
        CancellationToken cancellationToken,
        LibraryMutationSession heldSession,
        IReadOnlyCollection<string?> libraryRoots
    )
    {
        if (
            !ChapterArchivePath.TryResolveForMutation(
                originalChapter,
                library.UpscaledLibraryPath!,
                out string upscaledMergedChapterPath,
                out string upscaledPathError
            )
        )
        {
            string reason =
                $"Refusing to restore upscaled chapter parts: {upscaledPathError}. The upscaled merged archive was preserved.";
            logger.LogError(reason);
            throw new InvalidOperationException(reason);
        }

        if (!File.Exists(upscaledMergedChapterPath))
        {
            logger.LogWarning(
                "Upscaled merged chapter file not found: {UpscaledPath}, will check for pending repair tasks and individual parts",
                upscaledMergedChapterPath
            );

            // Corner case 2: Check if there's a pending RepairUpscaleTask that hasn't completed yet
            await HandleMissingUpscaledChapterWithPendingRepairAsync(
                originalChapter,
                library,
                mergeInfo,
                restoredChapters,
                protectedOriginals,
                cancellationToken,
                heldSession,
                libraryRoots
            );
            return;
        }

        // Restore the upscaled parts beside the upscaled merged archive the row points at
        string upscaledSeriesDirectory = ChapterArchivePath.DirectoryIn(
            originalChapter,
            library.UpscaledLibraryPath!
        );
        if (!Directory.Exists(upscaledSeriesDirectory))
        {
            heldSession.MarkMutationStarting();
        }

        Directory.CreateDirectory(upscaledSeriesDirectory);

        // Get the merge info to know the original parts structure
        if (mergeInfo?.OriginalParts == null)
        {
            logger.LogWarning("No merge info found for upscaled chapter restoration, skipping");
            return;
        }

        // Corner case 1: Check if this was a partial merge that was later completed
        // We need to verify that the upscaled file contains all expected pages
        await HandlePotentialPartialMergeRevertAsync(
            originalChapter,
            library,
            mergeInfo,
            upscaledMergedChapterPath,
            upscaledSeriesDirectory,
            restoredChapters,
            protectedOriginals,
            cancellationToken,
            heldSession,
            libraryRoots
        );
    }

    private async Task HandleMissingUpscaledChapterWithPendingRepairAsync(
        Chapter originalChapter,
        Library library,
        MergedChapterInfo? mergeInfo,
        List<Chapter> restoredChapters,
        OriginalArchiveIndex protectedOriginals,
        CancellationToken cancellationToken,
        LibraryMutationSession heldSession,
        IReadOnlyCollection<string?> libraryRoots
    )
    {
        if (mergeInfo?.OriginalParts == null)
        {
            logger.LogWarning("No merge info available for missing upscaled chapter restoration");
            return;
        }

        // Check if there are any individual upscaled parts that we can restore
        string upscaledSeriesDirectory = ChapterArchivePath.DirectoryIn(
            originalChapter,
            library.UpscaledLibraryPath!
        );

        var availableUpscaledParts = new List<OriginalChapterPart>();
        var missingUpscaledParts = new List<OriginalChapterPart>();

        foreach (var originalPart in mergeInfo.OriginalParts)
        {
            string upscaledPartPath = Path.Combine(upscaledSeriesDirectory, originalPart.FileName);
            if (File.Exists(upscaledPartPath))
            {
                availableUpscaledParts.Add(originalPart);
            }
            else
            {
                missingUpscaledParts.Add(originalPart);
            }
        }

        if (availableUpscaledParts.Any())
        {
            logger.LogInformation(
                "Found {AvailableCount} upscaled parts available for restoration out of {TotalCount} total parts. "
                    + "Missing parts: {MissingParts}",
                availableUpscaledParts.Count,
                mergeInfo.OriginalParts.Count,
                string.Join(", ", missingUpscaledParts.Select(p => p.FileName))
            );

            // Restore only the available upscaled parts
            foreach (var availablePart in availableUpscaledParts)
            {
                string upscaledPartPath = Path.Combine(
                    upscaledSeriesDirectory,
                    availablePart.FileName
                );

                // Never rewrite an archive that resolves to a protected original (for example an
                // internal symlink pointing at another chapter's original).
                GuardProtectedOriginalPath(
                    protectedOriginals,
                    originalChapter.Id,
                    upscaledPartPath,
                    library.UpscaledLibraryPath!,
                    "Upscaled chapter part"
                );

                // Add upscaler.json to the existing upscaled part. The service publishes through a
                // sibling temp so the restored part is never open for writing while something reads it.
                heldSession.MarkMutationStarting();
                await upscalerJsonHandlingService.WriteUpscalerJsonToChapterAsync(
                    upscaledPartPath,
                    originalChapter.UpscalerProfile!,
                    cancellationToken
                );
            }

            // Schedule upscale tasks for the missing parts
            if (missingUpscaledParts.Any())
            {
                await ScheduleUpscaleTasksForMissingPartsAsync(
                    missingUpscaledParts,
                    originalChapter,
                    library,
                    restoredChapters,
                    cancellationToken
                );
            }
        }
        else
        {
            logger.LogInformation(
                "No upscaled parts found for restoration. All parts will need to be upscaled from scratch."
            );

            // Schedule upscale tasks for all parts since none exist
            await ScheduleUpscaleTasksForMissingPartsAsync(
                mergeInfo.OriginalParts.ToList(),
                originalChapter,
                library,
                restoredChapters,
                cancellationToken
            );
        }
    }

    private async Task HandlePotentialPartialMergeRevertAsync(
        Chapter originalChapter,
        Library library,
        MergedChapterInfo mergeInfo,
        string upscaledMergedChapterPath,
        string upscaledSeriesDirectory,
        List<Chapter> restoredChapters,
        OriginalArchiveIndex protectedOriginals,
        CancellationToken cancellationToken,
        LibraryMutationSession heldSession,
        IReadOnlyCollection<string?> libraryRoots
    )
    {
        int restoredCount = 0;
        try
        {
            // The restore writes upscaled part files from the merged archive; never write over a
            // protected original and never delete the merged archive before the restore succeeded.
            GuardRestoreOutputPathsAgainstOriginals(
                protectedOriginals,
                originalChapter,
                upscaledSeriesDirectory,
                mergeInfo.OriginalParts,
                library.UpscaledLibraryPath!,
                "Restored upscaled chapter part"
            );

            // Same reason as the regular chapter: the parts come out of the file this method deletes.
            using (
                IDisposable upscaledChapterLock = await ChapterArchiveWriteGate.AcquireAsync(
                    upscaledMergedChapterPath,
                    cancellationToken
                )
            )
            {
                MergePublishGuard upscaledRestoreGuard = new(
                    library.UpscaledLibraryPath!,
                    protectedOriginals,
                    OwnerChapterId: originalChapter.Id,
                    OperationTargetsOwnOriginal: false,
                    ReloadProtectedOriginals: ct =>
                        OriginalArchiveIndex.LoadForLibraryAsync(dbContext, library, ct),
                    LibraryRoots: libraryRoots
                );

                // Restore the upscaled chapter parts through the held library-gate/version-aware
                // path using the same logic as regular restoration.
                List<FoundChapter> upscaledRestoredChapters = await (
                    chapterPartMerger is IChapterPartMergerGuarded guardedMerger
                        ? guardedMerger.RestoreChapterPartsAsync(
                            upscaledMergedChapterPath,
                            mergeInfo.OriginalParts,
                            upscaledSeriesDirectory,
                            cancellationToken,
                            upscaledRestoreGuard,
                            heldSession.Batch,
                            protectedOriginals
                        )
                        : chapterPartMerger.RestoreChapterPartsAsync(
                            upscaledMergedChapterPath,
                            mergeInfo.OriginalParts,
                            upscaledSeriesDirectory,
                            cancellationToken
                        )
                );

                // The guarded restore invalidated the pre-restore snapshot once it wrote; reload a
                // fresh versioned index under the still-held library gate before the metadata writes
                // and the merged-archive delete so those steps never authorize from a stale index.
                protectedOriginals = await ReloadProtectedOriginalsAsync(
                    library,
                    originalChapter.FileName,
                    cancellationToken
                )
                    ?? throw new InvalidOperationException(
                        $"Refusing to finish restoring upscaled chapter parts from '{upscaledMergedChapterPath}': no complete fresh original archive index is available under the held library mutation gate."
                    );

                // Verify that all expected parts were restored
                var restoredFileNames = upscaledRestoredChapters
                    .Select(c => c.FileName)
                    .ToHashSet();
                var expectedFileNames = mergeInfo.OriginalParts.Select(p => p.FileName).ToHashSet();
                var missingFromRestoration = expectedFileNames.Except(restoredFileNames).ToList();

                if (missingFromRestoration.Any())
                {
                    logger.LogWarning(
                        "Restored upscaled chapter is missing {MissingCount} parts: {MissingParts}. "
                            + "This suggests the merged file was from a partial merge that wasn't completed by RepairUpscaleTask.",
                        missingFromRestoration.Count,
                        string.Join(", ", missingFromRestoration)
                    );

                    // Corner case 1: Schedule upscale tasks for the missing parts
                    List<OriginalChapterPart> missingParts = mergeInfo
                        .OriginalParts.Where(p => missingFromRestoration.Contains(p.FileName))
                        .ToList();
                    await ScheduleUpscaleTasksForMissingPartsAsync(
                        missingParts,
                        originalChapter,
                        library,
                        restoredChapters,
                        cancellationToken
                    );
                }

                // Add upscaler.json to each restored upscaled part
                foreach (FoundChapter upscaledRestoredChapter in upscaledRestoredChapters)
                {
                    string upscaledChapterPath = Path.Combine(
                        upscaledSeriesDirectory,
                        upscaledRestoredChapter.FileName
                    );
                    GuardProtectedOriginalPath(
                        protectedOriginals,
                        originalChapter.Id,
                        upscaledChapterPath,
                        library.UpscaledLibraryPath!,
                        "Restored upscaled chapter part"
                    );

                    // Add upscaler.json to the upscaled chapter; see the note above on the publish.
                    heldSession.MarkMutationStarting();
                    await upscalerJsonHandlingService.WriteUpscalerJsonToChapterAsync(
                        upscaledChapterPath,
                        originalChapter.UpscalerProfile!,
                        cancellationToken
                    );
                }

                restoredCount = upscaledRestoredChapters.Count;
            }
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Failed to restore upscaled chapter parts from {MergedFile}. "
                    + "Will attempt to schedule individual upscale tasks for all parts.",
                Path.GetFileName(upscaledMergedChapterPath)
            );

            // Fallback: Schedule upscale tasks for all original parts
            await ScheduleUpscaleTasksForMissingPartsAsync(
                mergeInfo.OriginalParts.ToList(),
                originalChapter,
                library,
                restoredChapters,
                cancellationToken
            );
            return;
        }

        // Delete the upscaled merged chapter file only after the restored parts and their metadata
        // were written, through the boundary as distinct from every protected original (an internal
        // symlink pointing at another chapter's original is refused and preserved).
        ArchiveDecision deleteDecision =
            await ArchiveMutationBoundary.DeleteFileWithHeldLibraryGateAsync(
                heldSession.Batch,
                upscaledMergedChapterPath,
                library.UpscaledLibraryPath!,
                logger,
                protectedOriginals,
                originalChapter.Id,
                operationTargetsOwnOriginal: false,
                cancellationToken: cancellationToken
            );
        if (deleteDecision.Action != ArchiveMutationDecision.Proceed)
        {
            logger.LogError(
                "Upscaled merged chapter archive {MergedPath} was preserved because it could not be safely deleted: {Reason}",
                upscaledMergedChapterPath,
                deleteDecision.Reason
            );
            return;
        }

        logger.LogInformation(
            "Restored {Count} upscaled chapter parts from {MergedFile}",
            restoredCount,
            Path.GetFileName(upscaledMergedChapterPath)
        );
    }

    private async Task ScheduleUpscaleTasksForMissingPartsAsync(
        List<OriginalChapterPart> missingParts,
        Chapter originalChapter,
        Library library,
        List<Chapter> restoredChapters,
        CancellationToken cancellationToken
    )
    {
        if (!missingParts.Any() || originalChapter.UpscalerProfile == null)
        {
            return;
        }

        // Find the restored Chapter entities for the missing parts by filename within the same manga from provided list
        HashSet<string> missingFileNames = missingParts
            .Select(p => p.FileName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        List<Chapter> chaptersToUpscale = restoredChapters
            .Where(c =>
                c.MangaId == originalChapter.MangaId && missingFileNames.Contains(c.FileName)
            )
            .ToList();

        // Log if some parts couldn't be located (should be rare)
        HashSet<string> foundSet = chaptersToUpscale
            .Select(c => c.FileName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        List<string> notFound = missingFileNames.Except(foundSet).ToList();
        if (notFound.Count != 0)
        {
            logger.LogWarning(
                "Could not find {Count} restored chapters for missing parts: {Parts}. They will be skipped.",
                notFound.Count,
                string.Join(", ", notFound)
            );
        }

        foreach (Chapter partChapter in chaptersToUpscale)
        {
            // Queue an individual upscale task for each missing part using the original chapter's profile
            var task = new UpscaleTask(partChapter, originalChapter.UpscalerProfile!);
            await taskQueue.EnqueueAsync(task);
            logger.LogInformation(
                "Queued individual upscale task for missing part {FileName} (ChapterId {ChapterId})",
                partChapter.FileName,
                partChapter.Id
            );
        }
    }

    private async Task CleanupExistingChaptersAsync(
        List<FoundChapter> restoredChapters,
        int mangaId,
        bool shouldCleanupUpscaledToo,
        CancellationToken cancellationToken
    )
    {
        // Get the filenames of the chapters we're about to restore
        HashSet<string> fileNamesToRestore = restoredChapters.Select(rc => rc.FileName).ToHashSet();

        // Find any existing chapters with the same filenames for this manga
        List<Chapter> existingChapters = await dbContext
            .Chapters.Where(c => c.MangaId == mangaId && fileNamesToRestore.Contains(c.FileName))
            .ToListAsync(cancellationToken);

        if (existingChapters.Any())
        {
            logger.LogInformation(
                "Removing {Count} existing chapters to avoid constraint violations: {FileNames}",
                existingChapters.Count,
                string.Join(", ", existingChapters.Select(c => c.FileName))
            );

            // Remove existing chapters; the caller persists this together with the restored rows.
            dbContext.Chapters.RemoveRange(existingChapters);
        }

        await Task.CompletedTask;
    }

    private async Task CancelPendingRepairTaskForChapterAsync(
        int chapterId,
        CancellationToken cancellationToken
    )
    {
        try
        {
            // Load pending tasks and filter in-memory for the specific RepairUpscaleTask bound to this chapter
            var pending = await dbContext
                .PersistedTasks.Where(t => t.Status == PersistedTaskStatus.Pending)
                .ToListAsync(cancellationToken);

            foreach (PersistedTask task in pending)
            {
                if (task.Data is RepairUpscaleTask repair && repair.ChapterId == chapterId)
                {
                    logger.LogInformation(
                        "Removing pending RepairUpscaleTask for merged chapter {ChapterId}",
                        chapterId
                    );
                    await taskQueue.RemoveTaskAsync(task);
                }
            }
        }
        catch (Exception ex)
        {
            // Non-fatal: if we fail to remove a pending task, the processor will later skip it gracefully
            logger.LogWarning(
                ex,
                "Failed to remove pending repair task for chapter {ChapterId}",
                chapterId
            );
        }
    }
}
