using System.Threading.Channels;
using AutoRegisterInject;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.Analysis;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.ChapterManagement;
using MangaIngestWithUpscaling.Services.Integrations;
using MangaIngestWithUpscaling.Services.LibraryIntegrity;
using MangaIngestWithUpscaling.Services.MetadataHandling;
using MangaIngestWithUpscaling.Services.RepairServices;
using MangaIngestWithUpscaling.Services.Upscaling;
using MangaIngestWithUpscaling.Services.Upscaling.LegacyColorRepair;
using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Data.Analysis;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.Analysis;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling.LegacyColorRepair;
using MangaIngestWithUpscaling.Shared.Services.Upscaling.Spool;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace MangaIngestWithUpscaling.Services.BackgroundTaskQueue;

public class DistributedUpscaleTaskProcessor(
    TaskQueue taskQueue,
    IServiceScopeFactory scopeFactory,
    IOptions<UpscalerConfig> upscalerConfig,
    ILogger<DistributedUpscaleTaskProcessor> logger,
    ITaskPersistenceService taskPersistenceService
) : BackgroundService
{
    private readonly Lock _lock = new();
    private readonly ChannelReader<object> _reader = taskQueue.UpscaleReader;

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

    // Store remote repair state separately from the task itself
    private readonly Dictionary<int, RemoteRepairState> remoteRepairStates = new();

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
    /// Cancels the current task if it matches the given task.
    /// The task is necessary to prevent canceling another if the task has already been processed.
    /// Otherwise, consistency issues may arise.
    /// </summary>
    /// <param name="checkAgainst">The task to check against if it is still the current task. Does so by using the Id.</param>
    public virtual async Task CancelCurrent(PersistedTask checkAgainst)
    {
        PersistedTask? currentTask;
        using (_lock.EnterScope())
        {
            if (
                !runningTasks.TryGetValue(checkAgainst.Id, out currentTask)
                || currentTask.Id != checkAgainst.Id
            )
            {
                return;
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
            return;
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

        // Raise the event after releasing _lock: a subscriber that re-enters the processor (e.g. to
        // query running state) must never be able to deadlock the processor by calling back in.
        if (canceled != null)
        {
            _ = StatusChanged?.Invoke(canceled);
        }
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
        _ = StatusChanged?.Invoke(task);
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

        while (!stoppingToken.IsCancellationRequested)
        {
            (TaskCompletionSource<PersistedTask> tcs, CancellationToken cancelToken) =
                await _taskRequests.Reader.ReadAsync(stoppingToken);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
                stoppingToken,
                cancelToken
            );
            await using CancellationTokenRegistration registration = linkedCts.Token.Register(() =>
                tcs.TrySetCanceled()
            );
            if (tcs.Task.IsCanceled)
            {
                continue;
            }

            // Tracks a task this processor claimed but has not yet handed off (to the requesting
            // worker, to the local processor, or to a terminal state). If the worker cancels its
            // request, or an unexpected error happens before handoff, the task must be requeued
            // instead of being left stranded in Processing: it is no longer in the in-memory
            // upscale set, was never added to runningTasks, and ReplayPendingOrFailed ignores it.
            PersistedTask? claimedTask = null;
            // Tracks a task added to runningTasks right after its claim, before the handoff. A merge or
            // ingest CancelCurrent would otherwise no-op during that window (runningTasks was populated
            // only on handoff) and let a remote worker keep writing a chapter the merge deleted.
            int? trackedClaimId = null;
            bool handedOff = false;
            try
            {
                bool completed = false;
                while (!completed && !stoppingToken.IsCancellationRequested)
                {
                    try
                    {
                        await _reader.ReadAsync(linkedCts.Token);
                    }
                    catch (OperationCanceledException)
                        when (linkedCts.IsCancellationRequested
                            && !stoppingToken.IsCancellationRequested
                        )
                    {
                        // The specific request timed out or was cancelled, but the processor should keep running.
                        break;
                    }

                    // Deliberately NOT gated by quiet hours: this serves upscale tasks to remote workers
                    // over gRPC, and quiet hours pause only the server's *own* upscaling intake. A
                    // worker's window must not block other workers from fetching, so the serving path
                    // stays open while the local queue is asleep.
                    PersistedTask? task = taskQueue.DequeueUpscale();

                    if (task == null)
                    {
                        continue;
                    }

                    // Track the task before the claim and before the guard: the guard awaits the DB
                    // with the request token, so a worker disconnect there must still requeue the task
                    // rather than strand it outside every in-memory queue.
                    claimedTask = task;

                    using (IServiceScope scope = scopeFactory.CreateScope())
                    {
                        var logger = scope.ServiceProvider.GetRequiredService<
                            ILogger<DistributedUpscaleTaskProcessor>
                        >();

                        // The guard and the claim must be atomic against the standard processor's
                        // apply guard, or both can pass their read-then-claim and run together.
                        IDisposable? chapterGate = null;
                        if (task.Data is IChapterTask chapterTask)
                        {
                            chapterGate = await taskQueue.AcquireChapterGateAsync(
                                chapterTask.ChapterId,
                                linkedCts.Token
                            );
                        }

                        try
                        {
                            if (
                                task.Data is IChapterTask guarded
                                && await HasSameChapterApplyTaskAsync(
                                    guarded.ChapterId,
                                    linkedCts.Token
                                )
                            )
                            {
                                // A same-chapter apply is rewriting the CBZ this task will stream
                                // from. Leave the task Pending and answer the worker with no task so
                                // it retries shortly, instead of claiming it and racing the apply.
                                // Re-offer it after a delay, not immediately, so it does not sit at the
                                // head of the queue and starve the tasks behind it.
                                DeferUpscaleTask(task, logger);
                                claimedTask = null;
                                tcs.TrySetCanceled(linkedCts.Token);
                                break;
                            }

                            if (
                                await taskPersistenceService.ClaimTaskAsync(
                                    task.Id,
                                    linkedCts.Token
                                )
                            )
                            {
                                task.Status = PersistedTaskStatus.Processing;
                                // Make the claim visible to cancellation now; the outer finally
                                // removes it again if it is never handed off.
                                using (_lock.EnterScope())
                                {
                                    task.LastKeepAlive = DateTime.UtcNow;
                                    runningTasks[task.Id] = task;
                                    // The worker does not own it yet; keep it out of the reaper until
                                    // GetTask removes this marker at handoff.
                                    awaitingHandoff.Add(task.Id);
                                }

                                trackedClaimId = task.Id;
                            }
                            else
                            {
                                logger.LogInformation(
                                    "Task {taskId} could not be claimed (already processed or concurrency conflict).",
                                    task.Id
                                );
                                // Not ours to recover: it is already claimed elsewhere or terminal.
                                claimedTask = null;
                                continue;
                            }
                        }
                        finally
                        {
                            chapterGate?.Dispose();
                        }
                    }

                    // Handle RepairUpscaleTask specially based on remote-only mode
                    if (task.Data is RepairUpscaleTask repairTask)
                    {
                        using IServiceScope scope = scopeFactory.CreateScope();
                        var logger = scope.ServiceProvider.GetRequiredService<
                            ILogger<DistributedUpscaleTaskProcessor>
                        >();

                        if (upscalerConfig.Value.RemoteOnly)
                        {
                            // In remote-only mode, prepare the repair task for remote delegation
                            logger.LogDebug(
                                "Preparing RepairUpscaleTask {taskId} for remote delegation.",
                                task.Id
                            );

                            RepairPreparationOutcome preparation = await PrepareRepairTaskForRemote(
                                repairTask,
                                task,
                                scope.ServiceProvider,
                                linkedCts.Token
                            );
                            if (preparation == RepairPreparationOutcome.Requeued)
                            {
                                // The task was re-offered after a delay and is out of the in-memory
                                // queue. Stop scanning and answer the request rather than re-reading
                                // the re-offer signal and re-dequeuing the same task forever.
                                claimedTask = null;
                                tcs.TrySetCanceled(linkedCts.Token);
                                break;
                            }

                            if (preparation == RepairPreparationOutcome.Terminal)
                            {
                                // Already completed or failed, so it is no longer ours to recover.
                                claimedTask = null;
                                continue;
                            }

                            // Prepared: allow it to be delegated to remote workers below
                        }
                        else
                        {
                            // In local mode, reroute to UpscaleTaskProcessor as before
                            logger.LogDebug(
                                "Rerouting RepairUpscaleTask {taskId} to local UpscaleTaskProcessor for local processing.",
                                task.Id
                            );

                            await taskQueue.SendToLocalUpscaleAsync(task, linkedCts.Token);
                            // Handed off to the local processor; it owns the task from here. Drop our
                            // tracking (and the reaper exclusion) so a stale claim cannot be requeued
                            // while the local processor is still running it.
                            RemoveFromRunningTasks(task.Id);
                            trackedClaimId = null;
                            claimedTask = null;
                            continue;
                        }
                    }

                    // Handle other reroutable tasks (e.g., RenameUpscaledChaptersSeriesTask)
                    if (task.Data is RenameUpscaledChaptersSeriesTask)
                    {
                        using IServiceScope scope = scopeFactory.CreateScope();
                        var logger = scope.ServiceProvider.GetRequiredService<
                            ILogger<DistributedUpscaleTaskProcessor>
                        >();
                        logger.LogDebug(
                            "Rerouting task {taskId} ({taskType}) to local UpscaleTaskProcessor and continuing to search.",
                            task.Id,
                            task.Data.GetType().Name
                        );

                        await taskQueue.SendToLocalUpscaleAsync(task, linkedCts.Token);
                        // Handed off to the local processor; it owns the task from here. Drop our
                        // tracking (and the reaper exclusion) so a stale claim cannot be requeued
                        // while the local processor is still running it.
                        RemoveFromRunningTasks(task.Id);
                        trackedClaimId = null;
                        claimedTask = null;
                        continue;
                    }

                    if (task.Data is UpscaleTask upscaleData)
                    {
                        // Check if the target chapter file still exists before giving the task to the worker
                        using IServiceScope scope = scopeFactory.CreateScope();
                        var logger = scope.ServiceProvider.GetRequiredService<
                            ILogger<DistributedUpscaleTaskProcessor>
                        >();
                        var dbContext =
                            scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                        Chapter? chapter = await dbContext
                            .Chapters.Include(t => t.Manga)
                                .ThenInclude(t => t.Library)
                                    .ThenInclude(t => t.UpscalerProfile)
                            .Include(t => t.UpscalerProfile)
                            .FirstOrDefaultAsync(
                                c => c.Id == upscaleData.ChapterId,
                                linkedCts.Token
                            );
                        if (chapter == null)
                        {
                            // Chapter no longer exists, mark task as failed (persisted, so a
                            // restart does not replay a task that is already terminal). The terminal
                            // write uses the service token so a worker disconnect cannot cancel it.
                            await PersistFailedAsync(task, serviceStoppingToken);
                            claimedTask = null;

                            logger.LogWarning(
                                "Skipping task {taskId} because chapter file is missing.",
                                task.Id
                            );
                            continue;
                        }

                        // Guard equal/aliased/bind-mounted roots, symlink aliases and every
                        // recorded original archive before any short-circuit that could treat the
                        // original archive as an already-complete upscaled output or hand the task
                        // to a worker that would write through the alias. A resize, merge or move
                        // can commit while the preflight waits for the mutation gate, so the
                        // preflight reloads the chapter graph on each attempt and recomputes the
                        // paths, root/identity checks and protection decisions from those rows.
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
                                EvaluateHandoffPreflightAsync,
                                linkedCts.Token
                            );

                        if (!evaluation.Succeeded || evaluation.Index is null)
                        {
                            string refusalReason = evaluation.RefusalReason
                                ?? OriginalArchiveProtectionPreflight.SessionUnavailableRefusalReason;
                            string message =
                                $"Refusing to hand off upscale task {task.Id} for chapter {chapter.Id} ({chapter.FileName}): original archive protection refused the source or upscaled path: {refusalReason}. The original archive was preserved and the chapter was not marked upscaled.";
                            logger.LogError(message);
                            await PersistFailedAsync(task, serviceStoppingToken);
                            claimedTask = null;
                            continue;
                        }

                        ProtectionPreflightResult handoff = evaluation.Value;
                        OriginalArchiveIndex protectedOriginals = evaluation.Index;

                        // Recheck the refreshed source path: a rename or move can commit while the
                        // preflight waits for the mutation gate, so the pre-wait chapter path may no
                        // longer exist even though the chapter itself was moved to a live path.
                        if (!File.Exists(handoff.OriginalPath))
                        {
                            await PersistFailedAsync(task, serviceStoppingToken);
                            claimedTask = null;
                            logger.LogWarning(
                                "Skipping task {taskId} because chapter file is missing.",
                                task.Id
                            );
                            continue;
                        }

                        if (handoff.RootDecision.Action != ArchiveMutationDecision.Proceed)
                        {
                            string message =
                                $"Refusing to hand off upscale task {task.Id} for chapter {chapter.Id} ({chapter.FileName}): {handoff.RootDecision.Reason}. The original archive was preserved and the chapter was not marked upscaled.";
                            logger.LogError(message);
                            await PersistFailedAsync(task, serviceStoppingToken);
                            claimedTask = null;
                            continue;
                        }

                        // A symlinked directory/file inside a distinct upscaled root can still make
                        // the upscaled path resolve to the original archive. Never skip the task as
                        // "already upscaled" or hand it off when the target aliases the source.
                        if (handoff.ChapterIdentity != PathIdentity.Different)
                        {
                            string message =
                                $"Refusing to hand off upscale task {task.Id} for chapter {chapter.Id} ({chapter.FileName}): the upscaled path '{handoff.UpscaledPath}' is not verified as physically distinct from the original archive '{handoff.OriginalPath}' ({handoff.ChapterIdentity}). The original archive was preserved and the chapter was not marked upscaled.";
                            logger.LogError(message);
                            await PersistFailedAsync(task, serviceStoppingToken);
                            claimedTask = null;
                            continue;
                        }

                        if (
                            handoff.SourceProtection.Action != ArchiveMutationDecision.Proceed
                            || handoff.TargetProtection.Action != ArchiveMutationDecision.Proceed
                        )
                        {
                            string refusalReason =
                                handoff.SourceProtection.Action != ArchiveMutationDecision.Proceed
                                    ? handoff.SourceProtection.Reason
                                    : handoff.TargetProtection.Reason;
                            string message =
                                $"Refusing to hand off upscale task {task.Id} for chapter {chapter.Id} ({chapter.FileName}): original archive protection refused the source or upscaled path: {refusalReason}. The original archive was preserved and the chapter was not marked upscaled.";
                            logger.LogError(message);
                            await PersistFailedAsync(task, serviceStoppingToken);
                            claimedTask = null;
                            continue;
                        }

                        async Task<ProtectionPreflightResult> EvaluateHandoffPreflightAsync(
                            OriginalArchiveIndex index,
                            Library refreshedLibrary,
                            CancellationToken token
                        )
                        {
                            token.ThrowIfCancellationRequested();
                            Library currentLibrary = chapter.Manga?.Library ?? refreshedLibrary;
                            string originalPath = chapter.NotUpscaledFullPath;
                            string upscaledPath = chapter.UpscaledFullPath ?? string.Empty;
                            ArchiveDecision rootDecision =
                                await ArchiveFileSafety.EvaluateLibraryRootAliasesAsync(
                                    currentLibrary.NotUpscaledLibraryPath,
                                    currentLibrary.UpscaledLibraryPath,
                                    logger,
                                    token
                                );
                            PathIdentity chapterIdentity = ArchiveFileSafety.ClassifyPathIdentity(
                                originalPath,
                                upscaledPath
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
                                    originalPath,
                                    chapter.Id,
                                    operationTargetsOwnOriginal: true,
                                    logger
                                );
                                targetDecision =
                                    sourceDecision.Action == ArchiveMutationDecision.Proceed
                                        ? index.Evaluate(
                                            upscaledPath,
                                            chapter.Id,
                                            operationTargetsOwnOriginal: false,
                                            logger
                                        )
                                        : sourceDecision;
                            }

                            return new ProtectionPreflightResult(
                                currentLibrary,
                                originalPath,
                                upscaledPath,
                                rootDecision,
                                chapterIdentity,
                                sourceDecision,
                                targetDecision
                            );
                        }

                        // check if it is already upscaled
                        if (chapter.IsUpscaled)
                        {
                            await PersistCompletedAsync(task, serviceStoppingToken);
                            claimedTask = null;
                            logger.LogInformation(
                                "Skipping task {taskId} because chapter is already upscaled.",
                                task.Id
                            );
                            continue;
                        }

                        // check if the target file already exists and has equal pages
                        if (File.Exists(chapter.UpscaledFullPath))
                        {
                            var metadataHandling =
                                scope.ServiceProvider.GetRequiredService<IMetadataHandlingService>();

                            // Check if splits were just applied
                            var splitState =
                                await dbContext.ChapterSplitProcessingStates.FirstOrDefaultAsync(
                                    s => s.ChapterId == upscaleData.ChapterId,
                                    linkedCts.Token
                                );

                            bool splitsJustApplied =
                                splitState != null
                                && splitState.Status == SplitProcessingStatus.Applied
                                && splitState.LastAppliedDetectorVersion
                                    == SplitDetectionService.CURRENT_DETECTOR_VERSION;

                            bool pagesEqual = await metadataHandling.PagesEqualAsync(
                                chapter.NotUpscaledFullPath,
                                chapter.UpscaledFullPath
                            );
                            if (splitsJustApplied && !pagesEqual)
                            {
                                // If pages don't match despite splits being applied, schedule a repair
                                UpscalerProfile? profile =
                                    (chapter.UpscalerProfile?.Id == upscaleData.UpscalerProfileId)
                                        ? chapter.UpscalerProfile
                                        : await dbContext.UpscalerProfiles.FirstOrDefaultAsync(
                                            p => p.Id == upscaleData.UpscalerProfileId,
                                            linkedCts.Token
                                        );

                                if (profile != null)
                                {
                                    logger.LogInformation(
                                        "Pages do not match for chapter {chapterId} despite splits being applied. Scheduling RepairUpscaleTask.",
                                        chapter.Id
                                    );
                                    var newRepairTask = new RepairUpscaleTask(chapter, profile);
                                    await taskQueue.EnqueueAsync(newRepairTask);

                                    await PersistCompletedAsync(task, serviceStoppingToken);
                                    claimedTask = null;
                                    continue;
                                }
                            }
                            else if (splitsJustApplied || pagesEqual)
                            {
                                // Page-name equality is not proof this archive belongs to this
                                // chapter or is a valid upscale. Accept the existing target only
                                // when its metadata, expected path, page set and upscaler marker all
                                // verify strictly; otherwise fail and schedule recovery without
                                // marking the chapter upscaled.
                                var verificationFileSystem =
                                    scope.ServiceProvider.GetService<IFileSystem>()
                                    ?? new GenericFileSystem();
                                IReadOnlyCollection<string> ownedSeriesTitles =
                                    await MangaOwnership.LoadOwnedSeriesTitlesAsync(
                                        dbContext,
                                        chapter,
                                        logger,
                                        linkedCts.Token
                                    );
                                string verificationTargetPath = chapter.UpscaledFullPath
                                    ?? string.Empty;
                                string verificationSourcePath = chapter.NotUpscaledFullPath;
                                bool targetVerified;
                                string? targetFailureReason;
                                (targetVerified, targetFailureReason) =
                                    await UpscaledChapterFileHelper.TryVerifyAdoptableTargetAsync(
                                        verificationFileSystem,
                                        metadataHandling,
                                        logger,
                                        chapter,
                                        verificationSourcePath,
                                        verificationTargetPath,
                                        chapter.Manga?.PrimaryTitle ?? string.Empty,
                                        ownedSeriesTitles,
                                        linkedCts.Token,
                                        targetProtectionEvaluator: async ct =>
                                        {
                                            OriginalArchivePreflightEvaluation<ArchiveDecision> verifyEvaluation =
                                                await OriginalArchiveProtectionPreflight.EvaluateAsync(
                                                    dbContext,
                                                    token =>
                                                        OriginalArchiveProtectionPreflight.ReloadChapterGraphAsync(
                                                            dbContext,
                                                            chapter,
                                                            token
                                                        ),
                                                    logger,
                                                    async (index, refreshedLibrary, token) =>
                                                    {
                                                        token.ThrowIfCancellationRequested();
                                                        string currentTargetPath =
                                                            chapter.UpscaledFullPath
                                                            ?? string.Empty;
                                                        if (
                                                            !string.Equals(
                                                                currentTargetPath,
                                                                verificationTargetPath,
                                                                StringComparison.Ordinal
                                                            )
                                                        )
                                                        {
                                                            return new ArchiveDecision(
                                                                ArchiveMutationDecision.Refuse,
                                                                "the chapter's upscaled path changed while the existing target was being verified"
                                                            );
                                                        }

                                                        return index.Evaluate(
                                                            currentTargetPath,
                                                            chapter.Id,
                                                            operationTargetsOwnOriginal: false,
                                                            logger
                                                        );
                                                    },
                                                    ct,
                                                    protectedOriginals
                                                );
                                            if (!verifyEvaluation.Succeeded)
                                            {
                                                return new ArchiveDecision(
                                                    ArchiveMutationDecision.Refuse,
                                                    verifyEvaluation.RefusalReason
                                                        ?? OriginalArchiveProtectionPreflight.SessionUnavailableRefusalReason
                                                );
                                            }

                                            protectedOriginals = verifyEvaluation.Index
                                                ?? protectedOriginals;
                                            return verifyEvaluation.Value;
                                        }
                                    );

                                if (!targetVerified)
                                {
                                    logger.LogWarning(
                                        "Refusing to treat existing target {TargetPath} for chapter {ChapterId} as this chapter's upscaled archive: {Reason}. Scheduling integrity recovery and failing task {TaskId} without marking the chapter upscaled.",
                                        chapter.UpscaledFullPath,
                                        chapter.Id,
                                        targetFailureReason
                                            ?? "the existing target could not be verified as this chapter's upscaled archive",
                                        task.Id
                                    );
                                    await EnqueueIntegrityRecoveryAsync(chapter.Manga?.Library);
                                    await PersistFailedAsync(task, serviceStoppingToken);
                                    claimedTask = null;
                                    continue;
                                }

                                ChapterMarkUpscaledOutcome markOutcome;
                                await using (
                                    LibraryMutationBatch markBatch =
                                        await LibraryArchiveMutationGate.AcquireBatchAsync(
                                            LibraryGraphMutationVersioning.ConfiguredRoots(
                                                chapter.Manga?.Library
                                            ),
                                            linkedCts.Token
                                        )
                                )
                                {
                                    markOutcome = await ChapterRowWriteGuard.TryMarkUpscaledAsync(
                                        dbContext,
                                        chapter,
                                        chapter.UpscalerProfileId,
                                        linkedCts.Token
                                    );
                                    if (markOutcome == ChapterMarkUpscaledOutcome.Updated)
                                    {
                                        markBatch.MarkMutationStarting();
                                        markBatch.PublishMutationVersion();
                                    }
                                }

                                if (markOutcome != ChapterMarkUpscaledOutcome.Updated)
                                {
                                    logger.LogWarning(
                                        "Refusing to mark existing target {TargetPath} upscaled for chapter {ChapterId} on task {TaskId}: the chapter row was {Outcome} concurrently. The verified target was preserved, the chapter was not overwritten, and integrity recovery was scheduled.",
                                        chapter.UpscaledFullPath,
                                        chapter.Id,
                                        task.Id,
                                        markOutcome == ChapterMarkUpscaledOutcome.Deleted
                                            ? "deleted"
                                            : "changed"
                                    );
                                    await EnqueueIntegrityRecoveryAsync(chapter.Manga?.Library);
                                    await PersistFailedAsync(task, serviceStoppingToken);
                                    claimedTask = null;
                                    continue;
                                }

                                await PersistCompletedAsync(task, serviceStoppingToken);
                                claimedTask = null;
                                logger.LogInformation(
                                    "Skipping task {taskId} because target file already exists and is strictly verified (SplitsApplied: {splitsApplied}).",
                                    task.Id,
                                    splitsJustApplied
                                );
                                continue;
                            }
                        }
                    }

                    // A merge/ingest CancelCurrent during the (long) pre-handoff window mutates this
                    // exact instance to Canceled and drops it from runningTasks. The worker's page
                    // RPCs would then be rejected, but handing it off still wastes round-trips and
                    // leaves the RemoteRepairState/context created during preparation leaked. Re-check
                    // the tracked instance immediately before the handoff and abandon it if it is gone.
                    if (!IsTrackedProcessingTask(task))
                    {
                        CleanupRepairFiles(task.Id, logger);
                        claimedTask = null;
                        tcs.TrySetCanceled(linkedCts.Token);
                        break;
                    }

                    handedOff = tcs.TrySetResult(task);
                    if (!handedOff)
                    {
                        // Requester couldn't accept the task (likely cancelled). A failed handoff is
                        // an infrastructure event, not a task failure, so it is requeued without
                        // consuming the retry budget and cannot become terminal because of it.
                        await RequeueClaimedTaskAsync(task, serviceStoppingToken);
                    }

                    claimedTask = null;
                    completed = true; // Task has been successfully passed or re-enqueued.
                }
            }
            catch (OperationCanceledException)
            {
                tcs.TrySetCanceled(linkedCts.Token);

                // A claimed task that never reached a handoff is stranded in Processing unless it
                // is requeued here: it is no longer in the in-memory set and the reaper only sees
                // runningTasks.
                if (claimedTask != null)
                {
                    await RequeueClaimedTaskAsync(claimedTask, serviceStoppingToken);
                }

                // A request/worker token cancellation (worker disconnect or request timeout) must
                // not terminate ExecuteAsync. Only stop when the service itself is stopping.
                if (stoppingToken.IsCancellationRequested)
                {
                    break;
                }

                logger.LogDebug(
                    "Task request was cancelled by the requesting worker; continuing to serve remote workers."
                );
            }
            catch (Exception ex)
            {
                // Log before surfacing: the worker only sees an RPC error, so without this the
                // server-side cause of a failed handoff is lost.
                logger.LogError(
                    ex,
                    "Failed to serve a task request; the claimed task will be requeued."
                );
                tcs.TrySetException(ex);

                // An unexpected error after the claim but before handoff must not strand the task.
                if (claimedTask != null)
                {
                    await RequeueClaimedTaskAsync(claimedTask, serviceStoppingToken);
                }
            }
            finally
            {
                // A claim tracked but not handed off (requeued, terminal, rerouted or deferred) is no
                // longer ours; drop it so CancelCurrent and the reaper do not act on a task this
                // processor no longer owns. A handed-off task stays in runningTasks.
                if (trackedClaimId is int trackedId && !handedOff)
                {
                    RemoveFromRunningTasks(trackedId);
                }
            }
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
                    taskQueue.ReEnqueue(task);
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

    private async Task<bool> HasSameChapterApplyTaskAsync(int chapterId, CancellationToken ct)
    {
        using IServiceScope scope = scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        return await ChapterConflictGuard.HasSameChapterApplyTaskAsync(dbContext, chapterId, ct);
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

        _ = StatusChanged?.Invoke(task);
    }

    /// <summary>
    ///     Gets the remote repair state for a specific task ID.
    /// </summary>
    public RemoteRepairState? GetRemoteRepairState(int taskId)
    {
        using (_lock.EnterScope())
        {
            return remoteRepairStates.TryGetValue(taskId, out RemoteRepairState? state)
                ? state
                : null;
        }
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
            using IServiceScope scope = scopeFactory.CreateScope();
            var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            await LibraryIntegrityRecoveryScheduler.TryEnqueueAsync(
                dbContext,
                taskQueue,
                library,
                logger
            );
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

        RepairCompletionOutcome repairOutcome = RepairCompletionOutcome.Completed;
        if (dbTask.Data is RepairUpscaleTask repairTask)
        {
            repairOutcome = await HandleRepairTaskCompletion(
                repairTask,
                dbTask,
                scope.ServiceProvider
            );
        }

        if (repairOutcome == RepairCompletionOutcome.Requeued)
        {
            // The handler already put the row back to Pending (a transient read failure); leave it
            // for re-dispatch instead of persisting a terminal state.
            return;
        }

        if (repairOutcome == RepairCompletionOutcome.Completed)
        {
            int affected = await taskPersistenceService.CompleteTaskAsync(taskId);
            if (affected == 0)
            {
                // The row was already terminal (e.g. canceled) when this late completion arrived.
                // The database is the source of truth, so do not emit a contradictory status.
                return;
            }

            dbTask.ProcessedAt = time;
            dbTask.Status = PersistedTaskStatus.Completed;
            _ = StatusChanged?.Invoke(dbTask);
        }
        else
        {
            // HandleRepairTaskCompletion returns false when the merge could not be applied (missing
            // chapter, missing repair state or an unexpected error) and has already logged it. Drop
            // any remaining repair state and persist a terminal Failed state so the row is not left
            // Processing until the next startup reset.
            var logger = scope.ServiceProvider.GetRequiredService<
                ILogger<DistributedUpscaleTaskProcessor>
            >();
            CleanupRepairFiles(taskId, logger);
            await PersistFailedAsync(dbTask, serviceStoppingToken);
        }
    }

    /// <summary>Outcome of finishing a remote repair, so the caller does not persist a terminal state
    /// after a transient failure has already requeued the task.</summary>
    private enum RepairCompletionOutcome
    {
        /// <summary>The repair was applied; mark the task completed.</summary>
        Completed,

        /// <summary>The repair could not be applied; mark the task failed.</summary>
        Failed,

        /// <summary>A transient read failure already requeued the task; leave its status alone.</summary>
        Requeued,
    }

    /// <summary>
    ///     Handles the completion of a repair task by merging the upscaled missing pages back into the original CBZ.
    /// </summary>
    private async Task<RepairCompletionOutcome> HandleRepairTaskCompletion(
        RepairUpscaleTask repairTask,
        PersistedTask persistedTask,
        IServiceProvider services
    )
    {
        var logger = services.GetRequiredService<ILogger<DistributedUpscaleTaskProcessor>>();
        var dbContext = services.GetRequiredService<ApplicationDbContext>();
        var repairService = services.GetRequiredService<IRepairService>();
        var metadataHandling = services.GetRequiredService<IMetadataHandlingService>();

        // Get the stored repair state and take a usage lease before any await. Cleanup
        // (cancel/forget) removes the state and requests disposal, but disposal is deferred until
        // this completion releases the lease, so the RepairContext and its work directory cannot be
        // torn down underneath the in-progress completion.
        RemoteRepairState? repairState;
        using (_lock.EnterScope())
        {
            if (!remoteRepairStates.TryGetValue(persistedTask.Id, out repairState))
            {
                logger.LogError("No repair state found for repair task {taskId}", persistedTask.Id);
                return RepairCompletionOutcome.Failed;
            }
        }

        if (!repairState.TryBeginUse())
        {
            logger.LogDebug(
                "Repair state for task {taskId} is already being cleaned up; skipping completion.",
                persistedTask.Id
            );
            return RepairCompletionOutcome.Failed;
        }

        try
        {
            Chapter? chapter = await dbContext
                .Chapters.Include(c => c.Manga)
                    .ThenInclude(m => m.Library)
                .Include(c => c.UpscalerProfile)
                .FirstOrDefaultAsync(c => c.Id == repairTask.ChapterId);

            if (chapter == null)
            {
                logger.LogError(
                    "Chapter {chapterId} not found for repair task {taskId}",
                    repairTask.ChapterId,
                    persistedTask.Id
                );
                return RepairCompletionOutcome.Failed;
            }

            if (chapter.UpscaledFullPath == null)
            {
                logger.LogError(
                    "Upscaled path not set for chapter {chapterId}",
                    repairTask.ChapterId
                );
                return RepairCompletionOutcome.Failed;
            }

            // A rename, merge or library move can commit while the preflight waits for the
            // mutation gate. The preflight reloads the tracked chapter graph on each attempt and
            // recomputes paths, root/identity checks and protection decisions from those rows; the
            // refreshed original/upscaled paths below are used by the rest of the completion.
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
                    EvaluateCompletionPreflightAsync,
                    serviceStoppingToken
                );

            if (!evaluation.Succeeded || evaluation.Index is null)
            {
                string refusalReason = evaluation.RefusalReason
                    ?? OriginalArchiveProtectionPreflight.SessionUnavailableRefusalReason;
                logger.LogError(
                    "Refusing to complete repair task {taskId} for chapter {chapterId}: original archive protection refused the source or upscaled path: {Reason}. All files were preserved.",
                    persistedTask.Id,
                    chapter.Id,
                    refusalReason
                );
                return RepairCompletionOutcome.Failed;
            }

            ProtectionPreflightResult completionPreflight = evaluation.Value;
            OriginalArchiveIndex protectedOriginals = evaluation.Index;
            string originalPath = completionPreflight.OriginalPath;
            string upscaledPath = completionPreflight.UpscaledPath;

            if (completionPreflight.RootDecision.Action != ArchiveMutationDecision.Proceed)
            {
                logger.LogError(
                    "Refusing to complete repair task {taskId} for chapter {chapterId}: {Reason}. All files were preserved.",
                    persistedTask.Id,
                    chapter.Id,
                    completionPreflight.RootDecision.Reason
                );
                return RepairCompletionOutcome.Failed;
            }

            // Check if the repair is still needed (files might have changed)
            if (completionPreflight.ChapterIdentity != PathIdentity.Different)
            {
                logger.LogError(
                    "Refusing to complete repair task {taskId} for chapter {chapterId}: the upscaled path '{UpscaledPath}' is not verified as physically distinct from the original archive '{OriginalPath}' ({Identity}). All files were preserved.",
                    persistedTask.Id,
                    chapter.Id,
                    upscaledPath,
                    originalPath,
                    completionPreflight.ChapterIdentity
                );
                return RepairCompletionOutcome.Failed;
            }

            if (
                completionPreflight.SourceProtection.Action != ArchiveMutationDecision.Proceed
                || completionPreflight.TargetProtection.Action != ArchiveMutationDecision.Proceed
            )
            {
                string refusalReason =
                    completionPreflight.SourceProtection.Action != ArchiveMutationDecision.Proceed
                        ? completionPreflight.SourceProtection.Reason
                        : completionPreflight.TargetProtection.Reason;
                logger.LogError(
                    "Refusing to complete repair task {taskId} for chapter {chapterId}: original archive protection refused the source or upscaled path: {Reason}. All files were preserved.",
                    persistedTask.Id,
                    chapter.Id,
                    refusalReason
                );
                return RepairCompletionOutcome.Failed;
            }

            async Task<ProtectionPreflightResult> EvaluateCompletionPreflightAsync(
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

            PageDifferenceResult differences = await metadataHandling.AnalyzePageDifferencesAsync(
                originalPath,
                upscaledPath
            );
            if (differences.Corrupt)
            {
                // A malformed archive reports no missing pages; completing here would discard the
                // already-upscaled pages and leave a corrupt source marked repaired. Fail terminally.
                logger.LogError(
                    "A source archive for repair task {taskId} is corrupt; failing the repair.",
                    persistedTask.Id
                );
                if (repairTask.ForcedPages.Count > 0)
                {
                    // The queued forced pages must not stay Queued behind a terminal failure:
                    // record the failure on them and the state row first.
                    await MarkLegacyRepairFailedBestEffortAsync(
                        services,
                        logger,
                        repairTask.ChapterId,
                        repairTask.ForcedPages,
                        $"A source archive for repair task {persistedTask.Id} is corrupt; failing the repair."
                    );
                }
                return RepairCompletionOutcome.Failed;
            }

            if (differences.ReadFailed)
            {
                // A transient read failure (locked/half-written archive) is not "no differences";
                // requeue without consuming the retry budget instead of discarding the work.
                logger.LogWarning(
                    "Could not read a source archive for repair task {taskId}; requeuing.",
                    persistedTask.Id
                );
                await RequeueClaimedTaskAsync(persistedTask, serviceStoppingToken);
                return RepairCompletionOutcome.Requeued;
            }

            // A forced page can be present in both archives, so the raw difference above may not
            // list it. A forced repair acts only against the exact archive pair the analyzer
            // fingerprinted; resolve the forced pages and let the effective difference drive the
            // merge below.
            bool hasForcedPages = repairTask.ForcedPages.Count > 0;
            if (hasForcedPages)
            {
                if (repairTask.ForcedSettings is not { } forcedSettings)
                {
                    string message = "the task carries forced pages but no forced repair settings.";
                    logger.LogError(
                        "Repair task {taskId} has forced pages but no forced repair settings; failing it.",
                        persistedTask.Id
                    );
                    await MarkLegacyRepairFailedBestEffortAsync(
                        services,
                        logger,
                        repairTask.ChapterId,
                        repairTask.ForcedPages,
                        message
                    );
                    return RepairCompletionOutcome.Failed;
                }

                string? currentFingerprint = LegacyColorRepairFingerprint.Compute(
                    originalPath,
                    upscaledPath
                );
                if (
                    !string.Equals(
                        currentFingerprint,
                        forcedSettings.ArchiveFingerprint,
                        StringComparison.Ordinal
                    )
                )
                {
                    string message =
                        "the archive pair changed since the repair was queued (fingerprint mismatch).";
                    logger.LogError(
                        "The archive pair for repair task {taskId} changed since the repair was queued (fingerprint mismatch); failing the forced repair.",
                        persistedTask.Id
                    );
                    await MarkLegacyRepairFailedBestEffortAsync(
                        services,
                        logger,
                        repairTask.ChapterId,
                        repairTask.ForcedPages,
                        message
                    );
                    return RepairCompletionOutcome.Failed;
                }

                RepairPageSelectionResult selection = await RepairPageSelection.ResolveAsync(
                    differences,
                    originalPath,
                    upscaledPath,
                    repairTask.ForcedPages,
                    CancellationToken.None
                );
                if (selection.FailureReason is not null)
                {
                    logger.LogError(
                        "Forced page resolution for repair task {taskId} failed: {Reason}; failing the forced repair.",
                        persistedTask.Id,
                        selection.FailureReason
                    );
                    await MarkLegacyRepairFailedBestEffortAsync(
                        services,
                        logger,
                        repairTask.ChapterId,
                        repairTask.ForcedPages,
                        selection.FailureReason
                    );
                    return RepairCompletionOutcome.Failed;
                }

                differences = selection.Differences;
            }

            if (differences.AreEqual)
            {
                logger.LogInformation(
                    "Chapter \"{chapterFileName}\" of {seriesTitle} no longer needs repair, marking as completed",
                    chapter.FileName,
                    chapter.Manga!.PrimaryTitle
                );
                // Clean up repair state since repair is no longer needed
                CleanupRepairFiles(persistedTask.Id, logger);
                return RepairCompletionOutcome.Completed;
            }

            // Verify the upscaled missing pages file exists
            if (
                string.IsNullOrEmpty(repairState.UpscaledMissingPagesCbzPath)
                || !File.Exists(repairState.UpscaledMissingPagesCbzPath)
            )
            {
                logger.LogError(
                    "Upscaled missing pages CBZ not found for repair task {taskId}: {path}",
                    persistedTask.Id,
                    repairState.UpscaledMissingPagesCbzPath
                );
                return RepairCompletionOutcome.Failed;
            }

            if (repairState.RepairContext is null)
            {
                logger.LogError(
                    "No RepairContext found for repair task {taskId}",
                    persistedTask.Id
                );
                return RepairCompletionOutcome.Failed;
            }

            RepairContext? repairContext = repairState.RepairContext;

            try
            {
                // persistedTask.Data.Progress.StatusMessage = "Merging repaired pages";
                _ = StatusChanged?.Invoke(persistedTask);

                // Reuse the completion pre-flight index for the merge instead of reloading: the
                // merge session re-validates the snapshot under the held library gate and reloads
                // fresh through the loader below when it went stale, incomplete or unversioned
                // meanwhile (only read-only analysis ran between the two loads).
                Library library = chapter.Manga!.Library;
                string?[] libraryRoots =
                [
                    library.NotUpscaledLibraryPath,
                    library.UpscaledLibraryPath,
                ];
                // The repair task's own profile stamps the merged marker; the chapter's current
                // profile is the fallback when the task's profile row is gone. A forced repair
                // stamps its transient inferred profile instead (never persisted).
                UpscalerProfile? mergeProfile = hasForcedPages
                    ? repairTask.ForcedSettings!.ToProfile()
                    : await dbContext.UpscalerProfiles.FirstOrDefaultAsync(c =>
                        c.Id == repairTask.UpscalerProfileId
                    ) ?? chapter.UpscalerProfile;
                repairService.MergeRepairResults(
                    repairContext,
                    upscaledPath,
                    logger,
                    protectedOriginals!,
                    chapter.Id,
                    libraryRoots,
                    () =>
                        OriginalArchiveIndex
                            .LoadForLibraryAsync(dbContext, library, CancellationToken.None)
                            .GetAwaiter()
                            .GetResult(),
                    mergeProfile
                );

                logger.LogInformation(
                    "Successfully completed remote repair of chapter \"{chapterFileName}\" of {seriesTitle}",
                    chapter.FileName,
                    chapter.Manga!.PrimaryTitle
                );

                var chapterChangedNotifier = services.GetRequiredService<IChapterChangedNotifier>();
                _ = chapterChangedNotifier.Notify(chapter, true);

                if (hasForcedPages)
                {
                    // Record the repair against the pair it produced; the state row is
                    // bookkeeping, so a failure here must not undo the already-committed repair.
                    await MarkLegacyRepairRepairedBestEffortAsync(
                        services,
                        logger,
                        chapter.Id,
                        repairTask.ForcedPages,
                        originalPath,
                        upscaledPath
                    );
                }

                // Apply any title changes that happened in the meantime
                try
                {
                    var metadataChanger = services.GetRequiredService<IMangaMetadataChanger>();
                    await metadataChanger.ApplyMangaTitleToUpscaledAsync(
                        chapter,
                        chapter.Manga.PrimaryTitle,
                        upscaledPath
                    );
                }
                catch (Exception ex)
                {
                    // The repaired archive is already committed; metadata application failing must
                    // not delete or roll it back. Preserve it and let integrity recovery reconcile.
                    logger.LogError(
                        ex,
                        "Repair of chapter \"{chapterFileName}\" of {seriesTitle} succeeded but applying the upscaled title metadata failed for task {taskId}; preserving the repaired archive for integrity recovery.",
                        chapter.FileName,
                        chapter.Manga.PrimaryTitle,
                        persistedTask.Id
                    );
                    try
                    {
                        ITaskQueue? taskQueue = services.GetService<ITaskQueue>();
                        await LibraryIntegrityRecoveryScheduler.TryEnqueueAsync(
                            dbContext,
                            taskQueue,
                            chapter.Manga.Library,
                            logger
                        );
                    }
                    catch (Exception recoveryEx)
                    {
                        logger.LogWarning(
                            recoveryEx,
                            "Could not schedule library integrity recovery for library {LibraryId} after metadata application failed for chapter {ChapterId}.",
                            chapter.Manga.Library.Id,
                            chapter.Id
                        );
                    }
                }

                return RepairCompletionOutcome.Completed;
            }
            finally
            {
                CleanupRepairFiles(persistedTask.Id, logger);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to complete repair task {taskId}", persistedTask.Id);
            CleanupRepairFiles(persistedTask.Id, logger);
            return RepairCompletionOutcome.Failed;
        }
        finally
        {
            repairState.EndUse(logger);
        }
    }

    /// <summary>
    ///     Records a failed forced repair on the chapter's legacy colour-route state. The state
    ///     row is bookkeeping only: when the service is not registered or the write fails, the
    ///     failure is logged and swallowed so the task's own terminal failure still surfaces.
    /// </summary>
    private static async Task MarkLegacyRepairFailedBestEffortAsync(
        IServiceProvider services,
        ILogger logger,
        int chapterId,
        IReadOnlyCollection<ForcedRepairPage> forcedPages,
        string failureMessage
    )
    {
        try
        {
            ILegacyColorRepairStateService? stateService =
                services.GetService<ILegacyColorRepairStateService>();
            if (stateService is null)
            {
                return;
            }

            await stateService.MarkFailedAsync(
                chapterId,
                forcedPages.Select(page => page.OutputEntryName).ToList(),
                failureMessage,
                CancellationToken.None
            );
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Could not record the failed legacy colour-route repair for chapter {ChapterId}.",
                chapterId
            );
        }
    }

    /// <summary>
    ///     Records a completed forced repair on the chapter's legacy colour-route state, re-
    ///     fingerprinting the pair the repair just produced. Bookkeeping only: a failure is
    ///     logged and swallowed so the committed repair is not reported as failed.
    /// </summary>
    private static async Task MarkLegacyRepairRepairedBestEffortAsync(
        IServiceProvider services,
        ILogger logger,
        int chapterId,
        IReadOnlyCollection<ForcedRepairPage> forcedPages,
        string sourceArchivePath,
        string upscaledArchivePath
    )
    {
        try
        {
            ILegacyColorRepairStateService? stateService =
                services.GetService<ILegacyColorRepairStateService>();
            if (stateService is null)
            {
                return;
            }

            await stateService.MarkRepairedAsync(
                chapterId,
                forcedPages.Select(page => page.OutputEntryName).ToList(),
                LegacyColorRepairFingerprint.Compute(sourceArchivePath, upscaledArchivePath),
                CancellationToken.None
            );
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Could not record the completed legacy colour-route repair for chapter {ChapterId}.",
                chapterId
            );
        }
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
                    spool.SealSession(capturedSession, state);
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
        try
        {
            RemoteRepairState? repairState;
            using (_lock.EnterScope())
            {
                if (!remoteRepairStates.TryGetValue(taskId, out repairState))
                {
                    return; // No repair state found, nothing to clean up
                }

                remoteRepairStates.Remove(taskId);
            }

            // Dispose the repair context and delete its files after releasing _lock: RepairContext.Dispose
            // recursively deletes a directory, and holding _lock across that IO would block keep-alives,
            // progress updates, cancellation and IsRunningRemotely for the duration. If a completion
            // still holds a usage lease, the state defers cleanup until that lease is released.
            repairState.RequestCleanup(logger);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to clean up repair files for task {taskId}", taskId);
        }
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

            // A failed remote repair must also drop its RemoteRepairState and prepared CBZ/temp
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
            _ = StatusChanged?.Invoke(localTask);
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
            // A forced legacy colour-route repair validates its payload before anything else: a
            // corrupted or hand-edited payload must fail terminally without touching an archive,
            // and the failure is recorded so the chapter's repair state reflects it.
            bool hasForcedPages = repairTask.ForcedPages.Count > 0;
            if (hasForcedPages)
            {
                string? forcedPayloadError = null;
                if (repairTask.ForcedSettings is null)
                {
                    forcedPayloadError =
                        "the task carries forced pages but no forced repair settings";
                }
                else if (!repairTask.ForcedSettings.TryValidate(out string? settingsError))
                {
                    forcedPayloadError = settingsError;
                }
                else if (
                    repairTask.ForcedPages.Any(page =>
                        string.IsNullOrWhiteSpace(page.SourceEntryName)
                        || string.IsNullOrWhiteSpace(page.OutputEntryName)
                    )
                )
                {
                    forcedPayloadError = "a forced page is missing an archive entry name";
                }

                if (forcedPayloadError is not null)
                {
                    string message =
                        $"Refusing to prepare the forced legacy colour-route repair for task {persistedTask.Id} of chapter {repairTask.ChapterId}: {forcedPayloadError}. No files were modified.";
                    logger.LogError(message);
                    await MarkLegacyRepairFailedBestEffortAsync(
                        services,
                        logger,
                        repairTask.ChapterId,
                        repairTask.ForcedPages,
                        message
                    );
                    ClearTransientPreparationFailures(persistedTask.Id);
                    await PersistFailedAsync(persistedTask, serviceStoppingToken);
                    return RepairPreparationOutcome.Terminal;
                }
            }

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
                ?? await dbContext.UpscalerProfiles.FirstOrDefaultAsync(
                    c => c.Id == repairTask.UpscalerProfileId,
                    cancellationToken
                );

            // A forced repair runs with the settings it inferred (the transient profile below),
            // so a missing stored profile row must not fail it; an ordinary repair needs the
            // resolved profile exactly as before.
            if (chapter == null || (!hasForcedPages && upscalerProfile == null))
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
                    cancellationToken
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

            // A forced repair acts only against the exact archive pair the analyzer fingerprinted.
            // The check runs before any archive is read for repair, so a stale decision fails
            // without a single byte being written.
            if (hasForcedPages)
            {
                string? currentFingerprint = LegacyColorRepairFingerprint.Compute(
                    currentStoragePath,
                    upscaleTargetPath
                );
                if (
                    !string.Equals(
                        currentFingerprint,
                        repairTask.ForcedSettings!.ArchiveFingerprint,
                        StringComparison.Ordinal
                    )
                )
                {
                    string message =
                        $"Refusing to prepare the forced legacy colour-route repair for task {persistedTask.Id} of chapter \"{chapter.FileName}\": the archive pair changed since the repair was queued (fingerprint mismatch). No files were modified.";
                    logger.LogError(message);
                    await MarkLegacyRepairFailedBestEffortAsync(
                        services,
                        logger,
                        repairTask.ChapterId,
                        repairTask.ForcedPages,
                        message
                    );
                    ClearTransientPreparationFailures(persistedTask.Id);
                    CleanupRepairFiles(persistedTask.Id, logger);
                    await PersistFailedAsync(persistedTask, serviceStoppingToken);
                    return RepairPreparationOutcome.Terminal;
                }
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
                if (hasForcedPages)
                {
                    // The queued forced pages must not stay Queued behind a terminal failure:
                    // record the failure on them and the state row first.
                    await MarkLegacyRepairFailedBestEffortAsync(
                        services,
                        logger,
                        repairTask.ChapterId,
                        repairTask.ForcedPages,
                        $"The source archive for repair task {persistedTask.Id} of chapter \"{chapter.FileName}\" is corrupt."
                    );
                }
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
                    if (hasForcedPages)
                    {
                        await MarkLegacyRepairFailedBestEffortAsync(
                            services,
                            logger,
                            repairTask.ChapterId,
                            repairTask.ForcedPages,
                            $"Could not read the source archive for repair task {persistedTask.Id} of chapter \"{chapter.FileName}\"."
                        );
                    }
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

            // A forced page can be present in both archives, so the raw difference above may not
            // list it. Resolve the forced pages against the archive pair and let the effective
            // difference drive the preparation below. An ordinary repair keeps the interface's
            // default (no forced stems) rather than an empty collection: PrepareRepairContext's
            // contract treats the two alike, but callers and test doubles distinguish them.
            IReadOnlyCollection<string>? forcedStems = null;
            if (hasForcedPages)
            {
                RepairPageSelectionResult selection = await RepairPageSelection.ResolveAsync(
                    differences,
                    currentStoragePath,
                    upscaleTargetPath,
                    repairTask.ForcedPages,
                    cancellationToken
                );

                if (selection.FailureReason is not null)
                {
                    string message =
                        $"Refusing to prepare the forced legacy colour-route repair for task {persistedTask.Id} of chapter \"{chapter.FileName}\": {selection.FailureReason}. No files were modified.";
                    logger.LogError(message);
                    await MarkLegacyRepairFailedBestEffortAsync(
                        services,
                        logger,
                        repairTask.ChapterId,
                        repairTask.ForcedPages,
                        message
                    );
                    ClearTransientPreparationFailures(persistedTask.Id);
                    CleanupRepairFiles(persistedTask.Id, logger);
                    await PersistFailedAsync(persistedTask, serviceStoppingToken);
                    return RepairPreparationOutcome.Terminal;
                }

                differences = selection.Differences;
                forcedStems = selection.ForcedStems;

                // Re-check after the forced-page resolution: the selection re-opened both archives,
                // and a corruption or read failure it surfaced is handled exactly like the raw
                // analysis above (the selection carries the analysis's read flags over).
                if (differences.Corrupt)
                {
                    logger.LogError(
                        "The source archive for repair task {TaskId} of chapter \"{chapterFileName}\" is corrupt after forced-page resolution; failing it.",
                        persistedTask.Id,
                        chapter.FileName
                    );
                    await MarkLegacyRepairFailedBestEffortAsync(
                        services,
                        logger,
                        repairTask.ChapterId,
                        repairTask.ForcedPages,
                        $"The source archive for repair task {persistedTask.Id} of chapter \"{chapter.FileName}\" is corrupt after forced-page resolution."
                    );
                    ClearTransientPreparationFailures(persistedTask.Id);
                    await PersistFailedAsync(persistedTask, serviceStoppingToken);
                    return RepairPreparationOutcome.Terminal;
                }

                if (differences.ReadFailed)
                {
                    int consecutiveFailures = IncrementTransientPreparationFailures(
                        persistedTask.Id
                    );
                    int budget = Math.Max(1, repairTask.RetryFor);
                    if (consecutiveFailures >= budget)
                    {
                        logger.LogError(
                            "Source archive for repair task {TaskId} stayed unreadable across {Failures} preparations (budget {Budget}) after forced-page resolution; failing it.",
                            persistedTask.Id,
                            consecutiveFailures,
                            budget
                        );
                        await MarkLegacyRepairFailedBestEffortAsync(
                            services,
                            logger,
                            repairTask.ChapterId,
                            repairTask.ForcedPages,
                            $"Could not read the source archive for repair task {persistedTask.Id} of chapter \"{chapter.FileName}\" after forced-page resolution."
                        );
                        ClearTransientPreparationFailures(persistedTask.Id);
                        CleanupRepairFiles(persistedTask.Id, logger);
                        await PersistFailedAsync(persistedTask, serviceStoppingToken);
                        return RepairPreparationOutcome.Terminal;
                    }

                    logger.LogWarning(
                        "Could not read a source archive for repair task {TaskId} after forced-page resolution; requeuing ({Failures}/{Budget}).",
                        persistedTask.Id,
                        consecutiveFailures,
                        budget
                    );
                    await DeferClaimedTaskAsync(persistedTask, logger);
                    return RepairPreparationOutcome.Requeued;
                }
            }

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
                prepareMissingPagesCbz: false,
                forcedReupscaleStems: forcedStems
            );

            if (differences.MissingPages.Count > 0)
            {
                // Create and store remote repair state. Page streaming reads the missing pages from
                // the original source, so only the upscaled output path is tracked here.
                var repairState = new RemoteRepairState
                {
                    UpscaledMissingPagesCbzPath = repairContext.UpscaledMissingCbz,
                    RepairContext = repairContext,
                };

                using (_lock.EnterScope())
                {
                    remoteRepairStates[persistedTask.Id] = repairState;
                }

                // persistedTask.Data.Progress.StatusMessage = "Prepared for remote upscaling";
                persistedTask.Data.Progress.Total = differences.MissingPages.Count;
                persistedTask.Data.Progress.Current = 0;
                // persistedTask.Data.Progress.ProgressUnit = "pages";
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
                // resolved profile is the fallback when the task's profile row is gone. A forced
                // repair stamps its transient inferred profile instead (never persisted).
                UpscalerProfile? mergeProfile = hasForcedPages
                    ? repairTask.ForcedSettings!.ToProfile()
                    : await dbContext.UpscalerProfiles.FirstOrDefaultAsync(
                        c => c.Id == repairTask.UpscalerProfileId,
                        cancellationToken
                    ) ?? upscalerProfile;
                repairService.MergeRepairResults(
                    repairContext,
                    upscaleTargetPath,
                    logger,
                    protectedOriginals!,
                    chapter.Id,
                    libraryRoots,
                    () =>
                        OriginalArchiveIndex
                            .LoadForLibraryAsync(dbContext, library, CancellationToken.None)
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

        persistedTask.Status = PersistedTaskStatus.Pending;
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

        persistedTask.Status = PersistedTaskStatus.Pending;

        // The guarded update above already persisted Pending, so re-add to the in-memory queue
        // without another database write. The sorted set deduplicates by (Order, Id).
        try
        {
            taskQueue.ReEnqueue(persistedTask);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Failed to re-enqueue claimed task {TaskId}; the periodic replay will recover it.",
                persistedTask.Id
            );
        }

        _ = StatusChanged?.Invoke(persistedTask);
        return true;
    }

    /// <summary>
    ///     State information for managing remote repair operations.
    ///     Contains file paths and context data needed for the remote repair workflow.
    /// </summary>
    public class RemoteRepairState
    {
        private readonly object _usageGate = new();
        private int _activeUsers;
        private bool _cleanupRequested;
        private bool _cleanupCompleted;

        /// <summary>
        ///     Path where the upscaled missing pages CBZ will be stored after remote processing.
        /// </summary>
        public string UpscaledMissingPagesCbzPath { get; set; } = string.Empty;

        /// <summary>
        ///     RepairContext instance for reconstructing the repair process during remote processing.
        ///     This context is created during preparation and disposed during cleanup.
        /// </summary>
        public RepairContext? RepairContext { get; set; }

        /// <summary>
        ///     Marks the state as in use by a completion. Returns <c>false</c> when cleanup has
        ///     already been requested or performed, so the caller must not touch the repair context.
        /// </summary>
        public bool TryBeginUse()
        {
            lock (_usageGate)
            {
                if (_cleanupRequested || _cleanupCompleted)
                {
                    return false;
                }

                _activeUsers++;
                return true;
            }
        }

        /// <summary>
        ///     Releases a usage lease. If cleanup is pending and this was the last user, the repair
        ///     context is disposed and the temporary files are deleted.
        /// </summary>
        public void EndUse(ILogger logger)
        {
            bool runCleanup;
            lock (_usageGate)
            {
                _activeUsers--;
                runCleanup = _cleanupRequested && _activeUsers <= 0 && !_cleanupCompleted;
                if (runCleanup)
                {
                    _cleanupCompleted = true;
                }
            }

            if (runCleanup)
            {
                Cleanup(logger);
            }
        }

        /// <summary>
        ///     Requests cleanup. Cleanup runs immediately unless a completion currently holds a usage
        ///     lease, in which case it is deferred until the lease is released.
        /// </summary>
        public void RequestCleanup(ILogger logger)
        {
            bool runCleanup;
            lock (_usageGate)
            {
                _cleanupRequested = true;
                runCleanup = _activeUsers <= 0 && !_cleanupCompleted;
                if (runCleanup)
                {
                    _cleanupCompleted = true;
                }
            }

            if (runCleanup)
            {
                Cleanup(logger);
            }
        }

        private void Cleanup(ILogger logger)
        {
            try
            {
                RepairContext?.Dispose();
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "RepairContext dispose threw during remote repair cleanup.");
            }

            DeleteFileIfPresent(UpscaledMissingPagesCbzPath, logger);
        }

        private static void DeleteFileIfPresent(string path, ILogger logger)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                return;
            }

            try
            {
                File.Delete(path);
                logger.LogDebug("Cleaned up repair file: {path}", path);
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Failed to delete repair file {path}", path);
            }
        }
    }
}
