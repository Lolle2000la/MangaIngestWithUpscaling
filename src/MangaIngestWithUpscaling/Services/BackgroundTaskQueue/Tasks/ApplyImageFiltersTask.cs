using System.Collections.Concurrent;
using System.IO.Compression;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling;
using MangaIngestWithUpscaling.Services.ImageFiltering;
using MangaIngestWithUpscaling.Shared.Helpers;
using Microsoft.EntityFrameworkCore;
using ChapterPage = MangaIngestWithUpscaling.Data.LibraryManagement.ChapterPage;

namespace MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;

/// <summary>
/// Background task to retroactively apply image filters to existing chapters in a library.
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

        // Get all chapters in the library. No-tracking with the full Manga -> Library include
        // materializes immutable path/id snapshots for the workers without dependency on EF
        // relationship fixup or tracked instances on worker threads.
        var chaptersQuery = dbContext
            .Chapters.AsNoTracking()
            .Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .Where(c => c.Manga.LibraryId == LibraryId);

        var totalChapters = await chaptersQuery.CountAsync(cancellationToken);
        logger.LogInformation("Found {TotalChapters} chapters to process", totalChapters);

        // Initialize progress reporting (units: chapters)
        // Progress.ProgressUnit = "chapters";
        Progress.Total = totalChapters;
        Progress.Current = 0;
        // Progress.StatusMessage =
        //     totalChapters == 0
        //         ? "No chapters to process"
        //         : $"Processing 0/{totalChapters} chapters";

        int processedChapters = 0;
        int filteredImages = 0;

        // Materialize before the parallel loop: enumerating an EF async stream while the loop body
        // runs concurrently uses the same DbContext from several threads, which EF forbids.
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

        // Without a factory, serialize loader calls on the task's scoped context: the EF context is
        // not thread-safe, and parallel chapter workers (or a future held-batch path) can call the
        // loader concurrently.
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

        bool hasMd5OnlyFilters = libraryFilters.Any(f => !f.PerceptualHash.HasValue);
        ulong[] filterHashes = libraryFilters
            .Where(f => f.PerceptualHash.HasValue)
            .Select(f => f.PerceptualHash!.Value)
            .ToArray();

        // Read-only projected load of ChapterPages for the entire library so fully-hashed chapters
        // with no matching pHash can be skipped without opening their CBZ archive.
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

        // Aggregated on worker completion, applied to the tracked entities on the main thread below.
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
                        // Build paths for original and upscaled chapters
                        string originalPath = chapter.NotUpscaledFullPath;
                        string? upscaledPath = null;

                        if (
                            chapter.IsUpscaled && !string.IsNullOrEmpty(library.UpscaledLibraryPath)
                        )
                        {
                            upscaledPath = chapter.UpscaledFullPath;
                            if (!File.Exists(upscaledPath))
                            {
                                upscaledPath = null; // Don't pass invalid path
                            }
                        }

                        // Apply filters to both original and upscaled using the new optimized method.
                        // The mutation scope routes each destructive rewrite through the library mutation
                        // gate and validates a fresh complete versioned original archive index under that
                        // gate. Sessions take the shared library gate per chapter, so parallel chapter
                        // workers serialize without holding the gate across the read-only scan pass. The
                        // operation workspace reuses one settled snapshot per library across chapters:
                        // each chapter still acquires its own batch, marks and publishes exactly one
                        // mutation version.
                        if (
                            !hasMd5OnlyFilters
                            && filterHashes.Length > 0
                            && pagesByChapter.TryGetValue(
                                chapter.Id,
                                out List<ChapterPageHashProjection>? chapterPages
                            )
                            && ShouldSkipChapterByPerceptualHash(
                                chapterPages,
                                filterHashes,
                                imageFilterService
                            )
                        )
                        {
                            logger.LogDebug(
                                "Skipping chapter {ChapterFile} (ID {ChapterId}): all {PageCount} pages have perceptual hashes with no filter match",
                                chapter.FileName,
                                chapter.Id,
                                chapterPages.Count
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

                            // Persist computed perceptual hashes for unhashed chapters so the next
                            // run can take the fast path without opening the CBZ.
                            bool needsHashes =
                                !pagesByChapter.TryGetValue(
                                    chapter.Id,
                                    out List<ChapterPageHashProjection>? existingPages
                                )
                                || existingPages.Count == 0
                                || existingPages.Any(p => !p.PerceptualHash.HasValue);
                            if (
                                needsHashes
                                && result.ErrorMessages.Count == 0
                                && File.Exists(originalPath)
                            )
                            {
                                await PersistChapterPageHashesAsync(
                                    dbContextFactory,
                                    dbContext,
                                    sharedContextLoaderGate,
                                    chapter.Id,
                                    originalPath,
                                    imageFilterService,
                                    token
                                );
                            }

                            // Atomically increment the total filtered images and aggregate per-filter match
                            // counts; the shared filter entities are only mutated on the main thread below.
                            Interlocked.Add(ref filteredImages, result.FilteredCount);
                            foreach ((FilteredImage filter, int count) in result.FilterMatchCounts)
                            {
                                if (count > 0 && libraryFilterSet.Contains(filter))
                                {
                                    filterMatchCounts.AddOrUpdate(filter, count, (_, existing) =>
                                        existing + count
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

                        // Use Interlocked for thread-safe increment of processed chapters
                        int currentCount = Interlocked.Increment(ref processedChapters);

                        // Use a lock to update the progress object
                        lock (Progress)
                        {
                            Progress.Current = currentCount;
                            // Progress.StatusMessage = $"Processed: {chapter.FileName}";
                        }

                        if (currentCount % 10 == 0)
                        {
                            logger.LogInformation(
                                "Progress: {ProcessedChapters}/{TotalChapters} chapters processed, {FilteredImages} images filtered",
                                currentCount,
                                filteredImages,
                                totalChapters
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

        // Apply aggregated occurrence counts to the tracked filters on the main thread.
        foreach ((FilteredImage filter, int count) in filterMatchCounts)
        {
            if (libraryFilterSet.Contains(filter))
            {
                filter.OccurrenceCount += count;
            }
        }

        // Update last matched timestamps for filtered images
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

        // Final progress update
        Progress.Current = processedChapters;
        // Progress.StatusMessage =
        //     $"Completed: {processedChapters}/{totalChapters} chapters | Filtered images total: {filteredImages}";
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
        ulong? PerceptualHash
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
                p.PerceptualHash
            ))
            .ToListAsync(cancellationToken);

        return rows.GroupBy(r => r.ChapterId).ToDictionary(g => g.Key, g => g.ToList());
    }

    internal static bool ShouldSkipChapterByPerceptualHash(
        IReadOnlyCollection<ChapterPageHashProjection> chapterPages,
        IReadOnlyCollection<ulong> filterHashes,
        IImageFilterService imageFilterService
    )
    {
        if (chapterPages.Count == 0 || filterHashes.Count == 0)
        {
            return false;
        }

        foreach (ChapterPageHashProjection page in chapterPages)
        {
            if (!page.PerceptualHash.HasValue)
            {
                return false;
            }

            ulong pageHash = page.PerceptualHash.Value;
            foreach (ulong filterHash in filterHashes)
            {
                if (
                    imageFilterService.CalculateImageSimilarity(pageHash, filterHash)
                    >= ImageFilterService.MinSimilarityPercentage
                )
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static async Task PersistChapterPageHashesAsync(
        IDbContextFactory<ApplicationDbContext>? dbContextFactory,
        ApplicationDbContext fallbackContext,
        SemaphoreSlim? sharedContextGate,
        int chapterId,
        string originalCbzPath,
        IImageFilterService imageFilterService,
        CancellationToken cancellationToken
    )
    {
        var computed =
            new List<(
                int PageIndex,
                string EntryName,
                ulong PerceptualHash,
                long FileSizeBytes,
                string? Format
            )>();
        using (ZipArchive archive = ZipFile.OpenRead(originalCbzPath))
        {
            var imageEntries = archive
                .Entries.Where(e =>
                    !string.IsNullOrEmpty(e.Name) && IsSupportedImageExtension(e.FullName)
                )
                .OrderBy(e => e.FullName, StringComparer.OrdinalIgnoreCase)
                .ToList();

            for (int i = 0; i < imageEntries.Count; i++)
            {
                ZipArchiveEntry entry = imageEntries[i];
                using Stream stream = entry.Open();
                using var ms = new MemoryStream();
                await stream.CopyToAsync(ms, cancellationToken);
                ulong hash = imageFilterService.CalculatePerceptualHash(ms.ToArray());
                string ext = Path.GetExtension(entry.FullName).TrimStart('.').ToLowerInvariant();
                computed.Add(
                    (
                        i,
                        entry.FullName.Replace('\\', '/'),
                        hash,
                        entry.Length,
                        string.IsNullOrEmpty(ext) ? null : ext
                    )
                );
            }
        }

        if (computed.Count == 0)
        {
            return;
        }

        async Task SaveAsync(ApplicationDbContext ctx)
        {
            Dictionary<int, ChapterPage> existingByIndex = await ctx
                .ChapterPages.Where(p => p.ChapterId == chapterId)
                .ToDictionaryAsync(p => p.PageIndex, cancellationToken);

            foreach (var item in computed)
            {
                if (!existingByIndex.TryGetValue(item.PageIndex, out ChapterPage? page))
                {
                    ctx.ChapterPages.Add(
                        new ChapterPage
                        {
                            ChapterId = chapterId,
                            PageIndex = item.PageIndex,
                            EntryName = item.EntryName,
                            PerceptualHash = item.PerceptualHash,
                            FileSizeBytes = item.FileSizeBytes,
                            Format = item.Format,
                        }
                    );
                }
                else
                {
                    page.EntryName ??= item.EntryName;
                    page.PerceptualHash = item.PerceptualHash;
                    page.FileSizeBytes ??= item.FileSizeBytes;
                    page.Format ??= item.Format;
                }
            }

            await ctx.SaveChangesAsync(cancellationToken);
        }

        if (dbContextFactory is not null)
        {
            await using ApplicationDbContext writeContext =
                await dbContextFactory.CreateDbContextAsync(cancellationToken);
            await SaveAsync(writeContext);
        }
        else
        {
            await sharedContextGate!.WaitAsync(cancellationToken);
            try
            {
                await SaveAsync(fallbackContext);
            }
            finally
            {
                sharedContextGate.Release();
            }
        }
    }

    private static bool IsSupportedImageExtension(string entryName)
    {
        string ext = Path.GetExtension(entryName);
        return ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".png", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".webp", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".avif", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".bmp", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".gif", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".jxl", StringComparison.OrdinalIgnoreCase);
    }
}
