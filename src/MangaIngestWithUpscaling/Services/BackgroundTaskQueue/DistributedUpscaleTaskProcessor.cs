using System.Threading.Channels;
using AutoRegisterInject;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.Analysis;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.ChapterManagement;
using MangaIngestWithUpscaling.Services.Integrations;
using MangaIngestWithUpscaling.Services.LibraryIntegrity;
using MangaIngestWithUpscaling.Services.MetadataHandling;
using MangaIngestWithUpscaling.Services.RepairServices;
using MangaIngestWithUpscaling.Services.Upscaling;
using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Data.Analysis;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.Analysis;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling.Spool;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace MangaIngestWithUpscaling.Services.BackgroundTaskQueue;

public class DistributedUpscaleTaskProcessor : BackgroundService
{
    private readonly TaskQueue taskQueue;
    private readonly IServiceScopeFactory scopeFactory;
    private readonly IOptions<UpscalerConfig> upscalerConfig;
    private readonly ILogger<DistributedUpscaleTaskProcessor> logger;
    private readonly ITaskPersistenceService taskPersistenceService;
    private readonly UnifiedTaskScheduler scheduler;
    private readonly IOriginalArchiveIndexCache? originalArchiveIndexCache;
    private readonly Lock _lock = new();

    [ActivatorUtilitiesConstructor]
    public DistributedUpscaleTaskProcessor(
        TaskQueue taskQueue,
        IServiceScopeFactory scopeFactory,
        IOptions<UpscalerConfig> upscalerConfig,
        ILogger<DistributedUpscaleTaskProcessor> logger,
        ITaskPersistenceService taskPersistenceService,
        UnifiedTaskScheduler scheduler,
        IOriginalArchiveIndexCache? originalArchiveIndexCache = null
    )
    {
        this.taskQueue = taskQueue;
        this.scopeFactory = scopeFactory;
        this.upscalerConfig = upscalerConfig;
        this.logger = logger;
        this.taskPersistenceService = taskPersistenceService;
        this.scheduler = scheduler;
        this.originalArchiveIndexCache = originalArchiveIndexCache;
    }

    /// <summary>
    ///     How long a task the apply guard deferred waits before it is re-offered. Re-enqueuing it
    ///     immediately would put it back at the head of the queue (<c>DequeueUpscale</c> always returns
    ///     the minimum), so every worker request would re-pick and re-defer it and starve every task
    ///     behind it. Waiting lets those be served; the row stays Pending in the DB throughout.
    /// </summary>
    private static readonly TimeSpan DeferredTaskReofferInterval = TimeSpan.FromSeconds(10);

    private readonly Channel<(
        TaskCompletionSource<PersistedTask>,
        CancellationToken
    )> _taskRequests = Channel.CreateUnbounded<(
        TaskCompletionSource<PersistedTask>,
        CancellationToken
    )>();

    /// <summary>
    ///     Consecutive transient preparation failures per repair task. A permanently unreadable source
    ///     (<c>PageDifferenceResult.ReadFailed</c>) otherwise defers the claimed task without ever
    ///     consuming a retry budget, so the task can neither complete nor fail. The counter is
    ///     incremented on each deferral and the task is failed once it reaches the task's
    ///     <see cref="BaseTask.RetryFor" /> budget; a successful read clears the streak. It is
    ///     process-local, matching the repair state beside it and the supported single-replica
    ///     deployment.
    /// </summary>
    private readonly Dictionary<int, int> transientPreparationFailures = new();

    /// <summary>
    ///     Task ids whose page-spool drop failure has already been logged, so a repeated failure for
    ///     one task does not flood the log. Entries are cleared when a later drop for the same task
    ///     succeeds, so the set stays bounded by the tasks currently failing to drop.
    /// </summary>
    private readonly HashSet<int> warnedSpoolDropFailures = new();

    private readonly Dictionary<int, PersistedTask> runningTasks = new();

    /// <summary>
    ///     Ids claimed by this processor but not yet handed off to a worker. A claimed task is put
    ///     into <see cref="runningTasks" /> immediately so cancellation can see it, but its
    ///     <see cref="PersistedTask.LastKeepAlive" /> is not refreshed while remote preparation runs
    ///     (there is no worker and no heartbeat yet). The reaper must not treat such a task as dead,
    ///     or it would requeue a task that is still being prepared and dispatch it twice.
    /// </summary>
    private readonly HashSet<int> awaitingHandoff = new();

    private CancellationToken serviceStoppingToken;

    public event Func<PersistedTask, Task>? StatusChanged;

    /// <summary>
    /// Cancels the current task if it matches the given task and the task accepts cancellation.
    /// The task is necessary to prevent canceling another if the task has already been processed.
    /// Otherwise, consistency issues may arise.
    /// </summary>
    /// <param name="checkAgainst">The task to check against if it is still the current task. Does so by using the Id.</param>
    /// <returns>
    ///     <c>true</c> when the guarded cancel was requested for a tracked task; <c>false</c> when
    ///     the task is not tracked, its type refuses running cancellation, it is in its
    ///     non-cancellable phase, or the persistence of the cancel failed. A refused or failed
    ///     cancel neither persists a status nor severs tracking.
    /// </returns>
    public virtual async Task<bool> CancelCurrent(PersistedTask checkAgainst)
    {
        PersistedTask? currentTask;
        using (_lock.EnterScope())
        {
            if (
                !runningTasks.TryGetValue(checkAgainst.Id, out currentTask)
                || currentTask.Id != checkAgainst.Id
            )
            {
                return false;
            }
        }

        // Cooperative gate: never persist a cancel or drop tracking for a task that refuses it.
        // The payload is captured in a local so the null check cannot mark the payload path as
        // maybe-null for the snapshot assignment further down.
        BaseTask? trackedData = currentTask.Data;
        if (trackedData is not null)
        {
            if (!TaskLockingPolicy.CanCancelRunning(currentTask))
            {
                return false;
            }

            if (!trackedData.Progress.TryRequestCancellation())
            {
                return false;
            }
        }

        int affected;
        try
        {
            affected = await taskPersistenceService.CancelTaskAsync(checkAgainst.Id);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to cancel task {TaskId}.", checkAgainst.Id);
            // The request was accepted on the gate but never persisted: clear it so the UI does
            // not stay stuck on "Cancelling" and a second cancel can be requested. A finalizing
            // gate refuses the abort and is left untouched.
            trackedData?.Progress.TryAbortCancellationRequest();
            return false;
        }

        PersistedTask? canceled = null;
        using (_lock.EnterScope())
        {
            // Re-check under the lock: the task may have completed/failed while the guarded cancel
            // was in flight, in which case it is already removed and nothing was canceled. Only
            // mirror a Canceled state when the guarded write actually applied.
            if (
                runningTasks.TryGetValue(checkAgainst.Id, out var tracked)
                && ReferenceEquals(tracked, currentTask)
            )
            {
                if (affected > 0)
                {
                    tracked.Status = PersistedTaskStatus.Canceled;
                    canceled = tracked;
                }

                // Keep the reaper exclusion in sync with the removal; a canceled task must never be
                // selected as a dead task afterwards.
                awaitingHandoff.Remove(checkAgainst.Id);
                runningTasks.Remove(checkAgainst.Id);
            }
        }

        // The guarded cancel is the write that took effect, so the UI must be told about Canceled
        // even when TaskCompleted raced us and already dropped the task from runningTasks (its own
        // guarded completion then affects no row and emits nothing). The removed reference is gone
        // from tracking, so emit a shallow snapshot built from the task captured up front. When
        // affected == 0 a terminal state already won, so nothing is emitted and a contradictory
        // status can never be raised.
        if (affected > 0 && canceled == null)
        {
            canceled = new PersistedTask
            {
                Id = currentTask.Id,
                Data = currentTask.Data,
                Status = PersistedTaskStatus.Canceled,
                CreatedAt = currentTask.CreatedAt,
                RetryCount = currentTask.RetryCount,
                ProcessedAt = currentTask.ProcessedAt,
                Order = currentTask.Order,
                LastKeepAlive = currentTask.LastKeepAlive,
            };
        }

        CleanupRepairFiles(checkAgainst.Id, logger);
        // A canceled task can be re-dispatched, so seal its attempt Interrupted (resumable) instead
        // of deleting it.
        DropPageSpool(checkAgainst.Id, PageSpoolState.Interrupted, logger);

        if (affected == 0)
        {
            // The guarded write affected no row: the task already reached a terminal state, so
            // nothing was canceled and no Canceled status may be raised. Clear the gate's cancel
            // request so a stale "Cancelling" state cannot survive the refusal.
            trackedData?.Progress.TryAbortCancellationRequest();
            return false;
        }

        // Raise the event after releasing _lock: a subscriber that re-enters the processor (e.g. to
        // query running state) must never be able to deadlock the processor by calling back in.
        if (canceled != null)
        {
            _ = scheduler.NotifyExternalTaskChangedAsync(canceled);
            _ = StatusChanged?.Invoke(canceled);
        }

        return true;
    }

    private Task OnTaskRemoved(PersistedTask task)
    {
        // Removal is authoritative and the row is already gone, so this must not write a status.
        // It also runs while TaskQueue._enqueueSemaphore is held (for the cleanup-driven removal),
        // so it stays synchronous and fast instead of awaiting a database write.
        ForgetTask(task.Id);
        return Task.CompletedTask;
    }

    /// <summary>
    ///     Stops tracking a task whose row has already been removed so remote workers stop receiving
    ///     keep-alives for it. Unlike <see cref="CancelCurrent" /> this never persists a status: the
    ///     row no longer exists, so a write would be both pointless and a concurrency hazard.
    /// </summary>
    public void ForgetTask(int taskId)
    {
        // The row is gone, so any page spool for it is orphaned; seal the attempt Interrupted and let
        // the spool sweep reclaim it rather than deleting its directory inline.
        DropPageSpool(taskId, PageSpoolState.Interrupted, logger);

        if (!RemoveFromRunningTasks(taskId))
        {
            return;
        }

        CleanupRepairFiles(taskId, logger);
    }

    /// <summary>
    ///     Persists a terminal <see cref="PersistedTaskStatus.Completed" /> state and drops the task
    ///     from the running set. Used by the skip/terminal branches that previously only mutated the
    ///     in-memory task, which left the database row stuck in <see cref="PersistedTaskStatus.Processing" />.
    /// </summary>
    private async Task PersistCompletedAsync(
        PersistedTask task,
        CancellationToken cancellationToken
    )
    {
        RemoveFromRunningTasks(task.Id);

        int affected;
        try
        {
            affected = await taskPersistenceService.CompleteTaskAsync(task.Id, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to persist completion of task {TaskId}.", task.Id);
            return;
        }

        // A guarded terminal write affects no row when the task is already terminal. The database
        // is the source of truth then, so do not overwrite the in-memory/UI state.
        if (affected == 0)
        {
            return;
        }

        task.Status = PersistedTaskStatus.Completed;
        task.ProcessedAt = DateTime.UtcNow;
        await scheduler.NotifyExternalTaskChangedAsync(task);
        _ = StatusChanged?.Invoke(task);
    }

    /// <summary>
    ///     Persists a terminal <see cref="PersistedTaskStatus.Failed" /> state and drops the task from
    ///     the running set. See <see cref="PersistCompletedAsync" /> for why this is needed.
    /// </summary>
    private async Task PersistFailedAsync(PersistedTask task, CancellationToken cancellationToken)
    {
        RemoveFromRunningTasks(task.Id);

        int affected;
        try
        {
            affected = await taskPersistenceService.FailTaskAsync(task.Id, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to persist failure of task {TaskId}.", task.Id);
            return;
        }

        if (affected == 0)
        {
            return;
        }

        task.Status = PersistedTaskStatus.Failed;
        task.ProcessedAt = DateTime.UtcNow;
        task.RetryCount++;
        await scheduler.NotifyExternalTaskChangedAsync(task);
        _ = StatusChanged?.Invoke(task);
    }

    internal bool RemoveFromRunningTasks(
        int taskId,
        string expectedWorkerId,
        int? expectedAttempt = null
    )
    {
        if (string.IsNullOrWhiteSpace(expectedWorkerId))
        {
            return false;
        }

        using (_lock.EnterScope())
        {
            if (!runningTasks.TryGetValue(taskId, out PersistedTask? tracked))
            {
                return false;
            }

            bool sameOwner =
                string.Equals(tracked.AssignedWorkerId, expectedWorkerId, StringComparison.Ordinal)
                && (!expectedAttempt.HasValue || tracked.Attempt == expectedAttempt.Value);
            // GetTaskForWorkerAsync stores the shared lease.Task reference; ReleaseTaskForPauseAsync
            // clears AssignedWorkerId and sets Status = Pending before DisconnectWorkerAsync invokes
            // onTaskReleased. Matching the exact Attempt ensures we only untrack that released task
            // and never a newer claim (which has Attempt + 1 and a non-null AssignedWorkerId).
            bool justReleasedSameAttempt =
                expectedAttempt.HasValue
                && tracked.Attempt == expectedAttempt.Value
                && tracked.AssignedWorkerId is null
                && tracked.Status == PersistedTaskStatus.Pending;

            if (!sameOwner && !justReleasedSameAttempt)
            {
                return false;
            }

            awaitingHandoff.Remove(taskId);
            return runningTasks.Remove(taskId);
        }
    }

    private bool RemoveFromRunningTasks(int taskId)
    {
        using (_lock.EnterScope())
        {
            awaitingHandoff.Remove(taskId);
            return runningTasks.Remove(taskId);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        serviceStoppingToken = stoppingToken;

        // Removal is an authoritative stop signal: if the queue removes a task that is currently
        // being processed remotely, stop tracking it and cancel it in the database.
        taskQueue.TaskRemoved += OnTaskRemoved;

        _ = Task.Run(
            async () =>
            {
                using var cleanDeadTasksTimer = new PeriodicTimer(TimeSpan.FromSeconds(10));
                try
                {
                    while (
                        !stoppingToken.IsCancellationRequested
                        && await cleanDeadTasksTimer.WaitForNextTickAsync(stoppingToken)
                    )
                    {
                        try
                        {
                            await ReapDeadTasksAsync(stoppingToken);
                        }
                        catch (OperationCanceledException)
                        {
                            break;
                        }
                        catch (Exception ex)
                        {
                            // A single transient failure (e.g. DbUpdateConcurrencyException from a
                            // concurrently deleted row) must not kill the reaper; retry next tick.
                            logger.LogError(
                                ex,
                                "Failed to reap dead tasks; the reaper will retry on the next tick."
                            );
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    // Shutdown: WaitForNextTickAsync throws when stoppingToken is canceled.
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Dead task reaper terminated unexpectedly.");
                }
            },
            stoppingToken
        );

        // Legacy UpscaleReader/channel-draining loop retired: remote workers claim directly
        // through UnifiedTaskScheduler via GetTaskForWorkerAsync. Keep ExecuteAsync alive for
        // the dead-task reaper until host shutdown.
        try
        {
            await Task.Delay(Timeout.Infinite, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutting down.
        }
    }

    /// <summary>
    ///     Requeues remote tasks that have stopped sending keep-alives. A dead worker is an
    ///     infrastructure event, not a task failure, so each dead task is returned to Pending without
    ///     consuming or consulting its <c>RetryFor</c> budget (the retry count is not incremented) and
    ///     re-added to the in-memory queue. A terminal row (already completed/canceled/failed while
    ///     the task was dead) is left alone. A failure affecting one task re-adds it to
    ///     <c>runningTasks</c> for the next tick instead of dropping it or preventing the remaining
    ///     tasks from being requeued.
    /// </summary>
    internal async Task ReapDeadTasksAsync(CancellationToken cancellationToken)
    {
        List<PersistedTask> deadTasks;
        using (_lock.EnterScope())
        {
            deadTasks = runningTasks
                .Values.Where(t =>
                    !awaitingHandoff.Contains(t.Id)
                    && t.Status == PersistedTaskStatus.Processing
                    && t.LastKeepAlive.AddMinutes(1) < DateTime.UtcNow
                )
                .ToList();

            // Stop tracking each dead task up front. A task whose requeue below fails is re-added, so
            // one per-task failure cannot drop the rest or strand a row until restart.
            foreach (PersistedTask task in deadTasks)
            {
                runningTasks.Remove(task.Id);
            }
        }

        if (deadTasks.Count == 0)
        {
            return;
        }

        logger.LogInformation("Re-enqueuing {count} dead tasks.", deadTasks.Count);

        foreach (PersistedTask task in deadTasks)
        {
            // RequeueClaimedTaskAsync cleans up any prepared repair context/temp files and isolates
            // its own persistence failures. When it returns false the row could not be returned to
            // Pending, so keep the task tracked for the next tick.
            if (!await RequeueClaimedTaskAsync(task, cancellationToken))
            {
                using (_lock.EnterScope())
                {
                    runningTasks.TryAdd(task.Id, task);
                }
            }
        }
    }

    /// <summary>
    ///     Schedules a delayed re-offer of a task the apply guard deferred, so it does not sit at the
    ///     head of the queue and starve the tasks behind it. Best-effort: a shutdown or a task that is
    ///     no longer Pending ends the wait, and the periodic replayer is the backstop.
    /// </summary>
    private void DeferUpscaleTask(PersistedTask task, ILogger logger)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(DeferredTaskReofferInterval, serviceStoppingToken);
                if (await taskPersistenceService.IsTaskPendingAsync(task.Id, serviceStoppingToken))
                {
                    scheduler.SignalWorkAvailable();
                }
            }
            catch (OperationCanceledException)
            {
                // Shutting down; the periodic replayer owns Pending rows.
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to re-offer deferred upscale task {TaskId}.", task.Id);
            }
        });
    }

    private Task<bool> HasSameChapterApplyTaskAsync(int chapterId, CancellationToken ct)
    {
        // Entity lock conflicts are enforced atomically by UnifiedTaskScheduler.
        return Task.FromResult(false);
    }

    /// <summary>
    ///     Whether <paramref name="task" /> is still the exact instance this processor tracks as
    ///     <see cref="PersistedTaskStatus.Processing" />. A concurrent <see cref="CancelCurrent" />
    ///     mutates that same instance to Canceled and removes it from <c>runningTasks</c>, so this
    ///     detects a cancel that landed between the claim and the handoff.
    /// </summary>
    private bool IsTrackedProcessingTask(PersistedTask task)
    {
        using (_lock.EnterScope())
        {
            return runningTasks.TryGetValue(task.Id, out PersistedTask? tracked)
                && ReferenceEquals(tracked, task)
                && task.Status == PersistedTaskStatus.Processing;
        }
    }

    public async Task<PersistedTask?> GetTaskForWorkerAsync(
        string workerId,
        CancellationToken stoppingToken,
        bool allowPrefetch = true
    )
    {
        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
            stoppingToken,
            timeoutCts.Token
        );

        try
        {
            while (!linkedCts.IsCancellationRequested)
            {
                ClaimedTaskLease? lease = await scheduler.WaitAndClaimForWorkerAsync(
                    workerId,
                    linkedCts.Token,
                    allowPrefetch
                );
                if (lease is null)
                {
                    return null;
                }

                PersistedTask task = lease.Task;
                using (_lock.EnterScope())
                {
                    task.LastKeepAlive = DateTime.UtcNow.AddSeconds(5);
                    runningTasks[task.Id] = task;
                    awaitingHandoff.Add(task.Id);
                }

                try
                {
                    if (task.Data is RepairUpscaleTask repairTask)
                    {
                        using IServiceScope prepScope = scopeFactory.CreateScope();
                        RepairPreparationOutcome prep = await PrepareRepairTaskForRemote(
                            repairTask,
                            task,
                            prepScope.ServiceProvider,
                            linkedCts.Token
                        );
                        if (prep == RepairPreparationOutcome.Requeued)
                        {
                            RemoveFromRunningTasks(task.Id);
                            await scheduler.FailAsync(
                                task.Id,
                                "Repair preparation deferred",
                                isInfrastructureRecovery: true,
                                serviceStoppingToken
                            );
                            continue;
                        }

                        if (prep == RepairPreparationOutcome.Terminal)
                        {
                            RemoveFromRunningTasks(task.Id);
                            if (task.Status == PersistedTaskStatus.Completed)
                            {
                                await scheduler.CompleteAsync(
                                    task.Id,
                                    TaskOutcome.Completed(),
                                    serviceStoppingToken
                                );
                            }
                            else
                            {
                                await scheduler.FailAsync(
                                    task.Id,
                                    "Repair preparation failed",
                                    isInfrastructureRecovery: false,
                                    serviceStoppingToken
                                );
                            }

                            continue;
                        }
                    }

                    using (_lock.EnterScope())
                    {
                        task.LastKeepAlive = DateTime.UtcNow.AddSeconds(5);
                        runningTasks[task.Id] = task;
                        awaitingHandoff.Remove(task.Id);
                    }

                    _ = StatusChanged?.Invoke(task);
                    return task;
                }
                catch
                {
                    RemoveFromRunningTasks(task.Id);
                    await scheduler.FailAsync(
                        task.Id,
                        "Remote worker handoff failed",
                        isInfrastructureRecovery: true,
                        CancellationToken.None
                    );
                    throw;
                }
            }
        }
        catch (OperationCanceledException)
        {
            return null;
        }

        return null;
    }

    public async Task<PersistedTask?> GetTask(CancellationToken stoppingToken)
    {
        var tcs = new TaskCompletionSource<PersistedTask>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        await _taskRequests.Writer.WriteAsync((tcs, stoppingToken), stoppingToken);

        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
            stoppingToken,
            timeoutCts.Token
        );
        await using CancellationTokenRegistration registration = linkedCts.Token.Register(() =>
            tcs.TrySetCanceled()
        );

        try
        {
            PersistedTask task = await tcs.Task;

            // Task status has already been atomically updated to "Processing" in ExecuteAsync
            // before it was passed to us, so we just need to track it locally
            task.LastKeepAlive = DateTime.UtcNow.AddSeconds(5); // Bridge network latency

            using (_lock.EnterScope())
            {
                runningTasks[task.Id] = task;
                // The worker now owns the task, so it is no longer excluded from the reaper.
                awaitingHandoff.Remove(task.Id);
            }

            _ = StatusChanged?.Invoke(task);
            return task;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    public bool KeepAlive(int taskId)
    {
        PersistedTask? currentTask;
        using (_lock.EnterScope())
        {
            if (!runningTasks.TryGetValue(taskId, out currentTask))
            {
                return false;
            }

            currentTask.LastKeepAlive = DateTime.UtcNow;
        }

        if (scheduler.IsTaskRunning(taskId) && !scheduler.Heartbeat(taskId))
        {
            return false;
        }

        // Notify listeners (e.g., TaskRegistry/UI) that the task heartbeat was updated, after the
        // lock is released so subscribers can safely re-enter the processor.
        _ = StatusChanged?.Invoke(currentTask);
        return true;
    }

    /// <summary>
    ///     Checks if a task is currently running on a remote processor.
    /// </summary>
    public bool IsRunningRemotely(int taskId)
    {
        using (_lock.EnterScope())
        {
            return runningTasks.ContainsKey(taskId);
        }
    }

    /// <summary>
    ///     Applies progress updates coming from a remote worker to the running task, if any.
    ///     Backward-compatible usage via optional fields: only provided values are applied.
    /// </summary>
    public void ApplyProgress(
        int taskId,
        int? total,
        int? current,
        string? statusMessage,
        string? phase
    )
    {
        PersistedTask? task;
        using (_lock.EnterScope())
        {
            if (!runningTasks.TryGetValue(taskId, out task))
            {
                return;
            }

            ProgressInfo p = task.Data.Progress;
            if (total.HasValue)
            {
                p.Total = total.Value;
            }

            if (current.HasValue)
            {
                p.Current = current.Value;
            }

            // Treat progress updates as heartbeats as well, to keep liveness fresh
            task.LastKeepAlive = DateTime.UtcNow;
        }

        scheduler.Heartbeat(taskId, total: total, current: current, phase: phase);
        _ = StatusChanged?.Invoke(task);
    }

    /// <summary>
    ///     Best-effort trigger for library integrity recovery after a committed remote upscale could
    ///     not be reconciled with the chapter's current row path. Failures are logged and swallowed
    ///     so recovery scheduling can never prevent the task from being completed.
    /// </summary>
    public async Task EnqueueIntegrityRecoveryAsync(Library? library)
    {
        if (library is null)
        {
            logger.LogWarning(
                "Cannot enqueue library integrity recovery: the chapter's library is unavailable."
            );
            return;
        }

        try
        {
            await LibraryIntegrityRecoveryScheduler.TryEnqueueAsync(scheduler, library, logger);
        }
        catch (Exception ex)
        {
            // Best-effort: a failed scope resolution or scheduler write must never prevent the
            // caller from completing the task it just finished.
            logger.LogWarning(
                ex,
                "Could not enqueue library integrity recovery for library {LibraryId}; continuing without scheduling it.",
                library.Id
            );
        }
    }

    public async Task TaskCompleted(int taskId)
    {
        DateTime time = DateTime.UtcNow;

        using (_lock.EnterScope())
        {
            awaitingHandoff.Remove(taskId);
            runningTasks.Remove(taskId);
        }

        using IServiceScope scope = scopeFactory.CreateScope();
        var completionLogger = scope.ServiceProvider.GetRequiredService<
            ILogger<DistributedUpscaleTaskProcessor>
        >();
        // A completed task may still have a partial page spool; seal it Published now that the task
        // is terminal (the attempt directory stays for the sweep).
        DropPageSpool(taskId, PageSpoolState.Published, completionLogger);

        var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        PersistedTask? dbTask = await dbContext.PersistedTasks.FirstOrDefaultAsync(t =>
            t.Id == taskId
        );
        if (dbTask == null)
        {
            return;
        }

        if (scheduler.IsTaskRunning(taskId))
        {
            await scheduler.CompleteAsync(taskId, TaskOutcome.Completed(), serviceStoppingToken);
            return;
        }

        int affected = await taskPersistenceService.CompleteTaskAsync(taskId);
        if (affected == 0)
        {
            // The row was already terminal (e.g. canceled) when this late completion arrived.
            // The database is the source of truth, so do not emit a contradictory status.
            return;
        }

        dbTask.ProcessedAt = time;
        dbTask.Status = PersistedTaskStatus.Completed;
        await scheduler.NotifyExternalTaskChangedAsync(dbTask);
        _ = StatusChanged?.Invoke(dbTask);
    }

    /// <summary>
    /// Seals any partial page spool for a task under <paramref name="state" /> and clears its cached
    /// context, so the attempt is no longer the task's active one while its directory is left for the
    /// spool sweep to reclaim (never deleted here). Best-effort.
    /// </summary>
    private void DropPageSpool(int taskId, PageSpoolState state, ILogger logger)
    {
        try
        {
            using IServiceScope scope = scopeFactory.CreateScope();
            // Both are singletons, so they outlive this scope.
            var spool = scope.ServiceProvider.GetRequiredService<IPageSpoolStore>();
            scope.ServiceProvider.GetRequiredService<PageContextCache>().Remove(taskId);
            // Capture the current session now and compare-and-remove that exact instance later, so a
            // task that is re-dispatched before the offloaded seal runs does not have its fresh
            // session sealed.
            PageStreamSession? session = spool.TryGetSession(taskId);
            if (session is null)
            {
                ClearSpoolDropWarning(taskId);
                return;
            }

            PageStreamSession capturedSession = session;

            // Seal off the caller's path: SealSession acquires the session gate, which an in-flight
            // assembly can hold for the whole archive write, and this runs under the queue's enqueue
            // semaphore. Sealing itself is cheap (a small STATE write and the lock release); the
            // attempt directory stays on disk for the sweep.
            _ = Task.Run(() =>
            {
                try
                {
                    bool sealedHere = spool.SealSession(capturedSession, state);
                    if (sealedHere && state is PageSpoolState.Published or PageSpoolState.Abandoned)
                    {
                        spool.DeleteDirectory(capturedSession.Directory);
                    }
                    ClearSpoolDropWarning(taskId);
                }
                catch (Exception ex)
                {
                    WarnSpoolDropOnce(taskId, ex, logger, capturedSession.Directory);
                }
            });
        }
        catch (Exception ex)
        {
            WarnSpoolDropOnce(taskId, ex, logger, null);
        }
    }

    /// <summary>
    ///     Warns once per task that a page spool could not be dropped. A multi-GB spool that fails to
    ///     delete is actionable (it lingers until the retention sweep), and a failure path can repeat
    ///     for the same task, so the repeat is suppressed.
    /// </summary>
    private void WarnSpoolDropOnce(int taskId, Exception ex, ILogger logger, string? path)
    {
        bool first;
        using (_lock.EnterScope())
        {
            first = warnedSpoolDropFailures.Add(taskId);
        }

        if (first)
        {
            logger.LogWarning(
                ex,
                "Failed to drop the page spool for task {TaskId} at {Path}; its temp bytes may linger until the retention sweep.",
                taskId,
                path ?? "(unknown)"
            );
        }
    }

    /// <summary>Allows a later spool-drop failure for the task to be logged again.</summary>
    private void ClearSpoolDropWarning(int taskId)
    {
        using (_lock.EnterScope())
        {
            warnedSpoolDropFailures.Remove(taskId);
        }
    }

    private void CleanupRepairFiles(int taskId, ILogger logger)
    {
        // Legacy in-memory RemoteRepairState has been retired; repair staging is owned by JobStagingStore.
    }

    public async Task TaskFailed(int taskId, string? errorMessage)
    {
        using (IServiceScope scope = scopeFactory.CreateScope())
        {
            var logger = scope.ServiceProvider.GetRequiredService<
                ILogger<DistributedUpscaleTaskProcessor>
            >();
            if (!string.IsNullOrEmpty(errorMessage))
            {
                logger.LogWarning(
                    "Task {taskId} failed on remote worker: {errorMessage}",
                    taskId,
                    errorMessage
                );
            }

            // Seal any partial page spool/cache for the failed task Abandoned; the attempt directory
            // stays on disk for the sweep rather than being deleted inline.
            DropPageSpool(taskId, PageSpoolState.Abandoned, logger);

            // A failed remote repair must also drop its job staging (`JobStagingStore`) and prepared CBZ/temp
            // files; otherwise they linger on disk until the next process restart.
            CleanupRepairFiles(taskId, logger);
        }

        PersistedTask? failedTask = null;
        using (_lock.EnterScope())
        {
            if (runningTasks.TryGetValue(taskId, out PersistedTask? task))
            {
                awaitingHandoff.Remove(taskId);
                runningTasks.Remove(taskId);
                failedTask = task;
            }
        }

        if (scheduler.IsTaskRunning(taskId))
        {
            await scheduler.FailAsync(
                taskId,
                errorMessage,
                isInfrastructureRecovery: false,
                serviceStoppingToken
            );
            return;
        }

        int affected = await taskPersistenceService.FailTaskAsync(taskId);

        // Only mirror the failure in memory when the guarded transition actually happened; a late
        // failure after a cancel/completion must not overwrite the terminal state.
        if (failedTask != null && affected > 0)
        {
            failedTask.Status = PersistedTaskStatus.Failed;
            failedTask.RetryCount++;
            _ = StatusChanged?.Invoke(failedTask);
        }

        // Fetch the updated task from the database to notify listeners (e.g., UI).
        // This ensures the UI reflects the persisted status and updated retry count,
        // even if the task wasn't tracked in the 'runningTasks' dictionary.
        using IServiceScope dbScope = scopeFactory.CreateScope();
        var dbContext = dbScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        PersistedTask? localTask = await dbContext
            .PersistedTasks.AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == taskId);

        if (localTask != null)
        {
            await scheduler.NotifyExternalTaskChangedAsync(localTask);
            _ = StatusChanged?.Invoke(localTask);
        }
        else if (failedTask != null && affected > 0)
        {
            await scheduler.NotifyExternalTaskChangedAsync(failedTask);
        }
    }

    /// <summary>Result of preparing a repair task for remote delegation, so the selection loop can
    /// tell "hand it off" from "already resolved" from "requeued, stop scanning".</summary>
    internal enum RepairPreparationOutcome
    {
        /// <summary>Prepared and ready to delegate to a remote worker.</summary>
        Prepared,

        /// <summary>Transiently unavailable and already re-offered; the caller must stop scanning and
        /// answer the request rather than re-dequeue it.</summary>
        Requeued,

        /// <summary>The task was completed or failed; it is no longer in the queue.</summary>
        Terminal,
    }

    /// <summary>
    /// Prepares a RepairUpscaleTask for remote processing by analyzing differences and preparing missing pages CBZ.
    /// </summary>
    internal async Task<RepairPreparationOutcome> PrepareRepairTaskForRemote(
        RepairUpscaleTask repairTask,
        PersistedTask persistedTask,
        IServiceProvider services,
        CancellationToken cancellationToken
    )
    {
        var logger = services.GetRequiredService<ILogger<DistributedUpscaleTaskProcessor>>();
        var dbContext = services.GetRequiredService<ApplicationDbContext>();

        try
        {
            // Drop any repair state left over from a previous attempt before preparing a new one:
            // a requeued dead task can carry a stale context whose prepared CBZs would otherwise
            // leak (or be overwritten without disposal below). CleanupRepairFiles respects an
            // in-flight completion's usage lease, so it cannot dispose a context still in use.
            CleanupRepairFiles(persistedTask.Id, logger);

            // Load chapter and upscaler profile
            Chapter? chapter = await dbContext
                .Chapters.Include(c => c.Manga)
                    .ThenInclude(m => m.Library)
                        .ThenInclude(l => l.UpscalerProfile)
                .Include(c => c.UpscalerProfile)
                .FirstOrDefaultAsync(c => c.Id == repairTask.ChapterId, cancellationToken);

            UpscalerProfile? upscalerProfile = chapter?.UpscalerProfile
                ?? await dbContext
                    .UpscalerProfiles.IgnoreQueryFilters()
                    .FirstOrDefaultAsync(
                        c => c.Id == repairTask.UpscalerProfileId,
                        cancellationToken
                    );

            if (chapter == null || upscalerProfile == null)
            {
                logger.LogError(
                    "Chapter ({chapterPath}) or upscaler profile ({profileName}, id: {profileId}) not found",
                    chapter?.RelativePath ?? "Not found",
                    upscalerProfile?.Name ?? "Not found",
                    repairTask.UpscalerProfileId
                );
                ClearTransientPreparationFailures(persistedTask.Id);
                await PersistFailedAsync(persistedTask, serviceStoppingToken);
                return RepairPreparationOutcome.Terminal;
            }

            if (chapter.UpscaledFullPath == null)
            {
                logger.LogError(
                    "Upscaled library path of library {libraryName} ({libraryId}) not set",
                    chapter.Manga?.Library?.Name ?? "Unknown",
                    chapter.Manga?.Library?.Id
                );
                ClearTransientPreparationFailures(persistedTask.Id);
                await PersistFailedAsync(persistedTask, serviceStoppingToken);
                return RepairPreparationOutcome.Terminal;
            }

            // A rename, merge or library move can commit while the preflight waits for the
            // mutation gate. The preflight reloads the tracked chapter graph on each attempt and
            // recomputes paths, root/identity checks and protection decisions from those rows; the
            // refreshed paths below are what the rest of the preparation uses.
            OriginalArchivePreflightEvaluation<ProtectionPreflightResult> evaluation =
                await OriginalArchiveProtectionPreflight.EvaluateAsync(
                    dbContext,
                    token =>
                        OriginalArchiveProtectionPreflight.ReloadChapterGraphAsync(
                            dbContext,
                            chapter,
                            token
                        ),
                    logger,
                    EvaluatePreparationPreflightAsync,
                    cancellationToken,
                    indexCache: originalArchiveIndexCache
                );

            if (!evaluation.Succeeded || evaluation.Index is null)
            {
                string refusalReason = evaluation.RefusalReason
                    ?? OriginalArchiveProtectionPreflight.SessionUnavailableRefusalReason;
                logger.LogError(
                    "Refusing to prepare repair task {TaskId} for chapter {ChapterId}: original archive protection refused the source or upscaled path: {Reason}. The source archive was preserved.",
                    persistedTask.Id,
                    chapter.Id,
                    refusalReason
                );
                ClearTransientPreparationFailures(persistedTask.Id);
                CleanupRepairFiles(persistedTask.Id, logger);
                await PersistFailedAsync(persistedTask, serviceStoppingToken);
                return RepairPreparationOutcome.Terminal;
            }

            ProtectionPreflightResult preparationPreflight = evaluation.Value;
            OriginalArchiveIndex protectedOriginals = evaluation.Index;
            string upscaleTargetPath = preparationPreflight.UpscaledPath;
            string currentStoragePath = preparationPreflight.OriginalPath;

            if (preparationPreflight.RootDecision.Action != ArchiveMutationDecision.Proceed)
            {
                logger.LogError(
                    "Refusing to prepare repair task {TaskId} for chapter {ChapterId}: {Reason}. The source archive was preserved.",
                    persistedTask.Id,
                    chapter.Id,
                    preparationPreflight.RootDecision.Reason
                );
                ClearTransientPreparationFailures(persistedTask.Id);
                CleanupRepairFiles(persistedTask.Id, logger);
                await PersistFailedAsync(persistedTask, serviceStoppingToken);
                return RepairPreparationOutcome.Terminal;
            }

            if (preparationPreflight.ChapterIdentity != PathIdentity.Different)
            {
                logger.LogError(
                    "Refusing to prepare repair task {TaskId} for chapter {ChapterId}: the upscaled path '{UpscaledPath}' is not verified as physically distinct from the original archive '{OriginalPath}' ({Identity}). The source archive was preserved.",
                    persistedTask.Id,
                    chapter.Id,
                    upscaleTargetPath,
                    currentStoragePath,
                    preparationPreflight.ChapterIdentity
                );
                ClearTransientPreparationFailures(persistedTask.Id);
                CleanupRepairFiles(persistedTask.Id, logger);
                await PersistFailedAsync(persistedTask, serviceStoppingToken);
                return RepairPreparationOutcome.Terminal;
            }

            if (
                preparationPreflight.SourceProtection.Action != ArchiveMutationDecision.Proceed
                || preparationPreflight.TargetProtection.Action != ArchiveMutationDecision.Proceed
            )
            {
                string refusalReason =
                    preparationPreflight.SourceProtection.Action != ArchiveMutationDecision.Proceed
                        ? preparationPreflight.SourceProtection.Reason
                        : preparationPreflight.TargetProtection.Reason;
                logger.LogError(
                    "Refusing to prepare repair task {TaskId} for chapter {ChapterId}: original archive protection refused the source or upscaled path: {Reason}. The source archive was preserved.",
                    persistedTask.Id,
                    chapter.Id,
                    refusalReason
                );
                ClearTransientPreparationFailures(persistedTask.Id);
                CleanupRepairFiles(persistedTask.Id, logger);
                await PersistFailedAsync(persistedTask, serviceStoppingToken);
                return RepairPreparationOutcome.Terminal;
            }

            async Task<ProtectionPreflightResult> EvaluatePreparationPreflightAsync(
                OriginalArchiveIndex index,
                Library refreshedLibrary,
                CancellationToken token
            )
            {
                token.ThrowIfCancellationRequested();
                Library currentLibrary = chapter.Manga?.Library ?? refreshedLibrary;
                string currentOriginalPath = chapter.NotUpscaledFullPath;
                string currentUpscaledPath = chapter.UpscaledFullPath ?? string.Empty;
                ArchiveDecision rootDecision =
                    await ArchiveFileSafety.EvaluateLibraryRootAliasesAsync(
                        currentLibrary.NotUpscaledLibraryPath,
                        currentLibrary.UpscaledLibraryPath,
                        logger,
                        token
                    );
                PathIdentity chapterIdentity = ArchiveFileSafety.ClassifyPathIdentity(
                    currentOriginalPath,
                    currentUpscaledPath
                );
                ArchiveDecision sourceDecision;
                ArchiveDecision targetDecision;
                if (
                    rootDecision.Action != ArchiveMutationDecision.Proceed
                    || chapterIdentity != PathIdentity.Different
                )
                {
                    sourceDecision = new ArchiveDecision(
                        ArchiveMutationDecision.Refuse,
                        rootDecision.Action != ArchiveMutationDecision.Proceed
                            ? rootDecision.Reason
                            : "source and target paths are not verified as physically distinct"
                    );
                    targetDecision = sourceDecision;
                }
                else
                {
                    sourceDecision = index.Evaluate(
                        currentOriginalPath,
                        chapter.Id,
                        operationTargetsOwnOriginal: true,
                        logger
                    );
                    targetDecision =
                        sourceDecision.Action == ArchiveMutationDecision.Proceed
                            ? index.Evaluate(
                                currentUpscaledPath,
                                chapter.Id,
                                operationTargetsOwnOriginal: false,
                                logger
                            )
                            : sourceDecision;
                }

                return new ProtectionPreflightResult(
                    currentLibrary,
                    currentOriginalPath,
                    currentUpscaledPath,
                    rootDecision,
                    chapterIdentity,
                    sourceDecision,
                    targetDecision
                );
            }

            if (!File.Exists(currentStoragePath))
            {
                // A missing source cannot be repaired, and AnalyzePageDifferencesAsync would report it
                // as an empty (== equal) archive and complete the task without inspecting anything.
                // Fail it instead of silently declaring the repair done.
                logger.LogError(
                    "The source archive for repair task {TaskId} is missing ({Path}); failing it.",
                    persistedTask.Id,
                    currentStoragePath
                );
                ClearTransientPreparationFailures(persistedTask.Id);
                await PersistFailedAsync(persistedTask, serviceStoppingToken);
                return RepairPreparationOutcome.Terminal;
            }

            logger.LogInformation(
                "Preparing remote repair of chapter \"{chapterFileName}\" of {seriesTitle}",
                chapter.FileName,
                chapter.Manga!.PrimaryTitle
            );

            var metadataHandling = services.GetRequiredService<IMetadataHandlingService>();
            PageDifferenceResult differences = await metadataHandling.AnalyzePageDifferencesAsync(
                currentStoragePath,
                upscaleTargetPath
            );

            if (differences.Corrupt)
            {
                // A malformed archive reports no missing pages; completing the task here would mark a
                // corrupt source as successfully repaired and leave a stale upscaled CBZ. Fail it
                // terminally instead.
                logger.LogError(
                    "The source archive for repair task {TaskId} of chapter \"{chapterFileName}\" is corrupt; failing it.",
                    persistedTask.Id,
                    chapter.FileName
                );
                ClearTransientPreparationFailures(persistedTask.Id);
                await PersistFailedAsync(persistedTask, serviceStoppingToken);
                return RepairPreparationOutcome.Terminal;
            }

            if (differences.ReadFailed)
            {
                // Transient: requeue without consuming the retry budget, matching the worker-cancel
                // path. Defer the in-memory re-offer: an immediate re-add writes a signal the selection
                // loop reads straight back, re-dequeues the same still-unreadable task and starves
                // every other request until the host restarts. Bound the retries: a permanently
                // unreadable source must eventually fail instead of deferring for ever.
                int consecutiveFailures = IncrementTransientPreparationFailures(persistedTask.Id);
                int budget = Math.Max(1, repairTask.RetryFor);
                if (consecutiveFailures >= budget)
                {
                    logger.LogError(
                        "Source archive for repair task {TaskId} stayed unreadable across {Failures} preparations (budget {Budget}); failing it.",
                        persistedTask.Id,
                        consecutiveFailures,
                        budget
                    );
                    ClearTransientPreparationFailures(persistedTask.Id);
                    CleanupRepairFiles(persistedTask.Id, logger);
                    await PersistFailedAsync(persistedTask, serviceStoppingToken);
                    return RepairPreparationOutcome.Terminal;
                }

                logger.LogWarning(
                    "Could not read a source archive for repair task {TaskId}; requeuing ({Failures}/{Budget}).",
                    persistedTask.Id,
                    consecutiveFailures,
                    budget
                );
                await DeferClaimedTaskAsync(persistedTask, logger);
                return RepairPreparationOutcome.Requeued;
            }

            // The source was readable this time, so any transient-failure streak is broken.
            ClearTransientPreparationFailures(persistedTask.Id);

            if (differences.AreEqual)
            {
                logger.LogInformation(
                    "Chapter \"{chapterFileName}\" of {seriesTitle} no longer needs repair",
                    chapter.FileName,
                    chapter.Manga.PrimaryTitle
                );

                // Mark as completed and don't delegate to remote workers. Terminal writes use the
                // service token so a worker disconnect cannot cancel them.
                await PersistCompletedAsync(persistedTask, serviceStoppingToken);
                return RepairPreparationOutcome.Terminal;
            }

            // Prepare the repair context for remote processing
            var repairService = services.GetRequiredService<IRepairService>();
            RepairContext repairContext = repairService.PrepareRepairContext(
                differences,
                currentStoragePath,
                upscaleTargetPath,
                logger,
                prepareMissingPagesCbz: false
            );

            if (differences.MissingPages.Count > 0)
            {
                // persistedTask.Data.Progress.StatusMessage = "Prepared for remote upscaling";
                persistedTask.Data.Progress.Total = differences.MissingPages.Count;
                persistedTask.Data.Progress.Current = 0;
                // persistedTask.Data.Progress.ProgressUnit = "pages";
                await scheduler.NotifyExternalTaskChangedAsync(persistedTask);
                _ = StatusChanged?.Invoke(persistedTask);

                logger.LogInformation(
                    "Prepared {missingCount} missing pages for remote upscaling",
                    differences.MissingPages.Count
                );

                // Task is ready to be delegated to remote workers
                return RepairPreparationOutcome.Prepared;
            }
            else
            {
                // No missing pages, just remove extra pages and complete immediately. Reuse the
                // preparation pre-flight index for the merge instead of reloading: the merge
                // session re-validates the snapshot under the held library gate and reloads
                // fresh through the loader below when it went stale, incomplete or unversioned
                // meanwhile (only read-only analysis ran between the two loads).
                Library library = chapter.Manga!.Library;
                string?[] libraryRoots =
                [
                    library.NotUpscaledLibraryPath,
                    library.UpscaledLibraryPath,
                ];
                // The repair task's own profile stamps the merged marker; the preparation's
                // resolved profile is the fallback when the task's profile row is gone.
                UpscalerProfile? mergeProfile = await dbContext
                    .UpscalerProfiles.IgnoreQueryFilters()
                    .FirstOrDefaultAsync(
                        c => c.Id == repairTask.UpscalerProfileId,
                        cancellationToken
                    )
                    ?? upscalerProfile;
                repairService.MergeRepairResults(
                    repairContext,
                    upscaleTargetPath,
                    logger,
                    protectedOriginals!,
                    chapter.Id,
                    libraryRoots,
                    () =>
                        (
                            originalArchiveIndexCache is not null
                                ? originalArchiveIndexCache.GetOrLoadAsync(
                                    dbContext,
                                    library,
                                    CancellationToken.None
                                )
                                : OriginalArchiveIndex.LoadForLibraryAsync(
                                    dbContext,
                                    library,
                                    CancellationToken.None
                                )
                        )
                            .GetAwaiter()
                            .GetResult(),
                    mergeProfile
                );
                repairContext.Dispose();

                await PersistCompletedAsync(persistedTask, serviceStoppingToken);

                logger.LogInformation(
                    "Completed repair with no missing pages (only removed {extraCount} extra pages)",
                    differences.ExtraPages.Count
                );
                return RepairPreparationOutcome.Terminal;
            }
        }
        catch (OperationCanceledException) when (!serviceStoppingToken.IsCancellationRequested)
        {
            // The requesting worker disconnected (or its request was cancelled) while the task was
            // being prepared. This is not a task failure: do not persist a terminal state and do not
            // bump the retry count. Requeue it so it stays replayable instead of being abandoned.
            // The request token is cancelled, so the selection loop will break rather than re-dequeue
            // it; an immediate re-add is safe here.
            logger.LogDebug(
                "Preparation of repair task {TaskId} was cancelled by the requesting worker; requeuing.",
                persistedTask.Id
            );
            ClearTransientPreparationFailures(persistedTask.Id);
            await RequeueClaimedTaskAsync(persistedTask, serviceStoppingToken);
            return RepairPreparationOutcome.Requeued;
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Failed to prepare repair task {TaskId} for remote processing",
                persistedTask.Id
            );
            ClearTransientPreparationFailures(persistedTask.Id);
            CleanupRepairFiles(persistedTask.Id, logger);
            await PersistFailedAsync(persistedTask, serviceStoppingToken);
            return RepairPreparationOutcome.Terminal;
        }
    }

    /// <summary>
    /// Counts one more consecutive transient preparation failure for a repair task and returns the
    /// new streak. See <see cref="transientPreparationFailures" /> for why the streak is bounded.
    /// </summary>
    private int IncrementTransientPreparationFailures(int taskId)
    {
        using (_lock.EnterScope())
        {
            transientPreparationFailures.TryGetValue(taskId, out int count);
            count++;
            transientPreparationFailures[taskId] = count;
            return count;
        }
    }

    /// <summary>Clears a repair task's consecutive transient preparation-failure streak.</summary>
    private sealed record ProtectionPreflightResult(
        Library Library,
        string OriginalPath,
        string UpscaledPath,
        ArchiveDecision RootDecision,
        PathIdentity ChapterIdentity,
        ArchiveDecision SourceProtection,
        ArchiveDecision TargetProtection
    );

    private void ClearTransientPreparationFailures(int taskId)
    {
        using (_lock.EnterScope())
        {
            transientPreparationFailures.Remove(taskId);
        }
    }

    /// <summary>
    /// Requeues a claimed task without synchronously re-adding it to the in-memory queue, then
    /// re-offers it after a delay. Used from inside the selection loop: an immediate re-add writes a
    /// signal the loop reads straight back, re-dequeues the same task and starves every other request
    /// (the task is the queue minimum, so nothing behind it is ever offered). The row is persisted
    /// Pending and the periodic replayer is the backstop.
    /// </summary>
    private async Task DeferClaimedTaskAsync(PersistedTask persistedTask, ILogger logger)
    {
        // Drop any prepared repair context/temp files before requeueing, matching
        // RequeueClaimedTaskAsync; cleanup respects an in-flight completion's usage lease.
        CleanupRepairFiles(persistedTask.Id, logger);

        int affected;
        try
        {
            affected = await taskPersistenceService.RequeueStrandedTaskAsync(
                persistedTask.Id,
                serviceStoppingToken
            );
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Failed to requeue claimed task {TaskId}; leaving it for startup recovery.",
                persistedTask.Id
            );
            return;
        }

        if (affected == 0)
        {
            // The row is already terminal or was removed; do not resurrect it.
            return;
        }

        // Back to Pending: the next run starts from a clean cancellation gate.
        if (persistedTask.Data is not null)
        {
            persistedTask.Data.Progress.ResetRuntimeState(persistedTask.Data.CanCancelRunning);
        }

        persistedTask.Status = PersistedTaskStatus.Pending;
        await scheduler.NotifyExternalTaskChangedAsync(persistedTask);
        _ = StatusChanged?.Invoke(persistedTask);
        DeferUpscaleTask(persistedTask, logger);
    }

    /// <summary>
    ///     Puts a task that was claimed (or was being claimed) by this processor but never
    ///     successfully handed off back into the queue as Pending. This covers a worker disconnect
    ///     during remote-repair preparation as well as a cancellation or unexpected error during or
    ///     after a plain claim, and is also used by the dead-task reaper.
    ///     <para>
    ///         These are infrastructure recoveries, not task failures: the row is returned to Pending
    ///         without consuming or consulting its <c>RetryFor</c> budget (the retry count is never
    ///         incremented here) and can never be terminal-failed by the recovery itself. Any repair
    ///         state/temp files prepared for a remote repair are cleaned up first so a retried
    ///         handoff does not leak them.
    ///     </para>
    ///     The database write is guarded so a terminal row is never resurrected; when the row is no
    ///     longer recoverable it is simply dropped. Returns <c>false</c> when the requeue could not be
    ///     persisted so the caller can keep the task recoverable (the reaper re-tracks such a task for
    ///     its next tick); a terminal or already-removed row returns <c>true</c> because there is
    ///     nothing left to recover.
    /// </summary>
    private async Task<bool> RequeueClaimedTaskAsync(
        PersistedTask persistedTask,
        CancellationToken cancellationToken
    )
    {
        // A prepared remote repair is abandoned when its handoff fails or is cancelled, so drop its
        // state and temp CBZs before requeueing (idempotent; respects an in-flight completion's
        // usage lease).
        CleanupRepairFiles(persistedTask.Id, logger);

        int affected;
        try
        {
            affected = await taskPersistenceService.RequeueStrandedTaskAsync(
                persistedTask.Id,
                cancellationToken
            );
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Failed to requeue claimed task {TaskId}; leaving it for startup recovery.",
                persistedTask.Id
            );
            return false;
        }

        if (affected == 0)
        {
            // The row is already terminal or was removed; do not resurrect it.
            return true;
        }

        // Back to Pending: the next run starts from a clean cancellation gate.
        if (persistedTask.Data is not null)
        {
            persistedTask.Data.Progress.ResetRuntimeState(persistedTask.Data.CanCancelRunning);
        }

        persistedTask.Status = PersistedTaskStatus.Pending;

        // The guarded update above already persisted Pending, so re-add to the in-memory queue
        // without another database write. The sorted set deduplicates by (Order, Id).
        try
        {
            scheduler.SignalWorkAvailable();
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Failed to re-enqueue claimed task {TaskId}; the periodic replay will recover it.",
                persistedTask.Id
            );
        }

        await scheduler.NotifyExternalTaskChangedAsync(persistedTask);
        _ = StatusChanged?.Invoke(persistedTask);
        return true;
    }
}
