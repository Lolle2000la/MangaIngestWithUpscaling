using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.Upscaling.LegacyColorRepair;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MangaIngestWithUpscaling.Services.Upscaling;

/// <summary>
/// Options for the resumable startup backfill of per-page upscale metadata.
/// </summary>
public sealed class ChapterUpscaleBackfillOptions
{
    public const string Position = "ChapterUpscaleBackfill";

    /// <summary>How many upscaled chapters one database page processes before the next page query.</summary>
    public int BatchSize { get; set; } = 50;
}

/// <summary>
/// Counts for one <see cref="IChapterUpscaleMetadataBackfillService.RunAsync" /> pass.
/// <see cref="ChaptersSynced" /> covers every successfully applied outcome (Synced,
/// LegacyMarker and NoMarker); <see cref="ChaptersSkipped" /> covers chapters skipped without a
/// sync pass (healthy unchanged state, no longer upscaled, chapter vanished mid-pass).
/// </summary>
public sealed record ChapterUpscaleBackfillSummary(
    int ChaptersConsidered,
    int ChaptersSynced,
    int ChaptersSkipped,
    int ChaptersUnreadable,
    int ChaptersStale,
    int ChaptersFailed,
    int BatchesProcessed,
    int ChaptersSkippedActiveTask
);

/// <summary>
/// One resumable pass over every upscaled chapter, importing its marker into per-page rows and
/// leaving durable per-chapter state so an interrupted run continues where it stopped.
/// </summary>
public interface IChapterUpscaleMetadataBackfillService
{
    Task<ChapterUpscaleBackfillSummary> RunAsync(CancellationToken cancellationToken = default);
}

/// <inheritdoc cref="IChapterUpscaleMetadataBackfillService" />
public sealed class ChapterUpscaleMetadataBackfillService(
    ApplicationDbContext dbContext,
    IChapterUpscaleSyncService syncService,
    IOptions<ChapterUpscaleBackfillOptions> options,
    ILogger<ChapterUpscaleMetadataBackfillService> logger,
    ILegacyColorRepairScheduler? legacyColorRepairScheduler = null
) : IChapterUpscaleMetadataBackfillService
{
    /// <inheritdoc />
    public async Task<ChapterUpscaleBackfillSummary> RunAsync(
        CancellationToken cancellationToken = default
    )
    {
        int batchSize = options.Value.BatchSize;
        if (batchSize <= 0)
        {
            // Options validation should prevent this; degrade to the default rather than spin.
            logger.LogWarning(
                "ChapterUpscaleBackfill BatchSize {BatchSize} is not positive; using the default.",
                batchSize
            );
            batchSize = new ChapterUpscaleBackfillOptions().BatchSize;
        }

        int considered = 0;
        int synced = 0;
        int skipped = 0;
        int unreadable = 0;
        int stale = 0;
        int failed = 0;
        int batches = 0;
        int skippedActiveTask = 0;

        // Active-task references change rarely within one pass; load them once instead of per
        // chapter. Progress is persisted per chapter by the sync service, so a cancelled pass
        // resumes on the next run without re-reading chapters that already reached a healthy state.
        (HashSet<int> activeChapterIds, HashSet<int> activeMergeMangaIds) =
            await LoadActiveTaskReferencesAsync(cancellationToken);

        int lastId = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            List<Chapter> batch = await dbContext
                .Chapters.AsNoTracking()
                .Include(c => c.Manga)
                    .ThenInclude(m => m.Library)
                .Where(c => c.IsUpscaled && c.Id > lastId)
                .OrderBy(c => c.Id)
                .Take(batchSize)
                .ToListAsync(cancellationToken);
            if (batch.Count == 0)
            {
                break;
            }

            batches++;
            foreach (Chapter chapter in batch)
            {
                cancellationToken.ThrowIfCancellationRequested();
                considered++;
                try
                {
                    if (
                        activeChapterIds.Contains(chapter.Id)
                        || activeMergeMangaIds.Contains(chapter.MangaId)
                    )
                    {
                        skippedActiveTask++;
                        continue;
                    }

                    // The batch query is a snapshot; a task may have reverted the chapter since.
                    if (
                        !await dbContext.Chapters.AnyAsync(
                            c => c.Id == chapter.Id && c.IsUpscaled,
                            cancellationToken
                        )
                    )
                    {
                        skipped++;
                        continue;
                    }

                    string? upscaledRoot = chapter.Manga.Library?.UpscaledLibraryPath;
                    if (string.IsNullOrWhiteSpace(upscaledRoot))
                    {
                        failed++;
                        logger.LogWarning(
                            "Chapter {ChapterId} is marked upscaled but its library has no upscaled library path; backfill skipped it.",
                            chapter.Id
                        );
                        continue;
                    }

                    // Resolve through the row's stored relative path, never from the title.
                    string archivePath = ChapterArchivePath.In(chapter, upscaledRoot);

                    if (await ShouldSkipUnchangedAsync(chapter.Id, archivePath, cancellationToken))
                    {
                        skipped++;
                        // A healthy marker state says nothing about the colour routing: the
                        // one-time legacy repair may still be owed for this chapter.
                        await TryScheduleLegacyColorRepairAsync(chapter.Id, cancellationToken);
                        continue;
                    }

                    ChapterUpscaleSyncResult result = await syncService.SyncChapterAsync(
                        chapter.Id,
                        archivePath,
                        cancellationToken
                    );
                    switch (result.Outcome)
                    {
                        case ChapterUpscaleSyncOutcome.Synced:
                        case ChapterUpscaleSyncOutcome.LegacyMarker:
                        case ChapterUpscaleSyncOutcome.NoMarker:
                            synced++;
                            break;
                        case ChapterUpscaleSyncOutcome.Unreadable:
                            unreadable++;
                            break;
                        case ChapterUpscaleSyncOutcome.Stale:
                            stale++;
                            break;
                        case ChapterUpscaleSyncOutcome.ChapterNotFound:
                            skipped++;
                            break;
                    }

                    // The marker sync outcome decides the per-page rows, not the colour routing:
                    // hand every concluded chapter to the legacy repair scheduler, which applies
                    // its own eligibility rules.
                    await TryScheduleLegacyColorRepairAsync(chapter.Id, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    // Cancellation stops the pass; per-chapter state is already committed.
                    throw;
                }
                catch (Exception ex)
                {
                    // One broken chapter must not abort the whole pass.
                    failed++;
                    logger.LogWarning(
                        ex,
                        "Per-page upscale metadata backfill failed for chapter {ChapterId}.",
                        chapter.Id
                    );
                }
            }

            lastId = batch[^1].Id;
        }

        return new ChapterUpscaleBackfillSummary(
            considered,
            synced,
            skipped,
            unreadable,
            stale,
            failed,
            batches,
            skippedActiveTask
        );
    }

    /// <summary>
    /// Chapters referenced by an active (Pending/Processing) task: <see cref="IChapterTask" />
    /// tasks by chapter id, and <see cref="MergeMangaTask" /> by every manga id it merges or
    /// merges into. A task payload that deserializes to a plain <see cref="BaseTask" /> (an
    /// unknown/removed discriminator) references nothing visible and is ignored.
    /// </summary>
    private async Task<(
        HashSet<int> ChapterIds,
        HashSet<int> MangaIds
    )> LoadActiveTaskReferencesAsync(CancellationToken cancellationToken)
    {
        var chapterIds = new HashSet<int>();
        var mangaIds = new HashSet<int>();

        List<PersistedTask> activeTasks = await dbContext
            .PersistedTasks.AsNoTracking()
            .Where(t =>
                t.Status == PersistedTaskStatus.Pending
                || t.Status == PersistedTaskStatus.Processing
            )
            .ToListAsync(cancellationToken);

        foreach (PersistedTask task in activeTasks)
        {
            switch (task.Data)
            {
                case IChapterTask chapterTask:
                    chapterIds.Add(chapterTask.ChapterId);
                    break;
                case MergeMangaTask mergeTask:
                    mangaIds.Add(mergeTask.IntoMangaId);
                    foreach (int mangaId in mergeTask.ToMerge)
                    {
                        mangaIds.Add(mangaId);
                    }

                    break;
                // Plain BaseTask: no chapter/manga reference is visible; ignore.
            }
        }

        return (chapterIds, mangaIds);
    }

    /// <summary>
    ///     Hands one chapter to the legacy colour-repair scheduler. Best effort by contract: the
    ///     scheduler decides eligibility itself, and a scheduling failure must never fail the
    ///     backfill pass — only cancellation stops it.
    /// </summary>
    private async Task TryScheduleLegacyColorRepairAsync(
        int chapterId,
        CancellationToken cancellationToken
    )
    {
        if (legacyColorRepairScheduler is null)
        {
            return;
        }

        try
        {
            _ = await legacyColorRepairScheduler.TryScheduleAsync(chapterId, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Legacy colour-route repair scheduling failed for chapter {ChapterId}; the backfill continues.",
                chapterId
            );
        }
    }

    /// <summary>
    /// True when the chapter's recorded state says an archive rescan would do no work: the stored
    /// fingerprint matches the current file and the status is a settled success (or an Unreadable
    /// failure still inside its backoff window). The archive is never opened to decide this.
    /// </summary>
    private async Task<bool> ShouldSkipUnchangedAsync(
        int chapterId,
        string archivePath,
        CancellationToken cancellationToken
    )
    {
        // Without a stat there is no fingerprint to match, so the sync service must run (it will
        // record the unreadable state itself).
        if (
            !ChapterUpscaleSyncService.TryStatArchive(
                archivePath,
                out long length,
                out DateTime lastWriteUtc,
                out _
            )
        )
        {
            return false;
        }

        ChapterUpscaleSyncState? state = await dbContext
            .ChapterUpscaleSyncStates.AsNoTracking()
            .FirstOrDefaultAsync(s => s.ChapterId == chapterId, cancellationToken);
        if (state is null)
        {
            return false;
        }

        if (
            !FingerprintMatches(
                state.ArchiveLength,
                state.ArchiveLastWriteUtc,
                length,
                lastWriteUtc
            )
        )
        {
            return false;
        }

        return state.Status switch
        {
            ChapterUpscaleSyncStatus.Synced => true,
            ChapterUpscaleSyncStatus.LegacyMarker => true,
            ChapterUpscaleSyncStatus.NoMarker => true,
            ChapterUpscaleSyncStatus.Unreadable => DateTime.UtcNow
                < (state.LastAttemptUtc ?? DateTime.MinValue)
                    + ChapterUpscaleSyncService.GetUnreadableRetryDelay(state.FailureCount),
            // Unknown is not a settled decision; rescan.
            _ => false,
        };
    }

    /// <summary>
    /// Compares a stored fingerprint against a fresh stat. The length must match exactly; the
    /// last-write time is compared at microsecond precision because PostgreSQL truncates
    /// sub-microsecond ticks on write (the stored value is already truncated by the persistence
    /// layer), so an exact comparison is stable across providers.
    /// </summary>
    private static bool FingerprintMatches(
        long? storedLength,
        DateTime? storedLastWriteUtc,
        long currentLength,
        DateTime currentLastWriteUtc
    )
    {
        if (storedLength != currentLength || storedLastWriteUtc is not DateTime storedWrite)
        {
            return false;
        }

        long storedTicks = storedWrite.Ticks;
        long currentTicks = currentLastWriteUtc.Ticks;
        return storedTicks - storedTicks % 10 == currentTicks - currentTicks % 10;
    }
}

/// <summary>
/// Runs the per-page upscale metadata backfill once at startup. Deliberately not part of host
/// startup: it yields first, so migrations and the UI come up before a full library pass.
/// </summary>
public sealed class ChapterUpscaleMetadataBackfillHostedService(
    IServiceScopeFactory scopeFactory,
    ILogger<ChapterUpscaleMetadataBackfillHostedService> logger
) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Yield before the first await so the backfill is not part of startup: the host waits on
        // the first await of ExecuteAsync, and a large library must not delay application startup.
        await Task.Yield();

        try
        {
            using IServiceScope scope = scopeFactory.CreateScope();
            IChapterUpscaleMetadataBackfillService backfill =
                scope.ServiceProvider.GetRequiredService<IChapterUpscaleMetadataBackfillService>();
            ChapterUpscaleBackfillSummary summary = await backfill.RunAsync(stoppingToken);
            logger.LogInformation(
                "Per-page upscale metadata backfill finished: {Considered} considered, {Synced} synced, {Skipped} skipped, {Unreadable} unreadable, {Stale} stale, {Failed} failed, {Batches} batches, {SkippedActiveTask} skipped for active tasks.",
                summary.ChaptersConsidered,
                summary.ChaptersSynced,
                summary.ChaptersSkipped,
                summary.ChaptersUnreadable,
                summary.ChaptersStale,
                summary.ChaptersFailed,
                summary.BatchesProcessed,
                summary.ChaptersSkippedActiveTask
            );
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }
        catch (Exception ex)
        {
            // Best-effort: a failed backfill pass must never crash the host.
            logger.LogWarning(ex, "Per-page upscale metadata backfill failed; startup continues.");
        }
    }
}
