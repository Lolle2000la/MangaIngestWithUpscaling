using System.IO.Compression;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.Integrations;
using MangaIngestWithUpscaling.Shared.Constants;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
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
    ILogger<ChapterMergeRevertService> logger,
    IChapterMergePostCommitRecoveryService? postCommitRecoveryService = null
) : IChapterMergeRevertService
{
    private sealed class UpscaledRevertPreparation
    {
        public bool Applies { get; init; }
        public string? UpscaledRoot { get; init; }
        public string? UpscaledSeriesDirectory { get; init; }
        public string? UpscaledMergedPath { get; init; }
        public string? UpscaledMergedHash { get; init; }
        public bool UpscaledMergedExists { get; init; }
        public List<OriginalChapterPart> AvailableParts { get; init; } = [];
        public List<OriginalChapterPart> MissingParts { get; init; } = [];
        public List<string> ExistingIndividualPartPaths { get; init; } = [];
    }

    private sealed class UpscaledRevertOutcome
    {
        public HashSet<string> UpscaledContentParts { get; } =
            new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> RestoredUpscaledPartPaths { get; } =
            new(
                OperatingSystem.IsWindows()
                    ? StringComparer.OrdinalIgnoreCase
                    : StringComparer.Ordinal
            );
        public List<OriginalChapterPart> MissingParts { get; } = [];
        public bool SoftPreserved { get; set; }
        public bool UpscaledMergedDeleted { get; set; }
    }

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
        if (
            ChapterMergeRootRules.ContainsVolumeRoot([
                library.NotUpscaledLibraryPath,
                library.UpscaledLibraryPath,
            ])
        )
        {
            string reason =
                $"Refusing to revert merged chapter {chapter.FileName}: library {library.Id} root '{library.NotUpscaledLibraryPath}' or upscaled root '{library.UpscaledLibraryPath}' is a filesystem/volume root, which is never accepted. No files or database rows were changed.";
            logger.LogError(reason);
            throw new InvalidOperationException(reason);
        }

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

        // Recover any pending merge/revert journal for this library before starting a new revert.
        // A previous interrupted attempt must not leave restored parts or a journal blocking retry.
        ChapterMergePendingRecoverySummary priorRecovery =
            await ChapterMergePendingRecovery.RecoverLibraryAsync(
                dbContext,
                library,
                logger,
                cancellationToken,
                ExecuteRecoveryPostCommitActionsAsync
            );
        if (priorRecovery.NeedsAttention)
        {
            string reason =
                $"Refusing to revert merged chapter {chapter.FileName}: pending merge/revert journal recovery needs attention ({priorRecovery.ConflictReason}). No files or database rows were changed.";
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
        IDisposable? chapterLock = await ChapterArchiveWriteGate.AcquireAsync(
            mergedChapterPath,
            cancellationToken
        );
        IDisposable? chapterPermit = chapterLock is null
            ? null
            : ArchiveMutationPermit.CreateScope([mergedChapterPath]);

        MergedChapterInfo? mergeInfo = null;
        List<Chapter> restoredChapterEntities = [];
        int partCount = 0;
        string? journalPath = null;
        ChapterMergeJournalRecord? revertJournal = null;
        bool dbCommitted = false;
        bool saveAttempted = false;
        bool saveFailureHandled = false;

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

            List<OriginalChapterPart>? rawOriginalParts = mergeInfo.OriginalParts;
            if (rawOriginalParts == null || !rawOriginalParts.Any())
            {
                throw new InvalidOperationException(localizer["Error_InvalidMergeInfo"]);
            }

            bool guardedMerger = chapterPartMerger is IChapterPartMergerGuarded;
            List<OriginalChapterPart> originalParts = await ValidateAndOrderOriginalPartsAsync(
                mergedChapterPath,
                rawOriginalParts,
                guardedMerger,
                cancellationToken
            );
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
            OriginalArchiveIndex restoreGuardIndex = protectedOriginals;
            if (replacedChapterIds.Count > 0)
            {
                // Drop the replaced chapters' entries with per-chapter deltas instead of
                // rebuilding the whole entry set. The held-gate session index is complete,
                // current and metadata-backed, so a delta can only refuse on an unusable
                // snapshot; a whole-set rebuild of such a snapshot would carry the same
                // defect, so the revert fails closed before any part is restored.
                OriginalArchiveIndex? deltaIndex = protectedOriginals;
                foreach (int replacedChapterId in replacedChapterIds)
                {
                    deltaIndex = deltaIndex?.TryReplaceChapterEntries(replacedChapterId, []);
                    if (deltaIndex is null)
                    {
                        break;
                    }
                }

                restoreGuardIndex = deltaIndex
                    ?? throw new InvalidOperationException(
                        $"Refusing to revert merged chapter {chapter.FileName}: the replaced chapters' original archive entries could not be dropped from the held-gate index snapshot. The revert was aborted before any part was restored."
                    );
            }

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

            UpscaledRevertPreparation upscaledPreparation = await PrepareUpscaledRevertAsync(
                chapter,
                library,
                originalParts,
                cancellationToken
            );

            // A base-in-place merge's base part has the merged archive's own filename. Reverting it
            // must replace the merged archive with that restored part, so the consumed archive is
            // first moved to a durable sibling backup recorded in the journal (used for rollback).
            string? mergedArchiveBackupPath = IsPartAtMergedArchivePath(
                seriesDirectory,
                originalParts,
                mergedChapterPath
            )
                ? NewArchiveBackupPath(mergedChapterPath)
                : null;
            string? upscaledMergedArchiveBackupPath = null;
            if (
                upscaledPreparation.Applies
                && upscaledPreparation.UpscaledMergedPath is not null
                && upscaledPreparation.UpscaledSeriesDirectory is not null
                && IsPartAtMergedArchivePath(
                    upscaledPreparation.UpscaledSeriesDirectory,
                    upscaledPreparation.AvailableParts,
                    upscaledPreparation.UpscaledMergedPath
                )
            )
            {
                upscaledMergedArchiveBackupPath = NewArchiveBackupPath(
                    upscaledPreparation.UpscaledMergedPath
                );
            }

            string mergedArchiveHash = await ContentHash.ComputeSha256HexAsync(
                mergedChapterPath,
                cancellationToken
            );
            string operationId = Guid.NewGuid().ToString("N");
            journalPath = ChapterMergeJournal.GetJournalPath(mergedChapterPath, operationId);
            revertJournal = BuildRevertJournalRecord(
                chapter,
                library,
                mergedChapterPath,
                operationId,
                mergedArchiveHash,
                originalParts,
                seriesDirectory,
                upscaledPreparation,
                mergedArchiveBackupPath,
                upscaledMergedArchiveBackupPath,
                libraryRoots
            );

            // The journal write is the first destructive mutation of this revert attempt.
            revertSession.MarkMutationStarting();
            await ChapterMergeJournal.WriteAsync(journalPath, revertJournal, cancellationToken);

            // Restore the original parts through the library-gate/version-aware path so writes are
            // validated against the fresh versioned index under the held library and chapter gates,
            // marked before the first write and version-published while the library gate is held.
            List<FoundChapter> restoredChapters;
            if (chapterPartMerger is IChapterPartMergerGuarded guardedMergerInstance)
            {
                var recordForCallback = revertJournal;
                string journalForCallback = journalPath;
                string? mergedBackupPathForCallback = mergedArchiveBackupPath;
                Func<
                    RestoredChapterPartPublication,
                    string,
                    CancellationToken,
                    Task
                >? prepareNormalReplacement = mergedBackupPathForCallback is null
                    ? null
                    : (publication, stagedPartPath, ct) =>
                        PrepareInPlaceArchiveReplacementAsync(
                            journalForCallback,
                            recordForCallback,
                            recordForCallback.Revert!,
                            isUpscaled: false,
                            mergedChapterPath,
                            mergedBackupPathForCallback,
                            publication,
                            stagedPartPath,
                            ct
                        );
                restoredChapters = await guardedMergerInstance.RestoreChapterPartsAsync(
                    mergedChapterPath,
                    originalParts,
                    seriesDirectory,
                    cancellationToken,
                    restoreGuard,
                    revertSession.Batch,
                    restoreGuardIndex,
                    (publication, ct) =>
                        RecordPublishedPartAsync(
                            journalForCallback,
                            recordForCallback,
                            recordForCallback.Revert!.RestoredParts,
                            publication,
                            ct
                        ),
                    prepareNormalReplacement
                );
                protectedOriginals = await ReloadProtectedOriginalsAsync(
                    library,
                    chapter.FileName,
                    cancellationToken,
                    revertSession.Batch
                )
                    ?? throw new InvalidOperationException(
                        $"Refusing to finish reverting {chapter.FileName}: no complete fresh original archive index is available under the held library mutation gate."
                    );
            }
            else
            {
                restoredChapters = await chapterPartMerger.RestoreChapterPartsAsync(
                    mergedChapterPath,
                    originalParts,
                    seriesDirectory,
                    cancellationToken
                );
                await SyncPublishedPartsFromDiskAsync(
                    journalPath,
                    revertJournal,
                    revertJournal.Revert!.RestoredParts,
                    restoredChapters.Select(rc => Path.Combine(seriesDirectory, rc.FileName)),
                    cancellationToken
                );
            }

            UpscaledRevertOutcome upscaledOutcome = await RestoreUpscaledPartsPreCommitAsync(
                chapter,
                library,
                libraryRoots,
                revertSession,
                journalPath,
                revertJournal,
                upscaledPreparation,
                upscaledMergedArchiveBackupPath,
                protectedOriginals,
                restoredChapters.Select(rc => Path.Combine(seriesDirectory, rc.FileName)),
                cancellationToken
            );

            // Write upscaler.json to the restored upscaled parts BEFORE recording their final
            // content hashes (the journal hashes and any in-place restore hash), so the persisted
            // hashes always match the final archive bytes. The write is guarded and journaled
            // before the database save; a crash between the write and the journal hash update
            // leaves a mismatch that recovery reports instead of silently deleting or keeping
            // tampered files. Pre-existing individual upscaled parts are still handled post-commit
            // because they are not recorded with journaled part hashes.
            await WriteRestoredUpscaledMetadataPreCommitAsync(
                chapter,
                library,
                revertSession,
                journalPath,
                revertJournal,
                upscaledPreparation,
                upscaledOutcome,
                cancellationToken
            );

            // Record the post-commit intent (including preserved upscaled archive and outstanding
            // metadata/task work) before the database save, so crash recovery honors it.
            revertJournal.PostCommit = BuildRevertPostCommitActions(
                chapter,
                upscaledPreparation,
                upscaledOutcome
            );
            if (revertJournal.PostCommit is not null)
            {
                await WriteJournalRecordAsync(journalPath, revertJournal, cancellationToken);
            }

            // Clean up any existing chapters with the same filenames to avoid constraint violations.
            // The removals are persisted in the same SaveChangesAsync as the restored rows.
            await CleanupExistingChaptersAsync(
                restoredChapters,
                chapter.MangaId,
                chapter.IsUpscaled,
                cancellationToken
            );

            // Create Chapter entities for the restored parts. A restored row only claims to be
            // upscaled when its upscaled content was actually restored/exists.
            foreach (FoundChapter restoredChapter in restoredChapters)
            {
                bool hasUpscaledContent =
                    chapter.IsUpscaled
                    && chapter.UpscalerProfile != null
                    && upscaledOutcome.UpscaledContentParts.Contains(restoredChapter.FileName);
                var chapterEntity = new Chapter
                {
                    FileName = restoredChapter.FileName,
                    Manga = chapter.Manga,
                    MangaId = chapter.MangaId,
                    RelativePath = Path.GetRelativePath(
                        library.NotUpscaledLibraryPath,
                        Path.Combine(seriesDirectory, restoredChapter.FileName)
                    ),
                    IsUpscaled = hasUpscaledContent,
                    UpscalerProfileId = hasUpscaledContent ? chapter.UpscalerProfileId : null,
                    UpscalerProfile = hasUpscaledContent ? chapter.UpscalerProfile : null,
                };

                dbContext.Chapters.Add(chapterEntity);
                restoredChapterEntities.Add(chapterEntity);

                _ = chapterChangedNotifier.Notify(chapterEntity, false);
            }

            // Remove the merged chapter (but keep merge info for upscaled restoration).
            dbContext.Chapters.Remove(chapter);

            saveAttempted = true;
            try
            {
                await LibraryGraphMutationVersioning.SaveGraphChangesAsync(
                    dbContext,
                    libraryRoots,
                    revertSession,
                    ct => dbContext.SaveChangesAsync(ct),
                    cancellationToken
                );
                dbCommitted = true;
            }
            catch (Exception saveException)
            {
                saveFailureHandled = true;
                ChapterMergeDbCommitState commitState =
                    await ChapterMergePendingRecovery.GetDbCommitStateAsync(
                        dbContext,
                        revertJournal,
                        CancellationToken.None
                    );
                if (commitState == ChapterMergeDbCommitState.Unknown)
                {
                    // Ambiguous commit: never delete restored parts or the journal. Keep the
                    // durable journal for retry/report and let the caller see the failure.
                    try
                    {
                        dbContext.ChangeTracker.Clear();
                    }
                    catch
                    {
                        // Best effort.
                    }

                    logger.LogError(
                        saveException,
                        "Revert save for merged chapter {ChapterFile} failed and the database commit witness is unavailable; leaving the journal and all restored files untouched for recovery.",
                        chapter.FileName
                    );
                    throw;
                }

                if (commitState == ChapterMergeDbCommitState.NotCommitted)
                {
                    await RollbackRevertPreCommitAsync(
                        journalPath,
                        library,
                        revertSession.Batch,
                        CancellationToken.None
                    );
                    dbContext.ChangeTracker.Clear();
                    throw;
                }

                dbCommitted = true;
                logger.LogWarning(
                    saveException,
                    "Revert save for merged chapter {ChapterFile} reported an error but the database state shows the revert committed; continuing post-commit cleanup with the durable journal.",
                    chapter.FileName
                );
            }

            // The merged archive read/restore critical section ends with the committed save; the
            // post-commit boundary delete acquires the same (non-reentrant) chapter gate itself.
            chapterPermit?.Dispose();
            chapterPermit = null;
            chapterLock?.Dispose();
            chapterLock = null;

            revertJournal.Phase = ChapterMergeJournalPhase.DbCommitted;
            try
            {
                await ChapterMergeJournal.UpdatePhaseAsync(
                    journalPath,
                    ChapterMergeJournalPhase.DbCommitted,
                    cancellationToken: cancellationToken
                );
            }
            catch (Exception updateEx)
            {
                logger.LogWarning(
                    updateEx,
                    "Could not update revert journal {JournalPath} to DbCommitted; recovery will use the fresh database witness.",
                    journalPath
                );
            }

            await CompleteRevertPostCommitAsync(
                chapter,
                library,
                libraryRoots,
                mergedChapterPath,
                seriesDirectory,
                upscaledPreparation,
                upscaledOutcome,
                restoredChapterEntities,
                revertSession,
                revertJournal,
                journalPath,
                cancellationToken
            );
        }
        catch (Exception ex)
        {
            if (
                revertJournal is not null
                && journalPath is not null
                && !dbCommitted
                && !saveFailureHandled
            )
            {
                // Only a failure before SaveChanges was attempted is definitively uncommitted. If the
                // save was attempted, roll back only on a definitively NotCommitted witness; an
                // Unknown or Committed state must leave restored parts, merged archive, journal and
                // rows untouched for recovery.
                bool rollback = !saveAttempted;
                if (saveAttempted)
                {
                    try
                    {
                        ChapterMergeDbCommitState state =
                            await ChapterMergePendingRecovery.GetDbCommitStateAsync(
                                dbContext,
                                revertJournal,
                                CancellationToken.None
                            );
                        rollback = state == ChapterMergeDbCommitState.NotCommitted;
                    }
                    catch
                    {
                        rollback = false;
                    }
                }

                if (rollback)
                {
                    try
                    {
                        await RollbackRevertPreCommitAsync(
                            journalPath,
                            library,
                            revertSession.Batch,
                            CancellationToken.None
                        );
                    }
                    catch (Exception rollbackEx)
                    {
                        logger.LogError(
                            rollbackEx,
                            "Revert rollback for journal {JournalPath} needs attention; it remains for recovery.",
                            journalPath
                        );
                    }

                    try
                    {
                        dbContext.ChangeTracker.Clear();
                    }
                    catch
                    {
                        // Best effort: the caller receives the original failure.
                    }
                }
            }

            logger.LogError(ex, "Failed to revert merged chapter {ChapterFile}", chapter.FileName);
            throw;
        }
        finally
        {
            chapterPermit?.Dispose();
            chapterLock?.Dispose();
        }

        logger.LogInformation(
            "Successfully reverted merged chapter {ChapterFile} to {PartCount} original parts",
            chapter.FileName,
            partCount
        );

        return restoredChapterEntities;
    }

    private async Task<List<OriginalChapterPart>> ValidateAndOrderOriginalPartsAsync(
        string mergedChapterPath,
        List<OriginalChapterPart> rawParts,
        bool validateArchive,
        CancellationToken cancellationToken
    )
    {
        int pageCount;
        try
        {
            using ZipArchive archive = ZipFile.OpenRead(mergedChapterPath);
            pageCount = archive.Entries.Count(entry =>
                !entry.FullName.EndsWith('/') && ImageConstants.IsSupportedImageFileName(entry.Name)
            );
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            throw new InvalidOperationException(
                $"Refusing to revert merged chapter '{mergedChapterPath}': the merged archive could not be read ({ex.Message}). No files or database rows were changed.",
                ex
            );
        }

        if (pageCount <= 0)
        {
            throw new InvalidOperationException(
                $"Refusing to revert merged chapter '{mergedChapterPath}': the merged archive contains no image pages. No files or database rows were changed."
            );
        }

        var validated = new List<(OriginalChapterPart Part, int Index)>();
        var seenFileNames = new HashSet<string>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal
        );
        for (int i = 0; i < rawParts.Count; i++)
        {
            OriginalChapterPart part = rawParts[i];
            if (
                part is null
                || string.IsNullOrWhiteSpace(part.FileName)
                || !string.Equals(
                    Path.GetFileName(part.FileName),
                    part.FileName,
                    StringComparison.Ordinal
                )
                || part.FileName.IndexOfAny(['/', '\\']) >= 0
            )
            {
                throw new InvalidOperationException(
                    $"Refusing to revert merged chapter '{Path.GetFileName(mergedChapterPath)}': merged chapter metadata contains an invalid original part file name. No files or database rows were changed."
                );
            }

            if (!seenFileNames.Add(part.FileName))
            {
                throw new InvalidOperationException(
                    $"Refusing to revert merged chapter '{Path.GetFileName(mergedChapterPath)}': merged chapter metadata lists part '{part.FileName}' more than once. No files or database rows were changed."
                );
            }

            if (
                part.StartPageIndex < 0
                || part.EndPageIndex < part.StartPageIndex
                || (pageCount >= 0 && part.EndPageIndex >= pageCount)
            )
            {
                throw new InvalidOperationException(
                    $"Refusing to revert merged chapter '{Path.GetFileName(mergedChapterPath)}': merged chapter metadata for part '{part.FileName}' has an invalid page range {part.StartPageIndex}..{part.EndPageIndex}. No files or database rows were changed."
                );
            }

            // Legacy incremental-add rows may have stored parts out of chapter-number order while
            // their page ranges are contiguous in stored page order. Order by page range, not by
            // parsed chapter number, so restore follows the merged archive layout.
            validated.Add((part, i));
        }

        var ordered = validated
            .OrderBy(item => item.Part.StartPageIndex)
            .ThenBy(item => item.Index)
            .Select(item => item.Part)
            .ToList();

        // The ordered parts must exactly cover the merged archive: contiguous ranges starting at 0
        // with no gaps or overlaps and no extra/missing pages. Anything else would lose or duplicate
        // pages when the merged archive is deleted after the revert.
        int nextPage = 0;
        foreach (OriginalChapterPart part in ordered)
        {
            if (part.StartPageIndex != nextPage)
            {
                throw new InvalidOperationException(
                    $"Refusing to revert merged chapter '{Path.GetFileName(mergedChapterPath)}': merged chapter metadata ranges are not contiguous starting at page 0 (part '{part.FileName}' starts at page {part.StartPageIndex}, expected {nextPage}). No files or database rows were changed."
                );
            }

            int partPages = part.EndPageIndex - part.StartPageIndex + 1;
            if (part.PageNames is { Count: > 0 } pageNames && pageNames.Count != partPages)
            {
                throw new InvalidOperationException(
                    $"Refusing to revert merged chapter '{Path.GetFileName(mergedChapterPath)}': merged chapter metadata for part '{part.FileName}' lists {pageNames.Count} page names but its range covers {partPages} pages. No files or database rows were changed."
                );
            }

            nextPage = part.EndPageIndex + 1;
        }

        if (nextPage != pageCount)
        {
            throw new InvalidOperationException(
                $"Refusing to revert merged chapter '{Path.GetFileName(mergedChapterPath)}': merged chapter metadata ranges cover {nextPage} pages but the merged archive contains {pageCount} image pages. No files or database rows were changed."
            );
        }

        return ordered;
    }

    private async Task<UpscaledRevertPreparation> PrepareUpscaledRevertAsync(
        Chapter chapter,
        Library library,
        List<OriginalChapterPart> orderedParts,
        CancellationToken cancellationToken
    )
    {
        if (
            !chapter.IsUpscaled
            || chapter.UpscalerProfile == null
            || string.IsNullOrWhiteSpace(library.UpscaledLibraryPath)
        )
        {
            return new UpscaledRevertPreparation { Applies = false };
        }

        string upscaledRoot = library.UpscaledLibraryPath;
        if (
            !ChapterArchivePath.TryResolveForMutation(
                chapter,
                upscaledRoot,
                out string upscaledMergedPath,
                out string upscaledPathError
            )
        )
        {
            throw new InvalidOperationException(
                $"Refusing to restore upscaled chapter parts: {upscaledPathError}. No files or database rows were changed."
            );
        }

        string upscaledSeriesDirectory = ChapterArchivePath.DirectoryIn(chapter, upscaledRoot);
        bool exists = File.Exists(upscaledMergedPath);
        var available = new List<OriginalChapterPart>();
        var missing = new List<OriginalChapterPart>();
        var existingIndividualPaths = new List<string>();
        string? upscaledMergedHash = null;

        if (exists)
        {
            int pageCount;
            try
            {
                using ZipArchive archive = ZipFile.OpenRead(upscaledMergedPath);
                pageCount = archive.Entries.Count(entry =>
                    !entry.FullName.EndsWith('/')
                    && ImageConstants.IsSupportedImageFileName(entry.Name)
                );
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException)
            {
                throw new InvalidOperationException(
                    $"Refusing to restore upscaled chapter parts from '{upscaledMergedPath}': the merged upscaled archive could not be read ({ex.Message}). No files or database rows were changed.",
                    ex
                );
            }

            foreach (OriginalChapterPart part in orderedParts)
            {
                if (part.EndPageIndex < pageCount)
                {
                    available.Add(part);
                }
                else
                {
                    missing.Add(part);
                }
            }

            upscaledMergedHash = await ContentHash.ComputeSha256HexAsync(
                upscaledMergedPath,
                cancellationToken
            );
        }
        else
        {
            logger.LogWarning(
                "Upscaled merged chapter file not found: {UpscaledPath}, will check for pending repair tasks and individual parts",
                upscaledMergedPath
            );
            foreach (OriginalChapterPart part in orderedParts)
            {
                string partPath = Path.Combine(upscaledSeriesDirectory, part.FileName);
                if (File.Exists(partPath))
                {
                    existingIndividualPaths.Add(partPath);
                }
                else
                {
                    missing.Add(part);
                }
            }
        }

        return new UpscaledRevertPreparation
        {
            Applies = true,
            UpscaledRoot = upscaledRoot,
            UpscaledSeriesDirectory = upscaledSeriesDirectory,
            UpscaledMergedPath = upscaledMergedPath,
            UpscaledMergedHash = upscaledMergedHash,
            UpscaledMergedExists = exists,
            AvailableParts = available,
            MissingParts = missing,
            ExistingIndividualPartPaths = existingIndividualPaths,
        };
    }

    private ChapterMergeJournalRecord BuildRevertJournalRecord(
        Chapter chapter,
        Library library,
        string mergedChapterPath,
        string operationId,
        string mergedArchiveHash,
        List<OriginalChapterPart> orderedParts,
        string seriesDirectory,
        UpscaledRevertPreparation upscaled,
        string? mergedArchiveBackupPath,
        string? upscaledMergedArchiveBackupPath,
        string?[] libraryRoots
    )
    {
        var restoredParts = new List<ChapterMergeJournalConsumedFile>();
        foreach (OriginalChapterPart part in orderedParts)
        {
            string fullPath = Path.Combine(seriesDirectory, part.FileName);
            if (PathEntryExists(fullPath))
            {
                // Restore refuses existing destinations; never journal a pre-existing file as
                // something a failed attempt published.
                continue;
            }

            restoredParts.Add(
                new ChapterMergeJournalConsumedFile
                {
                    FullPath = fullPath,
                    RelativePath = Path.GetRelativePath(library.NotUpscaledLibraryPath, fullPath),
                    Role = "RestoredPart",
                    ChapterId = chapter.Id,
                    IsUpscaled = false,
                }
            );
        }

        var restoredUpscaledParts = new List<ChapterMergeJournalConsumedFile>();
        if (upscaled.Applies && upscaled.UpscaledSeriesDirectory is not null)
        {
            foreach (OriginalChapterPart part in upscaled.AvailableParts)
            {
                string fullPath = Path.Combine(upscaled.UpscaledSeriesDirectory, part.FileName);
                if (PathEntryExists(fullPath))
                {
                    continue;
                }

                restoredUpscaledParts.Add(
                    new ChapterMergeJournalConsumedFile
                    {
                        FullPath = fullPath,
                        RelativePath = Path.GetRelativePath(upscaled.UpscaledRoot!, fullPath),
                        Role = "RestoredUpscaledPart",
                        ChapterId = chapter.Id,
                        IsUpscaled = true,
                    }
                );
            }
        }

        return new ChapterMergeJournalRecord
        {
            SchemaVersion = ChapterMergeJournal.CurrentSchemaVersion,
            OperationId = operationId,
            Kind = ChapterMergeJournalKind.Revert,
            LibraryId = library.Id,
            MangaId = chapter.MangaId,
            TargetChapterId = chapter.Id,
            LibraryRoot = library.NotUpscaledLibraryPath,
            AdditionalRoots = null,
            UpscaledLibraryRoot = library.UpscaledLibraryPath,
            TargetFullPath = mergedChapterPath,
            TargetRelativePath = chapter.RelativePath,
            TargetPreExisted = true,
            BackupPath = mergedArchiveBackupPath,
            StagingTempPath = null,
            TargetPreHash = mergedArchiveHash,
            TargetPostHash = mergedArchiveHash,
            ExpectedPageCount = orderedParts.Sum(part =>
                part.EndPageIndex - part.StartPageIndex + 1
            ),
            ExpectedPageNames = [],
            ResultingOriginalParts = orderedParts
                .Select(part => new OriginalChapterPart
                {
                    FileName = part.FileName,
                    ChapterNumber = part.ChapterNumber,
                    Metadata = part.Metadata,
                    OriginalComicInfoXml = part.OriginalComicInfoXml,
                    PageNames = part.PageNames?.ToList() ?? [],
                    StartPageIndex = part.StartPageIndex,
                    EndPageIndex = part.EndPageIndex,
                    OriginalRelativePath = part.OriginalRelativePath,
                    OriginalChapterId = part.OriginalChapterId,
                    ContentHash = part.ContentHash,
                    OperationId = part.OperationId,
                })
                .ToList(),
            ConsumedFiles = [],
            Upscaled = null,
            Revert = new ChapterMergeJournalRevertFiles
            {
                RestoredParts = restoredParts,
                RestoredUpscaledParts = restoredUpscaledParts,
                StagingTempPaths = [],
                UpscaledMergedArchivePath =
                    upscaled.Applies && upscaled.UpscaledMergedExists
                        ? upscaled.UpscaledMergedPath
                        : null,
                UpscaledMergedArchiveHash =
                    upscaled.Applies && upscaled.UpscaledMergedExists
                        ? upscaled.UpscaledMergedHash
                        : null,
                UpscaledMergedArchiveBackupPath = upscaledMergedArchiveBackupPath,
            },
            Phase = ChapterMergeJournalPhase.Prepared,
            CreatedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow,
        };
    }

    private static ChapterMergeJournalPostCommitActions? BuildRevertPostCommitActions(
        Chapter chapter,
        UpscaledRevertPreparation preparation,
        UpscaledRevertOutcome outcome
    )
    {
        if (!preparation.Applies)
        {
            return null;
        }

        // Restored upscaled parts receive upscaler.json before the database commit while their
        // final hashes are recorded; only pre-existing individual parts remain post-commit work.
        List<string> metadataPaths = preparation
            .ExistingIndividualPartPaths.Distinct(StringComparer.Ordinal)
            .ToList();
        List<string> missingNames = outcome
            .MissingParts.Select(part => part.FileName)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        bool preserveUpscaledArchive = outcome.SoftPreserved || outcome.MissingParts.Count > 0;
        if (metadataPaths.Count == 0 && missingNames.Count == 0 && !preserveUpscaledArchive)
        {
            return null;
        }

        return new ChapterMergeJournalPostCommitActions
        {
            PreserveUpscaledMergedArchive = preserveUpscaledArchive,
            UpscalerProfileId = chapter.UpscalerProfileId ?? chapter.UpscalerProfile?.Id,
            UpscalerMetadataPaths = metadataPaths,
            MissingUpscalePartFileNames = missingNames,
        };
    }

    private async Task ExecuteRecoveryPostCommitActionsAsync(
        ChapterMergeRecoveryPostCommitRequest request,
        CancellationToken cancellationToken
    )
    {
        if (postCommitRecoveryService is not null)
        {
            await postCommitRecoveryService.HandleAsync(request, cancellationToken);
            return;
        }

        ChapterMergeJournalRecord record = request.Record;
        ChapterMergeJournalPostCommitActions? postCommit = record.PostCommit;
        if (postCommit is null)
        {
            return;
        }

        if (record.Kind != ChapterMergeJournalKind.Revert)
        {
            // Without the shared kind-dispatched handler a merge requeue cannot be satisfied here;
            // refuse to finalize rather than silently dropping it.
            throw new InvalidOperationException(
                $"Journal '{request.JournalPath}' kind '{record.Kind}' requires the shared post-commit recovery handler."
            );
        }

        await ChapterMergePostCommitRecoveryCore.HandleRevertAsync(
            dbContext,
            upscalerJsonHandlingService,
            taskQueue,
            request,
            record,
            postCommit,
            cancellationToken
        );
    }

    private async Task<UpscaledRevertOutcome> RestoreUpscaledPartsPreCommitAsync(
        Chapter chapter,
        Library library,
        string?[] libraryRoots,
        LibraryMutationSession revertSession,
        string journalPath,
        ChapterMergeJournalRecord journal,
        UpscaledRevertPreparation preparation,
        string? upscaledMergedArchiveBackupPath,
        OriginalArchiveIndex protectedOriginals,
        IEnumerable<string> restoredNormalPartPaths,
        CancellationToken cancellationToken
    )
    {
        var outcome = new UpscaledRevertOutcome();
        if (!preparation.Applies)
        {
            return outcome;
        }

        foreach (string existingPath in preparation.ExistingIndividualPartPaths)
        {
            outcome.UpscaledContentParts.Add(Path.GetFileName(existingPath));
        }

        foreach (OriginalChapterPart missing in preparation.MissingParts)
        {
            outcome.MissingParts.Add(missing);
        }

        if (
            !preparation.UpscaledMergedExists
            || preparation.AvailableParts.Count == 0
            || preparation.UpscaledRoot is null
            || preparation.UpscaledSeriesDirectory is null
            || preparation.UpscaledMergedPath is null
        )
        {
            return outcome;
        }

        string upscaledRoot = preparation.UpscaledRoot;
        string upscaledSeriesDirectory = preparation.UpscaledSeriesDirectory;
        string upscaledMergedPath = preparation.UpscaledMergedPath;

        // Restored originals are not saved yet, so make them visible to the protected-original
        // validation for the upscaled restore pass (for example an upscaled part symlinked to the
        // newly restored original must still be refused). Append them to the chapter's entries
        // with a delta instead of rebuilding the whole entry set. A delta that refuses (stale
        // snapshot, missing library metadata or an unresolvable pending path) means the guard
        // cannot see every path this pass is about to write, so the revert fails closed instead
        // of rebuilding a snapshot that would carry the same defect.
        IReadOnlyList<string> pendingPaths = restoredNormalPartPaths.ToList();
        OriginalArchiveIndex upscaledGuardIndex = protectedOriginals.TryAddChapterPaths(
            chapter.Id,
            pendingPaths
        )
            ?? throw new InvalidOperationException(
                $"Refusing to restore upscaled parts for merged chapter {chapter.FileName}: a pending restored part path could not be made visible to the protected-original guard. The revert was aborted before any upscaled part was written."
            );
        Func<CancellationToken, Task<OriginalArchiveIndex>> reloadWithPending = async ct =>
        {
            OriginalArchiveIndex fresh = await OriginalArchiveIndex.LoadForLibraryAsync(
                dbContext,
                library,
                ct
            );
            return (
                fresh.TryAddChapterPaths(chapter.Id, pendingPaths)
                ?? throw new InvalidOperationException(
                    $"Refusing to reload the protected-original guard with the pending restored part paths for merged chapter {chapter.FileName}: the fresh original archive index is unusable or a pending restored part path cannot be resolved under the held library gate."
                )
            );
        };

        MergePublishGuard upscaledRestoreGuard = new(
            upscaledRoot,
            upscaledGuardIndex,
            OwnerChapterId: chapter.Id,
            OperationTargetsOwnOriginal: false,
            ReloadProtectedOriginals: reloadWithPending,
            LibraryRoots: libraryRoots
        );

        try
        {
            GuardRestoreOutputPathsAgainstOriginals(
                upscaledGuardIndex,
                chapter,
                upscaledSeriesDirectory,
                preparation.AvailableParts,
                upscaledRoot,
                "Restored upscaled chapter part"
            );

            if (!Directory.Exists(upscaledSeriesDirectory))
            {
                revertSession.MarkMutationStarting();
                Directory.CreateDirectory(upscaledSeriesDirectory);
            }

            using IDisposable upscaledChapterLock = await ChapterArchiveWriteGate.AcquireAsync(
                upscaledMergedPath,
                cancellationToken
            );
            using IDisposable upscaledPermit = ArchiveMutationPermit.CreateScope([
                upscaledMergedPath,
            ]);

            List<FoundChapter> upscaledRestoredChapters;
            if (chapterPartMerger is IChapterPartMergerGuarded guardedMerger)
            {
                string? upscaledBackupPathForCallback = upscaledMergedArchiveBackupPath;
                Func<
                    RestoredChapterPartPublication,
                    string,
                    CancellationToken,
                    Task
                >? prepareUpscaledReplacement = upscaledBackupPathForCallback is null
                    ? null
                    : (publication, stagedPartPath, ct) =>
                        PrepareInPlaceArchiveReplacementAsync(
                            journalPath,
                            journal,
                            journal.Revert!,
                            isUpscaled: true,
                            upscaledMergedPath,
                            upscaledBackupPathForCallback,
                            publication,
                            stagedPartPath,
                            ct
                        );
                upscaledRestoredChapters = await guardedMerger.RestoreChapterPartsAsync(
                    upscaledMergedPath,
                    preparation.AvailableParts,
                    upscaledSeriesDirectory,
                    cancellationToken,
                    upscaledRestoreGuard,
                    revertSession.Batch,
                    upscaledGuardIndex,
                    (publication, ct) =>
                        RecordPublishedPartAsync(
                            journalPath,
                            journal,
                            journal.Revert!.RestoredUpscaledParts,
                            publication,
                            ct
                        ),
                    prepareUpscaledReplacement
                );
                protectedOriginals = await ReloadProtectedOriginalsAsync(
                    library,
                    chapter.FileName,
                    cancellationToken,
                    revertSession.Batch
                )
                    ?? throw new InvalidOperationException(
                        $"Refusing to finish restoring upscaled chapter parts from '{upscaledMergedPath}': no complete fresh original archive index is available under the held library mutation gate."
                    );
            }
            else
            {
                upscaledRestoredChapters = await chapterPartMerger.RestoreChapterPartsAsync(
                    upscaledMergedPath,
                    preparation.AvailableParts,
                    upscaledSeriesDirectory,
                    cancellationToken
                );
                await SyncPublishedPartsFromDiskAsync(
                    journalPath,
                    journal,
                    journal.Revert!.RestoredUpscaledParts,
                    upscaledRestoredChapters.Select(rc =>
                        Path.Combine(upscaledSeriesDirectory, rc.FileName)
                    ),
                    cancellationToken
                );
            }

            HashSet<string> restoredNames = upscaledRestoredChapters
                .Select(rc => rc.FileName)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (OriginalChapterPart available in preparation.AvailableParts)
            {
                if (restoredNames.Contains(available.FileName))
                {
                    outcome.UpscaledContentParts.Add(available.FileName);
                    outcome.RestoredUpscaledPartPaths.Add(
                        Path.Combine(upscaledSeriesDirectory, available.FileName)
                    );
                }
                else
                {
                    outcome.MissingParts.Add(available);
                }
            }
        }
        catch (Exception ex)
            when (ex is InvalidOperationException
                && (
                    ex.Message.Contains("protected original", StringComparison.OrdinalIgnoreCase)
                    || ex.Message.Contains(
                        "not strictly inside the library root",
                        StringComparison.OrdinalIgnoreCase
                    )
                    || ex.Message.Contains("symbolic link", StringComparison.OrdinalIgnoreCase)
                    || ex.Message.Contains("alias", StringComparison.OrdinalIgnoreCase)
                )
            )
        {
            // Preserve the existing safety semantics: an upscaled part that resolves to a protected
            // original is left untouched along with the merged upscaled archive; the missing parts
            // are queued for individual upscaling after the regular revert commits.
            logger.LogWarning(
                ex,
                "Preserving merged upscaled archive {MergedFile} while reverting {ChapterFile}: restored upscaled part conflicts with a protected original.",
                upscaledMergedPath,
                chapter.FileName
            );
            outcome.SoftPreserved = true;
            outcome.UpscaledContentParts.Clear();
            outcome.RestoredUpscaledPartPaths.Clear();
            outcome.MissingParts.Clear();
            outcome.MissingParts.AddRange(preparation.AvailableParts);
            outcome.MissingParts.AddRange(preparation.MissingParts);
            if (journal.Revert is not null)
            {
                journal.Revert.RestoredUpscaledParts.Clear();
                await WriteJournalRecordAsync(journalPath, journal, cancellationToken);
            }
        }

        return outcome;
    }

    /// <summary>
    ///     Writes <c>upscaler.json</c> into the restored upscaled parts while the revert session and
    ///     protected-original guard are held, then recomputes and journals each part's final content
    ///     hash (including the in-place restored part hash). The metadata write rewrites the archive
    ///     bytes, so it must run before the hashes are recorded or recovery would reject the final
    ///     files as tampered.
    /// </summary>
    private async Task WriteRestoredUpscaledMetadataPreCommitAsync(
        Chapter chapter,
        Library library,
        LibraryMutationSession revertSession,
        string journalPath,
        ChapterMergeJournalRecord journal,
        UpscaledRevertPreparation preparation,
        UpscaledRevertOutcome outcome,
        CancellationToken cancellationToken
    )
    {
        if (
            !preparation.Applies
            || chapter.UpscalerProfile is null
            || preparation.UpscaledRoot is null
            || outcome.RestoredUpscaledPartPaths.Count == 0
        )
        {
            return;
        }

        OriginalArchiveIndex? reloadedOriginals = await ReloadProtectedOriginalsAsync(
            library,
            chapter.FileName,
            cancellationToken,
            revertSession.Batch
        );
        if (reloadedOriginals is null)
        {
            throw new InvalidOperationException(
                $"Refusing to write upscaler metadata for restored upscaled parts while reverting {chapter.FileName}: no complete fresh original archive index is available under the held library mutation gate."
            );
        }

        string upscaledRoot = preparation.UpscaledRoot;
        var updatedPaths = new HashSet<string>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal
        );
        foreach (string upscaledPartPath in outcome.RestoredUpscaledPartPaths)
        {
            GuardProtectedOriginalPath(
                reloadedOriginals,
                chapter.Id,
                upscaledPartPath,
                upscaledRoot,
                "Restored upscaled chapter part"
            );
            revertSession.MarkMutationStarting();
            await upscalerJsonHandlingService.WriteUpscalerJsonToChapterAsync(
                upscaledPartPath,
                chapter.UpscalerProfile,
                cancellationToken
            );
            if (File.Exists(upscaledPartPath))
            {
                updatedPaths.Add(upscaledPartPath);
            }
        }

        ChapterMergeJournalRevertFiles? revert = journal.Revert;
        bool changed = false;
        foreach (string upscaledPartPath in updatedPaths)
        {
            string finalHash = await ContentHash.ComputeSha256HexAsync(
                upscaledPartPath,
                cancellationToken
            );
            ChapterMergeJournalConsumedFile? entry = revert?.RestoredUpscaledParts.FirstOrDefault(
                item => string.Equals(item.FullPath, upscaledPartPath, PathComparison)
            );
            if (
                entry is not null
                && !string.Equals(entry.ContentHash, finalHash, StringComparison.Ordinal)
            )
            {
                entry.ContentHash = finalHash;
                changed = true;
            }

            if (
                revert is not null
                && !string.IsNullOrWhiteSpace(revert.UpscaledRestoredInPlacePartHash)
                && string.Equals(revert.UpscaledMergedArchivePath, upscaledPartPath, PathComparison)
                && !string.Equals(
                    revert.UpscaledRestoredInPlacePartHash,
                    finalHash,
                    StringComparison.Ordinal
                )
            )
            {
                revert.UpscaledRestoredInPlacePartHash = finalHash;
                changed = true;
            }
        }

        if (changed)
        {
            await WriteJournalRecordAsync(journalPath, journal, cancellationToken);
        }
    }

    private async Task CompleteRevertPostCommitAsync(
        Chapter chapter,
        Library library,
        string?[] libraryRoots,
        string mergedChapterPath,
        string seriesDirectory,
        UpscaledRevertPreparation upscaledPreparation,
        UpscaledRevertOutcome upscaledOutcome,
        List<Chapter> restoredChapterEntities,
        LibraryMutationSession revertSession,
        ChapterMergeJournalRecord journal,
        string journalPath,
        CancellationToken cancellationToken
    )
    {
        OriginalArchiveIndex? reloadedOriginals = await ReloadProtectedOriginalsAsync(
            library,
            chapter.FileName,
            cancellationToken,
            revertSession.Batch
        );
        if (reloadedOriginals is null)
        {
            const string indexReason =
                "a complete fresh original archive index could not be loaded";
            logger.LogError(
                "Merged chapter archive {MergedPath} was preserved after revert because {Reason}. The revert journal records the preserve decision so recovery never retries a raw delete.",
                mergedChapterPath,
                indexReason
            );
            await MarkRevertArchivePreservedAsync(
                journalPath,
                mergedArchiveRefused: true,
                indexReason,
                preserveUpscaledArchive: upscaledPreparation.Applies
                    && upscaledPreparation.UpscaledMergedExists
                    && upscaledPreparation.UpscaledMergedPath is not null,
                clearPostCommitActions: false,
                CancellationToken.None
            );
            return;
        }

        bool mergedArchiveRefused = false;
        string? mergedArchiveRefusalReason = null;
        bool upscaledArchivePreserved = false;
        bool journalDeletionSafe = true;
        ChapterMergeJournalRevertFiles? revert = journal.Revert;
        bool mergedArchiveReplaced = !string.IsNullOrWhiteSpace(revert?.RestoredInPlacePartHash);
        bool upscaledArchiveReplaced = !string.IsNullOrWhiteSpace(
            revert?.UpscaledRestoredInPlacePartHash
        );
        if (mergedArchiveReplaced)
        {
            // A base-in-place revert replaced the consumed merged archive with its restored base
            // part at the same path; the archive bytes are in the durable backup and must be removed
            // instead of deleting the restored part that now occupies the merged archive path.
            bool backupDeleted = await DeleteReplacedArchiveBackupAsync(
                library,
                revertSession.Batch,
                reloadedOriginals,
                chapter.Id,
                mergedChapterPath,
                revert!.RestoredInPlacePartHash!,
                journal.BackupPath,
                isUpscaled: false,
                cancellationToken
            );
            journalDeletionSafe = backupDeleted;
        }
        else
        {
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
                journalDeletionSafe = false;
                mergedArchiveRefused = true;
                mergedArchiveRefusalReason = mergedDeleteDecision.Reason;
                logger.LogError(
                    "Merged chapter archive {MergedPath} was preserved after revert because it could not be safely deleted: {Reason}. The revert journal records the refusal so recovery never retries a raw delete.",
                    mergedChapterPath,
                    mergedDeleteDecision.Reason
                );
                // Record the refusal immediately, before any other post-commit metadata/task work, so a
                // crash/cancellation later in this method leaves the durable journal with the preserve
                // decision. Recovery also revalidates through the mutation guard if this write is lost.
                await MarkRevertArchivePreservedAsync(
                    journalPath,
                    mergedArchiveRefused: true,
                    mergedArchiveRefusalReason,
                    preserveUpscaledArchive: false,
                    clearPostCommitActions: false,
                    CancellationToken.None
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
        }

        if (
            upscaledPreparation.Applies
            && chapter.UpscalerProfile is not null
            && upscaledPreparation.UpscaledRoot is not null
        )
        {
            // The boundary delete above invalidated the index it validated under the held gate, so
            // reload a fresh versioned index before authorizing the upscaled part metadata writes.
            reloadedOriginals = await ReloadProtectedOriginalsAsync(
                library,
                chapter.FileName,
                cancellationToken,
                revertSession.Batch
            ) ?? reloadedOriginals;
            string upscaledRoot = upscaledPreparation.UpscaledRoot;
            // Add upscaler.json to every pre-existing individual upscaled part. Restored upscaled
            // parts were already annotated before their hashes were journaled.
            foreach (
                string upscaledPartPath in upscaledPreparation.ExistingIndividualPartPaths.Distinct(
                    StringComparer.Ordinal
                )
            )
            {
                GuardProtectedOriginalPath(
                    reloadedOriginals,
                    chapter.Id,
                    upscaledPartPath,
                    upscaledRoot,
                    "Restored upscaled chapter part"
                );
                revertSession.MarkMutationStarting();
                await upscalerJsonHandlingService.WriteUpscalerJsonToChapterAsync(
                    upscaledPartPath,
                    chapter.UpscalerProfile,
                    cancellationToken
                );
            }

            if (upscaledOutcome.MissingParts.Count > 0)
            {
                await ScheduleUpscaleTasksForMissingPartsAsync(
                    upscaledOutcome.MissingParts,
                    chapter,
                    library,
                    restoredChapterEntities,
                    cancellationToken
                );
            }

            if (
                upscaledPreparation.UpscaledMergedExists
                && upscaledPreparation.UpscaledMergedPath is not null
            )
            {
                if (upscaledArchiveReplaced)
                {
                    // The upscaled merged archive's own path now holds its restored upscaled base
                    // part; the consumed archive bytes live in the replacement backup.
                    bool preserveBackup =
                        upscaledOutcome.SoftPreserved || upscaledOutcome.MissingParts.Count > 0;
                    if (preserveBackup)
                    {
                        upscaledArchivePreserved = true;
                        logger.LogWarning(
                            "Preserved backup {BackupPath} of the upscaled merged archive {MergedPath} that was replaced in place while reverting {ChapterFile} because not all upscaled parts could be verified/restored.",
                            revert?.UpscaledMergedArchiveBackupPath,
                            upscaledPreparation.UpscaledMergedPath,
                            chapter.FileName
                        );
                    }
                    else
                    {
                        bool backupDeleted = await DeleteReplacedArchiveBackupAsync(
                            library,
                            revertSession.Batch,
                            reloadedOriginals,
                            chapter.Id,
                            upscaledPreparation.UpscaledMergedPath,
                            revert!.UpscaledRestoredInPlacePartHash!,
                            revert.UpscaledMergedArchiveBackupPath,
                            isUpscaled: true,
                            cancellationToken
                        );
                        journalDeletionSafe &= backupDeleted;
                    }
                }
                else if (!upscaledOutcome.SoftPreserved && upscaledOutcome.MissingParts.Count == 0)
                {
                    ArchiveDecision upscaledDeleteDecision =
                        await ArchiveMutationBoundary.DeleteFileWithHeldLibraryGateAsync(
                            revertSession.Batch,
                            upscaledPreparation.UpscaledMergedPath,
                            upscaledRoot,
                            logger,
                            reloadedOriginals,
                            chapter.Id,
                            operationTargetsOwnOriginal: false,
                            cancellationToken: cancellationToken
                        );
                    if (upscaledDeleteDecision.Action != ArchiveMutationDecision.Proceed)
                    {
                        journalDeletionSafe = false;
                        upscaledArchivePreserved = true;
                        logger.LogError(
                            "Upscaled merged chapter archive {MergedPath} was preserved because it could not be safely deleted: {Reason}. The revert journal records the preserve decision so recovery never retries a raw delete.",
                            upscaledPreparation.UpscaledMergedPath,
                            upscaledDeleteDecision.Reason
                        );
                        await MarkRevertArchivePreservedAsync(
                            journalPath,
                            mergedArchiveRefused,
                            mergedArchiveRefusalReason,
                            preserveUpscaledArchive: true,
                            clearPostCommitActions: false,
                            CancellationToken.None
                        );
                    }
                    else
                    {
                        upscaledOutcome.UpscaledMergedDeleted = true;
                        EmptyDirectoryCleanup.DeleteIfEmpty(
                            Path.GetDirectoryName(upscaledPreparation.UpscaledMergedPath),
                            logger,
                            libraryRoots,
                            revertSession.MarkMutationStarting
                        );
                    }
                }
                else
                {
                    upscaledArchivePreserved = true;
                    logger.LogWarning(
                        "Preserved upscaled merged chapter archive {MergedPath} while reverting {ChapterFile} because not all upscaled parts could be verified/restored.",
                        upscaledPreparation.UpscaledMergedPath,
                        chapter.FileName
                    );
                }
            }
        }

        if (journalDeletionSafe)
        {
            try
            {
                ChapterMergeJournal.Delete(journalPath);
            }
            catch (Exception ex)
            {
                logger.LogWarning(
                    ex,
                    "Revert completed but journal {JournalPath} could not be removed; it remains for recovery.",
                    journalPath
                );
            }
        }
        else
        {
            await MarkRevertArchivePreservedAsync(
                journalPath,
                mergedArchiveRefused,
                mergedArchiveRefusalReason,
                preserveUpscaledArchive: upscaledArchivePreserved,
                clearPostCommitActions: true,
                CancellationToken.None
            );
        }
    }

    private async Task<bool> DeleteReplacedArchiveBackupAsync(
        Library library,
        LibraryMutationBatch batch,
        OriginalArchiveIndex reloadedOriginals,
        int ownerChapterId,
        string restoredInPlacePartPath,
        string restoredInPlacePartHash,
        string? backupPath,
        bool isUpscaled,
        CancellationToken cancellationToken
    )
    {
        try
        {
            if (
                !File.Exists(restoredInPlacePartPath)
                || new FileInfo(restoredInPlacePartPath).LinkTarget is not null
            )
            {
                logger.LogError(
                    "Restored in-place chapter part {PartPath} is missing or a symbolic link after revert; preserving any archive backup and journal for recovery.",
                    restoredInPlacePartPath
                );
                return false;
            }

            string actualHash = await ContentHash.ComputeSha256HexAsync(
                restoredInPlacePartPath,
                cancellationToken
            );
            if (!string.Equals(actualHash, restoredInPlacePartHash, StringComparison.Ordinal))
            {
                logger.LogError(
                    "Restored in-place chapter part {PartPath} no longer matches the journal hash after revert; preserving any archive backup and journal for recovery.",
                    restoredInPlacePartPath
                );
                return false;
            }

            if (string.IsNullOrWhiteSpace(backupPath))
            {
                logger.LogError(
                    "The journal records no backup path for the archive replaced in place at {PartPath}; preserving the journal for recovery.",
                    restoredInPlacePartPath
                );
                return false;
            }

            string? root = isUpscaled
                ? library.UpscaledLibraryPath
                : library.NotUpscaledLibraryPath;
            if (string.IsNullOrWhiteSpace(root))
            {
                logger.LogError(
                    "The library root for the replaced archive backup {BackupPath} is not configured; the revert journal remains for recovery.",
                    backupPath
                );
                return false;
            }

            if (!File.Exists(backupPath))
            {
                return true;
            }

            ArchiveDecision decision =
                await ArchiveMutationBoundary.DeleteFileWithHeldLibraryGateAsync(
                    batch,
                    backupPath,
                    root,
                    logger,
                    reloadedOriginals,
                    ownerChapterId,
                    operationTargetsOwnOriginal: false,
                    cancellationToken: cancellationToken
                );
            if (decision.Action != ArchiveMutationDecision.Proceed)
            {
                logger.LogError(
                    "Replaced merged archive backup {BackupPath} was preserved because it could not be safely deleted: {Reason}. The revert journal remains for recovery.",
                    backupPath,
                    decision.Reason
                );
                return false;
            }

            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Could not remove the replaced merged archive backup {BackupPath} after revert; the journal remains for recovery.",
                backupPath
            );
            return false;
        }
    }

    /// <summary>
    ///     Records the restored in-place part hash and staging temp on the revert journal, then moves
    ///     the consumed merged archive aside to its durable backup so the restored part can take the
    ///     archive's own path. The journal is updated before the move, so rollback can restore the
    ///     backup after any crash window.
    /// </summary>
    private async Task PrepareInPlaceArchiveReplacementAsync(
        string journalPath,
        ChapterMergeJournalRecord journal,
        ChapterMergeJournalRevertFiles revert,
        bool isUpscaled,
        string archivedPath,
        string backupPath,
        RestoredChapterPartPublication publication,
        string stagedPartPath,
        CancellationToken cancellationToken
    )
    {
        if (isUpscaled)
        {
            revert.UpscaledRestoredInPlacePartHash = publication.ContentHash;
            revert.UpscaledMergedArchiveBackupPath = backupPath;
        }
        else
        {
            revert.RestoredInPlacePartHash = publication.ContentHash;
            journal.BackupPath = backupPath;
        }

        if (!revert.StagingTempPaths.Contains(stagedPartPath, StringComparer.Ordinal))
        {
            revert.StagingTempPaths.Add(stagedPartPath);
        }

        await WriteJournalRecordAsync(journalPath, journal, cancellationToken);

        if (PathEntryExists(backupPath))
        {
            throw new IOException(
                $"Refusing to replace merged archive '{archivedPath}': the backup path '{backupPath}' already exists."
            );
        }

        if (!File.Exists(archivedPath) || new FileInfo(archivedPath).LinkTarget is not null)
        {
            throw new IOException(
                $"Refusing to replace merged archive '{archivedPath}': the archive is missing or a symbolic link."
            );
        }

        File.Move(archivedPath, backupPath, overwrite: false);
    }

    private static bool IsPartAtMergedArchivePath(
        string outputDirectory,
        IEnumerable<OriginalChapterPart> parts,
        string mergedArchivePath
    ) =>
        parts.Any(part =>
            ChapterArchivePath.TryResolveForMutation(
                outputDirectory,
                part.FileName,
                out string candidatePath,
                out _
            ) && ArchiveFileSafety.IsProvenSameEntry(candidatePath, mergedArchivePath)
        );

    private static string NewArchiveBackupPath(string archivePath)
    {
        string directory = Path.GetDirectoryName(archivePath)
            ?? throw new InvalidOperationException(
                $"Archive path '{archivePath}' has no directory for a replacement backup."
            );
        return Path.Combine(
            directory,
            $"{TempSiblingPath.BackupSafetyPrefix}{Guid.NewGuid():N}{Path.GetExtension(archivePath)}"
        );
    }

    /// <summary>
    ///     Records the preserved/refused archive decision on the revert journal. A recorded preserve
    ///     decision is never deleted by raw recovery; post-commit metadata/task actions are marked
    ///     completed only when they actually ran.
    /// </summary>
    private async Task MarkRevertArchivePreservedAsync(
        string journalPath,
        bool mergedArchiveRefused,
        string? refusalReason,
        bool preserveUpscaledArchive,
        bool clearPostCommitActions,
        CancellationToken cancellationToken
    )
    {
        try
        {
            await ChapterMergeJournal.UpdatePhaseAsync(
                journalPath,
                ChapterMergeJournalPhase.DbCommitted,
                error: mergedArchiveRefused
                    ? "merged archive deletion was refused; the archive is preserved and the journal records the preserve decision for safe recovery"
                    : "an archive was preserved after revert; recovery will keep the preserved archive",
                mutate: record =>
                {
                    if (mergedArchiveRefused || preserveUpscaledArchive || clearPostCommitActions)
                    {
                        record.PostCommit ??= new ChapterMergeJournalPostCommitActions();
                    }

                    if (mergedArchiveRefused)
                    {
                        record.PostCommit!.PreserveMergedArchive = true;
                        record.PostCommit.MergedArchiveDeleteRefused = true;
                        record.PostCommit.MergedArchiveDeleteRefusalReason = refusalReason;
                    }

                    if (preserveUpscaledArchive)
                    {
                        record.PostCommit!.PreserveUpscaledMergedArchive = true;
                    }

                    if (clearPostCommitActions)
                    {
                        record.PostCommit!.UpscalerMetadataPaths = [];
                        record.PostCommit.MissingUpscalePartFileNames = [];
                    }
                },
                cancellationToken: cancellationToken
            );
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Could not record the archive preserve decision on revert journal {JournalPath}; the journal remains for recovery, which revalidates every archive delete against the protected original archive index.",
                journalPath
            );
            throw new InvalidOperationException(
                $"Could not record the preserved archive decision on revert journal '{journalPath}'. The journal remains for recovery.",
                ex
            );
        }
    }

    private async Task RollbackRevertPreCommitAsync(
        string journalPath,
        Library library,
        LibraryMutationBatch heldBatch,
        CancellationToken cancellationToken
    )
    {
        ChapterMergeRecoveryMutationGuard mutationGuard =
            ChapterMergeRecoveryMutationGuard.CreateForLibrary(
                dbContext,
                library,
                heldBatch,
                logger
            );
        ChapterMergeRecoveryResult recovery = await ChapterMergeJournalRecovery.RecoverAsync(
            journalPath,
            (_, _) => Task.FromResult(ChapterMergeDbCommitState.NotCommitted),
            heldBatch,
            logger,
            cancellationToken,
            mutationGuard: mutationGuard
        );
        if (recovery.Outcome == ChapterMergeRecoveryOutcome.NeedsAttention)
        {
            logger.LogError(
                "Revert rollback for journal {JournalPath} needs attention: {Reason}",
                journalPath,
                recovery.Reason
            );
        }
    }

    private async Task RecordPublishedPartAsync(
        string journalPath,
        ChapterMergeJournalRecord journal,
        List<ChapterMergeJournalConsumedFile> entries,
        RestoredChapterPartPublication publication,
        CancellationToken cancellationToken
    )
    {
        ChapterMergeJournalConsumedFile? entry = entries.FirstOrDefault(item =>
            string.Equals(item.FullPath, publication.FullPath, PathComparison)
        );
        if (entry is null)
        {
            entry = new ChapterMergeJournalConsumedFile
            {
                FullPath = publication.FullPath,
                RelativePath = publication.FileName,
                Role = "RestoredPart",
            };
            entries.Add(entry);
        }

        entry.ContentHash = publication.ContentHash;
        await WriteJournalRecordAsync(journalPath, journal, cancellationToken);
    }

    private async Task SyncPublishedPartsFromDiskAsync(
        string journalPath,
        ChapterMergeJournalRecord journal,
        List<ChapterMergeJournalConsumedFile> entries,
        IEnumerable<string> restoredPaths,
        CancellationToken cancellationToken
    )
    {
        bool changed = false;
        foreach (string restoredPath in restoredPaths)
        {
            ChapterMergeJournalConsumedFile? entry = entries.FirstOrDefault(item =>
                string.Equals(item.FullPath, restoredPath, PathComparison)
            );
            if (entry is null)
            {
                continue;
            }

            if (File.Exists(restoredPath))
            {
                entry.ContentHash = await ContentHash.ComputeSha256HexAsync(
                    restoredPath,
                    cancellationToken
                );
                changed = true;
            }
        }

        if (changed)
        {
            await WriteJournalRecordAsync(journalPath, journal, cancellationToken);
        }
    }

    private static async Task WriteJournalRecordAsync(
        string journalPath,
        ChapterMergeJournalRecord journal,
        CancellationToken cancellationToken
    )
    {
        journal.UpdatedAtUtc = DateTime.UtcNow;
        await ChapterMergeJournal.WriteAsync(journalPath, journal, cancellationToken);
    }

    private async Task<OriginalArchiveIndex?> ReloadProtectedOriginalsAsync(
        Library library,
        string chapterFile,
        CancellationToken cancellationToken,
        LibraryMutationBatch? knownBatch = null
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
                ChapterMergeLibraryMutation.Roots(library),
                knownBatch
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
            // Queue an individual upscale task for each missing part using the original chapter's
            // profile unless one is already pending/processing for that chapter and profile.
            bool enqueued =
                await ChapterMergePostCommitRecoveryCore.EnqueueUpscaleTaskIfAbsentAsync(
                    dbContext,
                    taskQueue,
                    partChapter,
                    originalChapter.UpscalerProfile!,
                    cancellationToken
                );
            if (enqueued)
            {
                logger.LogInformation(
                    "Queued individual upscale task for missing part {FileName} (ChapterId {ChapterId})",
                    partChapter.FileName,
                    partChapter.Id
                );
            }
            else
            {
                logger.LogInformation(
                    "Skipped duplicate individual upscale task for missing part {FileName} (ChapterId {ChapterId}); a pending/processing task already exists",
                    partChapter.FileName,
                    partChapter.Id
                );
            }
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

    private static bool PathEntryExists(string path)
    {
        try
        {
            if (File.Exists(path) || Directory.Exists(path))
            {
                return true;
            }

            return new FileInfo(path).LinkTarget is not null;
        }
        catch
        {
            return true;
        }
    }

    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
}
