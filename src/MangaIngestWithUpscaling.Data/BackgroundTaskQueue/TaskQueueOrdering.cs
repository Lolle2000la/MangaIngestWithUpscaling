namespace MangaIngestWithUpscaling.Data.BackgroundTaskQueue;

/// <summary>
///     Comparable ordering key for scheduler candidate selection and the /tasks pending queue.
/// </summary>
public readonly record struct TaskQueueOrderKey(
    int EffectivePriority,
    bool IsManualOrigin,
    string? GroupKey,
    int SortOrder,
    int Order,
    int TaskId
);

/// <summary>
///     Single source of truth for the order in which pending tasks are picked up by the scheduler,
///     shared by UnifiedTaskScheduler and the /tasks page so the UI cannot drift from the scheduler.
/// </summary>
public static class TaskQueueOrdering
{
    public const int PriorityMaintenance = -10;
    public const int PriorityNormal = 0;
    public const int PriorityRunNow = 100;
    public const int SpoolDrainPriorityBoost = 50;

    /// <summary>Key for one pending task; pass the owning job origin when the task belongs to a job.</summary>
    public static TaskQueueOrderKey GetTaskKey(
        PersistedTask task,
        string? jobOrigin,
        bool boostConsumers
    )
    {
        int effectivePriority =
            task.Priority
            + (
                boostConsumers && task.SpoolRole == SpoolRole.Consumer ? SpoolDrainPriorityBoost : 0
            );
        return new TaskQueueOrderKey(
            effectivePriority,
            TaskJob.IsManualOrigin(jobOrigin),
            task.GroupKey,
            task.SortOrder,
            task.Order,
            task.Id
        );
    }

    /// <summary>
    ///     Key for a job as a single queue unit: the key of its first pending step under
    ///     <see cref="Compare" />, or a fallback that sorts strictly last when it has no pending
    ///     step. Do not synthesize max-priority/min-order across different steps; a partially
    ///     promoted job must sort by a real step's key.
    /// </summary>
    public static TaskQueueOrderKey GetJobKey(TaskJob job, bool boostConsumers)
    {
        TaskQueueOrderKey? best = null;
        foreach (PersistedTask step in job.Tasks)
        {
            if (step.Status != PersistedTaskStatus.Pending)
            {
                continue;
            }

            TaskQueueOrderKey key = GetTaskKey(step, job.Origin, boostConsumers);
            if (best is null || Compare(key, best.Value) < 0)
            {
                best = key;
            }
        }

        // int.MinValue effective priority keeps a job without pending steps (even a manual-origin
        // one) behind every real pending task, including maintenance-priority ones; job.Id keeps
        // the fallback order deterministic between such jobs.
        return best ?? new TaskQueueOrderKey(int.MinValue, false, null, 0, int.MaxValue, job.Id);
    }

    /// <summary>
    ///     Total-order comparison matching the scheduler's claim order: priority, then manual
    ///     origin, then GroupKey (ordinal, null/empty first), then — only between equal
    ///     non-empty GroupKeys — SortOrder, then Order, then TaskId. Currently no task definition
    ///     sets GroupKey, so the GroupKey tiers are inert in production.
    /// </summary>
    public static int Compare(TaskQueueOrderKey a, TaskQueueOrderKey b)
    {
        int byPrio = b.EffectivePriority.CompareTo(a.EffectivePriority);
        if (byPrio != 0)
        {
            return byPrio;
        }

        if (a.IsManualOrigin != b.IsManualOrigin)
        {
            return a.IsManualOrigin ? -1 : 1;
        }

        string? aGroup = string.IsNullOrEmpty(a.GroupKey) ? null : a.GroupKey;
        string? bGroup = string.IsNullOrEmpty(b.GroupKey) ? null : b.GroupKey;
        int byGroup = string.CompareOrdinal(aGroup, bGroup);
        if (byGroup != 0)
        {
            return byGroup;
        }

        if (aGroup is not null)
        {
            int bySort = a.SortOrder.CompareTo(b.SortOrder);
            if (bySort != 0)
            {
                return bySort;
            }
        }

        int byOrder = a.Order.CompareTo(b.Order);
        return byOrder != 0 ? byOrder : a.TaskId.CompareTo(b.TaskId);
    }
}
