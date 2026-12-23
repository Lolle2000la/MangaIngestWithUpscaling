using System.Threading.Channels;
using AutoRegisterInject;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using Microsoft.EntityFrameworkCore;

namespace MangaIngestWithUpscaling.Services.BackgroundTaskQueue;

public interface ITaskQueue
{
    Task EnqueueAsync<T>(T taskData)
        where T : BaseTask;
    Task RetryAsync(PersistedTask task);
    Task ReorderTaskAsync(PersistedTask task, int newOrder);
    Task RemoveTaskAsync(PersistedTask task);

    /// <summary>
    ///     Removes several tasks in a single database round trip and raises a single removal
    ///     notification per task.
    /// </summary>
    Task RemoveTasksAsync(IEnumerable<PersistedTask> tasks);

    Task ReplayPendingOrFailed(CancellationToken cancellationToken = default);

    // Provide live in-memory snapshots for UI without DB reads
    IReadOnlyList<PersistedTask> GetStandardSnapshot();

    IReadOnlyList<PersistedTask> GetUpscaleSnapshot();

    // Convenience to move a task to the front of its queue safely
    Task MoveToFrontAsync(PersistedTask task, CancellationToken cancellationToken = default);
}

public class TaskQueue : ITaskQueue, IHostedService
{
    private static readonly object Signal = new();
    private readonly ILogger<TaskQueue> _logger;
    private readonly Channel<PersistedTask> _reroutedUpscaleChannel;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly Channel<object> _standardChannel;
    private readonly SemaphoreSlim _enqueueSemaphore = new(1, 1);

    private readonly SortedSet<PersistedTask> _standardTasks;
    private readonly object _standardTasksLock = new();
    private readonly Channel<object> _upscaleChannel;
    private readonly SortedSet<PersistedTask> _upscaleTasks;
    private readonly object _upscaleTasksLock = new();

    // Owns the chapter-conflict queries and the process-local chapter gate.
    private readonly ChapterConflictGuard _chapterConflictGuard = new();

    public TaskQueue(IServiceScopeFactory scopeFactory, ILogger<TaskQueue> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;

        // Use unbounded channels for signals; signals do not carry tasks, but notify consumers to pull from sorted sets.
        _standardChannel = Channel.CreateUnbounded<object>();
        _upscaleChannel = Channel.CreateUnbounded<object>();
        // Reroute channel remains carrying tasks: it's fed only by DistributedUpscaleTaskProcessor and consumed by the local UpscaleTaskProcessor
        _reroutedUpscaleChannel = Channel.CreateUnbounded<PersistedTask>();

        // Initialize sorted sets with a stable comparer
        // NOTE: SortedSet considers items equal when comparer returns 0 and will drop duplicates.
        //       Comparing only by Order collapses many tasks into one when orders match.
        //       Use Order, then Id as a tiebreaker to preserve all tasks with the same Order.
        Comparer<PersistedTask> comparer = Comparer<PersistedTask>.Create(
            (a, b) =>
            {
                int byOrder = a.Order.CompareTo(b.Order);
                if (byOrder != 0)
                {
                    return byOrder;
                }

                // Id is unique per task (DB identity). This stabilizes ordering and avoids duplicate suppression.
                return a.Id.CompareTo(b.Id);
            }
        );
        _standardTasks = new SortedSet<PersistedTask>(comparer);
        _upscaleTasks = new SortedSet<PersistedTask>(comparer);
    }

    public ChannelReader<object> StandardReader => _standardChannel.Reader;
    public ChannelReader<object> UpscaleReader => _upscaleChannel.Reader;
    public ChannelReader<PersistedTask> ReroutedUpscaleReader => _reroutedUpscaleChannel.Reader;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await ReplayPendingOrFailed(cancellationToken);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public IReadOnlyList<PersistedTask> GetStandardSnapshot()
    {
        lock (_standardTasksLock)
        {
            // return a shallow copy to avoid external mutation
            return _standardTasks.ToList();
        }
    }

    public IReadOnlyList<PersistedTask> GetUpscaleSnapshot()
    {
        lock (_upscaleTasksLock)
        {
            return _upscaleTasks.ToList();
        }
    }

    public static bool IsUpscaleTask(BaseTask data) => TaskClassifier.IsUpscaleTask(data);

    public async Task EnqueueAsync<T>(T taskData)
        where T : BaseTask
    {
        // The semaphore serializes order computation and is held across the event invocation below.
        // Subscribers (currently only TaskRegistry, which is synchronous) must NOT call back into
        // this method or block on it, otherwise the queue deadlocks.
        await _enqueueSemaphore.WaitAsync();
        try
        {
            using IServiceScope scope = _scopeFactory.CreateScope();
            var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

            bool isUpscale = IsUpscaleTask(taskData);
            int? newChapterId = GetChapterId(taskData);
            int? targetOrder = null;
            Chapter? newChapter = null;

            if (newChapterId.HasValue)
            {
                newChapter = await dbContext.Chapters.FirstOrDefaultAsync(c =>
                    c.Id == newChapterId.Value
                );
            }

            if (newChapter != null)
            {
                List<PersistedTask> queueTasks;
                if (isUpscale)
                {
                    lock (_upscaleTasksLock)
                    {
                        queueTasks = _upscaleTasks.ToList();
                    }
                }
                else
                {
                    lock (_standardTasksLock)
                    {
                        queueTasks = _standardTasks.ToList();
                    }
                }

                var activeChapterIds = queueTasks
                    .Select(t => GetChapterId(t.Data))
                    .Where(id => id.HasValue)
                    .Select(id => id!.Value)
                    .Distinct()
                    .ToList();

                var chaptersMap = await dbContext
                    .Chapters.Where(c => activeChapterIds.Contains(c.Id))
                    .ToDictionaryAsync(c => c.Id);

                foreach (var t in queueTasks)
                {
                    int? existChapterId = GetChapterId(t.Data);
                    if (
                        existChapterId.HasValue
                        && chaptersMap.TryGetValue(existChapterId.Value, out var existChapter)
                    )
                    {
                        if (CompareChapters(newChapter, existChapter) < 0)
                        {
                            targetOrder = t.Order;
                            break;
                        }
                    }
                }
            }

            int finalOrder;
            if (targetOrder.HasValue)
            {
                finalOrder = targetOrder.Value;

                var tasksToShift = await dbContext
                    .PersistedTasks.Where(t =>
                        t.Order >= finalOrder
                        && (
                            t.Status == PersistedTaskStatus.Pending
                            || t.Status == PersistedTaskStatus.Failed
                            || t.Status == PersistedTaskStatus.Canceled
                        )
                    )
                    .ToListAsync();

                foreach (var t in tasksToShift)
                {
                    t.Order += 1;
                }
            }
            else
            {
                int maxOrder = await dbContext.PersistedTasks.MaxAsync(t => (int?)t.Order) ?? 0;
                finalOrder = maxOrder + 1;
            }

            var taskItem = new PersistedTask { Data = taskData, Order = finalOrder };
            await dbContext.PersistedTasks.AddAsync(taskItem);
            await dbContext.SaveChangesAsync();

            var shiftedTasks = new List<PersistedTask>();
            bool added = false;
            lock (_upscaleTasksLock)
            {
                lock (_standardTasksLock)
                {
                    if (targetOrder.HasValue)
                    {
                        var upscaleToUpdate = _upscaleTasks
                            .Where(t => t.Order >= targetOrder.Value)
                            .ToList();
                        foreach (var t in upscaleToUpdate)
                        {
                            _upscaleTasks.Remove(t);
                        }
                        foreach (var t in upscaleToUpdate)
                        {
                            t.Order += 1;
                            _upscaleTasks.Add(t);
                        }
                        shiftedTasks.AddRange(upscaleToUpdate);

                        var standardToUpdate = _standardTasks
                            .Where(t => t.Order >= targetOrder.Value)
                            .ToList();
                        foreach (var t in standardToUpdate)
                        {
                            _standardTasks.Remove(t);
                        }
                        foreach (var t in standardToUpdate)
                        {
                            t.Order += 1;
                            _standardTasks.Add(t);
                        }
                        shiftedTasks.AddRange(standardToUpdate);
                    }

                    if (isUpscale)
                    {
                        added = _upscaleTasks.Add(taskItem);
                    }
                    else
                    {
                        added = _standardTasks.Add(taskItem);
                    }
                }
            }

            if (added)
            {
                if (isUpscale)
                {
                    await _upscaleChannel.Writer.WriteAsync(Signal);
                }
                else
                {
                    await _standardChannel.Writer.WriteAsync(Signal);
                }
            }

            // Snapshot the event delegates once: a concurrent unsubscribe (e.g. TaskRegistry.StopAsync)
            // can null the field between reads, which would cause a NullReferenceException.
            var enqueuedHandler = TaskEnqueuedOrChanged;
            if (enqueuedHandler != null)
            {
                foreach (var t in shiftedTasks)
                {
                    await enqueuedHandler.Invoke(t);
                }
                await enqueuedHandler.Invoke(taskItem);
            }

            var queueCleanup = scope.ServiceProvider.GetRequiredService<IQueueCleanup>();
            var removedTaskIds = await queueCleanup.CleanupAsync();

            var removedHandler = TaskRemoved;
            if (removedHandler != null && removedTaskIds.Count > 0)
            {
                await Task.WhenAll(
                    removedTaskIds.Select(id => removedHandler(new PersistedTask { Id = id }))
                );
            }
        }
        finally
        {
            _enqueueSemaphore.Release();
        }
    }

    public async Task ReorderTaskAsync(PersistedTask task, int newOrder)
    {
        using var scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        // Atomic conditional update: a concurrently removed row affects no rows instead of making
        // SaveChanges throw DbUpdateConcurrencyException. Only mirror the new order in memory after
        // the row actually changed, so a missing row cannot leave a ghost entry in the sorted set.
        int affected = await TrySetOrderAsync(dbContext, task.Id, newOrder);

        if (affected == 0)
        {
            _logger.LogDebug("Task {TaskId} was not reordered; it no longer exists.", task.Id);
            return;
        }

        // Determine which set to modify
        (SortedSet<PersistedTask> tasks, object lockObj) = IsUpscaleTask(task.Data)
            ? (_upscaleTasks, _upscaleTasksLock)
            : (_standardTasks, _standardTasksLock);

        PersistedTask updatedTask;
        lock (lockObj)
        {
            // Find the task in the set by ID
            PersistedTask? taskInSet = tasks.FirstOrDefault(t => t.Id == task.Id);

            if (taskInSet != null)
            {
                // Remove and re-add to update sorting
                tasks.Remove(taskInSet);
                taskInSet.Order = newOrder;
                tasks.Add(taskInSet);
                updatedTask = taskInSet;
            }
            else
            {
                updatedTask = task;
            }

            task.Order = newOrder;
        }

        // Notify listeners about the change
        var enqueuedHandler = TaskEnqueuedOrChanged;
        if (enqueuedHandler != null)
        {
            await enqueuedHandler.Invoke(updatedTask);
        }
    }

    public async Task MoveToFrontAsync(
        PersistedTask task,
        CancellationToken cancellationToken = default
    )
    {
        // Compute global minimum order from DB to ensure consistent ordering
        using IServiceScope scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        int minOrder = await dbContext.PersistedTasks.MinAsync(
            t => (int?)t.Order,
            cancellationToken
        ) ?? 0;
        int newOrder = minOrder - 1;
        await ReorderTaskAsync(task, newOrder);
    }

    public async Task RemoveTaskAsync(PersistedTask task)
    {
        using var scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        // Only delete if the row still exists; a concurrent removal or cleanup would otherwise
        // make SaveChanges throw DbUpdateConcurrencyException.
        PersistedTask? existing = await dbContext.PersistedTasks.FirstOrDefaultAsync(t =>
            t.Id == task.Id
        );
        if (existing is not null)
        {
            dbContext.PersistedTasks.Remove(existing);
            try
            {
                await dbContext.SaveChangesAsync();
            }
            catch (DbUpdateConcurrencyException)
            {
                // A concurrent remover (another call or QueueCleanup) deleted the row between our
                // check and our SaveChanges. The desired end state — the row is gone — already
                // holds, so treat the removal as successful instead of propagating.
                _logger.LogDebug(
                    "Task {TaskId} was already removed by a concurrent operation.",
                    task.Id
                );
            }
        }

        RemoveFromInMemoryQueues(task.Id);

        // Notify listeners about the removal
        await RaiseTaskRemovedAsync(task);
    }

    public async Task RemoveTasksAsync(IEnumerable<PersistedTask> tasks)
    {
        List<PersistedTask> list = tasks as List<PersistedTask> ?? tasks.ToList();
        if (list.Count == 0)
            return;

        List<int> ids = list.Select(t => t.Id).Distinct().ToList();

        using IServiceScope scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        HashSet<int> confirmedGone = await DeleteExistingRowsAsync(dbContext, ids);

        foreach (var task in list)
        {
            if (!confirmedGone.Contains(task.Id))
            {
                // The row survived the deletion attempts. Keep it in the in-memory queue as well,
                // otherwise it would reappear (still Pending/Processing) after a restart.
                _logger.LogError(
                    "Task {TaskId} could not be deleted; leaving it in the in-memory queue.",
                    task.Id
                );
                continue;
            }

            RemoveFromInMemoryQueues(task.Id);
            await RaiseTaskRemovedAsync(task);
        }
    }

    /// <summary>
    ///     Deletes the rows for <paramref name="ids" /> that still exist. A concurrent remover
    ///     (another call or <see cref="IQueueCleanup" />) can delete a subset of the batch between
    ///     the existence check and <c>SaveChanges</c>, which makes EF throw
    ///     <see cref="DbUpdateConcurrencyException" /> and roll back the whole delete. On a conflict
    ///     the change tracker is discarded and the still-existing rows are reloaded and retried, so
    ///     no surviving row is silently skipped.
    /// </summary>
    /// <returns>
    ///     The ids that are confirmed gone. Normally all of <paramref name="ids" />; if the retry
    ///     budget is exhausted, only the subset that was actually deleted.
    /// </returns>
    private async Task<HashSet<int>> DeleteExistingRowsAsync(
        ApplicationDbContext dbContext,
        List<int> ids
    )
    {
        // Each conflict means at least one requested row was concurrently deleted, so progress is
        // guaranteed for at most one failed attempt per id (the +1 covers the successful attempt).
        for (int attempt = 0; attempt <= ids.Count; attempt++)
        {
            var existing = new List<PersistedTask>(ids.Count);
            foreach (int[] chunk in ids.Chunk(500))
            {
                existing.AddRange(
                    await dbContext.PersistedTasks.Where(t => chunk.Contains(t.Id)).ToListAsync()
                );
            }

            if (existing.Count == 0)
            {
                return new HashSet<int>(ids);
            }

            dbContext.PersistedTasks.RemoveRange(existing);
            try
            {
                await dbContext.SaveChangesAsync();
                return new HashSet<int>(ids);
            }
            catch (DbUpdateConcurrencyException ex)
            {
                _logger.LogDebug(
                    ex,
                    "One or more of the {Count} requested tasks were already removed by a concurrent operation; retrying the remaining rows.",
                    existing.Count
                );

                // The transaction rolled back, so the change tracker cannot be trusted. Detach the
                // tracked tasks and let the next attempt reload the current database state; rows
                // deleted concurrently are simply not found again.
                foreach (
                    var entry in dbContext
                        .ChangeTracker.Entries<PersistedTask>()
                        .Where(e =>
                            e.State != EntityState.Unchanged && e.State != EntityState.Detached
                        )
                        .ToList()
                )
                {
                    entry.State = EntityState.Detached;
                }
            }
        }

        _logger.LogError(
            "Failed to delete {Count} background tasks after repeated concurrency conflicts.",
            ids.Count
        );

        // Report only the ids that are actually gone so the caller does not tombstone a row that
        // survived (which would then reappear on restart).
        var remaining = new HashSet<int>();
        foreach (int[] chunk in ids.Chunk(500))
        {
            remaining.UnionWith(
                await dbContext
                    .PersistedTasks.AsNoTracking()
                    .Where(t => chunk.Contains(t.Id))
                    .Select(t => t.Id)
                    .ToListAsync()
            );
        }

        return ids.Where(id => !remaining.Contains(id)).ToHashSet();
    }

    /// <summary>
    ///     Awaits every <see cref="TaskRemoved" /> subscriber, observing each handler's exception so
    ///     one faulty handler cannot prevent the others from running.
    /// </summary>
    private async Task RaiseTaskRemovedAsync(PersistedTask task)
    {
        Delegate[] handlers = TaskRemoved?.GetInvocationList() ?? Array.Empty<Delegate>();
        foreach (Delegate handler in handlers)
        {
            try
            {
                await ((Func<PersistedTask, Task>)handler).Invoke(task);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "TaskRemoved handler failed for task {TaskId}.", task.Id);
            }
        }
    }

    /// <summary>
    ///     Removes a task from whichever in-memory queue currently holds it. Looking the task up by
    ///     id avoids depending on <see cref="PersistedTask.Data" />, which may be unavailable for
    ///     id-only removal notifications.
    /// </summary>
    private void RemoveFromInMemoryQueues(int taskId)
    {
        lock (_upscaleTasksLock)
        {
            var upscale = _upscaleTasks.FirstOrDefault(t => t.Id == taskId);
            if (upscale != null)
            {
                _upscaleTasks.Remove(upscale);
                return;
            }
        }

        lock (_standardTasksLock)
        {
            var standard = _standardTasks.FirstOrDefault(t => t.Id == taskId);
            if (standard != null)
            {
                _standardTasks.Remove(standard);
            }
        }
    }

    public async Task RetryAsync(PersistedTask task)
    {
        using var scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        // Conditional update instead of tracking the passed entity: a concurrent delete is a no-op
        // rather than a DbUpdateConcurrencyException, and a row that is already Completed must not
        // be resurrected. Failed and Canceled are both retryable from the task table UI. Only
        // mirror the change in memory after the row actually transitioned.
        int affected = await TryRetryAsync(dbContext, task.Id);

        if (affected == 0)
        {
            _logger.LogDebug(
                "Task {TaskId} was not retried; it no longer exists or is not in a retryable state.",
                task.Id
            );
            return;
        }

        task.Status = PersistedTaskStatus.Pending;

        if (IsUpscaleTask(task.Data))
        {
            bool added;
            lock (_upscaleTasksLock)
            {
                added = _upscaleTasks.Add(task);
            }
            if (added)
            {
                await _upscaleChannel.Writer.WriteAsync(Signal);
            }
        }
        else
        {
            bool added;
            lock (_standardTasksLock)
            {
                added = _standardTasks.Add(task);
            }
            if (added)
            {
                await _standardChannel.Writer.WriteAsync(Signal);
            }
        }

        var enqueuedHandler = TaskEnqueuedOrChanged;
        if (enqueuedHandler != null)
        {
            await enqueuedHandler.Invoke(task);
        }
    }

    /// <summary>
    ///     Re-adds a task that was dequeued but could not be claimed back into its in-memory queue
    ///     and re-signals the matching channel so a processor retries it promptly. Unlike
    ///     <see cref="RetryAsync" /> this never writes to the database: the row keeps whatever
    ///     status it had. The sorted set drops duplicates by (Order, Id), so re-adding is
    ///     idempotent.
    /// </summary>
    public void ReEnqueue(PersistedTask task)
    {
        if (IsUpscaleTask(task.Data))
        {
            bool added;
            lock (_upscaleTasksLock)
            {
                added = _upscaleTasks.Add(task);
            }

            if (added)
            {
                _upscaleChannel.Writer.TryWrite(Signal);
            }
        }
        else
        {
            bool added;
            lock (_standardTasksLock)
            {
                added = _standardTasks.Add(task);
            }

            if (added)
            {
                _standardChannel.Writer.TryWrite(Signal);
            }
        }
    }

    public async Task ReplayPendingOrFailed(CancellationToken cancellationToken = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        // Only consider Pending and retryable Failed tasks here; we will explicitly recover stranded Processing elsewhere
        // Filter by Status in DB to avoid full table scan. The candidates are detached so a
        // concurrent status change or delete cannot make SaveChanges roll back the whole replay.
        var candidateTasks = await dbContext
            .PersistedTasks.AsNoTracking()
            .Where(t =>
                t.Status == PersistedTaskStatus.Pending || t.Status == PersistedTaskStatus.Failed
            )
            .OrderBy(t => t.Order)
            .ToListAsync(cancellationToken);

        var eligibleTasks = candidateTasks
            .Where(t =>
                t.Status == PersistedTaskStatus.Pending
                || (t.Status == PersistedTaskStatus.Failed && t.RetryCount < t.Data.RetryFor)
            )
            .ToList();

        // Mirror each task into the in-memory queues as soon as it is eligible. A Failed task is
        // only transitioned if the conditional update still matches its row, so a row that was
        // deleted or changed to a terminal state concurrently is neither resurrected nor enqueued.
        // Enqueueing/signaling immediately after each successful transition (instead of batching
        // after the loop) ensures a mid-loop cancellation or database error cannot orphan a row
        // that is already Pending in the database. The status is persisted before the task is
        // enqueued/signaled so a processor cannot observe the old 'Failed' state.
        foreach (var task in eligibleTasks)
        {
            cancellationToken.ThrowIfCancellationRequested();

            bool transitioned = false;
            if (task.Status == PersistedTaskStatus.Failed)
            {
                int affected = await TryTransitionStatusAsync(
                    dbContext,
                    task.Id,
                    PersistedTaskStatus.Failed,
                    PersistedTaskStatus.Pending,
                    cancellationToken
                );

                if (affected == 0)
                {
                    _logger.LogDebug(
                        "Skipping replay of task {TaskId}; it was removed or changed concurrently.",
                        task.Id
                    );
                    continue;
                }

                task.Status = PersistedTaskStatus.Pending;
                transitioned = true;
            }

            EnqueueInMemory(task);

            if (transitioned)
            {
                // Notify listeners (TaskRegistry/UI) that this Failed task is now Pending.
                var enqueuedHandler = TaskEnqueuedOrChanged;
                if (enqueuedHandler != null)
                {
                    await enqueuedHandler.Invoke(task);
                }
            }
        }
    }

    /// <summary>
    ///     Adds a replayed task to its in-memory sorted set and signals the matching channel when
    ///     the set accepted it. Does not touch the database.
    /// </summary>
    private void EnqueueInMemory(PersistedTask task)
    {
        if (IsUpscaleTask(task.Data))
        {
            bool added;
            lock (_upscaleTasksLock)
            {
                added = _upscaleTasks.Add(task);
            }
            if (added)
            {
                _upscaleChannel.Writer.TryWrite(Signal);
            }
        }
        else
        {
            bool added;
            lock (_standardTasksLock)
            {
                added = _standardTasks.Add(task);
            }
            if (added)
            {
                _standardChannel.Writer.TryWrite(Signal);
            }
        }
    }

    public PersistedTask? DequeueStandard()
    {
        lock (_standardTasksLock)
        {
            if (_standardTasks.Count == 0)
                return null;
            var task = _standardTasks.Min;
            _standardTasks.Remove(task!);
            return task;
        }
    }

    public PersistedTask? DequeueUpscale()
    {
        lock (_upscaleTasksLock)
        {
            if (_upscaleTasks.Count == 0)
                return null;
            var task = _upscaleTasks.Min;
            _upscaleTasks.Remove(task!);
            return task;
        }
    }

    // Send tasks that must be handled locally (e.g., Repair/Rename upscaled) directly to the local UpscaleTaskProcessor
    public ValueTask SendToLocalUpscaleAsync(
        PersistedTask task,
        CancellationToken cancellationToken = default
    )
    {
        return _reroutedUpscaleChannel.Writer.WriteAsync(task, cancellationToken);
    }

    public event Func<PersistedTask, Task>? TaskEnqueuedOrChanged;
    public event Func<PersistedTask, Task>? TaskRemoved;

    private static int? GetChapterId(BaseTask data) => TaskClassifier.GetChapterId(data);

    /// <summary>
    ///     Compare-and-set status transition. Relational providers use a single guarded
    ///     <c>UPDATE</c> so a concurrent delete or status change affects zero rows instead of
    ///     throwing on <c>SaveChanges</c>. The EF in-memory provider (used by some tests) does not
    ///     implement <c>ExecuteUpdate</c>, so it falls back to an equivalent tracked conditional
    ///     update.
    /// </summary>
    private static async Task<int> TryTransitionStatusAsync(
        ApplicationDbContext dbContext,
        int taskId,
        PersistedTaskStatus requiredStatus,
        PersistedTaskStatus newStatus,
        CancellationToken cancellationToken = default
    )
    {
        if (dbContext.Database.IsRelational())
        {
            return await dbContext
                .PersistedTasks.Where(t => t.Id == taskId && t.Status == requiredStatus)
                .ExecuteUpdateAsync(
                    setters => setters.SetProperty(t => t.Status, newStatus),
                    cancellationToken
                );
        }

        PersistedTask? row = await dbContext.PersistedTasks.FirstOrDefaultAsync(
            t => t.Id == taskId && t.Status == requiredStatus,
            cancellationToken
        );
        if (row is null)
        {
            return 0;
        }

        row.Status = newStatus;
        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);
            return 1;
        }
        catch (DbUpdateConcurrencyException)
        {
            dbContext.ChangeTracker.Clear();
            return 0;
        }
    }

    /// <summary>
    ///     Compare-and-set retry transition. <see cref="PersistedTaskStatus.Failed" /> and
    ///     <see cref="PersistedTaskStatus.Canceled" /> are retryable (both expose Retry in the task
    ///     table UI); a row in any other state — notably
    ///     <see cref="PersistedTaskStatus.Completed" /> — is left untouched and affects zero rows.
    ///     Uses the same relational/in-memory split as
    ///     <see cref="TryTransitionStatusAsync" />.
    /// </summary>
    private static async Task<int> TryRetryAsync(
        ApplicationDbContext dbContext,
        int taskId,
        CancellationToken cancellationToken = default
    )
    {
        if (dbContext.Database.IsRelational())
        {
            return await dbContext
                .PersistedTasks.Where(t =>
                    t.Id == taskId
                    && (
                        t.Status == PersistedTaskStatus.Failed
                        || t.Status == PersistedTaskStatus.Canceled
                    )
                )
                .ExecuteUpdateAsync(
                    setters => setters.SetProperty(t => t.Status, PersistedTaskStatus.Pending),
                    cancellationToken
                );
        }

        PersistedTask? row = await dbContext.PersistedTasks.FirstOrDefaultAsync(
            t =>
                t.Id == taskId
                && (
                    t.Status == PersistedTaskStatus.Failed
                    || t.Status == PersistedTaskStatus.Canceled
                ),
            cancellationToken
        );
        if (row is null)
        {
            return 0;
        }

        row.Status = PersistedTaskStatus.Pending;
        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);
            return 1;
        }
        catch (DbUpdateConcurrencyException)
        {
            dbContext.ChangeTracker.Clear();
            return 0;
        }
    }

    /// <summary>
    ///     Compare-and-set order update. See <see cref="TryTransitionStatusAsync" /> for the
    ///     relational/in-memory split.
    /// </summary>
    private static async Task<int> TrySetOrderAsync(
        ApplicationDbContext dbContext,
        int taskId,
        int newOrder,
        CancellationToken cancellationToken = default
    )
    {
        if (dbContext.Database.IsRelational())
        {
            return await dbContext
                .PersistedTasks.Where(t => t.Id == taskId)
                .ExecuteUpdateAsync(
                    setters => setters.SetProperty(t => t.Order, newOrder),
                    cancellationToken
                );
        }

        PersistedTask? row = await dbContext.PersistedTasks.FirstOrDefaultAsync(
            t => t.Id == taskId,
            cancellationToken
        );
        if (row is null)
        {
            return 0;
        }

        row.Order = newOrder;
        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);
            return 1;
        }
        catch (DbUpdateConcurrencyException)
        {
            dbContext.ChangeTracker.Clear();
            return 0;
        }
    }

    private static int CompareChapters(Chapter a, Chapter b)
    {
        if (a.MangaId != b.MangaId)
        {
            return 0;
        }

        var numAStr = ChapterNumberHelper.ExtractChapterNumber(a.FileName);
        var numBStr = ChapterNumberHelper.ExtractChapterNumber(b.FileName);

        if (
            numAStr != null
            && numBStr != null
            && decimal.TryParse(
                numAStr,
                System.Globalization.NumberStyles.Number,
                System.Globalization.CultureInfo.InvariantCulture,
                out decimal numA
            )
            && decimal.TryParse(
                numBStr,
                System.Globalization.NumberStyles.Number,
                System.Globalization.CultureInfo.InvariantCulture,
                out decimal numB
            )
        )
        {
            int comparison = numA.CompareTo(numB);
            if (comparison != 0)
            {
                return comparison;
            }
        }

        return NaturalEntryNameComparer.Instance.Compare(a.FileName, b.FileName);
    }

    /// <summary>
    ///     Serializes the "check the same-chapter conflict, then claim" sequence for one chapter across
    ///     the standard and upscale processors. Without it the two guards are separate read-then-claim
    ///     pairs and can both pass, letting an apply and an upscale run together. The gate is held only
    ///     for the check-and-claim, not for the task's run.
    ///
    ///     <b>Process-local.</b> It is only correct when a single server instance owns the queue: the
    ///     DB guards are a read-then-status-update, not an atomic claim, so two replicas can both read
    ///     "no conflict" and both claim. Running multiple replicas requires a DB-level conditional
    ///     claim (or an advisory lock) instead. Merge cancellation is likewise an in-process token
    ///     cancel and cannot reach an apply running on another replica.
    /// </summary>
    public Task<IDisposable> AcquireChapterGateAsync(
        int chapterId,
        CancellationToken cancellationToken
    ) => _chapterConflictGuard.AcquireChapterGateAsync(chapterId, cancellationToken);
}
