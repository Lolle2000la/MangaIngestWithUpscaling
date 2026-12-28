using System.IO.Compression;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.Integrations;
using MangaIngestWithUpscaling.Services.Upscaling;
using MangaIngestWithUpscaling.Shared.Constants;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.ChapterRecognition;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling.Spool;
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
    UnifiedTaskScheduler taskScheduler,
    IChapterMergePostCommitRecoveryService? postCommitRecoveryService = null,
    IChapterUpscaleSyncService? chapterUpscaleSyncService = null,
    IChapterUpscaleMetadataService? pageMetadataService = null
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

        /// <summary>
        ///     The old merged upscaled archive's per-page metadata aligned with its image entries
        ///     in natural order (a schema-2 marker maps its pages onto the entries; a legacy v1,
        ///     missing or unreadable marker degrades tolerantly), read once before the parts are
        ///     restored so each restored part can slice its range.
        /// </summary>
        public IReadOnlyList<PageUpscaleMetadata> UpscaledMergedPageMetadata { get; init; } = [];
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

        /// <summary>
        ///     Restored upscaled part final path -> the metadata slice taken from the old merged
        ///     archive's per-page metadata by the part's page range, reindexed to 0..count-1.
        /// </summary>
        public Dictionary<
            string,
            IReadOnlyList<PageUpscaleMetadata>
        > RestoredPartMetadata { get; } = new(PathComparer);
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

        string? upscaledMergedPathForStaging = ResolveUpscaledMergedPathForStaging(
            chapter,
            library
        );

        // Phase A (staging): pack every restored part archive into private sibling temps under
        // the chapter write gate only. No library mutation gate is held, and no journal, backup
        // or target is written before the under-gate validation in phase B.
        StagedRevert staged;
        {
            var stagingGatePaths = new List<string> { mergedChapterPath };
            if (upscaledMergedPathForStaging is not null)
            {
                stagingGatePaths.Add(upscaledMergedPathForStaging);
            }

            using IDisposable stageChapterLock =
                await ChapterArchiveWriteGate.AcquireExclusiveAsync(
                    stagingGatePaths,
                    cancellationToken
                );
            staged = await StageRevertAsync(chapter, library, mergedChapterPath, cancellationToken);
        }

        using StagedRevert stagedWrite = staged;

        // Canonical lock order: acquire the library mutation gate for the owning library roots
        // before the chapter path gate. The session validates a versioned, current, root-covering
        // index under the held library gate (reloading through a fresh loader when the supplied
        // index is stale or pre-epoch) and publishes the mutation version while the library gate is
        // still held on completion or partial failure.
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
                $"Refusing to revert merged chapter {chapter.FileName}: no complete fresh original archive index is available under the library mutation gate. No files were changed.";
            logger.LogError(reason);
            throw new InvalidOperationException(reason);
        }

        await using LibraryMutationSession revertSession = acquiredRevertSession;
        protectedOriginals = revertSession.Index;

        List<string> publishGatePaths = CollectPublishGatePaths(staged);
        IDisposable? chapterLock = await ChapterArchiveWriteGate.AcquireExclusiveAsync(
            publishGatePaths,
            cancellationToken
        );
        IDisposable? chapterPermit = ArchiveMutationPermit.CreateScope(publishGatePaths);

        List<OriginalChapterPart> originalParts = staged.OrderedParts;
        string seriesDirectory = staged.SeriesDirectory;
        UpscaledRevertPreparation upscaledPreparation = staged.UpscaledPreparation;
        string journalPath = staged.JournalPath;
        ChapterMergeJournalRecord revertJournal = staged.Journal;
        List<Chapter> restoredChapterEntities = [];
        int partCount = originalParts.Count;
        bool dbCommitted = false;
        bool saveAttempted = false;
        bool saveFailureHandled = false;
        bool journalWritten = false;
        UpscaledRevertOutcome? upscaledOutcome = null;

        try
        {
            // If a partial upscaling repair task was scheduled for this merged chapter, cancel it now to avoid wasted work
            await CancelPendingRepairTaskForChapterAsync(chapter.Id, cancellationToken);

            bool upscaledSoftPreserved = await ValidateStagedRevertUnderGateAsync(
                chapter,
                library,
                revertSession,
                staged,
                originalParts,
                cancellationToken
            );
            if (upscaledSoftPreserved)
            {
                ApplyUpscaledSoftPreserve(staged, revertJournal);
            }

            // The journal write is the first destructive mutation of this revert attempt. The
            // under-gate validation above proved every staged fact, protected original and output
            // snapshot unchanged, so a refusal leaves no journal, backup, target, DB or version change.
            revertSession.MarkMutationStarting();
            await ChapterMergeJournal.WriteAsync(journalPath, revertJournal, cancellationToken);
            journalWritten = true;
            AfterJournalWriteHookForTest.Value?.Invoke(journalPath);
            cancellationToken.ThrowIfCancellationRequested();

            StagedRestoredPart? normalInPlace = staged.NormalParts.FirstOrDefault(part =>
                part.HasStagedFile && part.InPlace
            );
            if (normalInPlace is not null)
            {
                string backupPath = staged.MergedArchiveBackupPath
                    ?? throw new InvalidOperationException(
                        $"Refusing to replace merged archive '{staged.MergedArchivePath}': no replacement backup path was prepared."
                    );
                await PrepareInPlaceArchiveReplacementAsync(
                    journalPath,
                    revertJournal,
                    revertJournal.Revert!,
                    isUpscaled: false,
                    staged.MergedArchivePath,
                    backupPath,
                    new RestoredChapterPartPublication(
                        normalInPlace.FileName,
                        normalInPlace.FinalPath,
                        normalInPlace.ContentHash
                    ),
                    normalInPlace.StagedTempPath,
                    cancellationToken
                );
            }

            await TransitionJournalPhaseAsync(
                journalPath,
                revertJournal,
                ChapterMergeJournalPhase.TargetBackedUp,
                cancellationToken
            );

            foreach (
                StagedRestoredPart part in staged.NormalParts.Where(part =>
                    part.HasStagedFile && !part.InPlace
                )
            )
            {
                await CommitStagedRestoredPartAsync(
                    part,
                    "restored chapter part",
                    cancellationToken
                );
            }

            if (normalInPlace is not null && normalInPlace.HasStagedFile)
            {
                await CommitStagedRestoredPartAsync(
                    normalInPlace,
                    "restored chapter part",
                    cancellationToken
                );
            }

            if (!upscaledSoftPreserved && staged.UpscaledParts.Count > 0)
            {
                StagedRestoredPart? upscaledInPlace = staged.UpscaledParts.FirstOrDefault(part =>
                    part.HasStagedFile && part.InPlace
                );
                if (upscaledInPlace is not null)
                {
                    string upscaledBackupPath = staged.UpscaledMergedArchiveBackupPath
                        ?? throw new InvalidOperationException(
                            $"Refusing to replace upscaled merged archive '{staged.UpscaledMergedPath}': no replacement backup path was prepared."
                        );
                    await PrepareInPlaceArchiveReplacementAsync(
                        journalPath,
                        revertJournal,
                        revertJournal.Revert!,
                        isUpscaled: true,
                        staged.UpscaledMergedPath!,
                        upscaledBackupPath,
                        new RestoredChapterPartPublication(
                            upscaledInPlace.FileName,
                            upscaledInPlace.FinalPath,
                            upscaledInPlace.ContentHash
                        ),
                        upscaledInPlace.StagedTempPath,
                        cancellationToken
                    );
                }

                foreach (
                    StagedRestoredPart part in staged.UpscaledParts.Where(part =>
                        part.HasStagedFile && !part.InPlace
                    )
                )
                {
                    await CommitStagedRestoredPartAsync(
                        part,
                        "restored upscaled chapter part",
                        cancellationToken
                    );
                }

                if (upscaledInPlace is not null && upscaledInPlace.HasStagedFile)
                {
                    await CommitStagedRestoredPartAsync(
                        upscaledInPlace,
                        "restored upscaled chapter part",
                        cancellationToken
                    );
                }
            }

            await TransitionJournalPhaseAsync(
                journalPath,
                revertJournal,
                ChapterMergeJournalPhase.Published,
                cancellationToken
            );
            AfterPublishHookForTest.Value?.Invoke(journalPath);
            cancellationToken.ThrowIfCancellationRequested();

            upscaledOutcome = BuildUpscaledRevertOutcome(staged, upscaledSoftPreserved);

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

            List<FoundChapter> restoredChapters = staged
                .NormalParts.Select(part => part.Chapter)
                .ToList();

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
                    ct => ChapterRowWriteGuard.GuardedSaveChangesAsync(dbContext, ct),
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
                journalWritten
                && revertJournal is not null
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

    private static readonly AsyncLocal<Action<RevertStagingContext>?> AfterStagingHookForTest =
        new();
    private static readonly AsyncLocal<Action<string>?> AfterJournalWriteHookForTest = new();
    private static readonly AsyncLocal<Action<string>?> AfterPublishHookForTest = new();

    internal static IDisposable BeginAfterStagingHookForTest(Action<RevertStagingContext> hook)
    {
        ArgumentNullException.ThrowIfNull(hook);
        Action<RevertStagingContext>? previous = AfterStagingHookForTest.Value;
        AfterStagingHookForTest.Value = hook;
        return new HookScope(() => AfterStagingHookForTest.Value = previous);
    }

    internal static IDisposable BeginAfterJournalWriteHookForTest(Action<string> hook)
    {
        ArgumentNullException.ThrowIfNull(hook);
        Action<string>? previous = AfterJournalWriteHookForTest.Value;
        AfterJournalWriteHookForTest.Value = hook;
        return new HookScope(() => AfterJournalWriteHookForTest.Value = previous);
    }

    internal static IDisposable BeginAfterPublishHookForTest(Action<string> hook)
    {
        ArgumentNullException.ThrowIfNull(hook);
        Action<string>? previous = AfterPublishHookForTest.Value;
        AfterPublishHookForTest.Value = hook;
        return new HookScope(() => AfterPublishHookForTest.Value = previous);
    }

    private sealed class HookScope(Action restore) : IDisposable
    {
        private Action? _restore = restore;

        public void Dispose() => Interlocked.Exchange(ref _restore, null)?.Invoke();
    }

    internal sealed record RevertStagingContext(
        string OperationId,
        string MergedArchivePath,
        string? UpscaledMergedArchivePath,
        IReadOnlyList<string> NormalOutputPaths,
        IReadOnlyList<string> UpscaledOutputPaths,
        IReadOnlyList<string> StagedTempPaths
    );

    private sealed record RevertFileSnapshot(
        bool Exists,
        bool IsSymlink,
        string? LinkTarget,
        string? ContentHash
    );

    private sealed record PlannedRestoredPart(
        OriginalChapterPart Part,
        string FinalPath,
        RevertFileSnapshot Snapshot,
        bool InPlace
    );

    private sealed class StagedRestoredPart
    {
        public required OriginalChapterPart OriginalPart { get; init; }
        public required string FileName { get; init; }
        public required string FinalPath { get; init; }
        public required string StagedTempPath { get; init; }
        public required string ContentHash { get; init; }
        public required bool InPlace { get; init; }
        public required bool OutputPreExisted { get; init; }
        public required bool HasStagedFile { get; init; }
        public required FoundChapter Chapter { get; init; }
    }

    private sealed class StagedRevert : IDisposable
    {
        private int _disposed;

        public required string OperationId { get; init; }
        public required string MergedArchivePath { get; init; }
        public required RevertFileSnapshot MergedSnapshot { get; init; }
        public required string SeriesDirectory { get; init; }
        public required List<OriginalChapterPart> OrderedParts { get; init; }
        public required UpscaledRevertPreparation UpscaledPreparation { get; init; }
        public required string? UpscaledMergedPath { get; init; }
        public required string? UpscaledRoot { get; init; }
        public required string? UpscaledSeriesDirectory { get; init; }
        public required List<StagedRestoredPart> NormalParts { get; init; }
        public required List<StagedRestoredPart> UpscaledParts { get; init; }
        public required Dictionary<string, RevertFileSnapshot> OutputSnapshots { get; init; }
        public required Dictionary<string, RevertFileSnapshot> BackupSnapshots { get; init; }
        public required string? MergedArchiveBackupPath { get; init; }
        public required string? UpscaledMergedArchiveBackupPath { get; init; }
        public required string JournalPath { get; init; }
        public required ChapterMergeJournalRecord Journal { get; init; }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            foreach (
                StagedRestoredPart part in NormalParts
                    .Concat(UpscaledParts)
                    .Where(part => part.HasStagedFile)
            )
            {
                TryDeleteStagingTempFile(part.StagedTempPath);
            }
        }
    }

    private static StringComparer PathComparer =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static string? ResolveUpscaledMergedPathForStaging(Chapter chapter, Library library)
    {
        if (
            !chapter.IsUpscaled
            || chapter.UpscalerProfile == null
            || string.IsNullOrWhiteSpace(library.UpscaledLibraryPath)
        )
        {
            return null;
        }

        if (
            !ChapterArchivePath.TryResolveForMutation(
                chapter,
                library.UpscaledLibraryPath,
                out string upscaledMergedPath,
                out string upscaledPathError
            )
        )
        {
            throw new InvalidOperationException(
                $"Refusing to restore upscaled chapter parts: {upscaledPathError}. No files or database rows were changed."
            );
        }

        return upscaledMergedPath;
    }

    private string ValidateStagingOutputDirectory(
        string directory,
        string libraryRoot,
        string label
    )
    {
        if (
            string.IsNullOrWhiteSpace(directory)
            || !Path.IsPathRooted(directory)
            || !PhysicalPathResolver.TryNormalizeFullPath(directory, out string normalized)
            || !Directory.Exists(normalized)
        )
        {
            throw new InvalidOperationException(
                $"Refusing to {label}: the output directory '{directory}' is empty, not absolute, invalid or missing. No files were changed."
            );
        }

        if (!ArchiveFileSafety.IsStrictlyUnderDirectory(normalized, libraryRoot))
        {
            throw new InvalidOperationException(
                $"Refusing to {label} into '{normalized}': the output directory is not strictly inside the library root '{libraryRoot}'. No files were changed."
            );
        }

        return normalized;
    }

    private async Task<StagedRevert> StageRevertAsync(
        Chapter chapter,
        Library library,
        string mergedChapterPath,
        CancellationToken cancellationToken
    )
    {
        MergedChapterInfo? mergeInfo = await GetMergeInfoAsync(chapter, cancellationToken);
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

        List<OriginalChapterPart>? rawOriginalParts = mergeInfo.OriginalParts;
        if (rawOriginalParts == null || !rawOriginalParts.Any())
        {
            throw new InvalidOperationException(localizer["Error_InvalidMergeInfo"]);
        }

        List<OriginalChapterPart> originalParts = await ValidateAndOrderOriginalPartsAsync(
            mergedChapterPath,
            rawOriginalParts,
            cancellationToken
        );

        string seriesDirectory = ValidateStagingOutputDirectory(
            ChapterArchivePath.DirectoryIn(chapter, library.NotUpscaledLibraryPath),
            library.NotUpscaledLibraryPath,
            "restore chapter parts"
        );

        UpscaledRevertPreparation upscaledPreparation = await PrepareUpscaledRevertAsync(
            chapter,
            library,
            originalParts,
            cancellationToken
        );

        RevertFileSnapshot mergedSnapshot = await CaptureFileSnapshotAsync(
            mergedChapterPath,
            cancellationToken
        );
        if (mergedSnapshot.ContentHash is null)
        {
            throw new IOException(
                $"Refusing to revert merged chapter '{mergedChapterPath}': the merged archive could not be read."
            );
        }

        var normalPlans = new List<PlannedRestoredPart>(originalParts.Count);
        foreach (OriginalChapterPart part in originalParts)
        {
            string finalPath = Path.GetFullPath(Path.Combine(seriesDirectory, part.FileName));
            bool inPlace = ArchiveFileSafety.IsProvenSameEntry(finalPath, mergedChapterPath);
            RevertFileSnapshot snapshot = await CaptureFileSnapshotAsync(
                finalPath,
                cancellationToken
            );
            normalPlans.Add(new PlannedRestoredPart(part, finalPath, snapshot, inPlace));
        }

        string? upscaledRoot = upscaledPreparation.Applies
            ? upscaledPreparation.UpscaledRoot
            : null;
        string? upscaledMergedPath = upscaledPreparation.Applies
            ? upscaledPreparation.UpscaledMergedPath
            : null;
        bool stagesUpscaledParts =
            upscaledPreparation.Applies
            && upscaledPreparation.UpscaledMergedExists
            && upscaledPreparation.AvailableParts.Count > 0
            && upscaledPreparation.UpscaledSeriesDirectory is not null
            && upscaledRoot is not null
            && upscaledMergedPath is not null;
        string? upscaledSeriesDirectory = stagesUpscaledParts
            ? ValidateStagingOutputDirectory(
                upscaledPreparation.UpscaledSeriesDirectory!,
                upscaledRoot!,
                "restore upscaled chapter parts"
            )
            : null;

        var upscaledPlans = new List<PlannedRestoredPart>();
        if (stagesUpscaledParts)
        {
            foreach (OriginalChapterPart part in upscaledPreparation.AvailableParts)
            {
                string finalPath = Path.GetFullPath(
                    Path.Combine(upscaledSeriesDirectory!, part.FileName)
                );
                bool inPlace = ArchiveFileSafety.IsProvenSameEntry(finalPath, upscaledMergedPath!);
                RevertFileSnapshot snapshot = await CaptureFileSnapshotAsync(
                    finalPath,
                    cancellationToken
                );
                upscaledPlans.Add(new PlannedRestoredPart(part, finalPath, snapshot, inPlace));
            }
        }

        string operationId = Guid.NewGuid().ToString("N");
        string journalPath = ChapterMergeJournal.GetJournalPath(mergedChapterPath, operationId);
        var createdTempPaths = new List<string>();
        var createdStagingDirectories = new List<string>();
        // Confine staging-directory tracking and cleanup to the library's configured normal and
        // upscaled roots so a staging failure can never record or remove a root/ancestor.
        string?[] allowedStagingRoots =
        [
            library.NotUpscaledLibraryPath,
            library.UpscaledLibraryPath,
        ];

        try
        {
            string normalStagingDirectory = Path.Combine(
                seriesDirectory,
                $".miwu-revert-stage-{operationId}"
            );
            if (PathEntryExists(normalStagingDirectory))
            {
                throw new IOException(
                    $"Refusing to restore chapter parts: the staging directory '{normalStagingDirectory}' already exists."
                );
            }

            ChapterMergeStagingDirectories.CreateDirectoryTracked(
                normalStagingDirectory,
                createdStagingDirectories,
                allowedStagingRoots
            );
            List<FoundChapter> stagedNormal = await chapterPartMerger.RestoreChapterPartsAsync(
                mergedChapterPath,
                originalParts,
                normalStagingDirectory,
                cancellationToken
            ) ?? [];
            List<StagedRestoredPart> normalParts = await MoveStagedRestoredPartsAsync(
                stagedNormal,
                normalPlans,
                normalStagingDirectory,
                seriesDirectory,
                createdTempPaths,
                cancellationToken
            );

            var upscaledParts = new List<StagedRestoredPart>();
            if (
                upscaledPlans.Count > 0
                && upscaledSeriesDirectory is not null
                && upscaledMergedPath is not null
            )
            {
                string upscaledStagingDirectory = Path.Combine(
                    upscaledSeriesDirectory,
                    $".miwu-revert-stage-{operationId}-u"
                );
                if (PathEntryExists(upscaledStagingDirectory))
                {
                    throw new IOException(
                        $"Refusing to restore upscaled chapter parts: the staging directory '{upscaledStagingDirectory}' already exists."
                    );
                }

                ChapterMergeStagingDirectories.CreateDirectoryTracked(
                    upscaledStagingDirectory,
                    createdStagingDirectories,
                    allowedStagingRoots
                );
                List<FoundChapter> stagedUpscaled =
                    await chapterPartMerger.RestoreChapterPartsAsync(
                        upscaledMergedPath,
                        upscaledPreparation.AvailableParts,
                        upscaledStagingDirectory,
                        cancellationToken
                    ) ?? [];
                upscaledParts = await MoveStagedRestoredPartsAsync(
                    stagedUpscaled,
                    upscaledPlans,
                    upscaledStagingDirectory,
                    upscaledSeriesDirectory,
                    createdTempPaths,
                    cancellationToken
                );
            }

            string? normalBackupPath = normalParts.Any(part => part.InPlace)
                ? NewArchiveBackupPath(mergedChapterPath)
                : null;
            string? upscaledBackupPath =
                upscaledParts.Any(part => part.InPlace) && upscaledMergedPath is not null
                    ? NewArchiveBackupPath(upscaledMergedPath)
                    : null;

            var backupSnapshots = new Dictionary<string, RevertFileSnapshot>(PathComparer);
            if (normalBackupPath is not null)
            {
                backupSnapshots[normalBackupPath] = await CaptureFileSnapshotAsync(
                    normalBackupPath,
                    cancellationToken
                );
            }

            if (upscaledBackupPath is not null)
            {
                backupSnapshots[upscaledBackupPath] = await CaptureFileSnapshotAsync(
                    upscaledBackupPath,
                    cancellationToken
                );
            }

            var outputSnapshots = new Dictionary<string, RevertFileSnapshot>(PathComparer);
            foreach (PlannedRestoredPart plan in normalPlans)
            {
                outputSnapshots[plan.FinalPath] = plan.Snapshot;
            }

            foreach (PlannedRestoredPart plan in upscaledPlans)
            {
                outputSnapshots[plan.FinalPath] = plan.Snapshot;
            }

            var stagingContext = new RevertStagingContext(
                operationId,
                mergedChapterPath,
                upscaledMergedPath,
                normalPlans.Select(plan => plan.FinalPath).ToList(),
                upscaledPlans.Select(plan => plan.FinalPath).ToList(),
                normalParts.Concat(upscaledParts).Select(part => part.StagedTempPath).ToList()
            );
            cancellationToken.ThrowIfCancellationRequested();
            AfterStagingHookForTest.Value?.Invoke(stagingContext);
            cancellationToken.ThrowIfCancellationRequested();

            ChapterMergeJournalRecord journal = BuildRevertJournalRecord(
                chapter,
                library,
                mergedChapterPath,
                operationId,
                mergedSnapshot.ContentHash,
                originalParts,
                seriesDirectory,
                upscaledPreparation,
                normalParts,
                upscaledParts,
                normalBackupPath,
                upscaledBackupPath
            );

            return new StagedRevert
            {
                OperationId = operationId,
                MergedArchivePath = mergedChapterPath,
                MergedSnapshot = mergedSnapshot,
                SeriesDirectory = seriesDirectory,
                OrderedParts = originalParts,
                UpscaledPreparation = upscaledPreparation,
                UpscaledMergedPath = upscaledMergedPath,
                UpscaledRoot = upscaledRoot,
                UpscaledSeriesDirectory = upscaledSeriesDirectory,
                NormalParts = normalParts,
                UpscaledParts = upscaledParts,
                OutputSnapshots = outputSnapshots,
                BackupSnapshots = backupSnapshots,
                MergedArchiveBackupPath = normalBackupPath,
                UpscaledMergedArchiveBackupPath = upscaledBackupPath,
                JournalPath = journalPath,
                Journal = journal,
            };
        }
        catch
        {
            foreach (string tempPath in createdTempPaths)
            {
                TryDeleteStagingTempFile(tempPath);
            }

            throw;
        }
        finally
        {
            ChapterMergeStagingDirectories.TryRemoveCreatedEmptyDirectories(
                createdStagingDirectories,
                logger,
                allowedStagingRoots
            );
        }
    }

    private async Task<List<StagedRestoredPart>> MoveStagedRestoredPartsAsync(
        IReadOnlyList<FoundChapter> restoredChapters,
        IReadOnlyList<PlannedRestoredPart> plans,
        string stagingDirectory,
        string outputDirectory,
        List<string> createdTempPaths,
        CancellationToken cancellationToken
    )
    {
        var planByFileName = plans.ToDictionary(
            plan => plan.Part.FileName,
            plan => plan,
            PathComparer
        );
        var stagedParts = new List<StagedRestoredPart>(restoredChapters.Count);
        foreach (FoundChapter restored in restoredChapters)
        {
            if (!planByFileName.TryGetValue(restored.FileName, out PlannedRestoredPart? plan))
            {
                throw new InvalidOperationException(
                    $"Restored chapter part '{restored.FileName}' does not correspond to a recorded original part."
                );
            }

            string stagedFilePath = Path.Combine(stagingDirectory, restored.FileName);
            if (!File.Exists(stagedFilePath))
            {
                throw new IOException(
                    $"The staged restored chapter part '{stagedFilePath}' was not created."
                );
            }

            string stagedTempPath = TempSiblingPath.For(plan.FinalPath, "restore");
            if (PathEntryExists(stagedTempPath))
            {
                throw new IOException(
                    $"Refusing to restore chapter part '{plan.FinalPath}': the staging path '{stagedTempPath}' already exists."
                );
            }

            File.Move(stagedFilePath, stagedTempPath, overwrite: false);
            createdTempPaths.Add(stagedTempPath);
            string contentHash = await ContentHash.ComputeSha256HexAsync(
                stagedTempPath,
                cancellationToken
            );
            stagedParts.Add(
                new StagedRestoredPart
                {
                    OriginalPart = plan.Part,
                    FileName = restored.FileName,
                    FinalPath = plan.FinalPath,
                    StagedTempPath = stagedTempPath,
                    ContentHash = contentHash,
                    InPlace = plan.InPlace,
                    OutputPreExisted = plan.Snapshot.Exists,
                    HasStagedFile = true,
                    Chapter = new FoundChapter(
                        restored.FileName,
                        Path.GetRelativePath(outputDirectory, plan.FinalPath),
                        restored.StorageType,
                        restored.Metadata
                    ),
                }
            );
        }

        return stagedParts;
    }

    private async Task<bool> ValidateStagedRevertUnderGateAsync(
        Chapter chapter,
        Library library,
        LibraryMutationSession revertSession,
        StagedRevert staged,
        List<OriginalChapterPart> originalParts,
        CancellationToken cancellationToken
    )
    {
        string?[] libraryRoots = ChapterMergeLibraryMutation.Roots(library);
        OriginalArchiveIndex protectedOriginals = revertSession.Index;
        if (
            !protectedOriginals.IsComplete
            || protectedOriginals.IsStale
            || !ChapterMergeLibraryMutation.IsVersionedAndCurrentCovering(
                protectedOriginals,
                libraryRoots,
                revertSession.Batch
            )
        )
        {
            throw new InvalidOperationException(
                $"Refusing to revert merged chapter {chapter.FileName}: the protected-original archive index is incomplete, stale or pre-epoch. No files or database rows were changed."
            );
        }

        // Fresh-row validation under the held gate: a concurrent delete or rename after staging
        // must fail closed before the journal write, so the merged row is never resurrected
        // or overwritten and no staged/restored file is published against a stale snapshot.
        Chapter? freshMergedChapter = await dbContext
            .Chapters.AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == chapter.Id, cancellationToken);
        if (freshMergedChapter is null)
        {
            throw new InvalidOperationException(
                $"Refusing to revert merged chapter '{chapter.FileName}' (chapter row {chapter.Id}): the merged chapter row was removed after the revert was staged. No files or database rows were changed."
            );
        }

        if (
            freshMergedChapter.MangaId != chapter.MangaId
            || !string.Equals(
                freshMergedChapter.FileName,
                chapter.FileName,
                StringComparison.Ordinal
            )
            || !string.Equals(
                freshMergedChapter.RelativePath,
                chapter.RelativePath,
                StringComparison.Ordinal
            )
            || freshMergedChapter.IsUpscaled != chapter.IsUpscaled
            || freshMergedChapter.UpscalerProfileId != chapter.UpscalerProfileId
        )
        {
            throw new InvalidOperationException(
                $"Refusing to revert merged chapter '{chapter.FileName}' (chapter row {chapter.Id}): the merged chapter row changed after the revert was staged (current FileName '{freshMergedChapter.FileName}', current RelativePath '{freshMergedChapter.RelativePath}'). No files or database rows were changed."
            );
        }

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

        await VerifySnapshotUnchangedAsync(
            staged.MergedArchivePath,
            staged.MergedSnapshot,
            "merged archive",
            chapter.FileName,
            cancellationToken
        );

        UpscaledRevertPreparation currentUpscaled = await PrepareUpscaledRevertAsync(
            chapter,
            library,
            originalParts,
            cancellationToken
        );
        if (!UpscaledPreparationMatches(staged.UpscaledPreparation, currentUpscaled))
        {
            throw new InvalidOperationException(
                $"Refusing to revert merged chapter '{chapter.FileName}': the upscaled merged archive or restored upscaled targets changed after staging. No files or database rows were changed."
            );
        }

        foreach (KeyValuePair<string, RevertFileSnapshot> output in staged.OutputSnapshots)
        {
            await VerifySnapshotUnchangedAsync(
                output.Key,
                output.Value,
                "restored part output",
                chapter.FileName,
                cancellationToken
            );
        }

        foreach (
            StagedRestoredPart part in staged
                .NormalParts.Concat(staged.UpscaledParts)
                .Where(part => part.HasStagedFile)
        )
        {
            RevertFileSnapshot tempSnapshot = await CaptureFileSnapshotAsync(
                part.StagedTempPath,
                cancellationToken
            );
            if (
                !tempSnapshot.Exists
                || tempSnapshot.IsSymlink
                || !ContentHash.Matches(part.ContentHash, tempSnapshot.ContentHash)
            )
            {
                throw new InvalidOperationException(
                    $"Refusing to revert merged chapter '{chapter.FileName}': staged restored part '{part.StagedTempPath}' changed after staging. No files or database rows were changed."
                );
            }
        }

        foreach (KeyValuePair<string, RevertFileSnapshot> backup in staged.BackupSnapshots)
        {
            RevertFileSnapshot backupSnapshot = await CaptureFileSnapshotAsync(
                backup.Key,
                cancellationToken
            );
            if (backupSnapshot.Exists)
            {
                throw new InvalidOperationException(
                    $"Refusing to replace merged archive '{staged.MergedArchivePath}': the backup path '{backup.Key}' already exists. No files or database rows were changed."
                );
            }
        }

        // Never write a restored part over a protected original (including an internal symlink
        // resolving at another chapter's original).
        GuardRestoreOutputPathsAgainstOriginals(
            restoreGuardIndex,
            chapter,
            staged.SeriesDirectory,
            originalParts,
            library.NotUpscaledLibraryPath,
            "Restored original chapter part"
        );

        foreach (
            StagedRestoredPart part in staged.NormalParts.Where(part =>
                part.HasStagedFile && !part.InPlace
            )
        )
        {
            if (PathEntryExists(part.FinalPath))
            {
                throw new IOException(
                    $"Refusing to restore chapter part '{part.FinalPath}': the path already exists and will not be overwritten."
                );
            }
        }

        bool upscaledSoftPreserved = false;
        UpscaledRevertPreparation upscaled = staged.UpscaledPreparation;
        if (
            upscaled.Applies
            && upscaled.UpscaledMergedExists
            && upscaled.AvailableParts.Count > 0
            && upscaled.UpscaledRoot is not null
            && staged.UpscaledSeriesDirectory is not null
            && staged.UpscaledMergedPath is not null
        )
        {
            IReadOnlyList<string> pendingNormalPaths = staged
                .NormalParts.Select(part => part.FinalPath)
                .ToList();
            OriginalArchiveIndex upscaledGuardIndex = protectedOriginals.TryAddChapterPaths(
                chapter.Id,
                pendingNormalPaths
            )
                ?? throw new InvalidOperationException(
                    $"Refusing to restore upscaled parts for merged chapter {chapter.FileName}: a pending restored part path could not be made visible to the protected-original guard. The revert was aborted before any upscaled part was written."
                );
            try
            {
                GuardRestoreOutputPathsAgainstOriginals(
                    upscaledGuardIndex,
                    chapter,
                    staged.UpscaledSeriesDirectory,
                    upscaled.AvailableParts,
                    upscaled.UpscaledRoot,
                    "Restored upscaled chapter part"
                );

                foreach (
                    StagedRestoredPart part in staged.UpscaledParts.Where(part =>
                        part.HasStagedFile && !part.InPlace
                    )
                )
                {
                    if (PathEntryExists(part.FinalPath))
                    {
                        throw new IOException(
                            $"Refusing to restore chapter part '{part.FinalPath}': the path already exists and will not be overwritten."
                        );
                    }
                }
            }
            catch (InvalidOperationException ex) when (IsUpscaledSoftPreserveConflict(ex))
            {
                logger.LogWarning(
                    ex,
                    "Preserving merged upscaled archive {MergedFile} while reverting {ChapterFile}: restored upscaled part conflicts with a protected original.",
                    staged.UpscaledMergedPath,
                    chapter.FileName
                );
                upscaledSoftPreserved = true;
            }
        }

        return upscaledSoftPreserved;
    }

    private static bool IsUpscaledSoftPreserveConflict(InvalidOperationException ex) =>
        ex.Message.Contains("protected original", StringComparison.OrdinalIgnoreCase)
        || ex.Message.Contains(
            "not strictly inside the library root",
            StringComparison.OrdinalIgnoreCase
        )
        || ex.Message.Contains("symbolic link", StringComparison.OrdinalIgnoreCase)
        || ex.Message.Contains("alias", StringComparison.OrdinalIgnoreCase);

    private static bool UpscaledPreparationMatches(
        UpscaledRevertPreparation expected,
        UpscaledRevertPreparation actual
    ) =>
        expected.Applies == actual.Applies
        && (
            !expected.Applies
            || (
                string.Equals(expected.UpscaledRoot, actual.UpscaledRoot, PathComparison)
                && string.Equals(
                    expected.UpscaledSeriesDirectory,
                    actual.UpscaledSeriesDirectory,
                    PathComparison
                )
                && string.Equals(
                    expected.UpscaledMergedPath,
                    actual.UpscaledMergedPath,
                    PathComparison
                )
                && string.Equals(
                    expected.UpscaledMergedHash,
                    actual.UpscaledMergedHash,
                    StringComparison.Ordinal
                )
                && expected.UpscaledMergedExists == actual.UpscaledMergedExists
                && PartSequencesEqual(expected.AvailableParts, actual.AvailableParts)
                && PartSequencesEqual(expected.MissingParts, actual.MissingParts)
                && PathSequencesEqual(
                    expected.ExistingIndividualPartPaths,
                    actual.ExistingIndividualPartPaths
                )
            )
        );

    private static bool PartSequencesEqual(
        IReadOnlyList<OriginalChapterPart> left,
        IReadOnlyList<OriginalChapterPart> right
    )
    {
        if (left.Count != right.Count)
        {
            return false;
        }

        for (int i = 0; i < left.Count; i++)
        {
            if (!string.Equals(left[i].FileName, right[i].FileName, PathComparison))
            {
                return false;
            }
        }

        return true;
    }

    private static bool PathSequencesEqual(IReadOnlyList<string> left, IReadOnlyList<string> right)
    {
        if (left.Count != right.Count)
        {
            return false;
        }

        for (int i = 0; i < left.Count; i++)
        {
            if (!string.Equals(left[i], right[i], PathComparison))
            {
                return false;
            }
        }

        return true;
    }

    private static async Task<RevertFileSnapshot> CaptureFileSnapshotAsync(
        string path,
        CancellationToken cancellationToken
    )
    {
        bool isSymlink = false;
        string? linkTarget = null;
        bool exists;
        try
        {
            var info = new FileInfo(path);
            linkTarget = info.LinkTarget;
            isSymlink = linkTarget is not null;
            exists = File.Exists(path) || Directory.Exists(path) || isSymlink;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new RevertFileSnapshot(true, false, null, null);
        }

        string? hash = null;
        if (File.Exists(path))
        {
            try
            {
                hash = await ContentHash.ComputeSha256HexAsync(path, cancellationToken);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A broken or concurrently removed symlink still has a presence/link snapshot;
                // the under-gate validation rechecks it and refuses if it changed.
                hash = null;
            }
        }

        return new RevertFileSnapshot(exists, isSymlink, linkTarget, hash);
    }

    private static async Task VerifySnapshotUnchangedAsync(
        string path,
        RevertFileSnapshot expected,
        string label,
        string chapterFileName,
        CancellationToken cancellationToken
    )
    {
        RevertFileSnapshot current = await CaptureFileSnapshotAsync(path, cancellationToken);
        bool changed =
            expected.Exists != current.Exists
            || expected.IsSymlink != current.IsSymlink
            || !string.Equals(expected.LinkTarget, current.LinkTarget, StringComparison.Ordinal)
            || (
                expected.ContentHash is not null
                && !ContentHash.Matches(expected.ContentHash, current.ContentHash)
            );
        if (changed)
        {
            throw new InvalidOperationException(
                $"Refusing to revert merged chapter '{chapterFileName}': {label} '{path}' changed after staging. No files or database rows were changed."
            );
        }
    }

    private static async Task TransitionJournalPhaseAsync(
        string journalPath,
        ChapterMergeJournalRecord journal,
        ChapterMergeJournalPhase phase,
        CancellationToken cancellationToken
    )
    {
        journal.Phase = phase;
        await ChapterMergeJournal.UpdatePhaseAsync(
            journalPath,
            phase,
            cancellationToken: cancellationToken
        );
    }

    private async Task CommitStagedRestoredPartAsync(
        StagedRestoredPart part,
        string label,
        CancellationToken cancellationToken
    )
    {
        if (
            !File.Exists(part.StagedTempPath)
            || new FileInfo(part.StagedTempPath).LinkTarget is not null
        )
        {
            throw new IOException(
                $"Refusing to publish {label} '{part.FinalPath}': the staged temp '{part.StagedTempPath}' is missing or a symbolic link."
            );
        }

        if (PathEntryExists(part.FinalPath))
        {
            throw new IOException(
                $"Refusing to publish {label} '{part.FinalPath}': the destination already exists."
            );
        }

        File.Move(part.StagedTempPath, part.FinalPath, overwrite: false);

        if (!File.Exists(part.FinalPath) || PathEntryExists(part.StagedTempPath))
        {
            throw new IOException(
                $"Publishing {label} '{part.FinalPath}' could not be verified (target exists: {File.Exists(part.FinalPath)}, staging temp remains: {PathEntryExists(part.StagedTempPath)})."
            );
        }

        string publishedHash = await ContentHash.ComputeSha256HexAsync(
            part.FinalPath,
            cancellationToken
        );
        if (!ContentHash.Matches(part.ContentHash, publishedHash))
        {
            throw new IOException(
                $"Publishing {label} '{part.FinalPath}' was not verified: the published hash does not match the staged archive."
            );
        }
    }

    private UpscaledRevertOutcome BuildUpscaledRevertOutcome(
        StagedRevert staged,
        bool upscaledSoftPreserved
    )
    {
        var outcome = new UpscaledRevertOutcome();
        UpscaledRevertPreparation preparation = staged.UpscaledPreparation;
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

        if (upscaledSoftPreserved)
        {
            outcome.SoftPreserved = true;
            outcome.UpscaledContentParts.Clear();
            outcome.RestoredUpscaledPartPaths.Clear();
            outcome.MissingParts.Clear();
            outcome.MissingParts.AddRange(preparation.AvailableParts);
            outcome.MissingParts.AddRange(preparation.MissingParts);
            return outcome;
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

        var restoredPathsByName = staged.UpscaledParts.ToDictionary(
            part => part.FileName,
            part => part.FinalPath,
            PathComparer
        );
        foreach (OriginalChapterPart available in preparation.AvailableParts)
        {
            if (restoredPathsByName.TryGetValue(available.FileName, out string? restoredPath))
            {
                outcome.UpscaledContentParts.Add(available.FileName);
                outcome.RestoredUpscaledPartPaths.Add(restoredPath);
                outcome.RestoredPartMetadata[restoredPath] =
                    UpscaleMetadataArchiveMapper.SliceForRange(
                        preparation.UpscaledMergedPageMetadata,
                        available.StartPageIndex,
                        available.EndPageIndex
                    );
            }
            else
            {
                outcome.MissingParts.Add(available);
            }
        }

        return outcome;
    }

    private static void ApplyUpscaledSoftPreserve(
        StagedRevert staged,
        ChapterMergeJournalRecord journal
    )
    {
        foreach (StagedRestoredPart part in staged.UpscaledParts.Where(part => part.HasStagedFile))
        {
            TryDeleteStagingTempFile(part.StagedTempPath);
        }

        ChapterMergeJournalRevertFiles? revert = journal.Revert;
        if (revert is null)
        {
            return;
        }

        revert.RestoredUpscaledParts.Clear();
        revert.UpscaledRestoredInPlacePartHash = null;
        revert.UpscaledMergedArchiveBackupPath = null;
        var upscaledTemps = staged
            .UpscaledParts.Where(part => part.HasStagedFile)
            .Select(part => part.StagedTempPath)
            .ToHashSet(PathComparer);
        revert.StagingTempPaths.RemoveAll(path => upscaledTemps.Contains(path));
    }

    private static List<string> CollectPublishGatePaths(StagedRevert staged)
    {
        var paths = new HashSet<string>(PathComparer) { staged.MergedArchivePath };
        if (
            staged.UpscaledMergedPath is not null
            && (
                staged.UpscaledParts.Count > 0
                || (
                    staged.UpscaledPreparation.UpscaledMergedExists
                    && staged.UpscaledPreparation.AvailableParts.Count > 0
                )
            )
        )
        {
            paths.Add(staged.UpscaledMergedPath);
        }

        foreach (
            StagedRestoredPart part in staged
                .NormalParts.Concat(staged.UpscaledParts)
                .Where(part => part.HasStagedFile)
        )
        {
            paths.Add(part.FinalPath);
            paths.Add(part.StagedTempPath);
        }

        return paths.ToList();
    }

    private static void TryDeleteStagingTempFile(string path)
    {
        try
        {
            if (
                File.Exists(path)
                || (PathEntryExists(path) && new FileInfo(path).LinkTarget is not null)
            )
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best-effort cleanup; the recovery journal owns any surviving recorded temp.
        }
    }

    private async Task<List<OriginalChapterPart>> ValidateAndOrderOriginalPartsAsync(
        string mergedChapterPath,
        List<OriginalChapterPart> rawParts,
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
        IReadOnlyList<PageUpscaleMetadata> upscaledMergedPageMetadata = [];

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

            // Read the old merged marker once, before the parts are restored, so each restored
            // part can slice its page range out of it. Tolerant by construction: a schema-2
            // marker maps its pages onto the archive's entries, while a legacy v1, missing or
            // unreadable marker degrades every page instead of failing the revert.
            ArchiveUpscaleMetadataReadResult mergedRead =
                await UpscaleMetadataArchiveMapper.ReadAlignedAsync(
                    upscalerJsonHandlingService,
                    upscaledMergedPath,
                    cancellationToken
                );
            if (mergedRead.MarkerStatus == UpscalerMarkerReadStatus.Unreadable)
            {
                logger.LogWarning(
                    "Upscaled merged chapter archive '{Path}' carries an unreadable upscaler.json ({Error}); the restored parts' per-page metadata degrades to unknown records.",
                    upscaledMergedPath,
                    mergedRead.ErrorMessage
                );
            }

            upscaledMergedPageMetadata = mergedRead.Pages;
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
            UpscaledMergedPageMetadata = upscaledMergedPageMetadata,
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
        IReadOnlyList<StagedRestoredPart> normalParts,
        IReadOnlyList<StagedRestoredPart> upscaledParts,
        string? mergedArchiveBackupPath,
        string? upscaledMergedArchiveBackupPath
    )
    {
        var restoredParts = new List<ChapterMergeJournalConsumedFile>();
        foreach (StagedRestoredPart part in normalParts)
        {
            if (!part.HasStagedFile || part.InPlace || part.OutputPreExisted)
            {
                continue;
            }

            restoredParts.Add(
                new ChapterMergeJournalConsumedFile
                {
                    FullPath = part.FinalPath,
                    RelativePath = Path.GetRelativePath(
                        library.NotUpscaledLibraryPath,
                        part.FinalPath
                    ),
                    Role = "RestoredPart",
                    ChapterId = chapter.Id,
                    IsUpscaled = false,
                    ContentHash = part.ContentHash,
                }
            );
        }

        var restoredUpscaledParts = new List<ChapterMergeJournalConsumedFile>();
        if (upscaled.Applies && upscaled.UpscaledSeriesDirectory is not null)
        {
            foreach (StagedRestoredPart part in upscaledParts)
            {
                if (!part.HasStagedFile || part.InPlace || part.OutputPreExisted)
                {
                    continue;
                }

                restoredUpscaledParts.Add(
                    new ChapterMergeJournalConsumedFile
                    {
                        FullPath = part.FinalPath,
                        RelativePath = Path.GetRelativePath(upscaled.UpscaledRoot!, part.FinalPath),
                        Role = "RestoredUpscaledPart",
                        ChapterId = chapter.Id,
                        IsUpscaled = true,
                        ContentHash = part.ContentHash,
                    }
                );
            }
        }

        var stagingTempPaths = normalParts
            .Concat(upscaledParts)
            .Where(part => part.HasStagedFile)
            .Select(part => part.StagedTempPath)
            .Distinct(StringComparer.Ordinal)
            .ToList();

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
                StagingTempPaths = stagingTempPaths,
                UpscaledMergedArchivePath =
                    upscaled.Applies && upscaled.UpscaledMergedExists
                        ? upscaled.UpscaledMergedPath
                        : null,
                UpscaledMergedArchiveHash =
                    upscaled.Applies && upscaled.UpscaledMergedExists
                        ? upscaled.UpscaledMergedHash
                        : null,
                UpscaledMergedArchiveBackupPath = upscaledMergedArchiveBackupPath,
                RestoredInPlacePartHash = normalParts
                    .FirstOrDefault(part => part.HasStagedFile && part.InPlace)
                    ?.ContentHash,
                UpscaledRestoredInPlacePartHash = upscaledParts
                    .FirstOrDefault(part => part.HasStagedFile && part.InPlace)
                    ?.ContentHash,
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
            cancellationToken,
            taskScheduler
        );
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
            if (
                outcome.RestoredPartMetadata.TryGetValue(
                    upscaledPartPath,
                    out IReadOnlyList<PageUpscaleMetadata>? partPages
                )
                && partPages.Count > 0
            )
            {
                // Full-set marker write: the part's slice of the old merged archive's pages,
                // reindexed to the part's own 0..n-1 page order. Each slice page is aligned with
                // the restored part archive's image entry at its index (the entries the part was
                // just restored with): the output entry name becomes that final entry name, the
                // source entry name keeps the old metadata's identity — falling back to the
                // restored entry name — and the encoding snapshot rides along. A slice page
                // beyond the archive's entries keeps the sliced record as-is. The write policy
                // decides the marker shape: a complete schema-2 slice produces schema 2, while a
                // degraded legacy slice never produces a partial schema 2 — the restored part
                // (normally without a marker) gets the legacy profile-only schema-1 marker, and an
                // existing valid schema-1 marker is left untouched.
                IReadOnlyList<string> restoredEntryNames = await ReadImageEntryNamesAsync(
                    upscaledPartPath,
                    cancellationToken
                );
                var alignedPages = new List<PageUpscaleMetadata>(partPages.Count);
                for (int i = 0; i < partPages.Count; i++)
                {
                    alignedPages.Add(
                        i < restoredEntryNames.Count
                            ? UpscaleMetadataArchiveMapper.WithFinalEntryName(
                                partPages[i],
                                restoredEntryNames[i],
                                restoredEntryNames[i]
                            )
                            : partPages[i]
                    );
                }

                await upscalerJsonHandlingService.WriteUpscalerJsonToChapterAsync(
                    upscaledPartPath,
                    chapter.UpscalerProfile,
                    alignedPages,
                    cancellationToken
                );
            }
            else
            {
                // No slice available (legacy/no-marker source or a degenerate range): fall back
                // to the profile-only write, which preserves the existing marker's version and
                // content (any existing pages/modelsUsed/unknown fields survive).
                await upscalerJsonHandlingService.WriteUpscalerJsonToChapterAsync(
                    upscaledPartPath,
                    chapter.UpscalerProfile,
                    cancellationToken
                );
            }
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

    /// <summary>
    ///     The archive's image entry names in the shared natural page order (the same selection
    ///     every page mapper uses), so a marker slice can be aligned with the archive's entries by
    ///     index.
    /// </summary>
    private static async Task<IReadOnlyList<string>> ReadImageEntryNamesAsync(
        string archivePath,
        CancellationToken cancellationToken
    )
    {
        await using ZipArchive archive = await ZipFile.OpenReadAsync(
            archivePath,
            cancellationToken
        );
        return ArchivePageEnumerator
            .SelectOrderedImageEntries(archive)
            .Select(entry => entry.FullName)
            .ToList();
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

            // Align each restored chapter's per-page rows with the archive actually on disk:
            // upscaled restored parts are synced from their re-paginated archives (the merged
            // marker they were sliced from), non-upscaled restores keep no rows. Restored rows
            // are fresh, so the clear is an idempotent safety net; the sync is what fixes the
            // page indices after the renumber. Failures here never fail the committed revert —
            // the startup backfill re-syncs IsUpscaled chapters and the merged chapter's own
            // rows were removed by the save's cascade.
            if (chapterUpscaleSyncService is not null || pageMetadataService is not null)
            {
                foreach (Chapter restoredChapter in restoredChapterEntities)
                {
                    try
                    {
                        if (
                            restoredChapter.IsUpscaled
                            && chapterUpscaleSyncService is not null
                            && library.UpscaledLibraryPath is not null
                        )
                        {
                            string upscaledPartArchive = ChapterArchivePath.In(
                                restoredChapter,
                                library.UpscaledLibraryPath
                            );
                            ChapterUpscaleSyncResult syncResult =
                                await chapterUpscaleSyncService.SyncChapterAsync(
                                    restoredChapter.Id,
                                    upscaledPartArchive,
                                    cancellationToken
                                );
                            if (
                                syncResult.Outcome
                                is not (
                                    ChapterUpscaleSyncOutcome.Synced
                                    or ChapterUpscaleSyncOutcome.LegacyMarker
                                )
                            )
                            {
                                logger.LogWarning(
                                    "Restored upscaled chapter {ChapterId} did not sync from '{Path}' after the revert commit ({Outcome}).",
                                    restoredChapter.Id,
                                    upscaledPartArchive,
                                    syncResult.Outcome
                                );
                            }
                        }
                        else if (!restoredChapter.IsUpscaled && pageMetadataService is not null)
                        {
                            await pageMetadataService.ClearChapterPageMetadataAsync(
                                restoredChapter.Id,
                                cancellationToken
                            );
                        }
                    }
                    catch (Exception ex)
                    {
                        logger.LogError(
                            ex,
                            "Could not sync per-page upscale metadata for restored chapter {ChapterId} after the revert commit; the startup backfill recovers upscaled chapters and the merged chapter's rows were already removed with the commit.",
                            restoredChapter.Id
                        );
                    }
                }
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
                    cancellationToken,
                    taskScheduler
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
