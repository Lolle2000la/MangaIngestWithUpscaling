using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;

namespace MangaIngestWithUpscaling.Services.BackgroundTaskQueue;

/// <summary>
///     The single place that answers, for one <see cref="PersistedTask" /> row: does it hold a
///     resource lock, which resources does it effectively touch, and may it be cancelled (pending
///     or running)? Every gate — removal, cancellation, the enqueue/execute lock service, the
///     resource subscription — asks here so the rules cannot drift between call sites.
/// </summary>
public static class TaskLockingPolicy
{
    /// <summary>
    ///     True for the task types that mutate a whole manga (rename, delete, merge). These are the
    ///     tasks the manga-level mutation lock coordinates; chapter-scoped tasks are serialized by
    ///     the library mutation gate and the chapter conflict guard instead.
    /// </summary>
    public static bool IsMangaMutationTask(BaseTask? data) =>
        data is RenameMangaTask or DeleteMangaTask or MergeMangaTask;

    /// <summary>
    ///     Whether the row currently marks its manga for deletion: it is an active
    ///     <see cref="DeleteMangaTask" /> row (Pending, Processing or Failed). A failed or
    ///     partially-run deletion stays marked until its row is removed or completed cleanly, so
    ///     the deletion state survives retries and restarts.
    /// </summary>
    public static bool IsDeletionMarkerActive(PersistedTask task) =>
        task.Data is DeleteMangaTask
        && task.Status
            is PersistedTaskStatus.Pending
                or PersistedTaskStatus.Processing
                or PersistedTaskStatus.Failed;

    /// <summary>
    ///     Whether the row currently holds a resource lock: it is queued (Pending), being worked on
    ///     (Processing), or failed with retry budget left (it will run again, so its resources stay
    ///     claimed until the budget is exhausted or the row leaves the retryable state).
    /// </summary>
    public static bool IsLocking(PersistedTask task)
    {
        switch (task.Status)
        {
            case PersistedTaskStatus.Pending:
            case PersistedTaskStatus.Processing:
                return true;
            case PersistedTaskStatus.Failed:
                int retryFor = task.Data?.RetryFor ?? 0;
                return task.RetryCount < retryFor;
            default:
                return false;
        }
    }

    /// <summary>
    ///     Whether the row currently locks <paramref name="key" />. Rows whose payload cannot be
    ///     read (bare BaseTask from an unrecognized discriminator) simply lock nothing.
    /// </summary>
    public static bool LocksResource(PersistedTask task, TaskResourceKey key) =>
        EffectiveResourceKeys(task).Contains(key);

    /// <summary>
    ///     Whether a pending row of this task type may be cancelled (and therefore removed from the
    ///     queue) while it is still waiting. A payload that cannot be read is treated as
    ///     cancellable: the type rule lives in the payload, and its absence must not brick removal.
    /// </summary>
    public static bool CanCancelPending(PersistedTask task) => task.Data?.CanCancelPending ?? true;

    /// <summary>
    ///     Whether the row may be deleted from the queue right now. Pending rows only when the
    ///     task type allows pending cancellation; terminal Completed/Canceled rows always; Failed
    ///     rows only once the retry budget is exhausted (a retryable Failed row will run again, so
    ///     it still holds its resources and must stay retryable). A Processing row is never
    ///     removable: cancel it first, then remove it once it is terminal.
    /// </summary>
    public static bool CanRemove(PersistedTask task) =>
        task.Status switch
        {
            PersistedTaskStatus.Pending => CanCancelPending(task),
            PersistedTaskStatus.Completed or PersistedTaskStatus.Canceled => true,
            PersistedTaskStatus.Failed => !IsLocking(task),
            _ => false,
        };

    /// <summary>
    ///     Whether a running instance of this task accepts a cooperative cancel right now: the
    ///     task type allows it, the progress gate is still open and the task has not entered its
    ///     non-cancellable phase. A row without a payload has no gate to consult and counts as
    ///     cancellable; a payload that cannot be read is treated the same way (see
    ///     <see cref="CanCancelPending" />).
    /// </summary>
    public static bool CanCancelRunning(PersistedTask task)
    {
        BaseTask? data = task.Data;
        if (data is null)
        {
            return true;
        }

        return data.CanCancelRunning && data.Progress.IsCancellable && !data.Progress.IsFinalizing;
    }

    /// <summary>
    ///     The resource keys a row effectively locks: exactly what the payload declares, filtered to
    ///     well-formed keys, plus a chapter-key fallback for chapter-scoped tasks that do not
    ///     declare resources themselves. Malformed or missing payloads yield an empty list rather
    ///     than throwing — a gate must never be bricked by one unreadable row.
    /// </summary>
    public static IReadOnlyList<TaskResourceKey> EffectiveResourceKeys(PersistedTask task)
    {
        List<TaskResourceKey> keys = [];
        BaseTask? data = task.Data;
        if (data is not null)
        {
            try
            {
                keys.AddRange(data.GetResourceKeys().Where(key => key.Id > 0));
            }
            catch (Exception)
            {
                // A payload that throws from GetResourceKeys contributes nothing; the chapter
                // fallback below still applies when it is known to be chapter-scoped.
            }
        }

        if (keys.Count == 0 && data is IChapterTask chapterTask && chapterTask.ChapterId > 0)
        {
            keys.Add(TaskResourceKey.Chapter(chapterTask.ChapterId));
        }

        return keys.Distinct().ToList();
    }
}
