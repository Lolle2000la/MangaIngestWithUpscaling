using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Shared.Services.Upscaling.LegacyColorRepair;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace MangaIngestWithUpscaling.Services.Upscaling.LegacyColorRepair;

/// <summary>
///     Decides — from the database alone — whether a chapter should be enqueued for the
///     one-time legacy colour-routing repair, and enqueues it. Deliberately cheap: no archive is
///     ever opened or decoded here, only stat-ed for the pair fingerprint.
/// </summary>
public interface ILegacyColorRepairScheduler
{
    /// <summary>
    ///     Schedules the chapter's routing repair when it is eligible and not already covered by
    ///     an active task. Returns true when a new task was enqueued.
    /// </summary>
    Task<bool> TryScheduleAsync(int chapterId, CancellationToken cancellationToken);
}

/// <inheritdoc cref="ILegacyColorRepairScheduler" />
public sealed class LegacyColorRepairScheduler(
    ApplicationDbContext dbContext,
    LegacyColorRepairStateService stateService,
    ITaskQueue taskQueue,
    ILogger<LegacyColorRepairScheduler> logger
) : ILegacyColorRepairScheduler
{
    /// <inheritdoc />
    public async Task<bool> TryScheduleAsync(int chapterId, CancellationToken cancellationToken)
    {
        try
        {
            Chapter? chapter = await dbContext
                .Chapters.AsNoTracking()
                .Include(c => c.Manga)
                    .ThenInclude(m => m.Library)
                .FirstOrDefaultAsync(c => c.Id == chapterId, cancellationToken);
            if (chapter is null || !chapter.IsUpscaled || chapter.Manga?.Library is null)
            {
                return false;
            }

            string? sourcePath = chapter.NotUpscaledFullPath;
            string? upscaledPath = chapter.UpscaledFullPath;
            if (string.IsNullOrWhiteSpace(sourcePath) || string.IsNullOrWhiteSpace(upscaledPath))
            {
                return false;
            }

            // Cheap stat only: the fingerprint covers both archives' identity and write times,
            // and a missing file must not surface as an exception from a bookkeeping path.
            string? fingerprint = LegacyColorRepairFingerprint.Compute(sourcePath, upscaledPath);
            if (fingerprint is null)
            {
                return false;
            }

            if (!await stateService.IsEligibleAsync(chapterId, fingerprint, cancellationToken))
            {
                return false;
            }

            if (await HasBlockingTaskAsync(chapter, cancellationToken))
            {
                return false;
            }

            await taskQueue.EnqueueAsync(
                new LegacyColorRoutingRepairTask
                {
                    ChapterId = chapter.Id,
                    FriendlyEntryName = chapter.FileName,
                }
            );
            logger.LogInformation(
                "Enqueued the legacy colour-route repair for chapter {ChapterId} ({FileName}).",
                chapter.Id,
                chapter.FileName
            );
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Legacy colour-route repair scheduling failed for chapter {ChapterId}; the chapter will be reconsidered by a later pass.",
                chapterId
            );
            return false;
        }
    }

    /// <summary>
    ///     True while an active (Pending/Processing) task already owns this chapter's repair:
    ///     any chapter-scoped task of the chapter (an upscale, a repair, or another routing
    ///     repair — the queue is idempotent through this check), or a merge that is moving the
    ///     chapter's manga. Active-task rows are loaded once and filtered in memory, the same
    ///     way the metadata backfill does it: task payloads are JSON, so no LINQ predicate can
    ///     reach their chapter ids.
    /// </summary>
    private async Task<bool> HasBlockingTaskAsync(
        Chapter chapter,
        CancellationToken cancellationToken
    )
    {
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
                case IChapterTask chapterTask when chapterTask.ChapterId == chapter.Id:
                    return true;
                case MergeMangaTask mergeTask:
                    if (
                        mergeTask.IntoMangaId == chapter.MangaId
                        || mergeTask.ToMerge.Contains(chapter.MangaId)
                    )
                    {
                        return true;
                    }

                    break;
                default:
                    break;
            }
        }

        return false;
    }
}
