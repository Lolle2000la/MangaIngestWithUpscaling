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
/// pre-indexed <see cref="MangaIngestWithUpscaling.Data.LibraryManagement.ChapterPage" /> hashes.
/// Discovery is strictly DB-only: chapters that are not yet indexed or have zero matching hashes
/// are skipped without opening their CBZ archives.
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
                            List<int> matchedPageIds = FindMatchedPageIds(
                                chapterPages,
                                libraryFilters,
                                logger
                            );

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
                                    List<int> pageIdsToDelete;
                                    if (
                                        result.ErrorMessages.Count == 0
                                        && result.FilteredCount >= matchedPageIds.Count
                                    )
                                    {
                                        pageIdsToDelete = matchedPageIds;
                                    }
                                    else
                                    {
                                        // A sibling broken page failed to decode while healthy
                                        // matched entries were still removed from the CBZ; drop
                                        // only the rows whose normalized entry names were removed.
                                        var removedNames = new HashSet<string>(
                                            result.FilteredImageNames.Select(n =>
                                                n.Replace('\\', '/')
                                            ),
                                            StringComparer.Ordinal
                                        );
                                        pageIdsToDelete = chapterPages
                                            .Where(p =>
                                                p.EntryName is not null
                                                && removedNames.Contains(
                                                    p.EntryName.Replace('\\', '/')
                                                )
                                            )
                                            .Select(p => p.Id)
                                            .ToList();
                                    }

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
        ChapterPageErrorKind? ErrorKind = null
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
                p.ErrorKind
            ))
            .ToListAsync(cancellationToken);

        return rows.GroupBy(r => r.ChapterId).ToDictionary(g => g.Key, g => g.ToList());
    }

    internal static List<int> FindMatchedPageIds(
        IReadOnlyCollection<ChapterPageHashProjection> chapterPages,
        IReadOnlyCollection<FilteredImage> filters,
        ILogger? logger = null
    )
    {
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

            if (!isMatch && page.PerceptualHash.HasValue)
            {
                ulong pageHash = page.PerceptualHash.Value;
                foreach (FilteredImage filter in filters)
                {
                    if (
                        ImageFilterMatchPolicy.TryMatchPerceptualHash(
                            pageHash,
                            filter,
                            out int distance
                        )
                    )
                    {
                        logger?.LogDebug(
                            "Found perceptual hash match for chapter page {PageId} ({EntryName}) against filter {FilterFileName}: distance={Distance}",
                            page.Id,
                            page.EntryName,
                            filter.OriginalFileName,
                            distance
                        );
                        isMatch = true;
                        break;
                    }

                    if (!filter.PerceptualHash.HasValue)
                    {
                        continue;
                    }

                    if (
                        filter.PerceptualHashProvenance == PerceptualHashProvenance.ThumbnailDerived
                    )
                    {
                        logger?.LogDebug(
                            "Skipping perceptual hash match for chapter page {PageId} ({EntryName}) against filter {FilterFileName}: hash was derived from the lossy thumbnail (provenance={Provenance})",
                            page.Id,
                            page.EntryName,
                            filter.OriginalFileName,
                            filter.PerceptualHashProvenance
                        );
                        continue;
                    }

                    ulong filterHash = filter.PerceptualHash.Value;
                    if (
                        !ImageFilterMatchPolicy.IsUsablePerceptualHash(pageHash)
                        || !ImageFilterMatchPolicy.IsUsablePerceptualHash(filterHash)
                    )
                    {
                        logger?.LogDebug(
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

            if (isMatch)
            {
                matched.Add(page.Id);
            }
        }

        return matched;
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
