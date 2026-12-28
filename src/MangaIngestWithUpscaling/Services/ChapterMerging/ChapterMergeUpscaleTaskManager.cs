using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.Analysis;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Shared.Data.Analysis;
using Microsoft.EntityFrameworkCore;

namespace MangaIngestWithUpscaling.Services.ChapterMerging;

[RegisterScoped]
public class ChapterMergeUpscaleTaskManager(
    ApplicationDbContext dbContext,
    ITaskQueue taskQueue,
    UpscaleTaskProcessor upscaleTaskProcessor,
    DistributedUpscaleTaskProcessor distributedUpscaleTaskProcessor,
    StandardTaskProcessor standardTaskProcessor,
    ISplitProcessingCoordinator splitProcessingCoordinator,
    ILogger<ChapterMergeUpscaleTaskManager> logger,
    UnifiedTaskScheduler? taskScheduler = null
) : IChapterMergeUpscaleTaskManager
{
    /// <summary>
    ///     Cancels a running chapter-scoped task on whichever processor owns its queue.
    ///     <see cref="ApplySplitsTask"/> is no longer an upscale-family task, so it runs on the standard
    ///     processor: asking the upscale processor to cancel it did nothing at all, which let a live
    ///     apply keep rewriting the chapter this merge was manipulating. A genuine upscale is owned by
    ///     the distributed processor in RemoteOnly (the local upscale processor only drains rerouted
    ///     tasks there), so an upscale-family task is cancelled on both.
    /// </summary>
    private async Task CancelRunningTaskAsync(PersistedTask task)
    {
        if (TaskQueue.IsUpscaleTask(task.Data))
        {
            upscaleTaskProcessor.CancelCurrent(task);
            await distributedUpscaleTaskProcessor.CancelCurrent(task);
        }
        else
        {
            standardTaskProcessor.CancelCurrent(task);
        }
    }

    public async Task HandleUpscaleTaskManagementAsync(
        List<Chapter> originalChapters,
        MergeInfo mergeInfo,
        Library library,
        UpscaledMergeResult? upscaledMergeResult = null,
        CancellationToken cancellationToken = default
    )
    {
        List<int> chapterIds = originalChapters.Select(c => c.Id).ToList();

        // Preempt cancellable tasks overlapping the chapters being merged when the unified
        // scheduler is available. Existing cancellation/removal logic stays intact as the barrier.
        using IDisposable? schedulerLease =
            taskScheduler is not null && chapterIds.Count > 0
                ? await taskScheduler.AcquireExclusiveOrPreemptAsync(
                    chapterIds
                        .Select(id => TaskLockRequest.Chapter(id, TaskLockMode.Exclusive))
                        .ToArray(),
                    $"Chapter merge for {chapterIds.Count} chapter(s)",
                    cancellationToken: cancellationToken
                )
                : null;

        // Find and handle all upscale and split-related tasks for the chapters being merged
        List<PersistedTask> allRelatedTasks = await PersistedTaskQueries
            .ForTaskTypesAndChapters(
                dbContext,
                chapterIds,
                TaskClassifier.ChapterScopedTaskTypeNames
            )
            .OrderBy(p => p.Status == PersistedTaskStatus.Pending ? 0 : 1)
            .ToListAsync(cancellationToken);

        // Process tasks based on their status
        var tasksToRemove = new List<PersistedTask>();
        var tasksToCancel = new List<PersistedTask>();

        foreach (PersistedTask task in allRelatedTasks)
        {
            int? taskChapterId = TaskClassifier.GetChapterId(task.Data);
            string taskTypeName = task.Data.GetType().Name;

            switch (task.Status)
            {
                case PersistedTaskStatus.Pending:
                    // Remove pending tasks from the queue
                    await CancelRunningTaskAsync(task);
                    await taskQueue.RemoveTaskAsync(task);
                    logger.LogInformation(
                        "Removed pending {TaskType} task for chapter {ChapterId} due to chapter merging",
                        taskTypeName,
                        taskChapterId
                    );
                    break;

                case PersistedTaskStatus.Processing:
                    // Cancel running tasks using the processor's cancellation mechanism
                    await CancelRunningTaskAsync(task);
                    tasksToCancel.Add(task);
                    logger.LogInformation(
                        "Canceled processing {TaskType} task for chapter {ChapterId} due to chapter merging",
                        taskTypeName,
                        taskChapterId
                    );
                    break;

                case PersistedTaskStatus.Completed:
                    // Remove completed tasks from database
                    tasksToRemove.Add(task);
                    logger.LogDebug(
                        "Removing completed {TaskType} task for chapter {ChapterId} due to chapter merging",
                        taskTypeName,
                        taskChapterId
                    );
                    break;

                case PersistedTaskStatus.Failed:
                case PersistedTaskStatus.Canceled:
                    // Remove failed/canceled tasks from database
                    tasksToRemove.Add(task);
                    logger.LogDebug(
                        "Removing {Status} {TaskType} task for chapter {ChapterId} due to chapter merging",
                        task.Status,
                        taskTypeName,
                        taskChapterId
                    );
                    break;
            }
        }

        // Wait a moment for canceled tasks to be processed and update their status
        if (tasksToCancel.Count != 0)
        {
            // Give the processor a moment to handle the cancellation
            await Task.Delay(100, cancellationToken);

            // Refresh the task status from database to see if they were properly canceled
            foreach (PersistedTask canceledTask in tasksToCancel)
            {
                bool taskStillExists = true;
                try
                {
                    await dbContext.Entry(canceledTask).ReloadAsync(cancellationToken);
                }
                catch (DbUpdateConcurrencyException)
                {
                    // If task was already deleted, skip status check and removal
                    taskStillExists = false;
                    logger.LogDebug(
                        "Task {TaskId} ({TaskType}) already removed from database during cancellation wait",
                        canceledTask.Id,
                        canceledTask.Data.GetType().Name
                    );
                }
                catch (Exception ex)
                {
                    logger.LogError(
                        ex,
                        "Failed to reload task {TaskId} ({TaskType}) during cancellation wait",
                        canceledTask.Id,
                        canceledTask.Data.GetType().Name
                    );
                    // Continue anyway, try to cancel just in case
                }

                if (!taskStillExists)
                {
                    continue;
                }

                if (canceledTask.Status == PersistedTaskStatus.Canceled)
                {
                    // Add to removal list since it was successfully canceled
                    tasksToRemove.Add(canceledTask);
                    logger.LogDebug(
                        "Successfully canceled and will remove task {TaskType} for chapter {ChapterId}",
                        canceledTask.Data.GetType().Name,
                        TaskClassifier.GetChapterId(canceledTask.Data)
                    );
                }
                else
                {
                    // Still processing or pending after wait, try to cancel again but don't remove yet
                    await CancelRunningTaskAsync(canceledTask);
                    logger.LogWarning(
                        "Task {TaskType} for chapter {ChapterId} still has status {Status} after cancellation wait. Skipping removal to avoid interrupting active processing.",
                        canceledTask.Data.GetType().Name,
                        TaskClassifier.GetChapterId(canceledTask.Data),
                        canceledTask.Status
                    );
                }
            }
        }

        // Remove all tasks that should be cleaned up (completed, failed, canceled, and successfully canceled)
        if (tasksToRemove.Count != 0)
        {
            foreach (PersistedTask persistedTask in tasksToRemove)
            {
                try
                {
                    await taskQueue.RemoveTaskAsync(persistedTask);
                }
                catch (DbUpdateConcurrencyException)
                {
                    // Ignore if task was already removed by another process
                    logger.LogDebug(
                        "Task {TaskId} already removed by another process, skipping",
                        persistedTask.Id
                    );
                }
            }

            logger.LogInformation(
                "Removed {TaskCount} tasks for chapter merging cleanup",
                tasksToRemove.Count
            );
        }

        // If library has upscaling enabled and merged chapter should be upscaled,
        // queue an appropriate task for the merged chapter (full upscale or repair)
        await QueueUpscaleTaskForMergedChapterIfNeeded(
            originalChapters,
            mergeInfo,
            library,
            upscaledMergeResult,
            cancellationToken
        );
    }

    public async Task<UpscaleCompatibilityResult> CheckUpscaleCompatibilityForMergeAsync(
        List<Chapter> chapters,
        CancellationToken cancellationToken = default
    )
    {
        // Check if any chapters have pending or in-progress upscale or split tasks for logging purposes
        List<int> chapterIds = chapters.Select(c => c.Id).ToList();

        List<PersistedTask> pendingTasks = await PersistedTaskQueries
            .ForTaskTypesAndChapters(
                dbContext,
                chapterIds,
                TaskClassifier.ChapterScopedTaskTypeNames,
                [PersistedTaskStatus.Pending, PersistedTaskStatus.Processing]
            )
            .ToListAsync(cancellationToken);

        if (pendingTasks.Any())
        {
            logger.LogInformation(
                "Merging chapters with pending/processing tasks - these will be canceled/removed: {ChapterNames}",
                string.Join(
                    ", ",
                    chapters
                        .Where(c =>
                            pendingTasks.Any(pt => TaskClassifier.GetChapterId(pt.Data) == c.Id)
                        )
                        .Select(c => c.FileName)
                )
            );
        }

        // Always allow merging since we now handle task management properly
        return new UpscaleCompatibilityResult(true);
    }

    private async Task QueueUpscaleTaskForMergedChapterIfNeeded(
        List<Chapter> originalChapters,
        MergeInfo mergeInfo,
        Library library,
        UpscaledMergeResult? upscaledMergeResult,
        CancellationToken cancellationToken
    )
    {
        Chapter primaryChapter = originalChapters.First();
        await dbContext.Entry(primaryChapter).Reference(x => x.Manga).LoadAsync(cancellationToken);
        await dbContext
            .Entry(primaryChapter.Manga)
            .Reference(x => x.Library)
            .LoadAsync(cancellationToken);
        await dbContext
            .Entry(primaryChapter.Manga.Library)
            .Reference(x => x.UpscalerProfile)
            .LoadAsync(cancellationToken);

        // Check if strip detection is needed for the merged chapter
        if (library.StripDetectionMode != StripDetectionMode.None)
        {
            bool needsSplitDetection =
                await splitProcessingCoordinator.EnqueueDetectionIfPlausibleAsync(
                    primaryChapter.Id,
                    dbContext,
                    cancellationToken
                );

            if (needsSplitDetection)
            {
                logger.LogInformation(
                    "Queued split detection for merged chapter {FileName} (Chapter ID: {ChapterId}) instead of immediate upscaling",
                    mergeInfo.MergedChapter.FileName,
                    primaryChapter.Id
                );
                return; // Defer upscaling until split detection is complete
            }
        }

        if (string.IsNullOrEmpty(library.UpscaledLibraryPath) || library.UpscalerProfile is null)
        {
            return;
        }

        bool shouldUpscale =
            (primaryChapter.Manga.ShouldUpscale ?? primaryChapter.Manga.Library.UpscaleOnIngest)
            && primaryChapter.Manga.Library.UpscalerProfile != null;

        if (shouldUpscale)
        {
            // Check if this is a partial upscaling scenario based on the merge result
            if (upscaledMergeResult?.IsPartialMerge == true)
            {
                // Queue a repair task to handle the missing pages
                if (taskScheduler is not null)
                {
                    await taskScheduler.EnqueueRepairJobAsync(
                        primaryChapter.Id,
                        primaryChapter.Manga.Library.UpscalerProfile!.Id,
                        primaryChapter.FileName,
                        origin: "ChapterMerge",
                        cancellationToken: cancellationToken
                    );
                }
                else
                {
                    var repairTask = new RepairUpscaleTask(
                        primaryChapter,
                        primaryChapter.Manga.Library.UpscalerProfile!
                    );
                    await taskQueue.EnqueueAsync(repairTask);
                }

                logger.LogInformation(
                    "Queued repair upscale task for partially merged chapter {FileName} (Chapter ID: {ChapterId}) "
                        + "to complete {MissingCount} missing pages from {ExistingCount} existing upscaled parts",
                    mergeInfo.MergedChapter.FileName,
                    primaryChapter.Id,
                    upscaledMergeResult.MissingPartsCount,
                    upscaledMergeResult.UpscaledPartsCount
                );
            }
            else if (upscaledMergeResult?.HasUpscaledContent == true)
            {
                // Complete merge already happened, no task needed
                logger.LogDebug(
                    "Complete upscaled merge already processed for chapter {FileName}, no additional task needed",
                    mergeInfo.MergedChapter.FileName
                );
            }
            else
            {
                // Queue a full upscale task for normal scenarios (no existing upscaled content)
                if (taskScheduler is not null)
                {
                    await taskScheduler.EnqueueUpscaleJobAsync(
                        primaryChapter.Id,
                        primaryChapter.Manga.Library.UpscalerProfile!.Id,
                        updateIfProfileNew: false,
                        friendlyEntryName: primaryChapter.FileName,
                        origin: "ChapterMerge",
                        cancellationToken: cancellationToken
                    );
                }
                else
                {
                    var upscaleTask = new UpscaleTask(primaryChapter);
                    await taskQueue.EnqueueAsync(upscaleTask);
                }

                logger.LogInformation(
                    "Queued full upscale task for merged chapter {FileName} (Chapter ID: {ChapterId})",
                    mergeInfo.MergedChapter.FileName,
                    primaryChapter.Id
                );
            }
        }
        else
        {
            logger.LogDebug(
                "Upscale task for merged chapter {FileName} skipped - upscaling not needed",
                mergeInfo.MergedChapter.FileName
            );
        }
    }
}
