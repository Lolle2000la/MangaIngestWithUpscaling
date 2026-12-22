using System.IO.Compression;
using System.Text.RegularExpressions;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Shared.Constants;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.ChapterRecognition;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using Microsoft.Extensions.Localization;

namespace MangaIngestWithUpscaling.Services.ChapterMerging;

/// <summary>
///     Publish-time safety context threaded from a caller that owns the database/library graph into the
///     part merger. When present the merged archive is only published under the exclusive chapter gate
///     after the destination has been validated under the library root and against the protected
///     original archive index (reloaded when stale), and never overwrites an existing entry.
/// </summary>
public sealed record MergePublishGuard(
    string LibraryRoot,
    OriginalArchiveIndex? ProtectedOriginals,
    int OwnerChapterId = 0,
    bool OperationTargetsOwnOriginal = false,
    Func<CancellationToken, Task<OriginalArchiveIndex>>? ReloadProtectedOriginals = null,
    IReadOnlyCollection<string?>? LibraryRoots = null
);

/// <summary>
///     Guarded overloads of <see cref="IChapterPartMerger" />. Kept as a separate interface so callers can
///     pass the protected-original context without changing the established <see cref="IChapterPartMerger" />
///     signatures that test substitutes target.
/// </summary>
public sealed record RestoredChapterPartPublication(
    string FileName,
    string FullPath,
    string ContentHash
);

public interface IChapterPartMergerGuarded : IChapterPartMerger
{
    Task<ChapterMergeResult> ProcessChapterMergingAsync(
        List<FoundChapter> chapters,
        string basePath,
        string outputPath,
        string seriesTitle,
        HashSet<string> existingChapterNumbers,
        Func<FoundChapter, string>? getActualFilePath,
        CancellationToken cancellationToken,
        MergePublishGuard? publishGuard
    );

    Task<ChapterMergeResult> ProcessExistingChapterPartsAsync(
        List<Chapter> existingChapters,
        string libraryPath,
        string seriesTitle,
        HashSet<string> existingChapterNumbers,
        HashSet<int> excludeMergedChapterIds,
        HashSet<string> existingMergedBaseNumbers,
        Dictionary<string, List<string>> existingMergedParts,
        CancellationToken cancellationToken,
        MergePublishGuard? publishGuard
    );

    Task<(
        FoundChapter mergedChapter,
        List<OriginalChapterPart> originalParts
    )> MergeChapterPartsAsync(
        List<FoundChapter> chapterParts,
        string basePath,
        string outputPath,
        string baseChapterNumber,
        ExtractedMetadata targetMetadata,
        Func<FoundChapter, string>? getActualFilePath,
        CancellationToken cancellationToken,
        MergePublishGuard? publishGuard
    );

    Task<List<FoundChapter>> RestoreChapterPartsAsync(
        string mergedChapterPath,
        List<OriginalChapterPart> originalParts,
        string outputDirectory,
        CancellationToken cancellationToken,
        MergePublishGuard? restoreGuard,
        LibraryMutationBatch? heldLibraryBatch = null,
        OriginalArchiveIndex? heldOriginals = null,
        Func<RestoredChapterPartPublication, CancellationToken, Task>? onPartPublishedAsync = null,
        Func<
            RestoredChapterPartPublication,
            string,
            CancellationToken,
            Task
        >? prepareArchiveReplacementAsync = null
    );
}

[RegisterScoped]
public partial class ChapterPartMerger(
    IMetadataHandlingService metadataHandling,
    IStringLocalizer<ChapterPartMerger> localizer,
    ILogger<ChapterPartMerger> logger
) : IChapterPartMergerGuarded
{
    public Dictionary<string, List<FoundChapter>> GroupChapterPartsForMerging(
        IEnumerable<FoundChapter> chapters,
        Func<string, bool> isLastChapter
    )
    {
        var result = new Dictionary<string, List<FoundChapter>>();
        List<FoundChapter> chapterList = chapters.ToList();
        logger.LogDebug(
            "GroupChapterPartsForMerging: Processing {ChapterCount} chapters",
            chapterList.Count
        );

        if (chapterList.Count == 0)
        {
            return result;
        }

        var sourceByKey = new Dictionary<string, FoundChapter>(StringComparer.Ordinal);
        var ingestCandidates = new List<ChapterMergeChapter>(chapterList.Count);
        foreach (FoundChapter chapter in chapterList)
        {
            ChapterMergeChapter dto = ChapterMergeChapter.FromFoundChapter(chapter);
            sourceByKey.TryAdd(MergeLookupKey(dto.FileName, dto.ChapterNumber), chapter);
            ingestCandidates.Add(dto);
        }

        var snapshot = new ChapterMergeSnapshot
        {
            PrimaryTitle = "Series",
            IngestCandidates = ingestCandidates,
        };
        ChapterMergePlanResult planResult = ChapterMergePlanner.CreatePlan(
            snapshot,
            new ChapterMergeOptions
            {
                LatestChapterPredicate = isLastChapter,
                ValidateExistingPageMetadata = false,
            }
        );

        foreach (ChapterMergePlan plan in planResult.Plans)
        {
            if (plan.Action != ChapterMergePlanAction.CreateNewMerge)
            {
                continue;
            }

            var group = new List<FoundChapter>();
            foreach (ChapterMergePlannedMember member in plan.Members)
            {
                if (
                    sourceByKey.TryGetValue(
                        MergeLookupKey(member.FileName, member.ChapterNumber),
                        out FoundChapter? source
                    )
                )
                {
                    group.Add(source);
                }
            }

            if (group.Count > 1)
            {
                result[plan.BaseChapterNumber] = group;
            }
        }

        logger.LogDebug(
            "GroupChapterPartsForMerging: Groups: [{Groups}]",
            string.Join(", ", result.Keys)
        );

        return result;
    }

    /// <summary>
    /// Groups chapters that can be added to existing merged chapters.
    /// This handles individual chapters (like 2.3) that can be added to existing merged chapters (like merged chapter 2).
    /// Only chapters that would form a consecutive sequence with the already-merged parts are included.
    /// </summary>
    /// <param name="chapters">Chapters to analyze</param>
    /// <param name="existingMergedBaseNumbers">Base numbers of existing merged chapters</param>
    /// <param name="existingMergedParts">Dictionary mapping base numbers to lists of already-merged chapter numbers (e.g., "1" -> ["1.1", "1.2"])</param>
    /// <param name="isLastChapter">Function to determine if a chapter group is the latest chapter</param>
    /// <returns>Dictionary where key is base chapter number and value is list of chapters to add to existing merged chapter</returns>
    public Dictionary<string, List<FoundChapter>> GroupChaptersForAdditionToExistingMerged(
        IEnumerable<FoundChapter> chapters,
        HashSet<string> existingMergedBaseNumbers,
        Dictionary<string, List<string>> existingMergedParts,
        Func<string, bool> isLastChapter
    )
    {
        var result = new Dictionary<string, List<FoundChapter>>();
        List<FoundChapter> chapterList = chapters.ToList();
        logger.LogDebug(
            "GroupChaptersForAdditionToExistingMerged: Processing {ChapterCount} chapters, {ExistingMergedCount} existing merged base numbers: [{ExistingMerged}]",
            chapterList.Count,
            existingMergedBaseNumbers.Count,
            string.Join(", ", existingMergedBaseNumbers)
        );

        var sourceByKey = new Dictionary<string, FoundChapter>(StringComparer.Ordinal);
        var candidatesByBase = new Dictionary<
            string,
            List<(ChapterMergeChapter Dto, decimal BaseNumber)>
        >(StringComparer.Ordinal);

        foreach (FoundChapter chapter in chapterList)
        {
            string? chapterNumber = ExtractChapterNumber(chapter);
            if (chapterNumber == null)
            {
                continue;
            }

            if (!ChapterNumberHelper.TryGetBaseChapterNumber(chapterNumber, out string baseNumber))
            {
                continue;
            }

            if (!existingMergedBaseNumbers.Contains(baseNumber))
            {
                continue;
            }

            // Additions to an existing merged row are the continuation of an already-approved merge;
            // the production planner allows them even when the base is the latest chapter, so this
            // helper deliberately does not apply the latest-chapter exclusion here.
            if (!ChapterNumberHelper.IsChapterPartNumber(chapterNumber, baseNumber))
            {
                continue;
            }

            if (!existingMergedParts.ContainsKey(baseNumber))
            {
                continue;
            }

            if (!ChapterNumberHelper.TryGetBaseNumber(chapterNumber, out decimal baseDecimal))
            {
                continue;
            }

            ChapterMergeChapter dto = ChapterMergeChapter.FromFoundChapter(chapter) with
            {
                ChapterNumber = chapterNumber,
            };
            sourceByKey.TryAdd(MergeLookupKey(dto.FileName, dto.ChapterNumber), chapter);
            if (!candidatesByBase.TryGetValue(baseNumber, out var baseCandidates))
            {
                baseCandidates = [];
                candidatesByBase[baseNumber] = baseCandidates;
            }

            baseCandidates.Add((dto, baseDecimal));
        }

        if (candidatesByBase.Count == 0)
        {
            return result;
        }

        var syntheticExisting = new List<ChapterMergeExistingMerged>();
        var ingestCandidates = new List<ChapterMergeChapter>();
        int syntheticId = 0;
        foreach (var (baseNumber, candidates) in candidatesByBase)
        {
            List<string> mergedParts = existingMergedParts[baseNumber];
            var syntheticParts = new List<(string PartNumber, decimal Value)>();
            foreach (string partNumber in mergedParts)
            {
                if (!ChapterNumberHelper.TryParseChapterNumber(partNumber, out decimal partValue))
                {
                    continue;
                }

                syntheticParts.Add((partNumber, partValue));
            }

            syntheticParts.Sort((left, right) => left.Value.CompareTo(right.Value));
            var originalParts = new List<OriginalChapterPart>();
            for (int i = 0; i < syntheticParts.Count; i++)
            {
                originalParts.Add(
                    new OriginalChapterPart
                    {
                        FileName = $"Chapter {syntheticParts[i].PartNumber}.cbz",
                        ChapterNumber = syntheticParts[i].PartNumber,
                        Metadata = new ExtractedMetadata(
                            "Series",
                            null,
                            syntheticParts[i].PartNumber
                        ),
                        PageNames = [$"{i:D4}.jpg"],
                        StartPageIndex = i,
                        EndPageIndex = i,
                    }
                );
            }

            syntheticId++;
            syntheticExisting.Add(
                new ChapterMergeExistingMerged
                {
                    MergedChapterInfoId = syntheticId,
                    ChapterId = -syntheticId,
                    FileName = $"Chapter {baseNumber}.cbz",
                    RelativePath = $"Chapter {baseNumber}.cbz",
                    MergedChapterNumber = baseNumber,
                    OriginalParts = originalParts,
                }
            );
            ingestCandidates.AddRange(candidates.Select(candidate => candidate.Dto));
        }

        var snapshot = new ChapterMergeSnapshot
        {
            PrimaryTitle = "Series",
            IngestCandidates = ingestCandidates,
            ExistingMerged = syntheticExisting,
        };
        ChapterMergePlanResult planResult = ChapterMergePlanner.CreatePlan(
            snapshot,
            new ChapterMergeOptions
            {
                LatestChapterPredicate = isLastChapter,
                ValidateExistingPageMetadata = false,
            }
        );

        foreach (ChapterMergePlan plan in planResult.Plans)
        {
            if (
                plan.Action
                    is not (
                        ChapterMergePlanAction.ExtendExistingMerged
                        or ChapterMergePlanAction.RebuildExistingMerged
                    )
                || plan.NewMembers.Count == 0
            )
            {
                continue;
            }

            var group = new List<FoundChapter>();
            foreach (ChapterMergePlannedMember member in plan.NewMembers)
            {
                if (
                    sourceByKey.TryGetValue(
                        MergeLookupKey(member.FileName, member.ChapterNumber),
                        out FoundChapter? source
                    )
                )
                {
                    group.Add(source);
                }
            }

            if (group.Count > 0)
            {
                result[plan.BaseChapterNumber] = group;
            }
        }

        logger.LogDebug(
            "GroupChaptersForAdditionToExistingMerged: Found {GroupCount} groups for addition to existing merged chapters: [{Groups}]",
            result.Count,
            string.Join(", ", result.Keys)
        );

        return result;
    }

    public Task<ChapterMergeResult> ProcessChapterMergingAsync(
        List<FoundChapter> chapters,
        string basePath,
        string outputPath,
        string seriesTitle,
        HashSet<string> existingChapterNumbers,
        Func<FoundChapter, string>? getActualFilePath = null,
        CancellationToken cancellationToken = default
    ) =>
        ProcessChapterMergingAsync(
            chapters,
            basePath,
            outputPath,
            seriesTitle,
            existingChapterNumbers,
            getActualFilePath,
            cancellationToken,
            publishGuard: null
        );

    public async Task<ChapterMergeResult> ProcessChapterMergingAsync(
        List<FoundChapter> chapters,
        string basePath,
        string outputPath,
        string seriesTitle,
        HashSet<string> existingChapterNumbers,
        Func<FoundChapter, string>? getActualFilePath,
        CancellationToken cancellationToken,
        MergePublishGuard? publishGuard
    )
    {
        try
        {
            if (!chapters.Any())
            {
                return new ChapterMergeResult(chapters, new List<MergeInfo>());
            }

            // Determine which chapters should be merged
            Dictionary<string, List<FoundChapter>> chaptersToMerge = GroupChapterPartsForMerging(
                chapters,
                baseNumber => IsLatestChapter(baseNumber, existingChapterNumbers)
            );

            if (!chaptersToMerge.Any())
            {
                return new ChapterMergeResult(chapters, new List<MergeInfo>());
            }

            var processedChapters = new List<FoundChapter>();
            var mergeInformation = new List<MergeInfo>();
            var processedChapterPaths = new HashSet<string>();

            logger.LogInformation(
                "Processing {GroupCount} groups of chapter parts for merging",
                chaptersToMerge.Count
            );

            // Process each group for merging
            foreach (var (baseNumber, chapterParts) in chaptersToMerge)
            {
                try
                {
                    logger.LogInformation(
                        "Merging {PartCount} chapter parts for base number {BaseNumber}",
                        chapterParts.Count,
                        baseNumber
                    );

                    // Create target metadata for the merged chapter
                    FoundChapter firstPart = chapterParts.First();
                    ExtractedMetadata targetMetadata = firstPart.Metadata with
                    {
                        Series = seriesTitle,
                        Number = baseNumber,
                        ChapterTitle = GenerateMergedChapterTitle(
                            firstPart.Metadata.ChapterTitle,
                            baseNumber
                        ),
                    };

                    // Merge the chapters
                    var (mergedChapter, originalParts) = await MergeChapterPartsAsync(
                        chapterParts,
                        basePath,
                        outputPath,
                        baseNumber,
                        targetMetadata,
                        getActualFilePath,
                        cancellationToken,
                        publishGuard
                    );

                    processedChapters.Add(mergedChapter);
                    mergeInformation.Add(new MergeInfo(mergedChapter, originalParts, baseNumber));

                    // Mark these chapter parts as processed. The input part files are left intact here:
                    // the caller deletes them only after the database changes persist.
                    foreach (FoundChapter part in chapterParts)
                    {
                        processedChapterPaths.Add(part.RelativePath);
                    }

                    logger.LogInformation(
                        "Successfully merged {PartCount} chapter parts into {MergedFileName}",
                        chapterParts.Count,
                        mergedChapter.FileName
                    );
                }
                catch (Exception ex)
                {
                    logger.LogError(
                        ex,
                        "Failed to merge chapter parts for base number {BaseNumber}. Adding original parts individually.",
                        baseNumber
                    );

                    // If merging fails, add the original chapters individually
                    foreach (FoundChapter part in chapterParts)
                    {
                        if (!processedChapterPaths.Contains(part.RelativePath))
                        {
                            processedChapters.Add(part);
                            processedChapterPaths.Add(part.RelativePath);
                        }
                    }
                }
            }

            // Add non-merged chapters to the result
            foreach (FoundChapter chapter in chapters)
            {
                if (!processedChapterPaths.Contains(chapter.RelativePath))
                {
                    processedChapters.Add(chapter);
                }
            }

            logger.LogInformation(
                "Chapter merging completed. Processed {OriginalCount} chapters, resulted in {FinalCount} chapters with {MergeCount} merges performed",
                chapters.Count,
                processedChapters.Count,
                mergeInformation.Count
            );

            return new ChapterMergeResult(processedChapters, mergeInformation);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error during chapter merging. Falling back to original chapters.");
            return new ChapterMergeResult(chapters, new List<MergeInfo>());
        }
    }

    public Task<ChapterMergeResult> ProcessExistingChapterPartsAsync(
        List<Chapter> existingChapters,
        string libraryPath,
        string seriesTitle,
        HashSet<string> existingChapterNumbers,
        HashSet<int> excludeMergedChapterIds,
        HashSet<string> existingMergedBaseNumbers,
        Dictionary<string, List<string>> existingMergedParts,
        CancellationToken cancellationToken = default
    ) =>
        ProcessExistingChapterPartsAsync(
            existingChapters,
            libraryPath,
            seriesTitle,
            existingChapterNumbers,
            excludeMergedChapterIds,
            existingMergedBaseNumbers,
            existingMergedParts,
            cancellationToken,
            publishGuard: null
        );

    public async Task<ChapterMergeResult> ProcessExistingChapterPartsAsync(
        List<Chapter> existingChapters,
        string libraryPath,
        string seriesTitle,
        HashSet<string> existingChapterNumbers,
        HashSet<int> excludeMergedChapterIds,
        HashSet<string> existingMergedBaseNumbers,
        Dictionary<string, List<string>> existingMergedParts,
        CancellationToken cancellationToken,
        MergePublishGuard? publishGuard
    )
    {
        try
        {
            if (!existingChapters.Any())
            {
                return new ChapterMergeResult(new List<FoundChapter>(), new List<MergeInfo>());
            }

            // Calculate the series directory path within the library
            string seriesDirectoryPath = ChapterArchivePath.SeriesDirectory(
                libraryPath,
                seriesTitle
            );

            // Convert existing chapters to FoundChapter format for processing
            List<FoundChapter> chaptersForMerging = existingChapters
                .Where(c => !excludeMergedChapterIds.Contains(c.Id))
                .Select(c => new FoundChapter(
                    c.FileName,
                    // For existing chapter merging, use just the filename since chapters are in the series directory
                    Path.GetFileName(c.RelativePath),
                    ChapterStorageType.Cbz,
                    new ExtractedMetadata(seriesTitle, null, ExtractChapterNumber(c.FileName))
                ))
                .ToList();

            if (!chaptersForMerging.Any())
            {
                return new ChapterMergeResult(new List<FoundChapter>(), new List<MergeInfo>());
            }

            // Find chapters that can be merged into new merge groups
            Dictionary<string, List<FoundChapter>> chaptersToMerge = GroupChapterPartsForMerging(
                chaptersForMerging,
                baseNumber => IsLatestChapter(baseNumber, existingChapterNumbers)
            );

            // Find individual chapters that can be added to existing merged chapters
            Dictionary<string, List<FoundChapter>> chaptersToAddToExisting =
                GroupChaptersForAdditionToExistingMerged(
                    chaptersForMerging,
                    existingMergedBaseNumbers,
                    existingMergedParts,
                    baseNumber => IsLatestChapter(baseNumber, existingChapterNumbers)
                );

            if (!chaptersToMerge.Any() && !chaptersToAddToExisting.Any())
            {
                return new ChapterMergeResult(new List<FoundChapter>(), new List<MergeInfo>());
            }

            var mergeInformation = new List<MergeInfo>();

            logger.LogInformation(
                "Found {GroupCount} groups of existing chapter parts for merging and {AdditionCount} groups for addition to existing merged chapters",
                chaptersToMerge.Count,
                chaptersToAddToExisting.Count
            );

            // Process each group for merging
            foreach (var (baseNumber, chapterParts) in chaptersToMerge)
            {
                try
                {
                    logger.LogInformation(
                        "Merging {PartCount} existing chapter parts for base number {BaseNumber}",
                        chapterParts.Count,
                        baseNumber
                    );

                    // Create target metadata for merged chapter
                    var targetMetadata = new ExtractedMetadata(
                        seriesTitle,
                        GenerateMergedChapterTitle(
                            chapterParts.First().Metadata?.ChapterTitle
                                ?? Path.GetFileNameWithoutExtension(
                                    chapterParts.First().RelativePath
                                ),
                            baseNumber
                        ),
                        baseNumber
                    );

                    // Check if the merged file would already exist before attempting merge
                    string potentialMergedFileName = GenerateMergedFileName(
                        chapterParts.First(),
                        baseNumber
                    );
                    string potentialMergedFilePath = Path.Combine(
                        seriesDirectoryPath,
                        potentialMergedFileName
                    );

                    if (File.Exists(potentialMergedFilePath))
                    {
                        logger.LogWarning(
                            "Skipping merge for base number {BaseNumber} because merged file {MergedFileName} already exists at {MergedFilePath}. "
                                + "This likely means the merge was already completed in a previous operation.",
                            baseNumber,
                            potentialMergedFileName,
                            potentialMergedFilePath
                        );
                        continue; // Skip this merge and continue with the next one
                    }

                    // Merge the chapters - use seriesDirectoryPath for both reading and writing
                    var (mergedChapter, originalParts) = await MergeChapterPartsAsync(
                        chapterParts,
                        seriesDirectoryPath,
                        seriesDirectoryPath,
                        baseNumber,
                        targetMetadata,
                        null, // For existing chapter merging, paths should be correct already
                        cancellationToken,
                        publishGuard
                    );

                    // Fix the RelativePath to be relative to library root instead of series directory.
                    // The merged file keeps the name the merger wrote, so only the directory moves.
                    var correctedMergedChapter = new FoundChapter(
                        mergedChapter.FileName,
                        ChapterArchivePath.RelativeKeepingFileName(
                            seriesTitle,
                            mergedChapter.FileName
                        ),
                        mergedChapter.StorageType,
                        mergedChapter.Metadata
                    );

                    mergeInformation.Add(
                        new MergeInfo(correctedMergedChapter, originalParts, baseNumber)
                    );

                    logger.LogInformation(
                        "Successfully merged {PartCount} existing chapter parts into {MergedFileName}",
                        chapterParts.Count,
                        mergedChapter.FileName
                    );
                }
                catch (Exception ex)
                {
                    logger.LogError(
                        ex,
                        "Failed to merge existing chapter parts for base number {BaseNumber}",
                        baseNumber
                    );
                }
            }

            // Process chapters that can be added to existing merged chapters
            foreach (var (baseNumber, chapterParts) in chaptersToAddToExisting)
            {
                try
                {
                    logger.LogInformation(
                        "Preparing {PartCount} chapter parts for addition to existing merged chapter {BaseNumber}",
                        chapterParts.Count,
                        baseNumber
                    );

                    // Create target metadata for the chapters to be added
                    var targetMetadata = new ExtractedMetadata(
                        seriesTitle,
                        GenerateMergedChapterTitle(
                            chapterParts.First().Metadata?.ChapterTitle
                                ?? Path.GetFileNameWithoutExtension(
                                    chapterParts.First().RelativePath
                                ),
                            baseNumber
                        ),
                        baseNumber
                    );

                    // Create OriginalChapterPart objects for the chapters that will be added
                    var originalParts = new List<OriginalChapterPart>();
                    foreach (FoundChapter chapterPart in chapterParts)
                    {
                        string chapterNumber = ExtractChapterNumber(chapterPart) ?? baseNumber;
                        originalParts.Add(
                            new OriginalChapterPart
                            {
                                FileName = chapterPart.FileName,
                                ChapterNumber = chapterNumber,
                                Metadata = chapterPart.Metadata,
                                PageNames = new List<string>(), // Will be populated when actually processing the file
                                StartPageIndex = 0, // Will be set by the coordinator when actually adding to the merged file
                                EndPageIndex = 0, // Will be set by the coordinator when actually adding to the merged file
                            }
                        );
                    }

                    // Create a dummy merged chapter (the actual merged chapter already exists)
                    // This is just for the MergeInfo structure - use the correct filename format
                    string mergedFileName = GenerateMergedFileName(
                        chapterParts.First(),
                        baseNumber
                    );
                    var dummyMergedChapter = new FoundChapter(
                        mergedFileName,
                        ChapterArchivePath.RelativeKeepingFileName(seriesTitle, mergedFileName),
                        ChapterStorageType.Cbz,
                        targetMetadata
                    );

                    mergeInformation.Add(
                        new MergeInfo(dummyMergedChapter, originalParts, baseNumber)
                    );

                    logger.LogInformation(
                        "Successfully prepared {PartCount} chapter parts for addition to existing merged chapter {BaseNumber}",
                        chapterParts.Count,
                        baseNumber
                    );
                }
                catch (Exception ex)
                {
                    logger.LogError(
                        ex,
                        "Failed to prepare chapter parts for addition to existing merged chapter {BaseNumber}",
                        baseNumber
                    );
                }
            }

            return new ChapterMergeResult(new List<FoundChapter>(), mergeInformation);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error during existing chapter merging");
            return new ChapterMergeResult(new List<FoundChapter>(), new List<MergeInfo>());
        }
    }

    public Task<(
        FoundChapter mergedChapter,
        List<OriginalChapterPart> originalParts
    )> MergeChapterPartsAsync(
        List<FoundChapter> chapterParts,
        string basePath,
        string outputPath,
        string baseChapterNumber,
        ExtractedMetadata targetMetadata,
        Func<FoundChapter, string>? getActualFilePath = null,
        CancellationToken cancellationToken = default
    ) =>
        MergeChapterPartsAsync(
            chapterParts,
            basePath,
            outputPath,
            baseChapterNumber,
            targetMetadata,
            getActualFilePath,
            cancellationToken,
            publishGuard: null
        );

    public async Task<(
        FoundChapter mergedChapter,
        List<OriginalChapterPart> originalParts
    )> MergeChapterPartsAsync(
        List<FoundChapter> chapterParts,
        string basePath,
        string outputPath,
        string baseChapterNumber,
        ExtractedMetadata targetMetadata,
        Func<FoundChapter, string>? getActualFilePath,
        CancellationToken cancellationToken,
        MergePublishGuard? publishGuard
    )
    {
        if (!chapterParts.Any())
        {
            throw new ArgumentException("No chapter parts provided", nameof(chapterParts));
        }

        // Sort chapter parts by their part number to ensure correct order
        List<FoundChapter> sortedParts = chapterParts
            .Select(c => new
            {
                Chapter = c,
                PartNumber = ExtractPartNumber(ExtractChapterNumber(c)),
            })
            .Where(x => x.PartNumber.HasValue)
            .OrderBy(x => x.PartNumber)
            .Select(x => x.Chapter)
            .ToList();

        if (!sortedParts.Any())
        {
            logger.LogWarning("No valid chapter parts found for merging");
            throw new ArgumentException("No valid chapter parts found", nameof(chapterParts));
        }

        // Normalise through the same correction the metadata writer applies, so the written
        // ComicInfo.xml and the returned chapter metadata agree on the corrected chapter number.
        targetMetadata = targetMetadata.CheckAndCorrect();

        var originalParts = new List<OriginalChapterPart>();
        string mergedFileName = GenerateMergedFileName(chapterParts.First(), baseChapterNumber);
        string finalMergedFilePath = Path.Combine(outputPath, mergedFileName);

        string?[] mutationLibraryRoots = publishGuard is null
            ? []
            : (
                publishGuard.LibraryRoots is { Count: > 0 }
                    ? publishGuard.LibraryRoots.Where(r => !string.IsNullOrWhiteSpace(r))
                    : [publishGuard.LibraryRoot]
            )
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

        LibraryMutationSession? acquiredLibrarySession = null;
        if (publishGuard is not null)
        {
            if (
                string.IsNullOrWhiteSpace(publishGuard.LibraryRoot)
                || !PhysicalPathResolver.TryNormalizeFullPath(
                    publishGuard.LibraryRoot,
                    out string normalizedRoot
                )
                || !Directory.Exists(normalizedRoot)
            )
            {
                throw new InvalidOperationException(
                    $"Refusing to publish merged chapter '{mergedFileName}': the library root '{publishGuard.LibraryRoot}' is missing or invalid. No files were changed."
                );
            }

            string relativeOutput = Path.GetRelativePath(normalizedRoot, finalMergedFilePath);
            if (
                !ChapterArchivePath.TryResolveForMutation(
                    normalizedRoot,
                    relativeOutput,
                    out string validatedOutput,
                    out string validationError
                )
            )
            {
                throw new InvalidOperationException(
                    $"Refusing to publish merged chapter '{finalMergedFilePath}': {validationError}. No files were changed."
                );
            }

            finalMergedFilePath = validatedOutput;
            outputPath = Path.GetDirectoryName(finalMergedFilePath) ?? outputPath;

            // Acquire the library gate before any temp-sibling write or chapter gate, validate a
            // fresh versioned root-covering index under that gate, and evaluate the destination
            // before creating any directory/temp so a refusal writes and bumps nothing.
            acquiredLibrarySession = await LibraryMutationSession.TryAcquireAsync(
                mutationLibraryRoots,
                publishGuard.ProtectedOriginals,
                ct =>
                    ChapterMergeLibraryMutation.LoadFreshUnderHeldGateAsync(
                        publishGuard.ProtectedOriginals,
                        mutationLibraryRoots,
                        async reloadCt =>
                            publishGuard.ReloadProtectedOriginals is null
                                ? null
                                : await publishGuard.ReloadProtectedOriginals(reloadCt),
                        "publish merged chapter",
                        logger,
                        ct
                    ),
                logger,
                cancellationToken
            );
            if (acquiredLibrarySession is null)
            {
                throw new InvalidOperationException(
                    $"Refusing to publish merged chapter '{finalMergedFilePath}': no complete fresh original archive index is available under the library mutation gate. No files were changed."
                );
            }

            try
            {
                ArchiveDecision guardedDecision = acquiredLibrarySession.Index.Evaluate(
                    finalMergedFilePath,
                    publishGuard.OwnerChapterId,
                    publishGuard.OperationTargetsOwnOriginal,
                    logger
                );
                if (guardedDecision.Action != ArchiveMutationDecision.Proceed)
                {
                    throw new InvalidOperationException(
                        $"Refusing to publish merged chapter '{finalMergedFilePath}': {guardedDecision.Reason}. No files were changed."
                    );
                }
            }
            catch
            {
                await acquiredLibrarySession.DisposeAsync();
                throw;
            }
        }

        await using LibraryMutationSession? librarySession = acquiredLibrarySession;

        logger.LogInformation(
            "Attempting to create merged file: {MergedFileName} at path: {MergedFilePath}",
            mergedFileName,
            finalMergedFilePath
        );

        if (
            File.Exists(finalMergedFilePath)
            || new FileInfo(finalMergedFilePath).LinkTarget is not null
        )
        {
            logger.LogWarning(
                "Merge-target file {MergedFile} already exists at {MergedFilePath}. "
                    + "This may be from a previous merge operation. Skipping merge for safety.",
                mergedFileName,
                finalMergedFilePath
            );

            // Instead of throwing an exception, we should return an indication that this merge was skipped
            // For now, we'll throw but with more context about where to find the file
            throw new InvalidOperationException(
                localizer[
                    "Error_MergeTargetFileExists",
                    mergedFileName,
                    finalMergedFilePath,
                    Path.GetDirectoryName(finalMergedFilePath) ?? "Unknown directory"
                ]
            );
        }

        // Build the replacement beside the destination so the publish is a same-directory rename,
        // never a cross-device copy from the system temp directory.
        if (librarySession is not null && !Directory.Exists(outputPath))
        {
            librarySession.MarkMutationStarting();
        }

        Directory.CreateDirectory(outputPath);
        string tempMergedFilePath = TempSiblingPath.For(finalMergedFilePath, "merge");

        try
        {
            // The sibling temp sweep/create and every later write are destructive library mutations.
            librarySession?.MarkMutationStarting();
            using AtomicFileReplacement replacement = AtomicFileReplacement.BeginWithTempPath(
                finalMergedFilePath,
                tempMergedFilePath,
                logger
            );
            tempMergedFilePath = replacement.TempPath;

            // Create the merged CBZ file in temporary location
            await using (
                ZipArchive mergedArchive = await ZipFile.OpenAsync(
                    tempMergedFilePath,
                    ZipArchiveMode.Create,
                    cancellationToken
                )
            )
            {
                int pageCounter = 0;

                foreach (FoundChapter part in sortedParts)
                {
                    // Use the custom path function if provided, otherwise use the default path construction
                    string partPath = getActualFilePath?.Invoke(part)
                        ?? Path.Combine(basePath, part.RelativePath);
                    var pageNames = new List<string>();
                    int startPageIndex = pageCounter;

                    // Read pages from the part's CBZ file
                    await using (
                        ZipArchive partArchive = await ZipFile.OpenReadAsync(
                            partPath,
                            cancellationToken
                        )
                    )
                    {
                        // Get image entries, sorted by name for consistent ordering
                        List<ZipArchiveEntry> imageEntries = partArchive
                            .Entries.Where(e => IsImageFile(e.Name) && !e.FullName.EndsWith("/"))
                            .OrderBy(e => e.Name, new NaturalStringComparer())
                            .ToList();

                        foreach (ZipArchiveEntry entry in imageEntries)
                        {
                            // Generate new page name with proper padding
                            string newPageName = $"{pageCounter:D4}{Path.GetExtension(entry.Name)}";
                            pageNames.Add(entry.Name); // Store original name

                            // Copy the image to the merged archive
                            ZipArchiveEntry newEntry = mergedArchive.CreateEntry(newPageName);
                            await using (
                                Stream originalStream = await entry.OpenAsync(cancellationToken)
                            )
                            await using (
                                Stream newStream = await newEntry.OpenAsync(cancellationToken)
                            )
                            {
                                await originalStream.CopyToAsync(newStream, cancellationToken);
                            }

                            pageCounter++;
                        }

                        // Copy ComicInfo.xml if it exists (we'll update it later)
                        ZipArchiveEntry? comicInfoEntry = partArchive.GetEntry("ComicInfo.xml");
                        if (comicInfoEntry != null && originalParts.Count == 0) // Only copy from first part
                        {
                            ZipArchiveEntry newComicInfo = mergedArchive.CreateEntry(
                                "ComicInfo.xml"
                            );
                            await using (
                                Stream originalStream = await comicInfoEntry.OpenAsync(
                                    cancellationToken
                                )
                            )
                            await using (
                                Stream newStream = await newComicInfo.OpenAsync(cancellationToken)
                            )
                            {
                                await originalStream.CopyToAsync(newStream, cancellationToken);
                            }
                        }
                    }

                    // Store original part information including raw ComicInfo.xml
                    string chapterNumber = ExtractChapterNumber(part) ?? baseChapterNumber;
                    string? originalComicInfoXml = null;

                    // Extract raw ComicInfo.xml for complete preservation
                    try
                    {
                        await using (
                            ZipArchive partArchive = await ZipFile.OpenReadAsync(
                                partPath,
                                cancellationToken
                            )
                        )
                        {
                            ZipArchiveEntry? comicInfoEntry = partArchive.GetEntry("ComicInfo.xml");
                            if (comicInfoEntry != null)
                            {
                                await using (
                                    Stream stream = await comicInfoEntry.OpenAsync(
                                        cancellationToken
                                    )
                                )
                                using (var reader = new StreamReader(stream))
                                {
                                    originalComicInfoXml = await reader.ReadToEndAsync(
                                        cancellationToken
                                    );
                                }

                                logger.LogDebug(
                                    "Captured original ComicInfo.xml for part {FileName} ({Length} characters)",
                                    part.FileName,
                                    originalComicInfoXml.Length
                                );
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        logger.LogWarning(
                            ex,
                            "Failed to extract ComicInfo.xml from {FileName} - will use basic metadata only",
                            part.FileName
                        );
                    }

                    originalParts.Add(
                        new OriginalChapterPart
                        {
                            FileName = part.FileName,
                            ChapterNumber = chapterNumber,
                            Metadata = part.Metadata,
                            PageNames = pageNames,
                            StartPageIndex = startPageIndex,
                            EndPageIndex = pageCounter - 1,
                            OriginalComicInfoXml = originalComicInfoXml,
                        }
                    );
                }
            }

            // Update the merged CBZ's ComicInfo.xml with the target metadata. The staging temp is
            // a recognised archive path in the metadata service (a sibling `.cbz.tmp` replacement),
            // so a real metadata service writes into it instead of silently ignoring the path.
            Task? writeTask = metadataHandling.WriteComicInfoAsync(
                tempMergedFilePath,
                targetMetadata
            );
            if (writeTask is null)
            {
                throw new InvalidOperationException(
                    $"Could not write metadata for merged chapter '{mergedFileName}': the metadata write returned no task. No merged archive was published."
                );
            }

            await writeTask;

            // Verify the metadata rewrite left the staging archive readable before publishing it.
            try
            {
                await using ZipArchive metadataCheck = await ZipFile.OpenReadAsync(
                    tempMergedFilePath,
                    cancellationToken
                );
                _ = metadataCheck.Entries.Count;
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException)
            {
                throw new InvalidOperationException(
                    $"The merged chapter '{mergedFileName}' staging archive '{tempMergedFilePath}' could not be read after writing its metadata: {ex.Message}. No merged archive was published.",
                    ex
                );
            }

            // The real metadata service is expected to persist exactly the normalised target
            // metadata; never publish a merged archive whose metadata write silently did nothing.
            if (metadataHandling is MetadataHandlingService)
            {
                ComicInfoReadResult written = await metadataHandling.ReadComicInfoAsync(
                    tempMergedFilePath
                );
                bool matches =
                    written.HasComicInfo
                    && string.Equals(
                        written.Metadata.Series ?? string.Empty,
                        targetMetadata.Series ?? string.Empty,
                        StringComparison.Ordinal
                    )
                    && string.Equals(
                        written.Metadata.ChapterTitle ?? string.Empty,
                        targetMetadata.ChapterTitle ?? string.Empty,
                        StringComparison.Ordinal
                    )
                    && string.Equals(
                        written.Metadata.Number ?? string.Empty,
                        targetMetadata.Number ?? string.Empty,
                        StringComparison.Ordinal
                    );
                if (!matches)
                {
                    throw new InvalidOperationException(
                        $"The merged chapter '{mergedFileName}' staging archive '{tempMergedFilePath}' does not carry the expected metadata after the write (expected Series='{targetMetadata.Series}', Title='{targetMetadata.ChapterTitle}', Number='{targetMetadata.Number}'). No merged archive was published."
                    );
                }
            }

            // Publish under the alias-aware exclusive chapter gate, re-validating the protected
            // originals under the lock, and never overwriting an existing/differing destination.
            using IDisposable gate = await ChapterArchiveWriteGate.AcquireExclusiveAsync(
                [finalMergedFilePath, tempMergedFilePath],
                cancellationToken
            );
            using IDisposable permit = ArchiveMutationPermit.CreateScope([
                finalMergedFilePath,
                tempMergedFilePath,
            ]);

            if (publishGuard is not null)
            {
                OriginalArchiveIndex? protectedOriginals = librarySession!.Index;
                if (
                    !ChapterMergeLibraryMutation.IsVersionedAndCurrentCovering(
                        protectedOriginals,
                        mutationLibraryRoots,
                        librarySession!.Batch
                    )
                )
                {
                    protectedOriginals = publishGuard.ReloadProtectedOriginals is null
                        ? null
                        : await publishGuard.ReloadProtectedOriginals(cancellationToken);
                }

                if (
                    protectedOriginals is null
                    || !ChapterMergeLibraryMutation.IsVersionedAndCurrentCovering(
                        protectedOriginals,
                        mutationLibraryRoots,
                        librarySession!.Batch
                    )
                )
                {
                    throw new InvalidOperationException(
                        $"Refusing to publish merged chapter '{finalMergedFilePath}': the original archive index is incomplete, stale or pre-epoch ({protectedOriginals?.FailureReason ?? "reload failed"}). No files were changed."
                    );
                }

                ArchiveDecision decision = protectedOriginals!.Evaluate(
                    finalMergedFilePath,
                    publishGuard.OwnerChapterId,
                    publishGuard.OperationTargetsOwnOriginal,
                    logger
                );
                if (decision.Action != ArchiveMutationDecision.Proceed)
                {
                    throw new InvalidOperationException(
                        $"Refusing to publish merged chapter '{finalMergedFilePath}': {decision.Reason}. No files were changed."
                    );
                }
            }

            if (
                File.Exists(finalMergedFilePath)
                || new FileInfo(finalMergedFilePath).LinkTarget is not null
            )
            {
                throw new InvalidOperationException(
                    localizer[
                        "Error_MergeTargetFileExists",
                        mergedFileName,
                        finalMergedFilePath,
                        Path.GetDirectoryName(finalMergedFilePath) ?? "Unknown directory"
                    ]
                );
            }

            if (
                ArchiveFileSafety.ClassifyPathIdentity(finalMergedFilePath, tempMergedFilePath)
                != PathIdentity.Different
            )
            {
                throw new InvalidOperationException(
                    $"Refusing to publish merged chapter '{finalMergedFilePath}': the destination and its staging temp could not be proven distinct. No files were changed."
                );
            }

            // Exclusive publish: fails if anything appeared at the destination.
            replacement.CommitExclusive();

            bool publishedExists = File.Exists(finalMergedFilePath);
            bool tempStillExists = File.Exists(tempMergedFilePath);
            bool readable = false;
            if (publishedExists)
            {
                try
                {
                    using FileStream probe = File.OpenRead(finalMergedFilePath);
                    readable = probe.ReadByte() >= 0 || probe.Length == 0;
                }
                catch
                {
                    readable = false;
                }
            }

            if (!publishedExists || !readable || tempStillExists)
            {
                throw new InvalidOperationException(
                    $"Publishing merged chapter '{finalMergedFilePath}' could not be verified (exists: {publishedExists}, readable: {readable}, source temp remains: {tempStillExists}); the destination was not overwritten and recovery is required."
                );
            }

            if (librarySession is not null)
            {
                librarySession.Index.Invalidate();
                publishGuard?.ProtectedOriginals?.Invalidate();
            }

            logger.LogDebug(
                "Published merged file from sibling temp to final path: {FinalPath}",
                finalMergedFilePath
            );

            var mergedChapter = new FoundChapter(
                mergedFileName,
                Path.GetRelativePath(outputPath, finalMergedFilePath),
                ChapterStorageType.Cbz,
                targetMetadata
            );

            logger.LogInformation(
                "Merged {PartCount} chapter parts into {MergedFile}",
                sortedParts.Count,
                mergedFileName
            );

            return (mergedChapter, originalParts);
        }
        catch (Exception ex)
        {
            if (librarySession?.Batch.MutationStarted == true)
            {
                librarySession.Index.Invalidate();
                publishGuard?.ProtectedOriginals?.Invalidate();
            }

            logger.LogError(
                ex,
                "Failed to merge chapter parts into {MergedFileName}. Cleaning up temporary files.",
                mergedFileName
            );
            throw;
        }
    }

    public Task<List<FoundChapter>> RestoreChapterPartsAsync(
        string mergedChapterPath,
        List<OriginalChapterPart> originalParts,
        string outputDirectory,
        CancellationToken cancellationToken = default
    ) =>
        RestoreChapterPartsCoreAsync(
            mergedChapterPath,
            originalParts,
            outputDirectory,
            cancellationToken,
            restoreGuard: null,
            heldLibraryBatch: null,
            heldOriginals: null,
            onPartPublishedAsync: null
        );

    public Task<List<FoundChapter>> RestoreChapterPartsAsync(
        string mergedChapterPath,
        List<OriginalChapterPart> originalParts,
        string outputDirectory,
        CancellationToken cancellationToken,
        MergePublishGuard? restoreGuard,
        LibraryMutationBatch? heldLibraryBatch = null,
        OriginalArchiveIndex? heldOriginals = null,
        Func<RestoredChapterPartPublication, CancellationToken, Task>? onPartPublishedAsync = null,
        Func<
            RestoredChapterPartPublication,
            string,
            CancellationToken,
            Task
        >? prepareArchiveReplacementAsync = null
    ) =>
        RestoreChapterPartsCoreAsync(
            mergedChapterPath,
            originalParts,
            outputDirectory,
            cancellationToken,
            restoreGuard,
            heldLibraryBatch,
            heldOriginals,
            onPartPublishedAsync,
            prepareArchiveReplacementAsync
        );

    private async Task<List<FoundChapter>> RestoreChapterPartsCoreAsync(
        string mergedChapterPath,
        List<OriginalChapterPart> originalParts,
        string outputDirectory,
        CancellationToken cancellationToken,
        MergePublishGuard? restoreGuard,
        LibraryMutationBatch? heldLibraryBatch,
        OriginalArchiveIndex? heldOriginals,
        Func<RestoredChapterPartPublication, CancellationToken, Task>? onPartPublishedAsync = null,
        Func<
            RestoredChapterPartPublication,
            string,
            CancellationToken,
            Task
        >? prepareArchiveReplacementAsync = null
    )
    {
        if (
            string.IsNullOrWhiteSpace(outputDirectory)
            || !Path.IsPathRooted(outputDirectory)
            || !PhysicalPathResolver.TryNormalizeFullPath(
                outputDirectory,
                out string normalizedOutputDirectory
            )
            || !Directory.Exists(normalizedOutputDirectory)
        )
        {
            throw new InvalidOperationException(
                $"Refusing to restore chapter parts: the output directory '{outputDirectory}' is empty, not absolute, invalid or missing. No files were changed."
            );
        }

        string?[] restoreLibraryRoots = restoreGuard is null
            ? []
            : (
                restoreGuard.LibraryRoots is { Count: > 0 }
                    ? restoreGuard.LibraryRoots.Where(r => !string.IsNullOrWhiteSpace(r))
                    : [restoreGuard.LibraryRoot]
            )
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
        LibraryMutationSession? ownedLibrarySession = null;
        LibraryMutationBatch? activeLibraryBatch = heldLibraryBatch;
        OriginalArchiveIndex? restoreOriginals = heldOriginals ?? restoreGuard?.ProtectedOriginals;

        try
        {
            if (restoreGuard is not null)
            {
                if (
                    string.IsNullOrWhiteSpace(restoreGuard.LibraryRoot)
                    || !ArchiveFileSafety.IsStrictlyUnderDirectory(
                        normalizedOutputDirectory,
                        restoreGuard.LibraryRoot
                    )
                )
                {
                    throw new InvalidOperationException(
                        $"Refusing to restore chapter parts into '{normalizedOutputDirectory}': the output directory is not strictly inside the library root '{restoreGuard.LibraryRoot}'. No files were changed."
                    );
                }

                if (heldLibraryBatch is not null)
                {
                    if (!heldLibraryBatch.Covers(restoreGuard.LibraryRoot))
                    {
                        throw new InvalidOperationException(
                            $"Refusing to restore chapter parts into '{normalizedOutputDirectory}': the held library mutation batch does not cover library root '{restoreGuard.LibraryRoot}'. No files were changed."
                        );
                    }
                }
                else
                {
                    ownedLibrarySession = await LibraryMutationSession.TryAcquireAsync(
                        restoreLibraryRoots,
                        restoreGuard.ProtectedOriginals,
                        ct =>
                            ChapterMergeLibraryMutation.LoadFreshUnderHeldGateAsync(
                                restoreGuard.ProtectedOriginals,
                                restoreLibraryRoots,
                                async reloadCt =>
                                    restoreGuard.ReloadProtectedOriginals is null
                                        ? null
                                        : await restoreGuard.ReloadProtectedOriginals(reloadCt),
                                "restore chapter parts",
                                logger,
                                ct
                            ),
                        logger,
                        cancellationToken
                    );
                    if (ownedLibrarySession is null)
                    {
                        throw new InvalidOperationException(
                            $"Refusing to restore chapter parts into '{normalizedOutputDirectory}': no complete fresh original archive index is available under the library mutation gate. No files were changed."
                        );
                    }

                    activeLibraryBatch = ownedLibrarySession.Batch;
                    restoreOriginals = ownedLibrarySession.Index;
                }

                if (restoreOriginals is null)
                {
                    if (
                        heldLibraryBatch is not null
                        && restoreGuard.ReloadProtectedOriginals is not null
                    )
                    {
                        restoreOriginals = await restoreGuard.ReloadProtectedOriginals(
                            cancellationToken
                        );
                    }

                    if (
                        restoreOriginals is null
                        || !ChapterMergeLibraryMutation.IsVersionedAndCurrentCovering(
                            restoreOriginals,
                            restoreLibraryRoots,
                            activeLibraryBatch
                        )
                    )
                    {
                        throw new InvalidOperationException(
                            $"Refusing to restore chapter parts into '{normalizedOutputDirectory}': the original archive index is incomplete, stale or pre-epoch. No files were changed."
                        );
                    }
                }
                else if (
                    !ChapterMergeLibraryMutation.IsVersionedAndCurrentCovering(
                        restoreOriginals,
                        restoreLibraryRoots,
                        activeLibraryBatch
                    )
                )
                {
                    OriginalArchiveIndex? reloaded = restoreGuard.ReloadProtectedOriginals is null
                        ? null
                        : await restoreGuard.ReloadProtectedOriginals(cancellationToken);
                    if (
                        reloaded is null
                        || !ChapterMergeLibraryMutation.IsVersionedAndCurrentCovering(
                            reloaded,
                            restoreLibraryRoots,
                            activeLibraryBatch
                        )
                    )
                    {
                        throw new InvalidOperationException(
                            $"Refusing to restore chapter parts into '{normalizedOutputDirectory}': no complete fresh original archive index is available under the library mutation gate. No files were changed."
                        );
                    }

                    restoreOriginals = reloaded;
                }

                // Validate every restored destination path and its protected-original protection under
                // the held library gate before any staging temp/directory write can happen.
                foreach (OriginalChapterPart originalPart in originalParts)
                {
                    if (
                        !ChapterArchivePath.TryResolveForMutation(
                            normalizedOutputDirectory,
                            originalPart.FileName,
                            out string guardedPartPath,
                            out string guardedPathError
                        )
                    )
                    {
                        throw new InvalidOperationException(
                            $"Refusing to restore chapter part '{originalPart.FileName}': {guardedPathError}. No files were changed."
                        );
                    }

                    ArchiveDecision preDecision = restoreOriginals!.Evaluate(
                        guardedPartPath,
                        restoreGuard.OwnerChapterId,
                        restoreGuard.OperationTargetsOwnOriginal,
                        logger
                    );
                    if (preDecision.Action != ArchiveMutationDecision.Proceed)
                    {
                        throw new InvalidOperationException(
                            $"Refusing to restore chapter part '{guardedPartPath}': {preDecision.Reason}. No files were changed."
                        );
                    }
                }
            }

            return await RestoreChapterPartsLoopAsync(
                mergedChapterPath,
                originalParts,
                normalizedOutputDirectory,
                cancellationToken,
                restoreGuard,
                activeLibraryBatch,
                restoreOriginals,
                restoreLibraryRoots,
                onPartPublishedAsync,
                prepareArchiveReplacementAsync
            );
        }
        finally
        {
            if (activeLibraryBatch?.MutationStarted == true)
            {
                restoreGuard?.ProtectedOriginals?.Invalidate();
                restoreOriginals?.Invalidate();
            }

            if (ownedLibrarySession is not null)
            {
                await ownedLibrarySession.DisposeAsync();
            }
        }
    }

    private async Task<List<FoundChapter>> RestoreChapterPartsLoopAsync(
        string mergedChapterPath,
        List<OriginalChapterPart> originalParts,
        string normalizedOutputDirectory,
        CancellationToken cancellationToken,
        MergePublishGuard? restoreGuard,
        LibraryMutationBatch? activeLibraryBatch,
        OriginalArchiveIndex? restoreOriginals,
        string?[] restoreLibraryRoots,
        Func<RestoredChapterPartPublication, CancellationToken, Task>? onPartPublishedAsync,
        Func<
            RestoredChapterPartPublication,
            string,
            CancellationToken,
            Task
        >? prepareArchiveReplacementAsync
    )
    {
        var restoredChapters = new List<(int Index, FoundChapter Chapter)>();
        var publishedParts = new List<(string Path, string Hash)>();
        List<(OriginalChapterPart Part, int Index)> processingOrder = originalParts
            .Select((part, index) => (Part: part, Index: index))
            .ToList();
        if (prepareArchiveReplacementAsync is not null)
        {
            // A base-in-place merge's base part has the merged archive's own filename. Restore
            // every other part first so the merged archive is read out completely and closed
            // before its path is replaced by the restored base part.
            processingOrder =
            [
                .. processingOrder.Where(item =>
                    !IsPartAtMergedArchivePath(
                        normalizedOutputDirectory,
                        item.Part.FileName,
                        mergedChapterPath
                    )
                ),
                .. processingOrder.Where(item =>
                    IsPartAtMergedArchivePath(
                        normalizedOutputDirectory,
                        item.Part.FileName,
                        mergedChapterPath
                    )
                ),
            ];
        }

        try
        {
            ZipArchive? openArchive = await ZipFile.OpenReadAsync(
                mergedChapterPath,
                cancellationToken
            );
            try
            {
                foreach ((OriginalChapterPart originalPart, int originalIndex) in processingOrder)
                {
                    ZipArchive mergedArchive = openArchive!;
                    if (
                        !ChapterArchivePath.TryResolveForMutation(
                            normalizedOutputDirectory,
                            originalPart.FileName,
                            out string partPath,
                            out string partPathError
                        )
                    )
                    {
                        throw new InvalidOperationException(
                            $"Refusing to restore chapter part '{originalPart.FileName}': {partPathError}. No files were changed."
                        );
                    }

                    // Build the restored part in a sibling staging temp and publish it exclusively;
                    // the live path is never opened for writing, so an existing part is preserved and
                    // a failure cannot leave a truncated/partial live archive. The staging temp name is
                    // fixed before the gate so the gate covers both paths, while the stale-temp sweep
                    // (a destructive write in the library directory) happens only after the chapter gate
                    // is held and the library mutation batch is marked. A base-in-place merge's base
                    // part has the merged archive's own filename, and a revert holds that path's gate
                    // (covered by the active permit) for the whole restore: only paths the current
                    // permit does not cover are acquired, so the restore cannot wait on its own gate
                    // while still serialising against every unrelated writer.
                    bool replacesMergedArchive =
                        prepareArchiveReplacementAsync is not null
                        && ArchiveFileSafety.IsProvenSameEntry(partPath, mergedChapterPath);
                    string stagedPartPath = TempSiblingPath.For(partPath, "restore");

                    using IDisposable gate = await ChapterArchiveWriteGate.AcquireUncoveredAsync(
                        [partPath, stagedPartPath],
                        cancellationToken
                    );
                    using IDisposable permit = ArchiveMutationPermit.CreateScope([
                        partPath,
                        stagedPartPath,
                    ]);

                    if (PathEntryExists(partPath))
                    {
                        if (
                            !replacesMergedArchive
                            || PathEntryIsSymlink(partPath)
                            || !File.Exists(partPath)
                        )
                        {
                            throw new IOException(
                                $"Refusing to restore chapter part '{partPath}': the path already exists and will not be overwritten."
                            );
                        }
                    }

                    if (PathEntryExists(stagedPartPath))
                    {
                        throw new IOException(
                            $"Refusing to restore chapter part '{partPath}': the staging path '{stagedPartPath}' already exists."
                        );
                    }

                    if (restoreGuard is not null)
                    {
                        if (
                            restoreOriginals is null
                            || !ChapterMergeLibraryMutation.IsVersionedAndCurrentCovering(
                                restoreOriginals,
                                restoreLibraryRoots,
                                activeLibraryBatch
                            )
                        )
                        {
                            restoreOriginals = restoreGuard.ReloadProtectedOriginals is null
                                ? null
                                : await restoreGuard.ReloadProtectedOriginals(cancellationToken);
                        }

                        if (
                            restoreOriginals is null
                            || !ChapterMergeLibraryMutation.IsVersionedAndCurrentCovering(
                                restoreOriginals,
                                restoreLibraryRoots,
                                activeLibraryBatch
                            )
                        )
                        {
                            throw new InvalidOperationException(
                                $"Refusing to restore chapter part '{partPath}': the original archive index is incomplete, stale or pre-epoch. No files were changed."
                            );
                        }

                        ArchiveDecision lockedRestoreDecision = restoreOriginals!.Evaluate(
                            partPath,
                            restoreGuard.OwnerChapterId,
                            restoreGuard.OperationTargetsOwnOriginal,
                            logger
                        );
                        if (lockedRestoreDecision.Action != ArchiveMutationDecision.Proceed)
                        {
                            throw new InvalidOperationException(
                                $"Refusing to restore chapter part '{partPath}': {lockedRestoreDecision.Reason}. No files were changed."
                            );
                        }
                    }

                    // Everything below (stale-temp sweep, staged write, exclusive publish) is a
                    // destructive library write for this part, so the held batch must be marked first.
                    activeLibraryBatch?.MarkMutationStarting();
                    using AtomicFileReplacement replacement =
                        AtomicFileReplacement.BeginWithTempPath(partPath, stagedPartPath, logger);

                    // Create the individual part CBZ in the staging temp.
                    await using (
                        ZipArchive partArchive = await ZipFile.OpenAsync(
                            stagedPartPath,
                            ZipArchiveMode.Create,
                            cancellationToken
                        )
                    )
                    {
                        // Extract pages for this part
                        for (
                            int i = originalPart.StartPageIndex;
                            i <= originalPart.EndPageIndex;
                            i++
                        )
                        {
                            ZipArchiveEntry? mergedEntry = FindPageByIndex(mergedArchive, i);

                            if (mergedEntry != null)
                            {
                                // Restore original page name if available (backward compatibility for legacy records)
                                string originalPageName;
                                int pageIndexWithinPart = i - originalPart.StartPageIndex;

                                if (
                                    originalPart.PageNames != null
                                    && pageIndexWithinPart >= 0
                                    && pageIndexWithinPart < originalPart.PageNames.Count
                                )
                                {
                                    // Use original page name from stored metadata
                                    originalPageName = originalPart.PageNames[pageIndexWithinPart];
                                    logger.LogDebug(
                                        "Using stored original page name: {PageName} for page index {PageIndex}",
                                        originalPageName,
                                        i
                                    );
                                }
                                else
                                {
                                    // Fallback for legacy records without PageNames or incomplete data
                                    originalPageName =
                                        $"{pageIndexWithinPart:D4}{Path.GetExtension(mergedEntry.Name)}";
                                    logger.LogDebug(
                                        "Using generated page name: {PageName} for page index {PageIndex} (legacy compatibility)",
                                        originalPageName,
                                        i
                                    );
                                }

                                ZipArchiveEntry partEntry = partArchive.CreateEntry(
                                    originalPageName
                                );
                                await using (
                                    Stream mergedStream = await mergedEntry.OpenAsync(
                                        cancellationToken
                                    )
                                )
                                await using (
                                    Stream partStream = await partEntry.OpenAsync(cancellationToken)
                                )
                                {
                                    await mergedStream.CopyToAsync(partStream, cancellationToken);
                                }
                            }
                            else
                            {
                                logger.LogWarning(
                                    "Could not find page at index {PageIndex} in merged archive {MergedFile}",
                                    i,
                                    Path.GetFileName(mergedChapterPath)
                                );
                            }
                        }

                        // Create ComicInfo.xml with original content if available, otherwise use metadata
                        if (!string.IsNullOrEmpty(originalPart.OriginalComicInfoXml))
                        {
                            // Use the complete original ComicInfo.xml content for full metadata preservation
                            ZipArchiveEntry comicInfoEntry = partArchive.CreateEntry(
                                "ComicInfo.xml"
                            );
                            await using (
                                Stream comicInfoStream = await comicInfoEntry.OpenAsync(
                                    cancellationToken
                                )
                            )
                            await using (var writer = new StreamWriter(comicInfoStream))
                            {
                                await writer.WriteAsync(originalPart.OriginalComicInfoXml);
                            }

                            logger.LogDebug(
                                "Restored original ComicInfo.xml for {FileName} ({Length} characters)",
                                originalPart.FileName,
                                originalPart.OriginalComicInfoXml.Length
                            );
                        }
                        else
                        {
                            // Fallback to generating ComicInfo.xml from basic metadata (backward compatibility)
                            await metadataHandling.WriteComicInfoAsync(
                                partArchive,
                                originalPart.Metadata
                            );
                            logger.LogDebug(
                                "Generated ComicInfo.xml from basic metadata for {FileName} (legacy compatibility)",
                                originalPart.FileName
                            );
                        }
                    }

                    // Verify the staged archive is a complete readable ZIP before publishing.
                    try
                    {
                        await using ZipArchive stagedCheck = await ZipFile.OpenReadAsync(
                            stagedPartPath,
                            cancellationToken
                        );
                        _ = stagedCheck.Entries.Count;
                    }
                    catch (Exception ex) when (ex is InvalidDataException or IOException)
                    {
                        throw new IOException(
                            $"Refusing to publish restored chapter part '{partPath}': the staged archive '{stagedPartPath}' is not readable: {ex.Message}",
                            ex
                        );
                    }

                    string? stagedHash = null;
                    if (replacesMergedArchive)
                    {
                        // Record the restored part hash and move the consumed merged archive to its
                        // backup before the archive path is replaced. The archive is fully read and
                        // closed here so no platform refuses the backup move and no later part needs it.
                        stagedHash = await ContentHash.ComputeSha256HexAsync(
                            stagedPartPath,
                            cancellationToken
                        );
                        await openArchive!.DisposeAsync();
                        openArchive = null;
                        await prepareArchiveReplacementAsync!(
                            new RestoredChapterPartPublication(
                                originalPart.FileName,
                                partPath,
                                stagedHash
                            ),
                            stagedPartPath,
                            cancellationToken
                        );

                        if (PathEntryExists(partPath))
                        {
                            throw new IOException(
                                $"Refusing to publish restored chapter part '{partPath}': the merged archive path still exists after the replacement backup was prepared."
                            );
                        }
                    }

                    // Exclusive publish: fails if anything appeared at the destination.
                    replacement.CommitExclusive();

                    if (!File.Exists(partPath) || PathEntryExists(stagedPartPath))
                    {
                        throw new IOException(
                            $"Publishing restored chapter part '{partPath}' could not be verified (target exists: {File.Exists(partPath)}, staging temp remains: {PathEntryExists(stagedPartPath)})."
                        );
                    }

                    restoredChapters.Add(
                        (
                            originalIndex,
                            new FoundChapter(
                                originalPart.FileName,
                                Path.GetRelativePath(normalizedOutputDirectory, partPath),
                                ChapterStorageType.Cbz,
                                originalPart.Metadata
                            )
                        )
                    );
                    string publishedHash = stagedHash
                        ?? await ContentHash.ComputeSha256HexAsync(partPath, cancellationToken);
                    publishedParts.Add((partPath, publishedHash));
                    if (onPartPublishedAsync is not null && !replacesMergedArchive)
                    {
                        // An in-place replacement part is recorded through the replacement callback
                        // (the journal's target post-hash), not as an ordinary restored part: its path
                        // is the merged archive's, which rollback handles through the backup.
                        await onPartPublishedAsync(
                            new RestoredChapterPartPublication(
                                originalPart.FileName,
                                partPath,
                                publishedHash
                            ),
                            cancellationToken
                        );
                    }
                }
            }
            finally
            {
                if (openArchive is not null)
                {
                    await openArchive.DisposeAsync();
                }
            }
        }
        catch
        {
            for (int i = publishedParts.Count - 1; i >= 0; i--)
            {
                (string publishedPath, string publishedHash) = publishedParts[i];
                try
                {
                    if (!File.Exists(publishedPath))
                    {
                        continue;
                    }

                    string currentHash = await ContentHash.ComputeSha256HexAsync(
                        publishedPath,
                        CancellationToken.None
                    );
                    if (
                        string.Equals(currentHash, publishedHash, StringComparison.Ordinal)
                        && new FileInfo(publishedPath).LinkTarget is null
                    )
                    {
                        File.Delete(publishedPath);
                    }
                }
                catch (Exception rollbackEx)
                {
                    logger.LogWarning(
                        rollbackEx,
                        "Could not remove restored chapter part {PartPath} after a failed restore; it remains for recovery.",
                        publishedPath
                    );
                }
            }

            throw;
        }

        logger.LogInformation(
            "Restored {PartCount} chapter parts from {MergedFile}",
            originalParts.Count,
            Path.GetFileName(mergedChapterPath)
        );

        return restoredChapters.OrderBy(item => item.Index).Select(item => item.Chapter).ToList();
    }

    private static bool IsPartAtMergedArchivePath(
        string normalizedOutputDirectory,
        string fileName,
        string mergedChapterPath
    ) =>
        ChapterArchivePath.TryResolveForMutation(
            normalizedOutputDirectory,
            fileName,
            out string candidatePath,
            out _
        ) && ArchiveFileSafety.IsProvenSameEntry(candidatePath, mergedChapterPath);

    private static bool PathEntryIsSymlink(string path)
    {
        try
        {
            return new FileInfo(path).LinkTarget is not null;
        }
        catch
        {
            return true;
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
            // Fail closed: an entry that cannot be inspected is not proven absent.
            return true;
        }
    }

    /// <summary>
    /// Finds a page entry in the merged archive by index, handling different naming conventions including non-numeric names
    /// </summary>
    private ZipArchiveEntry? FindPageByIndex(ZipArchive mergedArchive, int pageIndex)
    {
        // First, get all image entries sorted naturally to establish the canonical order
        var imageEntries = mergedArchive
            .Entries.Where(e => IsImageFile(e.Name) && !e.FullName.EndsWith("/"))
            .OrderBy(e => e.Name, new NaturalStringComparer())
            .ToList();

        // If pageIndex is within range, return by position (most reliable for any naming scheme)
        if (pageIndex >= 0 && pageIndex < imageEntries.Count)
        {
            return imageEntries[pageIndex];
        }

        // If out of range, try numeric matching as fallback for edge cases
        // This handles specific numeric patterns that might exist
        var possibleFormats = new[]
        {
            $"{pageIndex:D4}", // 4-digit padding (our standard)
            $"{pageIndex:D3}", // 3-digit padding
            $"{pageIndex:D2}", // 2-digit padding
            $"{pageIndex:D1}", // 1-digit (no padding)
            pageIndex.ToString(), // Plain number
        };

        foreach (string format in possibleFormats)
        {
            ZipArchiveEntry? entry = imageEntries.FirstOrDefault(e =>
                e.Name.StartsWith(format + ".")
                || e.Name.StartsWith(format + "_")
                || e.Name.Equals(
                    format + Path.GetExtension(e.Name),
                    StringComparison.OrdinalIgnoreCase
                )
            );

            if (entry != null)
            {
                logger.LogDebug(
                    "Found page {PageIndex} using numeric format '{Format}': {EntryName}",
                    pageIndex,
                    format,
                    entry.Name
                );
                return entry;
            }
        }

        logger.LogWarning(
            "Could not find page at index {PageIndex} in archive with {TotalPages} pages. Available pages: {PageNames}",
            pageIndex,
            imageEntries.Count,
            string.Join(", ", imageEntries.Take(5).Select(e => e.Name))
        );

        return null;
    }

    private bool IsLatestChapter(string baseNumber, HashSet<string> allChapterNumbers)
    {
        if (!ChapterNumberHelper.TryParseChapterNumber(baseNumber, out decimal baseNum))
        {
            return false;
        }

        return ChapterNumberHelper.IsLatestChapterBase(Math.Floor(baseNum), allChapterNumbers);
    }

    private string? ExtractChapterNumber(string fileName)
    {
        return ChapterNumberHelper.ExtractChapterNumber(fileName);
    }

    private string? ExtractChapterNumber(FoundChapter chapter)
    {
        return ChapterNumberHelper.ExtractChapterNumber(chapter);
    }

    private static string MergeLookupKey(string fileName, string? chapterNumber)
    {
        string canonicalNumber = chapterNumber ?? string.Empty;
        if (ChapterNumberHelper.TryParseChapterNumber(canonicalNumber, out decimal parsed))
        {
            canonicalNumber = ChapterNumberHelper.FormatChapterNumber(parsed);
        }

        return $"{fileName}\u001f{canonicalNumber}";
    }

    private string? ExtractBaseChapterNumber(string chapterNumber)
    {
        if (ChapterNumberHelper.TryGetBaseChapterNumber(chapterNumber, out string baseNumber))
        {
            return baseNumber;
        }

        // Preserve the legacy fallback for non-numeric input; numeric parsing is invariant and the
        // base number is always formatted invariantly.
        int dotIndex = chapterNumber.IndexOf('.', StringComparison.Ordinal);
        if (dotIndex > 0)
        {
            return chapterNumber[..dotIndex];
        }

        return chapterNumber;
    }

    private decimal? ExtractPartNumber(string? chapterNumber)
    {
        if (string.IsNullOrEmpty(chapterNumber))
        {
            return null;
        }

        if (ChapterNumberHelper.TryParseChapterNumber(chapterNumber, out decimal number))
        {
            return number;
        }

        return null;
    }

    private string GenerateMergedFileName(FoundChapter firstPart, string baseChapterNumber)
    {
        return ChapterNumberHelper.GenerateMergedFileName(firstPart.FileName, baseChapterNumber);
    }

    private string? GenerateMergedChapterTitle(string? originalTitle, string baseChapterNumber)
    {
        if (string.IsNullOrEmpty(originalTitle))
        {
            return null;
        }

        return ChapterNumberHelper.ReplaceChapterNumberWithBase(originalTitle, baseChapterNumber);
    }

    /// <summary>
    ///     Extracts the longest consecutive sequence of chapter parts from the beginning.
    ///     This allows merging even when there are gaps (e.g., 1.1, 1.2, 1.5 will merge 1.1 and 1.2).
    ///     Supports flexible sequences:
    ///     - Starting with base number (e.g., 22, 22.1, 22.2)
    ///     - Starting with .1 (e.g., 22.1, 22.2, 22.3)
    ///     - Special case: base followed directly by .2 (e.g., 22, 22.2, 22.3)
    /// </summary>
    /// <param name="chapters">All chapters for a given base number</param>
    /// <param name="baseNumber">The base chapter number</param>
    /// <returns>A list containing only the consecutive chapters from the start</returns>
    private List<FoundChapter> GetConsecutiveChapterParts(
        List<FoundChapter> chapters,
        string baseNumber
    )
    {
        if (chapters.Count < 2)
        {
            return new List<FoundChapter>();
        }

        // Extract and parse chapter numbers in a single pass for efficiency
        var chaptersWithNumbers = chapters
            .Select(chapter =>
            {
                string? chapterNum = ExtractChapterNumber(chapter);
                return new
                {
                    Chapter = chapter,
                    Number = chapterNum != null
                    && ChapterNumberHelper.TryParseChapterNumber(chapterNum, out decimal num)
                        ? (decimal?)num
                        : null,
                };
            })
            .Where(x => x.Number.HasValue)
            .OrderBy(x => x.Number!.Value)
            .ToList();

        if (chaptersWithNumbers.Count < 2)
        {
            return new List<FoundChapter>();
        }

        // Check for duplicates
        if (
            chaptersWithNumbers.Select(x => x.Number!.Value).Distinct().Count()
            != chaptersWithNumbers.Count
        )
        {
            return new List<FoundChapter>();
        }

        if (!ChapterNumberHelper.TryParseChapterNumber(baseNumber, out decimal baseNum))
        {
            return new List<FoundChapter>();
        }

        int sequenceCount = ChapterNumberHelper.CountLeadingConsecutiveParts(
            chaptersWithNumbers.Select(x => x.Number!.Value).ToList(),
            baseNum
        );
        return chaptersWithNumbers.Take(sequenceCount).Select(x => x.Chapter).ToList();
    }

    /// <summary>
    ///     Validates that the chapters represent consecutive parts with 0.1 increments
    ///     Supports flexible sequences that can start with base number or .1
    ///     Valid examples:
    ///     - 22.1, 22.2, 22.3 ✓ (consecutive 0.1 increments)
    ///     - 22, 22.1, 22.2 ✓ (base followed by consecutive parts)
    ///     - 22, 22.2 ✓ (special case: base + .2)
    ///     - 22, 22.2, 22.3, 22.4 ✓ (special case continuing as regular sequence)
    ///     - 22.1, 22.2 ✓ (consecutive pair)
    ///     Invalid examples:
    ///     - 22.1, 22.3 ✗ (missing 22.2)
    ///     - 5, 5.5 ✗ (5.5 is special chapter, not part)
    ///     - 22, 22.3 ✗ (gap from base to .3)
    ///     - 22.1, 22.1 ✗ (duplicate chapter numbers)
    /// </summary>
    private bool AreConsecutiveChapterParts(List<FoundChapter> chapters, string baseNumber)
    {
        if (chapters.Count < 2)
        {
            return false;
        }

        // Extract and sort the decimal parts
        List<decimal> chapterNumbers = chapters
            .Select(ExtractChapterNumber)
            .Where(n => n != null)
            .Select(n =>
                ChapterNumberHelper.TryParseChapterNumber(n, out decimal num) ? (decimal?)num : null
            )
            .Where(n => n.HasValue)
            .Select(n => n!.Value)
            .OrderBy(n => n)
            .ToList();

        if (chapterNumbers.Count != chapters.Count)
        {
            return false;
        }

        // Check for duplicate chapter numbers - don't allow merging of chapters with the same number
        if (chapterNumbers.Distinct().Count() != chapterNumbers.Count)
        {
            return false;
        }

        if (!ChapterNumberHelper.TryParseChapterNumber(baseNumber, out decimal baseNum))
        {
            return false;
        }

        return ChapterNumberHelper.CountLeadingConsecutiveParts(chapterNumbers, baseNum)
            == chapterNumbers.Count;
    }

    /// <summary>
    /// Determines if a chapter number represents a chapter part that can be added to a merged chapter.
    /// For example, "2.3" is a part of base chapter "2".
    /// </summary>
    /// <param name="chapterNumber">The full chapter number (e.g., "2.3")</param>
    /// <param name="baseNumber">The base chapter number (e.g., "2")</param>
    /// <returns>True if this is a valid chapter part for the base number</returns>
    private bool IsChapterPart(string chapterNumber, string baseNumber)
    {
        return ChapterNumberHelper.IsChapterPartNumber(chapterNumber, baseNumber);
    }

    /// <summary>
    /// Creates a temporary FoundChapter for internal processing.
    /// </summary>
    private static FoundChapter CreateFoundChapter(string fileName, string chapterNumber)
    {
        return new FoundChapter(
            fileName,
            fileName,
            ChapterStorageType.Cbz,
            new ExtractedMetadata("", null, chapterNumber)
        );
    }

    private static bool IsImageFile(string fileName) =>
        ImageConstants.IsSupportedImageFileName(fileName);
}

/// <summary>
///     Natural string comparer for proper numeric sorting (e.g., "page2.jpg" before "page10.jpg")
/// </summary>
public class NaturalStringComparer : IComparer<string>
{
    public int Compare(string? x, string? y)
    {
        if (x == null && y == null)
        {
            return 0;
        }

        if (x == null)
        {
            return -1;
        }

        if (y == null)
        {
            return 1;
        }

        List<object> xParts = GetParts(x);
        List<object> yParts = GetParts(y);

        int minLength = Math.Min(xParts.Count, yParts.Count);

        for (int i = 0; i < minLength; i++)
        {
            int result = CompareParts(xParts[i], yParts[i]);
            if (result != 0)
            {
                return result;
            }
        }

        return xParts.Count.CompareTo(yParts.Count);
    }

    private static List<object> GetParts(string str)
    {
        var parts = new List<object>();
        string current = "";
        bool isNumber = false;

        foreach (char c in str)
        {
            bool charIsNumber = char.IsDigit(c);

            if (charIsNumber != isNumber)
            {
                if (!string.IsNullOrEmpty(current))
                {
                    parts.Add(isNumber ? int.Parse(current) : current);
                }

                current = c.ToString();
                isNumber = charIsNumber;
            }
            else
            {
                current += c;
            }
        }

        if (!string.IsNullOrEmpty(current))
        {
            parts.Add(isNumber ? int.Parse(current) : current);
        }

        return parts;
    }

    private static int CompareParts(object x, object y)
    {
        if (x is int xInt && y is int yInt)
        {
            return xInt.CompareTo(yInt);
        }

        return string.Compare(x.ToString(), y.ToString(), StringComparison.Ordinal);
    }
}
