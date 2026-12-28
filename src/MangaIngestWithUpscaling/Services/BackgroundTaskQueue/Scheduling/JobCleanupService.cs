using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks.WorkflowSteps;
using MangaIngestWithUpscaling.Services.Upscaling;
using Microsoft.EntityFrameworkCore;

namespace MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling;

/// <summary>
///     Periodic job-aware cleanup replacing the old inline <c>QueueCleanup</c> call inside
///     <c>EnqueueAsync</c>. Removes the hardcoded 100-completed cap and never deletes steps of an
///     active (non-terminal) <see cref="TaskJob" />. Also refreshes the spool's pinned staging keys
///     from the database as a safety net.
/// </summary>
public sealed class JobCleanupService(
    IServiceScopeFactory scopeFactory,
    SpoolAdmissionController spoolAdmission,
    ILogger<JobCleanupService> logger,
    JobStagingStore? stagingStore = null
) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan OrphanStagingMinAge = TimeSpan.FromHours(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                await RefreshPinnedKeysAsync(stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    public async Task RefreshPinnedKeysAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            using IServiceScope scope = scopeFactory.CreateScope();
            var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            List<string> activeKeys = await dbContext
                .TaskJobs.AsNoTracking()
                .Where(j =>
                    j.StagingKey != null
                    && (j.Status == TaskJobStatus.Pending || j.Status == TaskJobStatus.Processing)
                )
                .Select(j => j.StagingKey!)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            List<string> spoolPinnedKeys = [.. activeKeys];
            List<PersistedTask> activeUpscaleTasks = await dbContext
                .PersistedTasks.AsNoTracking()
                .Where(t =>
                    (
                        t.Status == PersistedTaskStatus.Pending
                        || t.Status == PersistedTaskStatus.Processing
                    )
                    && (t.TaskType == nameof(UpscaleTask) || t.TaskType == nameof(UpscalePagesTask))
                )
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            foreach (PersistedTask task in activeUpscaleTasks)
            {
                if (task.Data is IChapterTask chapterTask && chapterTask.ChapterId > 0)
                {
                    spoolPinnedKeys.Add($"chapter-{chapterTask.ChapterId}");
                }
            }

            spoolAdmission.ReplacePinnedKeys(spoolPinnedKeys);

            if (stagingStore is not null)
            {
                HashSet<string> activeKeySet = new(activeKeys, StringComparer.Ordinal);
                int deleted = stagingStore.DeleteOrphanedStagingDirectories(
                    activeKeySet,
                    OrphanStagingMinAge
                );
                if (deleted > 0)
                {
                    logger.LogInformation(
                        "Deleted {Count} orphaned job staging director(y/ies).",
                        deleted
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
            logger.LogWarning(ex, "Failed to refresh pinned job staging keys.");
        }
    }
}
