using System.IO.Compression;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.Analysis;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.Analysis;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.ChapterMerging;
using MangaIngestWithUpscaling.Services.ChapterRecognition;
using MangaIngestWithUpscaling.Services.ImageFiltering;
using MangaIngestWithUpscaling.Services.Integrations;
using MangaIngestWithUpscaling.Services.LibraryFiltering;
using MangaIngestWithUpscaling.Services.LibraryIntegrity;
using MangaIngestWithUpscaling.Services.Upscaling;
using MangaIngestWithUpscaling.Shared.Constants;
using MangaIngestWithUpscaling.Shared.Data.Analysis;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.Analysis;
using MangaIngestWithUpscaling.Shared.Services.CbzConversion;
using MangaIngestWithUpscaling.Shared.Services.ChapterRecognition;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.Extensions.Localization;

namespace MangaIngestWithUpscaling.Services.ChapterManagement;

[RegisterScoped]
public partial class IngestProcessor(
    ApplicationDbContext dbContext,
    IChapterInIngestRecognitionService chapterRecognitionService,
    ILibraryRenamingService renamingService,
    ICbzConverter cbzConverter,
    ILogger<IngestProcessor> logger,
    ITaskQueue taskQueue,
    IMetadataHandlingService metadataHandling,
    IFileSystem fileSystem,
    IChapterChangedNotifier chapterChangedNotifier,
    IChapterPartMerger chapterPartMerger,
    IChapterMergeCoordinator chapterMergeCoordinator,
    IImageFilterService imageFilterService,
    IChapterProcessingService chapterProcessingService,
    ISplitProcessingCoordinator splitProcessingCoordinator,
    IStringLocalizer<IngestProcessor> localizer,
    UnifiedTaskScheduler taskScheduler,
    IChapterUpscaleSyncService? upscaleSyncService = null,
    IChapterPageIndexingService? pageIndexingService = null
) : IIngestProcessor
{
    public async Task ProcessAsync(Library library, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(library);

        // Every caller (PeriodicIngestWatcher, ScanIngestTask, tests) serializes per library here;
        // the lease is released on every early return, exception or cancellation. Pass the ambient
        // task id so ScanIngestTask (which already holds Ingest(library.Id)) does not self-deadlock.
        using IDisposable lease = await taskScheduler
            .AcquireDynamicLeaseAsync(
                [TaskLockRequest.Ingest(library.Id)],
                ownerTaskId: TaskExecutionContext.CurrentTaskId,
                cancellationToken: cancellationToken
            )
            .ConfigureAwait(false);
        await ProcessAsyncCore(library, cancellationToken).ConfigureAwait(false);
    }

    private async Task ProcessAsyncCore(Library library, CancellationToken cancellationToken)
    {
        if (library.Id != 0 && dbContext.Entry(library).State == EntityState.Detached)
        {
            Library? trackedLibrary = await dbContext
                .Libraries.Include(l => l.UpscalerProfile)
                .Include(l => l.FilterRules)
                .Include(l => l.RenameRules)
                .Include(l => l.FilteredImages)
                .Include(l => l.IngestPaths)
                .FirstOrDefaultAsync(l => l.Id == library.Id, cancellationToken);
            if (trackedLibrary is not null)
            {
                library = trackedLibrary;
            }
        }

        if (!dbContext.Entry(library).Reference(l => l.UpscalerProfile).IsLoaded)
        {
            await dbContext
                .Entry(library)
                .Reference(l => l.UpscalerProfile)
                .LoadAsync(cancellationToken);
        }

        if (!dbContext.Entry(library).Collection(l => l.FilterRules).IsLoaded)
        {
            await dbContext
                .Entry(library)
                .Collection(l => l.FilterRules)
                .LoadAsync(cancellationToken);
        }

        if (!dbContext.Entry(library).Collection(l => l.RenameRules).IsLoaded)
        {
            await dbContext
                .Entry(library)
                .Collection(l => l.RenameRules)
                .LoadAsync(cancellationToken);
        }

        if (!dbContext.Entry(library).Collection(l => l.FilteredImages).IsLoaded)
        {
            await dbContext
                .Entry(library)
                .Collection(l => l.FilteredImages)
                .LoadAsync(cancellationToken);
        }

        if (!dbContext.Entry(library).Collection(l => l.IngestPaths).IsLoaded)
        {
            await dbContext
                .Entry(library)
                .Collection(l => l.IngestPaths)
                .LoadAsync(cancellationToken);
        }

        List<string> ingestPaths = library
            .IngestPaths.OrderBy(p => p.SortOrder)
            .Select(p => p.Path)
            .ToList();

        if (ingestPaths.Count == 0)
        {
            logger.LogWarning(
                "Library {libraryName} has no ingest paths configured. Skipping ingest.",
                library.Name
            );
            return;
        }

        if (ingestPaths.Any(string.IsNullOrWhiteSpace))
        {
            logger.LogError(
                "Refusing to ingest library {LibraryId} ({libraryName}): a configured ingest path is blank. No files were moved or deleted.",
                library.Id,
                library.Name
            );
            return;
        }

        if (
            !ChapterMergeRootRules.TryValidateIngestRootsAgainstLibraryRoots(
                ingestPaths,
                library.NotUpscaledLibraryPath,
                library.UpscaledLibraryPath,
                out string ingestRootAliasError
            )
        )
        {
            logger.LogError(
                "Refusing to ingest library {LibraryId} ({libraryName}): {Reason}. No files were moved or deleted.",
                library.Id,
                library.Name,
                ingestRootAliasError
            );
            return;
        }

        // Preserve original series for alternative title. Keyed by the full path so that identical
        // relative paths in different ingest roots do not collide.
        var originalSeriesMap = new Dictionary<string, string>();
        var processedChapters = new List<ProcessedChapterInfo>();

        // Overlapping or duplicated ingest roots can yield two chapters that resolve to the same
        // target. Keep the first one (matching the normal "target already exists" behaviour) so the
        // merge step never receives two chapters with the same relative path, which would make it
        // merge a file with itself. Upscaled and non-upscaled variants are tracked separately so an
        // already-upscaled file in another root is still paired with its original.
        var processedChapterKeys =
            new HashSet<(string Series, string RelativePath, bool IsUpscaled)>();

        // Operation-scoped validated snapshot reuse: every library mutation session this sweep
        // acquires reuses (and settles) one snapshot per library instead of reloading the full
        // original archive index per chapter and per source-preparation step. The workspace is
        // explicitly passed down and dropped after a committed chapter-graph save so a snapshot
        // captured before the save is never served for the changed rows.
        var originalsWorkspace = new LibraryIndexWorkspace();

        foreach (string ingestPath in ingestPaths)
        {
            if (!Directory.Exists(ingestPath))
            {
                logger.LogWarning(
                    "Ingest path {ingestPath} for library {libraryName} does not exist. Skipping it.",
                    ingestPath,
                    library.Name
                );
                continue;
            }

            try
            {
                await foreach (
                    FoundChapter originalChapter in chapterRecognitionService.FindAllChaptersAt(
                        ingestPath,
                        library.FilterRules,
                        cancellationToken
                    )
                )
                {
                    string fullPath = Path.Combine(ingestPath, originalChapter.RelativePath);

                    // apply rename rules and keep track of original and renamed versions
                    FoundChapter renamedChapter = renamingService.ApplyRenameRules(
                        originalChapter,
                        library.RenameRules
                    );

                    var (isUpscaled, upscalerProfileDto) =
                        await chapterProcessingService.DetectUpscaledFileAsync(
                            fullPath,
                            originalChapter.RelativePath,
                            cancellationToken
                        );

                    (string Series, string RelativePath, bool IsUpscaled) chapterKey = (
                        renamedChapter.Metadata.Series ?? string.Empty,
                        renamedChapter.RelativePath,
                        isUpscaled
                    );
                    if (!processedChapterKeys.Add(chapterKey))
                    {
                        logger.LogWarning(
                            "Skipping {chapterPath} from ingest path {ingestPath} for library {libraryName}: another chapter already resolves to {series}/{relativePath} (upscaled: {isUpscaled}). Check for overlapping or duplicated ingest paths.",
                            fullPath,
                            ingestPath,
                            library.Name,
                            chapterKey.Series,
                            chapterKey.RelativePath,
                            chapterKey.IsUpscaled
                        );
                        continue;
                    }

                    originalSeriesMap[fullPath] = originalChapter.Metadata.Series;

                    processedChapters.Add(
                        new ProcessedChapterInfo(
                            originalChapter,
                            renamedChapter,
                            ingestPath,
                            isUpscaled,
                            upscalerProfileDto
                        )
                    );
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogError(
                    ex,
                    "Failed to scan ingest path {ingestPath} for library {libraryName}. Continuing with the remaining paths.",
                    ingestPath,
                    library.Name
                );
            }
        }

        // group chapters by new series title
        var chaptersBySeries = processedChapters
            .GroupBy(pci => pci.Renamed.Metadata.Series)
            .ToDictionary(
                g => g.Key,
                // Sort chapters so that non-upscaled chapters come before upscaled ones
                // By processing the non-upscaled chapters first, we ensure that if we also encounter a matching upscaled
                // chapter, we can associate it with the correct non-upscaled chapter.
                g => g.OrderBy(pci => pci.IsUpscaled).ToList()
            );

        List<Chapter> chaptersToUpscale = new();
        List<Chapter> allProcessedChapters = new();
        // Kavita scans a whole folder per call, so one notification per distinct (library, folder)
        // covers every chapter this sweep changed there instead of one POST per chapter.
        Dictionary<(int LibraryId, string Folder), Chapter> scanTargets = new();
        void QueueScan(Chapter scanChapter)
        {
            int libraryId = scanChapter.Manga?.LibraryId ?? library.Id;
            string normalizedRelative = scanChapter.RelativePath.Replace('\\', '/');
            string folder = Path.GetDirectoryName(normalizedRelative) ?? string.Empty;
            scanTargets.TryAdd((libraryId, folder), scanChapter);
        }
        var upscalerProfileCache = new Dictionary<UpscalerProfileJsonDto, UpscalerProfile>();
        var processedSeriesEntities = new List<Manga>(); // Track processed series for retroactive merging

        var resolvedGroups = new List<ResolvedIngestTitleGroup>();
        foreach (var (seriesTitle, processedItems) in chaptersBySeries)
        {
            ProcessedChapterInfo firstItem = processedItems.First();
            var originalSeriesTitle = originalSeriesMap[
                Path.Combine(firstItem.IngestRootPath, firstItem.Original.RelativePath)
            ];
            Manga resolvedSeries = await chapterProcessingService.GetOrCreateMangaSeriesAsync(
                library,
                seriesTitle,
                originalSeriesTitle,
                cancellationToken
            );
            if (
                resolvedSeries.Id != 0
                && dbContext.Entry(resolvedSeries).State == EntityState.Detached
            )
            {
                Manga? trackedSeries = await dbContext
                    .MangaSeries.Include(m => m.Library)
                    .Include(m => m.UpscalerProfilePreference)
                    .Include(m => m.Chapters)
                    .FirstOrDefaultAsync(m => m.Id == resolvedSeries.Id, cancellationToken);
                if (trackedSeries is not null)
                {
                    resolvedSeries = trackedSeries;
                }
            }

            resolvedGroups.Add(
                new ResolvedIngestTitleGroup(seriesTitle, processedItems, resolvedSeries)
            );
        }

        // The planner-driven merge path resolves manga entities first so title variants that map to
        // the same manga are merged together into one plan/execution per manga. The legacy path
        // keeps the historical one-work-unit-per-title-group behaviour for substitutes.
        List<IngestWorkUnit> workUnits;
        if (chapterPartMerger is IChapterPartMergerGuarded)
        {
            var aggregated = new List<(Manga Manga, List<ProcessedChapterInfo> Items)>();
            foreach (ResolvedIngestTitleGroup group in resolvedGroups)
            {
                (Manga Manga, List<ProcessedChapterInfo> Items)? existing = null;
                for (int i = 0; i < aggregated.Count; i++)
                {
                    if (SameManga(aggregated[i].Manga, group.Manga))
                    {
                        existing = aggregated[i];
                        break;
                    }
                }

                if (existing is null)
                {
                    aggregated.Add((group.Manga, group.Items.ToList()));
                }
                else
                {
                    existing.Value.Items.AddRange(group.Items);
                }
            }

            var distinctMangas = new List<Manga>();
            workUnits = new List<IngestWorkUnit>();
            foreach ((Manga unitManga, List<ProcessedChapterInfo> items) in aggregated)
            {
                workUnits.Add(
                    new IngestWorkUnit(
                        unitManga,
                        items.OrderBy(pci => pci.IsUpscaled).ToList(),
                        unitManga.PrimaryTitle ?? string.Empty
                    )
                );
                if (!distinctMangas.Any(existingManga => SameManga(existingManga, unitManga)))
                {
                    distinctMangas.Add(unitManga);
                }
            }

            processedSeriesEntities.AddRange(distinctMangas);
        }
        else
        {
            // COMPATIBILITY-ONLY (production-dead): production DI always registers
            // IChapterPartMergerGuarded (ServiceRegistration.cs); this unguarded work-unit grouping
            // is kept only for unguarded-substitute tests/compatibility and must remain behind the
            // guarded check above.
            workUnits = resolvedGroups
                .Select(group => new IngestWorkUnit(group.Manga, group.Items, group.SeriesTitle))
                .ToList();
            processedSeriesEntities.AddRange(resolvedGroups.Select(group => group.Manga));
        }

        // Non-cancellation per-work-unit failures are accumulated so the remaining work units in
        // the sweep still process and persist their chapters; the first failure is rethrown after
        // the sweep's post-processing so it is never silently swallowed as a successful sweep.
        var sweepFailures = new List<Exception>();
        for (int workUnitIndex = 0; workUnitIndex < workUnits.Count; workUnitIndex++)
        {
            IngestWorkUnit workUnit = workUnits[workUnitIndex];
            string series = workUnit.SeriesKey;
            Manga seriesEntity = workUnit.Manga;
            List<ProcessedChapterInfo> processedItems = workUnit.Items;
            ProcessedChapterInfo firstItem = processedItems.First();

            // Check if chapter merging is enabled for this library/series
            bool shouldMergeChapterParts = seriesEntity.MergeChapterParts
                ?? library.MergeChapterParts;

            List<ProcessedChapterInfo> finalProcessedItems = processedItems;
            ChapterMergeResult? mergeResult = null;
            Exception? workUnitFailure = null;
            // Track only chapters placed or merged in this work unit (including merges whose
            // upscaled state was cleared) so pre-existing tracked chapters are never re-hashed.
            HashSet<Chapter> chaptersToIndexThisUnit = new();
            OperationCanceledException? workUnitCancellation = null;
            var pendingIngestPartDeletions = new List<PendingIngestPartDeletion>();
            // Chapters whose row is still unsaved (State == Added) when an already-upscaled ingest
            // publishes them: their marker can only be synced into per-page rows after this work
            // unit's save has persisted the row.
            var pendingUpscaleSyncs = new List<(Chapter Chapter, string UpscaleTargetPath)>();
            OriginalArchiveIndex? ingestMergeOriginals = null;
            ChapterMergeIngestMergeResult? ingestPlannerMerge = null;
            List<Chapter>? ingestPreMergeChapters = null;

            if (shouldMergeChapterParts && chapterPartMerger != null)
            {
                if (chapterPartMerger is IChapterPartMergerGuarded)
                {
                    List<ProcessedChapterInfo> nonUpscaledItems = processedItems
                        .Where(pci => !pci.IsUpscaled)
                        .ToList();
                    if (nonUpscaledItems.Count > 0)
                    {
                        ingestPreMergeChapters = await dbContext
                            .Chapters.AsNoTracking()
                            .Where(c => c.MangaId == seriesEntity.Id)
                            .ToListAsync(cancellationToken);
                        List<ChapterMergeIngestCandidate> candidates = nonUpscaledItems
                            .Select(CreateIngestMergeCandidate)
                            .ToList();
                        List<string> ingestRoots = nonUpscaledItems
                            .Select(pci => pci.IngestRootPath)
                            .Where(root => !string.IsNullOrWhiteSpace(root))
                            .Distinct(
                                OperatingSystem.IsWindows()
                                    ? StringComparer.OrdinalIgnoreCase
                                    : StringComparer.Ordinal
                            )
                            .ToList();
                        ingestPlannerMerge =
                            await chapterMergeCoordinator.MergeIngestedChapterPartsAsync(
                                library,
                                seriesEntity,
                                candidates,
                                ingestRoots,
                                cancellationToken
                            );
                    }
                }
                else
                {
                    // COMPATIBILITY-ONLY (production-dead): production always gets
                    // IChapterPartMergerGuarded, which uses the planner path above and never sets
                    // ingestMergeOriginals. This legacy unguarded setup is kept only for
                    // unguarded-substitute tests/compatibility and must remain behind the guard.
                    if (await TryValidateIngestMergeRootsAsync(library, cancellationToken))
                    {
                        OriginalArchiveIndex candidate =
                            await OriginalArchiveIndex.LoadForLibraryAsync(
                                dbContext,
                                library,
                                cancellationToken
                            );
                        if (!candidate.IsComplete || candidate.IsStale)
                        {
                            logger.LogError(
                                "Refusing to merge ingested chapter parts for series {SeriesTitle}: the original archive index is incomplete ({Reason}). All input parts were preserved.",
                                seriesEntity.PrimaryTitle,
                                candidate.FailureReason ?? "index is stale"
                            );
                        }
                        else
                        {
                            string mergeSeriesDirectory = ChapterArchivePath.SeriesDirectory(
                                library.NotUpscaledLibraryPath,
                                seriesEntity.PrimaryTitle!
                            );
                            if (
                                !await EnsureLibraryDirectoryUnderGateAsync(
                                    library,
                                    mergeSeriesDirectory,
                                    "merge output directory",
                                    originalsWorkspace,
                                    cancellationToken
                                )
                            )
                            {
                                logger.LogError(
                                    "Refusing to merge ingested chapter parts for series {SeriesTitle}: the merged output directory could not be created or validated under the library mutation gate. All input parts were preserved.",
                                    seriesEntity.PrimaryTitle
                                );
                            }
                            else
                            {
                                OriginalArchiveIndex refreshedCandidate =
                                    await OriginalArchiveIndex.LoadForLibraryAsync(
                                        dbContext,
                                        library,
                                        cancellationToken
                                    );
                                if (!refreshedCandidate.IsComplete || refreshedCandidate.IsStale)
                                {
                                    logger.LogError(
                                        "Refusing to merge ingested chapter parts for series {SeriesTitle}: the original archive index reload under the library mutation gate failed ({Reason}). All input parts were preserved.",
                                        seriesEntity.PrimaryTitle,
                                        refreshedCandidate.FailureReason ?? "index is stale"
                                    );
                                }
                                else
                                {
                                    ingestMergeOriginals = refreshedCandidate;
                                }
                            }
                        }
                    }
                }
            }

            // COMPATIBILITY-ONLY (production-dead): production always gets IChapterPartMergerGuarded,
            // which plans the merge above and leaves ingestMergeOriginals null, so this legacy merge
            // block is kept only for unguarded-substitute tests/compatibility and must remain behind
            // the guarded check.
            if (
                shouldMergeChapterParts
                && chapterPartMerger != null
                && ingestMergeOriginals is not null
            )
            {
                // Get all chapter numbers including existing ones and new ones
                HashSet<string> existingChapterNumbers = seriesEntity
                    .Chapters.Select(c => ChapterNumberHelper.ExtractChapterNumber(c.FileName))
                    .Where(n => n != null)
                    .Cast<string>()
                    .ToHashSet();

                HashSet<string> newChapterNumbers = processedItems
                    .Where(p => !p.IsUpscaled)
                    .Select(p => ChapterNumberHelper.ExtractChapterNumber(p.Renamed.FileName))
                    .Where(n => n != null)
                    .Cast<string>()
                    .ToHashSet();

                HashSet<string> allChapterNumbers = existingChapterNumbers
                    .Union(newChapterNumbers)
                    .ToHashSet();

                // Get base chapter numbers that already have merged chapters to prevent conflicts
                List<int> seriesChapterIds = seriesEntity.Chapters.Select(c => c.Id).ToList();
                HashSet<string> existingMergedBaseNumbers = await dbContext
                    .MergedChapterInfos.Where(m => seriesChapterIds.Contains(m.ChapterId))
                    .Select(m => m.MergedChapterNumber)
                    .ToHashSetAsync(cancellationToken);

                // Create a mapping function to get original file paths for renamed chapters. Each
                // chapter remembers which ingest root it was found in, so paths resolve correctly
                // even when several roots are configured.
                Dictionary<string, string> originalPathLookup = processedItems
                    .Where(p => !p.IsUpscaled)
                    .GroupBy(p => p.Renamed.RelativePath)
                    .ToDictionary(
                        g => g.Key,
                        g => Path.Combine(g.First().IngestRootPath, g.First().Original.RelativePath)
                    );

                Dictionary<string, string> renamedPathToRoot = processedItems
                    .GroupBy(p => p.Renamed.RelativePath)
                    .ToDictionary(g => g.Key, g => g.First().IngestRootPath);

                Func<FoundChapter, string> getActualFilePath = renamedChapter =>
                    originalPathLookup.TryGetValue(
                        renamedChapter.RelativePath,
                        out string? originalPath
                    )
                        ? originalPath
                        : Path.Combine(
                            renamedPathToRoot.GetValueOrDefault(
                                renamedChapter.RelativePath,
                                ingestPaths[0]
                            ),
                            renamedChapter.RelativePath
                        );

                // Calculate the series directory path for merged chapter output
                string seriesDirectoryPath = ChapterArchivePath.SeriesDirectory(
                    library.NotUpscaledLibraryPath,
                    seriesEntity.PrimaryTitle!
                );

                // The series directory was created and validated under the library mutation gate
                // before this branch was entered.

                // Process chapter merging using the new simplified approach
                MergePublishGuard ingestMergePublishGuard = new(
                    library.NotUpscaledLibraryPath,
                    ingestMergeOriginals!,
                    OwnerChapterId: 0,
                    OperationTargetsOwnOriginal: false,
                    ReloadProtectedOriginals: ct =>
                        OriginalArchiveIndex.LoadForLibraryAsync(dbContext, library, ct)
                );
                List<FoundChapter> chaptersToMerge = processedItems
                    .Where(p => !p.IsUpscaled)
                    .Select(p => p.Renamed)
                    .ToList();
                mergeResult = chapterPartMerger is IChapterPartMergerGuarded guardedMerger
                    ? await guardedMerger.ProcessChapterMergingAsync(
                        chaptersToMerge,
                        firstItem.IngestRootPath,
                        seriesDirectoryPath, // Use series directory for merged chapter output
                        seriesEntity.PrimaryTitle!,
                        allChapterNumbers,
                        getActualFilePath,
                        cancellationToken,
                        ingestMergePublishGuard
                    )
                    : await chapterPartMerger.ProcessChapterMergingAsync(
                        chaptersToMerge,
                        firstItem.IngestRootPath,
                        seriesDirectoryPath, // Use series directory for merged chapter output
                        seriesEntity.PrimaryTitle!,
                        allChapterNumbers,
                        getActualFilePath,
                        cancellationToken
                    );

                // Filter out merge results that would conflict with existing merged chapters
                if (mergeResult.MergeInformation.Any())
                {
                    List<MergeInfo> validMergeInfos = mergeResult
                        .MergeInformation.Where(mergeInfo =>
                            !existingMergedBaseNumbers.Contains(mergeInfo.BaseChapterNumber)
                        )
                        .ToList();

                    List<MergeInfo> conflictingMergeInfos = mergeResult
                        .MergeInformation.Where(mergeInfo =>
                            existingMergedBaseNumbers.Contains(mergeInfo.BaseChapterNumber)
                        )
                        .ToList();

                    if (conflictingMergeInfos.Any())
                    {
                        logger.LogWarning(
                            "Skipping {ConflictCount} merge operations for series {SeriesTitle} due to existing merged chapters with the same base numbers: {BaseNumbers}",
                            conflictingMergeInfos.Count,
                            seriesEntity.PrimaryTitle,
                            string.Join(
                                ", ",
                                conflictingMergeInfos.Select(m => m.BaseChapterNumber)
                            )
                        );

                        // Clean up any files that were created for the conflicting merges, through the
                        // guarded mutation boundary (never raw File.Delete).
                        OriginalArchiveIndex conflictIndex = ingestMergeOriginals!;
                        foreach (MergeInfo conflictingMerge in conflictingMergeInfos)
                        {
                            string conflictingMergedFile = Path.Combine(
                                seriesDirectoryPath,
                                conflictingMerge.MergedChapter.FileName
                            );
                            if (!File.Exists(conflictingMergedFile))
                            {
                                continue;
                            }

                            if (conflictIndex.IsStale)
                            {
                                OriginalArchiveIndex? reloaded =
                                    await OriginalArchiveIndex.LoadForLibraryAsync(
                                        dbContext,
                                        library,
                                        cancellationToken
                                    );
                                if (!reloaded.IsComplete || reloaded.IsStale)
                                {
                                    logger.LogError(
                                        "Preserving conflicting merged file {FileName}: original archive index reload failed.",
                                        conflictingMergedFile
                                    );
                                    continue;
                                }

                                conflictIndex = reloaded;
                            }

                            string relativeConflictPath = Path.GetRelativePath(
                                library.NotUpscaledLibraryPath,
                                conflictingMergedFile
                            );
                            if (
                                !ChapterArchivePath.TryResolveForMutation(
                                    library.NotUpscaledLibraryPath,
                                    relativeConflictPath,
                                    out string validatedConflictPath,
                                    out string conflictPathError
                                )
                            )
                            {
                                logger.LogError(
                                    "Preserving conflicting merged file {FileName}: {Error}",
                                    conflictingMergedFile,
                                    conflictPathError
                                );
                                continue;
                            }

                            ArchiveDecision conflictDelete =
                                await ArchiveMutationBoundary.DeleteFileAsync(
                                    validatedConflictPath,
                                    library.NotUpscaledLibraryPath,
                                    logger,
                                    conflictIndex,
                                    ownerChapterId: 0,
                                    operationTargetsOwnOriginal: false,
                                    cancellationToken: cancellationToken,
                                    freshOriginalsLoader: ct =>
                                        OriginalArchiveIndex.LoadForLibraryAsync(
                                            dbContext,
                                            library,
                                            ct
                                        )
                                );
                            if (conflictDelete.Action == ArchiveMutationDecision.Proceed)
                            {
                                logger.LogInformation(
                                    "Deleted conflicting merged file: {FileName}",
                                    conflictingMergedFile
                                );
                            }
                            else
                            {
                                logger.LogError(
                                    "Conflicting merged file {FileName} was preserved: {Reason}",
                                    conflictingMergedFile,
                                    conflictDelete.Reason
                                );
                            }
                        }
                    }

                    // Update merge result to only include valid merges
                    mergeResult = new ChapterMergeResult(
                        mergeResult.ProcessedChapters,
                        validMergeInfos
                    );

                    // Schedule the consumed ingest input parts for deletion only after the DB save
                    // below succeeds. The merger itself no longer deletes input files.
                    foreach (MergeInfo validMerge in validMergeInfos)
                    {
                        foreach (OriginalChapterPart originalPart in validMerge.OriginalParts)
                        {
                            ProcessedChapterInfo? sourceItem = processedItems.FirstOrDefault(p =>
                                !p.IsUpscaled && p.Renamed.FileName == originalPart.FileName
                            );
                            if (sourceItem is null)
                            {
                                continue;
                            }

                            pendingIngestPartDeletions.Add(
                                new PendingIngestPartDeletion(
                                    sourceItem.IngestRootPath,
                                    sourceItem.Original.RelativePath,
                                    originalPart.FileName
                                )
                            );
                        }
                    }
                }

                // Convert merged chapters back to ProcessedChapterInfo format and add merge info
                var mergedProcessedItems = new List<ProcessedChapterInfo>();

                // Create a set of all original chapter parts that were successfully merged
                var mergedOriginalPartPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (MergeInfo mergeInfo in mergeResult.MergeInformation)
                {
                    foreach (OriginalChapterPart originalPart in mergeInfo.OriginalParts)
                    {
                        mergedOriginalPartPaths.Add(originalPart.FileName);
                    }
                }

                logger.LogInformation(
                    "Merge completed: {MergedCount} merged chapters created, {OriginalPartsCount} original parts should be excluded from processing",
                    mergeResult.MergeInformation.Count,
                    mergedOriginalPartPaths.Count
                );

                // NEW: Cancel and remove any existing upscale tasks for original parts that were merged
                // This ensures we don't waste work on chapters that are no longer relevant after merge
                if (mergedOriginalPartPaths.Count != 0 && seriesEntity.Chapters.Any())
                {
                    List<Chapter> originalsForMerge = seriesEntity
                        .Chapters.Where(c => mergedOriginalPartPaths.Contains(c.FileName))
                        .ToList();

                    if (originalsForMerge.Count != 0)
                    {
                        await CancelUpscaleTasksForOriginalPartsAsync(
                            originalsForMerge,
                            cancellationToken
                        );
                    }
                }

                // Add only chapters that were NOT merged into new files
                foreach (FoundChapter processedChapter in mergeResult.ProcessedChapters)
                {
                    // Check if this chapter is one of the merged chapters (newly created)
                    bool isMergedChapter = mergeResult.MergeInformation.Any(mi =>
                        mi.MergedChapter.RelativePath == processedChapter.RelativePath
                    );

                    if (!isMergedChapter)
                    {
                        // This is either a non-merged chapter or an original part that wasn't successfully merged
                        // Check if it's an original part that was supposed to be merged
                        bool wasSupposedToBeMerged = mergedOriginalPartPaths.Contains(
                            processedChapter.FileName
                        );

                        if (!wasSupposedToBeMerged)
                        {
                            // This is a regular chapter that wasn't involved in merging, add it for normal processing
                            ProcessedChapterInfo? originalProcessedItem =
                                processedItems.FirstOrDefault(p =>
                                    p.Renamed.RelativePath == processedChapter.RelativePath
                                );

                            if (originalProcessedItem != null)
                            {
                                mergedProcessedItems.Add(originalProcessedItem);
                            }
                        }
                        else
                        {
                            // This is an original part that was supposed to be merged but somehow is still here
                            // This should not happen if merging was successful, log a warning
                            logger.LogWarning(
                                "Chapter part {ChapterFile} was supposed to be merged but is still in processed chapters. "
                                    + "This may indicate a merge operation that partially failed.",
                                processedChapter.FileName
                            );
                        }
                    }
                    // Note: We don't add merged chapters (isMergedChapter == true) here as they are already
                    // in their final location and don't need further file processing
                }

                // Add upscaled chapters back (they weren't processed for merging)
                mergedProcessedItems.AddRange(processedItems.Where(p => p.IsUpscaled));

                // Store merge information for later database operations
                foreach (MergeInfo mergeInfo in mergeResult.MergeInformation)
                {
                    // We'll handle database operations later in the processing pipeline
                    // For now, just log the successful merge
                    logger.LogInformation(
                        "Prepared merge info for chapter {MergedFileName} from {PartCount} parts",
                        mergeInfo.MergedChapter.FileName,
                        mergeInfo.OriginalParts.Count
                    );
                }

                finalProcessedItems = mergedProcessedItems;
            }

            if (ingestPlannerMerge is not null)
            {
                HashSet<string> handledSourcePaths = new(
                    ingestPlannerMerge.HandledSourcePaths,
                    StringComparer.Ordinal
                );
                finalProcessedItems = processedItems
                    .Where(pci =>
                        pci.IsUpscaled
                        || !handledSourcePaths.Contains(ResolveIngestCandidateSourcePath(pci))
                    )
                    .ToList();

                if (ingestPreMergeChapters is not null && ingestPlannerMerge.Merges.Count > 0)
                {
                    HashSet<string> mergedPartNames = ingestPlannerMerge
                        .Merges.SelectMany(info => info.OriginalParts)
                        .Select(part => part.FileName)
                        .ToHashSet(StringComparer.Ordinal);
                    HashSet<int> mergedTargetIds = ingestPlannerMerge
                        .Merges.Select(info => info.TargetChapterId)
                        .Where(id => id is not null)
                        .Select(id => id!.Value)
                        .ToHashSet();
                    // Only cancel tasks of the consumed original part rows. The merged target row
                    // keeps its newly scheduled full-upscale task (the merge cleared its upscaled
                    // state), so including target ids here would cancel the required requeue.
                    List<Chapter> originalsForMerge = ingestPreMergeChapters
                        .Where(chapter =>
                            !mergedTargetIds.Contains(chapter.Id)
                            && mergedPartNames.Contains(chapter.FileName)
                        )
                        .ToList();
                    if (originalsForMerge.Count > 0)
                    {
                        await CancelUpscaleTasksForOriginalPartsAsync(
                            originalsForMerge,
                            cancellationToken
                        );
                    }

                    foreach (MergeInfo mergeInfo in ingestPlannerMerge.Merges)
                    {
                        logger.LogInformation(
                            "Merged {PartCount} ingested chapter parts into {MergedFileName}",
                            mergeInfo.OriginalParts.Count,
                            mergeInfo.MergedChapter.FileName
                        );
                    }
                }

                if (ingestPlannerMerge.ExecutionAttempted || ingestPlannerMerge.Merges.Count > 0)
                {
                    int mergedMangaId = seriesEntity.Id;
                    // Clearing the tracker detaches every work unit's manga/library tracked before
                    // the loop; reload and rebind all of them so later series in this sweep still
                    // persist their chapters instead of mutating detached entities.
                    dbContext.ChangeTracker.Clear();
                    upscalerProfileCache.Clear();
                    List<int> trackedMangaIds = workUnits
                        .Select(unit => unit.Manga?.Id ?? 0)
                        .Concat(processedSeriesEntities.Select(m => m.Id))
                        .Where(id => id != 0)
                        .Distinct()
                        .ToList();
                    Dictionary<int, Manga> reloadedMangas = await ReloadTrackedMangasAsync(
                        dbContext,
                        trackedMangaIds,
                        cancellationToken
                    );

                    for (int index = 0; index < workUnits.Count; index++)
                    {
                        int unitMangaId = workUnits[index].Manga?.Id ?? 0;
                        if (
                            unitMangaId != 0
                            && reloadedMangas.TryGetValue(unitMangaId, out Manga? trackedManga)
                        )
                        {
                            workUnits[index] = workUnits[index] with { Manga = trackedManga };
                        }
                        else if (unitMangaId != 0)
                        {
                            logger.LogError(
                                "Skipping further chapters for series {SeriesTitle}: the manga row {MangaId} could not be reloaded after an ingest merge in the same sweep.",
                                workUnits[index].SeriesKey,
                                unitMangaId
                            );
                            workUnits[index] = workUnits[index] with
                            {
                                Items = new List<ProcessedChapterInfo>(),
                            };
                        }
                    }

                    for (int index = 0; index < processedSeriesEntities.Count; index++)
                    {
                        if (
                            processedSeriesEntities[index].Id != 0
                            && reloadedMangas.TryGetValue(
                                processedSeriesEntities[index].Id,
                                out Manga? trackedManga
                            )
                        )
                        {
                            processedSeriesEntities[index] = trackedManga;
                        }
                    }

                    Manga? reloadedSeries = reloadedMangas.GetValueOrDefault(mergedMangaId);
                    Library? reloadedLibrary = reloadedSeries?.Library
                        ?? reloadedMangas
                            .Values.Select(m => m.Library)
                            .FirstOrDefault(libraryCandidate => libraryCandidate is not null);
                    if (reloadedLibrary is not null)
                    {
                        library = reloadedLibrary;
                    }

                    if (reloadedSeries is null)
                    {
                        logger.LogError(
                            "Refusing to place further chapters for series {SeriesTitle}: the manga row {MangaId} could not be reloaded after the ingest merge.",
                            seriesEntity.PrimaryTitle,
                            mergedMangaId
                        );
                        finalProcessedItems = new List<ProcessedChapterInfo>();
                    }
                    else
                    {
                        seriesEntity = reloadedSeries;
                        library = reloadedSeries.Library ?? library;

                        Library effectiveLibrary = reloadedSeries.Library ?? library;
                        foreach (MergeInfo mergeInfo in ingestPlannerMerge.Merges)
                        {
                            if (mergeInfo.TargetChapterId is not int targetChapterId)
                            {
                                continue;
                            }

                            Chapter? mergedChapter = reloadedSeries.Chapters.FirstOrDefault(
                                chapter => chapter.Id == targetChapterId
                            );
                            if (mergedChapter is null)
                            {
                                continue;
                            }

                            mergedChapter.Manga = reloadedSeries;
                            chaptersToIndexThisUnit.Add(mergedChapter);
                            QueueScan(mergedChapter);
                            // A merge that cleared upscaled state recorded RequiresFullUpscale in
                            // the durable journal and the coordinator's post-commit recovery handler
                            // already ran upscale task management for the merged target, including
                            // split detection when the library requires it. Don't enqueue a second
                            // detection/upscale task here.
                            if (mergeInfo.UpscaledCleared)
                            {
                                logger.LogDebug(
                                    "Skipping ingest split-detection scheduling for merged chapter {FileName} (Chapter ID: {ChapterId}): the merge post-commit handler already managed its upscale task",
                                    mergedChapter.FileName,
                                    mergedChapter.Id
                                );
                            }
                            else
                            {
                                allProcessedChapters.Add(mergedChapter);
                            }

                            if (
                                !mergeInfo.UpscaledCleared
                                && effectiveLibrary.UpscaleOnIngest
                                && reloadedSeries.ShouldUpscale != false
                                && effectiveLibrary.UpscalerProfileId is not null
                            )
                            {
                                await dbContext
                                    .Entry(mergedChapter)
                                    .Reference(c => c.UpscalerProfile)
                                    .LoadAsync(cancellationToken);
                                chaptersToUpscale.Add(mergedChapter);
                            }
                        }
                    }
                }
            }

            // Move chapters to the target path in file system as specified by the libraries NotUpscaledLibraryPath property.
            // Then create a Chapter entity for each chapter and add it to the series.
            // Most series have never had parts merged; one existence query then replaces the
            // per-chapter merged-info lookups. Evaluated after this unit's merges so rows they
            // just created are visible.
            bool seriesHasMergedChapters =
                seriesEntity.Id != 0
                && await dbContext
                    .MergedChapterInfos.AsNoTracking()
                    .AnyAsync(m => m.Chapter.MangaId == seriesEntity.Id, cancellationToken);
            foreach (ProcessedChapterInfo pci in finalProcessedItems)
            {
                var originalChapter = pci.Original;
                var renamedChapter = pci.Renamed;

                // Check if this chapter part has already been merged and skip if so
                if (
                    seriesHasMergedChapters
                    && await chapterMergeCoordinator.IsChapterPartAlreadyMergedAsync(
                        renamedChapter.FileName,
                        seriesEntity,
                        cancellationToken
                    )
                )
                {
                    logger.LogInformation(
                        "Skipping ingestion of chapter {ChapterFileName} for series {SeriesTitle} - this chapter part has already been merged into another chapter",
                        renamedChapter.FileName,
                        seriesEntity.PrimaryTitle
                    );
                    continue;
                }

                // if this is an already upscaled chapter, go a different route
                if (pci.IsUpscaled) // Check original path for _upscaled marker
                {
                    if (!originalChapter.RelativePath.EndsWith(".cbz")) // Check original path for .cbz
                    {
                        logger.LogError(
                            "Upscaled chapter {chapter} is not a cbz file. At this moment only cbz-files are supported for ingest of already existing files.",
                            originalChapter.RelativePath
                        );
                        continue;
                    }

                    // Pass both original and renamed info. A post-publish failure here must not
                    // abort the sweep before pending chapter rows placed earlier in this work unit
                    // are saved; record it, keep going through the work-unit save below (which
                    // persists the earlier rows), then surface the failure after the sweep.
                    Chapter? foundMatch;
                    try
                    {
                        foundMatch = await IngestUpscaledChapterIfMatchFound(
                            originalChapter,
                            renamedChapter,
                            seriesEntity,
                            library,
                            pci.IngestRootPath,
                            pci.UpscalerProfile,
                            upscalerProfileCache,
                            originalsWorkspace,
                            cancellationToken,
                            pendingUpscaleSyncs
                        );
                    }
                    catch (OperationCanceledException ex)
                        when (cancellationToken.IsCancellationRequested)
                    {
                        workUnitCancellation = ex;
                        break;
                    }
                    catch (Exception ex)
                    {
                        workUnitFailure ??= ex;
                        // The upscaled ingest path logs its own post-publish attribution; this
                        // outer record only states that the work unit failed and how the sweep
                        // continues, so the two messages never contradict each other.
                        logger.LogError(
                            ex,
                            "Ingest of upscaled chapter {FileName} for series {SeriesTitle} failed; recording the failure, saving pending chapter rows from this work unit and continuing the sweep before surfacing it.",
                            renamedChapter.FileName,
                            seriesEntity.PrimaryTitle
                        );
                        continue;
                    }

                    if (foundMatch != null)
                    {
                        int chapterIndex = chaptersToUpscale.FindIndex(c => c.Id == foundMatch.Id);
                        if (chapterIndex != -1)
                            chaptersToUpscale.RemoveAt(chapterIndex);
                    }

                    continue;
                }

                var relativeDbPath = ChapterArchivePath.Relative(
                    seriesEntity.PrimaryTitle!,
                    renamedChapter.FileName
                );
                var targetPath = Path.Combine(library.NotUpscaledLibraryPath, relativeDbPath);

                // A folder stays in the ingest tree after conversion, so converting before checking
                // the target would drop a fresh archive into the ingest folder on every sweep.
                if (
                    originalChapter.StorageType == ChapterStorageType.Folder
                    && File.Exists(targetPath)
                )
                {
                    logger.LogWarning(
                        "Chapter {File} exists at {Target}. Skipping.",
                        renamedChapter.FileName,
                        targetPath
                    );
                    continue;
                }

                FoundChapter convertedChapter;
                var convertedChapterPath = string.Empty;
                try
                {
                    if (originalChapter.StorageType == ChapterStorageType.Folder)
                    {
                        string folderConvertedPath = Path.Combine(
                            pci.IngestRootPath,
                            $"{originalChapter.RelativePath}.cbz"
                        );
                        FoundChapter? convertedFromFolder = null;
                        IngestSourceMutationOutcome conversionOutcome =
                            await StageAndPublishIngestSourceAsync(
                                library,
                                folderConvertedPath,
                                $"convert folder chapter '{renamedChapter.FileName}' to CBZ",
                                ownerChapterId: 0,
                                originalIsNewlyPlaced: true,
                                async stageCt =>
                                {
                                    StagedCbzRewrite? stagedConversion =
                                        cbzConverter.TryStageConvertToCbz(
                                            originalChapter,
                                            pci.IngestRootPath,
                                            stageCt
                                        );
                                    return stagedConversion is null
                                        ? null
                                        : new StagedIngestSourceWrite(
                                            stagedConversion.Changed,
                                            stagedConversion.TempPath,
                                            stagedConversion.Publish,
                                            stagedConversion.Dispose
                                        );
                                },
                                _ =>
                                {
                                    convertedFromFolder = cbzConverter.ConvertToCbz(
                                        originalChapter,
                                        pci.IngestRootPath
                                    );
                                    return Task.FromResult(true);
                                },
                                originalsWorkspace,
                                cancellationToken
                            );
                        if (conversionOutcome == IngestSourceMutationOutcome.Refused)
                        {
                            continue;
                        }

                        convertedChapter = convertedFromFolder
                            ?? (
                                originalChapter with
                                {
                                    StorageType = ChapterStorageType.Cbz,
                                    RelativePath = Path.GetRelativePath(
                                        pci.IngestRootPath,
                                        folderConvertedPath
                                    ),
                                    FileName = Path.GetFileName(folderConvertedPath),
                                }
                            );
                    }
                    else
                    {
                        convertedChapter = cbzConverter.ConvertToCbz(
                            originalChapter,
                            pci.IngestRootPath
                        );
                    }

                    convertedChapterPath = Path.Combine(
                        pci.IngestRootPath,
                        convertedChapter.RelativePath
                    );

                    // Update metadata if needed
                    var desiredMeta = renamedChapter.Metadata;

                    // Make sure we use the primary title from the database entity
                    if (desiredMeta.Series != seriesEntity.PrimaryTitle)
                    {
                        desiredMeta = desiredMeta with { Series = seriesEntity.PrimaryTitle! };
                    }

                    // Compare against what the archive actually holds, not against the derived values:
                    // a derived chapter carries metadata the archive does not, and a folder's own
                    // ComicInfo may be blank, so both must be written with the resolved values.
                    ComicInfoReadResult currentComicInfo =
                        await metadataHandling.ReadComicInfoAsync(convertedChapterPath);

                    if (
                        !currentComicInfo.HasComicInfo
                        || currentComicInfo.Metadata is not { } currentMeta
                        || !currentMeta.Equals(desiredMeta)
                    )
                    {
                        logger.LogInformation(
                            "Updating metadata for {Path}. Old: {Old}, New: {New}",
                            convertedChapterPath,
                            currentComicInfo.Metadata,
                            desiredMeta
                        );
                        IngestSourceMutationOutcome metadataOutcome =
                            await StageAndPublishIngestSourceAsync(
                                library,
                                convertedChapterPath,
                                $"write metadata for ingest chapter '{renamedChapter.FileName}'",
                                ownerChapterId: 0,
                                originalIsNewlyPlaced: true,
                                async stageCt =>
                                {
                                    StagedComicInfoWrite? stagedWrite =
                                        await metadataHandling.TryStageComicInfoWriteAsync(
                                            convertedChapterPath,
                                            desiredMeta,
                                            stageCt
                                        );
                                    return stagedWrite is null
                                        ? null
                                        : new StagedIngestSourceWrite(
                                            changed: true,
                                            stagedWrite.TempPath,
                                            stagedWrite.Publish,
                                            stagedWrite.Dispose
                                        );
                                },
                                async _ =>
                                {
                                    await metadataHandling.WriteComicInfoAsync(
                                        convertedChapterPath,
                                        desiredMeta
                                    );
                                    return true;
                                },
                                originalsWorkspace,
                                cancellationToken
                            );
                        if (metadataOutcome == IngestSourceMutationOutcome.Refused)
                        {
                            continue;
                        }
                    }

                    // Fix image extensions in CBZ files during ingest
                    try
                    {
                        bool needsExtensionFix = ArchiveNeedsImageExtensionFix(
                            convertedChapterPath
                        );
                        if (needsExtensionFix)
                        {
                            IngestSourceMutationOutcome extensionFixOutcome =
                                await StageAndPublishIngestSourceAsync(
                                    library,
                                    convertedChapterPath,
                                    $"fix image extensions for ingest chapter '{renamedChapter.FileName}'",
                                    ownerChapterId: 0,
                                    originalIsNewlyPlaced: true,
                                    stageCt =>
                                    {
                                        StagedCbzRewrite? stagedFix =
                                            cbzConverter.TryStageImageExtensionFix(
                                                convertedChapterPath,
                                                stageCt
                                            );
                                        return Task.FromResult<StagedIngestSourceWrite?>(
                                            stagedFix is null
                                                ? null
                                                : new StagedIngestSourceWrite(
                                                    stagedFix.Changed,
                                                    stagedFix.TempPath,
                                                    stagedFix.Publish,
                                                    stagedFix.Dispose
                                                )
                                        );
                                    },
                                    _ =>
                                        Task.FromResult(
                                            cbzConverter.FixImageExtensionsInCbz(
                                                convertedChapterPath
                                            )
                                        ),
                                    originalsWorkspace,
                                    cancellationToken
                                );
                            if (extensionFixOutcome == IngestSourceMutationOutcome.Changed)
                            {
                                logger.LogInformation(
                                    "Fixed image extensions in CBZ file: {Path}",
                                    convertedChapterPath
                                );
                            }
                            else if (extensionFixOutcome == IngestSourceMutationOutcome.Refused)
                            {
                                logger.LogError(
                                    "Refusing ingest chapter {FileName}: the image-extension rewrite of {Path} was refused and the source was preserved.",
                                    renamedChapter.FileName,
                                    convertedChapterPath
                                );
                                continue;
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        logger.LogWarning(
                            ex,
                            "Failed to fix image extensions in CBZ file: {Path}. Continuing with ingest.",
                            convertedChapterPath
                        );
                    }
                }
                catch (Exception ex)
                {
                    logger.LogError(
                        ex,
                        "Error converting or updating metadata for {Path}",
                        originalChapter.RelativePath
                    );
                    continue;
                }

                if (File.Exists(targetPath))
                {
                    logger.LogWarning(
                        "Chapter {File} exists at {Target}. Skipping.",
                        renamedChapter.FileName,
                        targetPath
                    );
                    continue;
                }

                // Validate the final archive: conversion and the in-place rewrites are done, so this
                // cannot read a half-written file, and a pageless archive would otherwise become a
                // permanently failing chapter. This runs before any library directory or file
                // mutation, so a refusal leaves no directory artifact behind.
                if (
                    ChapterArchiveValidator.Validate(convertedChapterPath)
                    == ChapterArchiveValidationResult.NoUsablePages
                )
                {
                    if (originalChapter.StorageType == ChapterStorageType.Cbz)
                    {
                        await RejectPagelessArchiveAsync(
                            convertedChapterPath,
                            library,
                            originalsWorkspace,
                            cancellationToken
                        );
                        continue;
                    }

                    // A folder's archive is derived from the folder, which the scanner keeps seeing,
                    // so renaming it would only re-reject on the next sweep. Keep the existing
                    // behaviour and report the problem instead.
                    logger.LogWarning(
                        "Chapter archive {File} has no usable image pages, but its source is a folder. Ingesting it unchanged; folder archives need a separate follow-up.",
                        convertedChapterPath
                    );
                }

                // Move converted file and add chapter entity
                var chapterEntity = new Chapter
                {
                    FileName = renamedChapter.FileName,
                    Manga = seriesEntity,
                    MangaId = seriesEntity.Id,
                    RelativePath = relativeDbPath,
                    IsUpscaled = false,
                };

                string? mergeInfoPayload = null;
                ExtractedMetadata? cleanMergeMetadata = null;
                if (renamedChapter.Metadata.ChapterTitle?.Contains("__MERGE_INFO__") == true)
                {
                    string[] mergeInfoParts = renamedChapter.Metadata.ChapterTitle.Split(
                        "__MERGE_INFO__"
                    );
                    if (mergeInfoParts.Length == 2)
                    {
                        mergeInfoPayload = mergeInfoParts[1];
                        cleanMergeMetadata = renamedChapter.Metadata with
                        {
                            ChapterTitle = mergeInfoParts[0],
                        };
                    }
                }

                OperationLibraryMutationSession? placementSession =
                    await AcquireLibraryMutationSessionAsync(
                        library,
                        $"place original chapter '{renamedChapter.FileName}'",
                        originalsWorkspace,
                        cancellationToken
                    );
                if (placementSession is null)
                {
                    logger.LogError(
                        "Refusing to place original chapter {FileName} at {Target}: a current complete versioned original archive index could not be loaded under the library mutation gate. The converted source was left in place.",
                        renamedChapter.FileName,
                        targetPath
                    );
                    continue;
                }

                bool placedOriginal = false;
                try
                {
                    await using (placementSession)
                    {
                        // Canonical lock order: library roots (session) -> chapter paths -> permit.
                        using IDisposable chapterGate = await ChapterArchiveWriteGate.AcquireAsync(
                            [convertedChapterPath, targetPath],
                            cancellationToken
                        );
                        using IDisposable permit = ArchiveMutationPermit.CreateScope([
                            convertedChapterPath,
                            targetPath,
                        ]);

                        if (
                            !ValidateOriginalPlacementPaths(
                                placementSession.Index,
                                convertedChapterPath,
                                targetPath
                            )
                        )
                        {
                            continue;
                        }

                        if (
                            PathEntryExists(targetPath)
                            || FileSystemEntryExists(fileSystem, targetPath)
                        )
                        {
                            logger.LogWarning(
                                "Chapter {File} exists at {Target}. Skipping.",
                                renamedChapter.FileName,
                                targetPath
                            );
                            continue;
                        }

                        if (
                            await dbContext.Chapters.AnyAsync(
                                c =>
                                    c.RelativePath == relativeDbPath
                                    && c.Manga.Id == seriesEntity.Id,
                                cancellationToken
                            )
                        )
                        {
                            logger.LogWarning(
                                "Chapter {File} already in DB. Skipping.",
                                renamedChapter.FileName
                            );
                            continue;
                        }

                        placementSession.MarkMutationStarting();
                        fileSystem.CreateDirectory(Path.GetDirectoryName(targetPath)!);
                        fileSystem.Move(convertedChapterPath, targetPath);
                        placedOriginal = true;

                        // Apply image filters if configured. This mutates the newly placed archive
                        // and therefore shares the held library mutation session/batch and
                        // validated versioned index instead of re-acquiring the library gate. The
                        // chapter row is not persisted yet, so the newly placed original is
                        // evaluated as distinct from every recorded original archive.
                        if (library.FilteredImages.Any())
                        {
                            try
                            {
                                ImageFilterResult? filterResult =
                                    await imageFilterService.ApplyFiltersToChapterAsync(
                                        targetPath,
                                        null,
                                        library.FilteredImages,
                                        new ImageFilterLibraryMutationScope
                                        {
                                            LibraryRoots = placementSession.LibraryRoots,
                                            OriginalLibraryRoots = [library.NotUpscaledLibraryPath],
                                            UpscaledLibraryRoots = [library.UpscaledLibraryPath],
                                            Originals = placementSession.Index,
                                            HeldLibraryMutationBatch = placementSession.Batch,
                                            OwnerChapterId = chapterEntity.Id,
                                            OriginalIsNewlyPlaced = true,
                                        },
                                        cancellationToken
                                    );
                                RecordFilterMatchStatistics(library, filterResult);
                                if (filterResult is { FilteredCount: > 0 })
                                {
                                    logger.LogInformation(
                                        "Filtered {Count} images from chapter {FileName} during ingest",
                                        filterResult.FilteredCount,
                                        chapterEntity.FileName
                                    );
                                }
                            }
                            catch (Exception ex)
                            {
                                logger.LogError(
                                    ex,
                                    "Failed to apply image filters to {TargetPath}",
                                    targetPath
                                );
                            }
                        }

                        // Merge-info cleanup rewrites the archive that was just placed into the
                        // library, so it has to stay inside the held library mutation session and
                        // chapter gate/permit and be validated against the same fresh index.
                        if (mergeInfoPayload is not null && cleanMergeMetadata is not null)
                        {
                            try
                            {
                                var mergeInfo = JsonSerializer.Deserialize<MergedChapterInfo>(
                                    mergeInfoPayload
                                );
                                if (mergeInfo != null)
                                {
                                    ArchiveDecision cleanupDecision =
                                        placementSession.Index.Evaluate(
                                            targetPath,
                                            chapterEntity.Id,
                                            operationTargetsOwnOriginal: false,
                                            logger
                                        );
                                    if (cleanupDecision.Action != ArchiveMutationDecision.Proceed)
                                    {
                                        logger.LogError(
                                            "Failed to save merge information for chapter {ChapterFile}: metadata cleanup target {TargetPath} was refused: {Reason}",
                                            renamedChapter.FileName,
                                            targetPath,
                                            cleanupDecision.Reason
                                        );
                                    }
                                    else
                                    {
                                        mergeInfo.ChapterId = chapterEntity.Id;
                                        mergeInfo.Chapter = chapterEntity;
                                        dbContext.MergedChapterInfos.Add(mergeInfo);

                                        // The placement already marked the session; re-marking right
                                        // before the metadata rewrite is idempotent and keeps the
                                        // mutation-version publication tied to this write.
                                        placementSession.MarkMutationStarting();
                                        await metadataHandling.WriteComicInfoAsync(
                                            targetPath,
                                            cleanMergeMetadata
                                        );
                                    }
                                }
                            }
                            catch (Exception ex)
                            {
                                logger.LogError(
                                    ex,
                                    "Failed to save merge information for chapter {ChapterFile}",
                                    renamedChapter.FileName
                                );
                            }
                        }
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
                        "Failed to place original chapter {FileName} at {Target}. The source archive was preserved and no chapter row was added.",
                        renamedChapter.FileName,
                        targetPath
                    );
                    continue;
                }

                if (!placedOriginal)
                {
                    continue;
                }

                seriesEntity.Chapters.Add(chapterEntity);
                allProcessedChapters.Add(chapterEntity);
                chaptersToIndexThisUnit.Add(chapterEntity);

                QueueScan(chapterEntity);

                if (
                    library.UpscaleOnIngest
                    && seriesEntity.ShouldUpscale != false
                    && library.UpscalerProfileId is not null
                )
                {
                    dbContext.Entry(chapterEntity).Reference(c => c.UpscalerProfile).Load();
                    chaptersToUpscale.Add(chapterEntity);
                }
            }

            // Process merged chapters - add them to the database
            if (mergeResult != null)
            {
                foreach (MergeInfo mergeInfo in mergeResult.MergeInformation)
                {
                    try
                    {
                        // Create chapter entity for the merged chapter
                        FoundChapter mergedChapter = mergeInfo.MergedChapter;
                        // The merger wrote this name to disk unchanged, so record it unchanged.
                        string correctedRelativePath = ChapterArchivePath.RelativeKeepingFileName(
                            series,
                            mergedChapter.FileName
                        );
                        string mergedTargetPath = Path.Combine(
                            library.NotUpscaledLibraryPath,
                            correctedRelativePath
                        );

                        var mergedChapterEntity = new Chapter
                        {
                            FileName = mergedChapter.FileName,
                            Manga = seriesEntity,
                            MangaId = seriesEntity.Id,
                            RelativePath = correctedRelativePath,
                            IsUpscaled = false,
                        };

                        // Verify that the merged chapter file exists at the target location
                        if (!File.Exists(mergedTargetPath))
                        {
                            throw new InvalidOperationException(
                                localizer[
                                    "Error_MergedChapterFileNotFound",
                                    mergedChapter.FileName,
                                    mergedTargetPath
                                ]
                            );
                        }

                        logger.LogDebug(
                            "Merged chapter file verified at: {MergedTargetPath}",
                            mergedTargetPath
                        );

                        seriesEntity.Chapters.Add(mergedChapterEntity);
                        allProcessedChapters.Add(mergedChapterEntity);
                        chaptersToIndexThisUnit.Add(mergedChapterEntity);

                        // Create and save merge info to database
                        var mergedChapterInfo = new MergedChapterInfo
                        {
                            ChapterId = mergedChapterEntity.Id,
                            Chapter = mergedChapterEntity,
                            OriginalParts = mergeInfo.OriginalParts,
                            MergedChapterNumber = mergeInfo.BaseChapterNumber,
                            CreatedAt = DateTime.UtcNow,
                        };

                        dbContext.MergedChapterInfos.Add(mergedChapterInfo);

                        // Notify about the new merged chapter
                        QueueScan(mergedChapterEntity);

                        // Add to upscale queue if needed
                        if (
                            library.UpscaleOnIngest
                            && seriesEntity.ShouldUpscale != false
                            && library.UpscalerProfileId is not null
                        )
                        {
                            dbContext
                                .Entry(mergedChapterEntity)
                                .Reference(c => c.UpscalerProfile)
                                .Load();
                            chaptersToUpscale.Add(mergedChapterEntity);
                        }

                        logger.LogInformation(
                            "Added merged chapter {MergedFileName} to database from {PartCount} original parts",
                            mergedChapter.FileName,
                            mergeInfo.OriginalParts.Count
                        );
                    }
                    catch (Exception ex)
                    {
                        logger.LogError(
                            ex,
                            "Failed to add merged chapter {MergedFileName} to database",
                            mergeInfo.MergedChapter.FileName
                        );
                    }
                }
            }

            // On cancellation raised by the upscaled ingest step the sweep token is already
            // cancelled, but rows/files already placed earlier in this work unit must still be
            // persisted; salvage with a non-cancelled token and report a salvage failure instead of
            // losing the original exception. Scope: only an OperationCanceledException caught around
            // the upscaled ingest call sets workUnitCancellation, so a cancellation raised during any
            // other await in this work unit still propagates before this save (rows for files moved
            // earlier in that unit then remain unsaved until library integrity recovery; extending
            // the salvage to every work-unit await is a known residual).
            CancellationToken saveToken = workUnitCancellation is null
                ? cancellationToken
                : CancellationToken.None;
            Exception? saveFailure = null;
            try
            {
                await LibraryGraphMutationVersioning.SaveGraphChangesAsync(
                    dbContext,
                    LibraryMutationValidation.ConfiguredRoots(library),
                    ct => dbContext.SaveChangesAsync(ct),
                    saveToken
                );
            }
            catch (OperationCanceledException)
                when (workUnitCancellation is null && cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception saveEx)
            {
                saveFailure = saveEx;
            }

            bool workUnitRowsSafelyPersisted = saveFailure is null;
            if (saveFailure is not null)
            {
                int detachedEntryCount;
                bool requiresIntegrityRecovery;
                bool remainingRowsSaved;
                Exception persistenceFailure;

                // Isolate the entries that actually failed instead of leaving them in the shared
                // change tracker: every later work unit's save would otherwise retry the same
                // unsavable entity, throw, and abort the sweep after that unit already moved its
                // files into the library. Remaining pending rows are saved per dependency group
                // without discarding rows that were not shown to be unsavable; any placement whose
                // row cannot be saved is handed to integrity recovery.
                try
                {
                    WorkUnitSalvageOutcome outcome = await SalvageWorkUnitSaveAsync(
                        library,
                        seriesEntity,
                        allProcessedChapters,
                        chaptersToUpscale,
                        upscalerProfileCache,
                        saveToken,
                        cancellationToken,
                        saveFailure
                    );
                    detachedEntryCount = outcome.DetachedEntryCount;
                    requiresIntegrityRecovery = outcome.RequiresIntegrityRecovery;
                    remainingRowsSaved = outcome.RemainingRowsSaved;
                    persistenceFailure = outcome.FinalFailure ?? saveFailure;
                }
                catch (OperationCanceledException)
                    when (workUnitCancellation is null && cancellationToken.IsCancellationRequested)
                {
                    // SalvageWorkUnitSaveAsync scheduled integrity recovery for any detached or
                    // still-unsaved placed chapter rows before propagating the cancellation.
                    throw;
                }

                workUnitRowsSafelyPersisted = remainingRowsSaved && !requiresIntegrityRecovery;
                bool saveFullyRecovered = workUnitRowsSafelyPersisted && detachedEntryCount == 0;

                if (workUnitCancellation is null && !saveFullyRecovered)
                {
                    workUnitFailure ??= saveFailure;
                }

                if (requiresIntegrityRecovery)
                {
                    logger.LogError(
                        persistenceFailure,
                        "Failed to persist pending chapter rows for series {SeriesTitle} after a failed or cancelled ingest step; detached {DetachedCount} unsavable entity entry(ies) and placed files may lack chapter rows. Attempting to schedule library integrity recovery.",
                        seriesEntity.PrimaryTitle,
                        detachedEntryCount
                    );
                    if (workUnitCancellation is not null)
                    {
                        await TryScheduleLibraryIntegrityRecoveryForCancellationAsync(
                            library,
                            $"Scheduling library integrity recovery for pending chapter rows of series {seriesEntity.PrimaryTitle} that could not be persisted",
                            reconciliationScope: "pending chapter rows and placed files from the failed ingest step with their database rows",
                            unresolvedState: "placed files may remain without chapter rows"
                        );
                    }
                    else
                    {
                        await TryScheduleLibraryIntegrityRecoveryBoundedAsync(
                            library,
                            $"Scheduling library integrity recovery for pending chapter rows of series {seriesEntity.PrimaryTitle} that could not be persisted",
                            boundedWaitDescription: "integrity recovery scheduling grace period",
                            reconciliationScope: "pending chapter rows and placed files from the failed ingest step with their database rows",
                            unresolvedState: "placed files may remain without chapter rows"
                        );
                    }
                }
                else if (saveFullyRecovered)
                {
                    logger.LogWarning(
                        saveFailure,
                        "Initial persistence of pending chapter rows for series {SeriesTitle} failed transiently; retrying persisted all pending rows without detaching any entity entry.",
                        seriesEntity.PrimaryTitle
                    );
                }
                else if (remainingRowsSaved)
                {
                    logger.LogError(
                        saveFailure,
                        "Failed to persist pending chapter rows for series {SeriesTitle} after a failed or cancelled ingest step; detached {DetachedCount} unsavable entity entry(ies) and persisted the remaining pending rows.",
                        seriesEntity.PrimaryTitle,
                        detachedEntryCount
                    );
                }
                else
                {
                    logger.LogError(
                        saveFailure,
                        "Failed to persist pending chapter rows for series {SeriesTitle} after a failed or cancelled ingest step; detached {DetachedCount} unsavable entity entry(ies) and no other pending rows remained to persist.",
                        seriesEntity.PrimaryTitle,
                        detachedEntryCount
                    );
                }
            }

            // The save committed new/changed chapter rows (and published their version), so a
            // snapshot captured before it is not a valid view of the library any more: drop the
            // slot instead of serving it; the next acquisition reloads fail-closed.
            originalsWorkspace.Drop(OperationOriginalsSlot);

            // The rows of this work unit are durable now (when the save persisted them), so the
            // markers of chapters ingested as already-upscaled with a freshly added row can be
            // synced into per-page rows. Best effort: a failure is logged and swallowed — the
            // archive and its marker are the source of truth and integrity recovery re-syncs.
            if (workUnitRowsSafelyPersisted)
            {
                foreach (
                    (Chapter pendingChapter, string pendingUpscaleTargetPath) in pendingUpscaleSyncs
                )
                {
                    await TrySyncIngestedUpscaleRowsAsync(
                        pendingChapter.Id,
                        pendingUpscaleTargetPath,
                        pendingChapter.FileName,
                        saveToken
                    );
                }

                if (pageIndexingService is not null)
                {
                    foreach (var entry in chaptersToIndexThisUnit.Where(c => c.Id > 0).ToList())
                    {
                        string originalPath = entry.NotUpscaledFullPath;
                        if (!string.IsNullOrWhiteSpace(originalPath) && File.Exists(originalPath))
                        {
                            await pageIndexingService.IndexChapterAsync(
                                entry.Id,
                                originalPath,
                                saveToken
                            );
                        }
                    }
                }
            }

            if (workUnitCancellation is not null)
            {
                ExceptionDispatchInfo.Capture(workUnitCancellation).Throw();
            }

            // Only after the database changes persist may the merged ingest input parts be deleted.
            if (workUnitRowsSafelyPersisted)
            {
                await DeletePendingIngestPartFilesAsync(
                    pendingIngestPartDeletions,
                    library,
                    originalsWorkspace,
                    cancellationToken
                );
            }
            else if (pendingIngestPartDeletions.Count > 0)
            {
                logger.LogWarning(
                    "Preserving {Count} merged ingest input part(s) for series {SeriesTitle} because pending chapter rows could not be persisted.",
                    pendingIngestPartDeletions.Count,
                    seriesEntity.PrimaryTitle
                );
            }

            if (workUnitFailure is not null)
            {
                sweepFailures.Add(workUnitFailure);
            }
        }

        var chapterNameComparer = new NaturalSortComparer<Chapter>(c => c.FileName);
        var chaptersDeferredForSplit = new HashSet<int>();
        if (library.StripDetectionMode != StripDetectionMode.None)
        {
            foreach (var mangaChapters in allProcessedChapters.GroupBy(c => c.MangaId))
            {
                foreach (
                    var chapter in mangaChapters
                        .OrderBy(c => c, chapterNameComparer)
                        .ThenBy(c => c.Id)
                )
                {
                    bool queued = await splitProcessingCoordinator.EnqueueDetectionIfPlausibleAsync(
                        chapter.Id,
                        dbContext,
                        cancellationToken
                    );
                    if (queued)
                    {
                        chaptersDeferredForSplit.Add(chapter.Id);
                        logger.LogInformation(
                            "Queued split detection for chapter {FileName} (Chapter ID: {ChapterId}) on ingest",
                            chapter.FileName,
                            chapter.Id
                        );
                    }
                }
            }
        }

        foreach (var mangaChapters in chaptersToUpscale.GroupBy(c => c.MangaId))
        {
            bool enqueuedForManga = false;
            foreach (
                var chapterTuple in mangaChapters
                    .OrderBy(c => c, chapterNameComparer)
                    .ThenBy(c => c.Id)
            )
            {
                if (!chaptersDeferredForSplit.Contains(chapterTuple.Id))
                {
                    if (chapterTuple.Manga.Library.UpscalerProfile is null)
                    {
                        throw new InvalidOperationException(
                            $"Cannot enqueue upscale job for chapter {chapterTuple.Id} ({chapterTuple.FileName}): library {chapterTuple.Manga.Library.Id} has no upscaler profile configured."
                        );
                    }

                    await taskScheduler.EnqueueUpscaleJobAsync(
                        chapterTuple.Id,
                        chapterTuple.Manga.Library.UpscalerProfile.Id,
                        updateIfProfileNew: false,
                        friendlyEntryName: chapterTuple.FileName,
                        origin: "Ingest",
                        cancellationToken: cancellationToken
                    );
                    enqueuedForManga = true;
                }
                else
                {
                    logger.LogInformation(
                        "Deferred upscaling for chapter {FileName} (Chapter ID: {ChapterId}) pending split detection",
                        chapterTuple.FileName,
                        chapterTuple.Id
                    );
                }
            }

            if (enqueuedForManga)
            {
                await taskScheduler.ReorderPendingUpscaleJobsForMangaAsync(
                    mangaChapters.Key,
                    cancellationToken
                );
            }
        }

        await Task.WhenAll(
            scanTargets.Values.Select(scanChapter =>
                chapterChangedNotifier.Notify(scanChapter, false)
            )
        );

        // Check for existing chapter parts that can now be merged retroactively
        foreach (Manga seriesEntity in processedSeriesEntities)
        {
            await chapterMergeCoordinator.ProcessExistingChapterPartsForMergingAsync(
                seriesEntity,
                cancellationToken
            );
        }

        logger.LogInformation(
            "Scanned {seriesCount} series in library {libraryName}. Cleaning.",
            chaptersBySeries.Count,
            library.Name
        );
        // Clean the ingest path of all empty directories recursively
        foreach (string ingestPath in ingestPaths)
        {
            await DeleteEmptyIngestSubfoldersAsync(
                library,
                ingestPath,
                originalsWorkspace,
                cancellationToken
            );
        }

        if (sweepFailures.Count > 0)
        {
            logger.LogError(
                "Ingest sweep for library {LibraryName} completed with {FailureCount} failed work unit(s); the remaining work units were processed and their pending chapter rows were saved. Surfacing the first failure.",
                library.Name,
                sweepFailures.Count
            );
            ExceptionDispatchInfo.Capture(sweepFailures[0]).Throw();
        }
    }

    internal sealed record PendingIngestPartDeletion(
        string IngestRootPath,
        string RelativePath,
        string FileName
    );

    /// <summary>
    ///     Root availability/alias policy for the ingest-merge path: refuses when the library's roots
    ///     are missing, equal or aliased, or cannot be verified, before any merge mutation runs.
    /// </summary>
    private async Task<bool> TryValidateIngestMergeRootsAsync(
        Library library,
        CancellationToken cancellationToken
    )
    {
        if (library is null)
        {
            logger.LogError(
                "Refusing to merge ingested chapter parts: the library is unavailable. All input parts were preserved."
            );
            return false;
        }

        if (library.IngestPaths.Any(path => string.IsNullOrWhiteSpace(path.Path)))
        {
            logger.LogError(
                "Refusing to merge ingested chapter parts for library {LibraryId}: a configured ingest path is blank. All input parts were preserved.",
                library.Id
            );
            return false;
        }

        if (
            !ChapterMergeRootRules.TryValidateIngestRootsAgainstLibraryRoots(
                library.IngestPaths.Select(path => path.Path),
                library.NotUpscaledLibraryPath,
                library.UpscaledLibraryPath,
                out string ingestRootAliasError
            )
        )
        {
            logger.LogError(
                "Refusing to merge ingested chapter parts for library {LibraryId}: {Reason}. All input parts were preserved.",
                library.Id,
                ingestRootAliasError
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
                    "Refusing to merge ingested chapter parts for library {LibraryId}: roots are equal, aliased or unavailable: {Reason}. All input parts were preserved.",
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
                "Refusing to merge ingested chapter parts for library {LibraryId}: not-upscaled root '{Root}' is not configured or unavailable. All input parts were preserved.",
                library.Id,
                library.NotUpscaledLibraryPath
            );
            return false;
        }

        return true;
    }

    /// <summary>
    ///     Deletes the ingest input parts consumed by a merge, after the database save succeeded. Each
    ///     delete is validated under its own ingest root against a freshly reloaded protected-original
    ///     index, so an internal symlink resolving to any recorded library original is refused and
    ///     preserved. Failures are logged and leave the part recoverable. Uses a dedicated
    ///     pending-deletion workspace slot keyed by the union of configured library roots and pending
    ///     ingest roots, so normal configured-root sweep sessions keep their own slot and settle
    ///     cleanly.
    /// </summary>
    internal async Task DeletePendingIngestPartFilesAsync(
        List<PendingIngestPartDeletion> pendingDeletions,
        Library library,
        LibraryIndexWorkspace originalsWorkspace,
        CancellationToken cancellationToken
    )
    {
        if (pendingDeletions.Count == 0)
        {
            return;
        }

        string?[] roots = LibraryMutationValidation
            .ConfiguredRoots(library)
            .Concat(pendingDeletions.Select(p => (string?)p.IngestRootPath))
            .Where(root => !string.IsNullOrWhiteSpace(root))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        LibraryRootSet rootsRootSet = LibraryRootSet.Create(roots);
        FreshOriginalArchiveIndexLoader loader = originalsWorkspace.CreateFreshLoaderAdapter(
            OperationPendingDeletionOriginalsSlot,
            rootsRootSet,
            ct => LoadOriginalIndexCoveringRootsAsync(library, roots, ct)
        );

        LibraryMutationSession? session = await LibraryMutationSession.TryAcquireAsync(
            roots,
            snapshot: null,
            freshOriginalsLoader: loader,
            logger,
            cancellationToken
        );
        if (session is null)
        {
            logger.LogError(
                "Preserving {Count} consumed ingest chapter part file(s): could not acquire a library mutation session with a complete fresh versioned original archive index covering the ingest roots.",
                pendingDeletions.Count
            );
            return;
        }

        await using (session)
        {
            foreach (PendingIngestPartDeletion pending in pendingDeletions)
            {
                if (
                    !ChapterArchivePath.TryResolveForMutation(
                        pending.IngestRootPath,
                        pending.RelativePath,
                        out string partFilePath,
                        out string error
                    )
                )
                {
                    logger.LogError(
                        "Preserving ingest chapter part file {FileName}: {Error}",
                        pending.FileName,
                        error
                    );
                    continue;
                }

                ArchiveDecision decision = await session.DeleteFileWithHeldGateAsync(
                    partFilePath,
                    pending.IngestRootPath,
                    logger,
                    ownerChapterId: 0,
                    operationTargetsOwnOriginal: false,
                    cancellationToken: cancellationToken,
                    invalidateProtectedOriginals: false
                );
                if (decision.Action == ArchiveMutationDecision.Proceed)
                {
                    logger.LogInformation(
                        "Deleted consumed ingest chapter part file: {FilePath}",
                        partFilePath
                    );
                }
                else
                {
                    logger.LogError(
                        "Ingest chapter part file {FilePath} was preserved: {Reason}",
                        partFilePath,
                        decision.Reason
                    );
                }
            }
        }

        if (session.Batch.MutationVersionPublished)
        {
            bool settled = await originalsWorkspace.SettleAsync(
                OperationPendingDeletionOriginalsSlot,
                rootsRootSet,
                applyDelta: null,
                heldBatch: null,
                cancellationToken
            );
            if (!settled)
            {
                originalsWorkspace.Drop(OperationPendingDeletionOriginalsSlot);
                logger.LogWarning(
                    "The pending ingest-part deletion workspace snapshot could not be settled after deleting consumed ingest part files; the next acquisition will reload the original archive index."
                );
            }
        }
    }

    /// <summary>
    ///     Loads a complete versioned original archive index under the held library mutation gate
    ///     that also carries current mutation versions for every supplied root (for example an ingest
    ///     root holding consumed input parts). Refuses an incomplete or stale library load.
    /// </summary>
    private async Task<OriginalArchiveIndex> LoadOriginalIndexCoveringRootsAsync(
        Library library,
        IReadOnlyCollection<string?> requiredRoots,
        CancellationToken cancellationToken
    )
    {
        OriginalArchiveIndex loaded = await OriginalArchiveIndex.LoadForLibraryAsync(
            dbContext,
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

        // Capture the current gate versions for the extra roots while the caller holds the
        // library/ingest gate lease, sharing the complete entries just loaded from the database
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

    /// <summary>
    /// Renames a pageless archive to <c>&lt;name&gt;.cbz.rejected</c> (or <c>.rejected.N</c>) so the
    /// recursive ingest scan stops matching it. Existing rejected files are never overwritten. When
    /// the archive lives inside a configured library root (an ingest root overlapping the library
    /// tree), the rename is routed through the library mutation gate/session; an archive outside the
    /// library tree is an input-file quarantine rename and does not mutate a library archive.
    /// </summary>
    private async Task RejectPagelessArchiveAsync(
        string archivePath,
        Library library,
        LibraryIndexWorkspace originalsWorkspace,
        CancellationToken cancellationToken
    )
    {
        logger.LogWarning("Rejecting chapter archive {File}: no usable image pages", archivePath);

        string rejectedPath = BuildRejectedPath(archivePath);
        try
        {
            string? owningLibraryRoot = LibraryMutationValidation
                .ConfiguredRoots(library)
                .FirstOrDefault(root =>
                    ArchiveFileSafety.IsStrictlyUnderDirectory(archivePath, root!)
                );
            if (owningLibraryRoot is null)
            {
                File.Move(archivePath, rejectedPath);
                return;
            }

            OperationLibraryMutationSession? session = await AcquireLibraryMutationSessionAsync(
                library,
                $"reject pageless archive '{archivePath}'",
                originalsWorkspace,
                cancellationToken
            );
            if (session is null)
            {
                logger.LogError(
                    "Preserving pageless archive {File}: a current complete versioned original archive index could not be loaded under the library mutation gate.",
                    archivePath
                );
                return;
            }

            await using (session)
            {
                using IDisposable chapterGate = await ChapterArchiveWriteGate.AcquireAsync(
                    [archivePath, rejectedPath],
                    cancellationToken
                );
                using IDisposable permit = ArchiveMutationPermit.CreateScope([
                    archivePath,
                    rejectedPath,
                ]);
                if (!ValidateOriginalPlacementPaths(session.Index, archivePath, rejectedPath))
                {
                    return;
                }

                if (PathEntryExists(rejectedPath))
                {
                    logger.LogError(
                        "Preserving pageless archive {File}: the rejected path {RejectedPath} exists.",
                        archivePath,
                        rejectedPath
                    );
                    return;
                }

                session.MarkMutationStarting();
                fileSystem.Move(archivePath, rejectedPath, overwrite: false);
            }
        }
        catch (Exception ex)
        {
            // Leave the archive in place if the rename fails; one file must not stop the ingest run.
            logger.LogError(
                ex,
                "Failed to rename rejected archive {File} to {RejectedPath}. It will be retried on the next ingest sweep.",
                archivePath,
                rejectedPath
            );
        }
    }

    /// <summary>
    /// Returns a rejected path that does not exist yet, so a repeated rejection never overwrites an
    /// earlier artifact. No candidate ends in <c>.cbz</c>, so none is re-scanned.
    /// </summary>
    private string BuildRejectedPath(string archivePath)
    {
        string basePath = archivePath + ".rejected";
        if (!File.Exists(basePath))
        {
            return basePath;
        }

        const int maxProbes = 50;
        for (int suffix = 2; suffix <= maxProbes; suffix++)
        {
            string candidate = $"{basePath}.{suffix}";
            if (!File.Exists(candidate))
            {
                return candidate;
            }
        }

        // Every probed name is taken; fall back to a timestamped one rather than overwrite.
        string timestamped = $"{basePath}.{DateTime.UtcNow:yyyyMMddHHmmssfff}";
        logger.LogWarning(
            "All {MaxProbes} rejected-name variants for {File} exist; using timestamped path {RejectedPath}.",
            maxProbes,
            archivePath,
            timestamped
        );
        return timestamped;
    }

    /// <summary>
    ///     Cancels a running upscale task on whichever processor owns its queue. A genuine upscale is
    ///     owned by the distributed processor in RemoteOnly (the local upscale processor only drains
    ///     rerouted tasks there), so asking only the local one left a remote upscale rewriting the
    ///     chapter this merge was manipulating.
    /// </summary>
    private async Task CancelRunningUpscaleTaskAsync(PersistedTask task)
    {
        await taskScheduler.TryCancelRunningAsync(task.Id);
    }

    /// <summary>
    ///     Cancel and remove any existing UpscaleTasks for the given original chapter parts.
    ///     Pending tasks are removed directly; processing tasks are canceled via the processor and then removed.
    ///     Completed/failed/canceled tasks are cleaned up.
    /// </summary>
    private async Task CancelUpscaleTasksForOriginalPartsAsync(
        List<Chapter> originals,
        CancellationToken cancellationToken
    )
    {
        foreach (Chapter ch in originals)
        {
            List<PersistedTask> tasks = await PersistedTaskQueries
                .ForTaskTypeAndChapter<UpscaleTask>(dbContext, ch.Id)
                .ToListAsync(cancellationToken);

            foreach (PersistedTask task in tasks)
            {
                switch (task.Status)
                {
                    case PersistedTaskStatus.Pending:
                        // Remove pending tasks
                        await CancelRunningUpscaleTaskAsync(task);
                        await taskQueue.RemoveTaskAsync(task);
                        logger.LogInformation(
                            "Removed pending upscale task for original chapter {ChapterId} due to merge",
                            ch.Id
                        );
                        break;

                    case PersistedTaskStatus.Processing:
                        // Cancel and then remove processing tasks
                        await CancelRunningUpscaleTaskAsync(task);
                        // Give processor a brief moment and refresh status
                        await Task.Delay(50, cancellationToken);
                        try
                        {
                            await dbContext.Entry(task).ReloadAsync(cancellationToken);
                        }
                        catch
                        {
                            /* ignore */
                        }

                        if (task.Status == PersistedTaskStatus.Canceled)
                        {
                            await taskQueue.RemoveTaskAsync(task);
                            logger.LogInformation(
                                "Canceled and removed processing upscale task for original chapter {ChapterId} due to merge",
                                ch.Id
                            );
                        }
                        else
                        {
                            // Still Processing after the wait: a remote worker may be actively writing
                            // this chapter. Removing the row here would leave the processor's cancel
                            // unreachable and let it keep writing; leave it to the processor, matching
                            // the merge manager's guard.
                            logger.LogWarning(
                                "Upscale task {TaskId} for original chapter {ChapterId} is still {Status} after cancellation; not removing it to avoid interrupting active processing.",
                                task.Id,
                                ch.Id,
                                task.Status
                            );
                        }
                        break;

                    default:
                        // Clean up completed/failed/canceled
                        await taskQueue.RemoveTaskAsync(task);
                        logger.LogDebug(
                            "Cleaned up {Status} upscale task for original chapter {ChapterId} due to merge",
                            task.Status,
                            ch.Id
                        );
                        break;
                }
            }
        }
    }

    /// <summary>
    /// Best-effort sync of one ingested upscaled chapter's archive marker into its durable
    /// per-page rows. The archive and its marker are the source of truth: a failed or
    /// inconclusive sync is logged and swallowed so the ingest sweep continues, and library
    /// integrity recovery re-syncs from the marker later.
    /// </summary>
    private async Task TrySyncIngestedUpscaleRowsAsync(
        int chapterId,
        string archivePath,
        string chapterFileName,
        CancellationToken cancellationToken
    )
    {
        if (upscaleSyncService is null || chapterId <= 0)
        {
            return;
        }

        try
        {
            ChapterUpscaleSyncResult syncResult = await upscaleSyncService.SyncChapterAsync(
                chapterId,
                archivePath,
                cancellationToken
            );
            if (
                syncResult.Outcome
                is not (ChapterUpscaleSyncOutcome.Synced or ChapterUpscaleSyncOutcome.LegacyMarker)
            )
            {
                logger.LogWarning(
                    "Chapter {ChapterId} ({FileName}) was ingested as upscaled at {ArchivePath} but its marker sync concluded {Outcome}: {Error}",
                    chapterId,
                    chapterFileName,
                    archivePath,
                    syncResult.Outcome,
                    syncResult.ErrorMessage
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
                "Failed to sync the marker of ingested upscaled chapter {ChapterId} ({FileName}) at {ArchivePath} into per-page rows; the archive and marker are intact and integrity recovery will re-sync.",
                chapterId,
                chapterFileName,
                archivePath
            );
        }
    }

    private async Task<Chapter?> IngestUpscaledChapterIfMatchFound(
        FoundChapter originalUpscaled,
        FoundChapter renamedUpscaled,
        Manga seriesEntity,
        Library library,
        string ingestRootPath,
        UpscalerProfileJsonDto? upscalerProfileDto,
        Dictionary<UpscalerProfileJsonDto, UpscalerProfile> upscalerProfileCache,
        LibraryIndexWorkspace originalsWorkspace,
        CancellationToken cancellationToken,
        List<(Chapter Chapter, string UpscaleTargetPath)>? pendingUpscaleSyncs = null
    )
    {
        // Path to the upscaled CBZ file in the ingest directory (using original path info)
        var cbzPath = Path.Combine(ingestRootPath, originalUpscaled.RelativePath);

        // Check if the source file actually exists before trying to process it
        if (!File.Exists(cbzPath))
        {
            logger.LogError(
                "Source upscaled chapter file not found at {path}. Original RelativePath: {origPath}, Renamed RelativePath: {renamedPath}. Skipping.",
                cbzPath,
                originalUpscaled.RelativePath,
                renamedUpscaled.RelativePath
            );
            return null;
        }

        // find the non-upscaled chapter that matches the found upscaled chapter
        // Match using renamed information as that's what the user expects to align with library state
        var nonUpscaledChapter = seriesEntity.Chapters.FirstOrDefault(c =>
            c.FileName == renamedUpscaled.FileName
            || c.FileName == PathEscaper.EscapeFileName(renamedUpscaled.FileName)
        );

        // Corrected: Use a foreach loop to await the asynchronous predicate
        if (
            nonUpscaledChapter == null
            && !string.IsNullOrEmpty(renamedUpscaled.Metadata.ChapterTitle)
        )
        {
            foreach (Chapter chapter in seriesEntity.Chapters)
            {
                try
                {
                    // Path to the existing non-upscaled chapter file in the library
                    string existingNonUpscaledFilePath = Path.Combine(
                        library.NotUpscaledLibraryPath,
                        chapter.RelativePath
                    );
                    if (!File.Exists(existingNonUpscaledFilePath))
                    {
                        continue;
                    }

                    ExtractedMetadata existingMetadata =
                        await metadataHandling.GetSeriesAndTitleFromComicInfoAsync(
                            existingNonUpscaledFilePath
                        );
                    if (existingMetadata.ChapterTitle == renamedUpscaled.Metadata.ChapterTitle)
                    {
                        nonUpscaledChapter = chapter;
                        break;
                    }
                }
                catch (Exception ex)
                {
                    logger.LogError(
                        ex,
                        "Error reading metadata for existing chapter {chapterPath} ({chapterId}) during upscaled matching.",
                        Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath),
                        chapter.Id
                    );
                    continue;
                }
            }
        }

        if (nonUpscaledChapter == null)
        {
            logger.LogWarning(
                "Upscaled chapter {FoundFileName} (Original: {OriginalIngestPath}) does not have a matching non-upscaled chapter in series {MangaTitle} ({MangaId}). Skipping.",
                renamedUpscaled.FileName,
                originalUpscaled.RelativePath,
                seriesEntity.PrimaryTitle,
                seriesEntity.Id
            );
            return null;
        }

        UpscalerProfile? profileToUse = null;
        if (upscalerProfileDto != null)
        {
            if (
                upscalerProfileCache.TryGetValue(
                    upscalerProfileDto,
                    out UpscalerProfile? cachedProfile
                )
            )
            {
                profileToUse = cachedProfile;
            }
            else
            {
                var scaleFactor = (ScaleFactor)upscalerProfileDto.ScalingFactor;
                profileToUse = await dbContext.UpscalerProfiles.FirstOrDefaultAsync(
                    p =>
                        p.Name.ToLower() == upscalerProfileDto.Name.ToLower()
                        && p.UpscalerMethod == upscalerProfileDto.UpscalerMethod
                        && p.ScalingFactor == scaleFactor
                        && p.CompressionFormat == upscalerProfileDto.CompressionFormat
                        && p.Quality == upscalerProfileDto.Quality,
                    cancellationToken
                );

                if (profileToUse == null)
                {
                    profileToUse = new UpscalerProfile
                    {
                        Name = upscalerProfileDto.Name,
                        UpscalerMethod = upscalerProfileDto.UpscalerMethod,
                        ScalingFactor = scaleFactor,
                        CompressionFormat = upscalerProfileDto.CompressionFormat,
                        Quality = upscalerProfileDto.Quality,
                    };
                    dbContext.UpscalerProfiles.Add(profileToUse);
                }

                upscalerProfileCache[upscalerProfileDto] = profileToUse;
            }
        }

        try
        {
            var metadataInFile = originalUpscaled.Metadata;
            ExtractedMetadata finalDesiredMetadata = renamedUpscaled.Metadata with
            {
                Series = seriesEntity.PrimaryTitle,
            };

            if (!metadataInFile.Equals(finalDesiredMetadata))
            {
                logger.LogInformation(
                    "Metadata for upscaled chapter {ChapterPath} changed. Writing new metadata. Old: {OldMetadata}, New: {NewMetadata}",
                    cbzPath,
                    metadataInFile,
                    finalDesiredMetadata
                );
                IngestSourceMutationOutcome metadataOutcome =
                    await StageAndPublishIngestSourceAsync(
                        library,
                        cbzPath,
                        $"write metadata for upscaled ingest chapter '{renamedUpscaled.FileName}'",
                        ownerChapterId: nonUpscaledChapter.Id,
                        originalIsNewlyPlaced: true,
                        async stageCt =>
                        {
                            StagedComicInfoWrite? stagedWrite =
                                await metadataHandling.TryStageComicInfoWriteAsync(
                                    cbzPath,
                                    finalDesiredMetadata,
                                    stageCt
                                );
                            return stagedWrite is null
                                ? null
                                : new StagedIngestSourceWrite(
                                    changed: true,
                                    stagedWrite.TempPath,
                                    stagedWrite.Publish,
                                    stagedWrite.Dispose
                                );
                        },
                        async _ =>
                        {
                            await metadataHandling.WriteComicInfoAsync(
                                cbzPath,
                                finalDesiredMetadata
                            );
                            return true;
                        },
                        originalsWorkspace,
                        cancellationToken
                    );
                if (metadataOutcome == IngestSourceMutationOutcome.Refused)
                {
                    return null;
                }
            }

            // Fix image extensions in upscaled CBZ files during ingest
            try
            {
                bool needsExtensionFix = ArchiveNeedsImageExtensionFix(cbzPath);
                if (needsExtensionFix)
                {
                    IngestSourceMutationOutcome extensionFixOutcome =
                        await StageAndPublishIngestSourceAsync(
                            library,
                            cbzPath,
                            $"fix image extensions for upscaled ingest chapter '{renamedUpscaled.FileName}'",
                            ownerChapterId: nonUpscaledChapter.Id,
                            originalIsNewlyPlaced: true,
                            stageCt =>
                            {
                                StagedCbzRewrite? stagedFix =
                                    cbzConverter.TryStageImageExtensionFix(cbzPath, stageCt);
                                return Task.FromResult<StagedIngestSourceWrite?>(
                                    stagedFix is null
                                        ? null
                                        : new StagedIngestSourceWrite(
                                            stagedFix.Changed,
                                            stagedFix.TempPath,
                                            stagedFix.Publish,
                                            stagedFix.Dispose
                                        )
                                );
                            },
                            _ => Task.FromResult(cbzConverter.FixImageExtensionsInCbz(cbzPath)),
                            originalsWorkspace,
                            cancellationToken
                        );
                    if (extensionFixOutcome == IngestSourceMutationOutcome.Changed)
                    {
                        logger.LogInformation(
                            "Fixed image extensions in upscaled CBZ file: {Path}",
                            cbzPath
                        );
                    }
                    else if (extensionFixOutcome == IngestSourceMutationOutcome.Refused)
                    {
                        return null;
                    }
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(
                    ex,
                    "Failed to fix image extensions in upscaled CBZ file: {Path}. Continuing with ingest.",
                    cbzPath
                );
            }

            // Apply image filters to the upscaled chapter if configured
            if (library.FilteredImages.Any())
            {
                try
                {
                    string? owningLibraryRoot = LibraryMutationValidation
                        .ConfiguredRoots(library)
                        .FirstOrDefault(root =>
                            ArchiveFileSafety.IsStrictlyUnderDirectory(cbzPath, root!)
                        );
                    ImageFilterResult? filterResult;
                    if (owningLibraryRoot is null)
                    {
                        // The ingest source is under an ingest root outside every configured
                        // library root, so filtering it is ingest-scratch work rather than a
                        // library archive mutation; publication into the library is gated later by
                        // the staging session and publish boundary. The explicit scratch scope makes
                        // the service prove the path lies strictly outside every configured root
                        // and fail closed (no gate/index/version bump) if that proof does not hold.
                        filterResult = await imageFilterService.ApplyFiltersToChapterAsync(
                            cbzPath,
                            null,
                            library.FilteredImages,
                            new ImageFilterLibraryMutationScope
                            {
                                Mode = ImageFilterMutationScopeMode.ScratchOutsideLibraryRoots,
                                LibraryRoots = LibraryMutationValidation.ConfiguredRoots(library),
                            },
                            cancellationToken
                        );
                    }
                    else
                    {
                        OperationLibraryMutationSession? filterSession =
                            await AcquireLibraryMutationSessionAsync(
                                library,
                                $"filter ingest upscaled chapter '{renamedUpscaled.FileName}'",
                                originalsWorkspace,
                                cancellationToken
                            );
                        if (filterSession is null)
                        {
                            logger.LogError(
                                "Refusing to publish ingest upscaled chapter {FileName}: the ingest source '{CbzPath}' is inside library root '{Root}' and no current complete versioned original archive index could be loaded under the library mutation gate. The ingest file was left in place and no chapter state was changed.",
                                renamedUpscaled.FileName,
                                cbzPath,
                                owningLibraryRoot
                            );
                            return null;
                        }

                        await using (filterSession)
                        {
                            filterResult = await imageFilterService.ApplyFiltersToChapterAsync(
                                cbzPath,
                                null,
                                library.FilteredImages,
                                new ImageFilterLibraryMutationScope
                                {
                                    LibraryRoots = filterSession.LibraryRoots,
                                    OriginalLibraryRoots = [owningLibraryRoot],
                                    UpscaledLibraryRoots = [library.UpscaledLibraryPath],
                                    Originals = filterSession.Index,
                                    HeldLibraryMutationBatch = filterSession.Batch,
                                    OwnerChapterId = nonUpscaledChapter.Id,
                                    OriginalIsNewlyPlaced = true,
                                },
                                cancellationToken
                            );
                        }
                    }

                    RecordFilterMatchStatistics(library, filterResult);
                    if (filterResult is { FilteredCount: > 0 })
                    {
                        logger.LogInformation(
                            "Filtered {Count} images from upscaled chapter {FileName} during ingest",
                            filterResult.FilteredCount,
                            originalUpscaled.FileName
                        );
                    }
                }
                catch (Exception ex)
                {
                    logger.LogError(
                        ex,
                        "Failed to apply image filters to upscaled chapter {CbzPath}",
                        cbzPath
                    );
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Error reading or updating metadata for upscaled chapter {chapterPath}. Original ingest path: {origIngestPath}. Skipping move.",
                cbzPath,
                originalUpscaled.RelativePath
            );
            return null; // If metadata handling fails, don't proceed to move
        }

        if (library.UpscaledLibraryPath == null)
        {
            logger.LogWarning(
                "Found matching upscaled chapter {RenamedFileName} (Original: {OriginalIngestPath}), but no path is set for the upscale-folder in library {LibraryName}. Metadata updated, but file not moved.",
                renamedUpscaled.FileName,
                originalUpscaled.RelativePath,
                library.Name
            );
            return null;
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
                "Refusing to move ingest upscaled chapter {FileName} into library {LibraryName}: {Reason}. The ingest file was left in place and no chapter state was changed.",
                renamedUpscaled.FileName,
                library.Name,
                rootDecision.Reason
            );
            return null;
        }

        if (string.IsNullOrWhiteSpace(seriesEntity.PrimaryTitle))
        {
            logger.LogError(
                "Refusing to publish ingest upscaled chapter {FileName}: the series has no title to resolve its target path. The ingest file was left in place and no chapter state was changed.",
                renamedUpscaled.FileName
            );
            return null;
        }

        string relativeUpscaledPath = ChapterArchivePath.Relative(
            seriesEntity.PrimaryTitle,
            nonUpscaledChapter.FileName
        );
        if (
            !ChapterArchivePath.TryResolveForMutation(
                library.UpscaledLibraryPath!,
                relativeUpscaledPath,
                out string upscaleTargetPath,
                out string upscalePathError
            )
        )
        {
            logger.LogError(
                "Refusing to publish ingest upscaled chapter {FileName} to '{RelativePath}': {Error}. The ingest file was left in place and no chapter state was changed.",
                renamedUpscaled.FileName,
                relativeUpscaledPath,
                upscalePathError
            );
            return null;
        }

        string upscaleTargetFolder = Path.GetDirectoryName(upscaleTargetPath)!;
        if (
            !ChapterArchivePath.TryResolveForMutation(
                library.UpscaledLibraryPath!,
                Path.GetRelativePath(library.UpscaledLibraryPath!, upscaleTargetFolder),
                out string validatedTargetFolder,
                out string targetFolderError
            )
        )
        {
            logger.LogError(
                "Refusing to publish ingest upscaled chapter {FileName}: the target directory '{TargetFolder}' is invalid ({Error}). The ingest file was left in place and no chapter state was changed.",
                renamedUpscaled.FileName,
                upscaleTargetFolder,
                targetFolderError
            );
            return null;
        }

        string candidateStagedPath = TempSiblingPath.For(upscaleTargetPath, "ingestupscale");
        if (
            !ChapterArchivePath.TryResolveForMutation(
                library.UpscaledLibraryPath!,
                Path.GetRelativePath(library.UpscaledLibraryPath!, candidateStagedPath),
                out string validatedStagedPath,
                out string stagedPathError
            )
        )
        {
            logger.LogError(
                "Refusing to publish ingest upscaled chapter {FileName}: the staging path '{StagedPath}' is invalid ({Error}). The ingest file was left in place and no chapter state was changed.",
                renamedUpscaled.FileName,
                candidateStagedPath,
                stagedPathError
            );
            return null;
        }

        string stagedPath = validatedStagedPath;
        // True only once the upscaled archive has been verified as published at its destination.
        // From that point on a failure must never be reported as "no chapter state was changed":
        // the archive is already in the library and needs integrity recovery to reconcile the row.
        bool upscaledArchivePublished = false;
        // The post-publish step currently running. Tracked so a cancellation/failure during
        // workspace settlement or duplicate-source cleanup is not misreported as a database
        // mark-up failure, and so no staged-source restore is attempted after publish consumed it.
        string publishedPhaseGerund = "publishing";
        string publishedPhaseAction = "publish";
        try
        {
            // Stage the ingest source as a sibling of the destination (so the publish is a
            // same-directory rename) under a library mutation session holding a fresh complete
            // versioned index. The session is released before calling the public publish boundary,
            // which acquires its own library gate; holding a batch across it would deadlock.
            OriginalArchiveIndex? stagingIndex = null;
            bool stagedEntryPresent;
            OperationLibraryMutationSession? stagingSession =
                await AcquireLibraryMutationSessionAsync(
                    library,
                    $"stage ingest upscaled chapter '{renamedUpscaled.FileName}'",
                    originalsWorkspace,
                    cancellationToken
                );
            if (stagingSession is null)
            {
                logger.LogError(
                    "Refusing to publish ingest upscaled chapter {FileName} to {TargetPath}: a current complete versioned original archive index could not be loaded under the library mutation gate. The ingest file was left in place and no chapter state was changed.",
                    renamedUpscaled.FileName,
                    upscaleTargetPath
                );
                return null;
            }

            await using (stagingSession)
            {
                if (
                    !ValidateOriginalPlacementPaths(
                        stagingSession.Index,
                        cbzPath,
                        upscaleTargetPath
                    )
                )
                {
                    logger.LogError(
                        "Refusing to publish ingest upscaled chapter {FileName} to {TargetPath}: the target or ingest source is protected by the original archive index. The ingest file was left in place and no chapter state was changed.",
                        renamedUpscaled.FileName,
                        upscaleTargetPath
                    );
                    return null;
                }

                if (!ValidateOriginalPlacementPaths(stagingSession.Index, cbzPath, stagedPath))
                {
                    logger.LogError(
                        "Refusing to publish ingest upscaled chapter {FileName}: the staging path '{StagedPath}' is protected by the original archive index. The ingest file was left in place and no chapter state was changed.",
                        renamedUpscaled.FileName,
                        stagedPath
                    );
                    return null;
                }

                // Never overwrite an existing target directory entry (a file, directory, or symlink
                // alias, including a broken link) and preserve the ingest source untouched. The
                // check is repeated under the held library gate before any directory or file write.
                if (
                    PathEntryExists(upscaleTargetPath)
                    || FileSystemEntryExists(fileSystem, upscaleTargetPath)
                )
                {
                    logger.LogWarning(
                        "Upscaled chapter {FoundFileName} already exists in the target path {TargetPath}. Skipping.",
                        originalUpscaled.FileName,
                        upscaleTargetPath
                    );
                    return null;
                }

                if (PathEntryExists(stagedPath) || FileSystemEntryExists(fileSystem, stagedPath))
                {
                    logger.LogError(
                        "Refusing to publish ingest upscaled chapter {FileName}: the staging path '{StagedPath}' already exists. The ingest file was left in place and no chapter state was changed.",
                        renamedUpscaled.FileName,
                        stagedPath
                    );
                    return null;
                }

                stagingSession.MarkMutationStarting();
                if (!Directory.Exists(validatedTargetFolder))
                {
                    fileSystem.CreateDirectory(validatedTargetFolder);
                }

                fileSystem.Move(cbzPath, stagedPath);
                stagedEntryPresent =
                    PathEntryExists(stagedPath) || FileSystemEntryExists(fileSystem, stagedPath);
                stagingIndex = stagingSession.Index;
            }

            if (!stagedEntryPresent)
            {
                logger.LogError(
                    "Refusing to publish ingest upscaled chapter {FileName}: the staging path '{StagedPath}' was not created by moving the ingest source. No chapter state was changed.",
                    renamedUpscaled.FileName,
                    stagedPath
                );
                await TryRestoreIngestStagedSourceAsync(
                    library,
                    stagedPath,
                    cbzPath,
                    null,
                    originalsWorkspace,
                    CancellationToken.None
                );
                return null;
            }

            // The normal move consumes the source, so a source that exists now must be a duplicate
            // left by a non-consuming file system. Capture its exact state so the success path can
            // only delete that proven duplicate, never a source re-delivered while publish waited.
            SourceDuplicateSnapshot? sourceDuplicateSnapshot = CaptureSourceDuplicateSnapshot(
                cbzPath,
                stagedPath
            );

            LibraryRootSet stagingLibraryRoots = LibraryRootSet.Create(
                LibraryMutationValidation.ConfiguredRoots(library)
            );
            FreshOriginalArchiveIndexLoader publishOriginalsLoader =
                originalsWorkspace.CreateFreshLoaderAdapter(
                    OperationOriginalsSlot,
                    stagingLibraryRoots,
                    ct => OriginalArchiveIndex.LoadForLibraryAsync(dbContext, library, ct)
                );
            ArchivePublishRequest publishRequest = new(
                stagedPath,
                upscaleTargetPath,
                library.UpscaledLibraryPath!,
                stagingIndex!,
                nonUpscaledChapter.Id,
                (existingTarget, _) =>
                    Task.FromResult(
                        ArchivePublishTargetDecision.PreserveAndStage(
                            $"an existing target '{existingTarget}' was found while publishing ingest upscaled chapter '{originalUpscaled.FileName}'; preserving the existing target and staging the new output durably"
                        )
                    ),
                FreshOriginalsLoader: publishOriginalsLoader
            );

            UpscaledFileReconciliationResult publishResult =
                await ArchiveMutationBoundary.PublishStagedArchiveAsync(
                    publishRequest,
                    fileSystem,
                    logger,
                    cancellationToken
                );

            bool targetPresent =
                PathEntryExists(upscaleTargetPath)
                || FileSystemEntryExists(fileSystem, upscaleTargetPath);
            bool stagedRemaining =
                PathEntryExists(stagedPath) || FileSystemEntryExists(fileSystem, stagedPath);
            bool targetReadable = targetPresent && IsReadableArchiveEntry(upscaleTargetPath);

            if (
                publishResult.Status == UpscaledReconciliationStatus.Success
                && targetPresent
                && !stagedRemaining
                && targetReadable
            )
            {
                // The publish boundary already returned Success with the destination verified and
                // the staging path consumed. Mark the published state before any await so a
                // cancellation or failure during settlement/cleanup/marking never enters the
                // pre-publish branch (no staged-source restore, truthful published-archive error,
                // integrity recovery scheduled).
                upscaledArchivePublished = true;

                // The publish boundary published +1 for the upscaled root. Settle the workspace
                // snapshot against that exact publication so the following duplicate-cleanup
                // session reuses it instead of reloading the library index. A failed settle drops
                // the slot (next acquisition reloads fresh fail-closed).
                publishedPhaseGerund = "settling the workspace snapshot after publishing";
                publishedPhaseAction = "settle the workspace snapshot after publishing";
                bool settled = await originalsWorkspace.SettleAsync(
                    OperationOriginalsSlot,
                    LibraryRootSet.Create([library.UpscaledLibraryPath]),
                    null,
                    heldBatch: null,
                    cancellationToken
                );
                if (!settled)
                {
                    originalsWorkspace.Drop(OperationOriginalsSlot);
                    logger.LogWarning(
                        "Could not settle the ingest workspace snapshot after publishing upscaled chapter {FileName} to {TargetPath}; the next acquisition will reload the original archive index.",
                        renamedUpscaled.FileName,
                        upscaleTargetPath
                    );
                }

                // The verified destination now holds the upscaled archive. Only a duplicate source
                // that the staging move itself left behind, and that is still exactly that file,
                // may be removed; a re-delivered source is preserved untouched.
                publishedPhaseGerund =
                    "removing the verified duplicate ingest source after publishing";
                publishedPhaseAction =
                    "remove the verified duplicate ingest source after publishing";
                await RemoveVerifiedDuplicateIngestSourceAsync(
                    library,
                    cbzPath,
                    upscaleTargetPath,
                    stagedPath,
                    sourceDuplicateSnapshot,
                    renamedUpscaled.FileName,
                    ingestRootPath,
                    originalsWorkspace,
                    cancellationToken
                );

                publishedPhaseGerund = "marking";
                publishedPhaseAction = "mark";

                // The row may have been added earlier in this same sweep (still only reachable via
                // the manga's chapter collection until change detection runs) and not persisted
                // yet; its insert carries the upscale mark, so no guarded update applies.
                dbContext.ChangeTracker.DetectChanges();
                if (dbContext.Entry(nonUpscaledChapter).State == EntityState.Added)
                {
                    nonUpscaledChapter.IsUpscaled = true;
                    if (profileToUse != null)
                    {
                        nonUpscaledChapter.UpscalerProfileId = profileToUse.Id;
                        nonUpscaledChapter.UpscalerProfile = profileToUse;
                    }

                    // The row is still unsaved; the work-unit save persists it. Queue the marker
                    // sync for after that save so it can only run against a real chapter id.
                    pendingUpscaleSyncs?.Add((nonUpscaledChapter, upscaleTargetPath));

                    logger.LogInformation(
                        "Published ingest upscaled chapter {FileName} to {TargetPath} through the archive mutation boundary.",
                        renamedUpscaled.FileName,
                        upscaleTargetPath
                    );
                    return nonUpscaledChapter;
                }

                ChapterMarkUpscaledOutcome markOutcome;
                await using (
                    LibraryMutationBatch markBatch =
                        await LibraryArchiveMutationGate.AcquireBatchAsync(
                            LibraryGraphMutationVersioning.ConfiguredRoots(library),
                            cancellationToken
                        )
                )
                {
                    // The verified upscaled archive has already been published under a library root,
                    // so the mutation version must advance while this gate is held even when the
                    // guarded row update classifies a concurrent delete/rename conflict. Only
                    // IsUpscaled/UpscalerProfileId are updated here.
                    markBatch.MarkNonOriginalMutationStarting();

                    if (
                        profileToUse is not null
                        && dbContext.Entry(profileToUse).State == EntityState.Added
                    )
                    {
                        // SaveChangesAsync flushes every pending tracked entity on dbContext, not
                        // just profileToUse, so escalate the batch to OriginalArchivePaths.
                        markBatch.MarkMutationStarting();
                        // A profile created from ingest metadata only has a temporary key until it
                        // is inserted; persist it so the guarded update writes its real foreign key.
                        await dbContext.SaveChangesAsync(cancellationToken);
                    }

                    markOutcome = await ChapterRowWriteGuard.TryMarkUpscaledAsync(
                        dbContext,
                        nonUpscaledChapter,
                        profileToUse?.Id,
                        cancellationToken
                    );
                }

                // The guarded row write (or the archive publication that preceded a conflict)
                // advanced the library mutation version, so an earlier workspace snapshot is stale.
                originalsWorkspace.Drop(OperationOriginalsSlot);

                if (markOutcome == ChapterMarkUpscaledOutcome.Updated)
                {
                    if (profileToUse != null)
                    {
                        nonUpscaledChapter.UpscalerProfile = profileToUse;
                    }

                    // The guarded row update committed immediately, so the marker can be synced
                    // into per-page rows now (best effort; integrity recovery re-syncs on drift).
                    await TrySyncIngestedUpscaleRowsAsync(
                        nonUpscaledChapter.Id,
                        upscaleTargetPath,
                        renamedUpscaled.FileName,
                        cancellationToken
                    );

                    logger.LogInformation(
                        "Published ingest upscaled chapter {FileName} to {TargetPath} through the archive mutation boundary and marked chapter {ChapterId} upscaled.",
                        renamedUpscaled.FileName,
                        upscaleTargetPath,
                        nonUpscaledChapter.Id
                    );
                    return nonUpscaledChapter;
                }

                string markOutcomeDescription =
                    markOutcome == ChapterMarkUpscaledOutcome.Deleted ? "deleted" : "changed";
                logger.LogWarning(
                    "Refusing to mark ingest upscaled chapter {FileName} (chapter {ChapterId}) upscaled after publishing {TargetPath}: the chapter row was {Outcome} concurrently. The published upscaled archive and the original archive were preserved.",
                    renamedUpscaled.FileName,
                    nonUpscaledChapter.Id,
                    upscaleTargetPath,
                    markOutcomeDescription
                );
                await TryScheduleLibraryIntegrityRecoveryBoundedAsync(
                    library,
                    $"Scheduling library integrity recovery after a concurrently {markOutcomeDescription} chapter row for published ingest upscaled chapter {renamedUpscaled.FileName}",
                    boundedWaitDescription: "integrity recovery scheduling grace period"
                );
                return null;
            }

            logger.LogWarning(
                "Refusing to publish ingest upscaled chapter {FileName} to {TargetPath} ({Status}): {Reason}. The target and ingest source are preserved and no chapter state was changed.",
                renamedUpscaled.FileName,
                upscaleTargetPath,
                publishResult.Status,
                publishResult.Reason
            );

            if (
                publishResult.Status == UpscaledReconciliationStatus.Success
                && (!targetPresent || stagedRemaining || !targetReadable)
            )
            {
                logger.LogError(
                    "Publishing ingest upscaled chapter {FileName} could not be verified (target exists: {TargetExists}, readable: {TargetReadable}, staging remains: {StagedRemaining}). No chapter state was changed.",
                    renamedUpscaled.FileName,
                    targetPresent,
                    targetReadable,
                    stagedRemaining
                );
            }

            await RestoreIngestSourceAfterRefusalAsync(
                library,
                publishResult,
                stagedPath,
                cbzPath,
                upscaleTargetPath,
                originalsWorkspace,
                CancellationToken.None
            );
            return null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (upscaledArchivePublished)
            {
                // The publish consumed the staging path, so never attempt a staged-source restore;
                // drop any workspace snapshot that the interrupted step left unsettled.
                originalsWorkspace.Drop(OperationOriginalsSlot);
                logger.LogError(
                    "Cancellation interrupted {Phase} ingest upscaled chapter {FileName} (chapter {ChapterId}) after its upscaled archive was published to {TargetPath}. The published upscaled archive and the original archive are preserved; the chapter row remains unmarked.",
                    publishedPhaseGerund,
                    renamedUpscaled.FileName,
                    nonUpscaledChapter.Id,
                    upscaleTargetPath
                );
                await TryScheduleLibraryIntegrityRecoveryForCancellationAsync(
                    library,
                    $"Scheduling library integrity recovery for published but unmarked ingest upscaled chapter {renamedUpscaled.FileName} after cancellation during {publishedPhaseGerund}"
                );
                throw;
            }

            if (!string.IsNullOrWhiteSpace(stagedPath))
            {
                await TryRestoreIngestStagedSourceAsync(
                    library,
                    stagedPath,
                    cbzPath,
                    upscaleTargetPath,
                    originalsWorkspace,
                    CancellationToken.None
                );
            }

            throw;
        }
        catch (Exception ex)
        {
            if (upscaledArchivePublished)
            {
                originalsWorkspace.Drop(OperationOriginalsSlot);
                logger.LogError(
                    ex,
                    "Failed to {Phase} ingest upscaled chapter {FileName} (chapter {ChapterId}) after its upscaled archive was published to {TargetPath}. The published upscaled archive and the original archive are preserved; the chapter row remains unmarked.",
                    publishedPhaseAction,
                    renamedUpscaled.FileName,
                    nonUpscaledChapter.Id,
                    upscaleTargetPath
                );
                await TryScheduleLibraryIntegrityRecoveryBoundedAsync(
                    library,
                    $"Scheduling library integrity recovery for published but unmarked ingest upscaled chapter {renamedUpscaled.FileName} after a failure during {publishedPhaseGerund}",
                    boundedWaitDescription: "integrity recovery scheduling grace period"
                );
                // A published but unmarked archive is a failed sweep step, not a successful refusal:
                // surface it instead of swallowing it as if no chapter state had changed.
                throw;
            }

            logger.LogError(
                ex,
                "Error publishing ingest upscaled chapter {FoundFileName} to target path {TargetPath}. The ingest source and target are preserved and no chapter state was changed.",
                originalUpscaled.FileName,
                upscaleTargetPath
            );
            if (!string.IsNullOrWhiteSpace(stagedPath))
            {
                await TryRestoreIngestStagedSourceAsync(
                    library,
                    stagedPath,
                    cbzPath,
                    upscaleTargetPath,
                    originalsWorkspace,
                    CancellationToken.None
                );
            }

            return null;
        }
    }

    private sealed class PendingSaveSnapshot
    {
        public PendingSaveSnapshot(EntityEntry entry)
        {
            Entity = entry.Entity;
            EntityClrType = entry.Metadata.ClrType;
            State = entry.State;
            if (Entity is Chapter chapter)
            {
                CapturedUpscalerProfile = chapter.UpscalerProfile;
                CapturedUpscalerProfileId = chapter.UpscalerProfileId;
            }

            if (State is EntityState.Modified or EntityState.Deleted)
            {
                OriginalValues = entry.Properties.ToDictionary(
                    property => property.Metadata.Name,
                    property => property.OriginalValue
                );
            }

            ShadowCurrentValues = entry
                .Properties.Where(property => property.Metadata.IsShadowProperty())
                .ToDictionary(
                    property => property.Metadata.Name,
                    property => property.CurrentValue
                );
            if (State == EntityState.Modified)
            {
                ModifiedProperties = entry
                    .Properties.Where(property => property.IsModified)
                    .Select(property => property.Metadata.Name)
                    .ToHashSet(StringComparer.Ordinal);
            }
        }

        public object Entity { get; }
        public Type EntityClrType { get; }
        public EntityState State { get; }
        public UpscalerProfile? CapturedUpscalerProfile { get; }
        public int? CapturedUpscalerProfileId { get; }
        public Dictionary<string, object?>? OriginalValues { get; }
        public Dictionary<string, object?>? ShadowCurrentValues { get; }
        public HashSet<string> ModifiedProperties { get; } = new(StringComparer.Ordinal);
        public bool IsResolved { get; set; }
        public bool IsTrackedPending { get; set; }

        public void Detach(ApplicationDbContext context)
        {
            EntityEntry entry = context.Entry(Entity);
            if (entry.State != EntityState.Detached)
            {
                entry.State = EntityState.Detached;
            }

            IsTrackedPending = false;
        }

        public EntityEntry Restore(ApplicationDbContext context)
        {
            EntityEntry entry = context.Entry(Entity);
            entry.State = State;
            if (ShadowCurrentValues is { Count: > 0 })
            {
                foreach (var property in entry.Properties)
                {
                    if (
                        property.Metadata.IsShadowProperty()
                        && ShadowCurrentValues.TryGetValue(
                            property.Metadata.Name,
                            out object? shadowValue
                        )
                    )
                    {
                        property.CurrentValue = shadowValue;
                    }
                }
            }

            if (OriginalValues is not null)
            {
                foreach (var property in entry.Properties)
                {
                    if (
                        OriginalValues.TryGetValue(
                            property.Metadata.Name,
                            out object? originalValue
                        )
                    )
                    {
                        property.OriginalValue = originalValue;
                    }
                }
            }

            if (Entity is Chapter chapter && CapturedUpscalerProfile is { } capturedProfile)
            {
                // Detaching a newly added profile clears the dependent chapter's temporary FK, and
                // the profile group is saved before the chapter group. Rebind to the persisted
                // profile (with its real key) when it is still tracked; a discarded profile leaves
                // the null references ClearProfileReferences already cleared.
                if (context.Entry(capturedProfile).State != EntityState.Detached)
                {
                    chapter.UpscalerProfile = capturedProfile;
                    if (capturedProfile.Id != 0)
                    {
                        chapter.UpscalerProfileId = capturedProfile.Id;
                    }
                    else if (CapturedUpscalerProfileId is int capturedProfileId)
                    {
                        chapter.UpscalerProfileId = capturedProfileId;
                    }
                }
            }

            if (State == EntityState.Modified)
            {
                foreach (var property in entry.Properties)
                {
                    bool changed = !Equals(property.OriginalValue, property.CurrentValue);
                    property.IsModified =
                        ModifiedProperties.Contains(property.Metadata.Name) && changed;
                }
            }

            IsTrackedPending = true;
            return entry;
        }
    }

    private sealed class WorkUnitSalvageOutcome
    {
        public int DetachedEntryCount { get; set; }
        public bool RequiresIntegrityRecovery { get; set; }
        public bool RemainingRowsSaved { get; set; }
        public Exception? FinalFailure { get; set; }
    }

    private sealed class UnattributableSaveFailureException : Exception
    {
        public UnattributableSaveFailureException(Exception inner)
            : base("A save failure could not be attributed to a pending entity.", inner) { }
    }

    private sealed record SaveAttemptResult(
        bool Succeeded,
        Exception? Failure,
        bool Unattributable
    );

    /// <summary>
    ///     Salvages a failed work-unit save without discarding salvageable rows: captures the
    ///     pending entries, detaches them, then restores and saves them one dependency group at a
    ///     time (profiles before chapters before dependent merge-info rows). A failing group is
    ///     bisected so only entries that fail on their own are discarded; single-entry leaves and
    ///     transient non-<see cref="DbUpdateException" /> failures get bounded retries first.
    /// </summary>
    private async Task<WorkUnitSalvageOutcome> SalvageWorkUnitSaveAsync(
        Library library,
        Manga seriesEntity,
        List<Chapter> allProcessedChapters,
        List<Chapter> chaptersToUpscale,
        Dictionary<UpscalerProfileJsonDto, UpscalerProfile> upscalerProfileCache,
        CancellationToken saveToken,
        CancellationToken cancellationToken,
        Exception initialFailure
    )
    {
        var outcome = new WorkUnitSalvageOutcome { FinalFailure = initialFailure };
        List<PendingSaveSnapshot> snapshots = CapturePendingSaveSnapshots();
        if (snapshots.Count == 0)
        {
            outcome.RemainingRowsSaved = false;
            return outcome;
        }

        bool pendingChapterWorkAtRisk = snapshots.Any(snapshot =>
            snapshot.Entity is Chapter
            && snapshot.State is EntityState.Added or EntityState.Modified
        );
        foreach (PendingSaveSnapshot snapshot in snapshots)
        {
            snapshot.Detach(dbContext);
        }

        List<(Type EntityType, List<PendingSaveSnapshot> Snapshots)> groups =
            BuildDependencyOrderedSaveGroups(snapshots);
        try
        {
            foreach (List<PendingSaveSnapshot> group in groups.Select(entry => entry.Snapshots))
            {
                List<PendingSaveSnapshot> toRestore = group
                    .Where(snapshot => !snapshot.IsResolved)
                    .ToList();
                if (toRestore.Count == 0)
                {
                    continue;
                }

                foreach (PendingSaveSnapshot snapshot in toRestore)
                {
                    snapshot.Restore(dbContext);
                }

                await SalvageSaveGroupAsync(
                    library,
                    seriesEntity,
                    allProcessedChapters,
                    chaptersToUpscale,
                    upscalerProfileCache,
                    snapshots,
                    outcome,
                    toRestore,
                    saveToken,
                    cancellationToken
                );
            }

            outcome.RemainingRowsSaved = true;
            return outcome;
        }
        catch (OperationCanceledException)
        {
            List<PendingSaveSnapshot> unresolved = snapshots
                .Where(snapshot => !snapshot.IsResolved)
                .ToList();
            bool unresolvedChapterRisk =
                pendingChapterWorkAtRisk
                || unresolved.Any(snapshot =>
                    snapshot.Entity is Chapter
                    && snapshot.State is EntityState.Added or EntityState.Modified
                );
            DiscardPendingSaveSnapshots(
                unresolved,
                seriesEntity,
                allProcessedChapters,
                chaptersToUpscale,
                upscalerProfileCache,
                snapshots,
                outcome
            );
            outcome.RemainingRowsSaved = false;
            if (outcome.RequiresIntegrityRecovery || unresolvedChapterRisk)
            {
                await TryScheduleLibraryIntegrityRecoveryForCancellationAsync(
                    library,
                    $"Scheduling library integrity recovery for pending chapter rows of series {seriesEntity.PrimaryTitle} after cancellation interrupted saving the failed work-unit rows",
                    reconciliationScope: "pending chapter rows and placed files from the failed ingest step with their database rows",
                    unresolvedState: "placed files may remain without chapter rows"
                );
            }

            throw;
        }
        catch (UnattributableSaveFailureException ex)
        {
            List<PendingSaveSnapshot> unresolved = snapshots
                .Where(snapshot => !snapshot.IsResolved)
                .ToList();
            DiscardPendingSaveSnapshots(
                unresolved,
                seriesEntity,
                allProcessedChapters,
                chaptersToUpscale,
                upscalerProfileCache,
                snapshots,
                outcome
            );
            outcome.RemainingRowsSaved = false;
            outcome.FinalFailure = ex.InnerException ?? ex;
            return outcome;
        }
    }

    private async Task SalvageSaveGroupAsync(
        Library library,
        Manga seriesEntity,
        List<Chapter> allProcessedChapters,
        List<Chapter> chaptersToUpscale,
        Dictionary<UpscalerProfileJsonDto, UpscalerProfile> upscalerProfileCache,
        IReadOnlyList<PendingSaveSnapshot> allSnapshots,
        WorkUnitSalvageOutcome outcome,
        List<PendingSaveSnapshot> entries,
        CancellationToken saveToken,
        CancellationToken cancellationToken
    )
    {
        if (entries.Count == 0)
        {
            return;
        }

        SaveAttemptResult attempt = await TrySaveSnapshotEntriesAsync(
            library,
            entries,
            saveToken,
            cancellationToken
        );
        if (attempt.Succeeded)
        {
            foreach (PendingSaveSnapshot snapshot in entries)
            {
                snapshot.IsTrackedPending = false;
                snapshot.IsResolved = true;
            }

            return;
        }

        if (attempt.Unattributable)
        {
            throw new UnattributableSaveFailureException(attempt.Failure!);
        }

        outcome.FinalFailure = attempt.Failure;
        if (entries.Count == 1)
        {
            DiscardPendingSaveSnapshots(
                [entries[0]],
                seriesEntity,
                allProcessedChapters,
                chaptersToUpscale,
                upscalerProfileCache,
                allSnapshots,
                outcome
            );
            return;
        }

        int midpoint = entries.Count / 2;
        List<PendingSaveSnapshot> left = entries.GetRange(0, midpoint);
        List<PendingSaveSnapshot> right = entries.GetRange(midpoint, entries.Count - midpoint);
        foreach (PendingSaveSnapshot snapshot in right)
        {
            if (snapshot.IsTrackedPending)
            {
                snapshot.Detach(dbContext);
            }
        }

        await SalvageSaveGroupAsync(
            library,
            seriesEntity,
            allProcessedChapters,
            chaptersToUpscale,
            upscalerProfileCache,
            allSnapshots,
            outcome,
            left,
            saveToken,
            cancellationToken
        );

        List<PendingSaveSnapshot> remainingRight = [];
        foreach (PendingSaveSnapshot snapshot in right)
        {
            if (snapshot.IsResolved)
            {
                continue;
            }

            snapshot.Restore(dbContext);
            remainingRight.Add(snapshot);
        }

        await SalvageSaveGroupAsync(
            library,
            seriesEntity,
            allProcessedChapters,
            chaptersToUpscale,
            upscalerProfileCache,
            allSnapshots,
            outcome,
            remainingRight,
            saveToken,
            cancellationToken
        );
    }

    private async Task<SaveAttemptResult> TrySaveSnapshotEntriesAsync(
        Library library,
        IReadOnlyList<PendingSaveSnapshot> entries,
        CancellationToken saveToken,
        CancellationToken cancellationToken
    )
    {
        // A single remaining entity is retried once so a transient provider/DbUpdateException
        // does not discard a row that would save; multi-entity failures are narrowed by bisection
        // instead. A non-DbUpdateException identifies no entity at all, so retry it a bounded
        // number of times before giving up on the salvage as unattributable.
        int leafRetriesRemaining = entries.Count == 1 ? 1 : 0;
        int nonDbUpdateAttemptsRemaining = 3;
        while (true)
        {
            try
            {
                await LibraryGraphMutationVersioning.SaveGraphChangesAsync(
                    dbContext,
                    LibraryMutationValidation.ConfiguredRoots(library),
                    ct => dbContext.SaveChangesAsync(ct),
                    saveToken
                );
                return new SaveAttemptResult(true, null, false);
            }
            catch (OperationCanceledException)
                when (cancellationToken.IsCancellationRequested || saveToken.IsCancellationRequested
                )
            {
                throw;
            }
            catch (DbUpdateException ex)
            {
                if (leafRetriesRemaining > 0)
                {
                    leafRetriesRemaining--;
                    continue;
                }

                return new SaveAttemptResult(false, ex, false);
            }
            catch (Exception ex)
            {
                nonDbUpdateAttemptsRemaining--;
                if (nonDbUpdateAttemptsRemaining > 0)
                {
                    continue;
                }

                return new SaveAttemptResult(false, ex, true);
            }
        }
    }

    private List<PendingSaveSnapshot> CapturePendingSaveSnapshots()
    {
        dbContext.ChangeTracker.DetectChanges();
        return dbContext
            .ChangeTracker.Entries()
            .Where(entry =>
                entry.State is EntityState.Added or EntityState.Modified or EntityState.Deleted
            )
            .Select(entry => new PendingSaveSnapshot(entry))
            .ToList();
    }

    private List<(
        Type EntityType,
        List<PendingSaveSnapshot> Snapshots
    )> BuildDependencyOrderedSaveGroups(List<PendingSaveSnapshot> snapshots)
    {
        var order = new List<Type>();
        var byType = new Dictionary<Type, List<PendingSaveSnapshot>>();
        foreach (PendingSaveSnapshot snapshot in snapshots)
        {
            if (!byType.TryGetValue(snapshot.EntityClrType, out List<PendingSaveSnapshot>? list))
            {
                list = [];
                byType[snapshot.EntityClrType] = list;
                order.Add(snapshot.EntityClrType);
            }

            list.Add(snapshot);
        }

        var dependencies = new Dictionary<Type, HashSet<Type>>();
        foreach (Type entityType in order)
        {
            var requiredTypes = new HashSet<Type>();
            var metadata = dbContext.Model.FindEntityType(entityType);
            if (metadata is not null)
            {
                foreach (var foreignKey in metadata.GetForeignKeys())
                {
                    Type principalType = foreignKey.PrincipalEntityType.ClrType;
                    if (principalType != entityType && byType.ContainsKey(principalType))
                    {
                        requiredTypes.Add(principalType);
                    }
                }
            }

            dependencies[entityType] = requiredTypes;
        }

        var remaining = new HashSet<Type>(order);
        var result = new List<(Type EntityType, List<PendingSaveSnapshot> Snapshots)>();
        while (remaining.Count > 0)
        {
            Type? next = order.FirstOrDefault(type =>
                remaining.Contains(type)
                && dependencies[type].All(principal => !remaining.Contains(principal))
            );
            // A metadata cycle is unexpected for ingest rows; fall back to the capture order so
            // salvage still makes progress instead of looping.
            next ??= order.First(type => remaining.Contains(type));
            result.Add((next, byType[next]));
            remaining.Remove(next);
        }

        return result;
    }

    private void DiscardPendingSaveSnapshots(
        IEnumerable<PendingSaveSnapshot> snapshotsToDiscard,
        Manga seriesEntity,
        List<Chapter> allProcessedChapters,
        List<Chapter> chaptersToUpscale,
        Dictionary<UpscalerProfileJsonDto, UpscalerProfile> upscalerProfileCache,
        IReadOnlyList<PendingSaveSnapshot> allSnapshots,
        WorkUnitSalvageOutcome outcome
    )
    {
        var discarded = new HashSet<PendingSaveSnapshot>(snapshotsToDiscard);
        foreach (PendingSaveSnapshot candidate in discarded.ToList())
        {
            if (candidate.Entity is not Chapter failedChapter)
            {
                continue;
            }

            foreach (PendingSaveSnapshot other in allSnapshots)
            {
                if (
                    other.IsResolved
                    || discarded.Contains(other)
                    || other.Entity is not MergedChapterInfo mergedInfo
                )
                {
                    continue;
                }

                if (RefersToChapter(mergedInfo, failedChapter))
                {
                    discarded.Add(other);
                }
            }
        }

        foreach (PendingSaveSnapshot snapshot in discarded)
        {
            if (snapshot.IsResolved)
            {
                continue;
            }

            if (snapshot.IsTrackedPending)
            {
                snapshot.Detach(dbContext);
            }

            snapshot.IsResolved = true;
            outcome.DetachedEntryCount++;
            switch (snapshot.Entity)
            {
                case Chapter chapter:
                    if (snapshot.State is EntityState.Added or EntityState.Modified)
                    {
                        outcome.RequiresIntegrityRecovery = true;
                    }

                    seriesEntity.Chapters.Remove(chapter);
                    allProcessedChapters.Remove(chapter);
                    chaptersToUpscale.Remove(chapter);
                    break;
                case UpscalerProfile profile:
                    foreach (
                        UpscalerProfileJsonDto key in upscalerProfileCache
                            .Where(pair => ReferenceEquals(pair.Value, profile))
                            .Select(pair => pair.Key)
                            .ToList()
                    )
                    {
                        upscalerProfileCache.Remove(key);
                    }

                    if (
                        ClearProfileReferences(
                            profile,
                            seriesEntity,
                            allProcessedChapters,
                            chaptersToUpscale,
                            allSnapshots
                        )
                    )
                    {
                        outcome.RequiresIntegrityRecovery = true;
                    }

                    break;
                case MergedChapterInfo:
                    // A lost merge-info row leaves its merged chapter without durable merge
                    // provenance (and without which the consumed source parts are not safe to
                    // delete), so integrity recovery must run and the source parts must be kept.
                    outcome.RequiresIntegrityRecovery = true;
                    break;
                default:
                    // Any other discarded pending work-unit row may leave placed files or merged
                    // chapters without their database row; err on the side of requiring recovery.
                    outcome.RequiresIntegrityRecovery = true;
                    break;
            }
        }
    }

    private static bool RefersToChapter(MergedChapterInfo mergedInfo, Chapter chapter) =>
        ReferenceEquals(mergedInfo.Chapter, chapter)
        || (chapter.Id != 0 && mergedInfo.ChapterId == chapter.Id);

    private static bool ClearProfileReferences(
        UpscalerProfile profile,
        Manga seriesEntity,
        List<Chapter> allProcessedChapters,
        List<Chapter> chaptersToUpscale,
        IReadOnlyList<PendingSaveSnapshot> allSnapshots
    )
    {
        bool cleared = false;
        var seen = new HashSet<Chapter>(ReferenceEqualityComparer.Instance);
        foreach (
            Chapter chapter in allSnapshots
                .Select(snapshot => snapshot.Entity)
                .OfType<Chapter>()
                .Concat(seriesEntity.Chapters)
                .Concat(allProcessedChapters)
                .Concat(chaptersToUpscale)
        )
        {
            if (!seen.Add(chapter))
            {
                continue;
            }

            bool refersToProfile = ReferenceEquals(chapter.UpscalerProfile, profile);
            if (!refersToProfile && profile.Id != 0 && chapter.UpscalerProfileId == profile.Id)
            {
                refersToProfile = true;
            }

            if (!refersToProfile)
            {
                continue;
            }

            chapter.UpscalerProfileId = null;
            chapter.UpscalerProfile = null;
            cleared = true;
        }

        foreach (PendingSaveSnapshot snapshot in allSnapshots)
        {
            if (snapshot.Entity is not Chapter chapter)
            {
                continue;
            }

            bool capturedReference =
                ReferenceEquals(snapshot.CapturedUpscalerProfile, profile)
                || (
                    profile.Id != 0
                    && snapshot.CapturedUpscalerProfileId is int capturedProfileId
                    && capturedProfileId == profile.Id
                );
            if (!capturedReference)
            {
                continue;
            }

            chapter.UpscalerProfileId = null;
            chapter.UpscalerProfile = null;
            cleared = true;
        }

        return cleared;
    }

    /// <summary>
    ///     Schedules a persisted library integrity recovery check after an upscaled archive was
    ///     published but its chapter row could not be marked (or placed rows could not be saved), and
    ///     logs the outcome truthfully: <see cref="LibraryIntegrityRecoveryScheduler.TryEnqueueAsync" />
    ///     returns <c>false</c> both when a check is already pending and when enqueueing failed, so the
    ///     caller must not claim a recovery check was scheduled without checking that result. Scheduling
    ///     never throws for a non-cancellation failure so the original failure can still propagate.
    /// </summary>
    private async Task<bool> TryScheduleLibraryIntegrityRecoveryAsync(
        Library library,
        string context,
        CancellationToken cancellationToken,
        string reconciliationScope = "the published upscaled archive with its chapter row",
        string unresolvedState = "the published upscaled archive remains unmarked"
    )
    {
        bool enqueued;
        try
        {
            enqueued = await LibraryIntegrityRecoveryScheduler.TryEnqueueAsync(
                taskScheduler,
                library,
                logger,
                cancellationToken
            );
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "{Context}. The library integrity recovery check could not be arranged; {UnresolvedState}.",
                context,
                unresolvedState
            );
            return false;
        }

        if (enqueued)
        {
            logger.LogWarning(
                "{Context}. A library integrity recovery check was scheduled to reconcile {ReconciliationScope}.",
                context,
                reconciliationScope
            );
        }
        else
        {
            logger.LogWarning(
                "{Context}. No new library integrity recovery check was enqueued (a check may already be pending or enqueueing failed); {UnresolvedState} until library integrity recovery runs.",
                context,
                unresolvedState
            );
        }

        return enqueued;
    }

    /// <summary>
    ///     Best-effort variant used on the cancellation/shutdown path: bounds the whole recovery
    ///     enqueue call with a short timeout (including a task queue that ignores cancellation and
    ///     blocks in its enqueue semaphore or SaveChanges) and logs when it does not complete, so a
    ///     contended scheduler, queue or database cannot delay shutdown while still preserving
    ///     truthful reporting.
    /// </summary>
    private Task TryScheduleLibraryIntegrityRecoveryForCancellationAsync(
        Library library,
        string context,
        string reconciliationScope = "the published upscaled archive with its chapter row",
        string unresolvedState = "the published upscaled archive remains unmarked"
    ) =>
        TryScheduleLibraryIntegrityRecoveryBoundedAsync(
            library,
            context,
            boundedWaitDescription: "shutdown grace period",
            reconciliationScope,
            unresolvedState
        );

    /// <summary>
    ///     Bounds a recovery scheduling attempt with a short timeout on any path where the scheduler
    ///     could be blocked by a task queue that ignores cancellation, so neither shutdown nor a
    ///     failed ingest work unit can wait indefinitely while still reporting truthfully when the
    ///     recovery check was not arranged.
    /// </summary>
    private async Task TryScheduleLibraryIntegrityRecoveryBoundedAsync(
        Library library,
        string context,
        string boundedWaitDescription,
        string reconciliationScope = "the published upscaled archive with its chapter row",
        string unresolvedState = "the published upscaled archive remains unmarked"
    )
    {
        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Task<bool> scheduling = TryScheduleLibraryIntegrityRecoveryAsync(
            library,
            context,
            timeoutCts.Token,
            reconciliationScope,
            unresolvedState
        );
        try
        {
            await scheduling.WaitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested)
        {
            logger.LogWarning(
                "{Context}. The library integrity recovery check could not be arranged within the {BoundedWaitDescription}; {UnresolvedState}.",
                context,
                boundedWaitDescription,
                unresolvedState
            );
            // The enqueue task may complete faulted after the caller stopped waiting; observe its
            // exception so it is not left unobserved.
            _ = scheduling.ContinueWith(
                static task => _ = task.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted
                    | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default
            );
        }
    }

    /// <summary>
    ///     Persists the per-filter match counts returned by the filter service onto the owning
    ///     library's tracked <see cref="FilteredImage" /> entities on the calling thread. The service
    ///     returns counts instead of mutating the shared entities so parallel chapter workers do not
    ///     touch them; only a filter instance owned by <paramref name="library" /> by reference
    ///     identity is updated, so a stray or foreign instance in the result cannot alter a row.
    /// </summary>
    private static void RecordFilterMatchStatistics(Library library, ImageFilterResult? result)
    {
        if (result is null || result.FilterMatchCounts.Count == 0)
        {
            return;
        }

        var ownedFilters = new HashSet<FilteredImage>(
            library.FilteredImages,
            ReferenceEqualityComparer.Instance
        );
        foreach ((FilteredImage filter, int count) in result.FilterMatchCounts)
        {
            if (count <= 0 || !ownedFilters.Contains(filter))
            {
                continue;
            }

            filter.OccurrenceCount += count;
            filter.LastMatchedAt = DateTime.UtcNow;
        }
    }

    private static bool PathEntryExists(string path)
    {
        // Detects files, directories, and symlinks whose target is missing or loops, and fails
        // closed when entry presence cannot be inspected.
        return ArchiveFileSafety.IsExistingDirectoryEntryOrLink(path);
    }

    private static bool IsRegularFileWithoutLink(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.LinkTarget is not null)
            {
                return false;
            }

            FileAttributes attributes = File.GetAttributes(path);
            return (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Captures the file state of <paramref name="sourcePath"/> only when the staging move left a
    /// byte-identical duplicate behind: both entries must be regular files, proven distinct
    /// directory entries, and byte-identical. Any other state (including a non-identical or
    /// symlinked source) returns null and is never treated as disposable.
    /// </summary>
    internal static SourceDuplicateSnapshot? CaptureSourceDuplicateSnapshot(
        string sourcePath,
        string stagedPath
    )
    {
        try
        {
            if (
                !PathEntryExists(sourcePath)
                || !PathEntryExists(stagedPath)
                || !IsRegularFileWithoutLink(sourcePath)
                || !IsRegularFileWithoutLink(stagedPath)
                || ArchiveFileSafety.ClassifyPathIdentity(sourcePath, stagedPath)
                    != PathIdentity.Different
                || !ArchiveFileSafety.FilesAreByteIdentical(sourcePath, stagedPath)
            )
            {
                return null;
            }

            var sourceInfo = new FileInfo(sourcePath);
            return new SourceDuplicateSnapshot(
                sourceInfo.Length,
                sourceInfo.LastWriteTimeUtc,
                sourceInfo.CreationTimeUtc
            );
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Removes the source at <paramref name="sourcePath"/> after a verified publish only when it is
    /// still the exact byte-identical duplicate captured immediately after the staging move. A
    /// source that was recreated, replaced, or was never left behind by the move is preserved and
    /// reported. The removal runs as its own library mutation session/batch with a fresh versioned
    /// original archive index and the owning library root, and the boundary marks/versions the
    /// verified quarantine-delete protocol.
    /// </summary>
    internal async Task RemoveVerifiedDuplicateIngestSourceAsync(
        Library library,
        string sourcePath,
        string targetPath,
        string stagedPath,
        SourceDuplicateSnapshot? snapshot,
        string chapterFileName,
        string ingestRootPath,
        LibraryIndexWorkspace originalsWorkspace,
        CancellationToken cancellationToken
    )
    {
        if (!PathEntryExists(sourcePath) && !FileSystemEntryExists(fileSystem, sourcePath))
        {
            return;
        }

        if (snapshot is null)
        {
            logger.LogWarning(
                "Published ingest upscaled chapter {FileName} to {TargetPath}, but a new ingest source appeared at {SourcePath} after the staging move consumed the original. Leaving the re-delivered source untouched and preserving both archives.",
                chapterFileName,
                targetPath,
                sourcePath
            );
            return;
        }

        if (
            !snapshot.MatchesCurrentState(sourcePath)
            || ArchiveFileSafety.ClassifyPathIdentity(sourcePath, targetPath)
                != PathIdentity.Different
            || ArchiveFileSafety.ClassifyPathIdentity(sourcePath, stagedPath)
                != PathIdentity.Different
            || !ArchiveFileSafety.FilesAreByteIdentical(sourcePath, targetPath)
        )
        {
            logger.LogWarning(
                "Published ingest upscaled chapter {FileName} to {TargetPath}, but the ingest source at {SourcePath} no longer matches the verified duplicate left by the staging move (it may have been re-delivered or replaced). Leaving the source untouched and preserving both archives.",
                chapterFileName,
                targetPath,
                sourcePath
            );
            return;
        }

        // Route the actual removal through the central quarantine-move/re-verify/delete protocol
        // under its alias-aware exclusive gate instead of a raw File.Delete, so a source replaced
        // by a watcher between the precheck and deletion is restored/preserved rather than lost.
        try
        {
            if (string.IsNullOrWhiteSpace(library.UpscaledLibraryPath))
            {
                logger.LogWarning(
                    "Published ingest upscaled chapter {FileName} to {TargetPath}, but the owning library root is not configured for verified duplicate cleanup of ingest source {SourcePath}; source bytes were preserved.",
                    chapterFileName,
                    targetPath,
                    sourcePath
                );
                return;
            }

            string? owningIngestRoot = await ResolveOwningIngestRootForCleanupAsync(
                library,
                sourcePath,
                ingestRootPath,
                cancellationToken
            );
            if (owningIngestRoot is null)
            {
                logger.LogWarning(
                    "Published ingest upscaled chapter {FileName} to {TargetPath}, but the ingest source {SourcePath} is not owned by a configured ingest root that is distinct from the library roots for verified duplicate cleanup; source bytes were preserved.",
                    chapterFileName,
                    targetPath,
                    sourcePath
                );
                return;
            }

            string?[] libraryRoots = LibraryMutationValidation.ConfiguredRoots(library);
            LibraryRootSet libraryRootSet = LibraryRootSet.Create(libraryRoots);
            string?[] sessionRoots = libraryRoots
                .Concat([owningIngestRoot])
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            OperationLibraryMutationSession? session = await AcquireLibraryMutationSessionAsync(
                library,
                $"clean verified duplicate ingest source '{sourcePath}'",
                originalsWorkspace,
                cancellationToken,
                sessionRoots: sessionRoots,
                freshOriginalsLoader: async ct =>
                {
                    OriginalArchiveIndex? libraryIndex = await originalsWorkspace
                        .GetOrLoadAsync(
                            OperationOriginalsSlot,
                            libraryRootSet,
                            token =>
                                OriginalArchiveIndex.LoadForLibraryAsync(dbContext, library, token),
                            ct
                        )
                        .ConfigureAwait(false);
                    if (libraryIndex is null || !libraryIndex.IsComplete)
                    {
                        return libraryIndex!;
                    }

                    OriginalArchiveIndex ingestRootIndex = OriginalArchiveIndex.FromEntries(
                        [],
                        isComplete: true,
                        libraryRoots: [owningIngestRoot]
                    );
                    return OriginalArchiveIndex.Combine(
                        libraryIndex,
                        ingestRootIndex,
                        [owningIngestRoot]
                    );
                }
            );
            if (session is null)
            {
                logger.LogWarning(
                    "Published ingest upscaled chapter {FileName} to {TargetPath}, but the verified duplicate cleanup of ingest source {SourcePath} could not acquire a validated library mutation session; the source bytes were preserved.",
                    chapterFileName,
                    targetPath,
                    sourcePath
                );
                return;
            }

            await using (session)
            {
                bool deleted = ArchiveMutationBoundary.TryDeleteDuplicateFile(
                    sourcePath,
                    targetPath,
                    logger,
                    protectedOriginals: session.Index,
                    ownerChapterId: null,
                    operationTargetsOwnOriginal: false,
                    cancellationToken: cancellationToken,
                    preservedTargetTargetsOwnOriginal: null,
                    fileSystem: fileSystem,
                    libraryRoot: library.UpscaledLibraryPath,
                    freshOriginalsLoader: null,
                    heldLibraryBatch: session.Batch,
                    sourceRoot: owningIngestRoot,
                    preservedTargetRoot: library.UpscaledLibraryPath
                );
                if (!deleted)
                {
                    logger.LogWarning(
                        "Published ingest upscaled chapter {FileName} to {TargetPath}, but the verified duplicate cleanup of ingest source {SourcePath} was not completed by the archive mutation boundary; the source bytes were preserved (restored to the source path or left at a quarantine path reported by the boundary). Re-check the ingest source before reprocessing.",
                        chapterFileName,
                        targetPath,
                        sourcePath
                    );
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Published ingest upscaled chapter {FileName} to {TargetPath} but could not complete verified duplicate cleanup of ingest source {SourcePath}; source bytes were preserved for safety.",
                chapterFileName,
                targetPath,
                sourcePath
            );
        }
    }

    /// <summary>
    /// Resolves the configured ingest root that owns <paramref name="sourcePath" /> for verified
    /// duplicate cleanup. The operation's ingest path context must be one of the library's
    /// configured ingest roots, it must be the only configured ingest root containing the source,
    /// and it must be proven distinct and non-overlapping against every configured library root.
    /// Returns null (fail closed) otherwise.
    /// </summary>
    private async Task<string?> ResolveOwningIngestRootForCleanupAsync(
        Library library,
        string sourcePath,
        string operationIngestRoot,
        CancellationToken cancellationToken
    )
    {
        if (
            string.IsNullOrWhiteSpace(operationIngestRoot)
            || !PhysicalPathResolver.TryNormalizeFullPath(
                operationIngestRoot,
                out string normalizedOperationRoot
            )
            || !ArchiveFileSafety.IsStrictlyUnderDirectoryBothWays(
                sourcePath,
                normalizedOperationRoot
            )
        )
        {
            return null;
        }

        if (!dbContext.Entry(library).Collection(l => l.IngestPaths).IsLoaded)
        {
            await dbContext
                .Entry(library)
                .Collection(l => l.IngestPaths)
                .LoadAsync(cancellationToken)
                .ConfigureAwait(false);
        }

        string[] configuredIngestRoots = library
            .IngestPaths.Select(ingestPath => ingestPath.Path)
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .ToArray();
        bool operationRootConfigured = configuredIngestRoots.Any(configured =>
            PhysicalPathResolver.TryNormalizeFullPath(configured, out string normalizedConfigured)
            && string.Equals(
                normalizedConfigured,
                normalizedOperationRoot,
                StringComparison.Ordinal
            )
        );
        if (!operationRootConfigured)
        {
            return null;
        }

        string[] owningIngestRoots = configuredIngestRoots
            .Where(configured =>
                PhysicalPathResolver.TryNormalizeFullPath(
                    configured,
                    out string normalizedConfigured
                )
                && ArchiveFileSafety.IsStrictlyUnderDirectoryBothWays(
                    sourcePath,
                    normalizedConfigured
                )
            )
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (
            owningIngestRoots.Length != 1
            || !PhysicalPathResolver.TryNormalizeFullPath(
                owningIngestRoots[0],
                out string normalizedOwner
            )
            || !string.Equals(normalizedOwner, normalizedOperationRoot, StringComparison.Ordinal)
        )
        {
            return null;
        }

        foreach (string? libraryRoot in LibraryMutationValidation.ConfiguredRoots(library))
        {
            if (
                !ArchiveFileSafety.TryValidateDistinctNonOverlappingRoots(
                    normalizedOperationRoot,
                    libraryRoot,
                    "ingest root",
                    "library root",
                    out _,
                    out _,
                    out string? rootFailure
                )
            )
            {
                logger.LogWarning(
                    "Preserving ingest source {SourcePath} during verified duplicate cleanup: {Reason}.",
                    sourcePath,
                    rootFailure
                );
                return null;
            }
        }

        return normalizedOperationRoot;
    }

    private static bool FileSystemEntryExists(IFileSystem fileSystem, string path)
    {
        try
        {
            return fileSystem.FileExists(path);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsReadableArchiveEntry(string path)
    {
        if (!File.Exists(path))
        {
            // A substituted file system may report an entry that does not exist as an OS file;
            // only a real file is opened for the readability probe.
            return !PathEntryExists(path);
        }

        try
        {
            using FileStream probe = new(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete
            );
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Restores the ingest source after a refused/ambiguous publish. When the source is absent, the
    /// still-present staging temp or a durable <c>.miwu-staged-*</c> recovery artifact the boundary
    /// preserved is moved back to the source path without overwriting. When the source exists
    /// again (for example a watcher re-delivered it), both the new source and the previous staged
    /// archive are preserved: a transient staging temp is durably staged next to the target and a
    /// durable recovery artifact is left untouched. Nothing is deleted here.
    /// </summary>
    private async Task RestoreIngestSourceAfterRefusalAsync(
        Library library,
        UpscaledFileReconciliationResult publishResult,
        string stagedPath,
        string sourcePath,
        string targetPath,
        LibraryIndexWorkspace originalsWorkspace,
        CancellationToken cancellationToken
    )
    {
        string? recoveryPath = publishResult.RecoveryPath;
        bool sourcePresent =
            PathEntryExists(sourcePath) || FileSystemEntryExists(fileSystem, sourcePath);
        if (sourcePresent)
        {
            if (
                !string.IsNullOrWhiteSpace(recoveryPath)
                && !PathEntryEquals(recoveryPath, stagedPath)
                && (
                    PathEntryExists(recoveryPath) || FileSystemEntryExists(fileSystem, recoveryPath)
                )
            )
            {
                logger.LogWarning(
                    "Preserved both the re-delivered ingest upscaled source {SourcePath} and the previous ingest archive at durable recovery path {RecoveryPath}; both are left in place.",
                    sourcePath,
                    recoveryPath
                );
            }

            await PreserveIngestSourceAfterRefusalAsync(
                library,
                stagedPath,
                sourcePath,
                targetPath,
                originalsWorkspace,
                cancellationToken
            );
            return;
        }

        if (string.IsNullOrWhiteSpace(recoveryPath))
        {
            await TryRestoreIngestStagedSourceAsync(
                library,
                stagedPath,
                sourcePath,
                targetPath,
                originalsWorkspace,
                cancellationToken
            );
            return;
        }

        bool recoveryIsUsable =
            PathEntryEquals(recoveryPath, stagedPath) || IsDurableStagedRecovery(recoveryPath);
        bool recoveryExists =
            PathEntryExists(recoveryPath) || FileSystemEntryExists(fileSystem, recoveryPath);
        if (recoveryIsUsable && recoveryExists)
        {
            await TryRestoreIngestStagedSourceAsync(
                library,
                recoveryPath,
                sourcePath,
                targetPath,
                originalsWorkspace,
                cancellationToken
            );
            if (!PathEntryEquals(recoveryPath, stagedPath))
            {
                await PreserveIngestSourceAfterRefusalAsync(
                    library,
                    stagedPath,
                    sourcePath,
                    targetPath,
                    originalsWorkspace,
                    cancellationToken
                );
            }

            return;
        }

        if (PathEntryExists(stagedPath) || FileSystemEntryExists(fileSystem, stagedPath))
        {
            await TryRestoreIngestStagedSourceAsync(
                library,
                stagedPath,
                sourcePath,
                targetPath,
                originalsWorkspace,
                cancellationToken
            );
        }
    }

    /// <summary>
    /// Preserves a previous ingest archive still present in staging when the source path exists
    /// again. A transient staging temp is moved (without overwriting) to a durable
    /// <c>.miwu-staged-&lt;guid&gt;</c> sibling next to the target; an already durable artifact is
    /// left in place. The source is never touched and nothing is deleted.
    /// </summary>
    private async Task PreserveIngestSourceAfterRefusalAsync(
        Library library,
        string? stagedPath,
        string sourcePath,
        string? targetPath,
        LibraryIndexWorkspace originalsWorkspace,
        CancellationToken cancellationToken
    )
    {
        if (
            string.IsNullOrWhiteSpace(stagedPath)
            || (targetPath is not null && PathEntryEquals(stagedPath, targetPath))
            || (!PathEntryExists(stagedPath) && !FileSystemEntryExists(fileSystem, stagedPath))
        )
        {
            return;
        }

        if (IsDurableStagedRecovery(stagedPath))
        {
            logger.LogWarning(
                "Preserved the ingest upscaled source {SourcePath} and the previous ingest archive at durable recovery path {RecoveryPath}; both are left in place.",
                sourcePath,
                stagedPath
            );
            return;
        }

        string? directory = targetPath is not null
            ? Path.GetDirectoryName(targetPath)
            : Path.GetDirectoryName(stagedPath);
        if (string.IsNullOrWhiteSpace(directory))
        {
            logger.LogWarning(
                "Preserved the ingest upscaled source {SourcePath} and the previous ingest archive at transient staging path {StagedPath}; no durable recovery directory could be resolved, so the staging file was left in place.",
                sourcePath,
                stagedPath
            );
            return;
        }

        string extension = targetPath is not null
            ? Path.GetExtension(targetPath)
            : Path.GetExtension(stagedPath);
        if (string.IsNullOrEmpty(extension))
        {
            extension = ".cbz";
        }

        string durableStagedPath = Path.Combine(
            directory,
            $"{TempSiblingPath.StagedSafetyPrefix}{Guid.NewGuid():N}{extension}"
        );
        if (
            PathEntryExists(durableStagedPath)
            || FileSystemEntryExists(fileSystem, durableStagedPath)
        )
        {
            logger.LogWarning(
                "Preserved the ingest upscaled source {SourcePath} and the previous ingest archive at transient staging path {StagedPath}; durable recovery path {RecoveryPath} already exists, so the staging file was left in place.",
                sourcePath,
                stagedPath,
                durableStagedPath
            );
            return;
        }

        try
        {
            bool moved = await TryMoveRecoveryFileUnderGateAsync(
                library,
                stagedPath,
                durableStagedPath,
                overwrite: false,
                originalsWorkspace,
                cancellationToken
            );
            if (!moved)
            {
                logger.LogWarning(
                    "Preserved the ingest upscaled source {SourcePath} and the previous ingest archive at transient staging path {StagedPath}; the durable recovery move was refused without a validated library mutation gate.",
                    sourcePath,
                    stagedPath
                );
                return;
            }

            logger.LogWarning(
                "Preserved the ingest upscaled source {SourcePath} and durably staged the previous ingest archive at {RecoveryPath}; both archives are left in place.",
                sourcePath,
                durableStagedPath
            );
        }
        catch (Exception ex)
        {
            bool durablePresent =
                PathEntryExists(durableStagedPath)
                || FileSystemEntryExists(fileSystem, durableStagedPath);
            bool stagedStillPresent =
                PathEntryExists(stagedPath) || FileSystemEntryExists(fileSystem, stagedPath);
            if (durablePresent && !stagedStillPresent)
            {
                logger.LogWarning(
                    ex,
                    "Preserved the ingest upscaled source {SourcePath}; the previous ingest archive was moved to durable recovery path {RecoveryPath} despite the move error and is left in place.",
                    sourcePath,
                    durableStagedPath
                );
                return;
            }

            logger.LogWarning(
                ex,
                "Preserved the ingest upscaled source {SourcePath}; could not move the previous ingest archive {StagedPath} to durable recovery path {RecoveryPath} (staged still exists: {StagedStillExists}, durable exists: {DurableExists}). Leaving the original staging path in place.",
                sourcePath,
                stagedPath,
                durableStagedPath,
                stagedStillPresent,
                durablePresent
            );
        }
    }

    private async Task TryRestoreIngestStagedSourceAsync(
        Library library,
        string? stagedPath,
        string sourcePath,
        string? targetPath,
        LibraryIndexWorkspace originalsWorkspace,
        CancellationToken cancellationToken
    )
    {
        if (PathEntryExists(sourcePath) || FileSystemEntryExists(fileSystem, sourcePath))
        {
            await PreserveIngestSourceAfterRefusalAsync(
                library,
                stagedPath,
                sourcePath,
                targetPath,
                originalsWorkspace,
                cancellationToken
            );
            return;
        }

        if (
            string.IsNullOrWhiteSpace(stagedPath)
            || (!PathEntryExists(stagedPath) && !FileSystemEntryExists(fileSystem, stagedPath))
        )
        {
            return;
        }

        if (targetPath is not null && PathEntryEquals(stagedPath, targetPath))
        {
            return;
        }

        // Re-check right before the no-overwrite move: a source that appeared since the check
        // above must be preserved together with the staged archive instead of overwritten.
        if (PathEntryExists(sourcePath) || FileSystemEntryExists(fileSystem, sourcePath))
        {
            await PreserveIngestSourceAfterRefusalAsync(
                library,
                stagedPath,
                sourcePath,
                targetPath,
                originalsWorkspace,
                cancellationToken
            );
            return;
        }

        try
        {
            bool moved = await TryMoveRecoveryFileUnderGateAsync(
                library,
                stagedPath,
                sourcePath,
                overwrite: false,
                originalsWorkspace,
                cancellationToken
            );
            if (!moved)
            {
                logger.LogWarning(
                    "Could not restore ingest upscaled source {SourcePath} from staging path {StagedPath}: the library mutation gate or original archive validation refused the move; the staged archive is preserved for recovery.",
                    sourcePath,
                    stagedPath
                );
                return;
            }

            logger.LogInformation(
                "Restored ingest upscaled source {SourcePath} from preserved staging path {StagedPath}.",
                sourcePath,
                stagedPath
            );
        }
        catch (Exception ex)
        {
            if (PathEntryExists(sourcePath) || FileSystemEntryExists(fileSystem, sourcePath))
            {
                logger.LogWarning(
                    ex,
                    "Could not restore ingest upscaled source {SourcePath} from staging path {StagedPath} without overwriting a source present again; preserving both the source and the previous ingest archive.",
                    sourcePath,
                    stagedPath
                );
                await PreserveIngestSourceAfterRefusalAsync(
                    library,
                    stagedPath,
                    sourcePath,
                    targetPath,
                    originalsWorkspace,
                    cancellationToken
                );
                return;
            }

            logger.LogError(
                ex,
                "Could not restore ingest upscaled source {SourcePath} from staging path {StagedPath}; the staged archive is preserved for recovery.",
                sourcePath,
                stagedPath
            );
        }
    }

    private static bool IsDurableStagedRecovery(string path) =>
        Path.GetFileName(path)
            .StartsWith(TempSiblingPath.StagedSafetyPrefix, StringComparison.Ordinal);

    private static bool PathEntryEquals(string first, string second)
    {
        try
        {
            return string.Equals(
                Path.GetFullPath(first),
                Path.GetFullPath(second),
                OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal
            );
        }
        catch
        {
            return string.Equals(first, second, StringComparison.Ordinal);
        }
    }

    internal sealed record SourceDuplicateSnapshot(
        long Length,
        DateTime LastWriteTimeUtc,
        DateTime CreationTimeUtc
    )
    {
        public bool MatchesCurrentState(string path)
        {
            try
            {
                if (!IsRegularFileWithoutLink(path))
                {
                    return false;
                }

                var info = new FileInfo(path);
                return info.Exists
                    && info.Length == Length
                    && info.LastWriteTimeUtc == LastWriteTimeUtc
                    && info.CreationTimeUtc == CreationTimeUtc;
            }
            catch
            {
                return false;
            }
        }
    }

    private enum IngestSourceMutationOutcome
    {
        Refused,
        NoChange,
        Changed,
    }

    internal enum IngestSourceStagingOutcome
    {
        Staged,
        NoChange,
    }

    /// <summary>Context delivered to the test hook at the end of source-preparation staging.</summary>
    internal sealed record IngestSourceStagingContext(
        string Operation,
        string CandidatePath,
        string? StagedTempPath,
        int OwnerChapterId,
        IngestSourceStagingOutcome Outcome
    )
    {
        public bool Changed => Outcome == IngestSourceStagingOutcome.Staged;
    }

    private static readonly AsyncLocal<Action<IngestSourceStagingContext>?> AfterStagingHookForTest =
        new();

    /// <summary>
    ///     Test-only hook fired at the end of the source-preparation staging phase, while the
    ///     target's chapter write gate (and permit) are held and before any library mutation gate
    ///     is acquired. Tests use it to observe the gate state and to swap or cancel the target
    ///     between staging and publishing.
    /// </summary>
    internal static IDisposable BeginAfterStagingHookForTest(
        Action<IngestSourceStagingContext> hook
    )
    {
        ArgumentNullException.ThrowIfNull(hook);
        Action<IngestSourceStagingContext>? previous = AfterStagingHookForTest.Value;
        AfterStagingHookForTest.Value = hook;
        return new AfterStagingHookScope(previous);
    }

    private sealed class AfterStagingHookScope(Action<IngestSourceStagingContext>? previous)
        : IDisposable
    {
        public void Dispose() => AfterStagingHookForTest.Value = previous;
    }

    private readonly record struct IngestSourceProbeState(
        bool EntryPresent,
        bool FileReadable,
        long Length,
        DateTime LastWriteTimeUtc,
        DateTime CreationTimeUtc,
        string Fingerprint
    );

    /// <summary>
    ///     Wraps a staged ingest source rewrite built by a converter or metadata service so its
    ///     publish/cleanup runs under the caller's final chapter gate and library session.
    /// </summary>
    private sealed class StagedIngestSourceWrite : IDisposable
    {
        private readonly Action _publish;
        private readonly Action _dispose;
        private bool _published;
        private bool _disposed;

        public StagedIngestSourceWrite(
            bool changed,
            string? tempPath,
            Action publish,
            Action dispose
        )
        {
            Changed = changed;
            TempPath = tempPath;
            _publish = publish;
            _dispose = dispose;
        }

        public bool Changed { get; }

        public string? TempPath { get; }

        public void Publish()
        {
            if (!Changed || _published)
            {
                return;
            }

            _publish();
            _published = true;
        }

        public void Dispose()
        {
            if (_disposed || _published)
            {
                return;
            }

            _disposed = true;
            _dispose();
        }
    }

    /// <summary>
    ///     Runs a source-preparation rewrite (folder conversion, metadata write or extension fix) on
    ///     an ingest file using staging: when the target lies strictly under a configured library
    ///     root (an ingest root nested inside the library tree), the expensive staging work runs
    ///     under the chapter gate/permit only, then the library mutation session is acquired,
    ///     the chapter gate/permit is reacquired, and protected-original evaluation, target
    ///     re-probe, mutation marking and the short atomic publish happen under both. The mutation
    ///     version is published on session disposal and the workspace snapshot settled. An ingest
    ///     file outside every configured library root remains direct and ungated. Returns Refused
    ///     without publishing anything (and after disposing any staged temp) when the library
    ///     session cannot be acquired, the protected-original evaluation refuses, or the target
    ///     changed between staging and publishing.
    /// </summary>
    private async Task<IngestSourceMutationOutcome> StageAndPublishIngestSourceAsync(
        Library library,
        string candidatePath,
        string operation,
        int ownerChapterId,
        bool originalIsNewlyPlaced,
        Func<CancellationToken, Task<StagedIngestSourceWrite?>> stageAsync,
        Func<CancellationToken, Task<bool>> fallbackAsync,
        LibraryIndexWorkspace originalsWorkspace,
        CancellationToken cancellationToken
    )
    {
        string? owningRoot = LibraryMutationValidation
            .ConfiguredRoots(library)
            .FirstOrDefault(root =>
                !string.IsNullOrWhiteSpace(root)
                && ArchiveFileSafety.IsStrictlyUnderDirectory(candidatePath, root!)
            );
        if (owningRoot is null)
        {
            return await fallbackAsync(cancellationToken)
                ? IngestSourceMutationOutcome.Changed
                : IngestSourceMutationOutcome.NoChange;
        }

        cancellationToken.ThrowIfCancellationRequested();
        StagedIngestSourceWrite? staged = null;
        IngestSourceProbeState preState = default;
        bool fallbackInline = false;
        try
        {
            // Phase A: chapter gate/permit only. The expensive copy/extract/repack runs here with
            // no library mutation gate held, and the gate is acquired before any temp is created.
            using (
                IDisposable chapterGate = await ChapterArchiveWriteGate.AcquireAsync(
                    [candidatePath],
                    cancellationToken
                )
            )
            using (IDisposable permit = ArchiveMutationPermit.CreateScope([candidatePath]))
            {
                preState = CaptureIngestSourceProbe(fileSystem, candidatePath);
                staged = await stageAsync(cancellationToken);
                if (staged is null)
                {
                    fallbackInline = true;
                }
                else
                {
                    if (
                        staged.Changed
                        && !TryVerifyStagedIngestSource(staged.TempPath, out string verifyFailure)
                    )
                    {
                        throw new InvalidOperationException(
                            $"The staged ingest source rewrite for {operation} at '{candidatePath}' could not be verified: {verifyFailure}."
                        );
                    }

                    IngestSourceStagingOutcome outcome = staged.Changed
                        ? IngestSourceStagingOutcome.Staged
                        : IngestSourceStagingOutcome.NoChange;
                    AfterStagingHookForTest.Value?.Invoke(
                        new IngestSourceStagingContext(
                            operation,
                            candidatePath,
                            staged.TempPath,
                            ownerChapterId,
                            outcome
                        )
                    );
                    cancellationToken.ThrowIfCancellationRequested();

                    if (!staged.Changed)
                    {
                        return IngestSourceMutationOutcome.NoChange;
                    }
                }
            }

            // Phase B: the chapter scopes are released before the library gate is acquired.
            OperationLibraryMutationSession? session = await AcquireLibraryMutationSessionAsync(
                library,
                operation,
                originalsWorkspace,
                cancellationToken
            );
            if (session is null)
            {
                logger.LogError(
                    "Refusing ingest source preparation for {Operation} at {Path} inside library root '{Root}': a current complete versioned original archive index could not be loaded under the library mutation gate. The file was preserved unchanged.",
                    operation,
                    candidatePath,
                    owningRoot
                );
                return IngestSourceMutationOutcome.Refused;
            }

            await using (session)
            {
                // Phase C: reacquire the chapter gate/permit under the library gate and keep the
                // library hold short: evaluate, re-probe, mark, publish, release chapter scopes,
                // then let session disposal publish/settle under the library gate.
                using (
                    IDisposable chapterGate = await ChapterArchiveWriteGate.AcquireAsync(
                        [candidatePath],
                        cancellationToken
                    )
                )
                using (IDisposable permit = ArchiveMutationPermit.CreateScope([candidatePath]))
                {
                    ArchiveDecision decision = session.Index.Evaluate(
                        candidatePath,
                        ownerChapterId,
                        operationTargetsOwnOriginal: !originalIsNewlyPlaced,
                        logger
                    );
                    if (decision.Action != ArchiveMutationDecision.Proceed)
                    {
                        logger.LogError(
                            "Refusing ingest source preparation for {Operation} at {Path}: {Reason}. The file was preserved unchanged.",
                            operation,
                            candidatePath,
                            decision.Reason
                        );
                        return IngestSourceMutationOutcome.Refused;
                    }

                    if (fallbackInline || staged is null)
                    {
                        session.MarkMutationStarting();
                        bool changed = await fallbackAsync(cancellationToken);
                        return changed
                            ? IngestSourceMutationOutcome.Changed
                            : IngestSourceMutationOutcome.NoChange;
                    }

                    IngestSourceProbeState publishState = CaptureIngestSourceProbe(
                        fileSystem,
                        candidatePath
                    );
                    if (publishState != preState)
                    {
                        logger.LogError(
                            "Refusing ingest source preparation for {Operation} at {Path}: the archive changed between staging and publishing. The staged rewrite was discarded and the file was preserved unchanged.",
                            operation,
                            candidatePath
                        );
                        return IngestSourceMutationOutcome.Refused;
                    }

                    session.MarkMutationStarting();
                    staged.Publish();
                    if (!TryReadIngestFileProbe(candidatePath, out _, out _, out _, out _))
                    {
                        logger.LogWarning(
                            "Published ingest source rewrite for {Operation} at {Path} but could not read the archive back to confirm the write.",
                            operation,
                            candidatePath
                        );
                    }

                    return IngestSourceMutationOutcome.Changed;
                }
            }
        }
        finally
        {
            // Unpublished or failed staged rewrites leave no orphan sibling temp behind.
            staged?.Dispose();
        }
    }

    private static bool TryVerifyStagedIngestSource(string? tempPath, out string reason)
    {
        if (string.IsNullOrWhiteSpace(tempPath))
        {
            reason = "the staged rewrite returned no temporary archive path";
            return false;
        }

        if (!File.Exists(tempPath))
        {
            reason = $"the staged temporary archive '{tempPath}' does not exist";
            return false;
        }

        try
        {
            using ZipArchive archive = ZipFile.OpenRead(tempPath);
        }
        catch (Exception ex)
        {
            reason =
                $"the staged temporary archive '{tempPath}' is not a readable archive: {ex.Message}";
            return false;
        }

        if (!TryReadIngestFileProbe(tempPath, out _, out _, out _, out _))
        {
            reason = $"the staged temporary archive '{tempPath}' could not be probed";
            return false;
        }

        reason = string.Empty;
        return true;
    }

    private static IngestSourceProbeState CaptureIngestSourceProbe(
        IFileSystem fileSystem,
        string path
    )
    {
        bool entryPresent;
        try
        {
            entryPresent = PathEntryExists(path) || FileSystemEntryExists(fileSystem, path);
        }
        catch
        {
            entryPresent = true;
        }

        if (!entryPresent)
        {
            return new IngestSourceProbeState(false, false, 0, default, default, string.Empty);
        }

        if (
            File.Exists(path)
            && TryReadIngestFileProbe(
                path,
                out long length,
                out DateTime lastWriteTimeUtc,
                out DateTime creationTimeUtc,
                out string fingerprint
            )
        )
        {
            return new IngestSourceProbeState(
                true,
                true,
                length,
                lastWriteTimeUtc,
                creationTimeUtc,
                fingerprint
            );
        }

        DateTime entryLastWriteTimeUtc = default;
        DateTime entryCreationTimeUtc = default;
        try
        {
            if (Directory.Exists(path))
            {
                var directoryInfo = new DirectoryInfo(path);
                entryLastWriteTimeUtc = directoryInfo.LastWriteTimeUtc;
                entryCreationTimeUtc = directoryInfo.CreationTimeUtc;
            }
            else if (File.Exists(path))
            {
                var fileInfo = new FileInfo(path);
                entryLastWriteTimeUtc = fileInfo.LastWriteTimeUtc;
                entryCreationTimeUtc = fileInfo.CreationTimeUtc;
            }
        }
        catch
        {
            // Presence alone is still compared; inspection failure stays a distinct unreadable state.
        }

        return new IngestSourceProbeState(
            true,
            false,
            0,
            entryLastWriteTimeUtc,
            entryCreationTimeUtc,
            string.Empty
        );
    }

    private static bool TryReadIngestFileProbe(
        string path,
        out long length,
        out DateTime lastWriteTimeUtc,
        out DateTime creationTimeUtc,
        out string fingerprint
    )
    {
        length = 0;
        lastWriteTimeUtc = default;
        creationTimeUtc = default;
        fingerprint = string.Empty;
        try
        {
            if (Directory.Exists(path))
            {
                return false;
            }

            var info = new FileInfo(path);
            using FileStream stream = new(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 4096,
                FileOptions.SequentialScan
            );
            long streamLength = stream.Length;
            int sampleLength = (int)Math.Min(streamLength, 8192);
            byte[] sample = new byte[sampleLength];
            if (sampleLength > 0)
            {
                int headLength = Math.Min(sampleLength, 4096);
                stream.ReadAtLeast(
                    sample.AsSpan(0, headLength),
                    headLength,
                    throwOnEndOfStream: false
                );
                int tailLength = sampleLength - headLength;
                if (tailLength > 0)
                {
                    stream.Seek(streamLength - tailLength, SeekOrigin.Begin);
                    stream.ReadAtLeast(
                        sample.AsSpan(headLength, tailLength),
                        tailLength,
                        throwOnEndOfStream: false
                    );
                }
            }

            length = streamLength;
            lastWriteTimeUtc = info.LastWriteTimeUtc;
            creationTimeUtc = info.CreationTimeUtc;
            fingerprint = Convert.ToHexString(SHA256.HashData(sample));
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    ///     Read-only preflight matching <see cref="ICbzConverter.FixImageExtensionsInCbz" />: true when
    ///     any supported image entry's actual format differs from its stored extension, so the fix is
    ///     expected to rewrite the archive. Unreadable archives return true so the gated fixer runs and
    ///     reports the failure through its existing error handling.
    /// </summary>
    private static bool ArchiveNeedsImageExtensionFix(string cbzPath)
    {
        try
        {
            if (!File.Exists(cbzPath))
            {
                return false;
            }

            using ZipArchive archive = ZipFile.OpenRead(cbzPath);
            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                if (string.IsNullOrEmpty(entry.Name))
                {
                    continue;
                }

                string currentExtension = Path.GetExtension(entry.FullName);
                if (!ImageConstants.IsSupportedImageExtension(currentExtension))
                {
                    continue;
                }

                // Read the bounded full ftyp box for AVIF so a compatible brand beyond the old
                // 64-byte sniffing window is detected consistently.
                using Stream stream = entry.Open();
                if (
                    ImageConstants.DetectImageFormatFromStream(stream) is ImageFormat detectedFormat
                )
                {
                    string detectedExtension = ImageConstants.ToExtension(detectedFormat);
                    if (
                        !currentExtension.Equals(
                            detectedExtension,
                            StringComparison.OrdinalIgnoreCase
                        )
                    )
                    {
                        return true;
                    }
                }
            }

            return false;
        }
        catch
        {
            return true;
        }
    }

    /// <summary>Workspace slot key for the sweep's validated library original archive snapshot.</summary>
    private const string OperationOriginalsSlot = "ingest-library-originals";

    /// <summary>
    ///     Workspace slot key for pending ingest-part deletion batches, whose captured roots are the
    ///     union of the configured library roots and the pending ingest roots. Kept separate from
    ///     <see cref="OperationOriginalsSlot" /> so a configured-root sweep session never tries to
    ///     settle a union-root snapshot under a narrower batch.
    /// </summary>
    private const string OperationPendingDeletionOriginalsSlot =
        "ingest-pending-deletion-originals";

    /// <summary>
    ///     Acquires a library mutation session for every configured root of <paramref name="library" />
    ///     (or <paramref name="sessionRoots" /> when supplied) and validates a complete versioned
    ///     original archive index under that held gate, reusing the operation workspace snapshot
    ///     when it is still current (fail-closed reload when stale, refusal when no valid snapshot
    ///     can be obtained). Returns null (after releasing the gate without bumping any version) on
    ///     failure. The returned wrapper publishes the marked mutation version while the gate is
    ///     still held and settles the workspace snapshot against that exact +1 publication before
    ///     releasing the gate.
    /// </summary>
    private async Task<OperationLibraryMutationSession?> AcquireLibraryMutationSessionAsync(
        Library library,
        string operation,
        LibraryIndexWorkspace workspace,
        CancellationToken cancellationToken,
        string?[]? sessionRoots = null,
        FreshOriginalArchiveIndexLoader? freshOriginalsLoader = null
    )
    {
        string?[] configuredRoots = LibraryMutationValidation.ConfiguredRoots(library);
        string?[] roots = sessionRoots ?? configuredRoots;
        LibraryRootSet publishedRoots = LibraryRootSet.Create(configuredRoots);
        FreshOriginalArchiveIndexLoader loader = freshOriginalsLoader
            ?? workspace.CreateFreshLoaderAdapter(OperationOriginalsSlot, publishedRoots, ct =>
                OriginalArchiveIndex.LoadForLibraryAsync(dbContext, library, ct)
            );
        LibraryMutationSession? session = await LibraryMutationSession.TryAcquireAsync(
            roots,
            snapshot: null,
            freshOriginalsLoader: loader,
            logger,
            cancellationToken
        );
        if (session is null)
        {
            logger.LogWarning(
                "Could not acquire a validated library mutation session for {Operation}; the library roots are unchanged.",
                operation
            );
            return null;
        }

        return new OperationLibraryMutationSession(session, workspace, publishedRoots, logger);
    }

    /// <summary>
    ///     Wraps a <see cref="LibraryMutationSession" /> acquired for one step of the ingest sweep
    ///     so its disposal publishes the marked mutation version while the library gate is still held
    ///     and then settles the operation workspace snapshot against that exact publication. When the
    ///     step never marked a mutation, disposal only releases the gate and the workspace slot stays
    ///     current. A failed settlement drops the slot; the next acquisition reloads fresh.
    /// </summary>
    private sealed class OperationLibraryMutationSession : IAsyncDisposable, IDisposable
    {
        private readonly LibraryMutationSession _session;
        private readonly LibraryIndexWorkspace _workspace;
        private readonly LibraryRootSet _publishedRoots;
        private readonly ILogger _logger;
        private bool _disposed;

        public OperationLibraryMutationSession(
            LibraryMutationSession session,
            LibraryIndexWorkspace workspace,
            LibraryRootSet publishedRoots,
            ILogger logger
        )
        {
            _session = session;
            _workspace = workspace;
            _publishedRoots = publishedRoots;
            _logger = logger;
        }

        public LibraryMutationBatch Batch => _session.Batch;

        public OriginalArchiveIndex Index => _session.Index;

        public IReadOnlyCollection<string?> LibraryRoots => _session.LibraryRoots;

        public void MarkMutationStarting() => _session.MarkMutationStarting();

        public async ValueTask DisposeAsync()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            try
            {
                if (_session.Batch.MutationStarted && !_session.Batch.MutationVersionPublished)
                {
                    _session.PublishMutationVersion();
                }

                if (_session.Batch.MutationVersionPublished)
                {
                    // Settlement runs under the still-held batch: the only allowed advance is the
                    // +1 publication this session just made. Any deviation drops the slot.
                    bool settled = await _workspace
                        .SettleAsync(
                            OperationOriginalsSlot,
                            _publishedRoots,
                            null,
                            _session.Batch,
                            CancellationToken.None
                        )
                        .ConfigureAwait(false);
                    if (!settled)
                    {
                        _logger.LogWarning(
                            "The ingest operation workspace snapshot could not be settled after publishing a library mutation; the next acquisition will reload the original archive index."
                        );
                    }
                }
            }
            finally
            {
                _session.Dispose();
            }
        }

        public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    /// <summary>
    ///     Validates that both the placement source and target are distinct from every recorded
    ///     original archive in the fresh versioned index held under the library gate.
    /// </summary>
    private bool ValidateOriginalPlacementPaths(
        OriginalArchiveIndex index,
        string sourcePath,
        string targetPath
    )
    {
        ArchiveDecision sourceDecision = index.Evaluate(
            sourcePath,
            ownerChapterId: 0,
            operationTargetsOwnOriginal: false,
            logger
        );
        if (sourceDecision.Action != ArchiveMutationDecision.Proceed)
        {
            logger.LogWarning(
                "Refusing archive placement from {SourcePath}: {Reason}. No file was changed.",
                sourcePath,
                sourceDecision.Reason
            );
            return false;
        }

        ArchiveDecision targetDecision = index.Evaluate(
            targetPath,
            ownerChapterId: 0,
            operationTargetsOwnOriginal: false,
            logger
        );
        if (targetDecision.Action != ArchiveMutationDecision.Proceed)
        {
            logger.LogWarning(
                "Refusing archive placement to {TargetPath}: {Reason}. No file was changed.",
                targetPath,
                targetDecision.Reason
            );
            return false;
        }

        return true;
    }

    /// <summary>
    ///     Ensures a directory under a configured library root exists, holding the library mutation
    ///     session, validating a fresh complete versioned index and marking the mutation before the
    ///     first write. An existing directory is left untouched without taking the gate or bumping
    ///     the version.
    /// </summary>
    private async Task<bool> EnsureLibraryDirectoryUnderGateAsync(
        Library library,
        string directoryPath,
        string description,
        LibraryIndexWorkspace originalsWorkspace,
        CancellationToken cancellationToken
    )
    {
        if (Directory.Exists(directoryPath))
        {
            return true;
        }

        string? owningRoot = LibraryMutationValidation
            .ConfiguredRoots(library)
            .FirstOrDefault(root =>
                ArchiveFileSafety.IsStrictlyUnderDirectory(directoryPath, root!)
            );
        if (owningRoot is null)
        {
            logger.LogError(
                "Refusing to create {Description} '{DirectoryPath}': it is not strictly under a configured library root.",
                description,
                directoryPath
            );
            return false;
        }

        OperationLibraryMutationSession? session = await AcquireLibraryMutationSessionAsync(
            library,
            $"create {description} '{directoryPath}'",
            originalsWorkspace,
            cancellationToken
        );
        if (session is null)
        {
            return false;
        }

        await using (session)
        {
            if (!ValidateOriginalPlacementPaths(session.Index, directoryPath, directoryPath))
            {
                return false;
            }

            // Re-check under the gate: another writer may have created it before we acquired it.
            if (Directory.Exists(directoryPath))
            {
                return true;
            }

            session.MarkMutationStarting();
            fileSystem.CreateDirectory(directoryPath);
            return true;
        }
    }

    /// <summary>
    ///     Moves a staging/ingest recovery file under a library mutation session and chapter gate.
    ///     The session loads and validates a fresh complete versioned index, both paths are
    ///     evaluated as distinct from recorded originals, the mutation is marked and the session
    ///     publishes the version on completion or failure. Returns false without changing files
    ///     when the gate/snapshot cannot be obtained or validation refuses.
    /// </summary>
    private async Task<bool> TryMoveRecoveryFileUnderGateAsync(
        Library library,
        string sourcePath,
        string targetPath,
        bool overwrite,
        LibraryIndexWorkspace originalsWorkspace,
        CancellationToken cancellationToken
    )
    {
        OperationLibraryMutationSession? session = await AcquireLibraryMutationSessionAsync(
            library,
            $"recover ingest archive file '{sourcePath}' -> '{targetPath}'",
            originalsWorkspace,
            cancellationToken
        );
        if (session is null)
        {
            return false;
        }

        await using (session)
        {
            using IDisposable chapterGate = await ChapterArchiveWriteGate.AcquireAsync(
                [sourcePath, targetPath],
                cancellationToken
            );
            using IDisposable permit = ArchiveMutationPermit.CreateScope([sourcePath, targetPath]);
            if (!ValidateOriginalPlacementPaths(session.Index, sourcePath, targetPath))
            {
                return false;
            }

            if (
                !overwrite
                && (PathEntryExists(targetPath) || FileSystemEntryExists(fileSystem, targetPath))
            )
            {
                return false;
            }

            if (!PathEntryExists(sourcePath) && !FileSystemEntryExists(fileSystem, sourcePath))
            {
                return false;
            }

            session.MarkMutationStarting();
            fileSystem.Move(sourcePath, targetPath, overwrite);
            return true;
        }
    }

    /// <summary>
    ///     Recursively removes empty subdirectories under an ingest path. When the ingest path
    ///     overlaps a configured library root that recursion would mutate the library tree, so the
    ///     cleanup runs under a library mutation session with a fresh versioned index; a purely
    ///     external ingest path is only ingest-input housekeeping.
    /// </summary>
    private async Task DeleteEmptyIngestSubfoldersAsync(
        Library library,
        string ingestPath,
        LibraryIndexWorkspace originalsWorkspace,
        CancellationToken cancellationToken
    )
    {
        string?[] roots = LibraryMutationValidation.ConfiguredRoots(library);
        bool overlapsLibraryRoot = roots.Any(root =>
        {
            if (string.IsNullOrWhiteSpace(root))
            {
                return false;
            }

            try
            {
                return string.Equals(
                        Path.GetFullPath(ingestPath),
                        Path.GetFullPath(root),
                        OperatingSystem.IsWindows()
                            ? StringComparison.OrdinalIgnoreCase
                            : StringComparison.Ordinal
                    )
                    || ArchiveFileSafety.IsStrictlyUnderDirectory(ingestPath, root)
                    || ArchiveFileSafety.IsStrictlyUnderDirectory(root, ingestPath);
            }
            catch
            {
                return true;
            }
        });

        if (!overlapsLibraryRoot)
        {
            EmptyDirectoryCleanup.DeleteEmptySubdirectories(ingestPath, logger, roots);
            return;
        }

        if (!EmptyDirectoryCleanup.HasEmptySubdirectoryToDelete(ingestPath, roots))
        {
            return;
        }

        OperationLibraryMutationSession? session = await AcquireLibraryMutationSessionAsync(
            library,
            $"clean empty ingest subfolders under '{ingestPath}'",
            originalsWorkspace,
            cancellationToken
        );
        if (session is null)
        {
            logger.LogWarning(
                "Skipping empty-directory cleanup for ingest path {IngestPath} because it overlaps a library root and no validated library mutation session could be acquired.",
                ingestPath
            );
            return;
        }

        await using (session)
        {
            if (!ValidateOriginalPlacementPaths(session.Index, ingestPath, ingestPath))
            {
                return;
            }

            EmptyDirectoryCleanup.DeleteEmptySubdirectories(
                ingestPath,
                logger,
                roots,
                session.MarkMutationStarting
            );
        }
    }

    private async Task<Dictionary<int, Manga>> ReloadTrackedMangasAsync(
        ApplicationDbContext context,
        IEnumerable<int> mangaIds,
        CancellationToken cancellationToken
    )
    {
        var reloaded = new Dictionary<int, Manga>();
        foreach (int mangaId in mangaIds)
        {
            Manga? tracked = await context
                .MangaSeries.Include(m => m.Library)
                    .ThenInclude(l => l.UpscalerProfile)
                .Include(m => m.Library)
                    .ThenInclude(l => l.FilterRules)
                .Include(m => m.Library)
                    .ThenInclude(l => l.RenameRules)
                .Include(m => m.Library)
                    .ThenInclude(l => l.FilteredImages)
                .Include(m => m.Library)
                    .ThenInclude(l => l.IngestPaths)
                .Include(m => m.UpscalerProfilePreference)
                .Include(m => m.Chapters)
                .FirstOrDefaultAsync(m => m.Id == mangaId, cancellationToken);
            if (tracked is not null)
            {
                reloaded[mangaId] = tracked;
            }
        }

        return reloaded;
    }

    private record ProcessedChapterInfo(
        FoundChapter Original,
        FoundChapter Renamed,
        string IngestRootPath,
        bool IsUpscaled,
        UpscalerProfileJsonDto? UpscalerProfile
    );

    private sealed record ResolvedIngestTitleGroup(
        string SeriesTitle,
        List<ProcessedChapterInfo> Items,
        Manga Manga
    );

    private sealed record IngestWorkUnit(
        Manga Manga,
        List<ProcessedChapterInfo> Items,
        string SeriesKey
    );

    private static bool SameManga(Manga left, Manga right) =>
        ReferenceEquals(left, right) || (left.Id != 0 && left.Id == right.Id);

    private static string ResolveIngestCandidateSourcePath(ProcessedChapterInfo pci) =>
        Path.Combine(pci.IngestRootPath, pci.Original.RelativePath);

    private static ChapterMergeIngestCandidate CreateIngestMergeCandidate(
        ProcessedChapterInfo pci
    ) =>
        new(
            pci.Renamed.FileName,
            pci.Renamed.RelativePath,
            ResolveIngestCandidateSourcePath(pci),
            ChapterNumberHelper.ExtractChapterNumber(pci.Renamed),
            pci.Renamed.Metadata,
            pci.Renamed.StorageType
        );
}
