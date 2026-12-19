using System.IO.Compression;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.Analysis;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.ChapterManagement;
using MangaIngestWithUpscaling.Shared.Data.Analysis;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.ChapterRecognition;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using Microsoft.EntityFrameworkCore;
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
    ILogger<ChapterMergeCoordinator> logger
) : IChapterMergeCoordinator
{
    public async Task ProcessExistingChapterPartsForMergingAsync(
        Manga manga,
        CancellationToken cancellationToken = default
    )
    {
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
                ct => dbContext.SaveChangesAsync(ct),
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
        // Keep the first chapter record and update it to represent the merged chapter
        Chapter primaryChapter = originalChapters.First();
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
        // The merge wrote its output into the series directory under the name the merger chose, so
        // record exactly that: deriving either part again is how a row ends up pointing at nothing.
        primaryChapter.RelativePath = ChapterArchivePath.RelativeKeepingFileName(
            primaryChapter.Manga.PrimaryTitle!,
            mergeInfo.MergedChapter.FileName
        );

        // Create merge tracking record
        var mergedChapterInfo = new MergedChapterInfo
        {
            ChapterId = primaryChapter.Id,
            OriginalParts = mergeInfo.OriginalParts,
            MergedChapterNumber = mergeInfo.BaseChapterNumber,
            CreatedAt = DateTime.UtcNow,
        };

        dbContext.MergedChapterInfos.Add(mergedChapterInfo);

        // Remove the other chapter records
        List<Chapter> chaptersToRemove = originalChapters.Skip(1).ToList();
        dbContext.Chapters.RemoveRange(chaptersToRemove);
    }

    public async Task MergeChaptersAsync(
        List<Chapter> chapters,
        Library library,
        CancellationToken cancellationToken = default
    )
    {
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
                ct => dbContext.SaveChangesAsync(ct),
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
            ct => dbContext.SaveChangesAsync(ct),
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
        if (!decimal.TryParse(chapterNumber, out decimal fullNumber))
        {
            return false;
        }

        string baseNumber = Math.Floor(fullNumber).ToString();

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
        // Extract chapter number from filename
        string? chapterNumber = ChapterNumberHelper.ExtractChapterNumber(chapterFileName);
        if (chapterNumber == null)
        {
            return false;
        }

        // Get all existing merged chapters for this manga
        List<int> seriesChapterIds = manga.Chapters.Select(c => c.Id).ToList();
        List<MergedChapterInfo> mergedChapterInfos = await dbContext
            .MergedChapterInfos.Where(m => seriesChapterIds.Contains(m.ChapterId))
            .ToListAsync(cancellationToken);

        // Check if this chapter filename is already part of any merged chapter
        foreach (MergedChapterInfo mergedInfo in mergedChapterInfos)
        {
            if (mergedInfo.OriginalParts.Any(part => part.FileName == chapterFileName))
            {
                return true;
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
    ///     version, and covers the library roots; otherwise reloads a fresh index from the database
    ///     while holding the library mutation gate. Never manufactures a fresh index out of a stale,
    ///     pre-epoch or unversioned snapshot.
    /// </summary>
    private async Task<OriginalArchiveIndex?> EnsureFreshProtectedOriginalsAsync(
        OriginalArchiveIndex index,
        Library library,
        string operation,
        CancellationToken cancellationToken
    )
    {
        string?[] roots = ChapterMergeLibraryMutation.Roots(library);
        if (ChapterMergeLibraryMutation.IsVersionedAndCurrentCovering(index, roots))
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
                    snapshot: null,
                    freshOriginalsLoader: ct =>
                        OriginalArchiveIndex.LoadForLibraryAsync(dbContext, library, ct),
                    logger,
                    cancellationToken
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
            cancellationToken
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
        CancellationToken cancellationToken
    )
    {
        string?[] roots = ChapterMergeLibraryMutation.Roots(library);
        if (ChapterMergeLibraryMutation.IsVersionedAndCurrentCovering(index, roots))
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
            && ChapterMergeLibraryMutation.IsVersionedAndCurrentCovering(reloaded, roots)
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
                    cancellationToken
                ) ?? currentOriginals;
                if (
                    !ChapterMergeLibraryMutation.IsVersionedAndCurrentCovering(
                        currentOriginals,
                        roots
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
                cancellationToken
            ) ?? currentOriginals;
            if (!ChapterMergeLibraryMutation.IsVersionedAndCurrentCovering(currentOriginals, roots))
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
        CancellationToken cancellationToken
    )
    {
        if (ChapterMergeLibraryMutation.IsVersionedAndCurrentCovering(index, roots))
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
            if (ChapterMergeLibraryMutation.IsVersionedAndCurrentCovering(reloaded, roots))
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

        // The chapter's stored path, not one recomputed from the title: the revert gates on the same
        // string, and a title-derived path can differ from it.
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

        // Canonical lock order: acquire the library mutation session for all owning roots first,
        // then the chapter paths + permit. The session validates a versioned, current, root-covering
        // snapshot under the held library gate (reloading through a fresh loader when stale or
        // pre-epoch) and publishes the mutation version while the library gate is still held on
        // completion or partial failure.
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

        // Modifying the non-upscaled merged archive mutates that chapter's own original; modifying
        // the upscaled archive must stay distinct from every recorded original.
        ArchiveDecision mergedDecision = freshOriginals.Evaluate(
            existingMergedFilePath,
            existingMergedChapter.Id,
            operationTargetsOwnOriginal: !upscaled,
            logger
        );
        if (mergedDecision.Action != ArchiveMutationDecision.Proceed)
        {
            throw new InvalidOperationException(
                $"Refusing to update existing merged chapter at '{existingMergedFilePath}': {mergedDecision.Reason}"
            );
        }

        if (!IsEntryPresent(existingMergedFilePath))
        {
            throw new InvalidOperationException(
                localizer["Error_ExistingMergedChapterFileNotFound", existingMergedFilePath]
            );
        }

        // The updated chapter is built beside the merged chapter, not under the system temp directory.
        // The exclusive gate + permit cover the whole compare -> copy -> edit -> publish sequence, so a
        // merge and any other rewrite of this chapter cannot publish over each other.
        string tempPath = TempSiblingPath.For(existingMergedFilePath, "merge");
        using IDisposable chapterLock = await ChapterArchiveWriteGate.AcquireExclusiveAsync(
            [existingMergedFilePath, tempPath],
            cancellationToken
        );
        using IDisposable mutationPermit = ArchiveMutationPermit.CreateScope([
            existingMergedFilePath,
            tempPath,
        ]);

        // Inside the chapter lock (but with the library gate still held): reload the index under the
        // held library gate if it became stale while waiting, then re-evaluate the protected originals
        // before touching the destination.
        OriginalArchiveIndex? lockedOriginals = await EnsureFreshUnderHeldLibraryGateAsync(
            freshOriginals,
            library,
            operation,
            cancellationToken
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

        if (
            ArchiveFileSafety.ClassifyPathIdentity(existingMergedFilePath, tempPath)
            != PathIdentity.Different
        )
        {
            throw new InvalidOperationException(
                $"Refusing to update existing merged chapter at '{existingMergedFilePath}': the destination and its staging temp could not be proven distinct."
            );
        }

        // First destructive write is the sibling staging temp sweep/copy below; mark before it so a
        // partial failure still invalidates snapshots while the held library gate releases.
        mergeLibrarySession.MarkMutationStarting();
        // No evaluation follows this point in the update flow; invalidate both snapshots so a later
        // destructive operation cannot reuse them even if the publish fails after this write.
        mergeLibrarySession.Index.Invalidate();
        protectedOriginals?.Invalidate();

        using AtomicFileReplacement replacement = AtomicFileReplacement.BeginWithTempPath(
            existingMergedFilePath,
            tempPath,
            logger
        );

        // Re-verify the current target state/identity before copying it as the base of the replacement.
        byte[] snapshotHash = ComputeFileHash(existingMergedFilePath);

        // Copy the existing merged chapter to temp location for modification
        File.Copy(existingMergedFilePath, replacement.TempPath);

        var consumedPartPaths = new List<string>();

        // Add the new parts to the merged chapter
        await using (
            ZipArchive existingArchive = await ZipFile.OpenAsync(
                replacement.TempPath,
                ZipArchiveMode.Update,
                cancellationToken
            )
        )
        {
            // Find the current highest page number in the existing archive
            int currentMaxPageNumber = 0;
            foreach (ZipArchiveEntry entry in existingArchive.Entries)
            {
                if (IsImageFile(entry.Name))
                {
                    string nameWithoutExtension = Path.GetFileNameWithoutExtension(entry.Name);
                    if (int.TryParse(nameWithoutExtension, out int pageNumber))
                    {
                        currentMaxPageNumber = Math.Max(currentMaxPageNumber, pageNumber);
                    }
                }
            }

            int pageCounter = currentMaxPageNumber + 1;

            // Add pages from each new part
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
                    logger.LogWarning("New part file not found: {FilePath}", newPartFilePath);
                    continue;
                }

                // Update the page indices for the new part
                newPart.StartPageIndex = pageCounter;

                await using (
                    ZipArchive newPartArchive = await ZipFile.OpenReadAsync(
                        newPartFilePath,
                        cancellationToken
                    )
                )
                {
                    List<ZipArchiveEntry> imageEntries = newPartArchive
                        .Entries.Where(e => IsImageFile(e.Name) && !e.FullName.EndsWith("/"))
                        .Select(e => new { Entry = e, Name = e.Name })
                        .OrderBy(x => x.Name, NaturalEntryNameComparer.Instance)
                        .Select(x => x.Entry)
                        .ToList();

                    foreach (ZipArchiveEntry entry in imageEntries)
                    {
                        string newPageName = $"{pageCounter:D4}{Path.GetExtension(entry.Name)}";

                        ZipArchiveEntry newEntry = existingArchive.CreateEntry(newPageName);
                        await using (
                            Stream originalStream = await entry.OpenAsync(cancellationToken)
                        )
                        await using (Stream newStream = await newEntry.OpenAsync(cancellationToken))
                        {
                            await originalStream.CopyToAsync(newStream, cancellationToken);
                        }

                        pageCounter++;
                    }
                }

                newPart.EndPageIndex = pageCounter - 1;
                consumedPartPaths.Add(newPartFilePath);
            }
        }

        if (
            !IsEntryPresent(existingMergedFilePath)
            || !ComputeFileHash(existingMergedFilePath).AsSpan().SequenceEqual(snapshotHash)
        )
        {
            throw new InvalidOperationException(
                $"Refusing to publish updated merged chapter at '{existingMergedFilePath}': the destination changed before publish. The existing archive was preserved."
            );
        }

        string directory = Path.GetDirectoryName(existingMergedFilePath)!;
        string extension = Path.GetExtension(existingMergedFilePath);
        string backupPath = Path.Combine(
            directory,
            $"{TempSiblingPath.BackupSafetyPrefix}{Guid.NewGuid():N}{extension}"
        );
        if (IsEntryPresent(backupPath))
        {
            throw new InvalidOperationException(
                $"Refusing to update existing merged chapter at '{existingMergedFilePath}': backup path '{backupPath}' already exists."
            );
        }

        try
        {
            fileSystem.Move(existingMergedFilePath, backupPath, overwrite: false);
        }
        catch (Exception ex)
        {
            bool destinationStill = IsEntryPresent(existingMergedFilePath);
            bool backupExists = IsEntryPresent(backupPath);
            if (destinationStill && !backupExists)
            {
                throw new InvalidOperationException(
                    $"Refusing to replace existing merged chapter '{existingMergedFilePath}': could not back it up to '{backupPath}': {ex.Message}. The existing archive was preserved."
                );
            }

            if (!destinationStill && backupExists)
            {
                bool restored = TryRestoreBackup(backupPath, existingMergedFilePath);
                throw new InvalidOperationException(
                    restored
                        ? $"Could not update existing merged chapter '{existingMergedFilePath}': {ex.Message}; the previous archive was restored from backup."
                        : $"Could not update existing merged chapter '{existingMergedFilePath}': {ex.Message}; restoring the previous archive from backup '{backupPath}' also failed and needs recovery."
                );
            }

            throw new InvalidOperationException(
                $"Could not back up existing merged chapter '{existingMergedFilePath}' to '{backupPath}' ({ex.Message}); ambiguous state requires recovery: destination exists: {destinationStill}, backup exists: {backupExists}."
            );
        }

        bool backupPresent = IsEntryPresent(backupPath);
        bool destinationAfterBackup = IsEntryPresent(existingMergedFilePath);
        if (!backupPresent || destinationAfterBackup)
        {
            bool restored = !destinationAfterBackup
                ? TryRestoreBackup(backupPath, existingMergedFilePath)
                : false;
            throw new InvalidOperationException(
                $"Backup verification failed for existing merged chapter '{existingMergedFilePath}' (backup exists: {backupPresent}, destination still exists: {destinationAfterBackup}); "
                    + (
                        restored
                            ? "the previous archive was restored from backup."
                            : $"needs recovery; backup is at '{backupPath}'."
                    )
            );
        }

        try
        {
            replacement.CommitExclusive(fileSystem);
        }
        catch (Exception ex)
        {
            bool destinationNow = IsEntryPresent(existingMergedFilePath);
            bool tempStill = File.Exists(tempPath);
            if (!destinationNow)
            {
                bool restored = TryRestoreBackup(backupPath, existingMergedFilePath);
                throw new InvalidOperationException(
                    restored
                        ? $"Could not publish updated merged chapter to '{existingMergedFilePath}': {ex.Message}; the previous archive was restored from backup and the staging temp was discarded."
                        : $"Could not publish updated merged chapter to '{existingMergedFilePath}': {ex.Message}; restoring the previous archive from backup '{backupPath}' also failed and needs recovery (staging temp present: {tempStill})."
                );
            }

            if (tempStill)
            {
                throw new InvalidOperationException(
                    $"Publishing updated merged chapter to '{existingMergedFilePath}' failed with ambiguous state ({ex.Message}); backup is at '{backupPath}' and staging temp remains at '{tempPath}', recovery is required."
                );
            }
        }

        bool publishedExists = IsEntryPresent(existingMergedFilePath);
        bool sourceTempRemains = File.Exists(tempPath);
        bool publishedReadable = IsReadableArchiveFile(existingMergedFilePath);
        if (!publishedExists || !publishedReadable || sourceTempRemains)
        {
            bool restored = !publishedExists
                ? TryRestoreBackup(backupPath, existingMergedFilePath)
                : false;
            throw new InvalidOperationException(
                $"Post-publish verification failed for updated merged chapter '{existingMergedFilePath}' (exists: {publishedExists}, readable: {publishedReadable}, source temp remains: {sourceTempRemains}); "
                    + (
                        restored
                            ? "the previous archive was restored from backup."
                            : $"backup is at '{backupPath}' and recovery is required."
                    )
            );
        }

        logger.LogDebug(
            "Updated existing merged file: {FilePath} (previous archive preserved at {BackupPath})",
            existingMergedFilePath,
            backupPath
        );
        return consumedPartPaths;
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

    private static byte[] ComputeFileHash(string path)
    {
        using FileStream stream = File.OpenRead(path);
        return System.Security.Cryptography.SHA256.HashData(stream);
    }

    private static bool IsReadableArchiveFile(string path)
    {
        try
        {
            using FileStream probe = File.OpenRead(path);
            _ = probe.Length;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private bool TryRestoreBackup(string backupPath, string destinationPath)
    {
        try
        {
            if (IsEntryPresent(destinationPath))
            {
                logger.LogWarning(
                    "Could not restore previous merged archive from '{BackupPath}' to '{DestinationPath}' because the destination path already exists; leaving the backup in place.",
                    backupPath,
                    destinationPath
                );
                return false;
            }

            if (!IsEntryPresent(backupPath))
            {
                logger.LogWarning(
                    "Could not restore previous merged archive because backup '{BackupPath}' is missing.",
                    backupPath
                );
                return false;
            }

            fileSystem.Move(backupPath, destinationPath, overwrite: false);
            bool restored = IsEntryPresent(destinationPath) && !IsEntryPresent(backupPath);
            if (!restored)
            {
                logger.LogWarning(
                    "Restoring previous merged archive from backup '{BackupPath}' to '{DestinationPath}' could not be verified; backup remains for recovery.",
                    backupPath,
                    destinationPath
                );
            }

            return restored;
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Could not restore previous merged archive from backup '{BackupPath}' to '{DestinationPath}'; backup remains for recovery.",
                backupPath,
                destinationPath
            );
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
            await taskQueue.RemoveTaskAsync(task);
            logger.LogDebug(
                "Canceled existing upscale task for merged chapter {ChapterId} due to new parts addition",
                existingMergedChapter.Id
            );
        }

        // Mark the chapter as not upscaled since new parts were added
        existingMergedChapter.IsUpscaled = false;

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
        var upscaleTask = new UpscaleTask(existingMergedChapter);
        await taskQueue.EnqueueAsync(upscaleTask);

        logger.LogInformation(
            "Queued new upscale task for existing merged chapter {FileName} (Chapter ID: {ChapterId}) after adding new parts",
            existingMergedChapter.FileName,
            existingMergedChapter.Id
        );
    }

    private static bool IsImageFile(string fileName)
    {
        string extension = Path.GetExtension(fileName).ToLowerInvariant();
        return extension is ".jpg" or ".jpeg" or ".png" or ".gif" or ".bmp" or ".webp" or ".avif";
    }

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
        if (!decimal.TryParse(baseNumber, out decimal baseNum))
            return false;

        foreach (string chapterNumber in allChapterNumbers)
        {
            if (decimal.TryParse(chapterNumber, out decimal num))
            {
                decimal chapterBaseNum = Math.Floor(num);
                if (chapterBaseNum > baseNum)
                    return false;
            }
        }

        return true;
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
        IEnumerable<string?> roots
    )
    {
        if (index is null || index.IsStale || !index.IsComplete)
        {
            return false;
        }

        if (index.GetMutationStaleReason() is not null)
        {
            return false;
        }

        if (index.LibraryMutationVersions.Count == 0)
        {
            return false;
        }

        return LibraryArchiveMutationGate.MutationVersionsCoverRoots(
            index.LibraryMutationVersions,
            roots
        );
    }

    /// <summary>
    ///     Fresh-loader body that runs while the library mutation gate is held: returns
    ///     <paramref name="snapshot" /> only when it is complete, current for the library mutation
    ///     version and covers every required root; otherwise reloads through
    ///     <paramref name="reload" /> and fails closed when no fresh index is available.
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
        if (IsVersionedAndCurrentCovering(snapshot, rootArray))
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

        return reloaded;
    }
}
