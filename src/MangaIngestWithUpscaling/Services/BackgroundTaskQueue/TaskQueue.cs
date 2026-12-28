using System.Threading.Channels;
using AutoRegisterInject;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.ChapterManagement;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MangaIngestWithUpscaling.Services.BackgroundTaskQueue;

public interface ITaskQueue
{
    Task EnqueueAsync<T>(T taskData)
        where T : BaseTask;
    Task RetryAsync(PersistedTask task);
    Task ReorderTaskAsync(PersistedTask task, int newOrder);
    Task RemoveTaskAsync(PersistedTask task);

    /// <summary>
    ///     Cancels a task that is still Pending, atomically: the conditional delete only affects
    ///     the row while it is still Pending, so a concurrent claim (or removal) wins the race
    ///     instead of having its task deleted out from under it. Never touches a Processing task.
    /// </summary>
    Task<PendingCancelOutcome> TryCancelPendingAsync(int taskId);

    /// <summary>
    ///     Requests cancellation of a task that is currently Processing. Revalidates the fresh
    ///     row (status still Processing) and <see cref="TaskLockingPolicy.CanCancelRunning" />,
    ///     then dispatches to the owning processor's <c>CancelCurrent</c> (the live progress gate
    ///     is enforced there). Pages use this instead of reaching into processor internals. This
    ///     method never persists or mutates the row itself.
    /// </summary>
    Task<RunningCancelOutcome> TryCancelRunningAsync(int taskId);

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

/// <summary>
///     Outcome of <see cref="ITaskQueue.TryCancelPendingAsync" />.
/// </summary>
public enum PendingCancelOutcome
{
    /// <summary>The pending task was cancelled and removed.</summary>
    Removed,

    /// <summary>The row exists but is no longer Pending (claimed, terminal, or cancelled).</summary>
    NotPending,

    /// <summary>No row with that id exists.</summary>
    NotFound,

    /// <summary>The row is Pending but its task type refuses pending cancellation.</summary>
    NotCancellable,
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
    private readonly UnifiedTaskScheduler? _scheduler;

    /// <summary>Legacy 2-argument constructor preserved for unit tests and proxy mocks.</summary>
    public TaskQueue(IServiceScopeFactory scopeFactory, ILogger<TaskQueue> logger)
        : this(scopeFactory, logger, scheduler: null) { }

    [ActivatorUtilitiesConstructor]
    public TaskQueue(
        IServiceScopeFactory scopeFactory,
        ILogger<TaskQueue> logger,
        UnifiedTaskScheduler? scheduler
    )
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _scheduler = scheduler;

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
        if (_scheduler is not null)
        {
            await _scheduler.ReconcileStartupAsync(cancellationToken);
            return;
        }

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
        if (_scheduler is not null)
        {
            await _scheduler.EnqueueAsync(taskData);
            return;
        }

        // The semaphore serializes order computation and is held across the event invocation below.
        // Subscribers (currently only TaskRegistry, which is synchronous) must NOT call back into
        // this method or block on it, otherwise the queue deadlocks.
        await _enqueueSemaphore.WaitAsync();
        try
        {
            using IServiceScope scope = _scopeFactory.CreateScope();
            var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

            // Resource-lock guard: refuse an enqueue that conflicts with an already-locking task
            // on one of the task's manga resources, or with an active deletion marker for them,
            // before any write happens. Resolved with GetService (not GetRequiredService) because
            // tests construct the queue against a bare ServiceCollection that registers no lock
            // service; the guard is simply absent there.
            ITaskLockService? taskLockService =
                scope.ServiceProvider.GetService<ITaskLockService>();
            if (taskLockService is not null)
            {
                await taskLockService.EnsureCanEnqueueAsync(taskData);
            }

            // Capture the manga's file identity for a deletion before anything is written, so a
            // crash mid-deletion (or a restart after the rows are gone) can still recover from
            // the captured paths. Only filled when the manga row is still present; a missing
            // manga leaves the snapshot null and the deletion itself decides what to do.
            if (taskData is DeleteMangaTask deleteTask && deleteTask.RecoverySnapshot is null)
            {
                MangaDeletionRecoverySnapshot? snapshot = await BuildRecoverySnapshotAsync(
                    dbContext,
                    deleteTask.MangaId
                );
                if (snapshot is not null)
                {
                    deleteTask.RecoverySnapshot = snapshot;
                }
            }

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

            // The marker must be visible before the queued deletion can run or race the publish
            // below: mark synchronously now that the row (and its id) exists.
            MarkDeletionMarker(scope.ServiceProvider, taskItem);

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

            // Cleanup removed rows: clear their deletion markers before the removal events so a
            // subscriber observing the removal never sees a marker for a gone row.
            foreach (int removedTaskId in removedTaskIds)
            {
                UnmarkDeletionMarker(scope.ServiceProvider, removedTaskId);
            }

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
        if (_scheduler is not null)
        {
            await _scheduler.MoveToFrontAsync(task, cancellationToken);
            return;
        }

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
        if (_scheduler is not null)
        {
            using IServiceScope policyScope = _scopeFactory.CreateScope();
            var policyDb = policyScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            PersistedTask? policyRow = await policyDb
                .PersistedTasks.AsNoTracking()
                .FirstOrDefaultAsync(t => t.Id == task.Id);
            if (policyRow is not null && !TaskLockingPolicy.CanRemove(policyRow))
            {
                throw new InvalidOperationException(DescribeRemovalRefusal(policyRow));
            }

            await _scheduler.RemoveTasksAsync([task]);
            return;
        }

        using var scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        // Only delete if the row still exists; a concurrent removal or cleanup would otherwise
        // make the delete race. A missing row is success: the desired end state (gone) already
        // holds.
        PersistedTask? existing = await dbContext
            .PersistedTasks.AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == task.Id);
        if (existing is not null)
        {
            // Removal policy, checked against the fresh row (the passed task may be stale):
            // a Processing task must be cancelled first, a Pending task whose type refuses
            // pending cancellation must not be deleted out from under its future run, and a
            // Failed task with retry budget left must stay retryable.
            if (!TaskLockingPolicy.CanRemove(existing))
            {
                throw new InvalidOperationException(DescribeRemovalRefusal(existing));
            }

            // Conditional delete: the predicate matches only the status (and, for a
            // retry-exhausted Failed row, the retry count) the policy check just allowed, so a
            // concurrent claim to Processing between this read and the delete can never delete
            // the claimed row.
            int affected = await DeleteIfPolicyStillMatchesAsync(dbContext, existing);
            if (affected == 0)
            {
                // Someone changed or removed the row between the read and the delete. If it is
                // gone the desired end state already holds: treat the removal as successful. If
                // it survived, the row changed under us (e.g. was claimed): refuse rather than
                // delete it.
                bool stillExists = await dbContext
                    .PersistedTasks.AsNoTracking()
                    .AnyAsync(t => t.Id == task.Id);
                if (stillExists)
                {
                    throw new InvalidOperationException(
                        $"Task {task.Id} changed state after the removal check; nothing was "
                            + "removed. Retry the operation."
                    );
                }

                _logger.LogDebug(
                    "Task {TaskId} was already removed by a concurrent operation.",
                    task.Id
                );
            }
        }

        // The row is confirmed gone (deleted here, already gone, or never existed): clear the
        // deletion marker idempotently before the removal is mirrored. A policy refusal above
        // throws before this point, so a refused removal never clears the marker.
        UnmarkDeletionMarker(scope.ServiceProvider, task.Id);

        RemoveFromInMemoryQueues(task.Id);

        // Notify listeners about the removal
        await RaiseTaskRemovedAsync(task);
    }

    /// <summary>
    ///     The removal-refusal message for a row <see cref="TaskLockingPolicy.CanRemove" />
    ///     rejects, per the status that blocked it.
    /// </summary>
    private static string DescribeRemovalRefusal(PersistedTask task) =>
        task.Status switch
        {
            PersistedTaskStatus.Processing =>
                $"Task {task.Id} is processing and cannot be removed; cancel it first.",
            PersistedTaskStatus.Failed =>
                $"Task {task.Id} ({task.Data?.GetType().Name}) failed with retry budget left and "
                    + "cannot be removed; let it exhaust its retries first.",
            _ => $"Task {task.Id} ({task.Data?.GetType().Name}) cannot be removed while "
                + "it is pending.",
        };

    public async Task RemoveTasksAsync(IEnumerable<PersistedTask> tasks)
    {
        if (_scheduler is not null)
        {
            await _scheduler.RemoveTasksAsync(tasks);
            return;
        }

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

            // The row is gone: clear its deletion marker before the removal is mirrored.
            UnmarkDeletionMarker(scope.ServiceProvider, task.Id);

            RemoveFromInMemoryQueues(task.Id);
            await RaiseTaskRemovedAsync(task);
        }
    }

    /// <inheritdoc />
    /// <remarks>
    ///     The delete is a conditional <c>DELETE ... WHERE Id = ? AND Status = Pending</c> so a
    ///     concurrent <see cref="TaskPersistenceService.ClaimTaskAsync" /> (or removal) wins the
    ///     race instead of having its task deleted out from under it; a Processing row is never
    ///     touched. Only a successful delete removes the in-memory copy and raises the removal
    ///     event.
    /// </remarks>
    public async Task<PendingCancelOutcome> TryCancelPendingAsync(int taskId)
    {
        if (_scheduler is not null)
        {
            return await _scheduler.TryCancelPendingAsync(taskId);
        }

        using IServiceScope scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        PersistedTask? row = await dbContext
            .PersistedTasks.AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == taskId);

        if (row is null)
        {
            return PendingCancelOutcome.NotFound;
        }

        if (row.Status != PersistedTaskStatus.Pending)
        {
            return PendingCancelOutcome.NotPending;
        }

        if (!TaskLockingPolicy.CanCancelPending(row))
        {
            return PendingCancelOutcome.NotCancellable;
        }

        int affected;
        if (dbContext.Database.IsRelational())
        {
            affected = await dbContext
                .PersistedTasks.Where(t =>
                    t.Id == taskId && t.Status == PersistedTaskStatus.Pending
                )
                .ExecuteDeleteAsync();
        }
        else
        {
            // The in-memory provider (used by some tests) does not implement ExecuteDelete, so
            // fall back to the equivalent tracked conditional delete used by the Try* helpers.
            PersistedTask? tracked = await dbContext.PersistedTasks.FirstOrDefaultAsync(t =>
                t.Id == taskId && t.Status == PersistedTaskStatus.Pending
            );
            if (tracked is null)
            {
                affected = 0;
            }
            else
            {
                dbContext.PersistedTasks.Remove(tracked);
                try
                {
                    await dbContext.SaveChangesAsync();
                    affected = 1;
                }
                catch (DbUpdateConcurrencyException)
                {
                    dbContext.ChangeTracker.Clear();
                    affected = 0;
                }
            }
        }

        if (affected == 0)
        {
            // Someone claimed, completed or removed the row between the read and the delete.
            // Report what the row is now so the caller can tell "lost the race" from "gone".
            // A lost race must NOT unmark: the winner of the race owns the row (and its marker).
            bool stillExists = await dbContext
                .PersistedTasks.AsNoTracking()
                .AnyAsync(t => t.Id == taskId);
            return stillExists ? PendingCancelOutcome.NotPending : PendingCancelOutcome.NotFound;
        }

        // The pending deletion is gone: clear its marker synchronously before the removal is
        // mirrored, so no publish can observe a marker for a row that no longer exists.
        UnmarkDeletionMarker(scope.ServiceProvider, taskId);

        RemoveFromInMemoryQueues(taskId);
        await RaiseTaskRemovedAsync(row);
        return PendingCancelOutcome.Removed;
    }

    /// <inheritdoc />
    public async Task<RunningCancelOutcome> TryCancelRunningAsync(int taskId)
    {
        if (_scheduler is not null && _scheduler.IsTaskRunning(taskId))
        {
            return await _scheduler.TryCancelRunningAsync(taskId);
        }

        using IServiceScope scope = _scopeFactory.CreateScope();

        // Fresh row revalidation: the passed id may be stale, and only a row that is still
        // Processing may be cancelled as "running". This method persists nothing itself; the
        // owning processor's CancelCurrent enforces the live progress gate and any persistence
        // of its own.
        PersistedTask? row = await scope
            .ServiceProvider.GetRequiredService<ApplicationDbContext>()
            .PersistedTasks.AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == taskId);

        if (row is null)
        {
            return RunningCancelOutcome.NotFound;
        }

        if (row.Status != PersistedTaskStatus.Processing)
        {
            return RunningCancelOutcome.NotProcessing;
        }

        if (!TaskLockingPolicy.CanCancelRunning(row))
        {
            return RunningCancelOutcome.NotCancellable;
        }

        // Dispatch to whichever processor owns the task. Resolved with GetService because tests
        // construct the queue against a bare ServiceCollection that registers no processors.
        StandardTaskProcessor? standardProcessor =
            scope.ServiceProvider.GetService<StandardTaskProcessor>();
        if (standardProcessor is not null && standardProcessor.CancelCurrent(row))
        {
            return RunningCancelOutcome.Requested;
        }

        UpscaleTaskProcessor? upscaleProcessor =
            scope.ServiceProvider.GetService<UpscaleTaskProcessor>();
        if (upscaleProcessor is not null && upscaleProcessor.CancelCurrent(row))
        {
            return RunningCancelOutcome.Requested;
        }

        DistributedUpscaleTaskProcessor? distributedProcessor =
            scope.ServiceProvider.GetService<DistributedUpscaleTaskProcessor>();
        if (distributedProcessor is not null && await distributedProcessor.CancelCurrent(row))
        {
            return RunningCancelOutcome.Requested;
        }

        return RunningCancelOutcome.NotCancellable;
    }

    /// <summary>
    ///     Captures the manga's current file identity (library id plus every chapter's relative
    ///     path, file name and upscaled flag) for a deletion recovery snapshot. Returns null when
    ///     the manga row is already gone, leaving the caller's snapshot untouched.
    /// </summary>
    private static async Task<MangaDeletionRecoverySnapshot?> BuildRecoverySnapshotAsync(
        ApplicationDbContext dbContext,
        int mangaId
    )
    {
        // Project to a plain shape first: the record constructors are not translatable by EF.
        var manga = await dbContext
            .MangaSeries.AsNoTracking()
            .Where(m => m.Id == mangaId)
            .Select(m => new
            {
                m.LibraryId,
                Chapters = m
                    .Chapters.OrderBy(c => c.Id)
                    .Select(c => new
                    {
                        c.Id,
                        c.RelativePath,
                        c.FileName,
                        c.IsUpscaled,
                    })
                    .ToList(),
            })
            .FirstOrDefaultAsync();

        if (manga is null)
        {
            return null;
        }

        return new MangaDeletionRecoverySnapshot(
            manga.LibraryId,
            manga
                .Chapters.Select(c => new MangaDeletionRecoveryChapter(
                    c.Id,
                    c.RelativePath,
                    c.FileName,
                    c.IsUpscaled
                ))
                .ToList()
        );
    }

    /// <summary>
    ///     Marks the manga of a <see cref="DeleteMangaTask" /> row for deletion in the singleton
    ///     in-memory marker service (idempotent re-mark; a non-delete payload is a no-op). The
    ///     marker is keyed by the task id, so two concurrent deletion tasks cannot clear each
    ///     other's markers. Resolved with GetService because tests construct the queue against a
    ///     bare ServiceCollection that registers no marker service.
    /// </summary>
    private static void MarkDeletionMarker(IServiceProvider serviceProvider, PersistedTask task)
    {
        IDeletionMarkerManager? markers = serviceProvider.GetService<IDeletionMarkerManager>();
        if (markers is null || task.Data is not DeleteMangaTask deleteTask)
        {
            return;
        }

        markers.MarkMangaForDeletion(
            task.Id,
            deleteTask.MangaId,
            deleteTask.RecoverySnapshot?.LibraryId,
            deleteTask.RecoverySnapshot?.Chapters.Select(c => c.ChapterId).ToArray()
        );
    }

    /// <summary>
    ///     Clears the deletion marker owned by <paramref name="taskId" />. Safe no-op for an
    ///     unknown or non-delete task id; clearing a stale marker is idempotent.
    /// </summary>
    private static void UnmarkDeletionMarker(IServiceProvider serviceProvider, int taskId)
    {
        serviceProvider.GetService<IDeletionMarkerManager>()?.UnmarkMangaForDeletion(taskId);
    }

    /// <summary>
    ///     Deletes the rows for <paramref name="ids" /> that the removal policy allows, one
    ///     conditional delete per row: the predicate matches only the status (and, for a
    ///     retry-exhausted Failed row, the retry count) that was just checked, so a concurrent
    ///     claim (or any other status change) between the read and the delete can never delete a
    ///     row the policy rejected. Rows that are not removable (Processing, non-cancellable
    ///     pending, retryable Failed) are skipped and reported as not gone so the caller keeps
    ///     them visible; rows that vanished concurrently are gone (success).
    /// </summary>
    /// <returns>
    ///     The ids that are confirmed gone: already absent, or actually deleted by this call.
    /// </returns>
    private async Task<HashSet<int>> DeleteExistingRowsAsync(
        ApplicationDbContext dbContext,
        List<int> ids
    )
    {
        HashSet<int> confirmedGone = new();

        // Load the current rows once; ids that are already absent are confirmed gone because the
        // desired end state (gone) already holds.
        var existing = new List<PersistedTask>(ids.Count);
        foreach (int[] chunk in ids.Chunk(500))
        {
            existing.AddRange(
                await dbContext.PersistedTasks.Where(t => chunk.Contains(t.Id)).ToListAsync()
            );
        }

        HashSet<int> foundIds = existing.Select(t => t.Id).ToHashSet();
        foreach (int id in ids)
        {
            if (!foundIds.Contains(id))
            {
                confirmedGone.Add(id);
            }
        }

        foreach (PersistedTask row in existing)
        {
            // Removal policy (see TaskLockingPolicy.CanRemove): only terminal rows, pending rows
            // whose task type allows pending cancellation, and retry-exhausted Failed rows may be
            // deleted here. Everything else is skipped and left in the in-memory queue.
            if (!TaskLockingPolicy.CanRemove(row))
            {
                _logger.LogError(
                    "Task {TaskId} is {Status} and cannot be removed; leaving it in the in-memory queue.",
                    row.Id,
                    row.Status
                );
                continue;
            }

            int affected;
            try
            {
                affected = await DeleteIfPolicyStillMatchesAsync(dbContext, row);
            }
            catch (Exception ex)
            {
                // A delete that never ran (or failed midway) cannot confirm the row gone: the
                // caller keeps it visible instead of tombstoning a row that survived.
                _logger.LogError(
                    ex,
                    "Failed to delete task {TaskId}; leaving it in the in-memory queue.",
                    row.Id
                );
                continue;
            }

            if (affected > 0)
            {
                confirmedGone.Add(row.Id);
                continue;
            }

            // The row changed or vanished between the read and the conditional delete. Reload to
            // decide: gone is success; survived means a concurrent change (e.g. a claim) won the
            // race, so the row stays visible.
            bool stillExists = await dbContext
                .PersistedTasks.AsNoTracking()
                .AnyAsync(t => t.Id == row.Id);
            if (!stillExists)
            {
                confirmedGone.Add(row.Id);
            }
            else
            {
                _logger.LogWarning(
                    "Task {TaskId} changed state after the removal check; leaving it in the in-memory queue.",
                    row.Id
                );
            }
        }

        return confirmedGone;
    }

    /// <summary>
    ///     Deletes <paramref name="row" /> only while it still matches the policy decision taken
    ///     from the freshly read row: the predicate pins the status (and, for a Failed row, the
    ///     retry count) so a concurrent claim to Processing or a concurrent retry affects zero
    ///     rows instead of being deleted. Relational providers use a single conditional DELETE;
    ///     the non-relational fallback re-reads under the same predicate with a tracked delete and
    ///     treats a concurrency conflict as "someone else won".
    /// </summary>
    /// <returns>1 when the row was deleted, 0 when it no longer matches the predicate.</returns>
    private static async Task<int> DeleteIfPolicyStillMatchesAsync(
        ApplicationDbContext dbContext,
        PersistedTask row
    )
    {
        if (dbContext.Database.IsRelational())
        {
            return await BuildRemovalQuery(dbContext, row.Id, row.Status, row.RetryCount)
                .ExecuteDeleteAsync();
        }

        PersistedTask? tracked = await BuildRemovalQuery(
                dbContext,
                row.Id,
                row.Status,
                row.RetryCount
            )
            .FirstOrDefaultAsync();
        if (tracked is null)
        {
            return 0;
        }

        dbContext.PersistedTasks.Remove(tracked);
        try
        {
            await dbContext.SaveChangesAsync();
            return 1;
        }
        catch (DbUpdateConcurrencyException)
        {
            dbContext.ChangeTracker.Clear();
            return 0;
        }
    }

    /// <summary>
    ///     The conditional-delete query for one removable row: the id plus exactly the status the
    ///     policy check allowed. A retry-exhausted Failed row also pins its retry count, because a
    ///     concurrent retry would make the row Pending (and locking) again.
    /// </summary>
    private static IQueryable<PersistedTask> BuildRemovalQuery(
        ApplicationDbContext dbContext,
        int id,
        PersistedTaskStatus status,
        int retryCount
    )
    {
        IQueryable<PersistedTask> query = dbContext.PersistedTasks.Where(t => t.Id == id);
        switch (status)
        {
            case PersistedTaskStatus.Pending:
                query = query.Where(t => t.Status == PersistedTaskStatus.Pending);
                break;
            case PersistedTaskStatus.Failed:
                query = query.Where(t =>
                    t.Status == PersistedTaskStatus.Failed && t.RetryCount == retryCount
                );
                break;
            default: // Completed / Canceled
                query = query.Where(t => t.Status == status);
                break;
        }

        return query;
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

    /// <summary>
    ///     Resource-lock guard for resurrecting a task (a retry or a replay): the task must not
    ///     run into another locking task's resources (or into an active deletion of them), so the
    ///     resurrection is refused when the lock service rejects the enqueue check. The task's
    ///     own row is excluded through the ambient execution context, so a retryable row that
    ///     still holds its lock never locks itself out. With no lock service registered (bare
    ///     test containers) the resurrection is always allowed.
    /// </summary>
    /// <returns>
    ///     <c>true</c> when the resurrection may proceed; <c>false</c> when a guard refused it —
    ///     the refusal is logged and the row's status/retry state is left untouched.
    /// </returns>
    private async Task<bool> TryEnsureCanResurrectAsync(IServiceScope scope, PersistedTask task)
    {
        if (task.Data is null)
        {
            // Nothing to arbitrate: a payload-less row fails visibly when the processor picks it
            // up, so the resurrection guard stays out of the way.
            return true;
        }

        ITaskLockService? taskLockService = scope.ServiceProvider.GetService<ITaskLockService>();
        if (taskLockService is null)
        {
            return true;
        }

        try
        {
            using (TaskExecutionContext.Begin(task.Id))
            {
                await taskLockService.EnsureCanEnqueueAsync(task.Data);
            }

            return true;
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogWarning(
                ex,
                "Task {TaskId} was not resurrected; a resource-lock guard refused it.",
                task.Id
            );
            return false;
        }
    }

    /// <summary>
    ///     Clears the runtime cancellation gate of a task's payload before it runs again. The task
    ///     type's static <see cref="BaseTask.CanCancelRunning" /> rule decides the fresh gate; a
    ///     payload that cannot be read has no gate to reset.
    /// </summary>
    private static void ResetRuntimeCancellationState(PersistedTask task)
    {
        if (task.Data is not null)
        {
            task.Data.Progress.ResetRuntimeState(task.Data.CanCancelRunning);
        }
    }

    public async Task RetryAsync(PersistedTask task)
    {
        if (_scheduler is not null)
        {
            await _scheduler.RetryAsync(task);
            return;
        }

        using var scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        // Resource-lock guard: a retry resurrects the task into the queue, so it must not run
        // into another locking task's resources (or into an active deletion of its manga). The
        // task's own row is excluded through the ambient execution context: a retryable Failed
        // row still holds its lock until the budget is exhausted and must not lock itself out.
        // Resolved with GetService (not GetRequiredService) because tests construct the queue
        // against a bare ServiceCollection that registers no lock service. Not taken under the
        // enqueue semaphore: the guard opens its own scope and context, so no deadlock.
        if (!await TryEnsureCanResurrectAsync(scope, task))
        {
            return;
        }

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

        // The row is Pending again: (re-)mark a deletion before it is re-offered to the queue.
        // Idempotent for an already-marked row, and this is what activates a Canceled -> Pending
        // resurrection of a deletion.
        MarkDeletionMarker(scope.ServiceProvider, task);

        task.Status = PersistedTaskStatus.Pending;

        // A retried task must not inherit the previous attempt's cancellation gate state
        // (requested cancel, finalizing phase, or a closed gate).
        ResetRuntimeCancellationState(task);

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

            // Resource-lock guard: the replay re-offers the task to the queue, so it must not
            // run into another locking task's resources (or an active deletion of them). A
            // refused task keeps its row status/retry state and is re-checked by a later replay.
            if (!await TryEnsureCanResurrectAsync(scope, task))
            {
                continue;
            }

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

            // Replayed tasks start from a clean cancellation gate: a stranded attempt's cancel
            // request or finalizing phase must not suppress the replay.
            ResetRuntimeCancellationState(task);

            // (Re-)mark a replayed deletion before it is offered to the queue. Covers Pending and
            // Failed -> Pending transitions and is idempotent with the startup seed; tasks refused
            // by the guard above never reach here.
            MarkDeletionMarker(scope.ServiceProvider, task);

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
