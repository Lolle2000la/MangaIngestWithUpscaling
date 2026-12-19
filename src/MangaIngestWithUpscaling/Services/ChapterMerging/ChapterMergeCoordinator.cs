using System.IO.Compression;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.Analysis;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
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
            ChapterMergeResult mergeResult =
                await chapterPartMerger.ProcessExistingChapterPartsAsync(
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
            string seriesLibraryPath = Path.Combine(
                library.NotUpscaledLibraryPath,
                PathEscaper.EscapeFileName(manga.PrimaryTitle!)
            );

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
                    cancellationToken
                );
            }

            await dbContext.SaveChangesAsync(cancellationToken);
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

        // Get all chapter numbers for processing
        HashSet<string> allChapterNumbers = manga
            .Chapters.Select(c => ChapterNumberHelper.ExtractChapterNumber(c.FileName))
            .Where(n => n != null)
            .Cast<string>()
            .ToHashSet();

        // Perform the merge using ChapterPartMerger
        ChapterMergeResult mergeResult = await chapterPartMerger.ProcessExistingChapterPartsAsync(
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

            // Snapshot the parts' stored paths before the merge rewrites the primary row.
            Dictionary<string, string> partRelativePaths = CapturePartRelativePaths(chapters);

            // Handle merging of upscaled versions if they exist
            UpscaledMergeResult upscaledMergeResult = await HandleUpscaledChapterMergingAsync(
                chapters,
                mergeInfo,
                library,
                seriesLibraryPath,
                partRelativePaths,
                cancellationToken
            );

            // Update database records to reflect the merge
            await UpdateDatabaseForMergeAsync(mergeInfo, chapters, cancellationToken);

            // Handle upscale task management with information about partial merging. Run it before
            // the part files are deleted so a cancelled apply cannot recreate them; delete in a
            // finally so a failure after the rows are dropped still removes them.
            try
            {
                await upscaleTaskManager.HandleUpscaleTaskManagementAsync(
                    chapters,
                    mergeInfo,
                    library,
                    upscaledMergeResult,
                    cancellationToken
                );
            }
            finally
            {
                DeleteOriginalChapterPartFiles(mergeInfo, partRelativePaths, library);
            }

            await dbContext.SaveChangesAsync(cancellationToken);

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
                var (mergedChapter, originalParts) = await chapterPartMerger.MergeChapterPartsAsync(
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
                await UpdateDatabaseForMergeAsync(mergeInfo, originalChapters, cancellationToken);

                // Once the database rows are gone the original part files must not survive, or the
                // integrity checker can re-import them as new chapters. Delete them in a finally so a
                // failure in either async step below still removes them. The success path still runs
                // the delete after HandleUpscaleTaskManagementAsync, which cancels in-flight applies
                // that would otherwise recreate the files.
                try
                {
                    // Handle merging of upscaled versions if they exist
                    UpscaledMergeResult upscaledMergeResult =
                        await HandleUpscaledChapterMergingAsync(
                            originalChapters,
                            mergeInfo,
                            library,
                            seriesLibraryPath,
                            partRelativePaths,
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
                }
                finally
                {
                    // Delete original chapter part files now that the tasks that rewrite them are
                    // cancelled (or the steps failed after the rows were already dropped).
                    DeleteOriginalChapterPartFiles(mergeInfo, partRelativePaths, library);
                }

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
        await dbContext.SaveChangesAsync(cancellationToken);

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
        if (rootDecision.Action == ArchiveMutationDecision.Refuse)
        {
            logger.LogError(
                "Refusing to merge upscaled chapter parts for base number {BaseNumber} in library {LibraryId}: {Reason}. The upscaled parts and originals were preserved.",
                mergeInfo.BaseChapterNumber,
                library.Id,
                rootDecision.Reason
            );
            return UpscaledMergeResult.NoUpscaledContent();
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
            cancellationToken
        );

        return UpscaledMergeResult.PartialMerge(upscaledParts.Count, missingUpscaledParts.Count);
    }

    private async Task MergeAllUpscaledPartsAsync(
        List<FoundChapter> upscaledParts,
        MergeInfo mergeInfo,
        Library library,
        string upscaledSeriesPath,
        CancellationToken cancellationToken
    )
    {
        try
        {
            var (upscaledMergedChapter, upscaledOriginalParts) =
                await chapterPartMerger.MergeChapterPartsAsync(
                    upscaledParts,
                    library.UpscaledLibraryPath!, // Base library path for resolving relative paths
                    upscaledSeriesPath, // Target directory for the merged chapter file
                    mergeInfo.BaseChapterNumber,
                    mergeInfo.MergedChapter.Metadata,
                    null,
                    cancellationToken
                );

            // Clean up original upscaled chapter part files after successful merging
            foreach (FoundChapter upscaledPart in upscaledParts)
            {
                try
                {
                    string upscaledPartFilePath = ChapterArchivePath.In(
                        library.UpscaledLibraryPath!,
                        upscaledPart.RelativePath
                    );
                    if (File.Exists(upscaledPartFilePath))
                    {
                        File.Delete(upscaledPartFilePath);
                        logger.LogInformation(
                            "Deleted original upscaled chapter part file: {FilePath}",
                            upscaledPartFilePath
                        );
                    }
                }
                catch (Exception deleteEx)
                {
                    logger.LogError(
                        deleteEx,
                        "Failed to delete original upscaled chapter part file: {PartFileName}",
                        upscaledPart.FileName
                    );
                }
            }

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
        CancellationToken cancellationToken
    )
    {
        try
        {
            // Create partial merged upscaled chapter from existing parts
            var (partialUpscaledChapter, _) = await chapterPartMerger.MergeChapterPartsAsync(
                existingUpscaledParts,
                library.UpscaledLibraryPath!,
                upscaledSeriesPath,
                mergeInfo.BaseChapterNumber,
                mergeInfo.MergedChapter.Metadata,
                null,
                cancellationToken
            );

            // Clean up the individual upscaled part files that were merged
            foreach (FoundChapter upscaledPart in existingUpscaledParts)
            {
                try
                {
                    string upscaledPartFilePath = ChapterArchivePath.In(
                        library.UpscaledLibraryPath!,
                        upscaledPart.RelativePath
                    );
                    if (File.Exists(upscaledPartFilePath))
                    {
                        File.Delete(upscaledPartFilePath);
                        logger.LogDebug(
                            "Deleted merged upscaled chapter part file: {FilePath}",
                            upscaledPartFilePath
                        );
                    }
                }
                catch (Exception deleteEx)
                {
                    logger.LogError(
                        deleteEx,
                        "Failed to delete upscaled chapter part file: {PartFileName}",
                        upscaledPart.FileName
                    );
                }
            }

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

    /// <summary>
    /// Deletes the part archives a merge consumed, at the paths their own rows recorded.
    /// </summary>
    /// <remarks>
    /// The stored path is the only evidence of where a part file is; a series directory rebuilt
    /// from the title can point at an unrelated file when the row was written with another spelling.
    /// </remarks>
    private void DeleteOriginalChapterPartFiles(
        MergeInfo mergeInfo,
        IReadOnlyDictionary<string, string> partRelativePaths,
        Library library
    )
    {
        // Delete original chapter part files from filesystem
        foreach (OriginalChapterPart originalPart in mergeInfo.OriginalParts)
        {
            if (!partRelativePaths.TryGetValue(originalPart.FileName, out string? partRelativePath))
            {
                logger.LogWarning(
                    "Skipping deletion of original chapter part file {PartFileName}: no stored path known",
                    originalPart.FileName
                );
                continue;
            }

            try
            {
                string partFilePath = ChapterArchivePath.In(
                    library.NotUpscaledLibraryPath,
                    partRelativePath
                );
                if (File.Exists(partFilePath))
                {
                    File.Delete(partFilePath);
                    logger.LogInformation(
                        "Deleted original chapter part file: {FilePath}",
                        partFilePath
                    );
                }
                else
                {
                    logger.LogWarning(
                        "Original chapter part file not found for deletion: {FilePath}",
                        partFilePath
                    );
                }
            }
            catch (Exception deleteEx)
            {
                logger.LogError(
                    deleteEx,
                    "Failed to delete original chapter part file: {PartFileName}",
                    originalPart.FileName
                );
            }
        }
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

            // Add the new parts to the existing merged chapter file
            await AddPartsToExistingMergedChapterAsync(
                existingMergedChapter,
                mergeInfo.OriginalParts,
                library,
                upscaled: false,
                seriesLibraryPath,
                cancellationToken
            );

            // Handle upscaled versions if they exist
            await HandleUpscaledChapterAdditionAsync(
                newChapterParts,
                mergeInfo,
                library,
                seriesLibraryPath,
                existingMergedChapter,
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
                cancellationToken
            );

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

    private async Task AddPartsToExistingMergedChapterAsync(
        Chapter existingMergedChapter,
        List<OriginalChapterPart> newParts,
        Library library,
        bool upscaled,
        string seriesLibraryPath,
        CancellationToken cancellationToken
    )
    {
        // The chapter's stored path, not one recomputed from the title: the revert gates on the same
        // string, and a title-derived path can differ from it.
        string existingMergedFilePath = ChapterArchivePath.In(
            existingMergedChapter,
            upscaled ? library.UpscaledLibraryPath! : library.NotUpscaledLibraryPath
        );

        if (!File.Exists(existingMergedFilePath))
        {
            throw new InvalidOperationException(
                localizer["Error_ExistingMergedChapterFileNotFound", existingMergedFilePath]
            );
        }

        // The updated chapter is built beside the merged chapter, not under the system temp directory:
        // staging there made the publish a cross-device copy that rewrote the chapter in place. The
        // gate keeps a merge and any other rewrite of this chapter from publishing over each other.
        using IDisposable chapterLock = await ChapterArchiveWriteGate.AcquireAsync(
            existingMergedFilePath,
            cancellationToken
        );
        using AtomicFileReplacement replacement = AtomicFileReplacement.Begin(
            existingMergedFilePath,
            "merge",
            logger
        );

        // Copy the existing merged chapter to temp location for modification
        File.Copy(existingMergedFilePath, replacement.TempPath);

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

                // Delete the original new part file
                try
                {
                    File.Delete(newPartFilePath);
                    logger.LogInformation(
                        "Deleted original new part file: {FilePath}",
                        newPartFilePath
                    );
                }
                catch (Exception deleteEx)
                {
                    logger.LogError(
                        deleteEx,
                        "Failed to delete original new part file: {FilePath}",
                        newPartFilePath
                    );
                }
            }
        }

        // Publish the updated merged file; Dispose removes the copy if anything above threw.
        replacement.Commit(fileSystem);
        logger.LogDebug("Updated existing merged file: {FilePath}", existingMergedFilePath);
    }

    private async Task HandleUpscaledChapterAdditionAsync(
        List<Chapter> newChapterParts,
        MergeInfo mergeInfo,
        Library library,
        string seriesLibraryPath,
        Chapter existingMergedChapter,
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
        if (rootDecision.Action == ArchiveMutationDecision.Refuse)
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
            await AddPartsToExistingMergedChapterAsync(
                existingMergedChapter,
                mergeInfo.OriginalParts,
                library,
                upscaled: true,
                upscaledSeriesPath,
                cancellationToken
            );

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
        if (rootDecision.Action == ArchiveMutationDecision.Refuse)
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
            try
            {
                File.Delete(upscaledChapterPath);
                logger.LogInformation(
                    "Removed outdated upscaled version of merged chapter {FileName} due to new parts addition",
                    existingMergedChapter.FileName
                );
            }
            catch (Exception ex)
            {
                logger.LogWarning(
                    ex,
                    "Failed to remove outdated upscaled version of merged chapter {FileName}",
                    existingMergedChapter.FileName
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

        // Snapshot the parts' stored paths before the merge rewrites the primary row.
        Dictionary<string, string> partRelativePaths = CapturePartRelativePaths(originalChapters);

        // Handle merging of upscaled versions if they exist
        UpscaledMergeResult upscaledMergeResult = await HandleUpscaledChapterMergingAsync(
            originalChapters,
            mergeInfo,
            library,
            seriesLibraryPath,
            partRelativePaths,
            cancellationToken
        );

        // Update database records to reflect the merge
        await UpdateDatabaseForMergeAsync(mergeInfo, originalChapters, cancellationToken);

        // Handle upscale task management with information about partial merging. This cancels any
        // in-flight apply for a part, so it must run before the part files are deleted: a cancelled
        // apply observes its token before swapping its replacement in (see SplitApplicationService),
        // and deleting first would let a still-running apply recreate the file the merge just removed.
        // Delete in a finally so a failure in the async step still removes the files once the rows are
        // already dropped, leaving no orphaned part files behind.
        try
        {
            await upscaleTaskManager.HandleUpscaleTaskManagementAsync(
                originalChapters,
                mergeInfo,
                library,
                upscaledMergeResult,
                cancellationToken
            );
        }
        finally
        {
            DeleteOriginalChapterPartFiles(mergeInfo, partRelativePaths, library);
        }
    }

    #endregion
}
