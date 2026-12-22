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

    // COMPATIBILITY-ONLY (production-dead): classic/test compatibility surface; production wiring
    // uses the IChapterPartMergerGuarded overloads/planner paths, and this unguarded overload is
    // kept for existing tests and unguarded substitutes.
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

    // COMPATIBILITY-ONLY (production-dead): classic/test compatibility surface; production wiring
    // uses the IChapterPartMergerGuarded overloads/planner paths, and this unguarded overload is
    // kept for existing tests and unguarded substitutes.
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

    // COMPATIBILITY-ONLY (production-dead): classic/test compatibility surface; production wiring
    // uses the IChapterPartMergerGuarded overloads/planner paths, and this unguarded overload is
    // kept for existing tests and unguarded substitutes.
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

    private sealed record MergedSourceSnapshot(
        FoundChapter Chapter,
        string FullPath,
        string ContentHash,
        IReadOnlyList<string> PageNames,
        bool IsSymbolicLink
    );

    private sealed class MergedArchiveStaging
    {
        public required string MergedFileName { get; init; }
        public required string FinalMergedFilePath { get; init; }
        public required string TempMergedFilePath { get; init; }
        public required string OutputPath { get; init; }
        public required ExtractedMetadata TargetMetadata { get; init; }
        public required List<OriginalChapterPart> OriginalParts { get; init; }
        public required List<MergedSourceSnapshot> Sources { get; init; }
        public required string StagedContentHash { get; init; }
        public required IReadOnlyList<string> StagedPageNames { get; init; }
        public required IReadOnlyList<string> CreatedDirectories { get; init; }
        public bool Published { get; set; }
    }

    private sealed record RestoreSourceSnapshot(
        string FullPath,
        string ContentHash,
        IReadOnlyList<string> PageNames,
        bool IsSymbolicLink
    );

    private sealed record RestoreTargetSnapshot(
        bool Exists,
        bool IsSymbolicLink,
        bool IsRegularFile,
        string? ContentHash
    );

    private sealed class RestorePartPlan
    {
        public required OriginalChapterPart OriginalPart { get; init; }
        public required int OriginalIndex { get; init; }
        public required string FinalPath { get; init; }
        public required string TempPath { get; init; }
        public required bool ReplacesMergedArchive { get; init; }
        public RestoreTargetSnapshot TargetPreState { get; set; } = new(false, false, false, null);
        public string StagedContentHash { get; set; } = string.Empty;
        public IReadOnlyList<string> StagedPageNames { get; set; } = [];
        public bool Published { get; set; }
    }

    private sealed class RestoreStaging
    {
        public required string NormalizedOutputDirectory { get; init; }
        public required string MergedChapterPath { get; init; }
        public required RestoreSourceSnapshot MergedSnapshot { get; init; }
        public required List<RestorePartPlan> Parts { get; init; }
    }

    private static readonly AsyncLocal<Action<RestoreStagingContext>?> AfterRestoreStagingHookForTest =
        new();

    internal static IDisposable BeginAfterRestoreStagingHookForTest(
        Action<RestoreStagingContext> hook
    )
    {
        ArgumentNullException.ThrowIfNull(hook);
        Action<RestoreStagingContext>? previous = AfterRestoreStagingHookForTest.Value;
        AfterRestoreStagingHookForTest.Value = hook;
        return new AfterRestoreStagingHookScope(previous);
    }

    private sealed class AfterRestoreStagingHookScope(Action<RestoreStagingContext>? previous)
        : IDisposable
    {
        public void Dispose() => AfterRestoreStagingHookForTest.Value = previous;
    }

    internal sealed record RestoreStagingPart(
        string FileName,
        string FinalPath,
        string TempPath,
        bool ReplacesMergedArchive
    )
    {
        public string PartPath => FinalPath;
        public string DestinationPath => FinalPath;
        public string StagedTempPath => TempPath;
    }

    internal sealed record RestoreStagingContext(
        string MergedChapterPath,
        IReadOnlyList<RestoreStagingPart> Parts
    )
    {
        public string MergedArchivePath => MergedChapterPath;
        public string MergedPath => MergedChapterPath;
        public IReadOnlyList<string> FinalPaths => Parts.Select(part => part.FinalPath).ToList();
        public IReadOnlyList<string> OutputPaths => FinalPaths;
        public IReadOnlyList<string> PartPaths => FinalPaths;
        public IReadOnlyList<string> PartFinalPaths => FinalPaths;
        public IReadOnlyList<string> StagedTempPaths =>
            Parts.Select(part => part.TempPath).ToList();
        public IReadOnlyList<string> TempPaths => StagedTempPaths;
        public IReadOnlyList<string> PartTempPaths => StagedTempPaths;
        public IReadOnlyList<string> PartStagedTempPaths => StagedTempPaths;
        public IReadOnlyList<bool> ReplacesMergedArchiveFlags =>
            Parts.Select(part => part.ReplacesMergedArchive).ToList();
        public IReadOnlyList<bool> ReplacesMergedArchive => ReplacesMergedArchiveFlags;
    }

    private static readonly AsyncLocal<Action?> AfterMergedStagingHookForTest = new();

    internal static IDisposable BeginAfterStagingHookForTest(Action hook)
    {
        ArgumentNullException.ThrowIfNull(hook);
        Action? previous = AfterMergedStagingHookForTest.Value;
        AfterMergedStagingHookForTest.Value = hook;
        return new AfterStagingHookScope(previous);
    }

    private sealed class AfterStagingHookScope(Action? previous) : IDisposable
    {
        public void Dispose() => AfterMergedStagingHookForTest.Value = previous;
    }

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
        // Confine created-directory tracking and cleanup to the known library roots when the
        // publish guard supplies them. The unguarded legacy path has no configured root in
        // scope, so it keeps the historical unfiltered behavior rather than guessing one.
        string?[]? allowedCreatedDirectoryRoots =
            mutationLibraryRoots.Length > 0 ? mutationLibraryRoots : null;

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
        }

        // A pre-existing target is never overwritten; refuse before any staging write.
        ThrowIfMergeTargetExists(mergedFileName, finalMergedFilePath);

        logger.LogInformation(
            "Attempting to create merged file: {MergedFileName} at path: {MergedFilePath}",
            mergedFileName,
            finalMergedFilePath
        );

        MergedArchiveStaging? staging = null;
        LibraryMutationSession? librarySession = null;
        try
        {
            // Phase A (staging): pack the merged archive into a private sibling temp under the
            // chapter write gate only. No library mutation gate is held and no target, backup or
            // journal is written; the expensive copy/ZIP/metadata work runs outside the library gate.
            staging = await StageMergedArchiveAsync(
                sortedParts,
                basePath,
                outputPath,
                finalMergedFilePath,
                mergedFileName,
                baseChapterNumber,
                targetMetadata,
                getActualFilePath,
                cancellationToken,
                allowedCreatedDirectoryRoots
            );

            if (publishGuard is null)
            {
                await PublishStagedMergedArchiveWithoutLibraryGateAsync(staging, cancellationToken);
                return FinishMerge(staging, sortedParts.Count);
            }

            // Phase B (publish): acquire the library gate with no chapter gate held (canonical
            // order library gate -> chapter gate -> permit), then revalidate every staged input and
            // the protected-original snapshot under the gates before marking the mutation and
            // publishing the staged archive.
            librarySession = await LibraryMutationSession.TryAcquireAsync(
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
            if (librarySession is null)
            {
                throw new InvalidOperationException(
                    $"Refusing to publish merged chapter '{finalMergedFilePath}': no complete fresh original archive index is available under the library mutation gate. No files were changed."
                );
            }

            await PublishStagedMergedArchiveWithLibraryGateAsync(
                staging,
                publishGuard,
                mutationLibraryRoots,
                librarySession,
                cancellationToken
            );
            return FinishMerge(staging, sortedParts.Count);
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
        finally
        {
            if (librarySession is not null)
            {
                await librarySession.DisposeAsync();
            }

            if (staging is { Published: false })
            {
                TryDeleteStagingTemp(staging.TempMergedFilePath);
                ChapterMergeStagingDirectories.TryRemoveCreatedEmptyDirectories(
                    staging.CreatedDirectories,
                    logger,
                    allowedCreatedDirectoryRoots
                );
            }
        }
    }

    private (FoundChapter mergedChapter, List<OriginalChapterPart> originalParts) FinishMerge(
        MergedArchiveStaging staging,
        int partCount
    )
    {
        var mergedChapter = new FoundChapter(
            staging.MergedFileName,
            Path.GetRelativePath(staging.OutputPath, staging.FinalMergedFilePath),
            ChapterStorageType.Cbz,
            staging.TargetMetadata
        );

        logger.LogInformation(
            "Merged {PartCount} chapter parts into {MergedFile}",
            partCount,
            staging.MergedFileName
        );

        return (mergedChapter, staging.OriginalParts);
    }

    private async Task<MergedArchiveStaging> StageMergedArchiveAsync(
        List<FoundChapter> sortedParts,
        string basePath,
        string outputPath,
        string finalMergedFilePath,
        string mergedFileName,
        string baseChapterNumber,
        ExtractedMetadata targetMetadata,
        Func<FoundChapter, string>? getActualFilePath,
        CancellationToken cancellationToken,
        IEnumerable<string?>? allowedCreatedDirectoryRoots = null
    )
    {
        var resolvedSources = new List<(FoundChapter Part, string Path)>(sortedParts.Count);
        foreach (FoundChapter part in sortedParts)
        {
            string partPath = getActualFilePath?.Invoke(part)
                ?? Path.Combine(basePath, part.RelativePath);
            if (!File.Exists(partPath))
            {
                throw new InvalidOperationException(
                    $"Refusing to merge chapter parts into '{mergedFileName}': source archive '{partPath}' is missing or not a regular file. No files were changed."
                );
            }

            resolvedSources.Add((part, partPath));
        }

        string tempMergedFilePath = TempSiblingPath.For(finalMergedFilePath, "merge");
        if (PathEntryExists(tempMergedFilePath))
        {
            throw new InvalidOperationException(
                $"Refusing to merge chapter parts into '{mergedFileName}': the staging path '{tempMergedFilePath}' already exists. No files were changed."
            );
        }

        string[] chapterWritePaths =
        [
            finalMergedFilePath,
            tempMergedFilePath,
            .. resolvedSources.Select(source => source.Path),
        ];
        using IDisposable chapterGate = await ChapterArchiveWriteGate.AcquireExclusiveAsync(
            chapterWritePaths,
            cancellationToken
        );
        using IDisposable chapterPermit = ArchiveMutationPermit.CreateScope(chapterWritePaths);

        var createdDirectories = new List<string>();
        try
        {
            var sourceSnapshots = new List<MergedSourceSnapshot>(resolvedSources.Count);
            foreach ((FoundChapter part, string partPath) in resolvedSources)
            {
                sourceSnapshots.Add(
                    await CaptureMergedSourceSnapshotAsync(part, partPath, cancellationToken)
                );
            }

            ChapterMergeStagingDirectories.CreateDirectoryTracked(
                outputPath,
                createdDirectories,
                allowedCreatedDirectoryRoots
            );

            var originalParts = new List<OriginalChapterPart>();

            // Create the merged CBZ file in the private staging temp.
            await using (
                ZipArchive mergedArchive = await ZipFile.OpenAsync(
                    tempMergedFilePath,
                    ZipArchiveMode.Create,
                    cancellationToken
                )
            )
            {
                int pageCounter = 0;

                foreach ((FoundChapter part, string partPath) in resolvedSources)
                {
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

            string stagedContentHash = await ContentHash.ComputeSha256HexAsync(
                tempMergedFilePath,
                cancellationToken
            );
            IReadOnlyList<string> stagedPageNames = await ReadImagePageNamesAsync(
                tempMergedFilePath,
                cancellationToken
            );

            // Verify the live sources still match the facts staging copied from: a source that
            // changed while the archive was packed is refused before any publish-phase write.
            await VerifyMergedSourceSnapshotsUnchangedAsync(
                sourceSnapshots,
                mergedFileName,
                "after staging copy",
                cancellationToken
            );
            ThrowIfMergeTargetExists(mergedFileName, finalMergedFilePath);

            AfterMergedStagingHookForTest.Value?.Invoke();

            return new MergedArchiveStaging
            {
                MergedFileName = mergedFileName,
                FinalMergedFilePath = finalMergedFilePath,
                TempMergedFilePath = tempMergedFilePath,
                OutputPath = outputPath,
                TargetMetadata = targetMetadata,
                OriginalParts = originalParts,
                Sources = sourceSnapshots,
                StagedContentHash = stagedContentHash,
                StagedPageNames = stagedPageNames,
                CreatedDirectories = createdDirectories,
            };
        }
        catch
        {
            TryDeleteStagingTemp(tempMergedFilePath);
            ChapterMergeStagingDirectories.TryRemoveCreatedEmptyDirectories(
                createdDirectories,
                logger,
                allowedCreatedDirectoryRoots
            );
            throw;
        }
    }

    private async Task PublishStagedMergedArchiveWithoutLibraryGateAsync(
        MergedArchiveStaging staging,
        CancellationToken cancellationToken
    )
    {
        string[] chapterWritePaths =
        [
            staging.FinalMergedFilePath,
            staging.TempMergedFilePath,
            .. staging.Sources.Select(source => source.FullPath),
        ];
        using IDisposable chapterGate = await ChapterArchiveWriteGate.AcquireExclusiveAsync(
            chapterWritePaths,
            cancellationToken
        );
        using IDisposable chapterPermit = ArchiveMutationPermit.CreateScope(chapterWritePaths);

        await CommitStagedMergedArchiveAsync(staging, beforeCommit: null, cancellationToken);
    }

    private async Task PublishStagedMergedArchiveWithLibraryGateAsync(
        MergedArchiveStaging staging,
        MergePublishGuard publishGuard,
        string?[] mutationLibraryRoots,
        LibraryMutationSession librarySession,
        CancellationToken cancellationToken
    )
    {
        string[] chapterWritePaths =
        [
            staging.FinalMergedFilePath,
            staging.TempMergedFilePath,
            .. staging.Sources.Select(source => source.FullPath),
        ];
        using IDisposable chapterGate = await ChapterArchiveWriteGate.AcquireExclusiveAsync(
            chapterWritePaths,
            cancellationToken
        );
        using IDisposable chapterPermit = ArchiveMutationPermit.CreateScope(chapterWritePaths);

        OriginalArchiveIndex? protectedOriginals = librarySession.Index;
        if (
            !ChapterMergeLibraryMutation.IsVersionedAndCurrentCovering(
                protectedOriginals,
                mutationLibraryRoots,
                librarySession.Batch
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
                librarySession.Batch
            )
        )
        {
            throw new InvalidOperationException(
                $"Refusing to publish merged chapter '{staging.FinalMergedFilePath}': the original archive index is incomplete, stale or pre-epoch ({protectedOriginals?.FailureReason ?? "reload failed"}). No files were changed."
            );
        }

        ArchiveDecision decision = protectedOriginals.Evaluate(
            staging.FinalMergedFilePath,
            publishGuard.OwnerChapterId,
            publishGuard.OperationTargetsOwnOriginal,
            logger
        );
        if (decision.Action != ArchiveMutationDecision.Proceed)
        {
            throw new InvalidOperationException(
                $"Refusing to publish merged chapter '{staging.FinalMergedFilePath}': {decision.Reason}. No files were changed."
            );
        }

        await CommitStagedMergedArchiveAsync(
            staging,
            librarySession.MarkMutationStarting,
            cancellationToken
        );
        librarySession.Index.Invalidate();
        publishGuard.ProtectedOriginals?.Invalidate();
    }

    private async Task CommitStagedMergedArchiveAsync(
        MergedArchiveStaging staging,
        Action? beforeCommit,
        CancellationToken cancellationToken
    )
    {
        ThrowIfMergeTargetExists(staging.MergedFileName, staging.FinalMergedFilePath);
        await VerifyMergedSourceSnapshotsUnchangedAsync(
            staging.Sources,
            staging.MergedFileName,
            "publish",
            cancellationToken
        );
        await VerifyStagedMergedArchiveAsync(staging, "publish", cancellationToken);

        if (
            ArchiveFileSafety.ClassifyPathIdentity(
                staging.FinalMergedFilePath,
                staging.TempMergedFilePath
            ) != PathIdentity.Different
        )
        {
            throw new InvalidOperationException(
                $"Refusing to publish merged chapter '{staging.FinalMergedFilePath}': the destination and its staging temp could not be proven distinct. No files were changed."
            );
        }

        // Everything from the stale-temp sweep in BeginWithTempPath through the rename is a
        // destructive library write, so the held library batch must be marked first.
        beforeCommit?.Invoke();
        using AtomicFileReplacement replacement = AtomicFileReplacement.BeginWithTempPath(
            staging.FinalMergedFilePath,
            staging.TempMergedFilePath,
            logger
        );

        // Exclusive publish: fails if anything appeared at the destination.
        replacement.CommitExclusive();
        staging.Published = true;

        bool publishedExists = File.Exists(staging.FinalMergedFilePath);
        bool tempStillExists = File.Exists(staging.TempMergedFilePath);
        bool readable = false;
        if (publishedExists)
        {
            try
            {
                using FileStream probe = File.OpenRead(staging.FinalMergedFilePath);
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
                $"Publishing merged chapter '{staging.FinalMergedFilePath}' could not be verified (exists: {publishedExists}, readable: {readable}, source temp remains: {tempStillExists}); the destination was not overwritten and recovery is required."
            );
        }

        logger.LogDebug(
            "Published merged file from sibling temp to final path: {FinalPath}",
            staging.FinalMergedFilePath
        );
    }

    private async Task<MergedSourceSnapshot> CaptureMergedSourceSnapshotAsync(
        FoundChapter part,
        string partPath,
        CancellationToken cancellationToken
    )
    {
        if (!File.Exists(partPath))
        {
            throw new InvalidOperationException(
                $"Refusing to merge chapter parts: source archive '{partPath}' is missing or not a regular file. No files were changed."
            );
        }

        string contentHash = await ContentHash.ComputeSha256HexAsync(partPath, cancellationToken);
        IReadOnlyList<string> pageNames = await ReadImagePageNamesAsync(
            partPath,
            cancellationToken
        );
        return new MergedSourceSnapshot(
            part,
            partPath,
            contentHash,
            pageNames,
            PathEntryIsSymlink(partPath)
        );
    }

    private async Task VerifyMergedSourceSnapshotsUnchangedAsync(
        IReadOnlyList<MergedSourceSnapshot> snapshots,
        string mergedFileName,
        string stage,
        CancellationToken cancellationToken
    )
    {
        foreach (MergedSourceSnapshot snapshot in snapshots)
        {
            string sourcePath = snapshot.FullPath;
            if (
                !File.Exists(sourcePath)
                || PathEntryIsSymlink(sourcePath) != snapshot.IsSymbolicLink
            )
            {
                throw new InvalidOperationException(
                    $"Refusing to merge chapter parts into '{mergedFileName}': source archive '{sourcePath}' changed after staging ({stage}: missing or symbolic link state changed). No files were changed."
                );
            }

            string actualHash = await ContentHash.ComputeSha256HexAsync(
                sourcePath,
                cancellationToken
            );
            if (!ContentHash.Matches(snapshot.ContentHash, actualHash))
            {
                throw new InvalidOperationException(
                    $"Refusing to merge chapter parts into '{mergedFileName}': source archive '{sourcePath}' changed after staging ({stage}: expected hash {snapshot.ContentHash}, actual {actualHash}). No files were changed."
                );
            }

            IReadOnlyList<string> actualPages = await ReadImagePageNamesAsync(
                sourcePath,
                cancellationToken
            );
            if (!actualPages.SequenceEqual(snapshot.PageNames, StringComparer.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Refusing to merge chapter parts into '{mergedFileName}': source archive '{sourcePath}' pages changed after staging ({stage}: expected [{string.Join(", ", snapshot.PageNames)}], actual [{string.Join(", ", actualPages)}]). No files were changed."
                );
            }
        }
    }

    private async Task VerifyStagedMergedArchiveAsync(
        MergedArchiveStaging staging,
        string stage,
        CancellationToken cancellationToken
    )
    {
        string tempPath = staging.TempMergedFilePath;
        if (!File.Exists(tempPath) || PathEntryIsSymlink(tempPath))
        {
            throw new InvalidOperationException(
                $"Refusing to publish merged chapter '{staging.FinalMergedFilePath}': the staged archive '{tempPath}' is missing or is a symbolic link ({stage}). No files were changed."
            );
        }

        string actualHash = await ContentHash.ComputeSha256HexAsync(tempPath, cancellationToken);
        if (!ContentHash.Matches(staging.StagedContentHash, actualHash))
        {
            throw new InvalidOperationException(
                $"Refusing to publish merged chapter '{staging.FinalMergedFilePath}': the staged archive changed after staging ({stage}: expected hash {staging.StagedContentHash}, actual {actualHash}). No files were changed."
            );
        }

        IReadOnlyList<string> actualPages = await ReadImagePageNamesAsync(
            tempPath,
            cancellationToken
        );
        if (!actualPages.SequenceEqual(staging.StagedPageNames, StringComparer.Ordinal))
        {
            throw new InvalidOperationException(
                $"Refusing to publish merged chapter '{staging.FinalMergedFilePath}': the staged archive pages changed after staging ({stage}: expected [{string.Join(", ", staging.StagedPageNames)}], actual [{string.Join(", ", actualPages)}]). No files were changed."
            );
        }
    }

    private static async Task<IReadOnlyList<string>> ReadImagePageNamesAsync(
        string archivePath,
        CancellationToken cancellationToken
    )
    {
        await using ZipArchive archive = await ZipFile.OpenReadAsync(
            archivePath,
            cancellationToken
        );
        return archive
            .Entries.Where(e => IsImageFile(e.Name) && !e.FullName.EndsWith("/"))
            .OrderBy(e => e.Name, new NaturalStringComparer())
            .Select(e => e.Name)
            .ToList();
    }

    private void ThrowIfMergeTargetExists(string mergedFileName, string finalMergedFilePath)
    {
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

            throw new InvalidOperationException(
                localizer[
                    "Error_MergeTargetFileExists",
                    mergedFileName,
                    finalMergedFilePath,
                    Path.GetDirectoryName(finalMergedFilePath) ?? "Unknown directory"
                ]
            );
        }
    }

    private void TryDeleteStagingTemp(string tempPath)
    {
        try
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Failed to delete the unused merged staging archive {Temp}.",
                tempPath
            );
        }
    }

    // NOT production-dead: this unguarded staging overload is production-live for
    // ChapterMergeRevertService, which uses it to stage restored parts before its guarded publish.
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
            onPartPublishedAsync: null,
            prepareArchiveReplacementAsync: null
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

            if (heldLibraryBatch is not null && !heldLibraryBatch.Covers(restoreGuard.LibraryRoot))
            {
                throw new InvalidOperationException(
                    $"Refusing to restore chapter parts into '{normalizedOutputDirectory}': the held library mutation batch does not cover library root '{restoreGuard.LibraryRoot}'. No files were changed."
                );
            }
        }

        LibraryMutationSession? ownedLibrarySession = null;
        LibraryMutationBatch? activeLibraryBatch = heldLibraryBatch;
        OriginalArchiveIndex? restoreOriginals = heldOriginals ?? restoreGuard?.ProtectedOriginals;
        RestoreStaging? staging = null;
        try
        {
            // Phase A (staging): build every restored part archive in a private sibling temp under
            // the chapter write gate only. No library mutation gate is held and no target, backup or
            // journal is written; the expensive extraction/ZIP/metadata work runs outside the
            // library gate.
            staging = await StageRestorePartsAsync(
                mergedChapterPath,
                originalParts,
                normalizedOutputDirectory,
                prepareArchiveReplacementAsync,
                cancellationToken
            );

            if (restoreGuard is null)
            {
                List<FoundChapter> legacyRestored = await PublishStagedRestorePartsAsync(
                    staging,
                    restoreGuard: null,
                    activeLibraryBatch: null,
                    restoreLibraryRoots,
                    initialOriginals: null,
                    onPartPublishedAsync,
                    prepareArchiveReplacementAsync,
                    cancellationToken
                );
                logger.LogInformation(
                    "Restored {PartCount} chapter parts from {MergedFile}",
                    originalParts.Count,
                    Path.GetFileName(mergedChapterPath)
                );
                return legacyRestored;
            }

            // Phase B (publish): acquire the library gate with no chapter gate held (canonical
            // order library gate -> chapter gate -> permit), then revalidate every staged input,
            // target and protected-original snapshot under the gates before marking the mutation
            // and publishing the staged parts.
            if (heldLibraryBatch is null)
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
                        $"Refusing to restore chapter parts into '{normalizedOutputDirectory}': no complete fresh original archive index is available under the library mutation gate (the original archive index is incomplete, stale or pre-epoch). No files were changed."
                    );
                }

                activeLibraryBatch = ownedLibrarySession.Batch;
                restoreOriginals = ownedLibrarySession.Index;
            }

            List<FoundChapter> restored = await PublishStagedRestorePartsAsync(
                staging,
                restoreGuard,
                activeLibraryBatch,
                restoreLibraryRoots,
                restoreOriginals,
                onPartPublishedAsync,
                prepareArchiveReplacementAsync,
                cancellationToken
            );
            logger.LogInformation(
                "Restored {PartCount} chapter parts from {MergedFile}",
                originalParts.Count,
                Path.GetFileName(mergedChapterPath)
            );
            return restored;
        }
        catch (Exception ex)
        {
            if (activeLibraryBatch?.MutationStarted == true)
            {
                restoreGuard?.ProtectedOriginals?.Invalidate();
                restoreOriginals?.Invalidate();
            }

            logger.LogError(
                ex,
                "Failed to restore chapter parts from {MergedFile}. Cleaning up temporary files.",
                Path.GetFileName(mergedChapterPath)
            );
            throw;
        }
        finally
        {
            if (staging is not null)
            {
                foreach (RestorePartPlan part in staging.Parts)
                {
                    TryDeleteStagingTemp(part.TempPath);
                }
            }

            if (ownedLibrarySession is not null)
            {
                await ownedLibrarySession.DisposeAsync();
            }
        }
    }

    private async Task<RestoreStaging> StageRestorePartsAsync(
        string mergedChapterPath,
        List<OriginalChapterPart> originalParts,
        string normalizedOutputDirectory,
        Func<
            RestoredChapterPartPublication,
            string,
            CancellationToken,
            Task
        >? prepareArchiveReplacementAsync,
        CancellationToken cancellationToken
    )
    {
        var plans = new List<RestorePartPlan>(originalParts.Count);
        for (int index = 0; index < originalParts.Count; index++)
        {
            OriginalChapterPart originalPart = originalParts[index];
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

            bool replacesMergedArchive =
                prepareArchiveReplacementAsync is not null
                && ArchiveFileSafety.IsProvenSameEntry(partPath, mergedChapterPath);
            string stagedPartPath = TempSiblingPath.For(partPath, "restore");
            plans.Add(
                new RestorePartPlan
                {
                    OriginalPart = originalPart,
                    OriginalIndex = index,
                    FinalPath = partPath,
                    TempPath = stagedPartPath,
                    ReplacesMergedArchive = replacesMergedArchive,
                }
            );
        }

        string[] chapterWritePaths = plans
            .SelectMany(plan => new[] { plan.FinalPath, plan.TempPath })
            .ToArray();
        using IDisposable chapterGate = await ChapterArchiveWriteGate.AcquireUncoveredAsync(
            chapterWritePaths,
            cancellationToken
        );
        using IDisposable chapterPermit = ArchiveMutationPermit.CreateScope(chapterWritePaths);

        var createdTempPaths = new List<string>(plans.Count);
        try
        {
            foreach (RestorePartPlan plan in plans)
            {
                if (PathEntryExists(plan.FinalPath))
                {
                    if (
                        !plan.ReplacesMergedArchive
                        || PathEntryIsSymlink(plan.FinalPath)
                        || !File.Exists(plan.FinalPath)
                    )
                    {
                        throw new IOException(
                            $"Refusing to restore chapter part '{plan.FinalPath}': the path already exists and will not be overwritten."
                        );
                    }
                }

                if (PathEntryExists(plan.TempPath))
                {
                    throw new IOException(
                        $"Refusing to restore chapter part '{plan.FinalPath}': the staging path '{plan.TempPath}' already exists."
                    );
                }
            }

            VerifyRestorePathIdentities(plans, mergedChapterPath);

            RestoreSourceSnapshot mergedSnapshot = await CaptureRestoreSourceSnapshotAsync(
                mergedChapterPath,
                cancellationToken
            );
            foreach (RestorePartPlan plan in plans)
            {
                plan.TargetPreState = await CaptureRestoreTargetSnapshotAsync(
                    plan,
                    cancellationToken
                );
            }

            ZipArchive? mergedArchive = await ZipFile.OpenReadAsync(
                mergedChapterPath,
                cancellationToken
            );
            try
            {
                foreach (RestorePartPlan plan in plans)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    createdTempPaths.Add(plan.TempPath);
                    await BuildRestoredPartArchiveAsync(
                        mergedArchive,
                        plan,
                        mergedChapterPath,
                        cancellationToken
                    );
                    await VerifyBuiltRestoredPartArchiveAsync(plan, cancellationToken);
                }
            }
            finally
            {
                if (mergedArchive is not null)
                {
                    await mergedArchive.DisposeAsync();
                }
            }

            await VerifyRestoreSourceSnapshotUnchangedAsync(
                mergedChapterPath,
                mergedSnapshot,
                "after staging copy",
                cancellationToken
            );
            await VerifyRestoreTargetPreStatesAsync(plans, "after staging copy", cancellationToken);

            var hookParts = plans
                .Select(plan => new RestoreStagingPart(
                    plan.OriginalPart.FileName,
                    plan.FinalPath,
                    plan.TempPath,
                    plan.ReplacesMergedArchive
                ))
                .ToList();
            AfterRestoreStagingHookForTest.Value?.Invoke(
                new RestoreStagingContext(mergedChapterPath, hookParts)
            );
            cancellationToken.ThrowIfCancellationRequested();

            return new RestoreStaging
            {
                NormalizedOutputDirectory = normalizedOutputDirectory,
                MergedChapterPath = mergedChapterPath,
                MergedSnapshot = mergedSnapshot,
                Parts = plans,
            };
        }
        catch
        {
            foreach (string tempPath in createdTempPaths)
            {
                TryDeleteStagingTemp(tempPath);
            }

            throw;
        }
    }

    private async Task BuildRestoredPartArchiveAsync(
        ZipArchive mergedArchive,
        RestorePartPlan plan,
        string mergedChapterPath,
        CancellationToken cancellationToken
    )
    {
        OriginalChapterPart originalPart = plan.OriginalPart;

        // Create the individual part CBZ in the staging temp.
        await using (
            ZipArchive partArchive = await ZipFile.OpenAsync(
                plan.TempPath,
                ZipArchiveMode.Create,
                cancellationToken
            )
        )
        {
            // Extract pages for this part
            for (int i = originalPart.StartPageIndex; i <= originalPart.EndPageIndex; i++)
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

                    ZipArchiveEntry partEntry = partArchive.CreateEntry(originalPageName);
                    await using (
                        Stream mergedStream = await mergedEntry.OpenAsync(cancellationToken)
                    )
                    await using (Stream partStream = await partEntry.OpenAsync(cancellationToken))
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
                ZipArchiveEntry comicInfoEntry = partArchive.CreateEntry("ComicInfo.xml");
                await using (
                    Stream comicInfoStream = await comicInfoEntry.OpenAsync(cancellationToken)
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
                await metadataHandling.WriteComicInfoAsync(partArchive, originalPart.Metadata);
                logger.LogDebug(
                    "Generated ComicInfo.xml from basic metadata for {FileName} (legacy compatibility)",
                    originalPart.FileName
                );
            }
        }
    }

    private async Task VerifyBuiltRestoredPartArchiveAsync(
        RestorePartPlan plan,
        CancellationToken cancellationToken
    )
    {
        if (!File.Exists(plan.TempPath) || PathEntryIsSymlink(plan.TempPath))
        {
            throw new IOException(
                $"Refusing to publish restored chapter part '{plan.FinalPath}': the staged archive '{plan.TempPath}' is missing or is a symbolic link."
            );
        }

        // Verify the staged archive is a complete readable ZIP before publishing.
        try
        {
            await using ZipArchive stagedCheck = await ZipFile.OpenReadAsync(
                plan.TempPath,
                cancellationToken
            );
            _ = stagedCheck.Entries.Count;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            throw new IOException(
                $"Refusing to publish restored chapter part '{plan.FinalPath}': the staged archive '{plan.TempPath}' is not readable: {ex.Message}",
                ex
            );
        }

        plan.StagedContentHash = await ContentHash.ComputeSha256HexAsync(
            plan.TempPath,
            cancellationToken
        );
        plan.StagedPageNames = await ReadImagePageNamesAsync(plan.TempPath, cancellationToken);
    }

    private async Task<RestoreSourceSnapshot> CaptureRestoreSourceSnapshotAsync(
        string mergedChapterPath,
        CancellationToken cancellationToken
    )
    {
        if (!File.Exists(mergedChapterPath))
        {
            throw new InvalidOperationException(
                $"Refusing to restore chapter parts from '{mergedChapterPath}': the merged archive is missing or not a regular file. No files were changed."
            );
        }

        bool isSymbolicLink = PathEntryIsSymlink(mergedChapterPath);
        string contentHash = await ContentHash.ComputeSha256HexAsync(
            mergedChapterPath,
            cancellationToken
        );
        IReadOnlyList<string> pageNames = await ReadImagePageNamesAsync(
            mergedChapterPath,
            cancellationToken
        );
        return new RestoreSourceSnapshot(mergedChapterPath, contentHash, pageNames, isSymbolicLink);
    }

    private async Task<RestoreTargetSnapshot> CaptureRestoreTargetSnapshotAsync(
        RestorePartPlan plan,
        CancellationToken cancellationToken
    )
    {
        string finalPath = plan.FinalPath;
        bool exists = PathEntryExists(finalPath);
        if (plan.ReplacesMergedArchive)
        {
            bool isSymbolicLink = exists && PathEntryIsSymlink(finalPath);
            bool isRegularFile = exists && !isSymbolicLink && File.Exists(finalPath);
            if (!isRegularFile)
            {
                throw new IOException(
                    $"Refusing to restore chapter part '{finalPath}': the path already exists and is not a regular non-symlink file that can be replaced in place."
                );
            }

            string contentHash = await ContentHash.ComputeSha256HexAsync(
                finalPath,
                cancellationToken
            );
            return new RestoreTargetSnapshot(
                true,
                IsSymbolicLink: isSymbolicLink,
                IsRegularFile: isRegularFile,
                ContentHash: contentHash
            );
        }

        return new RestoreTargetSnapshot(
            exists,
            IsSymbolicLink: false,
            IsRegularFile: false,
            ContentHash: null
        );
    }

    private async Task VerifyRestoreSourceSnapshotUnchangedAsync(
        string mergedChapterPath,
        RestoreSourceSnapshot snapshot,
        string stage,
        CancellationToken cancellationToken
    )
    {
        if (!File.Exists(mergedChapterPath))
        {
            throw new InvalidOperationException(
                $"Refusing to restore chapter parts from '{mergedChapterPath}': the merged archive is missing or not a regular file ({stage}: changed after staging). No files were changed."
            );
        }

        if (PathEntryIsSymlink(mergedChapterPath) != snapshot.IsSymbolicLink)
        {
            throw new InvalidOperationException(
                $"Refusing to restore chapter parts from '{mergedChapterPath}': the merged archive changed after staging ({stage}: symbolic link state changed). No files were changed."
            );
        }

        string actualHash = await ContentHash.ComputeSha256HexAsync(
            mergedChapterPath,
            cancellationToken
        );
        if (!ContentHash.Matches(snapshot.ContentHash, actualHash))
        {
            throw new InvalidOperationException(
                $"Refusing to restore chapter parts from '{mergedChapterPath}': the merged archive changed after staging ({stage}: expected hash {snapshot.ContentHash}, actual {actualHash}). No files were changed."
            );
        }

        IReadOnlyList<string> actualPages = await ReadImagePageNamesAsync(
            mergedChapterPath,
            cancellationToken
        );
        if (!actualPages.SequenceEqual(snapshot.PageNames, StringComparer.Ordinal))
        {
            throw new InvalidOperationException(
                $"Refusing to restore chapter parts from '{mergedChapterPath}': the merged archive pages changed after staging ({stage}: expected [{string.Join(", ", snapshot.PageNames)}], actual [{string.Join(", ", actualPages)}]). No files were changed."
            );
        }
    }

    private async Task VerifyRestoreTargetPreStatesAsync(
        IReadOnlyList<RestorePartPlan> plans,
        string stage,
        CancellationToken cancellationToken
    )
    {
        foreach (RestorePartPlan plan in plans)
        {
            RestoreTargetSnapshot preState = plan.TargetPreState;
            if (!plan.ReplacesMergedArchive)
            {
                if (preState.Exists || PathEntryExists(plan.FinalPath))
                {
                    throw new IOException(
                        $"Refusing to restore chapter part '{plan.FinalPath}': the path already exists and will not be overwritten ({stage}: changed after staging)."
                    );
                }

                continue;
            }

            if (
                !File.Exists(plan.FinalPath)
                || PathEntryIsSymlink(plan.FinalPath)
                || !preState.Exists
                || preState.IsSymbolicLink
                || !preState.IsRegularFile
            )
            {
                throw new IOException(
                    $"Refusing to restore chapter part '{plan.FinalPath}': the base-in-place destination changed after staging ({stage}: missing, not a regular file or symbolic link state changed)."
                );
            }

            string actualHash = await ContentHash.ComputeSha256HexAsync(
                plan.FinalPath,
                cancellationToken
            );
            if (!ContentHash.Matches(preState.ContentHash, actualHash))
            {
                throw new IOException(
                    $"Refusing to restore chapter part '{plan.FinalPath}': the base-in-place destination changed after staging ({stage}: expected hash {preState.ContentHash ?? "none"}, actual {actualHash})."
                );
            }
        }
    }

    private async Task VerifyStagedRestorePartAsync(
        RestorePartPlan plan,
        string stage,
        CancellationToken cancellationToken
    )
    {
        if (!File.Exists(plan.TempPath) || PathEntryIsSymlink(plan.TempPath))
        {
            throw new InvalidOperationException(
                $"Refusing to publish restored chapter part '{plan.FinalPath}': the staged archive '{plan.TempPath}' is missing or is a symbolic link ({stage}). No files were changed."
            );
        }

        string actualHash = await ContentHash.ComputeSha256HexAsync(
            plan.TempPath,
            cancellationToken
        );
        if (!ContentHash.Matches(plan.StagedContentHash, actualHash))
        {
            throw new InvalidOperationException(
                $"Refusing to publish restored chapter part '{plan.FinalPath}': the staged archive changed after staging ({stage}: expected hash {plan.StagedContentHash}, actual {actualHash}). No files were changed."
            );
        }

        IReadOnlyList<string> actualPages = await ReadImagePageNamesAsync(
            plan.TempPath,
            cancellationToken
        );
        if (!actualPages.SequenceEqual(plan.StagedPageNames, StringComparer.Ordinal))
        {
            throw new InvalidOperationException(
                $"Refusing to publish restored chapter part '{plan.FinalPath}': the staged archive pages changed after staging ({stage}: expected [{string.Join(", ", plan.StagedPageNames)}], actual [{string.Join(", ", actualPages)}]). No files were changed."
            );
        }
    }

    private static void VerifyRestorePathIdentities(
        IReadOnlyList<RestorePartPlan> plans,
        string mergedChapterPath
    )
    {
        for (int i = 0; i < plans.Count; i++)
        {
            RestorePartPlan plan = plans[i];
            if (
                ArchiveFileSafety.ClassifyPathIdentity(plan.FinalPath, plan.TempPath)
                != PathIdentity.Different
            )
            {
                throw new InvalidOperationException(
                    $"Refusing to restore chapter part '{plan.FinalPath}': the destination and its staging temp could not be proven distinct. No files were changed."
                );
            }

            PathIdentity finalAgainstMerged = ArchiveFileSafety.ClassifyPathIdentity(
                plan.FinalPath,
                mergedChapterPath
            );
            if (
                plan.ReplacesMergedArchive
                    ? finalAgainstMerged != PathIdentity.Same
                    : finalAgainstMerged != PathIdentity.Different
            )
            {
                throw new InvalidOperationException(
                    $"Refusing to restore chapter part '{plan.FinalPath}': the destination could not be proven distinct from the merged archive '{mergedChapterPath}' (or identical when an in-place replacement was expected). No files were changed."
                );
            }

            if (
                ArchiveFileSafety.ClassifyPathIdentity(plan.TempPath, mergedChapterPath)
                != PathIdentity.Different
            )
            {
                throw new InvalidOperationException(
                    $"Refusing to restore chapter part '{plan.FinalPath}': the staging temp '{plan.TempPath}' could not be proven distinct from the merged archive '{mergedChapterPath}'. No files were changed."
                );
            }

            for (int j = i + 1; j < plans.Count; j++)
            {
                RestorePartPlan other = plans[j];
                if (
                    ArchiveFileSafety.ClassifyPathIdentity(plan.FinalPath, other.FinalPath)
                    != PathIdentity.Different
                )
                {
                    throw new InvalidOperationException(
                        $"Refusing to restore chapter parts: destinations '{plan.FinalPath}' and '{other.FinalPath}' could not be proven distinct. No files were changed."
                    );
                }

                if (
                    ArchiveFileSafety.ClassifyPathIdentity(plan.TempPath, other.TempPath)
                    != PathIdentity.Different
                )
                {
                    throw new InvalidOperationException(
                        $"Refusing to restore chapter parts: staging temps '{plan.TempPath}' and '{other.TempPath}' could not be proven distinct. No files were changed."
                    );
                }

                if (
                    ArchiveFileSafety.ClassifyPathIdentity(plan.TempPath, other.FinalPath)
                        != PathIdentity.Different
                    || ArchiveFileSafety.ClassifyPathIdentity(plan.FinalPath, other.TempPath)
                        != PathIdentity.Different
                )
                {
                    throw new InvalidOperationException(
                        $"Refusing to restore chapter part '{plan.FinalPath}': a staging temp could not be proven distinct from another part's destination. No files were changed."
                    );
                }
            }
        }
    }

    private static List<RestorePartPlan> OrderRestorePartsForPublish(
        IReadOnlyList<RestorePartPlan> parts,
        bool hasArchiveReplacementCallback
    )
    {
        if (!hasArchiveReplacementCallback)
        {
            return parts.ToList();
        }

        // A base-in-place merge's base part has the merged archive's own filename. Restore every
        // other part first so the merged archive is fully read out before its path is replaced by
        // the restored base part.
        return
        [
            .. parts.Where(part => !part.ReplacesMergedArchive),
            .. parts.Where(part => part.ReplacesMergedArchive),
        ];
    }

    private async Task<List<FoundChapter>> PublishStagedRestorePartsAsync(
        RestoreStaging staging,
        MergePublishGuard? restoreGuard,
        LibraryMutationBatch? activeLibraryBatch,
        string?[] restoreLibraryRoots,
        OriginalArchiveIndex? initialOriginals,
        Func<RestoredChapterPartPublication, CancellationToken, Task>? onPartPublishedAsync,
        Func<
            RestoredChapterPartPublication,
            string,
            CancellationToken,
            Task
        >? prepareArchiveReplacementAsync,
        CancellationToken cancellationToken
    )
    {
        List<RestorePartPlan> processingOrder = OrderRestorePartsForPublish(
            staging.Parts,
            prepareArchiveReplacementAsync is not null
        );
        string[] chapterWritePaths = staging
            .Parts.SelectMany(part => new[] { part.FinalPath, part.TempPath })
            .ToArray();
        using IDisposable chapterGate = await ChapterArchiveWriteGate.AcquireUncoveredAsync(
            chapterWritePaths,
            cancellationToken
        );
        using IDisposable chapterPermit = ArchiveMutationPermit.CreateScope(chapterWritePaths);

        OriginalArchiveIndex? restoreOriginals = initialOriginals;
        try
        {
            if (restoreGuard is not null)
            {
                foreach (RestorePartPlan part in staging.Parts)
                {
                    restoreOriginals = await EnsureRestoreOriginalsFreshAsync(
                        restoreOriginals,
                        restoreGuard,
                        restoreLibraryRoots,
                        activeLibraryBatch,
                        part.FinalPath,
                        cancellationToken
                    );

                    ArchiveDecision lockedRestoreDecision = restoreOriginals.Evaluate(
                        part.FinalPath,
                        restoreGuard.OwnerChapterId,
                        restoreGuard.OperationTargetsOwnOriginal,
                        logger
                    );
                    if (lockedRestoreDecision.Action != ArchiveMutationDecision.Proceed)
                    {
                        throw new InvalidOperationException(
                            $"Refusing to restore chapter part '{part.FinalPath}': {lockedRestoreDecision.Reason}. No files were changed."
                        );
                    }
                }
            }

            VerifyRestorePathIdentities(staging.Parts, staging.MergedChapterPath);
            await VerifyRestoreSourceSnapshotUnchangedAsync(
                staging.MergedChapterPath,
                staging.MergedSnapshot,
                "publish",
                cancellationToken
            );
            await VerifyRestoreTargetPreStatesAsync(staging.Parts, "publish", cancellationToken);
            foreach (RestorePartPlan part in staging.Parts)
            {
                await VerifyStagedRestorePartAsync(part, "publish", cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();

            // Everything below (stale-temp sweep, callbacks, exclusive publishes) is a destructive
            // library write, so the held library batch must be marked first.
            activeLibraryBatch?.MarkMutationStarting();

            var restoredChapters = new List<(int Index, FoundChapter Chapter)>();
            var publishedParts = new List<(string Path, string Hash)>();
            try
            {
                foreach (RestorePartPlan part in processingOrder)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    using AtomicFileReplacement replacement =
                        AtomicFileReplacement.BeginWithTempPath(
                            part.FinalPath,
                            part.TempPath,
                            logger
                        );

                    if (part.ReplacesMergedArchive)
                    {
                        if (prepareArchiveReplacementAsync is null)
                        {
                            throw new InvalidOperationException(
                                $"Refusing to publish restored chapter part '{part.FinalPath}': no archive replacement callback is available. No files were changed."
                            );
                        }

                        // The merged archive is fully read and closed after phase A staging, so no
                        // platform refuses the backup move and no later part needs it.
                        await prepareArchiveReplacementAsync(
                            new RestoredChapterPartPublication(
                                part.OriginalPart.FileName,
                                part.FinalPath,
                                part.StagedContentHash
                            ),
                            part.TempPath,
                            cancellationToken
                        );

                        if (PathEntryExists(part.FinalPath))
                        {
                            throw new IOException(
                                $"Refusing to publish restored chapter part '{part.FinalPath}': the merged archive path still exists after the replacement backup was prepared."
                            );
                        }
                    }

                    // Exclusive publish: fails if anything appeared at the destination.
                    replacement.CommitExclusive();
                    part.Published = true;

                    if (!File.Exists(part.FinalPath) || PathEntryExists(part.TempPath))
                    {
                        throw new IOException(
                            $"Publishing restored chapter part '{part.FinalPath}' could not be verified (target exists: {File.Exists(part.FinalPath)}, staging temp remains: {PathEntryExists(part.TempPath)})."
                        );
                    }

                    restoredChapters.Add(
                        (
                            part.OriginalIndex,
                            new FoundChapter(
                                part.OriginalPart.FileName,
                                Path.GetRelativePath(
                                    staging.NormalizedOutputDirectory,
                                    part.FinalPath
                                ),
                                ChapterStorageType.Cbz,
                                part.OriginalPart.Metadata
                            )
                        )
                    );
                    publishedParts.Add((part.FinalPath, part.StagedContentHash));
                    if (onPartPublishedAsync is not null && !part.ReplacesMergedArchive)
                    {
                        // An in-place replacement part is recorded through the replacement
                        // callback (the journal's target post-hash), not as an ordinary restored
                        // part: its path is the merged archive's, which rollback handles through
                        // the backup.
                        await onPartPublishedAsync(
                            new RestoredChapterPartPublication(
                                part.OriginalPart.FileName,
                                part.FinalPath,
                                part.StagedContentHash
                            ),
                            cancellationToken
                        );
                    }
                }

                foreach ((string publishedPath, _) in publishedParts)
                {
                    if (!File.Exists(publishedPath))
                    {
                        throw new IOException(
                            $"Publishing restored chapter part '{publishedPath}' could not be verified: the target is missing."
                        );
                    }
                }

                return restoredChapters
                    .OrderBy(item => item.Index)
                    .Select(item => item.Chapter)
                    .ToList();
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
        }
        finally
        {
            if (activeLibraryBatch?.MutationStarted == true)
            {
                restoreGuard?.ProtectedOriginals?.Invalidate();
                restoreOriginals?.Invalidate();
                initialOriginals?.Invalidate();
            }
        }
    }

    private async Task<OriginalArchiveIndex> EnsureRestoreOriginalsFreshAsync(
        OriginalArchiveIndex? candidate,
        MergePublishGuard restoreGuard,
        string?[] restoreLibraryRoots,
        LibraryMutationBatch? activeLibraryBatch,
        string partPath,
        CancellationToken cancellationToken
    )
    {
        OriginalArchiveIndex? originals = candidate;
        if (
            originals is null
            || !ChapterMergeLibraryMutation.IsVersionedAndCurrentCovering(
                originals,
                restoreLibraryRoots,
                activeLibraryBatch
            )
        )
        {
            originals = restoreGuard.ReloadProtectedOriginals is null
                ? null
                : await restoreGuard.ReloadProtectedOriginals(cancellationToken);
        }

        if (
            originals is null
            || !ChapterMergeLibraryMutation.IsVersionedAndCurrentCovering(
                originals,
                restoreLibraryRoots,
                activeLibraryBatch
            )
        )
        {
            throw new InvalidOperationException(
                $"Refusing to restore chapter part '{partPath}': no complete fresh original archive index is available under the library mutation gate (the original archive index is incomplete, stale or pre-epoch). No files were changed."
            );
        }

        return originals;
    }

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
