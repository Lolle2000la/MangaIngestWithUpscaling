using System.IO.Compression;
using System.Runtime.ExceptionServices;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.Analysis;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.ChapterManagement;
using MangaIngestWithUpscaling.Services.Upscaling;
using MangaIngestWithUpscaling.Shared.Constants;
using MangaIngestWithUpscaling.Shared.Data.Analysis;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.ChapterRecognition;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Localization;

namespace MangaIngestWithUpscaling.Services.ChapterMerging;

[RegisterScoped]
public class ChapterMergeCoordinator(
    ApplicationDbContext dbContext,
    IChapterPartMerger chapterPartMerger,
    IChapterMergeUpscaleTaskManager upscaleTaskManager,
    ITaskQueue taskQueue,
    IMetadataHandlingService metadataHandlingService,
    IFileSystem fileSystem,
    ISplitProcessingCoordinator splitProcessingCoordinator,
    IStringLocalizer<ChapterMergeCoordinator> localizer,
    ILogger<ChapterMergeCoordinator> logger,
    UnifiedTaskScheduler taskScheduler,
    IChapterMergePostCommitRecoveryService? postCommitRecoveryService = null,
    IUpscalerJsonHandlingService? upscalerJsonHandlingService = null,
    IChapterUpscaleSyncService? chapterUpscaleSyncService = null,
    IChapterUpscaleMetadataService? pageMetadataService = null
) : IChapterMergeCoordinator
{
    private static readonly AsyncLocal<Action<ChapterMergePlan>?> BeforeJournaledWriteHookForTest =
        new();

    internal static IDisposable BeginBeforeJournaledWriteHookForTest(Action<ChapterMergePlan> hook)
    {
        ArgumentNullException.ThrowIfNull(hook);
        Action<ChapterMergePlan>? previous = BeforeJournaledWriteHookForTest.Value;
        BeforeJournaledWriteHookForTest.Value = hook;
        return new BeforeJournaledWriteHookScope(previous);
    }

    private sealed class BeforeJournaledWriteHookScope(Action<ChapterMergePlan>? previous)
        : IDisposable
    {
        public void Dispose() => BeforeJournaledWriteHookForTest.Value = previous;
    }

    public async Task ProcessExistingChapterPartsForMergingAsync(
        Manga manga,
        CancellationToken cancellationToken = default
    )
    {
        // COMPATIBILITY-ONLY (production-dead): production DI always registers
        // IChapterPartMergerGuarded (ServiceRegistration.cs), so the code after this guard is only
        // reachable by unguarded test substitutes. It must stay behind this guard.
        if (chapterPartMerger is IChapterPartMergerGuarded)
        {
            await ProcessExistingChapterPartsForMergingWithPlannerAsync(manga, cancellationToken);
            return;
        }

        try
        {
            // Load the library if not already loaded
            if (!dbContext.Entry(manga).Reference(m => m.Library).IsLoaded)
            {
                await dbContext.Entry(manga).Reference(m => m.Library).LoadAsync(cancellationToken);
            }

            Library library = manga.Library;

            // Only proceed if merging is enabled for this manga/library
            bool shouldMerge = manga.MergeChapterParts ?? library.MergeChapterParts;
            if (!shouldMerge)
            {
                return;
            }

            if (
                !await TryValidateLibraryRootsForMutationAsync(
                    library,
                    "merge existing chapter parts",
                    cancellationToken
                )
            )
            {
                return;
            }

            OriginalArchiveIndex protectedOriginals =
                await OriginalArchiveIndex.LoadForLibraryAsync(
                    dbContext,
                    library,
                    cancellationToken
                );
            if (!protectedOriginals.IsComplete)
            {
                logger.LogError(
                    "Refusing to merge existing chapter parts for series {SeriesTitle}: the original archive index is incomplete ({Reason}). No files or database rows were changed.",
                    manga.PrimaryTitle,
                    protectedOriginals.FailureReason
                );
                return;
            }

            // Extract chapter numbers from all existing chapters in this manga
            HashSet<string> allChapterNumbers = manga
                .Chapters.Select(c => ChapterNumberHelper.ExtractChapterNumber(c.FileName))
                .Where(n => n != null)
                .Cast<string>()
                .ToHashSet();

            // Get IDs of chapters that have already been merged to avoid re-processing them
            List<int> seriesChapterIds = manga.Chapters.Select(c => c.Id).ToList();
            HashSet<int> mergedChapterIds = await dbContext
                .MergedChapterInfos.Where(m => seriesChapterIds.Contains(m.ChapterId))
                .Select(m => m.ChapterId)
                .ToHashSetAsync(cancellationToken);

            // Get base chapter numbers that already have merged chapters to prevent conflicts
            HashSet<string> existingMergedBaseNumbers = await dbContext
                .MergedChapterInfos.Where(m => seriesChapterIds.Contains(m.ChapterId))
                .Select(m => m.MergedChapterNumber)
                .ToHashSetAsync(cancellationToken);

            // Get the actual merged parts for each base number to validate consecutive sequences
            List<MergedChapterInfo> mergedChapterInfos = await dbContext
                .MergedChapterInfos.Where(m => seriesChapterIds.Contains(m.ChapterId))
                .ToListAsync(cancellationToken);

            // Use GroupBy to handle possible duplicate MergedChapterNumber values gracefully
            Dictionary<string, List<string>> existingMergedParts = mergedChapterInfos
                .GroupBy(info => info.MergedChapterNumber)
                .ToDictionary(
                    g => g.Key,
                    g =>
                        g.SelectMany(info => info.OriginalParts.Select(p => p.ChapterNumber))
                            .Distinct()
                            .ToList()
                );

            // Process existing chapters to identify and merge eligible chapter parts
            MergePublishGuard mergePublishGuard = CreateMergePublishGuard(
                library,
                library.NotUpscaledLibraryPath,
                protectedOriginals
            );
            ChapterMergeResult mergeResult = chapterPartMerger
                is IChapterPartMergerGuarded guardedMerger
                ? await guardedMerger.ProcessExistingChapterPartsAsync(
                    manga.Chapters.ToList(),
                    library.NotUpscaledLibraryPath,
                    manga.PrimaryTitle!,
                    allChapterNumbers,
                    mergedChapterIds,
                    existingMergedBaseNumbers,
                    existingMergedParts,
                    cancellationToken,
                    mergePublishGuard
                )
                : await chapterPartMerger.ProcessExistingChapterPartsAsync(
                    manga.Chapters.ToList(),
                    library.NotUpscaledLibraryPath,
                    manga.PrimaryTitle!,
                    allChapterNumbers,
                    mergedChapterIds,
                    existingMergedBaseNumbers,
                    existingMergedParts,
                    cancellationToken
                );

            if (!mergeResult.MergeInformation.Any())
            {
                return;
            }

            // Separate merge groups into new merges and additions to existing merged chapters
            List<MergeInfo> newMergeInfos = mergeResult
                .MergeInformation.Where(mergeInfo =>
                    !existingMergedBaseNumbers.Contains(mergeInfo.BaseChapterNumber)
                )
                .ToList();

            List<MergeInfo> existingMergeAdditions = mergeResult
                .MergeInformation.Where(mergeInfo =>
                    existingMergedBaseNumbers.Contains(mergeInfo.BaseChapterNumber)
                )
                .ToList();

            if (!newMergeInfos.Any() && !existingMergeAdditions.Any())
            {
                return;
            }

            logger.LogDebug(
                "Found {NewMergeCount} new merge groups and {ExistingAdditionCount} groups to add to existing merged chapters for series {SeriesTitle}",
                newMergeInfos.Count,
                existingMergeAdditions.Count,
                manga.PrimaryTitle
            );

            // Calculate series library path for upscaled chapter handling
            string seriesLibraryPath = ChapterArchivePath.SeriesDirectory(
                library.NotUpscaledLibraryPath,
                manga.PrimaryTitle!
            );

            var pendingOriginalPartDeletions = new List<PendingOriginalPartDeletion>();
            var pendingUpscaledPartDeletions = new List<string>();

            // Process new merge groups first
            foreach (MergeInfo mergeInfo in newMergeInfos)
            {
                // Find the database chapters to update based on the original parts filenames
                List<Chapter> dbChaptersToUpdate = manga
                    .Chapters.Where(c => mergeInfo.OriginalParts.Any(p => p.FileName == c.FileName))
                    .ToList();

                if (dbChaptersToUpdate.Count == mergeInfo.OriginalParts.Count)
                {
                    await ProcessSingleMergeGroupAsync(
                        mergeInfo,
                        dbChaptersToUpdate,
                        library,
                        seriesLibraryPath,
                        protectedOriginals,
                        pendingOriginalPartDeletions,
                        pendingUpscaledPartDeletions,
                        cancellationToken
                    );

                    logger.LogInformation(
                        "Successfully merged {PartCount} existing chapter parts into {MergedFileName} for series {SeriesTitle}",
                        mergeInfo.OriginalParts.Count,
                        mergeInfo.MergedChapter.FileName,
                        manga.PrimaryTitle
                    );
                }
                else
                {
                    // The merger no longer deletes the part files, so leave them intact here: no DB
                    // rows were dropped in this branch, and removing the files would orphan the rows
                    // that still point at them. The mismatch is logged for investigation.
                    logger.LogWarning(
                        "Mismatch between expected chapters ({Expected}) and found chapters ({Found}) for merge {MergedFileName}",
                        mergeInfo.OriginalParts.Count,
                        dbChaptersToUpdate.Count,
                        mergeInfo.MergedChapter.FileName
                    );
                }
            }

            // Process additions to existing merged chapters
            foreach (MergeInfo mergeInfo in existingMergeAdditions)
            {
                await ProcessAdditionToExistingMergedChapterAsync(
                    mergeInfo,
                    manga,
                    library,
                    seriesLibraryPath,
                    protectedOriginals,
                    pendingOriginalPartDeletions,
                    pendingUpscaledPartDeletions,
                    cancellationToken
                );
            }

            await LibraryGraphMutationVersioning.SaveGraphChangesAsync(
                dbContext,
                ChapterMergeLibraryMutation.Roots(library),
                ct => ChapterRowWriteGuard.GuardedSaveChangesAsync(dbContext, ct),
                cancellationToken
            );

            // Ownership changed: reload the original index from the database before validating and
            // deleting any consumed input files. If the reload fails, preserve every file.
            OriginalArchiveIndex? reloadedOriginals = await ReloadProtectedOriginalsAsync(
                library,
                "merge existing chapter parts",
                cancellationToken
            );
            if (reloadedOriginals is null)
            {
                return;
            }

            // Only after the database changes persisted may the consumed input parts be deleted.
            await DeletePendingOriginalPartFilesAsync(
                pendingOriginalPartDeletions,
                library,
                reloadedOriginals,
                cancellationToken
            );
            await DeletePendingUpscaledPartFilesAsync(
                pendingUpscaledPartDeletions,
                library,
                reloadedOriginals,
                cancellationToken
            );
        }
        catch (Exception ex)
        {
            // A chapter-row guard conflict surfaces here before SaveChanges runs, so no database
            // change was committed and the post-save file deletion below never executed: the
            // input parts stay intact. The tracker is deliberately not cleared, because this
            // legacy path shares the caller's context and may also hold unrelated caller edits;
            // callers that need to retry must use a fresh context or clear their own changes.
            logger.LogError(
                ex,
                "Error during chapter part merging for series {SeriesTitle}",
                manga.PrimaryTitle
            );
        }
    }

    public async Task UpdateDatabaseForMergeAsync(
        MergeInfo mergeInfo,
        List<Chapter> originalChapters,
        CancellationToken cancellationToken = default
    )
    {
        // Keep the planner-selected target row (falling back to the first chapter for legacy
        // callers) and update it to represent the merged chapter.
        Chapter primaryChapter = mergeInfo.TargetChapterId is int targetChapterId
            ? originalChapters.FirstOrDefault(chapter => chapter.Id == targetChapterId)
                ?? originalChapters.First()
            : originalChapters.First();
        primaryChapter.FileName = mergeInfo.MergedChapter.FileName;

        // Load library reference if not already loaded
        if (!dbContext.Entry(primaryChapter).Reference(c => c.Manga).IsLoaded)
        {
            await dbContext
                .Entry(primaryChapter)
                .Reference(c => c.Manga)
                .LoadAsync(cancellationToken);
        }

        if (!dbContext.Entry(primaryChapter.Manga).Reference(m => m.Library).IsLoaded)
        {
            await dbContext
                .Entry(primaryChapter.Manga)
                .Reference(m => m.Library)
                .LoadAsync(cancellationToken);
        }

        Library library = primaryChapter.Manga.Library;
        // The merge wrote its output at the target path the plan chose: keep that stored spelling
        // when supplied, otherwise record the file name under the canonical series directory.
        primaryChapter.RelativePath = !string.IsNullOrWhiteSpace(
            mergeInfo.MergedChapter.RelativePath
        )
            ? mergeInfo.MergedChapter.RelativePath
            : ChapterArchivePath.RelativeKeepingFileName(
                primaryChapter.Manga.PrimaryTitle!,
                mergeInfo.MergedChapter.FileName
            );

        // Create merge tracking record
        var mergedChapterInfo = new MergedChapterInfo
        {
            ChapterId = primaryChapter.Id,
            OriginalParts = mergeInfo.OriginalParts.ToList(),
            MergedChapterNumber = mergeInfo.BaseChapterNumber,
            CreatedAt = DateTime.UtcNow,
        };

        dbContext.MergedChapterInfos.Add(mergedChapterInfo);

        // Remove every other original chapter record (not just those after the first).
        List<Chapter> chaptersToRemove = originalChapters
            .Where(chapter => !ReferenceEquals(chapter, primaryChapter))
            .ToList();
        dbContext.Chapters.RemoveRange(chaptersToRemove);
    }

    public async Task MergeChaptersAsync(
        List<Chapter> chapters,
        Library library,
        CancellationToken cancellationToken = default
    )
    {
        // COMPATIBILITY-ONLY (production-dead): production DI always registers
        // IChapterPartMergerGuarded (ServiceRegistration.cs), so the code after this guard is only
        // reachable by unguarded test substitutes. It must stay behind this guard.
        if (chapterPartMerger is IChapterPartMergerGuarded)
        {
            await MergeExplicitChaptersWithPlannerAsync(chapters, library, cancellationToken);
            return;
        }

        // Load necessary references
        await LoadChapterReferencesAsync(chapters, cancellationToken);

        Manga manga = chapters.First().Manga;
        string seriesLibraryPath = BuildSeriesLibraryPath(library, manga.PrimaryTitle!);

        if (
            !await TryValidateLibraryRootsForMutationAsync(
                library,
                "merge chapter parts",
                cancellationToken
            )
        )
        {
            return;
        }

        OriginalArchiveIndex protectedOriginals = await OriginalArchiveIndex.LoadForLibraryAsync(
            dbContext,
            library,
            cancellationToken
        );
        if (!protectedOriginals.IsComplete)
        {
            logger.LogError(
                "Refusing to merge chapter parts for series {SeriesTitle}: the original archive index is incomplete ({Reason}). No files or database rows were changed.",
                manga.PrimaryTitle,
                protectedOriginals.FailureReason
            );
            return;
        }

        // Get all chapter numbers for processing
        HashSet<string> allChapterNumbers = manga
            .Chapters.Select(c => ChapterNumberHelper.ExtractChapterNumber(c.FileName))
            .Where(n => n != null)
            .Cast<string>()
            .ToHashSet();

        // Perform the merge using ChapterPartMerger
        MergePublishGuard mergePublishGuard = CreateMergePublishGuard(
            library,
            library.NotUpscaledLibraryPath,
            protectedOriginals
        );
        ChapterMergeResult mergeResult = chapterPartMerger
            is IChapterPartMergerGuarded guardedMerger
            ? await guardedMerger.ProcessExistingChapterPartsAsync(
                chapters,
                library.NotUpscaledLibraryPath,
                manga.PrimaryTitle!,
                allChapterNumbers,
                new HashSet<int>(), // No excluded chapters for explicit merges
                new HashSet<string>(), // No existing merged chapters for explicit merges
                new Dictionary<string, List<string>>(), // No existing merged parts for explicit merges
                cancellationToken,
                mergePublishGuard
            )
            : await chapterPartMerger.ProcessExistingChapterPartsAsync(
                chapters,
                library.NotUpscaledLibraryPath,
                manga.PrimaryTitle!,
                allChapterNumbers,
                new HashSet<int>(), // No excluded chapters for explicit merges
                new HashSet<string>(), // No existing merged chapters for explicit merges
                new Dictionary<string, List<string>>(), // No existing merged parts for explicit merges
                cancellationToken
            );

        if (mergeResult.MergeInformation.Any())
        {
            MergeInfo mergeInfo = mergeResult.MergeInformation.First();

            // Check upscale compatibility
            UpscaleCompatibilityResult compatibility =
                await upscaleTaskManager.CheckUpscaleCompatibilityForMergeAsync(
                    chapters,
                    cancellationToken
                );

            if (!compatibility.CanMerge)
            {
                throw new InvalidOperationException(
                    localizer["Error_CannotMergeChapters", compatibility.Reason ?? "Unknown reason"]
                );
            }

            // Snapshot the parts' stored paths and owner identities before the merge rewrites the
            // primary row (FileName/RelativePath are mutated by UpdateDatabaseForMergeAsync).
            Dictionary<string, string> partRelativePaths = CapturePartRelativePaths(chapters);
            IReadOnlyDictionary<string, int> ownerChapterIds = BuildOwnerChapterIds(chapters);

            if (
                !ValidateOriginalPartsAgainstIndex(
                    chapters,
                    partRelativePaths,
                    library,
                    protectedOriginals,
                    "merge chapter parts"
                )
            )
            {
                return;
            }

            var pendingUpscaledPartDeletions = new List<string>();

            // Handle merging of upscaled versions if they exist
            UpscaledMergeResult upscaledMergeResult = await HandleUpscaledChapterMergingAsync(
                chapters,
                mergeInfo,
                library,
                seriesLibraryPath,
                partRelativePaths,
                pendingUpscaledPartDeletions,
                protectedOriginals,
                cancellationToken
            );

            // Update database records to reflect the merge
            await UpdateDatabaseForMergeAsync(mergeInfo, chapters, cancellationToken);

            // Handle upscale task management with information about partial merging. Run it before
            // the part files are deleted so a cancelled apply cannot recreate them; the deletes only
            // run after the database changes are persisted (a failed save preserves every input).
            await upscaleTaskManager.HandleUpscaleTaskManagementAsync(
                chapters,
                mergeInfo,
                library,
                upscaledMergeResult,
                cancellationToken
            );

            await LibraryGraphMutationVersioning.SaveGraphChangesAsync(
                dbContext,
                ChapterMergeLibraryMutation.Roots(library),
                ct => ChapterRowWriteGuard.GuardedSaveChangesAsync(dbContext, ct),
                cancellationToken
            );

            // Ownership changed: reload the original index from the database before validating and
            // deleting any consumed input files (the new merged row is now an original to protect).
            OriginalArchiveIndex? reloadedOriginals = await ReloadProtectedOriginalsAsync(
                library,
                "merge chapter parts",
                cancellationToken
            );
            if (reloadedOriginals is null)
            {
                return;
            }

            var pendingOriginalPartDeletions = new List<PendingOriginalPartDeletion>
            {
                new(mergeInfo, partRelativePaths, ownerChapterIds),
            };
            await DeletePendingOriginalPartFilesAsync(
                pendingOriginalPartDeletions,
                library,
                reloadedOriginals,
                cancellationToken
            );
            await DeletePendingUpscaledPartFilesAsync(
                pendingUpscaledPartDeletions,
                library,
                reloadedOriginals,
                cancellationToken
            );

            logger.LogInformation(
                "Successfully merged {PartCount} chapter parts into {MergedFileName}",
                chapters.Count,
                mergeInfo.MergedChapter.FileName
            );
        }
    }

    public async Task<List<MergeInfo>> MergeSelectedChaptersAsync(
        List<Chapter> selectedChapters,
        bool includeLatestChapters = false,
        CancellationToken cancellationToken = default
    )
    {
        if (!selectedChapters.Any())
        {
            return new List<MergeInfo>();
        }

        // COMPATIBILITY-ONLY (production-dead): production DI always registers
        // IChapterPartMergerGuarded (ServiceRegistration.cs), so the code after this guard is only
        // reachable by unguarded test substitutes. It must stay behind this guard.
        if (chapterPartMerger is IChapterPartMergerGuarded)
        {
            return await MergeSelectedChaptersWithPlannerAsync(
                selectedChapters,
                includeLatestChapters,
                cancellationToken
            );
        }

        // Load necessary references
        await LoadChapterReferencesAsync(selectedChapters, cancellationToken);

        Manga manga = selectedChapters.First().Manga;
        Library library = manga.Library;

        if (
            !await TryValidateLibraryRootsForMutationAsync(
                library,
                "merge selected chapters",
                cancellationToken
            )
        )
        {
            return new List<MergeInfo>();
        }

        OriginalArchiveIndex protectedOriginals = await OriginalArchiveIndex.LoadForLibraryAsync(
            dbContext,
            library,
            cancellationToken
        );
        if (!protectedOriginals.IsComplete)
        {
            logger.LogError(
                "Refusing to merge selected chapters for series {SeriesTitle}: the original archive index is incomplete ({Reason}). No files or database rows were changed.",
                manga.PrimaryTitle,
                protectedOriginals.FailureReason
            );
            return new List<MergeInfo>();
        }

        var pendingOriginalPartDeletions = new List<PendingOriginalPartDeletion>();
        var pendingUpscaledPartDeletions = new List<string>();

        // Get all existing chapter numbers for latest chapter detection
        HashSet<string> allChapterNumbers = manga
            .Chapters.Select(c => ChapterNumberHelper.ExtractChapterNumber(c.FileName))
            .Where(n => n != null)
            .Cast<string>()
            .ToHashSet();

        // Convert selected chapters to FoundChapter format for processing
        List<FoundChapter> foundChapters = await ConvertChaptersToFoundChapters(selectedChapters);

        // Group chapters for merging, respecting latest chapter inclusion setting
        Dictionary<string, List<FoundChapter>> mergeGroups =
            chapterPartMerger.GroupChapterPartsForMerging(
                foundChapters,
                CreateLatestChapterChecker(allChapterNumbers, includeLatestChapters)
            );

        if (!mergeGroups.Any())
        {
            return new List<MergeInfo>();
        }

        var completedMerges = new List<MergeInfo>();
        string seriesLibraryPath = BuildSeriesLibraryPath(library, manga.PrimaryTitle!);

        // Process each merge group
        foreach (var (baseNumber, chapterParts) in mergeGroups)
        {
            try
            {
                // Get the original chapters for this group
                List<Chapter> originalChapters = selectedChapters
                    .Where(c => chapterParts.Any(fc => fc.FileName == c.FileName))
                    .ToList();

                // Get the original chapter title from the first part to preserve format
                FoundChapter firstPart = chapterParts.First();
                string? originalChapterTitle = firstPart.Metadata?.ChapterTitle;
                string? mergedChapterTitle = GenerateMergedChapterTitle(
                    originalChapterTitle,
                    baseNumber
                );

                // Create target metadata for merged chapter
                var targetMetadata = new ExtractedMetadata(
                    manga.PrimaryTitle!,
                    mergedChapterTitle,
                    baseNumber
                );

                // Perform the merge
                MergePublishGuard mergePublishGuard = CreateMergePublishGuard(
                    library,
                    library.NotUpscaledLibraryPath,
                    protectedOriginals
                );
                var (mergedChapter, originalParts) = chapterPartMerger
                    is IChapterPartMergerGuarded guardedMerger
                    ? await guardedMerger.MergeChapterPartsAsync(
                        chapterParts,
                        seriesLibraryPath,
                        seriesLibraryPath,
                        baseNumber,
                        targetMetadata,
                        null,
                        cancellationToken,
                        mergePublishGuard
                    )
                    : await chapterPartMerger.MergeChapterPartsAsync(
                        chapterParts,
                        seriesLibraryPath,
                        seriesLibraryPath,
                        baseNumber,
                        targetMetadata,
                        null,
                        cancellationToken
                    );

                // Create MergeInfo with corrected relative path
                var correctedMergedChapter = new FoundChapter(
                    mergedChapter.FileName,
                    ChapterArchivePath.RelativeKeepingFileName(
                        manga.PrimaryTitle!,
                        mergedChapter.FileName
                    ),
                    mergedChapter.StorageType,
                    mergedChapter.Metadata
                );

                var mergeInfo = new MergeInfo(correctedMergedChapter, originalParts, baseNumber);

                // Check upscale compatibility
                UpscaleCompatibilityResult compatibility =
                    await upscaleTaskManager.CheckUpscaleCompatibilityForMergeAsync(
                        originalChapters,
                        cancellationToken
                    );

                if (!compatibility.CanMerge)
                {
                    logger.LogWarning(
                        "Upscale compatibility check failed for merge group {BaseNumber}: {Reason}",
                        baseNumber,
                        compatibility.Reason
                    );
                    continue;
                }

                // Update database for the merge
                Dictionary<string, string> partRelativePaths = CapturePartRelativePaths(
                    originalChapters
                );
                IReadOnlyDictionary<string, int> groupOwnerChapterIds = BuildOwnerChapterIds(
                    originalChapters
                );
                if (
                    !ValidateOriginalPartsAgainstIndex(
                        originalChapters,
                        partRelativePaths,
                        library,
                        protectedOriginals,
                        "merge selected chapters"
                    )
                )
                {
                    continue;
                }

                await UpdateDatabaseForMergeAsync(mergeInfo, originalChapters, cancellationToken);

                // The original part files are only deleted after the database changes persist;
                // until then a failure preserves every input for recovery.
                var groupUpscaledPartDeletions = new List<string>();
                UpscaledMergeResult upscaledMergeResult = await HandleUpscaledChapterMergingAsync(
                    originalChapters,
                    mergeInfo,
                    library,
                    seriesLibraryPath,
                    partRelativePaths,
                    groupUpscaledPartDeletions,
                    protectedOriginals,
                    cancellationToken
                );

                // Handle upscale task management with information about partial merging. This
                // cancels any in-flight apply for a part, so it must run before the part files are
                // deleted: a cancelled apply observes its token before swapping its replacement in
                // (see SplitApplicationService), and deleting first would let a still-running apply
                // recreate the file the merge just removed.
                await upscaleTaskManager.HandleUpscaleTaskManagementAsync(
                    originalChapters,
                    mergeInfo,
                    library,
                    upscaledMergeResult,
                    cancellationToken
                );

                pendingOriginalPartDeletions.Add(
                    new PendingOriginalPartDeletion(
                        mergeInfo,
                        partRelativePaths,
                        groupOwnerChapterIds
                    )
                );
                pendingUpscaledPartDeletions.AddRange(groupUpscaledPartDeletions);

                completedMerges.Add(mergeInfo);

                logger.LogInformation(
                    "Successfully completed manual merge for base number {BaseNumber} with {PartCount} parts",
                    baseNumber,
                    chapterParts.Count
                );
            }
            catch (Exception ex)
            {
                logger.LogError(
                    ex,
                    "Failed to merge chapter parts for base number {BaseNumber}",
                    baseNumber
                );
                // Continue with other merge groups
            }
        }

        // Save all database changes
        await LibraryGraphMutationVersioning.SaveGraphChangesAsync(
            dbContext,
            ChapterMergeLibraryMutation.Roots(library),
            ct => ChapterRowWriteGuard.GuardedSaveChangesAsync(dbContext, ct),
            cancellationToken
        );

        // Ownership changed: reload the original index from the database before validating and
        // deleting any consumed input files.
        OriginalArchiveIndex? reloadedOriginals = await ReloadProtectedOriginalsAsync(
            library,
            "merge selected chapters",
            cancellationToken
        );
        if (reloadedOriginals is null)
        {
            return completedMerges;
        }

        await DeletePendingOriginalPartFilesAsync(
            pendingOriginalPartDeletions,
            library,
            reloadedOriginals,
            cancellationToken
        );
        await DeletePendingUpscaledPartFilesAsync(
            pendingUpscaledPartDeletions,
            library,
            reloadedOriginals,
            cancellationToken
        );

        return completedMerges;
    }

    public async Task<Dictionary<string, List<Chapter>>> GetValidMergeGroupsAsync(
        List<Chapter> selectedChapters,
        bool includeLatestChapters = false,
        CancellationToken cancellationToken = default
    )
    {
        if (!selectedChapters.Any())
        {
            return new Dictionary<string, List<Chapter>>();
        }

        // COMPATIBILITY-ONLY (production-dead): production DI always registers
        // IChapterPartMergerGuarded (ServiceRegistration.cs), so the code after this guard is only
        // reachable by unguarded test substitutes. It must stay behind this guard.
        if (chapterPartMerger is IChapterPartMergerGuarded)
        {
            MergeActionInfo actions = await ComputePlannerMergeActionsAsync(
                selectedChapters,
                includeLatestChapters,
                cancellationToken
            );
            return actions.NewMergeGroups.ToDictionary(
                pair => pair.Key,
                pair => pair.Value,
                StringComparer.Ordinal
            );
        }

        // Load necessary references
        await LoadChapterReferencesAsync(selectedChapters, cancellationToken);

        Manga manga = selectedChapters.First().Manga;

        // Get all existing chapter numbers for latest chapter detection
        HashSet<string> allChapterNumbers = manga
            .Chapters.Select(c => ChapterNumberHelper.ExtractChapterNumber(c.FileName))
            .Where(n => n != null)
            .Cast<string>()
            .ToHashSet();

        // Convert selected chapters to FoundChapter format for validation
        List<FoundChapter> foundChapters = await ConvertChaptersToFoundChapters(selectedChapters);

        // Group chapters for merging
        Dictionary<string, List<FoundChapter>> foundChapterGroups =
            chapterPartMerger.GroupChapterPartsForMerging(
                foundChapters,
                CreateLatestChapterChecker(allChapterNumbers, includeLatestChapters)
            );

        // Convert back to Chapter groups
        var result = new Dictionary<string, List<Chapter>>();
        foreach (var (baseNumber, foundChapterList) in foundChapterGroups)
        {
            var chapterList = foundChapterList
                .Select(fc => selectedChapters.First(c => c.FileName == fc.FileName))
                .ToList();
            result[baseNumber] = chapterList;
        }

        return result;
    }

    public async Task<bool> CanChapterBeAddedToExistingMergedAsync(
        Chapter chapter,
        CancellationToken cancellationToken = default
    )
    {
        // COMPATIBILITY-ONLY (production-dead): production DI always registers
        // IChapterPartMergerGuarded (ServiceRegistration.cs), so the code after this guard is only
        // reachable by unguarded test substitutes. It must stay behind this guard.
        if (chapterPartMerger is IChapterPartMergerGuarded)
        {
            MergeActionInfo actions = await ComputePlannerMergeActionsAsync(
                [chapter],
                includeLatestChapters: true,
                cancellationToken
            );
            return actions.AdditionsToExistingMerged.Values.Any(list =>
                list.Any(c => c.Id == chapter.Id || c.FileName == chapter.FileName)
            );
        }

        // Load necessary references
        await LoadChapterReferencesAsync([chapter], cancellationToken);

        Manga manga = chapter.Manga;

        // Extract chapter number
        string? chapterNumber = ChapterNumberHelper.ExtractChapterNumber(chapter.FileName);
        if (chapterNumber == null)
        {
            return false;
        }

        // Get the base chapter number
        if (!ChapterNumberHelper.TryParseChapterNumber(chapterNumber, out decimal fullNumber))
        {
            return false;
        }

        string baseNumber = ChapterNumberHelper.FormatChapterNumber(Math.Floor(fullNumber));

        // Check if there's an existing merged chapter with this base number
        List<int> seriesChapterIds = manga.Chapters.Select(c => c.Id).ToList();
        bool hasExistingMergedChapter = await dbContext
            .MergedChapterInfos.Where(m =>
                seriesChapterIds.Contains(m.ChapterId) && m.MergedChapterNumber == baseNumber
            )
            .AnyAsync(cancellationToken);

        if (!hasExistingMergedChapter)
        {
            return false;
        }

        // Check if this is a proper chapter part (has decimal part)
        decimal decimalPart = fullNumber - Math.Floor(fullNumber);
        return decimalPart > 0 && decimalPart < 1;
    }

    public async Task<MergeActionInfo> GetPossibleMergeActionsAsync(
        List<Chapter> chapters,
        bool includeLatestChapters = false,
        CancellationToken cancellationToken = default
    )
    {
        if (!chapters.Any())
        {
            return new MergeActionInfo();
        }

        // COMPATIBILITY-ONLY (production-dead): production DI always registers
        // IChapterPartMergerGuarded (ServiceRegistration.cs), so the code after this guard is only
        // reachable by unguarded test substitutes. It must stay behind this guard.
        if (chapterPartMerger is IChapterPartMergerGuarded)
        {
            return await ComputePlannerMergeActionsAsync(
                chapters,
                includeLatestChapters,
                cancellationToken
            );
        }

        var result = new MergeActionInfo();

        if (!chapters.Any())
        {
            logger.LogDebug(
                "GetPossibleMergeActionsAsync: No chapters provided, returning empty result"
            );
            return result;
        }

        logger.LogDebug(
            "GetPossibleMergeActionsAsync: Analyzing {ChapterCount} chapters, includeLatestChapters={IncludeLatest}",
            chapters.Count,
            includeLatestChapters
        );

        // Load necessary references
        await LoadChapterReferencesAsync(chapters, cancellationToken);

        Manga manga = chapters.First().Manga;

        // Get all existing chapter numbers for latest chapter detection
        HashSet<string> allChapterNumbers = manga
            .Chapters.Select(c => ChapterNumberHelper.ExtractChapterNumber(c.FileName))
            .Where(n => n != null)
            .Cast<string>()
            .ToHashSet();

        logger.LogDebug(
            "GetPossibleMergeActionsAsync: Found {AllChapterCount} total chapters in manga: [{ChapterNumbers}]",
            allChapterNumbers.Count,
            string.Join(", ", allChapterNumbers)
        );

        // Get existing merged base numbers
        List<int> seriesChapterIds = manga.Chapters.Select(c => c.Id).ToList();
        HashSet<string> existingMergedBaseNumbers = await dbContext
            .MergedChapterInfos.Where(m => seriesChapterIds.Contains(m.ChapterId))
            .Select(m => m.MergedChapterNumber)
            .ToHashSetAsync(cancellationToken);

        logger.LogDebug(
            "GetPossibleMergeActionsAsync: Found {MergedCount} existing merged base numbers: [{MergedNumbers}]",
            existingMergedBaseNumbers.Count,
            string.Join(", ", existingMergedBaseNumbers)
        );

        // Get the actual merged parts for each base number to validate consecutive sequences
        List<MergedChapterInfo> mergedChapterInfos = await dbContext
            .MergedChapterInfos.Where(m => seriesChapterIds.Contains(m.ChapterId))
            .ToListAsync(cancellationToken);

        Dictionary<string, List<string>> existingMergedParts = mergedChapterInfos
            .GroupBy(info => info.MergedChapterNumber)
            .ToDictionary(
                g => g.Key,
                g =>
                    g.SelectMany(info => info.OriginalParts.Select(p => p.ChapterNumber))
                        .Distinct()
                        .ToList()
            );

        logger.LogDebug(
            "GetPossibleMergeActionsAsync: Found {MergedPartsCount} existing merged parts mappings",
            existingMergedParts.Count
        );

        // Convert chapters to FoundChapter format for processing
        List<FoundChapter> foundChapters = await ConvertChaptersToFoundChapters(chapters);

        logger.LogDebug(
            "GetPossibleMergeActionsAsync: Converted to {FoundChapterCount} FoundChapters: [{FoundChapterNames}]",
            foundChapters.Count,
            string.Join(", ", foundChapters.Select(fc => fc.FileName))
        );

        var latestChapterChecker = CreateLatestChapterChecker(
            allChapterNumbers,
            includeLatestChapters
        );

        // Get new merge groups (chapters that can form new merged chapters)
        Dictionary<string, List<FoundChapter>> newMergeGroups =
            chapterPartMerger.GroupChapterPartsForMerging(foundChapters, latestChapterChecker);

        logger.LogDebug(
            "GetPossibleMergeActionsAsync: GroupChapterPartsForMerging returned {NewMergeGroupCount} groups: [{NewMergeGroups}]",
            newMergeGroups.Count,
            string.Join(", ", newMergeGroups.Keys)
        );

        // Filter out groups that would conflict with existing merged chapters
        Dictionary<string, List<FoundChapter>> validNewMergeGroups = newMergeGroups
            .Where(kvp => !existingMergedBaseNumbers.Contains(kvp.Key))
            .ToDictionary(kvp => kvp.Key, kvp => kvp.Value);

        logger.LogDebug(
            "GetPossibleMergeActionsAsync: After filtering conflicts, {ValidNewMergeGroupCount} valid new merge groups: [{ValidNewMergeGroups}]",
            validNewMergeGroups.Count,
            string.Join(", ", validNewMergeGroups.Keys)
        );

        // Convert back to Chapter groups for new merges
        foreach ((string baseNumber, List<FoundChapter> foundChapterList) in validNewMergeGroups)
        {
            List<Chapter> chapterList = foundChapterList
                .Select(fc => chapters.First(c => c.FileName == fc.FileName))
                .ToList();
            result.NewMergeGroups[baseNumber] = chapterList;
        }

        // Get chapters that can be added to existing merged chapters
        Dictionary<string, List<FoundChapter>> additionsToExisting =
            chapterPartMerger.GroupChaptersForAdditionToExistingMerged(
                foundChapters,
                existingMergedBaseNumbers,
                existingMergedParts,
                latestChapterChecker
            );

        logger.LogDebug(
            "GetPossibleMergeActionsAsync: GroupChaptersForAdditionToExistingMerged returned {AdditionCount} groups: [{AdditionGroups}]",
            additionsToExisting.Count,
            string.Join(", ", additionsToExisting.Keys)
        );

        // Convert back to Chapter groups for additions
        foreach ((string baseNumber, List<FoundChapter> foundChapterList) in additionsToExisting)
        {
            List<Chapter> chapterList = foundChapterList
                .Select(fc => chapters.First(c => c.FileName == fc.FileName))
                .ToList();
            result.AdditionsToExistingMerged[baseNumber] = chapterList;
        }

        logger.LogDebug(
            "GetPossibleMergeActionsAsync: Final result - NewMergeGroups: {NewCount}, AdditionsToExistingMerged: {AdditionCount}, HasAnyMergePossibilities: {HasAny}",
            result.NewMergeGroups.Count,
            result.AdditionsToExistingMerged.Count,
            result.HasAnyMergePossibilities
        );

        return result;
    }

    public async Task<bool> IsChapterPartAlreadyMergedAsync(
        string chapterFileName,
        Manga manga,
        CancellationToken cancellationToken = default
    )
    {
        if (dbContext is null)
        {
            return false;
        }

        string? chapterNumber = ChapterNumberHelper.ExtractChapterNumber(chapterFileName);
        Chapter? matchingRow = manga.Chapters.FirstOrDefault(chapter =>
            string.Equals(chapter.FileName, chapterFileName, StringComparison.Ordinal)
        );
        if (matchingRow is null && dbContext is not null && manga.Id != 0)
        {
            matchingRow = await dbContext
                .Chapters.AsNoTracking()
                .FirstOrDefaultAsync(
                    chapter => chapter.MangaId == manga.Id && chapter.FileName == chapterFileName,
                    cancellationToken
                );
        }

        List<int> seriesChapterIds = manga.Chapters.Select(c => c.Id).ToList();
        if (manga.Id != 0 && dbContext is not null)
        {
            seriesChapterIds = await dbContext
                .Chapters.AsNoTracking()
                .Where(c => c.MangaId == manga.Id)
                .Select(c => c.Id)
                .ToListAsync(cancellationToken);
        }

        if (seriesChapterIds.Count == 0)
        {
            return false;
        }

        List<MergedChapterInfo> mergedChapterInfos = await dbContext!
            .MergedChapterInfos.AsNoTracking()
            .Where(m => seriesChapterIds.Contains(m.ChapterId))
            .ToListAsync(cancellationToken);

        foreach (MergedChapterInfo mergedInfo in mergedChapterInfos)
        {
            foreach (OriginalChapterPart part in mergedInfo.OriginalParts)
            {
                if (
                    matchingRow is not null
                    && (
                        part.OriginalChapterId == matchingRow.Id
                        || (
                            !string.IsNullOrWhiteSpace(part.OriginalRelativePath)
                            && !string.IsNullOrWhiteSpace(matchingRow.RelativePath)
                            && string.Equals(
                                part.OriginalRelativePath.Replace('\\', '/').TrimStart('/'),
                                matchingRow.RelativePath.Replace('\\', '/').TrimStart('/'),
                                StringComparison.OrdinalIgnoreCase
                            )
                        )
                    )
                )
                {
                    return true;
                }

                if (
                    string.Equals(part.FileName, chapterFileName, StringComparison.Ordinal)
                    || (
                        !string.IsNullOrWhiteSpace(chapterNumber)
                        && ChapterNumberHelper.TryParseChapterNumber(
                            part.ChapterNumber,
                            out decimal partNumber
                        )
                        && ChapterNumberHelper.TryParseChapterNumber(
                            chapterNumber,
                            out decimal candidateNumber
                        )
                        && Math.Abs(partNumber - candidateNumber)
                            < ChapterNumberHelper.DecimalComparisonTolerance
                    )
                )
                {
                    return true;
                }
            }
        }

        return false;
    }

    private string? GenerateMergedChapterTitle(string? originalTitle, string baseChapterNumber)
    {
        if (string.IsNullOrEmpty(originalTitle))
        {
            return null;
        }

        // Replace the chapter number in the title with the base number
        return ChapterNumberHelper
            .ChapterNumberRegex()
            .Replace(originalTitle, match =>
                match.Value.Replace(
                    match.Groups["num"].Value
                        + (
                            string.IsNullOrEmpty(match.Groups["subnum"].Value)
                                ? ""
                                : "." + match.Groups["subnum"].Value
                        ),
                    baseChapterNumber
                )
            );
    }

    private async Task<ExtractedMetadata> GetChapterMetadata(Chapter chapter)
    {
        try
        {
            // Construct the full path to the chapter file
            string fullPath = chapter.NotUpscaledFullPath;

            if (!File.Exists(fullPath))
            {
                // Fallback to filename-based metadata if file doesn't exist
                return new ExtractedMetadata(
                    chapter.Manga.PrimaryTitle!,
                    Path.GetFileNameWithoutExtension(chapter.FileName),
                    ChapterNumberHelper.ExtractChapterNumber(chapter.FileName) ?? "0"
                );
            }

            // Use MetadataHandlingService to extract the actual metadata from ComicInfo.xml
            ExtractedMetadata fileMetadata =
                await metadataHandlingService.GetSeriesAndTitleFromComicInfoAsync(fullPath);

            // Use the file's metadata but override the series with the manga's primary title
            return fileMetadata with
            {
                Series = chapter.Manga.PrimaryTitle!,
            };
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Failed to extract metadata from {FileName}, using fallback",
                chapter.FileName
            );
            return new ExtractedMetadata(
                chapter.Manga.PrimaryTitle!,
                Path.GetFileNameWithoutExtension(chapter.FileName),
                ChapterNumberHelper.ExtractChapterNumber(chapter.FileName) ?? "0"
            );
        }
    }

    private async Task<UpscaledMergeResult> HandleUpscaledChapterMergingAsync(
        List<Chapter> originalChapters,
        MergeInfo mergeInfo,
        Library library,
        string seriesLibraryPath,
        IReadOnlyDictionary<string, string> partRelativePaths,
        List<string> deferredUpscaledPartDeletions,
        OriginalArchiveIndex? protectedOriginals,
        CancellationToken cancellationToken
    )
    {
        if (string.IsNullOrEmpty(library.UpscaledLibraryPath))
        {
            return UpscaledMergeResult.NoUpscaledContent(); // No upscaled library is configured for this library
        }

        ArchiveDecision rootDecision = await ArchiveFileSafety.EvaluateLibraryRootAliasesAsync(
            library.NotUpscaledLibraryPath,
            library.UpscaledLibraryPath,
            logger,
            cancellationToken
        );
        if (rootDecision.Action != ArchiveMutationDecision.Proceed)
        {
            logger.LogError(
                "Refusing to merge upscaled chapter parts for base number {BaseNumber} in library {LibraryId}: {Reason}. The upscaled parts and originals were preserved.",
                mergeInfo.BaseChapterNumber,
                library.Id,
                rootDecision.Reason
            );
            return UpscaledMergeResult.NoUpscaledContent();
        }

        if (protectedOriginals is not null)
        {
            protectedOriginals = await EnsureFreshProtectedOriginalsAsync(
                protectedOriginals,
                library,
                "merge upscaled chapter parts",
                cancellationToken
            );
            if (protectedOriginals is null)
            {
                logger.LogError(
                    "Refusing to merge upscaled chapter parts for base number {BaseNumber}: no complete fresh original archive index is available. The upscaled parts and originals were preserved.",
                    mergeInfo.BaseChapterNumber
                );
                return UpscaledMergeResult.NoUpscaledContent();
            }
        }

        // The merged upscaled archive is written where its row will record it; the parts are read
        // from their own rows, which are not necessarily in that directory.
        string upscaledSeriesPath = ChapterArchivePath.SeriesDirectory(
            library.UpscaledLibraryPath,
            mergeInfo.MergedChapter.Metadata.Series ?? "Unknown"
        );

        var upscaledParts = new List<FoundChapter>();
        var missingUpscaledParts = new List<OriginalChapterPart>();

        // Check which parts have upscaled versions and which are missing
        foreach (OriginalChapterPart originalPart in mergeInfo.OriginalParts)
        {
            string upscaledFilePath = partRelativePaths.TryGetValue(
                originalPart.FileName,
                out string? partRelativePath
            )
                ? ChapterArchivePath.In(library.UpscaledLibraryPath, partRelativePath)
                : Path.Combine(upscaledSeriesPath, originalPart.FileName);

            if (File.Exists(upscaledFilePath))
            {
                if (
                    protectedOriginals is not null
                    && protectedOriginals
                        .Evaluate(
                            upscaledFilePath,
                            ownerChapterId: 0,
                            operationTargetsOwnOriginal: false,
                            logger
                        )
                        .Action != ArchiveMutationDecision.Proceed
                )
                {
                    logger.LogError(
                        "Refusing to merge upscaled chapter parts for base number {BaseNumber}: upscaled part {PartPath} aliases a protected original archive. No upscaled part was deleted and the originals were preserved.",
                        mergeInfo.BaseChapterNumber,
                        upscaledFilePath
                    );
                    return UpscaledMergeResult.NoUpscaledContent();
                }

                upscaledParts.Add(
                    new FoundChapter(
                        originalPart.FileName,
                        Path.GetRelativePath(library.UpscaledLibraryPath, upscaledFilePath),
                        ChapterStorageType.Cbz,
                        originalPart.Metadata
                    )
                );
            }
            else
            {
                missingUpscaledParts.Add(originalPart);
            }
        }

        // If no upscaled parts exist, let the normal upscale task handle it
        if (upscaledParts.Count == 0)
        {
            logger.LogDebug(
                "No upscaled versions found for chapter parts with base number {BaseNumber}, will rely on full upscale task",
                mergeInfo.BaseChapterNumber
            );
            return UpscaledMergeResult.NoUpscaledContent();
        }

        // If all parts have upscaled versions, merge them normally
        if (missingUpscaledParts.Count == 0)
        {
            await MergeAllUpscaledPartsAsync(
                upscaledParts,
                mergeInfo,
                library,
                upscaledSeriesPath,
                deferredUpscaledPartDeletions,
                protectedOriginals,
                cancellationToken
            );
            return UpscaledMergeResult.CompleteMerge(upscaledParts.Count);
        }

        // Partial upscaling scenario: merge existing upscaled parts and create repair task for missing ones
        logger.LogInformation(
            "Found {ExistingCount} upscaled parts and {MissingCount} missing parts for base number {BaseNumber}. "
                + "Will merge existing parts and schedule repair task for missing ones.",
            upscaledParts.Count,
            missingUpscaledParts.Count,
            mergeInfo.BaseChapterNumber
        );

        await HandlePartialUpscaledMergingAsync(
            upscaledParts,
            missingUpscaledParts,
            mergeInfo,
            library,
            upscaledSeriesPath,
            originalChapters,
            deferredUpscaledPartDeletions,
            protectedOriginals,
            cancellationToken
        );

        return UpscaledMergeResult.PartialMerge(upscaledParts.Count, missingUpscaledParts.Count);
    }

    private async Task MergeAllUpscaledPartsAsync(
        List<FoundChapter> upscaledParts,
        MergeInfo mergeInfo,
        Library library,
        string upscaledSeriesPath,
        List<string> deferredUpscaledPartDeletions,
        OriginalArchiveIndex? protectedOriginals,
        CancellationToken cancellationToken
    )
    {
        try
        {
            MergePublishGuard? mergePublishGuard = protectedOriginals is null
                ? null
                : CreateMergePublishGuard(
                    library,
                    library.UpscaledLibraryPath!,
                    protectedOriginals
                );
            var (upscaledMergedChapter, upscaledOriginalParts) = chapterPartMerger
                is IChapterPartMergerGuarded guardedMerger
                ? await guardedMerger.MergeChapterPartsAsync(
                    upscaledParts,
                    library.UpscaledLibraryPath!, // Base library path for resolving relative paths
                    upscaledSeriesPath, // Target directory for the merged chapter file
                    mergeInfo.BaseChapterNumber,
                    mergeInfo.MergedChapter.Metadata,
                    null,
                    cancellationToken,
                    mergePublishGuard
                )
                : await chapterPartMerger.MergeChapterPartsAsync(
                    upscaledParts,
                    library.UpscaledLibraryPath!, // Base library path for resolving relative paths
                    upscaledSeriesPath, // Target directory for the merged chapter file
                    mergeInfo.BaseChapterNumber,
                    mergeInfo.MergedChapter.Metadata,
                    null,
                    cancellationToken
                );

            // Defer deleting the original upscaled part files until the database changes persist.
            CollectUpscaledPartDeletions(
                upscaledParts,
                library,
                deferredUpscaledPartDeletions,
                "merge upscaled chapter parts"
            );

            logger.LogInformation(
                "Successfully merged {PartCount} upscaled chapter parts into {MergedFileName}",
                upscaledParts.Count,
                upscaledMergedChapter.FileName
            );
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Failed to merge upscaled chapter parts for base number {BaseNumber}",
                mergeInfo.BaseChapterNumber
            );
            throw;
        }
    }

    private async Task HandlePartialUpscaledMergingAsync(
        List<FoundChapter> existingUpscaledParts,
        List<OriginalChapterPart> missingUpscaledParts,
        MergeInfo mergeInfo,
        Library library,
        string upscaledSeriesPath,
        List<Chapter> originalChapters,
        List<string> deferredUpscaledPartDeletions,
        OriginalArchiveIndex? protectedOriginals,
        CancellationToken cancellationToken
    )
    {
        try
        {
            // Create partial merged upscaled chapter from existing parts
            MergePublishGuard? mergePublishGuard = protectedOriginals is null
                ? null
                : CreateMergePublishGuard(
                    library,
                    library.UpscaledLibraryPath!,
                    protectedOriginals
                );
            var (partialUpscaledChapter, _) = chapterPartMerger
                is IChapterPartMergerGuarded guardedMerger
                ? await guardedMerger.MergeChapterPartsAsync(
                    existingUpscaledParts,
                    library.UpscaledLibraryPath!,
                    upscaledSeriesPath,
                    mergeInfo.BaseChapterNumber,
                    mergeInfo.MergedChapter.Metadata,
                    null,
                    cancellationToken,
                    mergePublishGuard
                )
                : await chapterPartMerger.MergeChapterPartsAsync(
                    existingUpscaledParts,
                    library.UpscaledLibraryPath!,
                    upscaledSeriesPath,
                    mergeInfo.BaseChapterNumber,
                    mergeInfo.MergedChapter.Metadata,
                    null,
                    cancellationToken
                );

            // Defer deleting the merged upscaled part files until the database changes persist.
            CollectUpscaledPartDeletions(
                existingUpscaledParts,
                library,
                deferredUpscaledPartDeletions,
                "create partial merged upscaled chapter"
            );

            logger.LogInformation(
                "Successfully created partial merged upscaled chapter {MergedFileName} from {ExistingCount} existing parts. "
                    + "Missing {MissingCount} parts will be handled by repair task.",
                partialUpscaledChapter.FileName,
                existingUpscaledParts.Count,
                missingUpscaledParts.Count
            );
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Failed to create partial merged upscaled chapter for base number {BaseNumber}. "
                    + "Will fall back to full upscale task.",
                mergeInfo.BaseChapterNumber
            );
            // Don't rethrow - let the normal upscale process handle it
        }
    }

    private sealed record PendingOriginalPartDeletion(
        MergeInfo MergeInfo,
        IReadOnlyDictionary<string, string> PartRelativePaths,
        IReadOnlyDictionary<string, int> OwnerChapterIds
    );

    private static IReadOnlyDictionary<string, int> BuildOwnerChapterIds(
        IEnumerable<Chapter> chapters
    )
    {
        var ownerIds = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (Chapter chapter in chapters)
        {
            if (!string.IsNullOrEmpty(chapter.FileName))
            {
                ownerIds.TryAdd(chapter.FileName, chapter.Id);
            }
        }

        return ownerIds;
    }

    /// <summary>
    ///     Loads a fresh original-archive index from the database after the library's chapter rows or
    ///     ownership changed. Returns null when the reload is incomplete or stale so callers preserve
    ///     every file instead of validating against a stale snapshot.
    /// </summary>
    private async Task<OriginalArchiveIndex?> ReloadProtectedOriginalsAsync(
        Library library,
        string operation,
        CancellationToken cancellationToken
    )
    {
        OriginalArchiveIndex reloaded = await OriginalArchiveIndex.LoadForLibraryAsync(
            dbContext,
            library,
            cancellationToken
        );
        if (!reloaded.IsComplete || reloaded.IsStale)
        {
            logger.LogError(
                "Refusing to {Operation}: could not reload a complete original archive index ({Reason}). All files were preserved.",
                operation,
                reloaded.IsStale ? "the reloaded index is stale" : reloaded.FailureReason
            );
            return null;
        }

        return reloaded;
    }

    /// <summary>
    ///     Returns <paramref name="index" /> when it is complete, current for the library mutation
    ///     version, covers the library roots and was captured for exactly those roots; otherwise
    ///     reloads a fresh index from the database while holding the library mutation gate. Never
    ///     manufactures a fresh index out of a stale, pre-epoch or unversioned snapshot.
    /// </summary>
    private async Task<OriginalArchiveIndex?> EnsureFreshProtectedOriginalsAsync(
        OriginalArchiveIndex index,
        Library library,
        string operation,
        CancellationToken cancellationToken
    )
    {
        string?[] roots = ChapterMergeLibraryMutation.Roots(library);
        if (ChapterMergeLibraryMutation.IsVersionedCurrentForExactRootSet(index, roots))
        {
            return index;
        }

        if (!index.IsComplete)
        {
            logger.LogError(
                "Refusing to {Operation}: the original archive index is incomplete ({Reason}). All files were preserved.",
                operation,
                index.FailureReason
            );
            return null;
        }

        try
        {
            await using LibraryMutationSession? session =
                await LibraryMutationSession.TryAcquireAsync(
                    roots,
                    snapshot: index,
                    freshOriginalsLoader: ct =>
                        ChapterMergeLibraryMutation.LoadFreshUnderHeldGateAsync(
                            index,
                            roots,
                            reloadCt => ReloadProtectedOriginalsAsync(library, operation, reloadCt),
                            operation,
                            logger,
                            ct
                        ),
                    logger,
                    cancellationToken,
                    reuseValidatedSnapshot: true
                );
            if (session is null)
            {
                logger.LogError(
                    "Refusing to {Operation}: no complete fresh original archive index is available under the library mutation gate. All files were preserved.",
                    operation
                );
                return null;
            }

            return session.Index;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Refusing to {Operation}: could not reload a fresh original archive index under the library mutation gate. All files were preserved.",
                operation
            );
            return null;
        }
    }

    /// <summary>
    ///     Acquires a library mutation session for the owning library roots before any chapter gate is
    ///     taken, supplying a conditional fresh loader that returns the current snapshot under the
    ///     held gate when it is still valid and reloads from the database when it is stale or predates
    ///     a completed library-wide mutation.
    /// </summary>
    private async Task<LibraryMutationSession?> TryAcquireMergeMutationSessionAsync(
        OriginalArchiveIndex? snapshot,
        Library library,
        string operation,
        CancellationToken cancellationToken
    )
    {
        string?[] roots = ChapterMergeLibraryMutation.Roots(library);
        return await LibraryMutationSession.TryAcquireAsync(
            roots,
            snapshot,
            ct =>
                ChapterMergeLibraryMutation.LoadFreshUnderHeldGateAsync(
                    snapshot,
                    roots,
                    ct => ReloadProtectedOriginalsAsync(library, operation, ct),
                    operation,
                    logger,
                    ct
                ),
            logger,
            cancellationToken,
            reuseValidatedSnapshot: true
        );
    }

    /// <summary>
    ///     Re-validates <paramref name="index" /> while the library mutation gate is already held.
    ///     Returns a fresh versioned root-covering snapshot (reloaded from the database under the held
    ///     gate if needed) or null when none is available.
    /// </summary>
    private async Task<OriginalArchiveIndex?> EnsureFreshUnderHeldLibraryGateAsync(
        OriginalArchiveIndex index,
        Library library,
        string operation,
        CancellationToken cancellationToken,
        LibraryMutationBatch? knownBatch = null
    )
    {
        string?[] roots = ChapterMergeLibraryMutation.Roots(library);
        if (ChapterMergeLibraryMutation.IsVersionedAndCurrentCovering(index, roots, knownBatch))
        {
            return index;
        }

        OriginalArchiveIndex? reloaded = await ReloadProtectedOriginalsAsync(
            library,
            operation,
            cancellationToken
        );
        return
            reloaded is not null
            && ChapterMergeLibraryMutation.IsVersionedAndCurrentCovering(
                reloaded,
                roots,
                knownBatch
            )
            ? reloaded
            : null;
    }

    private MergePublishGuard CreateMergePublishGuard(
        Library library,
        string libraryRoot,
        OriginalArchiveIndex protectedOriginals
    ) =>
        new(
            libraryRoot,
            protectedOriginals,
            OwnerChapterId: 0,
            OperationTargetsOwnOriginal: false,
            ReloadProtectedOriginals: ct =>
                OriginalArchiveIndex.LoadForLibraryAsync(dbContext, library, ct),
            LibraryRoots: ChapterMergeLibraryMutation.Roots(library)
        );

    /// <summary>
    /// Validates every original part about to be consumed still resolves to its own recorded
    /// original archive and is distinct from every other chapter's original. Fails before any
    /// database or file mutation when a stored path escapes the root or aliases another original.
    /// </summary>
    private bool ValidateOriginalPartsAgainstIndex(
        IEnumerable<Chapter> chapters,
        IReadOnlyDictionary<string, string> partRelativePaths,
        Library library,
        OriginalArchiveIndex protectedOriginals,
        string operation
    )
    {
        foreach (Chapter chapter in chapters)
        {
            if (
                string.IsNullOrWhiteSpace(chapter.FileName)
                || !partRelativePaths.TryGetValue(chapter.FileName, out string? relativePath)
            )
            {
                continue;
            }

            if (
                !ChapterArchivePath.TryResolveForMutation(
                    library.NotUpscaledLibraryPath,
                    relativePath,
                    out string fullPath,
                    out string error
                )
            )
            {
                logger.LogError(
                    "Refusing to {Operation} for series chapter {FileName}: {Error}. No files or database rows were changed.",
                    operation,
                    chapter.FileName,
                    error
                );
                return false;
            }

            ArchiveDecision decision = protectedOriginals.Evaluate(
                fullPath,
                chapter.Id,
                operationTargetsOwnOriginal: true,
                logger
            );
            if (decision.Action != ArchiveMutationDecision.Proceed)
            {
                logger.LogError(
                    "Refusing to {Operation} for chapter {FileName} ({ChapterId}) at {Path}: {Reason}. No files or database rows were changed.",
                    operation,
                    chapter.FileName,
                    chapter.Id,
                    fullPath,
                    decision.Reason
                );
                return false;
            }
        }

        return true;
    }

    private async Task<bool> TryValidateLibraryRootsForMutationAsync(
        Library library,
        string operation,
        CancellationToken cancellationToken
    )
    {
        if (library is null)
        {
            logger.LogError(
                "Refusing to {Operation}: the library is unavailable. No files or database rows were changed.",
                operation
            );
            return false;
        }

        if (
            ChapterMergeRootRules.ContainsVolumeRoot([
                library.NotUpscaledLibraryPath,
                library.UpscaledLibraryPath,
            ])
        )
        {
            logger.LogError(
                "Refusing to {Operation}: library {LibraryId} root '{Root}' or upscaled root '{UpscaledRoot}' is a filesystem/volume root, which is never accepted. No files or database rows were changed.",
                operation,
                library.Id,
                library.NotUpscaledLibraryPath,
                library.UpscaledLibraryPath
            );
            return false;
        }

        if (!string.IsNullOrWhiteSpace(library.UpscaledLibraryPath))
        {
            ArchiveDecision decision = await ArchiveFileSafety.EvaluateLibraryRootAliasesAsync(
                library.NotUpscaledLibraryPath,
                library.UpscaledLibraryPath,
                logger,
                cancellationToken
            );
            if (decision.Action != ArchiveMutationDecision.Proceed)
            {
                logger.LogError(
                    "Refusing to {Operation}: library {LibraryId} roots are equal, aliased or unavailable: {Reason}. No files or database rows were changed.",
                    operation,
                    library.Id,
                    decision.Reason
                );
                return false;
            }

            return true;
        }

        if (
            string.IsNullOrWhiteSpace(library.NotUpscaledLibraryPath)
            || !Directory.Exists(library.NotUpscaledLibraryPath)
        )
        {
            logger.LogError(
                "Refusing to {Operation}: library {LibraryId} not-upscaled root '{Root}' is not configured or unavailable. No files or database rows were changed.",
                operation,
                library.Id,
                library.NotUpscaledLibraryPath
            );
            return false;
        }

        return true;
    }

    private void CollectUpscaledPartDeletions(
        IEnumerable<FoundChapter> upscaledParts,
        Library library,
        List<string> deferredUpscaledPartDeletions,
        string operation
    )
    {
        if (string.IsNullOrWhiteSpace(library.UpscaledLibraryPath))
        {
            return;
        }

        foreach (FoundChapter upscaledPart in upscaledParts)
        {
            if (
                !ChapterArchivePath.TryResolveForMutation(
                    library.UpscaledLibraryPath,
                    upscaledPart.RelativePath,
                    out string upscaledPartFilePath,
                    out string error
                )
            )
            {
                logger.LogError(
                    "Refusing to queue deletion of upscaled chapter part file {PartFileName} while attempting to {Operation}: {Error}. The file was preserved.",
                    upscaledPart.FileName,
                    operation,
                    error
                );
                continue;
            }

            if (File.Exists(upscaledPartFilePath))
            {
                deferredUpscaledPartDeletions.Add(upscaledPartFilePath);
            }
        }
    }

    /// <summary>
    /// Deletes the original part archives a merge consumed, at the paths their own rows recorded,
    /// only after the database changes persisted. Each delete runs through the mutation boundary
    /// against the protected original index as the owning chapter's own original.
    /// </summary>
    private async Task DeletePendingOriginalPartFilesAsync(
        List<PendingOriginalPartDeletion> pendingDeletions,
        Library library,
        OriginalArchiveIndex protectedOriginals,
        CancellationToken cancellationToken
    )
    {
        if (pendingDeletions.Count == 0)
        {
            return;
        }

        string?[] roots = ChapterMergeLibraryMutation.Roots(library);
        await using LibraryMutationSession? session = await LibraryMutationSession.TryAcquireAsync(
            roots,
            protectedOriginals,
            ct =>
                ChapterMergeLibraryMutation.LoadFreshUnderHeldGateAsync(
                    protectedOriginals,
                    roots,
                    async reloadCt =>
                        await OriginalArchiveIndex.LoadForLibraryAsync(
                            dbContext,
                            library,
                            reloadCt
                        ),
                    "delete consumed original chapter parts",
                    logger,
                    ct
                ),
            logger,
            cancellationToken
        );
        if (session is null)
        {
            logger.LogError(
                "Preserving {Count} pending original chapter part file deletion(s): no complete fresh original archive index is available under the library mutation gate.",
                pendingDeletions.Count
            );
            return;
        }

        OriginalArchiveIndex currentOriginals = session.Index;
        foreach (PendingOriginalPartDeletion pending in pendingDeletions)
        {
            foreach (OriginalChapterPart originalPart in pending.MergeInfo.OriginalParts)
            {
                if (
                    !pending.PartRelativePaths.TryGetValue(
                        originalPart.FileName,
                        out string? partRelativePath
                    )
                )
                {
                    logger.LogWarning(
                        "Skipping deletion of original chapter part file {PartFileName}: no stored path known",
                        originalPart.FileName
                    );
                    continue;
                }

                if (
                    !pending.OwnerChapterIds.TryGetValue(
                        originalPart.FileName,
                        out int ownerChapterId
                    )
                )
                {
                    logger.LogWarning(
                        "Preserving original chapter part file {PartFileName} at {RelativePath}: no owning chapter identity is known",
                        originalPart.FileName,
                        partRelativePath
                    );
                    continue;
                }

                if (
                    !ChapterArchivePath.TryResolveForMutation(
                        library.NotUpscaledLibraryPath,
                        partRelativePath,
                        out string partFilePath,
                        out string error
                    )
                )
                {
                    logger.LogError(
                        "Refusing to delete original chapter part file {PartFileName}: {Error}. The file was preserved.",
                        originalPart.FileName,
                        error
                    );
                    continue;
                }

                currentOriginals = await ReloadCurrentUnderHeldLibraryGateIfNeededAsync(
                    currentOriginals,
                    library,
                    roots,
                    "delete consumed original chapter parts",
                    cancellationToken,
                    session.Batch
                ) ?? currentOriginals;
                if (
                    !ChapterMergeLibraryMutation.IsVersionedAndCurrentCovering(
                        currentOriginals,
                        roots,
                        session.Batch
                    )
                )
                {
                    logger.LogError(
                        "Preserving original chapter part file {PartFileName}: no complete fresh original archive index is available under the held library mutation gate.",
                        originalPart.FileName
                    );
                    continue;
                }

                ArchiveDecision decision =
                    await ArchiveMutationBoundary.DeleteFileWithHeldLibraryGateAsync(
                        session.Batch,
                        partFilePath,
                        library.NotUpscaledLibraryPath,
                        logger,
                        currentOriginals,
                        ownerChapterId: ownerChapterId,
                        // The part's row was rewritten/removed by the merge, so the part path is no longer a
                        // recorded original; it must be proven distinct from every current original.
                        operationTargetsOwnOriginal: false,
                        cancellationToken: cancellationToken
                    );
                if (decision.Action == ArchiveMutationDecision.Proceed)
                {
                    logger.LogInformation(
                        "Deleted original chapter part file: {FilePath}",
                        partFilePath
                    );
                }
                else
                {
                    logger.LogError(
                        "Original chapter part file {PartFileName} was preserved: {Reason}",
                        originalPart.FileName,
                        decision.Reason
                    );
                }
            }
        }
    }

    internal async Task DeletePendingUpscaledPartFilesAsync(
        List<string> pendingDeletions,
        Library library,
        OriginalArchiveIndex protectedOriginals,
        CancellationToken cancellationToken
    )
    {
        if (pendingDeletions.Count == 0)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(library.UpscaledLibraryPath))
        {
            logger.LogWarning(
                "Preserving {Count} consumed upscaled chapter part files because the library has no upscaled root configured.",
                pendingDeletions.Count
            );
            return;
        }

        string?[] roots = ChapterMergeLibraryMutation.Roots(library);
        await using LibraryMutationSession? session = await LibraryMutationSession.TryAcquireAsync(
            roots,
            protectedOriginals,
            ct =>
                ChapterMergeLibraryMutation.LoadFreshUnderHeldGateAsync(
                    protectedOriginals,
                    roots,
                    async reloadCt =>
                        await OriginalArchiveIndex.LoadForLibraryAsync(
                            dbContext,
                            library,
                            reloadCt
                        ),
                    "delete consumed upscaled chapter parts",
                    logger,
                    ct
                ),
            logger,
            cancellationToken
        );
        if (session is null)
        {
            logger.LogError(
                "Preserving {Count} consumed upscaled chapter part file(s): no complete fresh original archive index is available under the library mutation gate.",
                pendingDeletions.Count
            );
            return;
        }

        OriginalArchiveIndex currentOriginals = session.Index;
        foreach (string upscaledPartFilePath in pendingDeletions)
        {
            currentOriginals = await ReloadCurrentUnderHeldLibraryGateIfNeededAsync(
                currentOriginals,
                library,
                roots,
                "delete consumed upscaled chapter parts",
                cancellationToken,
                session.Batch
            ) ?? currentOriginals;
            if (
                !ChapterMergeLibraryMutation.IsVersionedAndCurrentCovering(
                    currentOriginals,
                    roots,
                    session.Batch
                )
            )
            {
                logger.LogError(
                    "Preserving upscaled chapter part file {FilePath}: no complete fresh original archive index is available under the held library mutation gate.",
                    upscaledPartFilePath
                );
                continue;
            }

            ArchiveDecision decision =
                await ArchiveMutationBoundary.DeleteFileWithHeldLibraryGateAsync(
                    session.Batch,
                    upscaledPartFilePath,
                    library.UpscaledLibraryPath,
                    logger,
                    currentOriginals,
                    ownerChapterId: 0,
                    operationTargetsOwnOriginal: false,
                    cancellationToken: cancellationToken
                );
            if (decision.Action == ArchiveMutationDecision.Proceed)
            {
                logger.LogInformation(
                    "Deleted original upscaled chapter part file: {FilePath}",
                    upscaledPartFilePath
                );
            }
            else
            {
                logger.LogError(
                    "Upscaled chapter part file {FilePath} was preserved: {Reason}",
                    upscaledPartFilePath,
                    decision.Reason
                );
            }
        }
    }

    private async Task<OriginalArchiveIndex?> ReloadCurrentUnderHeldLibraryGateIfNeededAsync(
        OriginalArchiveIndex index,
        Library library,
        string?[] roots,
        string operation,
        CancellationToken cancellationToken,
        LibraryMutationBatch? knownBatch = null
    )
    {
        if (ChapterMergeLibraryMutation.IsVersionedAndCurrentCovering(index, roots, knownBatch))
        {
            return index;
        }

        try
        {
            OriginalArchiveIndex reloaded = await OriginalArchiveIndex.LoadForLibraryAsync(
                dbContext,
                library,
                cancellationToken
            );
            if (
                ChapterMergeLibraryMutation.IsVersionedAndCurrentCovering(
                    reloaded,
                    roots,
                    knownBatch
                )
            )
            {
                return reloaded;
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
                "Refusing to {Operation}: could not reload a fresh original archive index under the held library mutation gate.",
                operation
            );
        }

        return null;
    }

    /// <summary>
    /// Snapshots each part's stored path before <see cref="UpdateDatabaseForMergeAsync"/> rewrites
    /// the primary row into the merged chapter.
    /// </summary>
    private static Dictionary<string, string> CapturePartRelativePaths(
        IEnumerable<Chapter> partChapters
    )
    {
        var relativePaths = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Chapter chapter in partChapters)
        {
            // An empty stored path points at the library root, not at a file, so it counts as unknown.
            if (
                string.IsNullOrEmpty(chapter.FileName) || string.IsNullOrEmpty(chapter.RelativePath)
            )
            {
                continue;
            }

            relativePaths.TryAdd(chapter.FileName, chapter.RelativePath);
        }

        return relativePaths;
    }

    private async Task ProcessAdditionToExistingMergedChapterAsync(
        MergeInfo mergeInfo,
        Manga manga,
        Library library,
        string seriesLibraryPath,
        OriginalArchiveIndex protectedOriginals,
        List<PendingOriginalPartDeletion> pendingOriginalPartDeletions,
        List<string> pendingUpscaledPartDeletions,
        CancellationToken cancellationToken
    )
    {
        try
        {
            // Find the existing merged chapter info for this base number
            List<int> seriesChapterIds = manga.Chapters.Select(c => c.Id).ToList();
            MergedChapterInfo? existingMergedInfo = await dbContext
                .MergedChapterInfos.Where(m =>
                    seriesChapterIds.Contains(m.ChapterId)
                    && m.MergedChapterNumber == mergeInfo.BaseChapterNumber
                )
                .FirstOrDefaultAsync(cancellationToken);

            if (existingMergedInfo == null)
            {
                logger.LogWarning(
                    "Could not find existing merged chapter info for base number {BaseNumber} in series {SeriesTitle}",
                    mergeInfo.BaseChapterNumber,
                    manga.PrimaryTitle
                );
                return;
            }

            // Find the existing merged chapter
            Chapter existingMergedChapter = await dbContext
                .Chapters.Where(c => c.Id == existingMergedInfo.ChapterId)
                .FirstAsync(cancellationToken);

            // Find the new chapter parts to add
            List<Chapter> newChapterParts = manga
                .Chapters.Where(c => mergeInfo.OriginalParts.Any(p => p.FileName == c.FileName))
                .ToList();

            if (!newChapterParts.Any())
            {
                logger.LogWarning(
                    "No matching chapters found for addition to existing merged chapter {BaseNumber}",
                    mergeInfo.BaseChapterNumber
                );
                return;
            }

            // Check upscale compatibility
            UpscaleCompatibilityResult compatibility =
                await upscaleTaskManager.CheckUpscaleCompatibilityForMergeAsync(
                    newChapterParts,
                    cancellationToken
                );

            if (!compatibility.CanMerge)
            {
                logger.LogInformation(
                    "Skipping addition to existing merged chapter {BaseNumber}: {Reason}",
                    mergeInfo.BaseChapterNumber,
                    compatibility.Reason
                );
                return;
            }

            // Add the new parts to the existing merged chapter file. Consumed part files are only
            // deleted after the outer SaveChangesAsync succeeds.
            List<string> consumedPartPaths = await AddPartsToExistingMergedChapterAsync(
                existingMergedChapter,
                mergeInfo.OriginalParts,
                library,
                upscaled: false,
                seriesLibraryPath,
                protectedOriginals,
                cancellationToken
            );

            // Handle upscaled versions if they exist
            await HandleUpscaledChapterAdditionAsync(
                newChapterParts,
                mergeInfo,
                library,
                seriesLibraryPath,
                existingMergedChapter,
                protectedOriginals,
                pendingUpscaledPartDeletions,
                cancellationToken
            );

            // Update the merged chapter info to include the new parts
            // Create a new list to ensure Entity Framework change tracking detects the modification
            List<OriginalChapterPart> updatedParts = new(existingMergedInfo.OriginalParts);
            updatedParts.AddRange(mergeInfo.OriginalParts);
            existingMergedInfo.OriginalParts = updatedParts;

            // Remove the new chapter part records from the database
            dbContext.Chapters.RemoveRange(newChapterParts);

            // Handle upscale task management for the new parts (cancels any pending tasks)
            await upscaleTaskManager.HandleUpscaleTaskManagementAsync(
                newChapterParts,
                mergeInfo,
                library,
                null,
                cancellationToken
            );

            // Handle upscaling for the existing merged chapter that now has new parts
            await HandleExistingMergedChapterUpscalingAsync(
                existingMergedChapter,
                library,
                pendingUpscaledPartDeletions,
                cancellationToken
            );

            if (consumedPartPaths.Count > 0)
            {
                var consumedRelativePaths = new Dictionary<string, string>(StringComparer.Ordinal);
                Dictionary<string, int> ownerIds = new(StringComparer.Ordinal);
                foreach (Chapter partChapter in newChapterParts)
                {
                    if (!string.IsNullOrEmpty(partChapter.FileName))
                    {
                        ownerIds.TryAdd(partChapter.FileName, partChapter.Id);
                    }
                }

                foreach (string consumedPath in consumedPartPaths)
                {
                    string fileName = Path.GetFileName(consumedPath);
                    if (!consumedRelativePaths.ContainsKey(fileName))
                    {
                        consumedRelativePaths[fileName] = Path.GetRelativePath(
                            library.NotUpscaledLibraryPath,
                            consumedPath
                        );
                    }
                }

                pendingOriginalPartDeletions.Add(
                    new PendingOriginalPartDeletion(
                        new MergeInfo(
                            mergeInfo.MergedChapter,
                            consumedPartPaths
                                .Select(path => new OriginalChapterPart
                                {
                                    FileName = Path.GetFileName(path),
                                })
                                .ToList(),
                            mergeInfo.BaseChapterNumber
                        ),
                        consumedRelativePaths,
                        ownerIds
                    )
                );
            }

            logger.LogInformation(
                "Successfully added {PartCount} new chapter parts to existing merged chapter {BaseNumber} for series {SeriesTitle}",
                mergeInfo.OriginalParts.Count,
                mergeInfo.BaseChapterNumber,
                manga.PrimaryTitle
            );
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Failed to add parts to existing merged chapter {BaseNumber} for series {SeriesTitle}",
                mergeInfo.BaseChapterNumber,
                manga.PrimaryTitle
            );
        }
    }

    private async Task<List<string>> AddPartsToExistingMergedChapterAsync(
        Chapter existingMergedChapter,
        List<OriginalChapterPart> newParts,
        Library library,
        bool upscaled,
        string seriesLibraryPath,
        OriginalArchiveIndex protectedOriginals,
        CancellationToken cancellationToken
    )
    {
        string libraryRoot = upscaled
            ? (library.UpscaledLibraryPath ?? string.Empty)
            : library.NotUpscaledLibraryPath;

        if (
            !ChapterArchivePath.TryResolveForMutation(
                existingMergedChapter,
                libraryRoot,
                out string existingMergedFilePath,
                out string existingPathError
            )
        )
        {
            throw new InvalidOperationException(
                $"Refusing to update existing merged chapter: {existingPathError}"
            );
        }

        if (!ArchiveFileSafety.IsStrictlyUnderDirectory(existingMergedFilePath, libraryRoot))
        {
            throw new InvalidOperationException(
                $"Refusing to update existing merged chapter at '{existingMergedFilePath}': it is not strictly inside the library root '{libraryRoot}'."
            );
        }

        string operation = upscaled
            ? "update existing upscaled merged chapter"
            : "update existing merged chapter";

        await using LibraryMutationSession? mergeLibrarySession =
            await TryAcquireMergeMutationSessionAsync(
                protectedOriginals,
                library,
                operation,
                cancellationToken
            );
        if (mergeLibrarySession is null)
        {
            throw new InvalidOperationException(
                $"Refusing to update existing merged chapter at '{existingMergedFilePath}': no complete fresh original archive index is available under the library mutation gate."
            );
        }

        OriginalArchiveIndex freshOriginals = mergeLibrarySession.Index;

        var legacyGatePaths = new List<string> { existingMergedFilePath };
        foreach (OriginalChapterPart newPart in newParts)
        {
            if (string.IsNullOrWhiteSpace(newPart.FileName))
            {
                continue;
            }

            string newPartPath = Path.Combine(seriesLibraryPath, newPart.FileName);
            if (
                PhysicalPathResolver.TryNormalizeFullPath(
                    newPartPath,
                    out string normalizedNewPartPath
                ) && ArchiveFileSafety.IsStrictlyUnderDirectory(normalizedNewPartPath, libraryRoot)
            )
            {
                legacyGatePaths.Add(normalizedNewPartPath);
            }
        }

        using IDisposable chapterLock = await ChapterArchiveWriteGate.AcquireExclusiveAsync(
            legacyGatePaths,
            cancellationToken
        );
        using IDisposable chapterPermit = ArchiveMutationPermit.CreateScope(legacyGatePaths);

        OriginalArchiveIndex? lockedOriginals = await EnsureFreshUnderHeldLibraryGateAsync(
            freshOriginals,
            library,
            operation,
            cancellationToken,
            mergeLibrarySession.Batch
        );
        if (lockedOriginals is null)
        {
            throw new InvalidOperationException(
                $"Refusing to update existing merged chapter at '{existingMergedFilePath}' after acquiring its gate: no complete fresh original archive index is available."
            );
        }

        ArchiveDecision lockedDecision = lockedOriginals.Evaluate(
            existingMergedFilePath,
            existingMergedChapter.Id,
            operationTargetsOwnOriginal: !upscaled,
            logger
        );
        if (lockedDecision.Action != ArchiveMutationDecision.Proceed)
        {
            throw new InvalidOperationException(
                $"Refusing to update existing merged chapter at '{existingMergedFilePath}' after acquiring its gate: {lockedDecision.Reason}"
            );
        }

        if (!IsEntryPresent(existingMergedFilePath))
        {
            throw new InvalidOperationException(
                localizer["Error_ExistingMergedChapterFileNotFound", existingMergedFilePath]
            );
        }

        string targetRelativePath = Path.GetRelativePath(libraryRoot, existingMergedFilePath);
        if (
            !ChapterArchivePath.TryResolveForMutation(
                libraryRoot,
                targetRelativePath,
                out string normalizedTargetPath,
                out string targetPathError
            )
            || !string.Equals(
                normalizedTargetPath,
                existingMergedFilePath,
                OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal
            )
        )
        {
            throw new InvalidOperationException(
                $"Refusing to update existing merged chapter at '{existingMergedFilePath}': {targetPathError}"
            );
        }

        ChapterMergeFileFacts targetFacts = ChapterMergeFileProbe.Probe(
            existingMergedFilePath,
            targetRelativePath
        );
        if (targetFacts.IsValidArchive == false || !targetFacts.Exists)
        {
            throw new InvalidOperationException(
                $"Refusing to update existing merged chapter at '{existingMergedFilePath}': the archive is not readable ({targetFacts.Problem ?? "missing"})."
            );
        }

        List<string> existingMergedPages = targetFacts.PageNames?.ToList() ?? [];
        int maxExistingPageNumber = 0;
        foreach (string existingName in existingMergedPages)
        {
            if (
                int.TryParse(Path.GetFileNameWithoutExtension(existingName), out int existingNumber)
            )
            {
                maxExistingPageNumber = Math.Max(maxExistingPageNumber, existingNumber);
            }
        }

        int nextPageNumber = maxExistingPageNumber + 1;
        var expectedMergedPageNames = new List<string>(existingMergedPages);
        var plannedMembers = new List<ChapterMergePlannedMember>();
        var plannedParts = new List<OriginalChapterPart>();
        var consumedPaths = new List<string>();
        int pageCounter = existingMergedPages.Count;

        foreach (OriginalChapterPart newPart in newParts)
        {
            string newPartFilePath = Path.Combine(seriesLibraryPath, newPart.FileName);
            if (!ArchiveFileSafety.IsStrictlyUnderDirectory(newPartFilePath, libraryRoot))
            {
                throw new InvalidOperationException(
                    $"Refusing to read new chapter part '{newPartFilePath}' because it is not strictly inside the library root '{libraryRoot}'."
                );
            }

            if (!File.Exists(newPartFilePath))
            {
                throw new InvalidOperationException(
                    $"New chapter part '{newPartFilePath}' was not found."
                );
            }

            string relativePartPath = Path.GetRelativePath(libraryRoot, newPartFilePath);
            if (
                !ChapterArchivePath.TryResolveForMutation(
                    libraryRoot,
                    relativePartPath,
                    out string normalizedPartPath,
                    out string partPathError
                )
            )
            {
                throw new InvalidOperationException(
                    $"Refusing to read new chapter part '{newPartFilePath}': {partPathError}."
                );
            }

            ChapterMergeFileFacts partFacts = ChapterMergeFileProbe.Probe(
                normalizedPartPath,
                relativePartPath
            );
            if (
                partFacts.IsValidArchive == false
                || !partFacts.Exists
                || partFacts.EffectivePageCount <= 0
            )
            {
                throw new InvalidOperationException(
                    $"New chapter part '{normalizedPartPath}' is not a readable archive with pages ({partFacts.Problem ?? "empty"})."
                );
            }

            List<string> partPageNames = partFacts.PageNames?.ToList() ?? [];
            var resultingPageNames = new List<string>();
            foreach (string partPageName in partPageNames)
            {
                string generatedName = $"{nextPageNumber++:D4}{Path.GetExtension(partPageName)}";
                resultingPageNames.Add(generatedName);
                expectedMergedPageNames.Add(generatedName);
            }

            string chapterNumber = string.IsNullOrWhiteSpace(newPart.ChapterNumber)
                ? ChapterNumberHelper.ExtractChapterNumber(newPart.FileName) ?? string.Empty
                : newPart.ChapterNumber;
            int start = pageCounter;
            int end = pageCounter + partPageNames.Count - 1;
            pageCounter += partPageNames.Count;
            string identity = $"{relativePartPath}|{newPart.FileName}|{chapterNumber}";
            plannedMembers.Add(
                new ChapterMergePlannedMember
                {
                    Identity = identity,
                    ChapterId = newPart.OriginalChapterId,
                    FileName = newPart.FileName,
                    RelativePath = relativePartPath,
                    SourceFullPath = normalizedPartPath,
                    ChapterNumber = chapterNumber,
                    StartPageIndex = start,
                    EndPageIndex = end,
                    PageNames = partPageNames.ToList(),
                    ResultingPageNames = resultingPageNames,
                    Metadata = newPart.Metadata,
                    OriginalComicInfoXml = newPart.OriginalComicInfoXml,
                    ContentHash = partFacts.ContentHash,
                    Facts = partFacts,
                    ExistingOriginalPart = newPart,
                }
            );
            plannedParts.Add(
                new OriginalChapterPart
                {
                    FileName = newPart.FileName,
                    ChapterNumber = chapterNumber,
                    Metadata = newPart.Metadata
                        ?? new ExtractedMetadata(string.Empty, null, chapterNumber),
                    OriginalComicInfoXml = newPart.OriginalComicInfoXml,
                    PageNames = partPageNames.ToList(),
                    StartPageIndex = start,
                    EndPageIndex = end,
                    OriginalRelativePath = relativePartPath,
                    OriginalChapterId = newPart.OriginalChapterId,
                    ContentHash = partFacts.ContentHash,
                    OperationId = string.Empty,
                }
            );
            consumedPaths.Add(normalizedPartPath);
        }

        string baseChapterNumber = ChapterNumberHelper.TryGetBaseChapterNumber(
            ChapterNumberHelper.ExtractChapterNumber(existingMergedChapter.FileName),
            out string extractedBase
        )
            ? extractedBase
            : "0";
        string operationId = Guid.NewGuid().ToString("N");
        var plannedMembersWithOp = plannedMembers.Select(member => member).ToList();
        var plan = new ChapterMergePlan
        {
            BaseChapterNumber = baseChapterNumber,
            BaseNumber = ChapterNumberHelper.TryParseChapterNumber(
                baseChapterNumber,
                out decimal baseDecimal
            )
                ? baseDecimal
                : 0m,
            Action = ChapterMergePlanAction.ExtendExistingMerged,
            Members = plannedMembersWithOp,
            TargetChapterId = existingMergedChapter.Id,
            TargetFileName = Path.GetFileName(existingMergedFilePath),
            TargetRelativePath = targetRelativePath,
            TargetFullPath = existingMergedFilePath,
            TargetIsExistingMerged = true,
            ExistingMergedChapterId = existingMergedChapter.Id,
            TargetPreExistsOnDisk = true,
            ResultingOriginalParts = plannedParts
                .Select(part => ClonePartForOperation(part, operationId))
                .ToList(),
            ExpectedPageCount = expectedMergedPageNames.Count,
            ExpectedMergedPageNames = expectedMergedPageNames,
        };

        var request = new ChapterMergeWriteRequest
        {
            Plan = plan,
            OperationId = operationId,
            LibraryRoot = libraryRoot,
            LibraryId = library.Id,
            MangaId = existingMergedChapter.MangaId,
            TargetChapterId = existingMergedChapter.Id,
            TargetFullPath = existingMergedFilePath,
            TargetRelativePath = targetRelativePath,
            TargetFileName = plan.TargetFileName!,
            TargetMetadata = new ExtractedMetadata(
                existingMergedChapter.Manga?.PrimaryTitle ?? string.Empty,
                Path.GetFileNameWithoutExtension(existingMergedChapter.FileName),
                baseChapterNumber
            ).CheckAndCorrect(),
            Session = mergeLibrarySession,
            FileSystem = fileSystem,
            RequestUpscaled = false,
            ClearUpscaled = false,
            WriteMetadata = false,
            AdditionalConsumedFiles = [],
            AdditionalConsumedUpscaledFiles = [],
        };

        ChapterMergeWriteResult writeResult = await ChapterMergeJournaledWriter.WriteAsync(
            request,
            metadataHandlingService,
            logger,
            cancellationToken
        );

        // Legacy append primitive publishes before the caller's database save and returns consumed
        // paths for the caller to delete after that save. Remove the merge journal/backup here so a
        // later planner recovery cannot roll back a target whose legacy rows carry no operation id.
        // This cleanup is best-effort only: a crash between the caller's save and this removal can
        // leave a backup/journal for a target whose legacy rows carry no operation id, which planner
        // recovery will refuse rather than guess. The guarded journaled planner path is the
        // production flow; this legacy append path is deliberately not crash-safe.
        try
        {
            if (
                !string.IsNullOrWhiteSpace(writeResult.BackupPath)
                && File.Exists(writeResult.BackupPath)
            )
            {
                File.Delete(writeResult.BackupPath);
            }

            if (
                !string.IsNullOrWhiteSpace(writeResult.UpscaledBackupPath)
                && File.Exists(writeResult.UpscaledBackupPath)
            )
            {
                File.Delete(writeResult.UpscaledBackupPath);
            }

            ChapterMergeJournal.Delete(writeResult.JournalPath);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Could not remove legacy merge journal/backup for '{TargetPath}'.",
                existingMergedFilePath
            );
        }

        return consumedPaths;
    }

    private static bool IsEntryPresent(string path)
    {
        try
        {
            return File.Exists(path) || new FileInfo(path).LinkTarget is not null;
        }
        catch
        {
            return false;
        }
    }

    private async Task HandleUpscaledChapterAdditionAsync(
        List<Chapter> newChapterParts,
        MergeInfo mergeInfo,
        Library library,
        string seriesLibraryPath,
        Chapter existingMergedChapter,
        OriginalArchiveIndex protectedOriginals,
        List<string> deferredUpscaledPartDeletions,
        CancellationToken cancellationToken
    )
    {
        if (string.IsNullOrEmpty(library.UpscaledLibraryPath))
        {
            return; // No upscaled library configured
        }

        ArchiveDecision rootDecision = await ArchiveFileSafety.EvaluateLibraryRootAliasesAsync(
            library.NotUpscaledLibraryPath,
            library.UpscaledLibraryPath,
            logger,
            cancellationToken
        );
        if (rootDecision.Action != ArchiveMutationDecision.Proceed)
        {
            logger.LogError(
                "Refusing to add upscaled chapter parts for base number {BaseNumber} in library {LibraryId}: {Reason}. The upscaled parts and originals were preserved.",
                mergeInfo.BaseChapterNumber,
                library.Id,
                rootDecision.Reason
            );
            return;
        }

        // The merged chapter's upscaled archive is at its row's path, and the directory the addition
        // writes into has to be the directory that file is in.
        string upscaledSeriesPath = ChapterArchivePath.DirectoryIn(
            existingMergedChapter,
            library.UpscaledLibraryPath
        );

        string existingUpscaledMergedFile = ChapterArchivePath.In(
            existingMergedChapter,
            library.UpscaledLibraryPath
        );

        if (!File.Exists(existingUpscaledMergedFile))
        {
            logger.LogDebug(
                "No existing upscaled merged file found at {FilePath}, skipping upscaled addition",
                existingUpscaledMergedFile
            );
            return;
        }

        // Check if upscaled versions exist for all new parts
        var upscaledNewParts = new List<FoundChapter>();
        bool allPartsHaveUpscaledVersions = true;
        Dictionary<string, string> newPartRelativePaths = CapturePartRelativePaths(newChapterParts);

        foreach (OriginalChapterPart newPart in mergeInfo.OriginalParts)
        {
            string upscaledPartFilePath = newPartRelativePaths.TryGetValue(
                newPart.FileName,
                out string? partRelativePath
            )
                ? ChapterArchivePath.In(library.UpscaledLibraryPath, partRelativePath)
                : Path.Combine(upscaledSeriesPath, newPart.FileName);

            if (File.Exists(upscaledPartFilePath))
            {
                upscaledNewParts.Add(
                    new FoundChapter(
                        newPart.FileName,
                        Path.GetRelativePath(library.UpscaledLibraryPath, upscaledPartFilePath),
                        ChapterStorageType.Cbz,
                        newPart.Metadata
                    )
                );
            }
            else
            {
                allPartsHaveUpscaledVersions = false;
                break;
            }
        }

        if (!allPartsHaveUpscaledVersions)
        {
            logger.LogDebug(
                "Not all new parts have upscaled versions for base number {BaseNumber}, skipping upscaled addition",
                mergeInfo.BaseChapterNumber
            );
            return;
        }

        try
        {
            // Add the upscaled parts to the existing upscaled merged file
            List<string> consumedUpscaledPartPaths = await AddPartsToExistingMergedChapterAsync(
                existingMergedChapter,
                mergeInfo.OriginalParts,
                library,
                upscaled: true,
                upscaledSeriesPath,
                protectedOriginals,
                cancellationToken
            );

            if (library.UpscaledLibraryPath is not null)
            {
                foreach (string consumedUpscaledPartPath in consumedUpscaledPartPaths)
                {
                    if (
                        ChapterArchivePath.TryResolveForMutation(
                            library.UpscaledLibraryPath,
                            Path.GetRelativePath(
                                library.UpscaledLibraryPath,
                                consumedUpscaledPartPath
                            ),
                            out string validatedPath,
                            out _
                        )
                    )
                    {
                        deferredUpscaledPartDeletions.Add(validatedPath);
                    }
                }
            }

            logger.LogInformation(
                "Successfully added {PartCount} new upscaled parts to existing upscaled merged chapter {BaseNumber}",
                upscaledNewParts.Count,
                mergeInfo.BaseChapterNumber
            );
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Failed to add upscaled parts to existing upscaled merged chapter {BaseNumber}",
                mergeInfo.BaseChapterNumber
            );
        }
    }

    /// <summary>
    /// Handles upscaling for an existing merged chapter when new parts are added to it.
    /// This marks the chapter as not upscaled and queues a new upscale task if needed.
    /// </summary>
    private async Task HandleExistingMergedChapterUpscalingAsync(
        Chapter existingMergedChapter,
        Library library,
        List<string> deferredUpscaledPartDeletions,
        CancellationToken cancellationToken
    )
    {
        if (string.IsNullOrEmpty(library.UpscaledLibraryPath) || library.UpscalerProfile is null)
        {
            return;
        }

        ArchiveDecision rootDecision = await ArchiveFileSafety.EvaluateLibraryRootAliasesAsync(
            library.NotUpscaledLibraryPath,
            library.UpscaledLibraryPath,
            logger,
            cancellationToken
        );
        if (rootDecision.Action != ArchiveMutationDecision.Proceed)
        {
            logger.LogError(
                "Refusing to update upscaled merging state for chapter {ChapterId}: {Reason}. No upscaled file was deleted and no task state was changed.",
                existingMergedChapter.Id,
                rootDecision.Reason
            );
            return;
        }

        // Load necessary references
        await dbContext
            .Entry(existingMergedChapter)
            .Reference(c => c.Manga)
            .LoadAsync(cancellationToken);
        await dbContext
            .Entry(existingMergedChapter.Manga)
            .Reference(m => m.Library)
            .LoadAsync(cancellationToken);
        await dbContext
            .Entry(existingMergedChapter.Manga.Library)
            .Reference(l => l.UpscalerProfile)
            .LoadAsync(cancellationToken);

        // Check if the manga should be upscaled
        bool shouldUpscale =
            (
                existingMergedChapter.Manga.ShouldUpscale
                ?? existingMergedChapter.Manga.Library.UpscaleOnIngest
            )
            && existingMergedChapter.Manga.Library.UpscalerProfile != null;

        if (!shouldUpscale)
        {
            logger.LogDebug(
                "Upscaling not needed for existing merged chapter {FileName} - upscaling disabled",
                existingMergedChapter.FileName
            );
            return;
        }

        // Cancel any existing upscale tasks for this chapter
        List<PersistedTask> existingTasks = await PersistedTaskQueries
            .ForTaskTypeAndChapter<UpscaleTask>(dbContext, existingMergedChapter.Id)
            .ToListAsync(cancellationToken);

        foreach (PersistedTask task in existingTasks)
        {
            // Removal policy: a Processing row is owned by its processor and must not be deleted
            // out from under it (RemoveTaskAsync refuses it); a Pending row goes through the
            // race-safe conditional cancel so a concurrent claim wins instead of losing its task;
            // terminal rows are cleaned up directly.
            if (task.Status == PersistedTaskStatus.Processing)
            {
                logger.LogWarning(
                    "Upscale task {TaskId} for merged chapter {ChapterId} is processing; leaving it to finish instead of removing it, due to new parts addition",
                    task.Id,
                    existingMergedChapter.Id
                );
                continue;
            }

            if (task.Status == PersistedTaskStatus.Pending)
            {
                PendingCancelOutcome outcome = await taskQueue.TryCancelPendingAsync(task.Id);
                if (outcome == PendingCancelOutcome.Removed)
                {
                    logger.LogDebug(
                        "Canceled existing pending upscale task {TaskId} for merged chapter {ChapterId} due to new parts addition",
                        task.Id,
                        existingMergedChapter.Id
                    );
                }
                else
                {
                    logger.LogWarning(
                        "Could not cancel pending upscale task {TaskId} for merged chapter {ChapterId} due to new parts addition ({Outcome})",
                        task.Id,
                        existingMergedChapter.Id,
                        outcome
                    );
                }

                continue;
            }

            await taskQueue.RemoveTaskAsync(task);
            logger.LogDebug(
                "Canceled existing upscale task for merged chapter {ChapterId} due to new parts addition",
                existingMergedChapter.Id
            );
        }

        // Mark the chapter as not upscaled since new parts were added
        existingMergedChapter.IsUpscaled = false;

        // The transition to non-upscaled must not leave stale per-page rows or sync state behind:
        // they described the upscaled archive that is about to be replaced. Removing them as
        // tracked deletes commits them in the caller's same SaveChanges as the flag update, so a
        // failed save leaves the rows (and the flag) intact and consistent.
        List<ChapterPageUpscale> stalePageRows = await dbContext
            .ChapterPageUpscales.Where(row => row.ChapterPage.ChapterId == existingMergedChapter.Id)
            .ToListAsync(cancellationToken);
        if (stalePageRows.Count > 0)
        {
            dbContext.ChapterPageUpscales.RemoveRange(stalePageRows);
        }

        List<ChapterUpscaleSyncState> staleSyncStates = await dbContext
            .ChapterUpscaleSyncStates.Where(state => state.ChapterId == existingMergedChapter.Id)
            .ToListAsync(cancellationToken);
        if (staleSyncStates.Count > 0)
        {
            dbContext.ChapterUpscaleSyncStates.RemoveRange(staleSyncStates);
        }

        // Remove any existing upscaled version since it's now outdated
        string upscaledChapterPath = ChapterArchivePath.In(
            existingMergedChapter,
            library.UpscaledLibraryPath
        );

        if (File.Exists(upscaledChapterPath))
        {
            if (
                ChapterArchivePath.TryResolveForMutation(
                    existingMergedChapter,
                    library.UpscaledLibraryPath,
                    out string validatedUpscaledPath,
                    out string upscaledPathError
                )
            )
            {
                // Delete only after the outer SaveChangesAsync succeeds; a failed save leaves the
                // outdated upscaled version intact and recoverable.
                deferredUpscaledPartDeletions.Add(validatedUpscaledPath);
                logger.LogInformation(
                    "Queued removal of outdated upscaled version of merged chapter {FileName} due to new parts addition",
                    existingMergedChapter.FileName
                );
            }
            else
            {
                logger.LogWarning(
                    "Preserved outdated upscaled version of merged chapter {FileName} at {UpscaledPath}: {Error}",
                    existingMergedChapter.FileName,
                    upscaledChapterPath,
                    upscaledPathError
                );
            }
        }

        // Check if strip detection is needed for the merged chapter
        if (library.StripDetectionMode != StripDetectionMode.None)
        {
            bool needsSplitDetection =
                await splitProcessingCoordinator.EnqueueDetectionIfPlausibleAsync(
                    existingMergedChapter.Id,
                    dbContext,
                    cancellationToken
                );

            if (needsSplitDetection)
            {
                logger.LogInformation(
                    "Queued split detection for existing merged chapter {FileName} (Chapter ID: {ChapterId}) instead of immediate upscaling",
                    existingMergedChapter.FileName,
                    existingMergedChapter.Id
                );
                return;
            }
        }

        // Queue a new upscale task for the updated merged chapter
        var effectiveProfile = existingMergedChapter.UpscalerProfile
            ?? existingMergedChapter.Manga?.EffectiveUpscalerProfile
            ?? throw new InvalidOperationException(
                $"Chapter {existingMergedChapter.Id} does not have an effective upscaler profile."
            );
        await taskScheduler.EnqueueUpscaleJobAsync(
            existingMergedChapter.Id,
            effectiveProfile.Id,
            updateIfProfileNew: false,
            friendlyEntryName: existingMergedChapter.FileName,
            origin: "ChapterMerge",
            cancellationToken: cancellationToken
        );

        logger.LogInformation(
            "Queued new upscale task for existing merged chapter {FileName} (Chapter ID: {ChapterId}) after adding new parts",
            existingMergedChapter.FileName,
            existingMergedChapter.Id
        );
    }

    private static bool IsImageFile(string fileName) =>
        ImageConstants.IsSupportedImageFileName(fileName);

    #region Helper Methods for Code Deduplication

    /// <summary>
    /// Loads necessary Entity Framework references for chapters and their manga/library.
    /// </summary>
    private async Task LoadChapterReferencesAsync(
        List<Chapter> chapters,
        CancellationToken cancellationToken
    )
    {
        foreach (Chapter chapter in chapters)
        {
            if (!dbContext.Entry(chapter).Reference(c => c.Manga).IsLoaded)
            {
                await dbContext.Entry(chapter).Reference(c => c.Manga).LoadAsync(cancellationToken);
            }
        }

        // Load library and chapters collection reference for the first chapter's manga (all chapters should be from same manga)
        if (chapters.Any())
        {
            Manga manga = chapters.First().Manga;
            if (!dbContext.Entry(manga).Reference(m => m.Library).IsLoaded)
            {
                await dbContext.Entry(manga).Reference(m => m.Library).LoadAsync(cancellationToken);
            }

            // **CRITICAL FIX**: Load the Manga.Chapters collection so we have access to all chapters
            if (!dbContext.Entry(manga).Collection(m => m.Chapters).IsLoaded)
            {
                await dbContext
                    .Entry(manga)
                    .Collection(m => m.Chapters)
                    .LoadAsync(cancellationToken);
                logger.LogDebug(
                    "LoadChapterReferencesAsync: Loaded {ChapterCount} chapters for manga {MangaId}",
                    manga.Chapters.Count,
                    manga.Id
                );
            }
        }
    }

    /// <summary>
    /// Converts Chapter entities to FoundChapter objects for processing.
    /// </summary>
    private async Task<List<FoundChapter>> ConvertChaptersToFoundChapters(List<Chapter> chapters)
    {
        List<FoundChapter> foundChapters = new(chapters.Count);
        foreach (Chapter chapter in chapters)
        {
            ExtractedMetadata metadata = await GetChapterMetadata(chapter);
            foundChapters.Add(
                new FoundChapter(
                    chapter.FileName,
                    Path.GetFileName(chapter.RelativePath),
                    ChapterStorageType.Cbz,
                    metadata
                )
            );
        }

        return foundChapters;
    }

    /// <summary>
    /// Builds the series library path for a manga.
    /// </summary>
    private static string BuildSeriesLibraryPath(Library library, string mangaTitle)
    {
        return ChapterArchivePath.SeriesDirectory(library.NotUpscaledLibraryPath, mangaTitle);
    }

    /// <summary>
    /// Creates a function to check if a chapter number represents the latest chapter.
    /// </summary>
    private static Func<string, bool> CreateLatestChapterChecker(
        HashSet<string> allChapterNumbers,
        bool includeLatestChapters
    )
    {
        return baseNumber =>
            !includeLatestChapters && IsLatestChapterStatic(baseNumber, allChapterNumbers);
    }

    /// <summary>
    /// Static version of IsLatestChapter for use in delegates.
    /// </summary>
    private static bool IsLatestChapterStatic(string baseNumber, HashSet<string> allChapterNumbers)
    {
        if (!ChapterNumberHelper.TryParseChapterNumber(baseNumber, out decimal baseNum))
            return false;

        return ChapterNumberHelper.IsLatestChapterBase(Math.Floor(baseNum), allChapterNumbers);
    }

    /// <summary>
    /// Processes a single merge group with common merge operations.
    /// </summary>
    private async Task ProcessSingleMergeGroupAsync(
        MergeInfo mergeInfo,
        List<Chapter> originalChapters,
        Library library,
        string seriesLibraryPath,
        OriginalArchiveIndex protectedOriginals,
        List<PendingOriginalPartDeletion> pendingOriginalPartDeletions,
        List<string> pendingUpscaledPartDeletions,
        CancellationToken cancellationToken
    )
    {
        // Check upscale compatibility
        UpscaleCompatibilityResult compatibility =
            await upscaleTaskManager.CheckUpscaleCompatibilityForMergeAsync(
                originalChapters,
                cancellationToken
            );

        if (!compatibility.CanMerge)
        {
            logger.LogInformation(
                "Skipping merge of chapter parts for {MergedFileName}: {Reason}",
                mergeInfo.MergedChapter.FileName,
                compatibility.Reason
            );
            return;
        }

        // Snapshot the parts' stored paths and owner identities before the merge rewrites the
        // primary row (FileName/RelativePath are mutated by UpdateDatabaseForMergeAsync).
        Dictionary<string, string> partRelativePaths = CapturePartRelativePaths(originalChapters);
        IReadOnlyDictionary<string, int> ownerChapterIds = BuildOwnerChapterIds(originalChapters);

        if (
            !ValidateOriginalPartsAgainstIndex(
                originalChapters,
                partRelativePaths,
                library,
                protectedOriginals,
                "merge chapter parts"
            )
        )
        {
            return;
        }

        // Handle merging of upscaled versions if they exist
        UpscaledMergeResult upscaledMergeResult = await HandleUpscaledChapterMergingAsync(
            originalChapters,
            mergeInfo,
            library,
            seriesLibraryPath,
            partRelativePaths,
            pendingUpscaledPartDeletions,
            protectedOriginals,
            cancellationToken
        );

        // Update database records to reflect the merge
        await UpdateDatabaseForMergeAsync(mergeInfo, originalChapters, cancellationToken);

        // Handle upscale task management with information about partial merging. This cancels any
        // in-flight apply for a part, so it must run before the part files are deleted: a cancelled
        // apply observes its token before swapping its replacement in (see SplitApplicationService),
        // and deleting first would let a still-running apply recreate the file the merge just removed.
        // The deletes themselves are deferred until the caller's SaveChangesAsync succeeds.
        await upscaleTaskManager.HandleUpscaleTaskManagementAsync(
            originalChapters,
            mergeInfo,
            library,
            upscaledMergeResult,
            cancellationToken
        );

        pendingOriginalPartDeletions.Add(
            new PendingOriginalPartDeletion(mergeInfo, partRelativePaths, ownerChapterIds)
        );
    }

    #region Planner-driven journaled merge flows

    private sealed record FreshMergeRows(
        Manga Manga,
        List<Chapter> Chapters,
        List<MergedChapterInfo> MergedInfos
    );

    /// <summary>
    ///     One plan staged outside the library mutation gate, awaiting its under-gate publish.
    /// </summary>
    private sealed record StagedPlanWrite(
        ChapterMergePlan Plan,
        ChapterMergeWriteRequest Request,
        IReadOnlyList<string> ChapterWritePaths,
        ChapterMergeJournaledWriter.StagedWrite Staged
    );

    private sealed record ChapterMergeJournaledExecutionOptions(
        IReadOnlyList<string> AdditionalSourceRoots,
        bool AllowNewTargetChapterRow,
        bool ManageUpscaleTasks
    )
    {
        public static ChapterMergeJournaledExecutionOptions PlannedDefault { get; } =
            new([], AllowNewTargetChapterRow: false, ManageUpscaleTasks: true);
    }

    private async Task ProcessExistingChapterPartsForMergingWithPlannerAsync(
        Manga manga,
        CancellationToken cancellationToken
    )
    {
        try
        {
            if (manga is null)
            {
                return;
            }

            Library? library = await LoadLibraryForMangaAsync(manga, cancellationToken);
            if (library is null)
            {
                logger.LogError(
                    "Refusing to merge existing chapter parts: the library for series {SeriesTitle} is unavailable.",
                    manga.PrimaryTitle
                );
                return;
            }

            bool shouldMerge = manga.MergeChapterParts ?? library.MergeChapterParts;
            if (!shouldMerge)
            {
                return;
            }

            if (
                !await TryValidateLibraryRootsForMutationAsync(
                    library,
                    "merge existing chapter parts",
                    cancellationToken
                )
            )
            {
                return;
            }

            LibraryMutationSession? session = await AcquireMergeSessionAndRecoverAsync(
                library,
                "merge existing chapter parts",
                cancellationToken
            );
            if (session is null)
            {
                return;
            }

            LibraryMutationSession releasedSession = session;
            FreshMergeRows? plannedRows = null;
            var facts = new Dictionary<string, ChapterMergeFileFacts>(StringComparer.Ordinal);
            List<ChapterMergePlan> actionable = [];
            await using (session)
            {
                FreshMergeRows? rows = await LoadFreshMergeRowsAsync(
                    manga.Id,
                    manga,
                    cancellationToken
                );
                if (rows is null)
                {
                    return;
                }

                library = rows.Manga.Library;
                if (!(rows.Manga.MergeChapterParts ?? library.MergeChapterParts))
                {
                    return;
                }

                var fullProbedKeys = new HashSet<string>(StringComparer.Ordinal);
                List<Chapter> probeChapters = SelectProbeChapters(rows.Chapters, rows.MergedInfos);
                await ProbeChapterFactsLightIntoAsync(
                    library,
                    probeChapters,
                    facts,
                    cancellationToken
                );

                for (int pass = 0; pass < 8; pass++)
                {
                    (_, actionable) = await BuildExistingActionablePlansAsync(
                        rows,
                        rows.Chapters,
                        facts,
                        pass == 0 ? ChapterMergeProbeMode.Light : ChapterMergeProbeMode.Full,
                        fullProbedKeys,
                        cancellationToken
                    );
                    if (actionable.Count == 0)
                    {
                        return;
                    }

                    bool probed = await ProbeFullPlanFactsAsync(
                        library,
                        actionable,
                        rows.Chapters,
                        ingestCandidates: null,
                        normalizedIngestRoots: null,
                        facts,
                        fullProbedKeys,
                        cancellationToken
                    );
                    if (!probed && pass > 0)
                    {
                        break;
                    }
                }

                if (actionable.Count == 0)
                {
                    return;
                }

                plannedRows = rows;
            }

            if (plannedRows is null)
            {
                return;
            }

            // The planning session is released before staging: the packed archives are built
            // under the chapter write gate only and the library mutation gate is reacquired for
            // the under-gate validation and publish phase.
            await ExecuteJournaledPlansAsync(
                library,
                plannedRows,
                facts,
                actionable,
                publishSessionCancellation =>
                    AcquirePublishSessionAsync(
                        releasedSession,
                        innerCancellation =>
                            AcquireMergeSessionAndRecoverAsync(
                                library,
                                "merge existing chapter parts",
                                innerCancellation
                            ),
                        publishSessionCancellation
                    ),
                cancellationToken
            );
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Error during planner-driven chapter part merging for series {SeriesTitle}",
                manga?.PrimaryTitle
            );
        }
    }

    private async Task<(
        ChapterMergePlanResult Result,
        List<ChapterMergePlan> Actionable
    )> BuildExistingActionablePlansAsync(
        FreshMergeRows rows,
        IReadOnlyList<Chapter> candidates,
        Dictionary<string, ChapterMergeFileFacts> facts,
        ChapterMergeProbeMode probeMode,
        ISet<string> fullProbedKeys,
        CancellationToken cancellationToken
    )
    {
        var options = new ChapterMergeOptions
        {
            IncludeLatestChapters = false,
            ValidateExistingPageMetadata = true,
        };
        ChapterMergePlanResult planResult = await PlanWithTargetFactsAsync(
            rows,
            candidates,
            rows.MergedInfos,
            options,
            facts,
            cancellationToken,
            probeMode: probeMode,
            fullProbedKeys: fullProbedKeys
        );

        foreach (ChapterMergeConflict conflict in planResult.Conflicts)
        {
            logger.LogWarning(
                "Merge plan conflict for series {SeriesTitle} ({Kind}): {Reason}",
                rows.Manga.PrimaryTitle,
                conflict.Kind,
                conflict.Reason
            );
        }

        List<ChapterMergePlan> actionable = planResult
            .Plans.Where(plan =>
                plan.Action
                    is ChapterMergePlanAction.CreateNewMerge
                        or ChapterMergePlanAction.ExtendExistingMerged
                        or ChapterMergePlanAction.RebuildExistingMerged
            )
            .ToList();

        // Additions to an existing merged row are continuation of an already-approved merge;
        // they are not blocked by the "latest chapter" rule that protects new part groups.
        HashSet<string> existingMergedBases = rows
            .MergedInfos.Select(info =>
                ChapterNumberHelper.TryGetBaseChapterNumber(
                    info.MergedChapterNumber,
                    out string baseNumber
                )
                    ? baseNumber
                    : null
            )
            .Where(baseNumber => baseNumber is not null)
            .Cast<string>()
            .ToHashSet(StringComparer.Ordinal);
        HashSet<string> latestExistingBases = planResult
            .Plans.Where(plan =>
                plan.Action == ChapterMergePlanAction.None
                && plan.Reasons.Contains("latest_chapter_excluded", StringComparer.Ordinal)
                && existingMergedBases.Contains(plan.BaseChapterNumber)
            )
            .Select(plan => plan.BaseChapterNumber)
            .ToHashSet(StringComparer.Ordinal);
        if (latestExistingBases.Count > 0)
        {
            var latestOptions = new ChapterMergeOptions
            {
                IncludeLatestChapters = true,
                ValidateExistingPageMetadata = true,
            };
            ChapterMergePlanResult latestPlanResult = await PlanWithTargetFactsAsync(
                rows,
                candidates,
                rows.MergedInfos,
                latestOptions,
                facts,
                cancellationToken,
                probeMode: probeMode,
                fullProbedKeys: fullProbedKeys
            );
            foreach (ChapterMergePlan latestPlan in latestPlanResult.Plans)
            {
                if (
                    latestExistingBases.Contains(latestPlan.BaseChapterNumber)
                    && latestPlan.Action
                        is ChapterMergePlanAction.ExtendExistingMerged
                            or ChapterMergePlanAction.RebuildExistingMerged
                    && !actionable.Any(plan =>
                        plan.BaseChapterNumber == latestPlan.BaseChapterNumber
                    )
                )
                {
                    actionable.Add(latestPlan);
                }
            }
        }

        return (planResult, actionable);
    }

    /// <summary>
    ///     Planner-driven, journaled merge for parts discovered during ingest. The candidates have no
    ///     library chapter row yet; installed stored chapters and merged rows of the same manga are
    ///     included in the snapshot so ingest-time merges share the coordinator's ordering, stored
    ///     path and conflict semantics. One held library mutation session covers the library roots
    ///     and the ingest roots, pending merge journals are recovered under that gate, and consumed
    ///     ingest inputs are deleted only by post-commit journal recovery.
    /// </summary>
    public async Task<ChapterMergeIngestMergeResult> MergeIngestedChapterPartsAsync(
        Library library,
        Manga manga,
        IReadOnlyList<ChapterMergeIngestCandidate> candidates,
        IReadOnlyCollection<string> ingestRoots,
        CancellationToken cancellationToken = default
    )
    {
        if (candidates.Count == 0)
        {
            return ChapterMergeIngestMergeResult.Empty;
        }

        // Folder-stored candidates are converted and placed by the ingest pipeline; the merge
        // writer only publishes archives and cannot consume a directory, so they stay off the
        // merge path instead of being classified as missing sources and filtered out.
        List<ChapterMergeIngestCandidate> mergeableCandidates = candidates
            .Where(candidate => candidate.StorageType != ChapterStorageType.Folder)
            .ToList();
        if (mergeableCandidates.Count == 0)
        {
            return ChapterMergeIngestMergeResult.Empty;
        }

        var handled = new HashSet<string>(StringComparer.Ordinal);
        IReadOnlyList<ChapterMergeConflict> conflicts = [];
        bool executionAttempted = false;
        try
        {
            if (library is null || manga is null)
            {
                logger.LogError(
                    "Refusing to merge ingested chapter parts: the library or manga is unavailable. All input parts were preserved."
                );
                return ChapterMergeIngestMergeResult.Empty;
            }

            List<string?> configuredIngestRoots = library
                .IngestPaths.Select(path => (string?)path.Path)
                .ToList();
            if (configuredIngestRoots.Any(root => string.IsNullOrWhiteSpace(root)))
            {
                logger.LogError(
                    "Refusing to merge ingested chapter parts for series {SeriesTitle}: the library has a blank configured ingest path. All input parts were preserved.",
                    manga.PrimaryTitle
                );
                return ChapterMergeIngestMergeResult.Empty;
            }

            IEnumerable<string?> candidateIngestRoots = ingestRoots
                .Cast<string?>()
                .Concat(configuredIngestRoots);

            if (
                !ChapterMergeRootRules.TryValidateIngestRootsAgainstLibraryRoots(
                    candidateIngestRoots,
                    library.NotUpscaledLibraryPath,
                    library.UpscaledLibraryPath,
                    out string ingestRootError
                )
            )
            {
                logger.LogError(
                    "Refusing to merge ingested chapter parts for series {SeriesTitle}: {Reason}. All input parts were preserved.",
                    manga.PrimaryTitle,
                    ingestRootError
                );
                return ChapterMergeIngestMergeResult.Empty;
            }

            if (
                !await TryValidateLibraryRootsForMutationAsync(
                    library,
                    "merge ingested chapter parts",
                    cancellationToken
                )
            )
            {
                return ChapterMergeIngestMergeResult.Empty;
            }

            if (ChapterMergeRootRules.ContainsVolumeRoot(ingestRoots))
            {
                logger.LogError(
                    "Refusing to merge ingested chapter parts for series {SeriesTitle}: an ingest root is a filesystem/volume root, which is never accepted as a merge source root. All input parts were preserved.",
                    manga.PrimaryTitle
                );
                return ChapterMergeIngestMergeResult.Empty;
            }

            List<string> normalizedIngestRoots = NormalizeAdditionalRoots(ingestRoots);
            List<ChapterMergeChapter> ingestChapters = BuildIngestChapters(mergeableCandidates);

            FreshMergeRows? preRows = await LoadFreshMergeRowsAsync(
                manga.Id,
                manga,
                cancellationToken
            );
            if (preRows is null)
            {
                logger.LogError(
                    "Refusing to merge ingested chapter parts for series {SeriesTitle}: no current manga rows could be loaded. All input parts were preserved.",
                    manga.PrimaryTitle
                );
                return ChapterMergeIngestMergeResult.Empty;
            }

            Library effectiveLibrary = preRows.Manga.Library ?? library;
            var preFacts = new Dictionary<string, ChapterMergeFileFacts>(StringComparer.Ordinal);
            await ProbeIngestFactsLightIntoAsync(
                effectiveLibrary,
                preRows.Chapters,
                preRows.MergedInfos,
                mergeableCandidates,
                ingestChapters,
                normalizedIngestRoots,
                preFacts,
                cancellationToken
            );
            var options = new ChapterMergeOptions
            {
                IncludeLatestChapters = false,
                ValidateExistingPageMetadata = true,
            };
            ChapterMergePlanResult prePlan = await PlanWithTargetFactsAsync(
                preRows,
                preRows.Chapters,
                preRows.MergedInfos,
                options,
                preFacts,
                cancellationToken,
                ingestChapters,
                probeMode: ChapterMergeProbeMode.Light
            );
            LogMergePlanConflicts(prePlan.Conflicts, preRows.Manga.PrimaryTitle);
            handled = CollectHandledCandidatePaths(prePlan, mergeableCandidates);
            conflicts = prePlan.Conflicts;
            bool preActionable = prePlan.Plans.Any(IsActionableMergePlan);
            bool journalsPending = HasPendingMergeJournals(effectiveLibrary);
            if (!preActionable && !journalsPending)
            {
                return new ChapterMergeIngestMergeResult([], handled, conflicts, false);
            }

            string?[] journalScanRoots = ChapterMergeLibraryMutation.Roots(effectiveLibrary);
            List<string?> sessionRoots = BuildIngestSessionRoots(
                effectiveLibrary,
                normalizedIngestRoots
            );
            if (journalsPending)
            {
                IReadOnlyList<string> pendingAdditionalRoots =
                    await ChapterMergePendingRecovery.ReadPendingJournalAdditionalRootsAsync(
                        dbContext,
                        effectiveLibrary,
                        journalScanRoots,
                        cancellationToken
                    );
                sessionRoots = ChapterMergePendingRecovery
                    .CombineRoots(sessionRoots, pendingAdditionalRoots)
                    .ToList();
            }

            LibraryMutationSession? session = await AcquireSessionAndRecoverJournalsAsync(
                effectiveLibrary,
                journalScanRoots,
                sessionRoots.ToArray(),
                journalsPending,
                (requiredRoots, ct) =>
                    LoadFreshIngestMergeIndexAsync(effectiveLibrary, requiredRoots, ct),
                "merge ingested chapter parts",
                cancellationToken
            );
            if (session is null)
            {
                logger.LogError(
                    "Refusing to merge ingested chapter parts for series {SeriesTitle}: no complete fresh original archive index is available under the library mutation gate. All input parts were preserved.",
                    preRows.Manga.PrimaryTitle
                );
                return new ChapterMergeIngestMergeResult([], handled, conflicts, false);
            }

            LibraryMutationSession releasedSession = session;
            FreshMergeRows? plannedRows = null;
            Library freshLibrary = effectiveLibrary;
            var facts = new Dictionary<string, ChapterMergeFileFacts>(StringComparer.Ordinal);
            List<ChapterMergePlan> actionable = [];
            await using (session)
            {
                FreshMergeRows? rows = await LoadFreshMergeRowsAsync(
                    manga.Id,
                    manga,
                    cancellationToken
                );
                if (rows is null)
                {
                    logger.LogError(
                        "Refusing to merge ingested chapter parts for series {SeriesTitle}: no current manga rows could be loaded under the library mutation gate. All input parts were preserved.",
                        manga.PrimaryTitle
                    );
                    return new ChapterMergeIngestMergeResult([], handled, conflicts, false);
                }

                freshLibrary = rows.Manga.Library ?? effectiveLibrary;
                var fullProbedKeys = new HashSet<string>(StringComparer.Ordinal);
                await ProbeIngestFactsLightIntoAsync(
                    freshLibrary,
                    rows.Chapters,
                    rows.MergedInfos,
                    mergeableCandidates,
                    ingestChapters,
                    normalizedIngestRoots,
                    facts,
                    cancellationToken
                );
                ChapterMergePlanResult planResult = new();
                for (int pass = 0; pass < 8; pass++)
                {
                    planResult = await PlanWithTargetFactsAsync(
                        rows,
                        rows.Chapters,
                        rows.MergedInfos,
                        options,
                        facts,
                        cancellationToken,
                        ingestChapters,
                        probeMode: pass == 0
                            ? ChapterMergeProbeMode.Light
                            : ChapterMergeProbeMode.Full,
                        fullProbedKeys: fullProbedKeys
                    );
                    LogMergePlanConflicts(planResult.Conflicts, rows.Manga.PrimaryTitle);
                    handled = CollectHandledCandidatePaths(planResult, mergeableCandidates);
                    conflicts = planResult.Conflicts;
                    actionable = planResult.Plans.Where(IsActionableMergePlan).ToList();
                    if (actionable.Count == 0)
                    {
                        return new ChapterMergeIngestMergeResult([], handled, conflicts, false);
                    }

                    bool probed = await ProbeFullPlanFactsAsync(
                        freshLibrary,
                        actionable,
                        rows.Chapters,
                        mergeableCandidates,
                        normalizedIngestRoots,
                        facts,
                        fullProbedKeys,
                        cancellationToken
                    );
                    if (!probed && pass > 0)
                    {
                        break;
                    }
                }

                if (actionable.Count == 0)
                {
                    return new ChapterMergeIngestMergeResult([], handled, conflicts, false);
                }

                plannedRows = rows;
            }

            if (plannedRows is null)
            {
                return new ChapterMergeIngestMergeResult([], handled, conflicts, false);
            }

            // The planning session is released before staging: the packed archives are built
            // under the chapter write gate only and the library mutation gate is reacquired for
            // the under-gate validation and publish phase, covering the same library and ingest
            // roots and recovering any pending merge journal.
            Library publishLibrary = freshLibrary;
            LibraryMutationSession planningSession = releasedSession;
            executionAttempted = true;
            try
            {
                List<MergeInfo> merges = await ExecuteJournaledPlansAsync(
                    publishLibrary,
                    plannedRows,
                    facts,
                    actionable,
                    publishSessionCancellation =>
                        AcquirePublishSessionAsync(
                            planningSession,
                            innerCancellation =>
                                AcquireSessionAndRecoverJournalsAsync(
                                    publishLibrary,
                                    journalScanRoots,
                                    sessionRoots.ToArray(),
                                    journalsPending,
                                    (requiredRoots, ct) =>
                                        LoadFreshIngestMergeIndexAsync(
                                            publishLibrary,
                                            requiredRoots,
                                            ct
                                        ),
                                    "merge ingested chapter parts",
                                    innerCancellation
                                ),
                            publishSessionCancellation
                        ),
                    cancellationToken,
                    new ChapterMergeJournaledExecutionOptions(
                        normalizedIngestRoots,
                        AllowNewTargetChapterRow: true,
                        ManageUpscaleTasks: false
                    )
                );
                return new ChapterMergeIngestMergeResult(
                    merges,
                    handled,
                    conflicts,
                    executionAttempted
                );
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(
                    ex,
                    "Failed to merge ingested chapter parts for series {SeriesTitle}. All input parts were preserved.",
                    manga.PrimaryTitle
                );
                return new ChapterMergeIngestMergeResult(
                    [],
                    handled,
                    conflicts,
                    executionAttempted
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
                "Error during planner-driven merge of ingested chapter parts for series {SeriesTitle}. All input parts were preserved.",
                manga?.PrimaryTitle
            );
            return new ChapterMergeIngestMergeResult([], handled, conflicts, executionAttempted);
        }
    }

    private static bool IsActionableMergePlan(ChapterMergePlan plan) =>
        plan.Action
            is ChapterMergePlanAction.CreateNewMerge
                or ChapterMergePlanAction.ExtendExistingMerged
                or ChapterMergePlanAction.RebuildExistingMerged;

    private static List<ChapterMergeChapter> BuildIngestChapters(
        IReadOnlyList<ChapterMergeIngestCandidate> candidates
    ) =>
        candidates
            .Where(candidate => candidate.StorageType != ChapterStorageType.Folder)
            .Select(candidate => new ChapterMergeChapter
            {
                ChapterId = null,
                FileName = candidate.FileName,
                RelativePath = candidate.RelativePath,
                SourceFullPath = string.IsNullOrWhiteSpace(candidate.SourceFullPath)
                    ? null
                    : candidate.SourceFullPath,
                StorageType = candidate.StorageType,
                IsUpscaled = false,
                ChapterNumber = candidate.ChapterNumber,
                Metadata = candidate.Metadata,
            })
            .ToList();

    private static List<string> NormalizeAdditionalRoots(IEnumerable<string>? roots) =>
        ChapterMergeRootRules.NormalizeRoots(roots);

    private static List<string?> BuildIngestSessionRoots(
        Library library,
        IReadOnlyList<string> normalizedIngestRoots
    )
    {
        var roots = new List<string?>();
        foreach (
            string? root in ChapterMergeLibraryMutation
                .Roots(library)
                .Concat<string?>(normalizedIngestRoots)
        )
        {
            if (
                !ChapterMergeRootRules.TryNormalizeRoot(root, out string normalized)
                || roots.Any(existing =>
                    existing is not null && ArchiveFileSafety.RootsAreSame(existing, normalized)
                )
            )
            {
                continue;
            }

            roots.Add(normalized);
        }

        return roots;
    }

    private async Task<OriginalArchiveIndex> LoadFreshIngestMergeIndexAsync(
        Library library,
        IReadOnlyCollection<string?> requiredRoots,
        CancellationToken cancellationToken
    )
    {
        OriginalArchiveIndex loaded = await OriginalArchiveIndex.LoadForLibraryAsync(
            dbContext!,
            library,
            cancellationToken
        );
        if (loaded.GetMutationStaleReason() is not null)
        {
            return loaded;
        }

        if (LibraryMutationValidation.TryValidateVersionedSnapshot(loaded, requiredRoots, out _))
        {
            return loaded;
        }

        // Capture the current gate versions for the extra ingest roots while the caller holds
        // the library/ingest gate lease, sharing the complete entries loaded from the database
        // instead of rebuilding every entry. A null refresh (concurrent invalidation or empty
        // roots) keeps the full rebuild below, exactly as before.
        OriginalArchiveIndex? restamped = loaded.RefreshMutationVersionBaseline(requiredRoots);
        if (restamped is not null)
        {
            return restamped;
        }

        return OriginalArchiveIndex.FromEntries(
            loaded.Entries,
            isComplete: true,
            failureReason: null,
            libraryRoots: requiredRoots
        );
    }

    private static bool HasPendingMergeJournals(Library library) =>
        ChapterMergePendingRecovery.HasPendingJournals(ChapterMergeLibraryMutation.Roots(library));

    private enum ChapterMergeProbeMode
    {
        Light,
        Full,
    }

    private sealed record FullProbeFactRequest(
        string FullPath,
        string? RelativePath,
        bool IsTarget,
        string? FullPathAlias,
        bool IsUpscaled
    );

    /// <summary>
    ///     Fact-dictionary keying for one member source resolved by the planning probe: the
    ///     relative path the fact is stored under, the optional full-path alias (ingest candidate
    ///     source path) and the pre-resolved candidate full path for ingest members.
    /// </summary>
    private sealed record ChapterMergeMemberProbeKey(
        string RelativePath,
        string? FullPathAlias,
        string? ResolvedFullPath
    );

    /// <summary>
    ///     Historical probe order: member sources, target, target-row source, upscaled target,
    ///     upscaled member sources. The shared resolver enumerates roles in gate order; this keeps
    ///     the probe's fact-dictionary merge results identical to the pre-resolver enumeration.
    /// </summary>
    private static int ProbeRoleOrder(ChapterMergeArchiveRole role) =>
        role switch
        {
            ChapterMergeArchiveRole.MemberSource => 0,
            ChapterMergeArchiveRole.Target => 1,
            ChapterMergeArchiveRole.TargetRowSource => 2,
            ChapterMergeArchiveRole.UpscaledTarget => 3,
            ChapterMergeArchiveRole.UpscaledMemberSource => 4,
            _ => 5,
        };

    private static bool TryGetBaseNumber(string? chapterNumber, out decimal baseNumber)
    {
        baseNumber = 0m;
        if (!ChapterNumberHelper.TryParseChapterNumber(chapterNumber, out decimal number))
        {
            return false;
        }

        baseNumber = Math.Floor(number);
        return true;
    }

    private static bool TryGetChapterBaseNumber(Chapter chapter, out decimal baseNumber)
    {
        string? chapterNumber = ChapterNumberHelper.ExtractChapterNumber(chapter.FileName);
        return TryGetBaseNumber(chapterNumber, out baseNumber);
    }

    private static bool TryGetIngestBaseNumber(
        ChapterMergeChapter ingestChapter,
        out decimal baseNumber
    )
    {
        string? chapterNumber = !string.IsNullOrWhiteSpace(ingestChapter.ChapterNumber)
            ? ingestChapter.ChapterNumber
            : ChapterNumberHelper.ExtractChapterNumber(ingestChapter.FileName);
        return TryGetBaseNumber(chapterNumber, out baseNumber);
    }

    private static bool TryGetIngestCandidateBaseNumber(
        ChapterMergeIngestCandidate candidate,
        out decimal baseNumber
    )
    {
        string? chapterNumber = !string.IsNullOrWhiteSpace(candidate.ChapterNumber)
            ? candidate.ChapterNumber
            : ChapterNumberHelper.ExtractChapterNumber(candidate.FileName);
        return TryGetBaseNumber(chapterNumber, out baseNumber);
    }

    /// <summary>
    ///     Selects only chapter rows that can participate in a merge group for the candidate set
    ///     offered to the planner: rows sharing a base with at least one other parsed part, rows
    ///     whose base already has an existing merged row, and rows whose base matches an ingest
    ///     candidate. Unnumbered chapters and single-part bases with no existing merged row are
    ///     skipped without any file I/O.
    /// </summary>
    private static List<Chapter> SelectProbeChapters(
        IEnumerable<Chapter> chapters,
        IEnumerable<MergedChapterInfo>? mergedInfos,
        IEnumerable<ChapterMergeChapter>? ingestChapters = null
    )
    {
        List<Chapter> chapterList = chapters as List<Chapter> ?? chapters.ToList();
        var candidateBases = new HashSet<decimal>();
        foreach (MergedChapterInfo info in mergedInfos ?? [])
        {
            if (TryGetBaseNumber(info.MergedChapterNumber, out decimal mergedBase))
            {
                candidateBases.Add(mergedBase);
            }
        }

        foreach (ChapterMergeChapter ingest in ingestChapters ?? [])
        {
            if (TryGetIngestBaseNumber(ingest, out decimal ingestBase))
            {
                candidateBases.Add(ingestBase);
            }
        }

        var chapterBases = new decimal?[chapterList.Count];
        var baseCounts = new Dictionary<decimal, int>();
        for (int i = 0; i < chapterList.Count; i++)
        {
            if (!TryGetChapterBaseNumber(chapterList[i], out decimal chapterBase))
            {
                continue;
            }

            chapterBases[i] = chapterBase;
            baseCounts.TryGetValue(chapterBase, out int count);
            baseCounts[chapterBase] = count + 1;
        }

        var selected = new List<Chapter>();
        for (int i = 0; i < chapterList.Count; i++)
        {
            if (chapterBases[i] is not decimal chapterBase)
            {
                continue;
            }

            if (
                candidateBases.Contains(chapterBase)
                || (baseCounts.TryGetValue(chapterBase, out int count) && count >= 2)
            )
            {
                selected.Add(chapterList[i]);
            }
        }

        return selected;
    }

    private static string NormalizeFactRelative(string? relativePath) =>
        string.IsNullOrWhiteSpace(relativePath)
            ? string.Empty
            : relativePath.Replace('\\', '/').Trim('/');

    private static bool FactMatchesProbedPath(
        ChapterMergeFileFacts candidate,
        string normalizedRelative,
        string normalizedFull,
        bool hasFull
    )
    {
        string candidateFull = NormalizePathKey(candidate.FullPath);
        string candidateRelative = NormalizeFactRelative(candidate.RelativePath);
        if (hasFull)
        {
            if (candidateFull.Length > 0)
            {
                return string.Equals(candidateFull, normalizedFull, StringComparison.Ordinal);
            }

            return normalizedRelative.Length > 0
                && candidateRelative.Length > 0
                && string.Equals(
                    candidateRelative,
                    normalizedRelative,
                    StringComparison.OrdinalIgnoreCase
                );
        }

        return normalizedRelative.Length > 0
            && candidateRelative.Length > 0
            && string.Equals(
                candidateRelative,
                normalizedRelative,
                StringComparison.OrdinalIgnoreCase
            );
    }

    private static bool TryGetFact(
        IReadOnlyDictionary<string, ChapterMergeFileFacts> facts,
        string? relativePath,
        string? fullPath,
        out ChapterMergeFileFacts? fact
    )
    {
        string normalizedRelative = NormalizeFactRelative(relativePath);
        string normalizedFull = NormalizePathKey(fullPath);
        bool hasFull = !string.IsNullOrWhiteSpace(fullPath);
        if (
            hasFull
            && facts.TryGetValue(fullPath!, out fact)
            && FactMatchesProbedPath(fact, normalizedRelative, normalizedFull, true)
        )
        {
            return true;
        }

        if (
            hasFull
            && normalizedFull.Length > 0
            && facts.TryGetValue(normalizedFull, out fact)
            && FactMatchesProbedPath(fact, normalizedRelative, normalizedFull, true)
        )
        {
            return true;
        }

        if (
            normalizedRelative.Length > 0
            && !string.IsNullOrWhiteSpace(relativePath)
            && facts.TryGetValue(relativePath!, out fact)
            && FactMatchesProbedPath(fact, normalizedRelative, normalizedFull, hasFull)
        )
        {
            return true;
        }

        foreach (ChapterMergeFileFacts candidate in facts.Values)
        {
            if (FactMatchesProbedPath(candidate, normalizedRelative, normalizedFull, hasFull))
            {
                fact = candidate;
                return true;
            }
        }

        fact = null;
        return false;
    }

    private static bool SameFactFile(
        ChapterMergeFileFacts existing,
        ChapterMergeFileFacts probed,
        string probedRelative,
        string probedFull,
        string probedFullAlias
    )
    {
        string existingFull = NormalizePathKey(existing.FullPath);
        string existingRelative = NormalizeFactRelative(existing.RelativePath);
        string newFull = NormalizePathKey(probed.FullPath);
        string newAlias = NormalizePathKey(probedFullAlias);
        if (
            existingFull.Length > 0
            && (
                (
                    newFull.Length > 0
                    && string.Equals(existingFull, newFull, StringComparison.Ordinal)
                )
                || (
                    newAlias.Length > 0
                    && string.Equals(existingFull, newAlias, StringComparison.Ordinal)
                )
            )
        )
        {
            return true;
        }

        string newRelative = NormalizeFactRelative(probedRelative);
        bool existingHasFull = existingFull.Length > 0;
        bool newHasFull = newFull.Length > 0 || newAlias.Length > 0;
        return (!existingHasFull || !newHasFull)
            && existingRelative.Length > 0
            && newRelative.Length > 0
            && string.Equals(existingRelative, newRelative, StringComparison.OrdinalIgnoreCase);
    }

    private static void UpsertFact(
        Dictionary<string, ChapterMergeFileFacts> facts,
        ChapterMergeFileFacts probed,
        string? relativePath = null,
        string? fullPathAlias = null
    )
    {
        string probedRelative = !string.IsNullOrWhiteSpace(probed.RelativePath)
            ? probed.RelativePath
            : relativePath ?? string.Empty;
        string probedFull = probed.FullPath ?? string.Empty;
        string probedAlias = fullPathAlias ?? string.Empty;
        var staleKeys = new List<string>();
        foreach (KeyValuePair<string, ChapterMergeFileFacts> pair in facts)
        {
            if (SameFactFile(pair.Value, probed, probedRelative, probedFull, probedAlias))
            {
                staleKeys.Add(pair.Key);
            }
        }

        foreach (string staleKey in staleKeys)
        {
            facts.Remove(staleKey);
        }

        if (!string.IsNullOrWhiteSpace(probedRelative))
        {
            facts[probedRelative] = probed;
        }

        if (!string.IsNullOrWhiteSpace(relativePath))
        {
            facts[relativePath] = probed;
        }

        foreach (string fullPath in new[] { probedFull, probedAlias })
        {
            if (string.IsNullOrWhiteSpace(fullPath))
            {
                continue;
            }

            facts[fullPath] = probed;
            string normalized = NormalizePathKey(fullPath);
            if (!string.IsNullOrEmpty(normalized))
            {
                facts[normalized] = probed;
            }
        }
    }

    private async Task ProbeChapterFactsLightIntoAsync(
        Library library,
        IEnumerable<Chapter> chapters,
        Dictionary<string, ChapterMergeFileFacts> facts,
        CancellationToken cancellationToken
    )
    {
        foreach (Chapter chapter in chapters)
        {
            string relative = chapter.RelativePath;
            if (string.IsNullOrWhiteSpace(relative))
            {
                continue;
            }

            if (
                !ChapterArchivePath.TryResolveForMutation(
                    library.NotUpscaledLibraryPath,
                    relative,
                    out string fullPath,
                    out string error
                )
            )
            {
                if (TryGetFact(facts, relative, null, out _))
                {
                    continue;
                }

                UpsertFact(
                    facts,
                    new ChapterMergeFileFacts
                    {
                        RelativePath = relative,
                        Exists = true,
                        IsValidArchive = false,
                        Problem = error,
                    },
                    relative
                );
                continue;
            }

            if (TryGetFact(facts, relative, fullPath, out _))
            {
                continue;
            }

            ChapterMergeFileFacts probed = await ChapterMergeFileProbe.ProbePlanningAsync(
                fullPath,
                relative,
                cancellationToken
            );
            UpsertFact(facts, probed, relative);
        }
    }

    private static bool TryResolveIngestCandidatePath(
        ChapterMergeIngestCandidate candidate,
        IReadOnlyList<string> normalizedIngestRoots,
        out string candidatePath
    )
    {
        if (
            !PhysicalPathResolver.TryNormalizeFullPath(
                candidate.SourceFullPath,
                out string normalizedPath
            )
        )
        {
            candidatePath = string.Empty;
            return false;
        }

        candidatePath = normalizedPath;
        return normalizedIngestRoots.Any(root =>
            ArchiveFileSafety.IsStrictlyUnderDirectory(normalizedPath, root)
        );
    }

    private async Task ProbeIngestFactsLightIntoAsync(
        Library library,
        IReadOnlyList<Chapter> chapters,
        IReadOnlyList<MergedChapterInfo> mergedInfos,
        IReadOnlyList<ChapterMergeIngestCandidate> candidates,
        IReadOnlyList<ChapterMergeChapter> ingestChapters,
        IReadOnlyList<string> normalizedIngestRoots,
        Dictionary<string, ChapterMergeFileFacts> facts,
        CancellationToken cancellationToken
    )
    {
        List<Chapter> probeChapters = SelectProbeChapters(chapters, mergedInfos, ingestChapters);
        await ProbeChapterFactsLightIntoAsync(library, probeChapters, facts, cancellationToken);

        var mergedBases = new HashSet<decimal>();
        foreach (MergedChapterInfo info in mergedInfos)
        {
            if (TryGetBaseNumber(info.MergedChapterNumber, out decimal mergedBase))
            {
                mergedBases.Add(mergedBase);
            }
        }

        var baseCounts = new Dictionary<decimal, int>();
        void CountBase(decimal baseNumber)
        {
            baseCounts.TryGetValue(baseNumber, out int count);
            baseCounts[baseNumber] = count + 1;
        }

        foreach (Chapter chapter in chapters)
        {
            if (TryGetChapterBaseNumber(chapter, out decimal chapterBase))
            {
                CountBase(chapterBase);
            }
        }

        foreach (ChapterMergeChapter ingestChapter in ingestChapters)
        {
            if (TryGetIngestBaseNumber(ingestChapter, out decimal ingestBase))
            {
                CountBase(ingestBase);
            }
        }

        foreach (ChapterMergeIngestCandidate candidate in candidates)
        {
            if (candidate.StorageType == ChapterStorageType.Folder)
            {
                continue;
            }

            if (!TryGetIngestCandidateBaseNumber(candidate, out decimal candidateBase))
            {
                continue;
            }

            if (
                !mergedBases.Contains(candidateBase)
                && (!baseCounts.TryGetValue(candidateBase, out int baseCount) || baseCount < 2)
            )
            {
                // A lone ingest chapter with no sibling, existing merged base or other part of the
                // same base can never form a merge group; keep it out of planning probes.
                continue;
            }

            if (
                !TryResolveIngestCandidatePath(
                    candidate,
                    normalizedIngestRoots,
                    out string candidatePath
                )
            )
            {
                if (TryGetFact(facts, candidate.RelativePath, candidate.SourceFullPath, out _))
                {
                    continue;
                }

                UpsertFact(
                    facts,
                    new ChapterMergeFileFacts
                    {
                        RelativePath = candidate.RelativePath,
                        FullPath = candidate.SourceFullPath,
                        Exists = true,
                        IsValidArchive = false,
                        Problem = "source path is outside the configured ingest roots",
                    },
                    candidate.RelativePath,
                    candidate.SourceFullPath
                );
                continue;
            }

            if (TryGetFact(facts, candidate.RelativePath, candidatePath, out _))
            {
                continue;
            }

            ChapterMergeFileFacts probe = await ChapterMergeFileProbe.ProbePlanningAsync(
                candidatePath,
                candidate.RelativePath,
                cancellationToken
            );
            UpsertFact(facts, probe, candidate.RelativePath, candidate.SourceFullPath);
        }
    }

    private async Task<bool> ProbeFullPlanFactsAsync(
        Library library,
        IReadOnlyList<ChapterMergePlan> plans,
        IReadOnlyList<Chapter> freshChapters,
        IReadOnlyList<ChapterMergeIngestCandidate>? ingestCandidates,
        IReadOnlyList<string>? normalizedIngestRoots,
        Dictionary<string, ChapterMergeFileFacts> facts,
        ISet<string> fullProbedKeys,
        CancellationToken cancellationToken
    )
    {
        if (plans.Count == 0)
        {
            return false;
        }

        var requests = new Dictionary<string, FullProbeFactRequest>(StringComparer.Ordinal);
        void AddRequest(
            string fullPath,
            string? relativePath,
            bool isTarget,
            string? fullPathAlias = null,
            bool isUpscaled = false
        )
        {
            if (string.IsNullOrWhiteSpace(fullPath))
            {
                return;
            }

            string key = NormalizePathKey(fullPath);
            if (string.IsNullOrEmpty(key))
            {
                key = fullPath;
            }

            if (requests.TryGetValue(key, out FullProbeFactRequest? existing))
            {
                requests[key] = existing with
                {
                    RelativePath = existing.RelativePath ?? relativePath,
                    IsTarget = existing.IsTarget || isTarget,
                    FullPathAlias = existing.FullPathAlias ?? fullPathAlias,
                    IsUpscaled = existing.IsUpscaled && isUpscaled,
                };
                return;
            }

            requests[key] = new FullProbeFactRequest(
                fullPath,
                relativePath,
                isTarget,
                fullPathAlias,
                isUpscaled
            );
        }

        var chaptersById = new Dictionary<int, Chapter>();
        foreach (Chapter chapter in freshChapters)
        {
            if (chapter.Id != 0)
            {
                chaptersById.TryAdd(chapter.Id, chapter);
            }
        }

        foreach (ChapterMergePlan plan in plans)
        {
            // Fact keys for member sources: database members key by the freshly loaded chapter
            // row's relative path, ingest members by the matched candidate's relative path plus
            // its source alias. A member without a key is never probed as a normal member source
            // (exactly as the pre-resolver probe behaved), but its upscaled role still applies.
            var memberProbeKeys =
                new Dictionary<ChapterMergePlannedMember, ChapterMergeMemberProbeKey>();
            foreach (ChapterMergePlannedMember member in plan.Members.Concat(plan.NewMembers))
            {
                if (member.IsExistingMergedMember)
                {
                    continue;
                }

                if (member.ChapterId is int chapterId)
                {
                    if (
                        chaptersById.TryGetValue(chapterId, out Chapter? chapter)
                        && !string.IsNullOrWhiteSpace(chapter.RelativePath)
                    )
                    {
                        memberProbeKeys[member] = new ChapterMergeMemberProbeKey(
                            chapter.RelativePath,
                            null,
                            null
                        );
                    }

                    continue;
                }

                ChapterMergeIngestCandidate? candidate = ingestCandidates?.FirstOrDefault(
                    ingestCandidate =>
                        ingestCandidate.StorageType != ChapterStorageType.Folder
                        && (
                            (
                                !string.IsNullOrWhiteSpace(member.SourceFullPath)
                                && string.Equals(
                                    NormalizePathKey(ingestCandidate.SourceFullPath),
                                    NormalizePathKey(member.SourceFullPath),
                                    StringComparison.Ordinal
                                )
                            )
                            || (
                                !string.IsNullOrWhiteSpace(member.RelativePath)
                                && string.Equals(
                                    NormalizeFactRelative(ingestCandidate.RelativePath),
                                    NormalizeFactRelative(member.RelativePath),
                                    StringComparison.OrdinalIgnoreCase
                                )
                                && string.Equals(
                                    ingestCandidate.FileName,
                                    member.FileName,
                                    StringComparison.Ordinal
                                )
                            )
                        )
                );
                if (
                    candidate is not null
                    && normalizedIngestRoots is not null
                    && TryResolveIngestCandidatePath(
                        candidate,
                        normalizedIngestRoots,
                        out string candidatePath
                    )
                )
                {
                    memberProbeKeys[member] = new ChapterMergeMemberProbeKey(
                        candidate.RelativePath,
                        candidate.SourceFullPath,
                        candidatePath
                    );
                }
            }

            // Only plans that publish upscaled content need strict upscaled target/source facts.
            // Clear/requeue plans delete outdated upscaled archives after commit and must not
            // require them to be valid or unchanged.
            bool buildsUpscaledPlan =
                plan.UpscalePlan.Action
                is ChapterMergeUpscaledAction.MergeUpscaledParts
                    or ChapterMergeUpscaledAction.RebuildUpscaledParts;
            IReadOnlyList<ChapterMergeArchiveRolePath> rolePaths =
                ChapterMergeArchiveRoleResolver.ResolveRolePaths(
                    plan,
                    library.NotUpscaledLibraryPath,
                    buildsUpscaledPlan ? library.UpscaledLibraryPath : null,
                    additionalConsumedFiles: null,
                    additionalConsumedUpscaledFiles: null,
                    additionalRoots: normalizedIngestRoots,
                    new ChapterMergeArchiveRoleResolverOptions
                    {
                        IncludeUpscaledRoles = buildsUpscaledPlan,
                        MemberRelativePathOverride = member =>
                            member.ChapterId is not null
                            && memberProbeKeys.TryGetValue(
                                member,
                                out ChapterMergeMemberProbeKey? memberKey
                            )
                            && memberKey is not null
                                ? memberKey.RelativePath
                                : null,
                        MemberFullPathOverride = member =>
                            member.ChapterId is null
                            && memberProbeKeys.TryGetValue(
                                member,
                                out ChapterMergeMemberProbeKey? memberKey
                            )
                            && memberKey is not null
                                ? memberKey.ResolvedFullPath
                                : null,
                        SkipMemberSource = member => !memberProbeKeys.ContainsKey(member),
                    }
                );

            // Add requests in the historical probe order (member sources, target, target-row
            // source, upscaled target, upscaled member sources) so fact-dictionary merge results
            // stay identical to the pre-resolver enumeration.
            foreach (
                ChapterMergeArchiveRolePath rolePath in rolePaths.OrderBy(rolePath =>
                    ProbeRoleOrder(rolePath.Role)
                )
            )
            {
                if (string.IsNullOrWhiteSpace(rolePath.FullPath))
                {
                    continue;
                }

                switch (rolePath.Role)
                {
                    case ChapterMergeArchiveRole.MemberSource:
                        if (
                            rolePath.Member is not null
                            && memberProbeKeys.TryGetValue(
                                rolePath.Member,
                                out ChapterMergeMemberProbeKey? memberKey
                            )
                            && memberKey is not null
                        )
                        {
                            AddRequest(
                                rolePath.FullPath,
                                memberKey.RelativePath,
                                isTarget: false,
                                fullPathAlias: memberKey.FullPathAlias
                            );
                        }

                        break;
                    case ChapterMergeArchiveRole.Target:
                        AddRequest(rolePath.FullPath, plan.TargetRelativePath, isTarget: true);
                        break;
                    case ChapterMergeArchiveRole.TargetRowSource:
                        AddRequest(
                            rolePath.FullPath,
                            plan.TargetRowSourceRelativePath,
                            isTarget: false
                        );
                        break;
                    case ChapterMergeArchiveRole.UpscaledTarget:
                        AddRequest(
                            rolePath.FullPath,
                            relativePath: null,
                            isTarget: true,
                            fullPathAlias: null,
                            isUpscaled: true
                        );
                        break;
                    case ChapterMergeArchiveRole.UpscaledMemberSource:
                        AddRequest(
                            rolePath.FullPath,
                            relativePath: null,
                            isTarget: false,
                            fullPathAlias: null,
                            isUpscaled: true
                        );
                        break;
                }
            }
        }

        bool probedAny = false;
        foreach (FullProbeFactRequest request in requests.Values)
        {
            string key = NormalizePathKey(request.FullPath);
            if (string.IsNullOrEmpty(key))
            {
                key = request.FullPath;
            }

            if (!fullProbedKeys.Add(key))
            {
                if (
                    request.IsTarget
                    && !request.IsUpscaled
                    && TryGetFact(
                        facts,
                        request.RelativePath,
                        request.FullPath,
                        out ChapterMergeFileFacts? existing
                    )
                    && existing is not null
                    && existing.IsValidArchive == true
                )
                {
                    ChapterMergeFileFacts attached = await AttachJournalFactsAsync(
                        existing,
                        library.NotUpscaledLibraryPath,
                        cancellationToken
                    );
                    if (
                        attached.JournalPresent != existing.JournalPresent
                        || attached.JournalCommitted != existing.JournalCommitted
                        || !string.Equals(
                            attached.JournalOperationId,
                            existing.JournalOperationId,
                            StringComparison.Ordinal
                        )
                    )
                    {
                        UpsertFact(facts, attached, request.RelativePath, request.FullPathAlias);
                    }
                }

                continue;
            }

            ChapterMergeFileFacts probed = await ChapterMergeFileProbe.ProbeAsync(
                request.FullPath,
                request.RelativePath,
                cancellationToken
            );
            if (request.IsTarget && !request.IsUpscaled)
            {
                probed = await AttachJournalFactsAsync(
                    probed,
                    library.NotUpscaledLibraryPath,
                    cancellationToken
                );
            }

            UpsertFact(facts, probed, request.RelativePath, request.FullPathAlias);
            probedAny = true;
        }

        return probedAny;
    }

    private static string NormalizePathKey(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        try
        {
            if (PhysicalPathResolver.TryNormalizeFullPath(path, out string normalized))
            {
                return normalized;
            }

            return Path.GetFullPath(path);
        }
        catch
        {
            return path.Trim();
        }
    }

    private static async Task<ChapterMergeFileFacts> AttachJournalFactsAsync(
        ChapterMergeFileFacts facts,
        string? containingRoot,
        CancellationToken cancellationToken
    )
    {
        if (string.IsNullOrWhiteSpace(facts.FullPath))
        {
            return facts;
        }

        string? directory = Path.GetDirectoryName(facts.FullPath);
        if (string.IsNullOrWhiteSpace(directory))
        {
            return facts;
        }

        string targetKey = NormalizePathKey(facts.FullPath);
        if (string.IsNullOrEmpty(targetKey))
        {
            return facts;
        }

        foreach (
            string journalPath in ChapterMergeJournal.EnumerateJournalFilesInDirectoryCached(
                directory,
                containingRoot
            )
        )
        {
            ChapterMergeJournalReadResult read = await ChapterMergeJournal.ReadAsync(
                journalPath,
                cancellationToken
            );
            if (
                read.Status != ChapterMergeJournalReadStatus.Valid
                || read.Record is null
                || string.IsNullOrWhiteSpace(read.Record.TargetFullPath)
                || NormalizePathKey(read.Record.TargetFullPath) != targetKey
            )
            {
                continue;
            }

            bool committed =
                read.Record.Phase
                is ChapterMergeJournalPhase.DbCommitted
                    or ChapterMergeJournalPhase.Cleanup
                    or ChapterMergeJournalPhase.Completed;
            return facts with
            {
                JournalPresent = true,
                JournalCommitted = committed,
                JournalOperationId = read.Record.OperationId,
            };
        }

        return facts;
    }

    private static HashSet<string> CollectHandledCandidatePaths(
        ChapterMergePlanResult planResult,
        IReadOnlyList<ChapterMergeIngestCandidate> candidates
    )
    {
        StringComparer comparer = OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;
        var candidatesByKey = new Dictionary<string, string>(comparer);
        foreach (ChapterMergeIngestCandidate candidate in candidates)
        {
            if (candidate.StorageType == ChapterStorageType.Folder)
            {
                continue;
            }

            string key = NormalizePathKey(candidate.SourceFullPath);
            if (!string.IsNullOrEmpty(key))
            {
                candidatesByKey.TryAdd(key, candidate.SourceFullPath);
            }
        }

        var handled = new HashSet<string>(StringComparer.Ordinal);
        foreach (ChapterMergePlan plan in planResult.Plans)
        {
            foreach (ChapterMergePlannedMember member in plan.NewMembers)
            {
                string key = NormalizePathKey(member.SourceFullPath);
                if (
                    !string.IsNullOrEmpty(key)
                    && candidatesByKey.TryGetValue(key, out string? rawPath)
                )
                {
                    handled.Add(rawPath);
                }
            }
        }

        return handled;
    }

    private void LogMergePlanConflicts(
        IEnumerable<ChapterMergeConflict> conflicts,
        string? seriesTitle
    )
    {
        foreach (ChapterMergeConflict conflict in conflicts)
        {
            logger.LogWarning(
                "Merge plan conflict for series {SeriesTitle} ({Kind}): {Reason}",
                seriesTitle,
                conflict.Kind,
                conflict.Reason
            );
        }
    }

    private async Task<List<MergeInfo>> MergeSelectedChaptersWithPlannerAsync(
        List<Chapter> selectedChapters,
        bool includeLatestChapters,
        CancellationToken cancellationToken
    )
    {
        try
        {
            int mangaId = await ResolveMangaIdAsync(selectedChapters, cancellationToken);
            if (mangaId == 0)
            {
                return [];
            }

            Library? library = await LoadLibraryForMangaAsync(
                selectedChapters[0],
                cancellationToken
            );
            if (
                library is null
                || !await TryValidateLibraryRootsForMutationAsync(
                    library,
                    "merge selected chapters",
                    cancellationToken
                )
            )
            {
                return [];
            }

            LibraryMutationSession? session = await AcquireMergeSessionAndRecoverAsync(
                library,
                "merge selected chapters",
                cancellationToken
            );
            if (session is null)
            {
                return [];
            }

            LibraryMutationSession releasedSession = session;
            FreshMergeRows? plannedRows = null;
            List<ChapterMergePlan> plans = [];
            Dictionary<string, ChapterMergeFileFacts> facts = new(StringComparer.Ordinal);
            await using (session)
            {
                FreshMergeRows? rows = await LoadFreshMergeRowsAsync(
                    mangaId,
                    selectedChapters[0].Manga,
                    cancellationToken
                );
                if (rows is null)
                {
                    return [];
                }

                library = rows.Manga.Library;
                (plans, facts) = await BuildSelectedPlansAsync(
                    rows,
                    selectedChapters,
                    includeLatestChapters,
                    cancellationToken
                );
                if (plans.Count == 0)
                {
                    return [];
                }

                plannedRows = rows;
            }

            if (plannedRows is null)
            {
                return [];
            }

            // The planning session is released before staging: the packed archives are built
            // under the chapter write gate only and the library mutation gate is reacquired for
            // the under-gate validation and publish phase.
            return await ExecuteJournaledPlansAsync(
                library,
                plannedRows,
                facts,
                plans,
                publishSessionCancellation =>
                    AcquirePublishSessionAsync(
                        releasedSession,
                        innerCancellation =>
                            AcquireMergeSessionAndRecoverAsync(
                                library,
                                "merge selected chapters",
                                innerCancellation
                            ),
                        publishSessionCancellation
                    ),
                cancellationToken
            );
        }
        catch (InvalidOperationException ex)
        {
            logger.LogWarning(ex, "Refusing planner-driven selected merge: {Reason}", ex.Message);
            return [];
        }
    }

    private async Task MergeExplicitChaptersWithPlannerAsync(
        List<Chapter> chapters,
        Library library,
        CancellationToken cancellationToken
    )
    {
        if (chapters.Count == 0)
        {
            return;
        }

        try
        {
            int mangaId = await ResolveMangaIdAsync(chapters, cancellationToken);
            if (mangaId == 0)
            {
                return;
            }

            Library? effectiveLibrary = await LoadLibraryForMangaAsync(
                chapters[0],
                cancellationToken
            );
            effectiveLibrary ??= library;
            if (
                effectiveLibrary is null
                || !await TryValidateLibraryRootsForMutationAsync(
                    effectiveLibrary,
                    "merge chapter parts",
                    cancellationToken
                )
            )
            {
                return;
            }

            LibraryMutationSession? session = await AcquireMergeSessionAndRecoverAsync(
                effectiveLibrary,
                "merge chapter parts",
                cancellationToken
            );
            if (session is null)
            {
                return;
            }

            LibraryMutationSession releasedSession = session;
            FreshMergeRows? plannedRows = null;
            Library freshLibrary = effectiveLibrary;
            List<ChapterMergePlan> plans = [];
            Dictionary<string, ChapterMergeFileFacts> facts = new(StringComparer.Ordinal);
            await using (session)
            {
                FreshMergeRows? rows = await LoadFreshMergeRowsAsync(
                    mangaId,
                    chapters[0].Manga,
                    cancellationToken
                );
                if (rows is null)
                {
                    return;
                }

                freshLibrary = rows.Manga.Library;
                (plans, facts) = await BuildSelectedPlansAsync(
                    rows,
                    chapters,
                    includeLatestChapters: true,
                    cancellationToken
                );
                if (plans.Count == 0)
                {
                    return;
                }

                plannedRows = rows;
            }

            if (plannedRows is null)
            {
                return;
            }

            // The planning session is released before staging: the packed archives are built
            // under the chapter write gate only and the library mutation gate is reacquired for
            // the under-gate validation and publish phase. The roots come from the effective
            // library, which the session acquired.
            Library publishLibrary = freshLibrary;
            LibraryMutationSession planningSession = releasedSession;
            List<MergeInfo> completed = await ExecuteJournaledPlansAsync(
                freshLibrary,
                plannedRows,
                facts,
                plans,
                publishSessionCancellation =>
                    AcquirePublishSessionAsync(
                        planningSession,
                        innerCancellation =>
                            AcquireMergeSessionAndRecoverAsync(
                                publishLibrary,
                                "merge chapter parts",
                                innerCancellation
                            ),
                        publishSessionCancellation
                    ),
                cancellationToken
            );
            logger.LogInformation(
                "Successfully merged {MergeCount} chapter group(s) into {FileNames}",
                completed.Count,
                string.Join(", ", completed.Select(info => info.MergedChapter.FileName))
            );
        }
        catch (InvalidOperationException ex)
        {
            logger.LogWarning(ex, "Refusing planner-driven explicit merge: {Reason}", ex.Message);
        }
    }

    private async Task<MergeActionInfo> ComputePlannerMergeActionsAsync(
        List<Chapter> chapters,
        bool includeLatestChapters,
        CancellationToken cancellationToken
    )
    {
        var result = new MergeActionInfo();
        if (chapters.Count == 0)
        {
            return result;
        }

        int mangaId = await ResolveMangaIdAsync(chapters, cancellationToken);
        if (mangaId == 0)
        {
            return result;
        }

        FreshMergeRows? rows = await LoadFreshMergeRowsAsync(
            mangaId,
            chapters[0].Manga,
            cancellationToken
        );
        if (rows is null)
        {
            return result;
        }

        Library library = rows.Manga.Library;
        HashSet<int> inputIds = chapters
            .Where(chapter => chapter.Id != 0)
            .Select(chapter => chapter.Id)
            .ToHashSet();
        HashSet<string> inputNames = chapters
            .Select(chapter => chapter.FileName)
            .ToHashSet(StringComparer.Ordinal);
        HashSet<int> mergedTargetIds = rows.MergedInfos.Select(info => info.ChapterId).ToHashSet();
        List<Chapter> candidates = rows
            .Chapters.Where(chapter =>
                !mergedTargetIds.Contains(chapter.Id)
                && (inputIds.Contains(chapter.Id) || inputNames.Contains(chapter.FileName))
            )
            .ToList();
        if (candidates.Count == 0)
        {
            return result;
        }

        var facts = new Dictionary<string, ChapterMergeFileFacts>(StringComparer.Ordinal);
        List<Chapter> probeCandidates = SelectProbeChapters(candidates, rows.MergedInfos);
        await ProbeChapterFactsLightIntoAsync(library, probeCandidates, facts, cancellationToken);
        var options = new ChapterMergeOptions
        {
            IncludeLatestChapters = includeLatestChapters,
            ValidateExistingPageMetadata = true,
        };
        ChapterMergePlanResult planResult = await PlanWithTargetFactsAsync(
            rows,
            candidates,
            rows.MergedInfos,
            options,
            facts,
            cancellationToken,
            probeMode: ChapterMergeProbeMode.Light
        );
        ChapterMergeActionGroups groups = ChapterMergePlanner.GetActionGroups(planResult);

        Chapter? MapInput(ChapterMergePlannedMember member) =>
            chapters.FirstOrDefault(chapter =>
                (member.ChapterId is int id && chapter.Id == id)
                || string.Equals(chapter.FileName, member.FileName, StringComparison.Ordinal)
            )
            ?? candidates.FirstOrDefault(chapter =>
                (member.ChapterId is int id && chapter.Id == id)
                || string.Equals(chapter.FileName, member.FileName, StringComparison.Ordinal)
            );

        foreach (
            (
                string baseNumber,
                IReadOnlyList<ChapterMergePlannedMember> members
            ) in groups.NewMergeGroups
        )
        {
            List<Chapter> mapped = members
                .Select(MapInput)
                .Where(chapter => chapter is not null)
                .Cast<Chapter>()
                .ToList();
            if (mapped.Count > 0)
            {
                result.NewMergeGroups[baseNumber] = mapped;
            }
        }

        foreach (
            (
                string baseNumber,
                IReadOnlyList<ChapterMergePlannedMember> members
            ) in groups.AdditionsToExistingMerged
        )
        {
            List<Chapter> mapped = members
                .Select(MapInput)
                .Where(chapter => chapter is not null)
                .Cast<Chapter>()
                .ToList();
            if (mapped.Count > 0)
            {
                result.AdditionsToExistingMerged[baseNumber] = mapped;
            }
        }

        return result;
    }

    private async Task<(
        List<ChapterMergePlan> Plans,
        Dictionary<string, ChapterMergeFileFacts> Facts
    )> BuildSelectedPlansAsync(
        FreshMergeRows rows,
        List<Chapter> selectedChapters,
        bool includeLatestChapters,
        CancellationToken cancellationToken
    )
    {
        HashSet<int> selectedIds = selectedChapters
            .Where(chapter => chapter.Id != 0)
            .Select(chapter => chapter.Id)
            .ToHashSet();
        HashSet<string> selectedNames = selectedChapters
            .Select(chapter => chapter.FileName)
            .ToHashSet(StringComparer.Ordinal);
        HashSet<int> mergedTargetIds = rows.MergedInfos.Select(info => info.ChapterId).ToHashSet();
        List<Chapter> candidates = rows
            .Chapters.Where(chapter =>
                !mergedTargetIds.Contains(chapter.Id)
                && (
                    (chapter.Id != 0 && selectedIds.Contains(chapter.Id))
                    || selectedNames.Contains(chapter.FileName)
                )
            )
            .ToList();
        if (candidates.Count == 0)
        {
            return ([], []);
        }

        var facts = new Dictionary<string, ChapterMergeFileFacts>(StringComparer.Ordinal);
        var fullProbedKeys = new HashSet<string>(StringComparer.Ordinal);
        Library library = rows.Manga.Library;
        List<Chapter> probeCandidates = SelectProbeChapters(candidates, rows.MergedInfos);
        await ProbeChapterFactsLightIntoAsync(library, probeCandidates, facts, cancellationToken);
        var options = new ChapterMergeOptions
        {
            IncludeLatestChapters = includeLatestChapters,
            ValidateExistingPageMetadata = true,
        };

        HashSet<string> selectedBases = candidates
            .Select(chapter => ChapterNumberHelper.ExtractChapterNumber(chapter.FileName))
            .Where(number => number is not null)
            .Select(number =>
                ChapterNumberHelper.TryGetBaseChapterNumber(number, out string b) ? b : null
            )
            .Where(baseNumber => baseNumber is not null)
            .Cast<string>()
            .ToHashSet(StringComparer.Ordinal);

        List<ChapterMergePlan> plans = [];
        for (int pass = 0; pass < 8; pass++)
        {
            ChapterMergePlanResult planResult = await PlanWithTargetFactsAsync(
                rows,
                candidates,
                rows.MergedInfos,
                options,
                facts,
                cancellationToken,
                probeMode: pass == 0 ? ChapterMergeProbeMode.Light : ChapterMergeProbeMode.Full,
                fullProbedKeys: fullProbedKeys
            );
            plans = SelectSelectedMergePlans(planResult, selectedBases, selectedIds, selectedNames);
            if (plans.Count == 0)
            {
                return ([], facts);
            }

            bool probed = await ProbeFullPlanFactsAsync(
                library,
                plans,
                rows.Chapters,
                ingestCandidates: null,
                normalizedIngestRoots: null,
                facts,
                fullProbedKeys,
                cancellationToken
            );
            if (!probed && pass > 0)
            {
                break;
            }
        }

        return (plans, facts);
    }

    private static List<ChapterMergePlan> SelectSelectedMergePlans(
        ChapterMergePlanResult planResult,
        HashSet<string> selectedBases,
        HashSet<int> selectedIds,
        HashSet<string> selectedNames
    ) =>
        planResult
            .Plans.Where(plan =>
                selectedBases.Contains(plan.BaseChapterNumber)
                && plan.Action
                    is ChapterMergePlanAction.CreateNewMerge
                        or ChapterMergePlanAction.ExtendExistingMerged
                        or ChapterMergePlanAction.RebuildExistingMerged
                && plan.NewMembers.All(member =>
                    member.ChapterId is not int id
                    || selectedIds.Contains(id)
                    || selectedNames.Contains(member.FileName)
                )
                && plan.TargetChapterId is not null
                && !string.IsNullOrWhiteSpace(plan.TargetRelativePath)
            )
            .ToList();

    private static void ValidateExecutionPlanFacts(
        Library library,
        IReadOnlyList<ChapterMergePlan> plans,
        IReadOnlyDictionary<string, ChapterMergeFileFacts> facts
    )
    {
        foreach (ChapterMergePlan plan in plans)
        {
            foreach (ChapterMergePlannedMember member in plan.Members.Concat(plan.NewMembers))
            {
                if (member.IsExistingMergedMember)
                {
                    continue;
                }

                string? fullPath = member.SourceFullPath;
                if (
                    string.IsNullOrWhiteSpace(fullPath)
                    && !string.IsNullOrWhiteSpace(member.RelativePath)
                )
                {
                    fullPath = ChapterArchivePath.In(
                        library.NotUpscaledLibraryPath,
                        member.RelativePath
                    );
                }

                if (
                    !TryGetFact(
                        facts,
                        member.RelativePath,
                        fullPath,
                        out ChapterMergeFileFacts? fact
                    ) || fact is null
                )
                {
                    throw new InvalidOperationException(
                        $"Refusing to merge '{member.FileName}': no validated file facts are available for the merge source."
                    );
                }

                if (!fact.Exists)
                {
                    throw new InvalidOperationException(
                        $"Refusing to merge '{member.FileName}': the source archive does not exist."
                    );
                }

                if (fact.IsValidArchive != true || !string.IsNullOrWhiteSpace(fact.Problem))
                {
                    string reason = string.IsNullOrWhiteSpace(fact.Problem)
                        ? "it did not pass strict archive validation"
                        : fact.Problem;
                    throw new InvalidOperationException(
                        $"Refusing to merge '{member.FileName}': the source archive is not valid ({reason})."
                    );
                }

                if (string.IsNullOrWhiteSpace(fact.ContentHash))
                {
                    throw new InvalidOperationException(
                        $"Refusing to merge '{member.FileName}': the source archive has no content hash."
                    );
                }
            }

            if (!string.IsNullOrWhiteSpace(plan.TargetRelativePath))
            {
                if (
                    !ChapterArchivePath.TryResolveForMutation(
                        library.NotUpscaledLibraryPath,
                        plan.TargetRelativePath,
                        out string targetFullPath,
                        out string targetError
                    )
                )
                {
                    throw new InvalidOperationException(
                        $"Refusing to merge base {plan.BaseChapterNumber}: {targetError}."
                    );
                }

                if (
                    !TryGetFact(
                        facts,
                        plan.TargetRelativePath,
                        targetFullPath,
                        out ChapterMergeFileFacts? targetFacts
                    ) || targetFacts is null
                )
                {
                    throw new InvalidOperationException(
                        $"Refusing to merge base {plan.BaseChapterNumber}: no validated file facts are available for the target archive."
                    );
                }

                bool requiresExistingTarget =
                    plan.Action
                    is ChapterMergePlanAction.ExtendExistingMerged
                        or ChapterMergePlanAction.RebuildExistingMerged;
                if (requiresExistingTarget && !targetFacts.Exists)
                {
                    throw new InvalidOperationException(
                        $"Refusing to merge base {plan.BaseChapterNumber}: the existing merged target archive does not exist."
                    );
                }

                if (
                    targetFacts.Exists
                    && (
                        targetFacts.IsValidArchive != true
                        || !string.IsNullOrWhiteSpace(targetFacts.Problem)
                    )
                )
                {
                    string reason = string.IsNullOrWhiteSpace(targetFacts.Problem)
                        ? "it did not pass strict archive validation"
                        : targetFacts.Problem;
                    throw new InvalidOperationException(
                        $"Refusing to merge base {plan.BaseChapterNumber}: the target archive is not valid ({reason})."
                    );
                }
            }

            // ClearUpscaledAndRequeue plans do not build upscaled output; an outdated, corrupt,
            // missing or changed upscaled target is consumed/deleted after commit, not validated.
            if (
                !string.IsNullOrWhiteSpace(library.UpscaledLibraryPath)
                && plan.UpscalePlan.Action
                    is ChapterMergeUpscaledAction.MergeUpscaledParts
                        or ChapterMergeUpscaledAction.RebuildUpscaledParts
            )
            {
                string upscaledRoot = library.UpscaledLibraryPath;
                if (
                    !string.IsNullOrWhiteSpace(plan.TargetRelativePath)
                    && ChapterArchivePath.TryResolveForMutation(
                        upscaledRoot,
                        plan.TargetRelativePath,
                        out string upscaledTargetFullPath,
                        out _
                    )
                    && IsEntryPresent(upscaledTargetFullPath)
                )
                {
                    if (
                        !TryGetFact(
                            facts,
                            null,
                            upscaledTargetFullPath,
                            out ChapterMergeFileFacts? upscaledTargetFacts
                        ) || upscaledTargetFacts is null
                    )
                    {
                        throw new InvalidOperationException(
                            $"Refusing to merge base {plan.BaseChapterNumber}: no validated file facts are available for the upscaled target archive."
                        );
                    }

                    if (
                        upscaledTargetFacts.IsValidArchive != true
                        || !string.IsNullOrWhiteSpace(upscaledTargetFacts.Problem)
                    )
                    {
                        string reason = string.IsNullOrWhiteSpace(upscaledTargetFacts.Problem)
                            ? "it did not pass strict archive validation"
                            : upscaledTargetFacts.Problem;
                        throw new InvalidOperationException(
                            $"Refusing to merge base {plan.BaseChapterNumber}: the upscaled target archive is not valid ({reason})."
                        );
                    }
                }

                foreach (ChapterMergePlannedMember member in plan.Members)
                {
                    if (
                        member.IsExistingMergedMember
                        || string.IsNullOrWhiteSpace(member.RelativePath)
                    )
                    {
                        continue;
                    }

                    if (
                        !ChapterArchivePath.TryResolveForMutation(
                            upscaledRoot,
                            member.RelativePath,
                            out string upscaledSourceFullPath,
                            out _
                        ) || !IsEntryPresent(upscaledSourceFullPath)
                    )
                    {
                        continue;
                    }

                    if (
                        !TryGetFact(
                            facts,
                            null,
                            upscaledSourceFullPath,
                            out ChapterMergeFileFacts? upscaledSourceFacts
                        ) || upscaledSourceFacts is null
                    )
                    {
                        throw new InvalidOperationException(
                            $"Refusing to merge '{member.FileName}': no validated file facts are available for the upscaled source archive."
                        );
                    }

                    if (
                        upscaledSourceFacts.IsValidArchive != true
                        || !string.IsNullOrWhiteSpace(upscaledSourceFacts.Problem)
                    )
                    {
                        string reason = string.IsNullOrWhiteSpace(upscaledSourceFacts.Problem)
                            ? "it did not pass strict archive validation"
                            : upscaledSourceFacts.Problem;
                        throw new InvalidOperationException(
                            $"Refusing to merge '{member.FileName}': the upscaled source archive is not valid ({reason})."
                        );
                    }
                }
            }
        }
    }

    /// <summary>
    ///     Executes the given merge plans in two phases: every plan's merged archives are staged
    ///     under the chapter write gate only (no library mutation gate is held while packing), then
    ///     the library mutation gate is reacquired through
    ///     <paramref name="acquirePublishSessionAsync" /> and each staged plan is validated under
    ///     the gate and published in the canonical library gate -> chapter gate -> permit order.
    /// </summary>
    private async Task<List<MergeInfo>> ExecuteJournaledPlansAsync(
        Library library,
        FreshMergeRows rows,
        Dictionary<string, ChapterMergeFileFacts> facts,
        IReadOnlyList<ChapterMergePlan> plans,
        Func<CancellationToken, Task<LibraryMutationSession?>> acquirePublishSessionAsync,
        CancellationToken cancellationToken,
        ChapterMergeJournaledExecutionOptions? executionOptions = null
    )
    {
        if (plans.Count == 0)
        {
            return [];
        }

        ValidateExecutionPlanFacts(library, plans, facts);

        ChapterMergeJournaledExecutionOptions options = executionOptions
            ?? ChapterMergeJournaledExecutionOptions.PlannedDefault;
        var written = new List<(ChapterMergePlan Plan, ChapterMergeWriteResult Result)>();
        var targets = new List<Chapter>();
        string?[] roots = ChapterMergeLibraryMutation.Roots(library);
        bool dbCommitted = false;
        bool dbApplyStarted = false;
        bool saveAttempted = false;
        var witnessHandledJournals = new HashSet<string>(StringComparer.Ordinal);
        ChapterMergeRecoveryMutationGuard? recoveryMutationGuard = null;
        var stagedWrites = new List<StagedPlanWrite>();
        LibraryMutationSession? publishSession = null;

        try
        {
            // Phase A (staging): pack every plan's merged archives into private sibling temps
            // under the chapter write gate only. No library mutation gate is held here, so the
            // expensive copy/ZIP work never holds the library gate, and no journal, backup or
            // target is written before the under-gate validation in phase B.
            foreach (ChapterMergePlan plan in plans)
            {
                string operationId = Guid.NewGuid().ToString("N");
                ChapterMergePlan orderedPlan = plan with
                {
                    ResultingOriginalParts = plan
                        .ResultingOriginalParts.Select(part =>
                            ClonePartForOperation(part, operationId)
                        )
                        .ToList(),
                };
                if (
                    string.IsNullOrWhiteSpace(orderedPlan.TargetRelativePath)
                    || string.IsNullOrWhiteSpace(orderedPlan.TargetFileName)
                    || (orderedPlan.TargetChapterId is null && !options.AllowNewTargetChapterRow)
                )
                {
                    throw new InvalidOperationException(
                        $"Merge plan for base {plan.BaseChapterNumber} has no target chapter row or path."
                    );
                }

                if (
                    !ChapterArchivePath.TryResolveForMutation(
                        library.NotUpscaledLibraryPath,
                        orderedPlan.TargetRelativePath,
                        out string targetFullPath,
                        out string targetPathError
                    )
                )
                {
                    throw new InvalidOperationException(
                        $"Refusing to merge base {plan.BaseChapterNumber}: {targetPathError}."
                    );
                }

                ExtractedMetadata targetMetadata = BuildPlanTargetMetadata(
                    rows.Manga,
                    orderedPlan,
                    facts
                );
                (
                    List<ChapterMergeConsumedFileCandidate> additionalNormal,
                    List<ChapterMergeConsumedFileCandidate> additionalUpscaled
                ) = BuildAdditionalConsumedCandidates(library, rows.Chapters, orderedPlan);
                string? upscaledTargetFullPath = !string.IsNullOrWhiteSpace(
                    library.UpscaledLibraryPath
                )
                    ? ChapterArchivePath.In(
                        library.UpscaledLibraryPath,
                        orderedPlan.TargetRelativePath
                    )
                    : null;
                int? profileId = null;
                List<int?> distinctProfiles = plan
                    .Members.Select(member => member.UpscalerProfileId)
                    .Distinct()
                    .ToList();
                if (distinctProfiles.Count == 1)
                {
                    profileId = distinctProfiles[0];
                }

                bool buildsUpscaledPlan =
                    orderedPlan.UpscalePlan.Action
                    is ChapterMergeUpscaledAction.MergeUpscaledParts
                        or ChapterMergeUpscaledAction.RebuildUpscaledParts;
                ChapterMergeFileFacts? expectedTargetFacts = null;
                if (
                    TryGetFact(
                        facts,
                        orderedPlan.TargetRelativePath,
                        targetFullPath,
                        out ChapterMergeFileFacts? targetFacts
                    )
                )
                {
                    expectedTargetFacts = targetFacts;
                }

                ChapterMergeFileFacts? expectedUpscaledTargetFacts = null;
                if (
                    buildsUpscaledPlan
                    && !string.IsNullOrWhiteSpace(upscaledTargetFullPath)
                    && TryGetFact(
                        facts,
                        null,
                        upscaledTargetFullPath,
                        out ChapterMergeFileFacts? upscaledTargetFacts
                    )
                )
                {
                    expectedUpscaledTargetFacts = upscaledTargetFacts;
                }

                string? expectedTargetPreHash =
                    expectedTargetFacts is { Exists: true }
                    && !string.IsNullOrWhiteSpace(expectedTargetFacts.ContentHash)
                        ? expectedTargetFacts.ContentHash
                        : null;
                int? expectedTargetPageCount =
                    expectedTargetFacts is { Exists: true }
                    && expectedTargetFacts.EffectivePageCount > 0
                        ? expectedTargetFacts.EffectivePageCount
                        : null;
                IReadOnlyList<string>? expectedTargetPageNames = expectedTargetFacts
                    is { Exists: true, PageNames.Count: > 0 }
                    ? expectedTargetFacts.PageNames
                    : null;
                string? expectedUpscaledTargetPreHash =
                    expectedUpscaledTargetFacts is { Exists: true }
                    && !string.IsNullOrWhiteSpace(expectedUpscaledTargetFacts.ContentHash)
                        ? expectedUpscaledTargetFacts.ContentHash
                        : null;
                int? expectedUpscaledTargetPageCount =
                    expectedUpscaledTargetFacts is { Exists: true }
                    && expectedUpscaledTargetFacts.EffectivePageCount > 0
                        ? expectedUpscaledTargetFacts.EffectivePageCount
                        : null;
                IReadOnlyList<string>? expectedUpscaledTargetPageNames = expectedUpscaledTargetFacts
                    is { Exists: true, PageNames.Count: > 0 }
                    ? expectedUpscaledTargetFacts.PageNames
                    : null;

                var expectedUpscaledSourceFacts = new List<ChapterMergeFileFacts>();
                if (!string.IsNullOrWhiteSpace(library.UpscaledLibraryPath) && buildsUpscaledPlan)
                {
                    foreach (ChapterMergePlannedMember member in orderedPlan.Members)
                    {
                        if (
                            member.IsExistingMergedMember
                            || string.IsNullOrWhiteSpace(member.RelativePath)
                        )
                        {
                            continue;
                        }

                        if (
                            ChapterArchivePath.TryResolveForMutation(
                                library.UpscaledLibraryPath,
                                member.RelativePath,
                                out string upscaledSourceFullPath,
                                out _
                            )
                            && TryGetFact(
                                facts,
                                null,
                                upscaledSourceFullPath,
                                out ChapterMergeFileFacts? upscaledSourceFacts
                            )
                            && upscaledSourceFacts is not null
                        )
                        {
                            expectedUpscaledSourceFacts.Add(upscaledSourceFacts);
                        }
                    }
                }

                var request = new ChapterMergeWriteRequest
                {
                    Plan = orderedPlan,
                    OperationId = operationId,
                    LibraryRoot = library.NotUpscaledLibraryPath,
                    AdditionalSourceRoots = options.AdditionalSourceRoots,
                    UpscaledLibraryRoot = library.UpscaledLibraryPath,
                    LibraryId = library.Id,
                    MangaId = rows.Manga.Id,
                    TargetChapterId = orderedPlan.TargetChapterId,
                    TargetFullPath = targetFullPath,
                    TargetRelativePath = orderedPlan.TargetRelativePath,
                    TargetFileName = orderedPlan.TargetFileName,
                    TargetMetadata = targetMetadata,
                    // Staging runs without a library gate; PublishAsync receives the reacquired
                    // session explicitly.
                    Session = null,
                    FileSystem = fileSystem,
                    RequestUpscaled = buildsUpscaledPlan,
                    ClearUpscaled =
                        orderedPlan.UpscalePlan.Action
                            == ChapterMergeUpscaledAction.ClearUpscaledAndRequeue
                        || orderedPlan.ClearUpscaled,
                    UpscaledTargetFullPath = upscaledTargetFullPath,
                    UpscaledTargetRelativePath = orderedPlan.TargetRelativePath,
                    UpscaledProfileId = profileId,
                    WriteMetadata = true,
                    ExpectedTargetPreHash = expectedTargetPreHash,
                    ExpectedTargetPageCount = expectedTargetPageCount,
                    ExpectedTargetPageNames = expectedTargetPageNames,
                    ExpectedUpscaledTargetPreHash = expectedUpscaledTargetPreHash,
                    ExpectedUpscaledTargetPageCount = expectedUpscaledTargetPageCount,
                    ExpectedUpscaledTargetPageNames = expectedUpscaledTargetPageNames,
                    ExpectedUpscaledSourceFacts = expectedUpscaledSourceFacts,
                    AdditionalConsumedFiles = additionalNormal,
                    AdditionalConsumedUpscaledFiles = additionalUpscaled,
                };

                IReadOnlyList<string> chapterWritePaths =
                    ChapterMergeJournaledWriter.CollectExclusiveWritePaths(request);
                using IDisposable chapterGate = await ChapterArchiveWriteGate.AcquireExclusiveAsync(
                    chapterWritePaths,
                    cancellationToken
                );
                using IDisposable chapterPermit = ArchiveMutationPermit.CreateScope(
                    chapterWritePaths
                );

                BeforeJournaledWriteHookForTest.Value?.Invoke(orderedPlan);
                ChapterMergeJournaledWriter.StagedWrite staged =
                    await ChapterMergeJournaledWriter.StageAsync(
                        request,
                        metadataHandlingService,
                        logger,
                        cancellationToken,
                        upscalerJsonHandlingService
                    );
                stagedWrites.Add(
                    new StagedPlanWrite(orderedPlan, request, chapterWritePaths, staged)
                );
            }

            // Sibling plans in one batch can share a destination directory that only the first
            // staging plan created (for example two new merge targets in the same missing series
            // directory). Record the union of staging-created directories in every plan's journal
            // and staged cleanup before publishing, so whichever sibling rolls back last removes
            // the now-empty directory instead of leaving it behind because only its creator knew.
            List<string> sharedCreatedDirectories =
                ChapterMergeStagingDirectories.MergeTrackedDirectories(
                    stagedWrites.SelectMany(stagedWrite => stagedWrite.Staged.CreatedDirectories)
                );
            if (sharedCreatedDirectories.Count > 0)
            {
                foreach (StagedPlanWrite stagedWrite in stagedWrites)
                {
                    stagedWrite.Staged.MergeCreatedDirectories(sharedCreatedDirectories);
                }
            }

            // Phase B (publish): acquire the library mutation gate with no chapter gate held
            // (canonical order library gate -> chapter gate -> permit) and publish each staged
            // plan after the under-gate revalidation of the protected-original snapshot and every
            // staged input.
            publishSession = await acquirePublishSessionAsync(cancellationToken);
            if (publishSession is null)
            {
                throw new InvalidOperationException(
                    $"Refusing to publish merged chapter parts for library {library.Id}: no complete fresh original archive index is available under the library mutation gate. No files were changed."
                );
            }

            LibraryMutationSession publish = publishSession;
            recoveryMutationGuard = ChapterMergeRecoveryMutationGuard.CreateForLibrary(
                dbContext,
                library,
                publish.Batch,
                logger
            );

            foreach (StagedPlanWrite stagedWrite in stagedWrites)
            {
                using IDisposable chapterGate = await ChapterArchiveWriteGate.AcquireExclusiveAsync(
                    stagedWrite.ChapterWritePaths,
                    cancellationToken
                );
                using IDisposable chapterPermit = ArchiveMutationPermit.CreateScope(
                    stagedWrite.ChapterWritePaths
                );

                ChapterMergeWriteResult writeResult =
                    await ChapterMergeJournaledWriter.PublishAsync(
                        stagedWrite.Request,
                        stagedWrite.Staged,
                        publish,
                        metadataHandlingService,
                        logger,
                        cancellationToken
                    );
                if (writeResult.UpscaledCleared)
                {
                    // Record the required full-upscale requeue in the durable journal before the
                    // database save, independent of the caller (including ingest, which defers
                    // live task scheduling), so crash recovery cannot finalize without it.
                    await ChapterMergeJournal.UpdatePhaseAsync(
                        writeResult.JournalPath,
                        ChapterMergeJournalPhase.Published,
                        mutate: record =>
                        {
                            record.PostCommit ??= new ChapterMergeJournalPostCommitActions();
                            record.PostCommit.RequiresFullUpscale = true;
                        },
                        cancellationToken: cancellationToken
                    );
                }

                written.Add((stagedWrite.Plan, writeResult));
            }

            dbApplyStarted = true;
            foreach ((ChapterMergePlan plan, ChapterMergeWriteResult writeResult) in written)
            {
                Chapter target = await ApplyMergeWriteToDatabaseAsync(
                    rows,
                    plan,
                    writeResult,
                    cancellationToken,
                    options.AllowNewTargetChapterRow
                );
                targets.Add(target);
            }

            bool allCommitted = true;
            bool unresolvedCommit = false;
            witnessHandledJournals.Clear();
            saveAttempted = true;
            try
            {
                await LibraryGraphMutationVersioning.SaveGraphChangesAsync(
                    dbContext,
                    roots,
                    publish,
                    ct => ChapterRowWriteGuard.GuardedSaveChangesAsync(dbContext, ct),
                    cancellationToken
                );
                dbCommitted = true;
            }
            catch (Exception ex)
            {
                allCommitted = true;
                var rollbackRecoveries = new List<ChapterMergeRecoveryResult>();
                foreach ((_, ChapterMergeWriteResult writeResult) in written)
                {
                    ChapterMergeRecoveryResult recovery =
                        await ChapterMergeJournalRecovery.RecoverAsync(
                            writeResult.JournalPath,
                            GetJournalDbCommitStateAsync,
                            publish.Batch,
                            logger,
                            CancellationToken.None,
                            HandleRecoveryPostCommitActionsAsync,
                            recoveryMutationGuard
                        );
                    witnessHandledJournals.Add(writeResult.JournalPath);
                    switch (recovery.Outcome)
                    {
                        case ChapterMergeRecoveryOutcome.RolledBack:
                            allCommitted = false;
                            rollbackRecoveries.Add(recovery);
                            break;
                        case ChapterMergeRecoveryOutcome.RolledForward:
                            // Only a resolution whose witness confirms the commit is treated as
                            // committed; a rolled-forward outcome without that confirmation is
                            // still unresolved and must not let the save failure pass as success.
                            if (!recovery.DbCommitted)
                            {
                                unresolvedCommit = true;
                                logger.LogError(
                                    "Merge journal {JournalPath} rolled forward after a save failure without a confirmed committed witness: {Reason}",
                                    writeResult.JournalPath,
                                    recovery.Reason
                                );
                            }

                            break;
                        case ChapterMergeRecoveryOutcome.NeedsAttention:
                        case ChapterMergeRecoveryOutcome.LeftUntouched:
                        default:
                            // Unknown witness, missing/untouched journal or a failed post-commit
                            // action: the journal and files stay untouched for retry; never treat
                            // this as a rollback of committed journals or as a successful commit.
                            unresolvedCommit = true;
                            logger.LogError(
                                "Merge journal {JournalPath} needs attention after a save failure ({Outcome}): {Reason}",
                                writeResult.JournalPath,
                                recovery.Outcome,
                                recovery.Reason
                            );
                            break;
                    }
                }

                // Batch-wide created-directory cleanup after every sibling journal in this save
                // failure has been recovered: the creator may have rolled back first while a
                // sibling still held the last target or journal in the shared new directory.
                foreach (ChapterMergeRecoveryResult recovery in rollbackRecoveries)
                {
                    ChapterMergeJournalRecovery.CleanupRecordedCreatedEmptyDirectories(
                        recovery.JournalRead.Record,
                        logger
                    );
                }

                if (!allCommitted || unresolvedCommit)
                {
                    if (dbContext is not null)
                    {
                        dbContext.ChangeTracker.Clear();
                    }

                    ExceptionDispatchInfo.Capture(ex).Throw();
                }

                dbCommitted = true;
            }

            foreach ((_, ChapterMergeWriteResult writeResult) in written)
            {
                try
                {
                    await ChapterMergeJournal.UpdatePhaseAsync(
                        writeResult.JournalPath,
                        ChapterMergeJournalPhase.DbCommitted,
                        cancellationToken: cancellationToken
                    );
                }
                catch (Exception ex)
                {
                    logger.LogWarning(
                        ex,
                        "Could not update merge journal {JournalPath} to DbCommitted.",
                        writeResult.JournalPath
                    );
                }
            }

            // Align each merged target's per-page metadata rows with the marker actually published
            // on disk: upscaled outputs are synced from their archive marker (the schema-2 marker
            // the writer staged for complete pages, or the legacy schema-1 policy result), non-upscaled outputs keep no rows (the atomic clear in
            // the database apply already removed them for existing targets; this is the
            // idempotent safety net for every path). A crash before this point leaves IsUpscaled
            // targets to the startup backfill and non-upscaled targets already clean; failures
            // here never fail the committed merge.
            if (chapterUpscaleSyncService is not null || pageMetadataService is not null)
            {
                for (int i = 0; i < written.Count; i++)
                {
                    (_, ChapterMergeWriteResult writeResult) = written[i];
                    Chapter target = targets[i];
                    try
                    {
                        if (writeResult.UpscaledWritten)
                        {
                            string? upscaledPath = writeResult.UpscaledTargetFullPath;
                            if (
                                string.IsNullOrWhiteSpace(upscaledPath)
                                && !string.IsNullOrWhiteSpace(library.UpscaledLibraryPath)
                            )
                            {
                                upscaledPath = ChapterArchivePath.In(
                                    library.UpscaledLibraryPath,
                                    writeResult.TargetRelativePath
                                );
                            }

                            if (upscaledPath is not null && chapterUpscaleSyncService is not null)
                            {
                                ChapterUpscaleSyncResult syncResult =
                                    await chapterUpscaleSyncService.SyncChapterAsync(
                                        target.Id,
                                        upscaledPath,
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
                                        "Merged upscaled chapter {ChapterId} did not sync from '{Path}' after the merge commit ({Outcome}).",
                                        target.Id,
                                        upscaledPath,
                                        syncResult.Outcome
                                    );
                                }
                            }
                        }
                        else if (pageMetadataService is not null)
                        {
                            await pageMetadataService.ClearChapterPageMetadataAsync(
                                target.Id,
                                cancellationToken
                            );
                        }
                    }
                    catch (Exception ex)
                    {
                        logger.LogError(
                            ex,
                            "Could not sync per-page upscale metadata for merged chapter {ChapterId} after the commit; the startup backfill recovers upscaled targets and non-upscaled rows were already cleared with the commit.",
                            target.Id
                        );
                    }
                }
            }

            if (options.ManageUpscaleTasks)
            {
                for (int i = 0; i < written.Count; i++)
                {
                    (ChapterMergePlan plan, ChapterMergeWriteResult writeResult) = written[i];
                    Chapter target = targets[i];
                    bool scheduled = await HandleJournaledUpscaleTasksAsync(
                        library,
                        rows,
                        target,
                        plan,
                        writeResult,
                        cancellationToken
                    );
                    if (scheduled && writeResult.UpscaledCleared)
                    {
                        try
                        {
                            await ChapterMergeJournal.UpdatePhaseAsync(
                                writeResult.JournalPath,
                                ChapterMergeJournalPhase.DbCommitted,
                                mutate: record => record.PostCommit = null,
                                cancellationToken: cancellationToken
                            );
                        }
                        catch (Exception ex)
                        {
                            logger.LogWarning(
                                ex,
                                "Could not clear the post-commit upscale requirement on merge journal {JournalPath}.",
                                writeResult.JournalPath
                            );
                        }
                    }
                }
            }

            foreach ((_, ChapterMergeWriteResult writeResult) in written)
            {
                try
                {
                    ChapterMergeRecoveryResult recovery =
                        await ChapterMergeJournalRecovery.RecoverAsync(
                            writeResult.JournalPath,
                            GetJournalDbCommitStateAsync,
                            publish.Batch,
                            logger,
                            cancellationToken,
                            HandleRecoveryPostCommitActionsAsync,
                            recoveryMutationGuard
                        );
                    if (recovery.Outcome == ChapterMergeRecoveryOutcome.NeedsAttention)
                    {
                        logger.LogError(
                            "Merge journal {JournalPath} needs attention after commit: {Reason}",
                            writeResult.JournalPath,
                            recovery.Reason
                        );
                    }
                }
                catch (Exception ex)
                {
                    logger.LogWarning(
                        ex,
                        "Merge cleanup for journal {JournalPath} failed; the journal remains for recovery.",
                        writeResult.JournalPath
                    );
                }
            }

            return written
                .Select(
                    (entry, index) =>
                        new MergeInfo(
                            new FoundChapter(
                                entry.Result.TargetFileName,
                                entry.Result.TargetRelativePath,
                                ChapterStorageType.Cbz,
                                entry.Result.TargetMetadata
                            ),
                            entry.Result.ResultingOriginalParts.ToList(),
                            entry.Plan.BaseChapterNumber
                        )
                        {
                            TargetChapterId = targets[index].Id,
                            UpscaledCleared = entry.Result.UpscaledCleared,
                        }
                )
                .ToList();
        }
        catch
        {
            if (dbApplyStarted && dbContext is not null)
            {
                // Tracked mutations from earlier plans in this batch must never survive a failed
                // apply: the files for every plan are about to be rolled back, so a later scoped
                // SaveChanges would otherwise commit rows that reference removed archives.
                dbContext.ChangeTracker.Clear();
            }

            // Release the temps of plans that were staged but never published (the publish loop
            // aborted before reaching them, or their own PublishAsync did not own them yet) before
            // rollback recovery runs, so another plan's staging temp cannot mask an empty
            // staging-created directory when the rollback cleanup checks emptiness.
            var publishedJournalPaths = new HashSet<string>(
                written.Select(entry => entry.Result.JournalPath),
                StringComparer.Ordinal
            );
            foreach (StagedPlanWrite stagedWrite in stagedWrites)
            {
                if (!publishedJournalPaths.Contains(stagedWrite.Staged.JournalPath))
                {
                    stagedWrite.Staged.Dispose();
                }
            }

            if (written.Count > 0)
            {
                var rollbackRecoveries = new List<ChapterMergeRecoveryResult>();
                foreach ((_, ChapterMergeWriteResult writeResult) in written)
                {
                    if (witnessHandledJournals.Contains(writeResult.JournalPath))
                    {
                        // The save-failure handler already resolved this journal through the
                        // canonical witness (or intentionally left it NeedsAttention). Never force
                        // a NotCommitted rollback over that resolution from the outer catch.
                        continue;
                    }

                    try
                    {
                        // Only a failure before SaveChanges was attempted is definitively
                        // uncommitted. Once SaveChanges was attempted, the canonical witness decides
                        // (a forced NotCommitted rollback could delete a committed or unknown journal).
                        Func<
                            ChapterMergeJournalRecord,
                            CancellationToken,
                            Task<ChapterMergeDbCommitState>
                        > witness =
                            saveAttempted || dbCommitted
                                ? GetJournalDbCommitStateAsync
                                : (_, _) => Task.FromResult(ChapterMergeDbCommitState.NotCommitted);
                        ChapterMergeRecoveryResult recovery =
                            await ChapterMergeJournalRecovery.RecoverAsync(
                                writeResult.JournalPath,
                                witness,
                                publishSession?.Batch,
                                logger,
                                CancellationToken.None,
                                HandleRecoveryPostCommitActionsAsync,
                                recoveryMutationGuard
                            );
                        if (recovery.Outcome == ChapterMergeRecoveryOutcome.RolledBack)
                        {
                            rollbackRecoveries.Add(recovery);
                        }
                        else if (recovery.Outcome == ChapterMergeRecoveryOutcome.NeedsAttention)
                        {
                            logger.LogError(
                                "Merge cleanup for journal {JournalPath} needs attention: {Reason}",
                                writeResult.JournalPath,
                                recovery.Reason
                            );
                        }
                    }
                    catch (Exception recoveryEx)
                    {
                        logger.LogError(
                            recoveryEx,
                            "Merge recovery for journal {JournalPath} failed.",
                            writeResult.JournalPath
                        );
                    }
                }

                // Batch-wide created-directory cleanup after every sibling journal rollback so the
                // last rollback removes a shared new directory even when an earlier sibling (or a
                // journal without its own recorded directories) was the one that created it.
                foreach (ChapterMergeRecoveryResult recovery in rollbackRecoveries)
                {
                    ChapterMergeJournalRecovery.CleanupRecordedCreatedEmptyDirectories(
                        recovery.JournalRead.Record,
                        logger
                    );
                }
            }

            throw;
        }
        finally
        {
            // The reacquired session publishes the mutation version while the library gate is
            // still held; unpublished staged temps are reclaimed on every failure/cancel path.
            if (publishSession is not null)
            {
                await publishSession.DisposeAsync();
            }

            foreach (StagedPlanWrite stagedWrite in stagedWrites)
            {
                stagedWrite.Staged.Dispose();
            }
        }
    }

    private async Task<Chapter> ApplyMergeWriteToDatabaseAsync(
        FreshMergeRows rows,
        ChapterMergePlan plan,
        ChapterMergeWriteResult writeResult,
        CancellationToken cancellationToken,
        bool allowNewTargetChapterRow = false
    )
    {
        int? targetId = plan.TargetChapterId;
        Chapter? target = null;
        if (targetId is int existingTargetId)
        {
            target = await dbContext
                .Chapters.Include(chapter => chapter.Manga)
                .FirstOrDefaultAsync(chapter => chapter.Id == existingTargetId, cancellationToken);
            if (target is null)
            {
                throw new InvalidOperationException(
                    $"Merge target chapter row {existingTargetId} no longer exists."
                );
            }
        }
        else if (allowNewTargetChapterRow)
        {
            Manga? trackedManga = await dbContext
                .MangaSeries.Include(manga => manga.Library)
                .FirstOrDefaultAsync(manga => manga.Id == rows.Manga.Id, cancellationToken);
            if (trackedManga is null)
            {
                throw new InvalidOperationException(
                    $"Merge target manga row {rows.Manga.Id} no longer exists."
                );
            }

            target = new Chapter
            {
                FileName = writeResult.TargetFileName,
                RelativePath = writeResult.TargetRelativePath,
                Manga = trackedManga,
                MangaId = trackedManga.Id,
            };
            dbContext.Chapters.Add(target);
        }
        else
        {
            throw new InvalidOperationException(
                $"Merge plan for base {plan.BaseChapterNumber} has no target chapter row."
            );
        }

        target.FileName = writeResult.TargetFileName;
        target.RelativePath = writeResult.TargetRelativePath;
        if (writeResult.UpscaledWritten)
        {
            target.IsUpscaled = true;
            target.UpscalerProfileId = writeResult.UpscaledProfileId;
        }
        else
        {
            target.IsUpscaled = false;
            target.UpscalerProfileId = null;

            // A merged output that is genuinely original/non-upscaled must not keep the target's
            // per-page rows or sync state. Removing them as tracked deletes commits them in the
            // same SaveChanges as the row updates, so a crash can never leave stale rows behind
            // for a non-upscaled target. (Consumed part rows cascade with their chapter rows; a
            // new target row has none.)
            if (targetId is int clearTargetId)
            {
                List<ChapterPageUpscale> pageRows = await dbContext
                    .ChapterPageUpscales.Where(row => row.ChapterPage.ChapterId == clearTargetId)
                    .ToListAsync(cancellationToken);
                if (pageRows.Count > 0)
                {
                    dbContext.ChapterPageUpscales.RemoveRange(pageRows);
                }

                List<ChapterUpscaleSyncState> syncStates = await dbContext
                    .ChapterUpscaleSyncStates.Where(state => state.ChapterId == clearTargetId)
                    .ToListAsync(cancellationToken);
                if (syncStates.Count > 0)
                {
                    dbContext.ChapterUpscaleSyncStates.RemoveRange(syncStates);
                }
            }
        }

        MergedChapterInfo? info = targetId is int lookupTargetId
            ? await dbContext.MergedChapterInfos.FirstOrDefaultAsync(
                merged => merged.ChapterId == lookupTargetId,
                cancellationToken
            )
            : null;
        if (info is null && plan.ExistingMergedChapterInfoId is int existingInfoId)
        {
            info = await dbContext.MergedChapterInfos.FirstOrDefaultAsync(
                merged => merged.Id == existingInfoId,
                cancellationToken
            );
        }

        if (info is null)
        {
            info = targetId is int existingId
                ? new MergedChapterInfo { ChapterId = existingId, CreatedAt = DateTime.UtcNow }
                : new MergedChapterInfo { Chapter = target, CreatedAt = DateTime.UtcNow };
            dbContext.MergedChapterInfos.Add(info);
        }

        info.MergedChapterNumber = plan.BaseChapterNumber;
        info.OriginalParts = writeResult
            .ResultingOriginalParts.Select(ClonePartForOperation)
            .ToList();

        HashSet<int> resultingIds = writeResult
            .ResultingOriginalParts.Select(part => part.OriginalChapterId)
            .Where(id => id is not null)
            .Select(id => id!.Value)
            .ToHashSet();
        foreach (ChapterMergePlannedMember member in plan.NewMembers)
        {
            if (member.ChapterId is int memberId)
            {
                resultingIds.Add(memberId);
            }
        }

        HashSet<int> currentIds = rows.Chapters.Select(chapter => chapter.Id).ToHashSet();
        List<int> removeIds = resultingIds
            .Where(id => targetId is null || id != targetId.Value)
            .Where(currentIds.Contains)
            .ToList();
        if (removeIds.Count > 0)
        {
            List<Chapter> consumedRows = await dbContext
                .Chapters.Where(chapter => removeIds.Contains(chapter.Id))
                .ToListAsync(cancellationToken);
            if (consumedRows.Count != removeIds.Count)
            {
                List<int> missingIds = removeIds
                    .Where(id => consumedRows.All(chapter => chapter.Id != id))
                    .ToList();
                throw new DbUpdateConcurrencyException(
                    $"Refusing to apply merge for base {plan.BaseChapterNumber}: consumed chapter row(s) {string.Join(", ", missingIds)} were removed concurrently after the merge plan was built."
                );
            }

            dbContext.Chapters.RemoveRange(consumedRows);
        }

        return target;
    }

    private async Task<bool> HandleJournaledUpscaleTasksAsync(
        Library library,
        FreshMergeRows rows,
        Chapter target,
        ChapterMergePlan plan,
        ChapterMergeWriteResult writeResult,
        CancellationToken cancellationToken
    )
    {
        try
        {
            HashSet<int> memberIds = writeResult
                .ResultingOriginalParts.Select(part => part.OriginalChapterId)
                .Where(id => id is not null)
                .Select(id => id!.Value)
                .ToHashSet();
            foreach (ChapterMergePlannedMember member in plan.NewMembers)
            {
                if (member.ChapterId is int id)
                {
                    memberIds.Add(id);
                }
            }

            var taskChapters = new List<Chapter> { target };
            taskChapters.AddRange(
                rows.Chapters.Where(chapter =>
                        chapter.Id != target.Id && memberIds.Contains(chapter.Id)
                    )
                    .OrderBy(chapter => chapter.FileName, StringComparer.OrdinalIgnoreCase)
            );
            var mergedFound = new FoundChapter(
                writeResult.TargetFileName,
                writeResult.TargetRelativePath,
                ChapterStorageType.Cbz,
                writeResult.TargetMetadata
            );
            var mergeInfo = new MergeInfo(
                mergedFound,
                writeResult.ResultingOriginalParts.ToList(),
                plan.BaseChapterNumber
            )
            {
                TargetChapterId = target.Id,
            };
            UpscaledMergeResult upscaledResult = writeResult.UpscaledWritten
                ? UpscaledMergeResult.CompleteMerge(writeResult.ResultingOriginalParts.Count)
                : UpscaledMergeResult.NoUpscaledContent();
            Task? task = upscaleTaskManager?.HandleUpscaleTaskManagementAsync(
                taskChapters,
                mergeInfo,
                library,
                upscaledResult,
                cancellationToken
            );
            if (task is not null)
            {
                await task;
            }

            return true;
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Upscale task management failed for merged chapter {ChapterId}.",
                target.Id
            );
            return false;
        }
    }

    /// <summary>
    ///     Reacquires the library mutation session for the publish phase after the merge staging
    ///     released the planning session. Fast path: reacquire the gate and validate the released
    ///     session's immutable index snapshot against the new batch's mutation versions, so an
    ///     unchanged, journal-free library needs no second full index load. A stale, incomplete,
    ///     uncovered or journal-pending library falls back to the full under-gate acquisition
    ///     (fresh index load plus pending-journal recovery); null from both paths fails closed.
    /// </summary>
    private async Task<LibraryMutationSession?> AcquirePublishSessionAsync(
        LibraryMutationSession releasedSession,
        Func<CancellationToken, Task<LibraryMutationSession?>> fullAcquisitionAsync,
        CancellationToken cancellationToken
    )
    {
        if (
            releasedSession.Index is { IsComplete: true, IsStale: false }
            && !ChapterMergePendingRecovery.HasPendingJournals(releasedSession.LibraryRoots)
        )
        {
            LibraryMutationSession? reused = await LibraryMutationSession.TryAcquireAsync(
                releasedSession.LibraryRoots,
                releasedSession.Index,
                freshOriginalsLoader: null,
                logger,
                cancellationToken
            );
            if (reused is not null)
            {
                return reused;
            }
        }

        return await fullAcquisitionAsync(cancellationToken);
    }

    private async Task<LibraryMutationSession?> AcquireMergeSessionAndRecoverAsync(
        Library library,
        string operation,
        CancellationToken cancellationToken
    )
    {
        string?[] libraryRoots = ChapterMergeLibraryMutation.Roots(library);
        string?[] roots = libraryRoots;
        bool journalsPending = ChapterMergePendingRecovery.HasPendingJournals(libraryRoots);
        if (journalsPending)
        {
            IReadOnlyList<string> additionalRoots =
                await ChapterMergePendingRecovery.ReadPendingJournalAdditionalRootsAsync(
                    dbContext!,
                    library,
                    libraryRoots,
                    cancellationToken
                );
            roots = ChapterMergePendingRecovery.CombineRoots(libraryRoots, additionalRoots);
        }

        return await AcquireSessionAndRecoverJournalsAsync(
            library,
            libraryRoots,
            roots,
            journalsPending,
            (requiredRoots, ct) =>
                ChapterMergePendingRecovery.LoadFreshRecoveryIndexAsync(
                    dbContext!,
                    library,
                    requiredRoots,
                    ct
                ),
            operation,
            cancellationToken
        );
    }

    /// <summary>
    ///     Acquires a library mutation session covering <paramref name="journalScanRoots" /> plus the
    ///     configured additional roots declared by pending journals discovered under the held gate,
    ///     retrying with the combined roots when a journal replaces or appears while the gate is
    ///     awaited. The recovered session is returned held for the caller's operation; any failure
    ///     or uncovered root fails closed after disposing the session.
    /// </summary>
    private async Task<LibraryMutationSession?> AcquireSessionAndRecoverJournalsAsync(
        Library library,
        string?[] journalScanRoots,
        string?[] initialSessionRoots,
        bool journalsPending,
        Func<string?[], CancellationToken, Task<OriginalArchiveIndex>> freshIndexLoader,
        string operation,
        CancellationToken cancellationToken
    )
    {
        const int maxSessionAcquisitionAttempts = 4;
        string?[] sessionRoots = initialSessionRoots;
        bool forceFreshEnumeration = journalsPending;
        IReadOnlyList<string> configuredIngestRoots =
            await ChapterMergePendingRecovery.LoadConfiguredIngestRootsAsync(
                dbContext!,
                library,
                cancellationToken
            );
        IReadOnlyList<string> allowedAdditionalRoots =
            ChapterMergePendingRecovery.BuildAllowedRoots(configuredIngestRoots);

        for (int attempt = 0; attempt < maxSessionAcquisitionAttempts; attempt++)
        {
            string?[] attemptRoots = sessionRoots;
            LibraryMutationSession? session = await LibraryMutationSession.TryAcquireAsync(
                attemptRoots,
                snapshot: null,
                freshOriginalsLoader: ct => freshIndexLoader(attemptRoots, ct),
                logger,
                cancellationToken
            );
            if (session is null)
            {
                logger.LogError(
                    "Refusing to {Operation} for library {LibraryId}: no complete fresh original archive index is available under the library mutation gate.",
                    operation,
                    library.Id
                );
                return null;
            }

            bool transferOwnership = false;
            try
            {
                // The caller holds the library mutation gate. When a pre-gate probe found pending
                // journals (or a retry discovered new roots), re-walk fresh under the gate so a journal
                // replaced or written while the session was waiting is recovered instead of acting on
                // a stale list. With no pre-gate indication (the cached empty fast path), default
                // enumeration still re-walks if any app-driven journal write/delete advanced the
                // generation while the gate was awaited.
                IReadOnlyList<string> journalPaths =
                    ChapterMergePendingRecovery.EnumerateJournalPaths(
                        journalScanRoots,
                        forceRefresh: forceFreshEnumeration
                    );
                if (journalPaths.Count == 0)
                {
                    transferOwnership = true;
                    return session;
                }

                IReadOnlyList<string> additionalRoots =
                    await ChapterMergePendingRecovery.ReadAdditionalRootsFromJournalPathsAsync(
                        journalPaths,
                        allowedAdditionalRoots,
                        cancellationToken
                    );
                string?[] requiredRoots = ChapterMergePendingRecovery.CombineRoots(
                    journalScanRoots,
                    additionalRoots
                );
                if (!session.Batch.CoversAll(requiredRoots))
                {
                    string?[] combinedRoots = ChapterMergePendingRecovery.CombineRoots(
                        sessionRoots,
                        requiredRoots
                    );
                    if (attempt + 1 >= maxSessionAcquisitionAttempts)
                    {
                        logger.LogError(
                            "Refusing to {Operation} for library {LibraryId}: pending merge journals discovered under the held library mutation gate require roots not covered by the acquired session batch after {Attempts} attempts; journals and files were left untouched.",
                            operation,
                            library.Id,
                            maxSessionAcquisitionAttempts
                        );
                        return null;
                    }

                    sessionRoots = combinedRoots;
                    forceFreshEnumeration = true;
                    continue;
                }

                string? recoveryConflict = await RecoverPendingMergeJournalPathsAsync(
                    library,
                    session,
                    journalPaths,
                    cancellationToken
                );
                if (recoveryConflict is not null)
                {
                    logger.LogError(
                        "Refusing to {Operation} for library {LibraryId}: pending merge/revert journal recovery needs attention ({Reason}). No files or database rows were changed.",
                        operation,
                        library.Id,
                        recoveryConflict
                    );
                    return null;
                }

                transferOwnership = true;
                return session;
            }
            finally
            {
                if (!transferOwnership)
                {
                    await session.DisposeAsync();
                }
            }
        }

        logger.LogError(
            "Refusing to {Operation} for library {LibraryId}: pending merge journal recovery could not acquire a session covering every discovered journal root.",
            operation,
            library.Id
        );
        return null;
    }

    /// <summary>
    ///     Recovers pending journals under the held library mutation session. Returns null on
    ///     success or a conflict reason when any journal needs attention; callers must refuse the
    ///     merge/ingest operation in that case instead of racing an unresolved journal.
    /// </summary>
    private async Task<string?> RecoverPendingMergeJournalPathsAsync(
        Library library,
        LibraryMutationSession session,
        IReadOnlyList<string> journalPaths,
        CancellationToken cancellationToken
    )
    {
        var conflicts = new List<string>();
        var rollbackRecoveries = new List<ChapterMergeRecoveryResult>();
        ChapterMergeRecoveryMutationGuard mutationGuard =
            ChapterMergeRecoveryMutationGuard.CreateForLibrary(
                dbContext!,
                library,
                session.Batch,
                logger
            );
        foreach (string journal in journalPaths)
        {
            try
            {
                ChapterMergeRecoveryResult recovery =
                    await ChapterMergeJournalRecovery.RecoverAsync(
                        journal,
                        GetJournalDbCommitStateAsync,
                        session.Batch,
                        logger,
                        cancellationToken,
                        HandleRecoveryPostCommitActionsAsync,
                        mutationGuard
                    );
                if (recovery.Outcome == ChapterMergeRecoveryOutcome.RolledBack)
                {
                    rollbackRecoveries.Add(recovery);
                }
                else if (recovery.Outcome == ChapterMergeRecoveryOutcome.NeedsAttention)
                {
                    logger.LogError(
                        "Pending merge journal {JournalPath} needs attention: {Reason}",
                        journal,
                        recovery.Reason
                    );
                    conflicts.Add($"{journal}: {recovery.Reason ?? "unresolved conflict"}");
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
                    "Pending merge journal recovery failed for {JournalPath}; it was left untouched.",
                    journal
                );
                conflicts.Add($"{journal}: {ex.Message}");
            }
        }

        // After every pending journal in this batch has been recovered/deleted, retry cleanup of
        // the recorded created directories: a sibling (possibly an old journal without recorded
        // directories) that deleted the last target/journal may have uncovered an empty directory
        // owned by an earlier journal's record.
        foreach (ChapterMergeRecoveryResult recovery in rollbackRecoveries)
        {
            ChapterMergeJournalRecovery.CleanupRecordedCreatedEmptyDirectories(
                recovery.JournalRead.Record,
                logger
            );
        }

        return conflicts.Count > 0 ? string.Join("; ", conflicts) : null;
    }

    private async Task<ChapterMergeDbCommitState> GetJournalDbCommitStateAsync(
        ChapterMergeJournalRecord record,
        CancellationToken cancellationToken
    ) =>
        await ChapterMergePendingRecovery.GetDbCommitStateAsync(
            dbContext,
            record,
            cancellationToken
        );

    private async Task HandleRecoveryPostCommitActionsAsync(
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

        if (record.Kind == ChapterMergeJournalKind.Revert)
        {
            await ChapterMergePostCommitRecoveryCore.HandleRevertAsync(
                dbContext!,
                upscalerJsonHandlingService: null,
                taskQueue,
                request,
                record,
                postCommit,
                cancellationToken,
                taskScheduler
            );
            return;
        }

        await ChapterMergePostCommitRecoveryCore.HandleMergeAsync(
            dbContext!,
            upscaleTaskManager,
            request,
            record,
            postCommit,
            cancellationToken,
            taskScheduler
        );
    }

    private ApplicationDbContext? TryCreateFreshDbContext()
    {
        if (dbContext is null)
        {
            return null;
        }

        try
        {
            IDbContextOptions? options = dbContext.GetService<IDbContextOptions>();
            if (options is DbContextOptions<ApplicationDbContext> typed)
            {
                return new ApplicationDbContext(typed);
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not create a fresh DbContext for merge witness checks.");
        }

        return null;
    }

    private async Task<FreshMergeRows?> LoadFreshMergeRowsAsync(
        int mangaId,
        Manga? fallbackManga,
        CancellationToken cancellationToken
    )
    {
        ApplicationDbContext? fresh = TryCreateFreshDbContext();
        if (fresh is not null)
        {
            await using (fresh)
            {
                Manga? manga = await fresh
                    .MangaSeries.AsNoTracking()
                    .Include(m => m.Library)
                        .ThenInclude(l => l.UpscalerProfile)
                    .Include(m => m.OtherTitles)
                    .FirstOrDefaultAsync(m => m.Id == mangaId, cancellationToken);
                if (manga is null)
                {
                    return null;
                }

                List<Chapter> chapters = await fresh
                    .Chapters.AsNoTracking()
                    .Where(chapter => chapter.MangaId == mangaId)
                    .ToListAsync(cancellationToken);
                foreach (Chapter chapter in chapters)
                {
                    chapter.Manga = manga;
                }

                manga.Chapters = chapters;
                List<MergedChapterInfo> mergedInfos = await fresh
                    .MergedChapterInfos.AsNoTracking()
                    .Include(info => info.Chapter)
                    .Where(info => info.Chapter.MangaId == mangaId)
                    .ToListAsync(cancellationToken);
                foreach (MergedChapterInfo info in mergedInfos)
                {
                    if (info.Chapter is not null)
                    {
                        info.Chapter.Manga = manga;
                    }
                }

                return new FreshMergeRows(manga, chapters, mergedInfos);
            }
        }

        if (fallbackManga is null || fallbackManga.Id == 0)
        {
            return null;
        }

        List<Chapter> fallbackChapters = fallbackManga.Chapters.ToList();
        List<MergedChapterInfo> fallbackMerged = await dbContext!
            .MergedChapterInfos.AsNoTracking()
            .Include(info => info.Chapter)
            .Where(info => info.Chapter.MangaId == mangaId)
            .ToListAsync(cancellationToken);
        return new FreshMergeRows(fallbackManga, fallbackChapters, fallbackMerged);
    }

    private async Task<int> ResolveMangaIdAsync(
        IReadOnlyList<Chapter> chapters,
        CancellationToken cancellationToken
    )
    {
        if (chapters.Count == 0)
        {
            return 0;
        }

        Chapter first = chapters[0];
        if (first.MangaId != 0)
        {
            return first.MangaId;
        }

        if (first.Manga?.Id > 0)
        {
            return first.Manga.Id;
        }

        if (dbContext is not null && first.Id != 0)
        {
            if (!dbContext.Entry(first).Reference(chapter => chapter.Manga).IsLoaded)
            {
                await dbContext
                    .Entry(first)
                    .Reference(chapter => chapter.Manga)
                    .LoadAsync(cancellationToken);
            }

            return first.MangaId;
        }

        return 0;
    }

    private async Task<Library?> LoadLibraryForMangaAsync(
        Manga manga,
        CancellationToken cancellationToken
    )
    {
        if (manga?.Id > 0)
        {
            ApplicationDbContext? fresh = TryCreateFreshDbContext();
            if (fresh is not null)
            {
                await using (fresh)
                {
                    Library? library = await fresh
                        .Libraries.AsNoTracking()
                        .Include(l => l.UpscalerProfile)
                        .FirstOrDefaultAsync(
                            l => l.MangaSeries.Any(m => m.Id == manga.Id),
                            cancellationToken
                        );
                    if (library is not null)
                    {
                        return library;
                    }
                }
            }
        }

        if (manga?.Library is not null)
        {
            return manga.Library;
        }

        if (manga is not null && dbContext is not null && manga.Id != 0)
        {
            await dbContext.Entry(manga).Reference(m => m.Library).LoadAsync(cancellationToken);
            return manga.Library;
        }

        return null;
    }

    private async Task<Library?> LoadLibraryForMangaAsync(
        Chapter chapter,
        CancellationToken cancellationToken
    )
    {
        int mangaId = chapter.MangaId != 0 ? chapter.MangaId : chapter.Manga?.Id ?? 0;
        if (mangaId > 0)
        {
            ApplicationDbContext? fresh = TryCreateFreshDbContext();
            if (fresh is not null)
            {
                await using (fresh)
                {
                    Library? library = await fresh
                        .Libraries.AsNoTracking()
                        .Include(l => l.UpscalerProfile)
                        .FirstOrDefaultAsync(
                            l => l.MangaSeries.Any(m => m.Id == mangaId),
                            cancellationToken
                        );
                    if (library is not null)
                    {
                        return library;
                    }
                }
            }
        }

        if (chapter.Manga?.Library is not null)
        {
            return chapter.Manga.Library;
        }

        return null;
    }

    private async Task<ChapterMergePlanResult> PlanWithTargetFactsAsync(
        FreshMergeRows rows,
        IEnumerable<Chapter> candidateChapters,
        IEnumerable<MergedChapterInfo> mergedInfos,
        ChapterMergeOptions options,
        Dictionary<string, ChapterMergeFileFacts> facts,
        CancellationToken cancellationToken,
        IReadOnlyList<ChapterMergeChapter>? ingestCandidateChapters = null,
        ChapterMergeProbeMode probeMode = ChapterMergeProbeMode.Full,
        ISet<string>? fullProbedKeys = null
    )
    {
        List<Chapter> candidates = candidateChapters.ToList();
        List<MergedChapterInfo> merged = mergedInfos.ToList();
        ChapterMergePlanResult result = new();
        for (int attempt = 0; attempt < 2; attempt++)
        {
            ChapterMergeSnapshot snapshot = ChapterMergeSnapshotBuilder.FromManga(
                rows.Manga,
                candidates,
                merged,
                ingestCandidates: null,
                knownChapterNumbers: null,
                ingestCandidateChapters: ingestCandidateChapters
            ) with
            {
                FileFacts = facts,
            };
            result = ChapterMergePlanner.CreatePlan(snapshot, options);
            bool addedFact = false;
            foreach (ChapterMergePlan plan in result.Plans)
            {
                if (
                    plan.Action
                    is not (
                        ChapterMergePlanAction.CreateNewMerge
                        or ChapterMergePlanAction.ExtendExistingMerged
                        or ChapterMergePlanAction.RebuildExistingMerged
                        or ChapterMergePlanAction.QuarantineOrphan
                    )
                )
                {
                    continue;
                }

                string? relative = plan.TargetRelativePath;
                string? full = plan.TargetFullPath;
                if (string.IsNullOrWhiteSpace(relative))
                {
                    continue;
                }

                if (
                    !ChapterArchivePath.TryResolveForMutation(
                        rows.Manga.Library.NotUpscaledLibraryPath,
                        relative,
                        out string resolvedFull,
                        out string error
                    )
                )
                {
                    if (
                        !TryGetFact(
                            facts,
                            relative,
                            null,
                            out ChapterMergeFileFacts? existingInvalid
                        ) || !string.IsNullOrWhiteSpace(existingInvalid?.FullPath)
                    )
                    {
                        UpsertFact(
                            facts,
                            new ChapterMergeFileFacts
                            {
                                RelativePath = relative,
                                FullPath = full,
                                Exists = true,
                                IsValidArchive = false,
                                Problem = error,
                            },
                            relative
                        );
                        addedFact = true;
                    }

                    continue;
                }

                string targetProbeKey = NormalizePathKey(resolvedFull);
                if (string.IsNullOrEmpty(targetProbeKey))
                {
                    targetProbeKey = resolvedFull;
                }

                bool hasTargetFact =
                    TryGetFact(facts, relative, resolvedFull, out ChapterMergeFileFacts? _)
                    && (
                        probeMode != ChapterMergeProbeMode.Full
                        || fullProbedKeys is null
                        || fullProbedKeys.Contains(targetProbeKey)
                    );
                if (hasTargetFact)
                {
                    continue;
                }

                ChapterMergeFileFacts probed =
                    probeMode == ChapterMergeProbeMode.Light
                        ? await ChapterMergeFileProbe.ProbePlanningAsync(
                            resolvedFull,
                            relative,
                            cancellationToken
                        )
                        : await ChapterMergeFileProbe.ProbeAsync(
                            resolvedFull,
                            relative,
                            cancellationToken
                        );
                probed = await AttachJournalFactsAsync(
                    probed,
                    rows.Manga.Library.NotUpscaledLibraryPath,
                    cancellationToken
                );
                UpsertFact(facts, probed, relative);
                if (probeMode == ChapterMergeProbeMode.Full)
                {
                    fullProbedKeys?.Add(targetProbeKey);
                }

                addedFact = true;
            }

            if (!addedFact)
            {
                break;
            }
        }

        return result;
    }

    private ExtractedMetadata BuildPlanTargetMetadata(
        Manga manga,
        ChapterMergePlan plan,
        IReadOnlyDictionary<string, ChapterMergeFileFacts> facts
    )
    {
        ChapterMergePlannedMember? first = plan.Members.FirstOrDefault();
        string? originalTitle = first?.Metadata?.ChapterTitle
            ?? first?.ExistingOriginalPart?.Metadata?.ChapterTitle;
        if (
            string.IsNullOrWhiteSpace(originalTitle)
            && first is not null
            && !string.IsNullOrWhiteSpace(first.RelativePath)
            && facts.TryGetValue(first.RelativePath, out ChapterMergeFileFacts? memberFacts)
        )
        {
            originalTitle = memberFacts.Metadata?.ChapterTitle;
        }

        if (string.IsNullOrWhiteSpace(originalTitle))
        {
            originalTitle = Path.GetFileNameWithoutExtension(
                first?.FileName ?? plan.BaseChapterNumber
            );
        }

        string? mergedTitle = GenerateMergedChapterTitle(originalTitle, plan.BaseChapterNumber);
        return new ExtractedMetadata(
            manga.PrimaryTitle ?? string.Empty,
            mergedTitle,
            plan.BaseChapterNumber
        ).CheckAndCorrect();
    }

    private static (
        List<ChapterMergeConsumedFileCandidate> Normal,
        List<ChapterMergeConsumedFileCandidate> Upscaled
    ) BuildAdditionalConsumedCandidates(
        Library library,
        List<Chapter> freshChapters,
        ChapterMergePlan plan
    )
    {
        var normal = new List<ChapterMergeConsumedFileCandidate>();
        var upscaled = new List<ChapterMergeConsumedFileCandidate>();
        HashSet<int> ids = plan
            .ResultingOriginalParts.Select(part => part.OriginalChapterId)
            .Where(id => id is not null)
            .Select(id => id!.Value)
            .Concat(
                plan.Members.Select(member => member.ChapterId)
                    .Where(id => id is not null)
                    .Select(id => id!.Value)
            )
            .ToHashSet();
        int? targetId = plan.TargetChapterId;
        foreach (Chapter chapter in freshChapters)
        {
            if (chapter.Id == targetId || !ids.Contains(chapter.Id))
            {
                continue;
            }

            if (
                ChapterArchivePath.TryResolveForMutation(
                    library.NotUpscaledLibraryPath,
                    chapter.RelativePath,
                    out string fullPath,
                    out _
                )
            )
            {
                normal.Add(
                    new ChapterMergeConsumedFileCandidate(
                        fullPath,
                        chapter.RelativePath,
                        chapter.Id,
                        null,
                        "OriginalPart"
                    )
                );
            }

            if (
                !string.IsNullOrWhiteSpace(library.UpscaledLibraryPath)
                && ChapterArchivePath.TryResolveForMutation(
                    library.UpscaledLibraryPath,
                    chapter.RelativePath,
                    out string upscaledFullPath,
                    out _
                )
            )
            {
                upscaled.Add(
                    new ChapterMergeConsumedFileCandidate(
                        upscaledFullPath,
                        chapter.RelativePath,
                        chapter.Id,
                        null,
                        "UpscaledPart"
                    )
                );
            }
        }

        return (normal, upscaled);
    }

    private static OriginalChapterPart ClonePartForOperation(
        OriginalChapterPart part,
        string operationId
    ) =>
        new()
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
            OperationId = operationId,
        };

    private static OriginalChapterPart ClonePartForOperation(OriginalChapterPart part) =>
        ClonePartForOperation(part, part.OperationId ?? string.Empty);

    #endregion

    #endregion
}

/// <summary>
///     Shared library-gate/version helpers for the chapter-merge mutation flows. Files owned by the
///     merge flow use these so every destructive write goes through the shared library mutation gate
///     and validates a versioned, current, root-covering original archive index under that gate.
/// </summary>
internal static class ChapterMergeLibraryMutation
{
    public static string?[] Roots(Library library) =>
        [library.NotUpscaledLibraryPath, library.UpscaledLibraryPath];

    public static string?[] Roots(params string?[] roots) =>
        roots.Where(root => !string.IsNullOrWhiteSpace(root)).ToArray();

    public static bool IsVersionedAndCurrentCovering(
        OriginalArchiveIndex? index,
        IEnumerable<string?> roots,
        LibraryMutationBatch? knownBatch = null
    ) => LibraryMutationValidation.TryValidateVersionedSnapshot(index, roots, knownBatch, out _);

    /// <summary>
    ///     True only when <paramref name="index" /> is complete, current for the library mutation
    ///     version, covers <paramref name="roots" /> and was captured for exactly that root set,
    ///     decided by the shared exact-root reuse predicate (reusing
    ///     <paramref name="knownBatch" />'s resolved root set as a zero-probe subset proof when it
    ///     covers every required root). A wider snapshot covering the required roots is not
    ///     reusable: it may reflect library configuration the caller has since changed.
    /// </summary>
    public static bool IsVersionedCurrentForExactRootSet(
        OriginalArchiveIndex? index,
        IEnumerable<string?> roots,
        LibraryMutationBatch? knownBatch = null
    ) =>
        LibraryMutationValidation.TryValidateVersionedSnapshotForExactRootReuse(
            index,
            roots,
            knownBatch,
            out _
        );

    /// <summary>
    ///     Fresh-loader body that runs while the library mutation gate is held. Returns
    ///     <paramref name="snapshot" /> only when it is complete, current for the library mutation
    ///     version, covers every required root and was captured for exactly the required root set;
    ///     otherwise reloads through <paramref name="reload" />. The reloaded snapshot must pass the
    ///     same exact-root validation before it is returned, so every caller fails closed (logging
    ///     and throwing) when no current, complete, root-covering snapshot for exactly the required
    ///     root set is available.
    /// </summary>
    public static async Task<OriginalArchiveIndex> LoadFreshUnderHeldGateAsync(
        OriginalArchiveIndex? snapshot,
        IEnumerable<string?> roots,
        Func<CancellationToken, Task<OriginalArchiveIndex?>> reload,
        string operation,
        ILogger logger,
        CancellationToken cancellationToken
    )
    {
        string?[] rootArray = roots.ToArray();
        if (IsVersionedCurrentForExactRootSet(snapshot, rootArray))
        {
            return snapshot!;
        }

        OriginalArchiveIndex? reloaded = await reload(cancellationToken);
        if (reloaded is null)
        {
            logger.LogError(
                "Refusing to {Operation}: no complete fresh original archive index is available under the held library mutation gate. All files were preserved.",
                operation
            );
            throw new InvalidOperationException(
                $"Refusing to {operation}: no complete fresh original archive index is available under the held library mutation gate."
            );
        }

        if (
            !LibraryMutationValidation.TryValidateVersionedSnapshotForExactRootReuse(
                reloaded,
                rootArray,
                knownBatch: null,
                out string? reloadFailureReason
            )
        )
        {
            logger.LogError(
                "Refusing to {Operation}: no complete fresh original archive index for the exact required library root set is available under the held library mutation gate ({Reason}). All files were preserved.",
                operation,
                reloadFailureReason
            );
            throw new InvalidOperationException(
                $"Refusing to {operation}: no complete fresh original archive index is available under the held library mutation gate ({reloadFailureReason})."
            );
        }

        return reloaded;
    }
}
