using System.Collections.ObjectModel;
using System.Reactive.Disposables;
using AutoRegisterInject;
using DynamicData;
using DynamicData.Binding;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MangaIngestWithUpscaling.Services.BackgroundTaskQueue;

/// <summary>
///     Central registry of all background tasks with live, read-only filtered/sorted views.
///     Keeps UI consistent without requiring a UI DbContext.
/// </summary>
public class TaskRegistry : IHostedService, IDisposable
{
    private readonly CompositeDisposable _cleanups = new();
    private readonly DistributedUpscaleTaskProcessor _distributedUpscaleProcessor;
    private readonly IServiceScopeFactory _scopeFactory;

    // Serializes everything that reads or mutates the flush state: _tasks.Edit + snapshot rebuild
    // + keyed subscription updates in FlushPendingUpdates, the initial snapshot build and
    // registration in SubscribeResources, and subscription removal on Dispose. Change callbacks
    // never run under this lock.
    private readonly object _registryLock = new();

    private readonly StandardTaskProcessor _standardProcessor;
    private readonly TaskQueue _taskQueue;
    private readonly SourceCache<PersistedTask, int> _tasks = new(x => x.Id);
    private readonly UpscaleTaskProcessor _upscaleProcessor;
    private readonly UnifiedTaskScheduler? _scheduler;
    private readonly ILogger<TaskRegistry>? _logger;
    private readonly PendingTaskChanges _pending = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly List<ResourceSubscription> _subscriptions = [];
    private readonly Dictionary<int, TaskJob> _activeJobs = new();
    private volatile IReadOnlyList<TaskJob> _activeJobsSnapshot = Array.Empty<TaskJob>();

    // A single immutable holder so readers always observe the standard and upscale snapshots from
    // the same generation. Swapped atomically once per rebuild; never null.
    private volatile Snapshots _snapshots = new(
        Array.Empty<PersistedTask>(),
        Array.Empty<PersistedTask>()
    );
    private Task? _flushTask;
    private int _disposed;

    /// <summary>Legacy 6-argument constructor preserved for unit tests and proxy mocks.</summary>
    public TaskRegistry(
        IServiceScopeFactory scopeFactory,
        TaskQueue taskQueue,
        StandardTaskProcessor standardProcessor,
        UpscaleTaskProcessor upscalerProcessor,
        DistributedUpscaleTaskProcessor distributedUpscaleProcessor,
        ILogger<TaskRegistry>? logger = null
    )
        : this(
            scopeFactory,
            taskQueue,
            standardProcessor,
            upscalerProcessor,
            distributedUpscaleProcessor,
            logger,
            scheduler: null
        ) { }

    [ActivatorUtilitiesConstructor]
    public TaskRegistry(
        IServiceScopeFactory scopeFactory,
        TaskQueue taskQueue,
        StandardTaskProcessor standardProcessor,
        UpscaleTaskProcessor upscalerProcessor,
        DistributedUpscaleTaskProcessor distributedUpscaleProcessor,
        ILogger<TaskRegistry>? logger,
        UnifiedTaskScheduler? scheduler
    )
    {
        _scopeFactory = scopeFactory;
        _taskQueue = taskQueue;
        _standardProcessor = standardProcessor;
        _upscaleProcessor = upscalerProcessor;
        _distributedUpscaleProcessor = distributedUpscaleProcessor;
        _logger = logger;
        _scheduler = scheduler;

        // Standard view: non-upscale tasks, sorted by status priority, then Order, then CreatedAt
        _tasks
            .Connect()
            .Filter(t => !TaskQueue.IsUpscaleTask(t.Data))
            .SortAndBind(
                out ReadOnlyObservableCollection<PersistedTask> standard,
                SortExpressionComparer<PersistedTask>
                    .Ascending(x => x.GetStatusSortPriority())
                    .ThenByAscending(x => x.Order)
                    .ThenByAscending(x => x.CreatedAt)
            )
            .Subscribe(_ => { })
            .DisposeWith(_cleanups);
        StandardTasks = standard;

        // Upscale view: upscale tasks, sorted by status priority, then Order, then CreatedAt
        _tasks
            .Connect()
            .Filter(t => TaskQueue.IsUpscaleTask(t.Data))
            .SortAndBind(
                out ReadOnlyObservableCollection<PersistedTask> upscale,
                SortExpressionComparer<PersistedTask>
                    .Ascending(x => x.GetStatusSortPriority())
                    .ThenByAscending(x => x.Order)
                    .ThenByAscending(x => x.CreatedAt)
            )
            .Subscribe(_ => { })
            .DisposeWith(_cleanups);
        UpscaleTasks = upscale;
    }

    public ReadOnlyObservableCollection<PersistedTask> StandardTasks { get; }
    public ReadOnlyObservableCollection<PersistedTask> UpscaleTasks { get; }

    /// <summary>
    ///     Raised once per flush batch after the standard-task view changed. Handlers run on the
    ///     flushing thread, so UI consumers must marshal to their own synchronization context.
    /// </summary>
    public event Action? StandardTasksChanged;

    /// <summary>
    ///     Raised once per flush batch after the upscale-task view changed. Handlers run on the
    ///     flushing thread, so UI consumers must marshal to their own synchronization context.
    /// </summary>
    public event Action? UpscaleTasksChanged;

    /// <summary>Raised when active jobs or connected worker statuses change.</summary>
    public event Action? JobsChanged;

    /// <summary>
    ///     Returns a consistent, sorted snapshot of the standard tasks. The returned array is
    ///     replaced atomically on each flush, so callers can safely enumerate it from any thread.
    /// </summary>
    public IReadOnlyList<PersistedTask> GetStandardSnapshot() => _snapshots.Standard;

    /// <summary>
    ///     Returns a consistent, sorted snapshot of the upscale tasks. The returned array is
    ///     replaced atomically on each flush, so callers can safely enumerate it from any thread.
    /// </summary>
    public IReadOnlyList<PersistedTask> GetUpscaleSnapshot() => _snapshots.Upscale;

    /// <summary>Returns the current active (non-terminal) jobs snapshot for the UI.</summary>
    public IReadOnlyList<TaskJob> GetActiveJobsSnapshot() => _activeJobsSnapshot;

    /// <summary>Returns connected worker snapshots from the unified scheduler.</summary>
    public IReadOnlyList<WorkerStatusSnapshot> GetWorkersSnapshot() =>
        _scheduler?.GetWorkersSnapshot() ?? [];

    /// <summary>Returns current spool pressure state from the unified scheduler.</summary>
    public SpoolPressureLevel GetSpoolPressure() =>
        _scheduler?.SpoolAdmission.GetPressureLevel() ?? SpoolPressureLevel.Normal;

    /// <summary>Cancels all pending or running cancellable tasks belonging to <paramref name="jobId" />.</summary>
    public Task CancelJobAsync(int jobId, CancellationToken cancellationToken = default) =>
        _scheduler is not null
            ? _scheduler.CancelJobAsync(jobId, cancellationToken)
            : Task.CompletedTask;

    /// <summary>
    ///     Queries terminal jobs directly from the database with paging (no hardcoded 100-item
    ///     in-memory cap).
    /// </summary>
    public async Task<(IReadOnlyList<TaskJob> Items, int TotalCount)> QueryTerminalJobsAsync(
        int skip,
        int take,
        TaskJobStatus? statusFilter = null,
        CancellationToken cancellationToken = default
    )
    {
        using IServiceScope scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        IQueryable<TaskJob> query = db
            .TaskJobs.AsNoTracking()
            .Where(j =>
                j.Status == TaskJobStatus.Completed
                || j.Status == TaskJobStatus.Failed
                || j.Status == TaskJobStatus.Canceled
            );

        if (statusFilter.HasValue)
        {
            query = query.Where(j => j.Status == statusFilter.Value);
        }

        int total = await query.CountAsync(cancellationToken).ConfigureAwait(false);
        List<TaskJob> items = await query
            .OrderByDescending(j => j.FinishedAt ?? j.CreatedAt)
            .ThenByDescending(j => j.Id)
            .Skip(Math.Max(0, skip))
            .Take(Math.Clamp(take, 1, 200))
            .Include(j => j.Tasks)
                .ThenInclude(t => t.Dependencies)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        return (items, total);
    }

    /// <summary>
    ///     Subscribes to the registry's resource-lock view for <paramref name="keys" />. The
    ///     returned handle's <see cref="ITaskResourceSubscription.Current" /> is built
    ///     atomically under the same lock as the flush path, so the first snapshot can never mix
    ///     generations with a concurrent flush.
    /// </summary>
    /// <param name="keys">The resource keys to watch.</param>
    /// <param name="onChanged">
    ///     Invoked after each flush whose watched projection changed, outside the registry lock.
    ///     Exceptions are logged and swallowed so one faulty subscriber cannot stop the flush loop
    ///     or the other subscribers.
    /// </param>
    /// <param name="includeProgress">
    ///     When <c>false</c> (the default), notifications fire only when the lock/cancellation
    ///     projection changes; progress values changing alone stays silent. When <c>true</c>,
    ///     progress changes also notify.
    /// </param>
    public ITaskResourceSubscription SubscribeResources(
        IEnumerable<TaskResourceKey> keys,
        Action<TaskResourceSnapshot>? onChanged = null,
        bool includeProgress = false
    )
    {
        ArgumentNullException.ThrowIfNull(keys);
        HashSet<TaskResourceKey> keySet = keys.Distinct().ToHashSet();

        lock (_registryLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                // A disposed registry never flushes again; hand back an inert subscription so a
                // late caller degrades to "nothing locked" instead of hanging on a dead view.
                return new ResourceSubscription(
                    keySet,
                    onChanged,
                    includeProgress,
                    TaskResourceSnapshot.Empty,
                    static _ => { }
                );
            }

            TaskResourceSnapshot initial = BuildSnapshotLocked(keySet);
            ResourceSubscription subscription = new(
                keySet,
                onChanged,
                includeProgress,
                initial,
                RemoveSubscription
            );
            _subscriptions.Add(subscription);
            return subscription;
        }
    }

    private void RemoveSubscription(ResourceSubscription subscription)
    {
        lock (_registryLock)
        {
            _subscriptions.Remove(subscription);
        }
    }

    public void Dispose()
    {
        // The instance is registered both as a plain singleton (TaskRegistry) and as an
        // IHostedService, so the DI container disposes it once per registration. Make the
        // teardown idempotent to avoid calling Cancel() on an already-disposed CTS.
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        // Unsubscribe here as well so disposal without a prior StopAsync cannot leave the queue
        // and processors holding references to this registry. Re-unsubscribing after StopAsync is
        // safe.
        _taskQueue.TaskEnqueuedOrChanged -= OnTaskChanged;
        _taskQueue.TaskRemoved -= OnTaskRemoved;
        _standardProcessor.StatusChanged -= OnTaskChanged;
        _upscaleProcessor.StatusChanged -= OnTaskChanged;
        _distributedUpscaleProcessor.StatusChanged -= OnTaskChanged;
        if (_scheduler is not null)
        {
            _scheduler.TaskChanged -= OnTaskChanged;
            _scheduler.TaskRemoved -= OnTaskRemoved;
            _scheduler.JobChanged -= OnJobChanged;
            _scheduler.WorkersChanged -= OnWorkersChanged;
        }

        _cts.Cancel();

        // Best-effort: let an in-flight flush observe cancellation before the collections it mutates
        // are disposed. Normally StopAsync already awaited the loop; this only matters when Dispose
        // runs on its own. A short timeout prevents disposal from hanging if a flush is stuck.
        try
        {
            _flushTask?.Wait(TimeSpan.FromSeconds(2));
        }
        catch (AggregateException) { }
        catch (ObjectDisposedException) { }

        // No flush runs again; drop the subscriptions so a lingering callback cannot resurrect
        // notifications against disposed collections.
        lock (_registryLock)
        {
            _subscriptions.Clear();
        }

        _cts.Dispose();
        _cleanups.Dispose();
        _tasks.Dispose();
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        // Subscribe before loading the DB snapshot: an event handler only buffers into _pending
        // (no DynamicData mutation), so subscribing first prevents a status transition that fires
        // between the snapshot query and the subscription from being lost. The flush loop, which is
        // the only thing that mutates _tasks, starts after the load.
        _taskQueue.TaskEnqueuedOrChanged += OnTaskChanged;
        _taskQueue.TaskRemoved += OnTaskRemoved;

        _standardProcessor.StatusChanged += OnTaskChanged;
        _upscaleProcessor.StatusChanged += OnTaskChanged;
        _distributedUpscaleProcessor.StatusChanged += OnTaskChanged;
        if (_scheduler is not null)
        {
            _scheduler.TaskChanged += OnTaskChanged;
            _scheduler.TaskRemoved += OnTaskRemoved;
            _scheduler.JobChanged += OnJobChanged;
            _scheduler.WorkersChanged += OnWorkersChanged;
        }

        // Initial load of non-terminal tasks plus standalone legacy (JobId == null) rows for the
        // legacy task tables; terminal DAG job history (JobId != null) is paged directly from the
        // database via QueryTerminalJobsAsync.
        using IServiceScope scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        List<PersistedTask> all = await db
            .PersistedTasks.AsNoTracking()
            .Where(t =>
                t.Status == PersistedTaskStatus.Pending
                || t.Status == PersistedTaskStatus.Processing
                || t.JobId == null
            )
            .ToListAsync(cancellationToken);

        List<TaskJob> activeJobs = await db
            .TaskJobs.AsNoTracking()
            .Include(j => j.Tasks)
                .ThenInclude(t => t.Dependencies)
            .Where(j => j.Status == TaskJobStatus.Pending || j.Status == TaskJobStatus.Processing)
            .OrderByDescending(j => j.CreatedAt)
            .ToListAsync(cancellationToken);
        lock (_registryLock)
        {
            _activeJobs.Clear();
            foreach (TaskJob job in activeJobs)
            {
                _activeJobs[job.Id] = job;
            }

            _activeJobsSnapshot = activeJobs;
        }

        // A row whose $type is unknown (a removed/renamed task type, or a row written by another
        // version) deserializes to a bare BaseTask and will fail when processed. Surface it here so
        // operators notice the stale row instead of only seeing a processing failure later.
        foreach (PersistedTask task in all)
        {
            if (task.Data?.GetType() == typeof(BaseTask))
            {
                _logger?.LogWarning(
                    "Persisted task {TaskId} has an unrecognized payload type and cannot be processed.",
                    task.Id
                );
            }
        }

        _tasks.AddOrUpdate(all);
        RebuildSnapshots();

        _flushTask = RunFlushLoopAsync(_cts.Token);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        // Dispose can run before StopAsync: the instance is registered both as a plain singleton
        // and as an IHostedService, so the container's teardown order is not guaranteed. Treat an
        // already-disposed registry as already stopped instead of cancelling a disposed CTS.
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        _taskQueue.TaskEnqueuedOrChanged -= OnTaskChanged;
        _taskQueue.TaskRemoved -= OnTaskRemoved;
        _standardProcessor.StatusChanged -= OnTaskChanged;
        _upscaleProcessor.StatusChanged -= OnTaskChanged;
        _distributedUpscaleProcessor.StatusChanged -= OnTaskChanged;
        if (_scheduler is not null)
        {
            _scheduler.TaskChanged -= OnTaskChanged;
            _scheduler.TaskRemoved -= OnTaskRemoved;
            _scheduler.JobChanged -= OnJobChanged;
            _scheduler.WorkersChanged -= OnWorkersChanged;
        }

        try
        {
            await _cts.CancelAsync();
        }
        catch (ObjectDisposedException)
        {
            // Lost the race with Dispose; nothing left to stop.
            return;
        }

        if (_flushTask != null)
        {
            try
            {
                await _flushTask;
            }
            catch (OperationCanceledException) { }
        }

        FlushPendingUpdates();
    }

    internal Task OnTaskChanged(PersistedTask task)
    {
        _pending.QueueUpdate(CloneShallow(task));
        return Task.CompletedTask;
    }

    internal Task OnTaskRemoved(PersistedTask task)
    {
        _pending.QueueRemoval(CloneShallow(task));
        return Task.CompletedTask;
    }

    internal Task OnJobChanged(TaskJob job)
    {
        lock (_registryLock)
        {
            bool active = job.Status is TaskJobStatus.Pending or TaskJobStatus.Processing;
            if (active)
            {
                _activeJobs[job.Id] = job;
            }
            else
            {
                _activeJobs.Remove(job.Id);
            }

            _activeJobsSnapshot = _activeJobs
                .Values.OrderByDescending(j => j.CreatedAt)
                .ThenByDescending(j => j.Id)
                .ToArray();
        }

        JobsChanged?.Invoke();
        return Task.CompletedTask;
    }

    internal void OnWorkersChanged() => JobsChanged?.Invoke();

    private async Task RunFlushLoopAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await timer.WaitForNextTickAsync(cancellationToken);
                FlushPendingUpdates();
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger?.LogError(
                    ex,
                    "Error occurred while flushing pending task updates in TaskRegistry"
                );
            }
        }
    }

    internal void FlushPendingUpdates()
    {
        // Disposal may run without StopAsync; once disposed the collections must not be touched,
        // even if the flush loop is mid-tick when cancellation is observed.
        if (Volatile.Read(ref _disposed) != 0 || _pending.IsEmpty)
            return;

        _pending.Drain(
            out List<PersistedTask> itemsToUpdate,
            out List<PersistedTask> itemsToRemove
        );

        if (itemsToUpdate.Count == 0 && itemsToRemove.Count == 0)
            return;

        bool standardChanged = false;
        bool upscaleChanged = false;
        foreach (var item in itemsToRemove.Concat(itemsToUpdate))
        {
            if (item.Data is null)
            {
                // The caller only provided an id (e.g. queue cleanup), so we cannot tell which
                // view it belonged to. Refresh both to stay safe.
                standardChanged = true;
                upscaleChanged = true;
            }
            else if (TaskQueue.IsUpscaleTask(item.Data))
            {
                upscaleChanged = true;
            }
            else
            {
                standardChanged = true;
            }
        }

        List<ResourceSubscription> subscriptionsToNotify = [];
        lock (_registryLock)
        {
            _tasks.Edit(updater =>
            {
                foreach (var item in itemsToRemove)
                {
                    updater.Remove(item.Id);
                }

                if (itemsToUpdate.Count > 0)
                {
                    updater.AddOrUpdate(itemsToUpdate);
                }
            });

            RebuildSnapshots();
            UpdateSubscriptionsLocked(subscriptionsToNotify);
        }

        if (standardChanged)
            StandardTasksChanged?.Invoke();
        if (upscaleChanged)
            UpscaleTasksChanged?.Invoke();

        NotifySubscriptions(subscriptionsToNotify);
    }

    /// <summary>
    ///     Rebuilds every subscription's snapshot from the freshly rebuilt views and collects the
    ///     ones whose watched projection changed. Runs under <c>_registryLock</c>; the callbacks
    ///     themselves run later, outside the lock.
    /// </summary>
    private void UpdateSubscriptionsLocked(List<ResourceSubscription> subscriptionsToNotify)
    {
        foreach (ResourceSubscription subscription in _subscriptions)
        {
            TaskResourceSnapshot snapshot = BuildSnapshotLocked(subscription.Keys);
            subscription.Publish(snapshot);

            if (subscription.LastNotified.SameAs(snapshot, subscription.IncludeProgress))
            {
                continue;
            }

            subscription.LastNotified = snapshot;
            subscriptionsToNotify.Add(subscription);
        }
    }

    /// <summary>
    ///     Runs the collected change callbacks outside <c>_registryLock</c>. A subscriber that
    ///     throws must not take the flush loop or the other subscribers down with it.
    /// </summary>
    private void NotifySubscriptions(List<ResourceSubscription> subscriptionsToNotify)
    {
        foreach (ResourceSubscription subscription in subscriptionsToNotify)
        {
            Action<TaskResourceSnapshot>? callback = subscription.OnChanged;
            if (callback is null)
            {
                continue;
            }

            try
            {
                callback(subscription.Current);
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Task resource subscription callback failed.");
            }
        }
    }

    /// <summary>
    ///     Builds the snapshot for one subscription's key set from the current immutable views.
    ///     Runs under <c>_registryLock</c>. A merge task appears under every watched manga key it
    ///     declares, and the mutation-lock set is answered from the mutation tasks observed for
    ///     this subscription's keys only: a task on an unrelated manga contributes neither an
    ///     entry nor a locked id, so it can never notify or change this subscription's view.
    /// </summary>
    private TaskResourceSnapshot BuildSnapshotLocked(IReadOnlySet<TaskResourceKey> keys)
    {
        Dictionary<TaskResourceKey, List<TaskResourceEntry>> byKey = new();
        HashSet<int> mangaMutationLocked = [];

        foreach (PersistedTask task in _snapshots.Standard.Concat(_snapshots.Upscale))
        {
            IReadOnlyList<TaskResourceKey> effective = TaskLockingPolicy.EffectiveResourceKeys(
                task
            );
            if (effective.Count == 0)
            {
                continue;
            }

            bool isLocking = TaskLockingPolicy.IsLocking(task);
            bool isMangaMutation = TaskLockingPolicy.IsMangaMutationTask(task.Data);
            TaskResourceEntry? entry = null;

            foreach (TaskResourceKey key in effective)
            {
                bool watched = keys.Contains(key);

                if (
                    watched
                    && isLocking
                    && isMangaMutation
                    && key.Kind == TaskResourceKind.Manga
                    && key.Id > 0
                )
                {
                    mangaMutationLocked.Add(key.Id);
                }

                if (!watched)
                {
                    continue;
                }

                entry ??= TaskResourceEntry.FromTask(
                    task,
                    isLocking,
                    isLocking && effective.Count > 0
                );

                if (!byKey.TryGetValue(key, out List<TaskResourceEntry>? list))
                {
                    list = [];
                    byKey[key] = list;
                }

                list.Add(entry);
            }
        }

        // Deterministic order: per-key lists and the flat union sorted by task id, so two
        // snapshots with identical state always compare equal.
        Dictionary<TaskResourceKey, IReadOnlyList<TaskResourceEntry>> orderedByKey = new();
        foreach ((TaskResourceKey key, List<TaskResourceEntry> list) in byKey)
        {
            orderedByKey[key] = list.OrderBy(entry => entry.TaskId).ToList();
        }

        IReadOnlyList<TaskResourceEntry> entries = orderedByKey
            .SelectMany(pair => pair.Value)
            .GroupBy(entry => entry.TaskId)
            .Select(group => group.First())
            .OrderBy(entry => entry.TaskId)
            .ToList();

        return new TaskResourceSnapshot(orderedByKey, entries, mangaMutationLocked);
    }

    /// <summary>
    ///     Rebuilds the immutable snapshots consumed by the UI. Runs on the flush thread and
    ///     swaps the holder atomically, so readers never observe a partially-updated view and can
    ///     never see the standard and upscale views from different generations.
    /// </summary>
    private void RebuildSnapshots()
    {
        _snapshots = new Snapshots(StandardTasks.ToArray(), UpscaleTasks.ToArray());
    }

    private sealed record Snapshots(
        IReadOnlyList<PersistedTask> Standard,
        IReadOnlyList<PersistedTask> Upscale
    );

    private static PersistedTask CloneShallow(PersistedTask src)
    {
        // Shallow copy to avoid EF tracking collisions from different DbContexts
        return new PersistedTask
        {
            Id = src.Id,
            JobId = src.JobId,
            TaskType = src.TaskType,
            Data = src.Data,
            Locality = src.Locality,
            RequiredCapabilities = src.RequiredCapabilities.ToList(),
            PreferredEngineIdentity = src.PreferredEngineIdentity,
            SlotPolicy = src.SlotPolicy,
            SpoolRole = src.SpoolRole,
            DedupKey = src.DedupKey,
            Status = src.Status,
            Priority = src.Priority,
            GroupKey = src.GroupKey,
            SortOrder = src.SortOrder,
            NotBeforeUtc = src.NotBeforeUtc,
            CreatedAt = src.CreatedAt,
            RetryCount = src.RetryCount,
            StartedAt = src.StartedAt,
            ProcessedAt = src.ProcessedAt,
            Order = src.Order,
            AssignedWorkerId = src.AssignedWorkerId,
            Attempt = src.Attempt,
            LastHeartbeatUtc = src.LastHeartbeatUtc,
            LeaseExpiresAtUtc = src.LeaseExpiresAtUtc,
            IsCancellable = src.IsCancellable,
            ErrorSummary = src.ErrorSummary,
            WaitingReason = src.WaitingReason,
            IsRemote = src.IsRemote,
            LastKeepAlive = src.LastKeepAlive,
        };
    }
}

internal static class DisposableExtensions
{
    public static void DisposeWith(this IDisposable disposable, CompositeDisposable cd)
    {
        cd.Add(disposable);
    }
}
