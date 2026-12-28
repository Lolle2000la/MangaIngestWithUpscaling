using System.IO.Compression;
using AutoRegisterInject;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.Analysis;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.Integrations;
using MangaIngestWithUpscaling.Shared.Constants;
using MangaIngestWithUpscaling.Shared.Data.Analysis;
using MangaIngestWithUpscaling.Shared.Services.Analysis;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using Microsoft.EntityFrameworkCore;
using NetVips;

namespace MangaIngestWithUpscaling.Services.Analysis;

[RegisterScoped]
public class SplitProcessingCoordinator(
    IDbContextFactory<ApplicationDbContext> dbContextFactory,
    ITaskQueue taskQueue,
    IChapterChangedNotifier chapterChangedNotifier,
    IFileSystem fileSystem,
    ILogger<SplitProcessingCoordinator> logger,
    ISplitProcessingStateManager stateManager,
    IServiceProvider? services = null
) : ISplitProcessingCoordinator
{
    private UnifiedTaskScheduler? Scheduler => services?.GetService<UnifiedTaskScheduler>();

    public async Task<bool> ShouldProcessAsync(
        int chapterId,
        StripDetectionMode mode,
        ApplicationDbContext? context = null,
        CancellationToken cancellationToken = default
    )
    {
        if (mode == StripDetectionMode.None)
        {
            return false;
        }

        await using ApplicationDbContext? owned = context is null
            ? await dbContextFactory.CreateDbContextAsync(cancellationToken)
            : null;
        var db = context ?? owned!;
        var state = await db
            .ChapterSplitProcessingStates.AsNoTracking()
            .FirstOrDefaultAsync(s => s.ChapterId == chapterId, cancellationToken);

        // A failure at the current version for the same file is final; without this the three-hour sweep
        // re-enqueues the chapter forever.
        if (await IsSuppressedByRecordedFailureAsync(db, state, chapterId, cancellationToken))
        {
            return false;
        }

        // Process if no state exists or if the detector version is outdated
        if (
            state == null
            || state.LastProcessedDetectorVersion < SplitDetectionService.CURRENT_DETECTOR_VERSION
        )
        {
            // Check if there is already a pending detection task for this chapter
            if (await HasExistingDetectionTaskAsync(db, chapterId, cancellationToken))
            {
                return false;
            }

            // Check if the chapter actually needs splitting based on aspect ratio
            var chapter = await db
                .Chapters.Include(c => c.Manga)
                    .ThenInclude(m => m.Library)
                .FirstOrDefaultAsync(c => c.Id == chapterId, cancellationToken);

            if (chapter != null && File.Exists(chapter.NotUpscaledFullPath))
            {
                if (!HasImplausiblePages(chapter.NotUpscaledFullPath))
                {
                    // No implausible pages found, so we can skip detection
                    await stateManager.SetNoSplitsFoundAsync(
                        chapterId,
                        SplitDetectionService.CURRENT_DETECTOR_VERSION,
                        db,
                        cancellationToken
                    );
                    return false;
                }
            }

            return true;
        }

        return false;
    }

    /// <summary>
    /// True when a recorded failure still applies: the row is <see cref="SplitProcessingStatus.Failed"/>,
    /// it failed at the current detector version, and the file on disk is the one that failed.
    /// </summary>
    /// <remarks>
    /// The file check stops the verdict outliving the bytes: a repaired archive is overwritten in place and
    /// nothing else tracks it. Status is checked too, so the decision does not depend on every status
    /// transition clearing the marker.
    /// </remarks>
    private static async Task<bool> IsSuppressedByRecordedFailureAsync(
        ApplicationDbContext db,
        ChapterSplitProcessingState? state,
        int chapterId,
        CancellationToken cancellationToken
    )
    {
        if (state is not { Status: SplitProcessingStatus.Failed })
        {
            return false;
        }

        if (state.FailedDetectorVersion != SplitDetectionService.CURRENT_DETECTOR_VERSION)
        {
            return false;
        }

        // Identity unconfirmed: run again and re-record.
        if (state.FailedFileSignature is not { } failedSignature)
        {
            return false;
        }

        var chapter = await db
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .FirstOrDefaultAsync(c => c.Id == chapterId, cancellationToken);

        return ChapterFileSignature.TryCapture(chapter?.NotUpscaledFullPath) == failedSignature;
    }

    private bool HasImplausiblePages(string chapterPath)
    {
        try
        {
            using var archive = ZipFile.OpenRead(chapterPath);
            foreach (var entry in archive.Entries)
            {
                if (
                    !ImageConstants.SupportedImageExtensions.Contains(
                        Path.GetExtension(entry.Name).ToLower()
                    )
                )
                    continue;

                using var stream = entry.Open();
                using var ms = new MemoryStream();
                stream.CopyTo(ms);
                ms.Position = 0;

                // Use sequential access for better performance with streams
                using var image = Image.NewFromStream(ms, access: Enums.Access.Sequential);

                // Check aspect ratio: Height / Width > 2.4
                // This suggests a vertical strip (webtoon) that likely needs splitting
                if ((double)image.Height / image.Width > 2.4)
                {
                    return true;
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to check aspect ratio for {Path}", chapterPath);
            // If check fails, assume we should process to be safe
            return true;
        }
        return false;
    }

    public async Task<bool> EnqueueDetectionIfPlausibleAsync(
        int chapterId,
        ApplicationDbContext? context = null,
        CancellationToken cancellationToken = default
    )
    {
        // Serialise the dedupe check and enqueue for one chapter across concurrent callers (the
        // coordinator is scoped, so the gate is process-wide keyed by chapter id). Two callers
        // checking then enqueuing concurrently would otherwise both miss the other's task and
        // enqueue duplicates. Different chapters never contend; cancellation while waiting throws
        // without holding the gate.
        using IDisposable chapterGate = await AcquireDetectionEnqueueGateAsync(
            chapterId,
            cancellationToken
        );
        await using ApplicationDbContext? owned = context is null
            ? await dbContextFactory.CreateDbContextAsync(cancellationToken)
            : null;
        var db = context ?? owned!;
        var chapter = await db
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .FirstOrDefaultAsync(c => c.Id == chapterId, cancellationToken);

        if (chapter == null || !File.Exists(chapter.NotUpscaledFullPath))
        {
            logger.LogWarning(
                "Cannot check plausibility for chapter {ChapterId}: File not found.",
                chapterId
            );
            return false;
        }

        if (!HasImplausiblePages(chapter.NotUpscaledFullPath))
        {
            // Set no splits found and clear any existing findings
            await stateManager.SetNoSplitsFoundAsync(
                chapterId,
                SplitDetectionService.CURRENT_DETECTOR_VERSION,
                db,
                cancellationToken
            );

            // Clear any existing findings since we decided there are none
            var existingFindings = await db
                .StripSplitFindings.Where(f => f.ChapterId == chapterId)
                .ToListAsync(cancellationToken);
            db.StripSplitFindings.RemoveRange(existingFindings);
            await db.SaveChangesAsync(cancellationToken);
            logger.LogInformation(
                "Skipping split detection for {Chapter} as no plausible pages were found.",
                chapter.FileName
            );
            return false;
        }

        if (await HasExistingDetectionTaskAsync(db, chapterId, cancellationToken))
        {
            logger.LogInformation(
                "Split detection is already pending for chapter {ChapterId}; skipping duplicate enqueue.",
                chapterId
            );
            return true;
        }

        await EnqueueDetectionCoreAsync(chapterId, db, cancellationToken);
        return true;
    }

    public async Task EnqueueDetectionAsync(
        int chapterId,
        ApplicationDbContext? context = null,
        CancellationToken cancellationToken = default
    )
    {
        // A direct enqueue (the LibraryIntegrityChecker ShouldProcess-then-Enqueue path) takes the
        // same per-chapter gate and re-checks for a pending task under it, so two callers racing on
        // the same chapter cannot both pass their check and enqueue duplicates.
        using IDisposable chapterGate = await AcquireDetectionEnqueueGateAsync(
            chapterId,
            cancellationToken
        );
        await using ApplicationDbContext? owned = context is null
            ? await dbContextFactory.CreateDbContextAsync(cancellationToken)
            : null;
        var db = context ?? owned!;
        await EnqueueDetectionCoreAsync(chapterId, db, cancellationToken);
    }

    private async Task EnqueueDetectionCoreAsync(
        int chapterId,
        ApplicationDbContext db,
        CancellationToken cancellationToken
    )
    {
        // Callers running in parallel (see LibraryIntegrityChecker) pass their own per-worker
        // context; callers without one get a short-lived factory context above.
        if (await HasExistingDetectionTaskAsync(db, chapterId, cancellationToken))
        {
            logger.LogInformation(
                "Split detection is already pending for chapter {ChapterId}; skipping duplicate enqueue.",
                chapterId
            );
            return;
        }

        logger.LogInformation(
            "Enqueuing split detection for chapter {ChapterId} (Version {Version})",
            chapterId,
            SplitDetectionService.CURRENT_DETECTOR_VERSION
        );

        var chapter = await db
            .Chapters.Include(c => c.Manga)
            .FirstOrDefaultAsync(c => c.Id == chapterId, cancellationToken);

        if (Scheduler is { } scheduler)
        {
            await scheduler.EnqueueSplitPipelineAsync(
                chapterId,
                SplitDetectionService.CURRENT_DETECTOR_VERSION,
                autoApply: false,
                origin: "SplitDetection",
                cancellationToken: cancellationToken
            );
        }
        else if (chapter != null)
        {
            await taskQueue.EnqueueAsync(
                new DetectSplitCandidatesTask(
                    chapter,
                    SplitDetectionService.CURRENT_DETECTOR_VERSION
                )
            );
        }
        else
        {
            await taskQueue.EnqueueAsync(
                new DetectSplitCandidatesTask(
                    chapterId,
                    SplitDetectionService.CURRENT_DETECTOR_VERSION
                )
            );
        }
    }

    public async Task EnqueueDetectionBatchAsync(
        IEnumerable<int> chapterIds,
        ApplicationDbContext? context = null,
        CancellationToken cancellationToken = default
    )
    {
        var ids = chapterIds.ToList();
        if (ids.Count == 0)
            return;

        logger.LogInformation(
            "Enqueuing split detection for {Count} chapters (Version {Version})",
            ids.Count,
            SplitDetectionService.CURRENT_DETECTOR_VERSION
        );

        await using ApplicationDbContext? owned = context is null
            ? await dbContextFactory.CreateDbContextAsync(cancellationToken)
            : null;
        var db = context ?? owned!;
        var chapters = await db
            .Chapters.Include(c => c.Manga)
            .Where(c => ids.Contains(c.Id))
            .ToDictionaryAsync(c => c.Id, cancellationToken);

        foreach (var id in ids)
        {
            using IDisposable chapterGate = await AcquireDetectionEnqueueGateAsync(
                id,
                cancellationToken
            );
            if (await HasExistingDetectionTaskAsync(db, id, cancellationToken))
            {
                logger.LogInformation(
                    "Split detection is already pending for chapter {ChapterId}; skipping duplicate enqueue.",
                    id
                );
                continue;
            }

            if (Scheduler is { } scheduler)
            {
                await scheduler.EnqueueSplitPipelineAsync(
                    id,
                    SplitDetectionService.CURRENT_DETECTOR_VERSION,
                    autoApply: false,
                    origin: "SplitDetection",
                    cancellationToken: cancellationToken
                );
            }
            else if (chapters.TryGetValue(id, out var chapter))
            {
                await taskQueue.EnqueueAsync(
                    new DetectSplitCandidatesTask(
                        chapter,
                        SplitDetectionService.CURRENT_DETECTOR_VERSION
                    )
                );
            }
            else
            {
                await taskQueue.EnqueueAsync(
                    new DetectSplitCandidatesTask(
                        id,
                        SplitDetectionService.CURRENT_DETECTOR_VERSION
                    )
                );
            }
        }
    }

    private sealed class DetectionEnqueueGateEntry
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);
        public int References { get; set; }
    }

    private static readonly object DetectionEnqueueGatesSync = new();
    private static readonly Dictionary<int, DetectionEnqueueGateEntry> DetectionEnqueueGates =
        new();

    internal static int TrackedDetectionEnqueueGateCount
    {
        get
        {
            lock (DetectionEnqueueGatesSync)
            {
                return DetectionEnqueueGates.Count;
            }
        }
    }

    private static async Task<IDisposable> AcquireDetectionEnqueueGateAsync(
        int chapterId,
        CancellationToken cancellationToken
    )
    {
        DetectionEnqueueGateEntry entry;
        lock (DetectionEnqueueGatesSync)
        {
            if (!DetectionEnqueueGates.TryGetValue(chapterId, out entry!))
            {
                entry = new DetectionEnqueueGateEntry();
                DetectionEnqueueGates[chapterId] = entry;
            }

            entry.References++;
        }

        bool waited = false;
        try
        {
            await entry.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            waited = true;
        }
        finally
        {
            if (!waited)
            {
                ReturnDetectionEnqueueGate(chapterId, entry);
            }
        }

        return new DetectionEnqueueGateReleaser(chapterId, entry);
    }

    private static void ReturnDetectionEnqueueGate(int chapterId, DetectionEnqueueGateEntry entry)
    {
        lock (DetectionEnqueueGatesSync)
        {
            entry.References--;
            if (entry.References > 0)
            {
                return;
            }

            if (
                DetectionEnqueueGates.TryGetValue(chapterId, out DetectionEnqueueGateEntry? current)
                && ReferenceEquals(current, entry)
            )
            {
                DetectionEnqueueGates.Remove(chapterId);
                entry.Semaphore.Dispose();
            }
        }
    }

    private sealed class DetectionEnqueueGateReleaser(
        int chapterId,
        DetectionEnqueueGateEntry entry
    ) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                entry.Semaphore.Release();
                ReturnDetectionEnqueueGate(chapterId, entry);
            }
        }
    }

    private static async Task<bool> HasExistingDetectionTaskAsync(
        ApplicationDbContext context,
        int chapterId,
        CancellationToken cancellationToken
    )
    {
        return await PersistedTaskQueries
            .ForTaskTypeAndChapter<DetectSplitCandidatesTask>(
                context,
                chapterId,
                [PersistedTaskStatus.Pending, PersistedTaskStatus.Processing]
            )
            .AnyAsync(cancellationToken);
    }

    public async Task<bool> HasExistingApplyTaskAsync(
        int chapterId,
        ApplicationDbContext? context = null,
        CancellationToken cancellationToken = default
    )
    {
        await using ApplicationDbContext? owned = context is null
            ? await dbContextFactory.CreateDbContextAsync(cancellationToken)
            : null;
        var db = context ?? owned!;
        return await PersistedTaskQueries
            .ForTaskTypeAndChapter<ApplySplitsTask>(
                db,
                chapterId,
                [PersistedTaskStatus.Pending, PersistedTaskStatus.Processing]
            )
            .AnyAsync(cancellationToken);
    }

    public async Task OnSplitsAppliedAsync(
        int chapterId,
        int detectorVersion,
        CancellationToken cancellationToken = default
    )
    {
        await using ApplicationDbContext db = await dbContextFactory.CreateDbContextAsync(
            cancellationToken
        );

        // Update state to Applied
        await stateManager.SetAppliedAsync(chapterId, detectorVersion, db, cancellationToken);

        // Load chapter with all necessary navigation properties for upscale task creation
        // UpscalerProfilePreference is required for EffectiveUpscalerProfile to work correctly
        // Note: We need two separate .Include(c => c.Manga) calls because EF Core requires a new
        // Include statement for each branch when loading nested navigation properties
        var chapter = await db
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
                    .ThenInclude(l => l.UpscalerProfile)
            .Include(c => c.Manga)
                .ThenInclude(m => m.UpscalerProfilePreference)
            .Include(c => c.UpscalerProfile)
            .FirstOrDefaultAsync(c => c.Id == chapterId, cancellationToken);

        if (chapter == null)
            return;

        // Notify change
        await chapterChangedNotifier.Notify(chapter, false);

        // Schedule subsequent tasks
        if (
            chapter.Manga.Library.UpscaleOnIngest
            && chapter.Manga.ShouldUpscale != false
            && chapter.Manga.Library.UpscalerProfileId != null
        )
        {
            if (
                chapter.IsUpscaled
                || (
                    chapter.UpscaledFullPath != null
                    && fileSystem.FileExists(chapter.UpscaledFullPath)
                )
            )
            {
                var repairTask = new RepairUpscaleTask(chapter);
                if (Scheduler is { } scheduler)
                {
                    await scheduler.EnqueueRepairJobAsync(
                        repairTask.ChapterId,
                        repairTask.UpscalerProfileId,
                        repairTask.FriendlyEntryName,
                        origin: "SplitsApplied",
                        cancellationToken: cancellationToken
                    );
                }
                else
                {
                    await taskQueue.EnqueueAsync(repairTask);
                }
            }
            else
            {
                var upscaleTask = new UpscaleTask(chapter);
                if (Scheduler is { } scheduler)
                {
                    await scheduler.EnqueueUpscaleJobAsync(
                        upscaleTask.ChapterId,
                        upscaleTask.UpscalerProfileId,
                        upscaleTask.UpdateIfProfileNew,
                        upscaleTask.FriendlyEntryName,
                        origin: "SplitsApplied",
                        cancellationToken: cancellationToken
                    );
                }
                else
                {
                    await taskQueue.EnqueueAsync(upscaleTask);
                }
            }
        }
    }
}
