using System.Collections.Concurrent;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling;
using MangaIngestWithUpscaling.Services.ImageFiltering;
using MangaIngestWithUpscaling.Shared.Helpers;
using Microsoft.EntityFrameworkCore;

namespace MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;

/// <summary>
/// Background task to retroactively apply image filters to existing chapters in a library using
/// pre-indexed <see cref="MangaIngestWithUpscaling.Data.LibraryManagement.ChapterPage" /> hashes
/// and coarse dense descriptors. Discovery is strictly DB-only: chapters that are not yet indexed
/// or have zero matching hash/dense candidates are skipped without opening their CBZ archives.
/// Coarse dense screening only proposes candidate pages; the archive scan remains the authority
/// that decides whether a page is actually removed.
/// </summary>
public class ApplyImageFiltersTask : BaseTask
{
    /// <summary>
    /// Workspace slot key for the operation-scoped original archive snapshot reused across every
    /// chapter of this task run.
    /// </summary>
    private const string OriginalsWorkspaceSlot = "apply-image-filters-originals";

    /// <summary>Upper bound on concurrent chapter filter workers.</summary>
    internal const int MaxChapterConcurrency = 8;

    /// <summary>Keyset batch size for streaming <c>ChapterPages.CoarseDescriptor</c> rows.</summary>
    internal const int DenseScreenBatchSize = 2048;

    public int LibraryId { get; set; }
    public string LibraryName { get; set; } = string.Empty;

    /// <summary>
    /// If true, only process chapters that haven't been processed by image filters yet.
    /// If false, process all chapters regardless.
    /// </summary>
    public bool OnlyUnprocessed { get; set; } = true;

    public override async Task ProcessAsync(
        IServiceProvider services,
        CancellationToken cancellationToken
    )
    {
        using var scope = services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var imageFilterService = scope.ServiceProvider.GetRequiredService<IImageFilterService>();
        var logger = scope.ServiceProvider.GetRequiredService<ILogger<ApplyImageFiltersTask>>();
        // Production registers a factory so each worker's fresh originals load can run against its
        // own short-lived context instead of sharing the task's scoped context across pool threads.
        var dbContextFactory = services.GetService<IDbContextFactory<ApplicationDbContext>>();

        // Load the library and its filtered images
        var library = await dbContext
            .Libraries.Include(l => l.FilteredImages)
            .FirstOrDefaultAsync(l => l.Id == LibraryId, cancellationToken);

        if (library == null)
        {
            logger.LogWarning("Library with ID {LibraryId} not found", LibraryId);
            return;
        }

        if (!library.FilteredImages.Any())
        {
            logger.LogInformation(
                "No filtered images configured for library {LibraryName}",
                library.Name
            );
            return;
        }

        logger.LogInformation(
            "Starting image filter application for library {LibraryName} with {FilterCount} filters",
            library.Name,
            library.FilteredImages.Count
        );

        var chaptersQuery = dbContext
            .Chapters.AsNoTracking()
            .Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .Where(c => c.Manga.LibraryId == LibraryId);

        var totalChapters = await chaptersQuery.CountAsync(cancellationToken);
        logger.LogInformation("Found {TotalChapters} chapters to process", totalChapters);

        Progress.Total = totalChapters;
        Progress.Current = 0;

        int processedChapters = 0;
        int filteredImages = 0;

        var chapters = await chaptersQuery.ToListAsync(cancellationToken);

        string?[] libraryRoots = new[]
        {
            library.NotUpscaledLibraryPath,
            library.UpscaledLibraryPath,
        }
            .Where(root => !string.IsNullOrWhiteSpace(root))
            .ToArray();
        string?[] originalLibraryRoots = [library.NotUpscaledLibraryPath];
        string?[] upscaledLibraryRoots = [library.UpscaledLibraryPath];
        FilteredImage[] libraryFilters = library.FilteredImages.ToArray();
        IReadOnlyList<PreparedPerceptualFilter> perceptualFilters =
            ImageFilterMatchPolicy.PreparePerceptualFilters(libraryFilters);
        var libraryFilterSet = new HashSet<FilteredImage>(
            libraryFilters,
            ReferenceEqualityComparer.Instance
        );
        var originalsWorkspace = new LibraryIndexWorkspace();
        LibraryRootSet originalsRoots = LibraryRootSet.Create(libraryRoots);

        SemaphoreSlim? sharedContextLoaderGate = dbContextFactory is null
            ? new SemaphoreSlim(1, 1)
            : null;
        async Task<OriginalArchiveIndex> LoadFreshOriginalsAsync(CancellationToken loaderToken)
        {
            if (dbContextFactory is not null)
            {
                await using ApplicationDbContext loaderContext =
                    await dbContextFactory.CreateDbContextAsync(loaderToken);
                return await OriginalArchiveIndex.LoadForLibraryAsync(
                    loaderContext,
                    library,
                    loaderToken
                );
            }

            await sharedContextLoaderGate!.WaitAsync(loaderToken);
            try
            {
                return await OriginalArchiveIndex.LoadForLibraryAsync(
                    dbContext,
                    library,
                    loaderToken
                );
            }
            finally
            {
                sharedContextLoaderGate.Release();
            }
        }

        // Read-only projected load of ChapterPages for the entire library so discovery is strictly
        // DB-only: unhashed chapters and non-matching chapters never open their CBZ archives.
        Dictionary<int, List<ChapterPageHashProjection>> pagesByChapter;
        if (dbContextFactory is not null)
        {
            await using ApplicationDbContext hashContext =
                await dbContextFactory.CreateDbContextAsync(cancellationToken);
            pagesByChapter = await LoadChapterPageHashesAsync(
                hashContext,
                LibraryId,
                cancellationToken
            );
        }
        else
        {
            pagesByChapter = await LoadChapterPageHashesAsync(
                dbContext,
                LibraryId,
                cancellationToken
            );
        }

        // Dense screening only runs when the library has at least one usable dense filter
        // descriptor (Original provenance, supported version, non-Empty); otherwise no extra query
        // touches the ChapterPages table at all.
        IReadOnlyList<PreparedCoarseFilter> denseCoarseFilters =
            DenseImageMatchPolicy.PrepareUsableCoarseFilters(libraryFilters);
        DenseCoarseScreenResult? denseScreen = null;
        if (denseCoarseFilters.Count > 0)
        {
            if (dbContextFactory is not null)
            {
                await using ApplicationDbContext denseContext =
                    await dbContextFactory.CreateDbContextAsync(cancellationToken);
                denseScreen = await LoadDenseCandidatePageIdsAsync(
                    denseContext,
                    LibraryId,
                    denseCoarseFilters,
                    logger,
                    cancellationToken
                );
            }
            else
            {
                denseScreen = await LoadDenseCandidatePageIdsAsync(
                    dbContext,
                    LibraryId,
                    denseCoarseFilters,
                    logger,
                    cancellationToken
                );
            }
        }

        var filterMatchCounts = new ConcurrentDictionary<FilteredImage, int>(
            ReferenceEqualityComparer.Instance
        );

        ParallelOptions parallelOptions = new()
        {
            CancellationToken = cancellationToken,
            MaxDegreeOfParallelism = ResolveChapterConcurrency(Environment.ProcessorCount),
        };
        const int maxLeaseRetries = 3;
        TaskExecutionScope? executionScope = TaskExecutionContext.Current;
        List<Chapter> pendingChapters = chapters;

        for (int attempt = 0; attempt <= maxLeaseRetries && pendingChapters.Count > 0; attempt++)
        {
            if (attempt > 0)
            {
                logger.LogInformation(
                    "Retrying {DeferredCount} deferred chapter(s) for image filter application in library {LibraryName} (pass {Pass}/{MaxPasses})",
                    pendingChapters.Count,
                    library.Name,
                    attempt,
                    maxLeaseRetries
                );
                await Task.Delay(TimeSpan.FromMilliseconds(250 * attempt), cancellationToken);
            }

            var deferredChapters = new ConcurrentBag<Chapter>();
            await Parallel.ForEachAsync(pendingChapters, parallelOptions, async (chapter, token) =>
            {
                IDisposable? chapterLease = null;
                if (executionScope is not null)
                {
                    chapterLease = await executionScope.TryAcquireDynamicLeaseAsync(
                        [TaskLockRequest.Chapter(chapter.Id, TaskLockMode.Exclusive)],
                        token
                    );
                    if (chapterLease is null)
                    {
                        if (attempt < maxLeaseRetries)
                        {
                            deferredChapters.Add(chapter);
                        }
                        else
                        {
                            logger.LogWarning(
                                "Skipping chapter {ChapterFile} (ID {ChapterId}) in library {LibraryName}: dynamic lease remained busy after {MaxRetries} retries",
                                chapter.FileName,
                                chapter.Id,
                                library.Name,
                                maxLeaseRetries
                            );
                        }

                        return;
                    }
                }

                using (chapterLease)
                    try
                    {
                        string originalPath = chapter.NotUpscaledFullPath;
                        string? upscaledPath = null;

                        if (
                            chapter.IsUpscaled && !string.IsNullOrEmpty(library.UpscaledLibraryPath)
                        )
                        {
                            upscaledPath = chapter.UpscaledFullPath;
                            if (!File.Exists(upscaledPath))
                            {
                                upscaledPath = null;
                            }
                        }

                        if (
                            !pagesByChapter.TryGetValue(
                                chapter.Id,
                                out List<ChapterPageHashProjection>? chapterPages
                            )
                            || chapterPages.Count == 0
                            || chapterPages.Any(p =>
                                (!p.PerceptualHash.HasValue || p.ContentHash is null)
                                && !p.ErrorKind.HasValue
                            )
                        )
                        {
                            logger.LogDebug(
                                "Skipping chapter {ChapterFile} (ID {ChapterId}): ChapterPage hashes are incomplete; run library integrity check to index it",
                                chapter.FileName,
                                chapter.Id
                            );
                        }
                        else
                        {
                            HashSet<int>? knownEmptyPageIds = null;
                            denseScreen?.EmptyPageIdsByChapter.TryGetValue(
                                chapter.Id,
                                out knownEmptyPageIds
                            );
                            List<int> matchedPageIds = FindMatchedPageIds(
                                chapterPages,
                                libraryFilters,
                                logger,
                                knownEmptyPageIds,
                                perceptualFilters
                            );
                            if (
                                denseScreen is not null
                                && denseScreen.CandidatePageIdsByChapter.TryGetValue(
                                    chapter.Id,
                                    out HashSet<int>? denseCandidateIds
                                )
                                && denseCandidateIds.Count > 0
                            )
                            {
                                matchedPageIds = MergeMatchedPageIds(
                                    chapterPages,
                                    matchedPageIds,
                                    denseCandidateIds
                                );
                            }

                            if (matchedPageIds.Count == 0)
                            {
                                int brokenPageCount = chapterPages.Count(p => p.ErrorKind.HasValue);
                                logger.LogDebug(
                                    "Skipping chapter {ChapterFile} (ID {ChapterId}): all {PageCount} indexed pages had no filter match ({BrokenCount} skipped due to recorded page errors)",
                                    chapter.FileName,
                                    chapter.Id,
                                    chapterPages.Count,
                                    brokenPageCount
                                );
                            }
                            else if (File.Exists(originalPath))
                            {
                                var mutationScope = new ImageFilterLibraryMutationScope
                                {
                                    LibraryRoots = libraryRoots,
                                    OriginalLibraryRoots = originalLibraryRoots,
                                    UpscaledLibraryRoots = upscaledLibraryRoots,
                                    FreshOriginalsLoader = LoadFreshOriginalsAsync,
                                    OriginalsWorkspace = originalsWorkspace,
                                    OriginalsWorkspaceSlot = OriginalsWorkspaceSlot,
                                    OriginalsWorkspaceRoots = originalsRoots,
                                    OwnerChapterId = chapter.Id,
                                };
                                var result = await imageFilterService.ApplyFiltersToChapterAsync(
                                    originalPath,
                                    upscaledPath,
                                    libraryFilters,
                                    mutationScope,
                                    token
                                );

                                if (result.ErrorMessages.Count > 0)
                                {
                                    logger.LogWarning(
                                        "Image filter application for chapter {ChapterFile} reported errors: {Errors}",
                                        chapter.FileName,
                                        string.Join("; ", result.ErrorMessages)
                                    );
                                }

                                bool onlyDecodeErrors =
                                    result.ErrorMessages.Count == result.DecodeErrorMessages.Count;
                                if (onlyDecodeErrors && result.FilteredCount > 0)
                                {
                                    // Delete rows for the entries the scan actually removed, never
                                    // blindly for coarse-screen candidates: a coarse false positive
                                    // must not delete a different page's row.
                                    List<int> pageIdsToDelete = ResolveRemovedPageIds(
                                        chapterPages,
                                        result,
                                        matchedPageIds
                                    );

                                    if (pageIdsToDelete.Count > 0)
                                    {
                                        await DeleteChapterPagesAsync(
                                            dbContextFactory,
                                            dbContext,
                                            sharedContextLoaderGate,
                                            pageIdsToDelete,
                                            token
                                        );
                                    }
                                }

                                Interlocked.Add(ref filteredImages, result.FilteredCount);
                                foreach (
                                    (FilteredImage filter, int count) in result.FilterMatchCounts
                                )
                                {
                                    if (count > 0 && libraryFilterSet.Contains(filter))
                                    {
                                        filterMatchCounts.AddOrUpdate(
                                            filter,
                                            count,
                                            (_, existing) => existing + count
                                        );
                                    }
                                }

                                if (result.FilteredCount > 0)
                                {
                                    var message =
                                        upscaledPath != null
                                            ? $"Filtered {result.FilteredCount} images from chapter {chapter.FileName} (both original and upscaled)"
                                            : $"Filtered {result.FilteredCount} images from original chapter {chapter.FileName}";
                                    logger.LogInformation(message);
                                }
                            }
                            else
                            {
                                logger.LogWarning(
                                    "Original chapter file not found: {OriginalPath}",
                                    originalPath
                                );
                            }
                        }

                        int currentCount = Interlocked.Increment(ref processedChapters);
                        lock (Progress)
                        {
                            Progress.Current = currentCount;
                        }

                        if (currentCount % 10 == 0)
                        {
                            logger.LogInformation(
                                "Progress: {ProcessedChapters}/{TotalChapters} chapters processed, {FilteredImages} images filtered",
                                currentCount,
                                totalChapters,
                                filteredImages
                            );
                        }
                    }
                    catch (OperationCanceledException)
                        when (token.IsCancellationRequested
                            || cancellationToken.IsCancellationRequested
                        )
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        logger.LogError(
                            ex,
                            "Error processing chapter {ChapterFile}",
                            chapter.FileName
                        );
                    }
            });

            pendingChapters = deferredChapters.ToList();
        }

        foreach ((FilteredImage filter, int count) in filterMatchCounts)
        {
            if (libraryFilterSet.Contains(filter))
            {
                filter.OccurrenceCount += count;
            }
        }

        foreach (var filteredImage in library.FilteredImages.Where(f => f.OccurrenceCount > 0))
        {
            filteredImage.LastMatchedAt = DateTime.UtcNow;
        }

        await dbContext.SaveChangesAsync(cancellationToken);

        logger.LogInformation(
            "Completed image filter application for library {LibraryName}. "
                + "Processed {ProcessedChapters} chapters, filtered {FilteredImages} images total",
            library.Name,
            processedChapters,
            filteredImages
        );

        Progress.Current = processedChapters;
    }

    /// <summary>
    /// Bounds the number of concurrent chapter filter workers: the library gate serializes the
    /// destructive rewrites regardless, so extra workers beyond a small fixed bound only add
    /// parallel archive-scan pressure.
    /// </summary>
    internal static int ResolveChapterConcurrency(int processorCount) =>
        Math.Clamp(processorCount, 1, MaxChapterConcurrency);

    internal readonly record struct ChapterPageHashProjection(
        int Id,
        int ChapterId,
        string? EntryName,
        ulong? PerceptualHash,
        string? ContentHash,
        ChapterPageErrorKind? ErrorKind = null,
        int PageIndex = 0
    );

    private static async Task<
        Dictionary<int, List<ChapterPageHashProjection>>
    > LoadChapterPageHashesAsync(
        ApplicationDbContext dbContext,
        int libraryId,
        CancellationToken cancellationToken
    )
    {
        var rows = await dbContext
            .ChapterPages.AsNoTracking()
            .Where(p => p.Chapter.Manga.LibraryId == libraryId)
            .Select(p => new ChapterPageHashProjection(
                p.Id,
                p.ChapterId,
                p.EntryName,
                p.PerceptualHash,
                p.ContentHash,
                p.ErrorKind,
                p.PageIndex
            ))
            .ToListAsync(cancellationToken);

        return rows.GroupBy(r => r.ChapterId).ToDictionary(g => g.Key, g => g.ToList());
    }

    internal static List<int> FindMatchedPageIds(
        IReadOnlyCollection<ChapterPageHashProjection> chapterPages,
        IReadOnlyCollection<FilteredImage> filters,
        ILogger? logger = null,
        IReadOnlySet<int>? knownEmptyPageIds = null,
        IReadOnlyList<PreparedPerceptualFilter>? preparedFilters = null
    )
    {
        preparedFilters ??= ImageFilterMatchPolicy.PreparePerceptualFilters(filters);
        var matched = new List<int>();
        foreach (ChapterPageHashProjection page in chapterPages)
        {
            bool isMatch = false;
            if (page.ContentHash is not null)
            {
                foreach (FilteredImage filter in filters)
                {
                    if (
                        string.Equals(
                            page.ContentHash,
                            filter.ContentHash,
                            StringComparison.Ordinal
                        )
                    )
                    {
                        isMatch = true;
                        break;
                    }
                }
            }

            if (
                !isMatch
                && page.PerceptualHash.HasValue
                && !(knownEmptyPageIds?.Contains(page.Id) ?? false)
            )
            {
                ulong pageHash = page.PerceptualHash.Value;
                bool pageHashUsable = ImageFilterMatchPolicy.IsUsablePerceptualHash(pageHash);
                foreach (PreparedPerceptualFilter prepared in preparedFilters)
                {
                    FilteredImage filter = prepared.Filter;
                    if (
                        ImageFilterMatchPolicy.TryMatchPerceptualHash(
                            pageHash,
                            prepared,
                            out int distance
                        )
                    )
                    {
                        if (logger is not null && logger.IsEnabled(LogLevel.Debug))
                        {
                            logger.LogDebug(
                                "Found perceptual hash match for chapter page {PageId} ({EntryName}) against filter {FilterFileName}: distance={Distance}",
                                page.Id,
                                page.EntryName,
                                filter.OriginalFileName,
                                distance
                            );
                        }
                        isMatch = true;
                        break;
                    }

                    if (prepared.FilterHash is not ulong filterHash)
                    {
                        continue;
                    }

                    if (
                        filter.PerceptualHashProvenance == PerceptualHashProvenance.ThumbnailDerived
                    )
                    {
                        if (logger is not null && logger.IsEnabled(LogLevel.Debug))
                        {
                            logger.LogDebug(
                                "Skipping perceptual hash match for chapter page {PageId} ({EntryName}) against filter {FilterFileName}: hash was derived from the lossy thumbnail (provenance={Provenance})",
                                page.Id,
                                page.EntryName,
                                filter.OriginalFileName,
                                filter.PerceptualHashProvenance
                            );
                        }
                        continue;
                    }

                    if (!pageHashUsable || !prepared.IsHashUsable)
                    {
                        if (logger is not null && logger.IsEnabled(LogLevel.Debug))
                        {
                            logger.LogDebug(
                                "Skipping perceptual hash match for chapter page {PageId} ({EntryName}) against filter {FilterFileName}: degenerate hash (pagePopcount={PagePopcount}, filterPopcount={FilterPopcount})",
                                page.Id,
                                page.EntryName,
                                filter.OriginalFileName,
                                System.Numerics.BitOperations.PopCount(pageHash),
                                System.Numerics.BitOperations.PopCount(filterHash)
                            );
                        }
                    }
                }
            }

            if (isMatch)
            {
                matched.Add(page.Id);
            }
        }

        return matched;
    }

    /// <summary>
    /// Unions hash-matched and dense-candidate page ids in the chapter's page order without
    /// duplicates so the candidate list stays deterministic.
    /// </summary>
    internal static List<int> MergeMatchedPageIds(
        IReadOnlyCollection<ChapterPageHashProjection> chapterPages,
        IReadOnlyCollection<int> hashMatchedPageIds,
        IReadOnlyCollection<int> denseCandidatePageIds
    )
    {
        var orderedCandidates = new HashSet<int>(hashMatchedPageIds);
        orderedCandidates.UnionWith(denseCandidatePageIds);
        var merged = new List<int>(orderedCandidates.Count);
        foreach (ChapterPageHashProjection page in chapterPages)
        {
            if (orderedCandidates.Contains(page.Id))
            {
                merged.Add(page.Id);
            }
        }

        return merged;
    }

    /// <summary>
    /// Maps the entries actually removed from the original archive (<see
    /// cref="ImageFilterResult.RemovedImageNames" />) to their <see cref="ChapterPage" /> ids.
    /// Fails closed (returns no ids) when nothing was removed or the removed-name list is empty,
    /// because the coarse-screen candidate list is only a proposal and must never be deleted on
    /// its own. Removed names are matched with multiplicity and in page order, so duplicate entry
    /// names delete at most as many rows as were actually removed (the lowest PageIndex/Id rows).
    /// Any removed occurrences still unmapped may map onto unnamed candidate rows (legacy rows
    /// without an EntryName), ordered by PageIndex then Id, capped at the remaining count; named
    /// rows are never deleted for a matched-but-missing name.
    /// </summary>
    internal static List<int> ResolveRemovedPageIds(
        IReadOnlyCollection<ChapterPageHashProjection> chapterPages,
        ImageFilterResult result,
        IReadOnlyCollection<int> candidateMatchedPageIds
    )
    {
        if (result.FilteredCount == 0 || result.RemovedImageNames.Count == 0)
        {
            return [];
        }

        var removedCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (string name in result.RemovedImageNames)
        {
            string normalized = name.Replace('\\', '/');
            removedCounts[normalized] = removedCounts.GetValueOrDefault(normalized) + 1;
        }

        var rowsByName = new Dictionary<string, List<ChapterPageHashProjection>>(
            StringComparer.Ordinal
        );
        foreach (ChapterPageHashProjection page in chapterPages)
        {
            if (page.EntryName is null)
            {
                continue;
            }

            string normalized = page.EntryName.Replace('\\', '/');
            if (!rowsByName.TryGetValue(normalized, out List<ChapterPageHashProjection>? rows))
            {
                rows = [];
                rowsByName[normalized] = rows;
            }

            rows.Add(page);
        }

        var mapped = new List<int>();
        int unmappedRemovals = 0;
        foreach ((string name, int removedCount) in removedCounts)
        {
            if (!rowsByName.TryGetValue(name, out List<ChapterPageHashProjection>? rows))
            {
                unmappedRemovals += removedCount;
                continue;
            }

            foreach (
                ChapterPageHashProjection row in rows.OrderBy(p => p.PageIndex)
                    .ThenBy(p => p.Id)
                    .Take(removedCount)
            )
            {
                mapped.Add(row.Id);
            }

            if (removedCount > rows.Count)
            {
                unmappedRemovals += removedCount - rows.Count;
            }
        }

        if (unmappedRemovals > 0)
        {
            // Legacy rows without EntryName cannot be mapped by name; restrict the fallback to
            // unnamed candidate rows and cap it at the number of removed occurrences still
            // unaccounted for.
            var candidates = new HashSet<int>(candidateMatchedPageIds);
            mapped.AddRange(
                chapterPages
                    .Where(p => p.EntryName is null && candidates.Contains(p.Id))
                    .OrderBy(p => p.PageIndex)
                    .ThenBy(p => p.Id)
                    .Take(unmappedRemovals)
                    .Select(p => p.Id)
            );
        }

        return mapped;
    }

    /// <summary>Screen result of the coarse dense fast path, keyed by chapter id.</summary>
    /// <param name="CandidatePageIdsByChapter">Pages selected as coarse candidates for scanning.</param>
    /// <param name="EmptyPageIdsByChapter">
    /// Pages whose stored coarse descriptor class is <see cref="DenseImageClass.Empty" />; their
    /// pHash matches are rejected in the fast path too because blank pages are exact-MD5 only.
    /// </param>
    internal sealed record DenseCoarseScreenResult(
        Dictionary<int, HashSet<int>> CandidatePageIdsByChapter,
        Dictionary<int, HashSet<int>> EmptyPageIdsByChapter
    );

    /// <summary>
    /// Streams the library's ChapterPages in keyset batches (by ascending Id) and returns the
    /// chapter-id to page-id map of coarse dense candidates and Empty-class pages. Only the Id,
    /// ChapterId, CoarseDescriptor and ErrorKind columns are projected so the whole-library hash
    /// projection never carries the descriptor blob. Rows with a null descriptor stay in the
    /// stream so healthy rows missing one (ErrorKind is null) are counted in the same single pass
    /// and reported in one warning after it; rows with a null descriptor are skipped without
    /// screening and ErrorKind rows are not counted as missing. Non-null rows are screened in
    /// parallel per batch and merged deterministically in ascending Id order: unsupported/corrupt
    /// descriptors are skipped, LowInk pages fail open as candidates, Empty pages never become
    /// candidates, and other classes use the coarse NCC16 gate.
    /// </summary>
    internal static async Task<DenseCoarseScreenResult> LoadDenseCandidatePageIdsAsync(
        ApplicationDbContext dbContext,
        int libraryId,
        IReadOnlyList<PreparedCoarseFilter> denseFilters,
        ILogger logger,
        CancellationToken cancellationToken
    )
    {
        var candidatesByChapter = new Dictionary<int, HashSet<int>>();
        var emptyPagesByChapter = new Dictionary<int, HashSet<int>>();
        var screenResult = new DenseCoarseScreenResult(candidatesByChapter, emptyPagesByChapter);
        if (denseFilters.Count == 0)
        {
            return screenResult;
        }

        // Broken (error-kind) pages legitimately have no descriptor and are excluded from indexing
        // completeness checks, so they must not inflate the missing-descriptor warning. The count
        // is folded into the single keyset pass below instead of costing a whole-library CountAsync.
        int missingCoarseCount = 0;
        ParallelOptions parallelOptions = new()
        {
            CancellationToken = cancellationToken,
            MaxDegreeOfParallelism = ResolveChapterConcurrency(Environment.ProcessorCount),
        };

        int lastId = 0;
        while (true)
        {
            var batch = await dbContext
                .ChapterPages.AsNoTracking()
                .Where(p => p.Chapter.Manga.LibraryId == libraryId && p.Id > lastId)
                .OrderBy(p => p.Id)
                .Select(p => new
                {
                    p.Id,
                    p.ChapterId,
                    p.CoarseDescriptor,
                    p.ErrorKind,
                })
                .Take(DenseScreenBatchSize)
                .ToListAsync(cancellationToken);

            if (batch.Count == 0)
            {
                break;
            }

            // Per-row screen state: 0 = skipped (null/unreadable descriptor), 1 = Empty page,
            // 2 = coarse candidate. The whole batch is in memory, so rows can be screened in
            // parallel without touching the DbContext; the dictionaries are merged sequentially.
            int count = batch.Count;
            byte[] states = new byte[count];
            Parallel.For(0, count, parallelOptions, index =>
            {
                var row = batch[index];
                if (row.CoarseDescriptor is null)
                {
                    return;
                }

                ReadOnlySpan<byte> blob = row.CoarseDescriptor;
                if (!CoarseDescriptorCodec.TryReadHeader(blob, out DenseImageClass pageClass))
                {
                    logger.LogDebug(
                        "Skipping chapter page {PageId}: unsupported or corrupt coarse dense descriptor.",
                        row.Id
                    );
                    return;
                }

                if (pageClass == DenseImageClass.Empty)
                {
                    states[index] = 1;
                    return;
                }

                ReadOnlySpan<byte> grid16 = blob.Slice(
                    CoarseDescriptorCodec.HeaderLength,
                    CoarseDescriptorCodec.Grid16Length
                );
                ByteGridStats pageStats = DenseImageMetrics.ComputeByteStats(grid16);
                foreach (PreparedCoarseFilter filter in denseFilters)
                {
                    if (
                        DenseImageMatchPolicy.IsCoarseCandidate(
                            pageClass,
                            grid16,
                            pageStats,
                            filter.Class,
                            filter.Coarse16Normalized,
                            out _
                        )
                    )
                    {
                        states[index] = 2;
                        return;
                    }
                }
            });

            for (int index = 0; index < count; index++)
            {
                var row = batch[index];
                lastId = row.Id;
                if (row.CoarseDescriptor is null)
                {
                    if (row.ErrorKind is null)
                    {
                        missingCoarseCount++;
                    }

                    continue;
                }

                byte state = states[index];
                if (state == 1)
                {
                    if (
                        !emptyPagesByChapter.TryGetValue(
                            row.ChapterId,
                            out HashSet<int>? chapterEmptyIds
                        )
                    )
                    {
                        chapterEmptyIds = [];
                        emptyPagesByChapter[row.ChapterId] = chapterEmptyIds;
                    }

                    chapterEmptyIds.Add(row.Id);
                }
                else if (state == 2)
                {
                    if (
                        !candidatesByChapter.TryGetValue(
                            row.ChapterId,
                            out HashSet<int>? chapterCandidateIds
                        )
                    )
                    {
                        chapterCandidateIds = [];
                        candidatesByChapter[row.ChapterId] = chapterCandidateIds;
                    }

                    chapterCandidateIds.Add(row.Id);
                }
            }
        }

        if (missingCoarseCount > 0)
        {
            logger.LogWarning(
                "{MissingCount} indexed chapter pages have no coarse dense descriptor; run the library integrity scan/re-index to enable dense filter screening for them ({DenseFilterCount} usable dense filters are configured)",
                missingCoarseCount,
                denseFilters.Count
            );
        }

        return screenResult;
    }

    private static async Task DeleteChapterPagesAsync(
        IDbContextFactory<ApplicationDbContext>? dbContextFactory,
        ApplicationDbContext fallbackContext,
        SemaphoreSlim? sharedContextGate,
        IReadOnlyCollection<int> pageIds,
        CancellationToken cancellationToken
    )
    {
        if (pageIds.Count == 0)
        {
            return;
        }

        if (dbContextFactory is not null)
        {
            await using ApplicationDbContext writeContext =
                await dbContextFactory.CreateDbContextAsync(cancellationToken);
            await writeContext
                .ChapterPages.Where(p => pageIds.Contains(p.Id))
                .ExecuteDeleteAsync(cancellationToken);
            return;
        }

        await sharedContextGate!.WaitAsync(cancellationToken);
        try
        {
            await fallbackContext
                .ChapterPages.Where(p => pageIds.Contains(p.Id))
                .ExecuteDeleteAsync(cancellationToken);
        }
        finally
        {
            sharedContextGate.Release();
        }
    }
}
