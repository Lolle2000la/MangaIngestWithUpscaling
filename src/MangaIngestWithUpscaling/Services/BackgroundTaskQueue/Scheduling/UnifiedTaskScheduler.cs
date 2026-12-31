using System.Collections.Concurrent;
using System.Globalization;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks.WorkflowSteps;
using MangaIngestWithUpscaling.Services.ChapterManagement;
using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Services.QuietHours;
using Microsoft.EntityFrameworkCore;

namespace MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling;

/// <summary>Live handle for a task lease currently held by a local or remote worker.</summary>
public sealed class ClaimedTaskLease
{
    private readonly CancellationTokenSource _cts = new();
    private int _cancelReason;
    private int _isPrefetch;

    public required PersistedTask Task { get; init; }
    public required WorkerRegistration Worker { get; init; }
    public required IReadOnlyList<ResolvedLockTarget> Locks { get; init; }
    public required TaskExecutionScope ExecutionScope { get; init; }
    public required string? StagingKey { get; init; }
    public DateTime ClaimedAtUtc { get; init; } = DateTime.UtcNow;
    public DateTime LastHeartbeatUtc { get; set; } = DateTime.UtcNow;
    public bool CancelRequested { get; set; }
    public bool IsPrefetch
    {
        get => Volatile.Read(ref _isPrefetch) != 0;
        internal set => Volatile.Write(ref _isPrefetch, value ? 1 : 0);
    }

    public CancellationToken CancellationToken => _cts.Token;
    public TaskCompletionSource Released { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCancellationReason CancellationReason =>
        (TaskCancellationReason)Volatile.Read(ref _cancelReason);

    internal void RequestCancel(TaskCancellationReason reason)
    {
        CancelRequested = true;
        Interlocked.Exchange(ref _cancelReason, (int)reason);
        ExecutionScope.SetCancellationReason(reason);
        try
        {
            _cts.Cancel();
        }
        catch (ObjectDisposedException) { }
    }

    internal void DisposeCts()
    {
        try
        {
            _cts.Dispose();
        }
        catch (ObjectDisposedException) { }
    }
}

/// <summary>Snapshot of a connected worker and its group load for diagnostics/UI.</summary>
public sealed record WorkerStatusSnapshot(
    string WorkerId,
    string GroupId,
    WorkerKind Kind,
    string DisplayName,
    IReadOnlyCollection<string> Capabilities,
    string? EngineIdentity,
    int ActiveTasks,
    int GroupUsedSlots,
    int GroupCapacity,
    bool ObeysQuietHours,
    DateTime RegisteredAtUtc,
    bool IsPaused = false,
    bool IsEphemeral = false,
    bool IsOnline = true,
    DateTime? LastSeenUtc = null,
    IReadOnlyCollection<string>? DisabledCapabilities = null,
    bool HasQuietHoursOverride = false,
    bool ManualJobsBypassQuietHours = false,
    int PrefetchUsedSlots = 0,
    int PrefetchCapacity = 0
);

/// <summary>
///     Unified persisted task scheduler replacing the split Standard/Upscale queues,
///     <c>_reroutedUpscaleChannel</c>, and <c>ChapterConflictGuard</c>.
///     Coordinates capability/locality matching, fine-grained worker capabilities,
///     <c>engine_identity</c> resume affinity, hierarchical live-resolved locks with atomic
///     multi-lock acquisition and FIFO/writer-preference barriers, weighted processor groups with
///     reserved drain headroom, DAG dependencies, job-pinned spool admission control, unified
///     cancellation/preemption, and durable lease heartbeats.
/// </summary>
public class UnifiedTaskScheduler : IDisposable
{
    // Aliases of the shared ordering contract so existing scheduler/UI references stay valid
    // while TaskQueueOrdering remains the single source of truth for queue order.
    public const int PriorityMaintenance = TaskQueueOrdering.PriorityMaintenance;
    public const int PriorityNormal = TaskQueueOrdering.PriorityNormal;
    public const int PriorityRunNow = TaskQueueOrdering.PriorityRunNow;
    public const int SpoolDrainPriorityBoost = TaskQueueOrdering.SpoolDrainPriorityBoost;

    /// <summary>
    ///     How long a resumed spool task prefers a worker matching its previous
    ///     <see cref="PersistedTask.PreferredEngineIdentity" /> before falling back to any capable
    ///     worker.
    /// </summary>
    public static readonly TimeSpan EngineAffinityWindow = TimeSpan.FromSeconds(30);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly TaskDefinitionCatalog _definitions;
    private readonly TaskHandlerRegistry _handlers;
    private readonly ITaskLockService? _taskLockService;
    private readonly IDeletionMarkerManager? _deletionMarkers;
    private readonly IQuietHoursGate? _quietHours;
    private WorkerSettingsService? _workerSettings;
    private Action<string, bool>? _workerRemovedCallback;
    private readonly ILogger<UnifiedTaskScheduler> _logger;

    private readonly SemaphoreSlim _enqueueGate = new(1, 1);
    private readonly SemaphoreSlim _claimGate = new(1, 1);
    private readonly SemaphoreSlim _reconcileGate = new(1, 1);
    private bool _startupReconciled;
    private readonly object _stateLock = new();
    private readonly object _snapshotLock = new();
    private readonly Dictionary<int, TaskJob> _trackedJobs = new();
    private readonly Dictionary<int, PersistedTask> _trackedTasks = new();
    private volatile IReadOnlyList<TaskJob> _activeJobsSnapshot = [];
    private volatile IReadOnlyList<PersistedTask> _activeTasksSnapshot = [];
    private readonly TaskLockTable _lockTable = new();

    private readonly Dictionary<
        string,
        (WorkerRegistration Reg, DateTime RegisteredAtUtc, long Generation)
    > _workers = new(StringComparer.Ordinal);
    private long _nextWorkerGeneration;
    private readonly Dictionary<string, ProcessorGroupState> _groups = new(StringComparer.Ordinal);
    private readonly Dictionary<int, ClaimedTaskLease> _activeLeases = new();

    // Event-driven wake-up signal bumped whenever tasks arrive, finish, cancel, or release locks.
    private readonly object _signalLock = new();
    private TaskCompletionSource _workSignal = NewSignal();
    private long _signalVersion;

    private int _disposed;

    public UnifiedTaskScheduler(
        IServiceScopeFactory scopeFactory,
        TaskDefinitionCatalog definitions,
        TaskHandlerRegistry handlers,
        SpoolAdmissionController spoolAdmission,
        ILogger<UnifiedTaskScheduler> logger,
        ITaskLockService? taskLockService = null,
        IDeletionMarkerManager? deletionMarkers = null,
        IQuietHoursGate? quietHours = null
    )
    {
        _scopeFactory = scopeFactory;
        _definitions = definitions;
        _handlers = handlers;
        SpoolAdmission = spoolAdmission;
        _logger = logger;
        _taskLockService = taskLockService;
        _deletionMarkers = deletionMarkers;
        _quietHours = quietHours;
    }

    public SpoolAdmissionController SpoolAdmission { get; }
    public TaskDefinitionCatalog Definitions => _definitions;
    public TaskHandlerRegistry Handlers => _handlers;
    public bool GlobalMlPaused { get; private set; }

    public void SetWorkerSettingsService(WorkerSettingsService workerSettings)
    {
        _workerSettings = workerSettings;
    }

    public void SetWorkerRemovedCallback(Action<string, bool>? callback)
    {
        _workerRemovedCallback = callback;
    }

    public void SetGlobalMlPaused(bool paused)
    {
        GlobalMlPaused = paused;
        WorkersChanged?.Invoke();
        if (!paused)
        {
            SignalWorkAvailable();
        }
    }

    public bool IsWorkerEffectivelyPaused(string workerId)
    {
        lock (_stateLock)
        {
            if (!_workers.TryGetValue(workerId, out var entry))
            {
                return false;
            }

            return IsWorkerEffectivelyPaused(entry.Reg);
        }
    }

    private bool IsWorkerEffectivelyPaused(WorkerRegistration worker)
    {
        bool isMlOrRemote =
            worker.Kind == WorkerKind.Remote
            || worker.Capabilities.Contains(TaskCapabilities.MlUpscale)
            || worker.Capabilities.Contains(TaskCapabilities.MlSplitDetect);
        if (!isMlOrRemote)
        {
            return false;
        }

        if (_workerSettings is not null)
        {
            return _workerSettings.IsPauseRequested(worker.WorkerId);
        }

        return GlobalMlPaused || worker.IsPaused;
    }

    public void UpdateWorkerRuntimePolicy(
        string workerId,
        bool isPaused,
        IReadOnlySet<string> disabledCapabilities,
        bool manualJobsBypassQuietHours,
        QuietHoursConfig? quietHoursOverride
    )
    {
        bool updated = false;
        lock (_stateLock)
        {
            if (_workers.TryGetValue(workerId, out var entry))
            {
                entry.Reg.IsPaused = isPaused;
                entry.Reg.DisabledCapabilities = disabledCapabilities;
                entry.Reg.ManualJobsBypassQuietHours = manualJobsBypassQuietHours;
                entry.Reg.QuietHoursOverride = quietHoursOverride;
                updated = true;
            }
        }

        if (updated)
        {
            WorkersChanged?.Invoke();
            SignalWorkAvailable();
        }
    }

    public string? GetAssignedWorkerId(int taskId)
    {
        lock (_stateLock)
        {
            return _activeLeases.TryGetValue(taskId, out ClaimedTaskLease? lease)
                ? lease.Worker.WorkerId
                : null;
        }
    }

    /// <summary>
    ///     Returns the scheduler's authoritative in-memory snapshot of active
    ///     (<see cref="TaskJobStatus.Pending" />, <see cref="TaskJobStatus.Processing" />, and
    ///     <see cref="TaskJobStatus.Failed" />) jobs, updated atomically before <see cref="JobChanged" />
    ///     is raised.
    /// </summary>
    public IReadOnlyList<TaskJob> GetActiveJobsSnapshot() => _activeJobsSnapshot;

    /// <summary>
    ///     Returns the scheduler's authoritative in-memory snapshot of tracked tasks, updated
    ///     atomically before <see cref="TaskChanged" /> / <see cref="TaskRemoved" /> is raised.
    /// </summary>
    public IReadOnlyList<PersistedTask> GetActiveTasksSnapshot() => _activeTasksSnapshot;

    public event Func<PersistedTask, Task>? TaskChanged;
    public event Func<PersistedTask, Task>? TaskRemoved;
    public event Func<TaskJob, Task>? JobChanged;
    public event Action? WorkersChanged;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        lock (_stateLock)
        {
            foreach (ClaimedTaskLease lease in _activeLeases.Values)
            {
                lease.RequestCancel(TaskCancellationReason.Shutdown);
                lease.Released.TrySetResult();
                lease.DisposeCts();
            }

            _activeLeases.Clear();
        }

        _enqueueGate.Dispose();
        _claimGate.Dispose();
        _reconcileGate.Dispose();
    }

    public void RegisterWorker(WorkerRegistration registration)
    {
        ArgumentNullException.ThrowIfNull(registration);
        lock (_stateLock)
        {
            long generation = ++_nextWorkerGeneration;
            _workers[registration.WorkerId] = (registration, DateTime.UtcNow, generation);
            if (!_groups.ContainsKey(registration.GroupId))
            {
                _groups[registration.GroupId] = new ProcessorGroupState(
                    registration.GroupId,
                    registration.GroupCapacity,
                    registration.MaxHeavyInGroup,
                    registration.ReservedLightSlotsInGroup
                );
            }
        }

        WorkersChanged?.Invoke();
        SignalWorkAvailable();
    }

    public bool IsWorkerOnline(string workerId)
    {
        lock (_stateLock)
        {
            return _workers.ContainsKey(workerId);
        }
    }

    public void UnregisterWorker(string workerId)
    {
        bool removed;
        bool isEphemeral = false;
        lock (_stateLock)
        {
            if (_workers.TryGetValue(workerId, out var entry))
            {
                isEphemeral = entry.Reg.IsEphemeral;
            }

            removed = _workers.Remove(workerId);
            if (removed)
            {
                // Drop empty groups whose workers are all gone so stale capacities don't linger.
                var remainingGroups = _workers.Values.Select(w => w.Reg.GroupId).ToHashSet();
                foreach (string groupId in _groups.Keys.ToList())
                {
                    if (!remainingGroups.Contains(groupId))
                    {
                        _groups.Remove(groupId);
                    }
                }
            }
        }

        if (removed)
        {
            _workerRemovedCallback?.Invoke(workerId, isEphemeral);
            WorkersChanged?.Invoke();
        }
    }

    /// <summary>
    ///     Gracefully disconnects a remote worker: atomically snapshots its active leases,
    ///     unregisters it so it immediately appears offline (and cannot claim new work), and
    ///     releases only those snapshotted <c>(TaskId, Attempt)</c> leases back to <c>Pending</c>
    ///     without consuming their retry budget.
    /// </summary>
    public async Task<IReadOnlyList<int>> DisconnectWorkerAsync(
        string workerId,
        string reason = "Worker disconnected",
        CancellationToken cancellationToken = default,
        Action<int, int>? onTaskReleased = null
    )
    {
        if (string.IsNullOrWhiteSpace(workerId))
        {
            return [];
        }

        List<(int TaskId, int Attempt)> leasedTargets = [];
        bool removed;
        bool isEphemeral = false;
        lock (_stateLock)
        {
            if (
                _workers.TryGetValue(workerId, out var entry)
                && entry.Reg.Kind != WorkerKind.Remote
            )
            {
                throw new NonRemoteWorkerException(
                    $"Worker '{workerId}' is not a remote worker and cannot be disconnected."
                );
            }

            if (entry.Reg is not null)
            {
                isEphemeral = entry.Reg.IsEphemeral;
            }

            foreach (ClaimedTaskLease lease in _activeLeases.Values)
            {
                if (string.Equals(lease.Worker.WorkerId, workerId, StringComparison.Ordinal))
                {
                    leasedTargets.Add((lease.Task.Id, lease.Task.Attempt));
                }
            }

            removed = _workers.Remove(workerId);
            if (removed)
            {
                var remainingGroups = _workers.Values.Select(w => w.Reg.GroupId).ToHashSet();
                foreach (string groupId in _groups.Keys.ToList())
                {
                    if (!remainingGroups.Contains(groupId))
                    {
                        _groups.Remove(groupId);
                    }
                }
            }
        }

        if (removed)
        {
            _workerRemovedCallback?.Invoke(workerId, isEphemeral);
            WorkersChanged?.Invoke();
        }

        var releasedTaskIds = new List<int>();
        foreach ((int taskId, int attempt) in leasedTargets)
        {
            bool released = await ReleaseTaskForPauseAsync(
                    taskId,
                    reason,
                    cancellationToken,
                    expectedWorkerId: workerId,
                    expectedAttempt: attempt
                )
                .ConfigureAwait(false);
            if (released)
            {
                onTaskReleased?.Invoke(taskId, attempt);
                releasedTaskIds.Add(taskId);
            }
        }

        return releasedTaskIds;
    }

    /// <summary>
    ///     Unregisters remote workers that have not checked in within <paramref name="maxIdle" />
    ///     and do not hold any active task lease. Local workers are never removed.
    /// </summary>
    public int UnregisterStaleWorkers(TimeSpan maxIdle)
    {
        DateTime cutoff = DateTime.UtcNow - maxIdle;
        List<(string WorkerId, bool IsEphemeral)> removedWorkers = [];

        lock (_stateLock)
        {
            var busyWorkerIds = _activeLeases
                .Values.Select(l => l.Worker.WorkerId)
                .ToHashSet(StringComparer.Ordinal);

            var staleEntries = _workers
                .Where(kvp =>
                    kvp.Value.Reg.Kind == WorkerKind.Remote
                    && kvp.Value.RegisteredAtUtc < cutoff
                    && !busyWorkerIds.Contains(kvp.Key)
                )
                .Select(kvp => (kvp.Key, kvp.Value.Reg.IsEphemeral))
                .ToList();

            foreach ((string id, bool isEphemeral) in staleEntries)
            {
                if (_workers.Remove(id))
                {
                    removedWorkers.Add((id, isEphemeral));
                }
            }

            if (removedWorkers.Count > 0)
            {
                var remainingGroups = _workers.Values.Select(w => w.Reg.GroupId).ToHashSet();
                foreach (string groupId in _groups.Keys.ToList())
                {
                    if (!remainingGroups.Contains(groupId))
                    {
                        _groups.Remove(groupId);
                    }
                }
            }
        }

        if (removedWorkers.Count > 0)
        {
            foreach ((string id, bool isEphemeral) in removedWorkers)
            {
                _workerRemovedCallback?.Invoke(id, isEphemeral);
            }

            WorkersChanged?.Invoke();
        }

        return removedWorkers.Count;
    }

    public IReadOnlyList<WorkerStatusSnapshot> GetWorkersSnapshot()
    {
        lock (_stateLock)
        {
            var result = new List<WorkerStatusSnapshot>(_workers.Count);
            foreach ((WorkerRegistration reg, DateTime registeredAt, _) in _workers.Values)
            {
                int active = _activeLeases.Values.Count(l => l.Worker.WorkerId == reg.WorkerId);
                ProcessorGroupState? group = _groups.GetValueOrDefault(reg.GroupId);
                WorkerSettings? ws = _workerSettings?.TryGetWorkerSettings(reg.WorkerId);
                result.Add(
                    new WorkerStatusSnapshot(
                        reg.WorkerId,
                        reg.GroupId,
                        reg.Kind,
                        !string.IsNullOrWhiteSpace(ws?.DisplayName)
                            ? ws.DisplayName
                            : reg.DisplayName ?? reg.WorkerId,
                        reg.Capabilities.ToArray(),
                        reg.EngineIdentity,
                        active,
                        group?.UsedSlots ?? 0,
                        group?.Capacity ?? reg.GroupCapacity,
                        reg.ObeysQuietHours || reg.QuietHoursOverride is not null,
                        registeredAt,
                        IsPaused: IsWorkerEffectivelyPaused(reg),
                        IsEphemeral: reg.IsEphemeral,
                        IsOnline: true,
                        LastSeenUtc: ws?.LastSeenUtc,
                        DisabledCapabilities: reg.DisabledCapabilities.ToArray(),
                        HasQuietHoursOverride: reg.QuietHoursOverride is not null,
                        ManualJobsBypassQuietHours: reg.ManualJobsBypassQuietHours,
                        PrefetchUsedSlots: group?.GetPrefetchCountForWorker(reg.WorkerId) ?? 0,
                        PrefetchCapacity: Math.Max(0, reg.PrefetchCapacity)
                    )
                );
            }

            return result;
        }
    }

    public IReadOnlyList<WorkerStatusSnapshot> GetAllWorkerStatusesIncludingOffline()
    {
        var live = GetWorkersSnapshot().ToList();
        if (_workerSettings is null)
        {
            return live;
        }

        var onlineIds = live.Select(w => w.WorkerId).ToHashSet(StringComparer.Ordinal);
        foreach (WorkerSettings ws in _workerSettings.GetAllWorkerSettings())
        {
            if (onlineIds.Contains(ws.WorkerId) || ws.IsEphemeral)
            {
                continue;
            }

            IReadOnlySet<string> disabled = _workerSettings.GetDisabledCapabilities(ws.WorkerId);
            QuietHoursConfig? qh = _workerSettings.GetQuietHoursOverride(ws.WorkerId);
            live.Add(
                new WorkerStatusSnapshot(
                    ws.WorkerId,
                    ws.WorkerId,
                    WorkerKind.Remote,
                    string.IsNullOrWhiteSpace(ws.DisplayName) ? ws.WorkerId : ws.DisplayName,
                    [],
                    EngineIdentity: null,
                    ActiveTasks: 0,
                    GroupUsedSlots: 0,
                    GroupCapacity: 0,
                    ObeysQuietHours: qh is not null,
                    RegisteredAtUtc: ws.CreatedAt,
                    IsPaused: GlobalMlPaused || ws.IsPaused,
                    IsEphemeral: ws.IsEphemeral,
                    IsOnline: false,
                    LastSeenUtc: ws.LastSeenUtc,
                    DisabledCapabilities: disabled.ToArray(),
                    HasQuietHoursOverride: qh is not null,
                    ManualJobsBypassQuietHours: ws.ManualJobsBypassQuietHours
                )
            );
        }

        return live;
    }

    public bool IsTaskRunning(int taskId)
    {
        lock (_stateLock)
        {
            return _activeLeases.ContainsKey(taskId);
        }
    }

    public bool IsTaskPrefetch(int taskId)
    {
        lock (_stateLock)
        {
            return _activeLeases.TryGetValue(taskId, out ClaimedTaskLease? lease)
                && lease.IsPrefetch;
        }
    }

    public ClaimedTaskLease? GetActiveLease(int taskId)
    {
        lock (_stateLock)
        {
            return _activeLeases.TryGetValue(taskId, out ClaimedTaskLease? lease) ? lease : null;
        }
    }

    public void SignalWorkAvailable()
    {
        TaskCompletionSource toComplete;
        lock (_signalLock)
        {
            _signalVersion++;
            toComplete = _workSignal;
            _workSignal = NewSignal();
        }

        toComplete.TrySetResult();
    }

    public async Task WaitForWorkSignalAsync(
        long lastSeenVersion,
        TimeSpan maxWait,
        CancellationToken cancellationToken
    )
    {
        TaskCompletionSource signal;
        lock (_signalLock)
        {
            if (_signalVersion != lastSeenVersion)
            {
                return;
            }

            signal = _workSignal;
        }

        using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        delayCts.CancelAfter(maxWait);
        try
        {
            await signal.Task.WaitAsync(delayCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Periodic wake-up so NotBeforeUtc expirations or quiet-hours endings are observed.
        }
    }

    public long CurrentSignalVersion
    {
        get
        {
            lock (_signalLock)
            {
                return _signalVersion;
            }
        }
    }

    public async Task<PersistedTask> EnqueueAsync<T>(
        T taskData,
        string origin = "Manual",
        int? priorityOverride = null,
        CancellationToken cancellationToken = default
    )
        where T : BaseTask
    {
        ArgumentNullException.ThrowIfNull(taskData);
        TaskJob job = await EnqueueJobAsync(
                taskData.GetType().Name,
                origin,
                [new NewTaskSpec(taskData, PriorityOverride: priorityOverride)],
                cancellationToken: cancellationToken
            )
            .ConfigureAwait(false);
        return job.Tasks.First();
    }

    /// <summary>
    ///     Enqueues a multi-step upscale workflow DAG (<c>UpscalePages -&gt; FinalizeUpscale</c>)
    ///     pinned to a shared job staging key.
    /// </summary>
    public Task<TaskJob> EnqueueUpscaleJobAsync(
        int chapterId,
        int upscalerProfileId,
        bool updateIfProfileNew = false,
        string friendlyEntryName = "",
        string origin = "Manual",
        CancellationToken cancellationToken = default
    ) =>
        EnqueueJobAsync(
            kind: "Upscale",
            origin: origin,
            steps:
            [
                new NewTaskSpec(
                    new UpscalePagesTask(
                        chapterId,
                        upscalerProfileId,
                        isRepair: false,
                        updateIfProfileNew: updateIfProfileNew,
                        friendlyEntryName: friendlyEntryName
                    )
                ),
                new NewTaskSpec(
                    new FinalizeUpscaleTask(chapterId, upscalerProfileId, friendlyEntryName),
                    DependsOnIndices: [0],
                    DependencyCondition: TaskDependencyCondition.OnCompleted
                ),
            ],
            cancellationToken: cancellationToken
        );

    /// <summary>
    ///     Enqueues a 3-step repair workflow DAG
    ///     (<c>PrepareRepair -&gt; UpscalePages -&gt; CommitRepair</c>) with durable job staging so
    ///     restarts between steps never lose the prepared repair manifest.
    /// </summary>
    public Task<TaskJob> EnqueueRepairJobAsync(
        int chapterId,
        int upscalerProfileId,
        string friendlyEntryName = "",
        string origin = "Manual",
        CancellationToken cancellationToken = default
    ) =>
        EnqueueJobAsync(
            kind: "RepairUpscale",
            origin: origin,
            steps:
            [
                new NewTaskSpec(
                    new PrepareRepairTask(chapterId, upscalerProfileId, friendlyEntryName)
                ),
                new NewTaskSpec(
                    new UpscalePagesTask(
                        chapterId,
                        upscalerProfileId,
                        isRepair: true,
                        updateIfProfileNew: false,
                        friendlyEntryName: friendlyEntryName
                    ),
                    DependsOnIndices: [0],
                    DependencyCondition: TaskDependencyCondition.OnCompleted
                ),
                new NewTaskSpec(
                    new CommitRepairTask(chapterId, upscalerProfileId, friendlyEntryName),
                    DependsOnIndices: [1],
                    DependencyCondition: TaskDependencyCondition.OnCompleted
                ),
            ],
            cancellationToken: cancellationToken
        );

    /// <summary>
    ///     Enqueues a split-processing DAG (<c>DetectSplitCandidates -&gt; optional ApplySplits</c>)
    ///     so dependent steps stay grouped under one cancellable <see cref="TaskJob" />.
    /// </summary>
    public Task<TaskJob> EnqueueSplitPipelineAsync(
        int chapterId,
        int detectorVersion,
        bool autoApply,
        string origin = "Manual",
        CancellationToken cancellationToken = default
    )
    {
        var steps = new List<NewTaskSpec>
        {
            new(new DetectSplitCandidatesTask(chapterId, detectorVersion)),
        };
        if (autoApply)
        {
            steps.Add(
                new NewTaskSpec(
                    new ApplySplitsTask(chapterId, detectorVersion),
                    DependsOnIndices: [0],
                    DependencyCondition: TaskDependencyCondition.OnCompleted
                )
            );
        }

        return EnqueueJobAsync(
            kind: "SplitPipeline",
            origin: origin,
            steps: steps,
            cancellationToken: cancellationToken
        );
    }

    public virtual async Task<(bool Enqueued, PersistedTask? Task)> TryEnqueueDedupAsync<T>(
        T taskData,
        string origin = "Manual",
        int? priorityOverride = null,
        CancellationToken cancellationToken = default,
        bool allowFollowUpWhileProcessing = false
    )
        where T : BaseTask
    {
        ArgumentNullException.ThrowIfNull(taskData);
        ITaskDefinition def = _definitions.GetFor(taskData);
        string? dedupKey = def.GetDedupKey(taskData);

        await _enqueueGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!string.IsNullOrWhiteSpace(dedupKey))
            {
                using IServiceScope checkScope = _scopeFactory.CreateScope();
                var db = checkScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                bool exists = await db
                    .PersistedTasks.AsNoTracking()
                    .AnyAsync(
                        t =>
                            t.DedupKey == dedupKey
                            && (
                                t.Status == PersistedTaskStatus.Pending
                                || (
                                    !allowFollowUpWhileProcessing
                                    && t.Status == PersistedTaskStatus.Processing
                                )
                            ),
                        cancellationToken
                    )
                    .ConfigureAwait(false);
                if (exists)
                {
                    return (false, null);
                }
            }

            TaskJob job = await EnqueueJobCoreAsync(
                    taskData.GetType().Name,
                    origin,
                    [
                        new NewTaskSpec(
                            taskData,
                            PriorityOverride: priorityOverride,
                            DedupKeyOverride: dedupKey
                        ),
                    ],
                    stagingKey: null,
                    cancellationToken
                )
                .ConfigureAwait(false);
            return (true, job.Tasks.First());
        }
        finally
        {
            _enqueueGate.Release();
        }
    }

    public async Task<TaskJob> EnqueueJobAsync(
        string kind,
        string origin,
        IReadOnlyList<NewTaskSpec> steps,
        string? stagingKey = null,
        CancellationToken cancellationToken = default
    )
    {
        if (steps.Count == 0)
        {
            throw new ArgumentException(
                "A job must contain at least one task step.",
                nameof(steps)
            );
        }

        await _enqueueGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await EnqueueJobCoreAsync(kind, origin, steps, stagingKey, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _enqueueGate.Release();
        }
    }

    private async Task<TaskJob> EnqueueJobCoreAsync(
        string kind,
        string origin,
        IReadOnlyList<NewTaskSpec> steps,
        string? stagingKey,
        CancellationToken cancellationToken
    )
    {
        // Validate lock/deletion-marker rules before creating any rows.
        if (_taskLockService is not null)
        {
            foreach (NewTaskSpec step in steps)
            {
                await _taskLockService
                    .EnsureCanEnqueueAsync(step.Payload, cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        using IServiceScope scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        // Capture DeleteMangaTask recovery snapshots before persisting so a crash immediately
        // after enqueue still has the manga's file identity.
        foreach (NewTaskSpec step in steps)
        {
            if (step.Payload is DeleteMangaTask deleteTask && deleteTask.RecoverySnapshot is null)
            {
                deleteTask.RecoverySnapshot = await CaptureDeletionSnapshotAsync(
                        dbContext,
                        deleteTask.MangaId,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }
        }

        int nextOrder = (
            await dbContext
                .PersistedTasks.MaxAsync(t => (int?)t.Order, cancellationToken)
                .ConfigureAwait(false)
        ) ?? 0;

        var persistedSteps = new List<PersistedTask>(steps.Count);
        await using var tx = dbContext.Database.IsRelational()
            ? await dbContext
                .Database.BeginTransactionAsync(cancellationToken)
                .ConfigureAwait(false)
            : null;

        var job = new TaskJob
        {
            Kind = kind,
            Origin = origin,
            Status = TaskJobStatus.Pending,
            StagingKey = stagingKey,
            CreatedAt = DateTime.UtcNow,
        };
        dbContext.TaskJobs.Add(job);
        await dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        bool needsSpoolPin =
            !string.IsNullOrWhiteSpace(stagingKey)
            || steps.Any(s => _definitions.GetFor(s.Payload).SpoolRole != SpoolRole.None);
        if (string.IsNullOrWhiteSpace(job.StagingKey) && needsSpoolPin)
        {
            job.StagingKey = $"job-{job.Id}";
        }

        for (int i = 0; i < steps.Count; i++)
        {
            NewTaskSpec spec = steps[i];
            ITaskDefinition def = _definitions.GetFor(spec.Payload);
            string? groupKey = spec.GroupKeyOverride ?? def.GetGroupKey(spec.Payload);
            int sortOrder = spec.SortOrderOverride
                ?? await ResolveDefaultSortOrderAsync(
                        dbContext,
                        spec.Payload,
                        nextOrder + i + 1,
                        cancellationToken
                    )
                    .ConfigureAwait(false);

            var task = new PersistedTask
            {
                JobId = job.Id,
                Job = job,
                TaskType =
                    def.TaskType == nameof(BaseTask) ? spec.Payload.GetType().Name : def.TaskType,
                Data = spec.Payload,
                Locality = def.Locality,
                RequiredCapabilities = def.GetRequiredCapabilities(spec.Payload).ToList(),
                PreferredEngineIdentity = spec.PreferredEngineIdentity,
                SlotPolicy = def.SlotPolicy,
                SpoolRole = def.SpoolRole,
                DedupKey = spec.DedupKeyOverride ?? def.GetDedupKey(spec.Payload),
                Status = PersistedTaskStatus.Pending,
                Priority = spec.PriorityOverride ?? PriorityNormal,
                GroupKey = groupKey,
                SortOrder = sortOrder,
                NotBeforeUtc = spec.NotBeforeUtc,
                CreatedAt = DateTime.UtcNow,
                Order = nextOrder + i + 1,
                IsCancellable = def.DefaultIsCancellableRunning && spec.Payload.CanCancelRunning,
            };

            foreach (TaskLockRequest lockReq in def.GetLocks(spec.Payload).Distinct())
            {
                task.Locks.Add(
                    new PersistedTaskLock
                    {
                        ScopeKind = lockReq.ScopeKind,
                        ScopeId = lockReq.ScopeId,
                        Mode = lockReq.Mode,
                    }
                );
            }

            dbContext.PersistedTasks.Add(task);
            persistedSteps.Add(task);
        }

        await dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        // Now that task IDs exist, insert DAG dependency edges.
        bool hasDeps = false;
        for (int i = 0; i < steps.Count; i++)
        {
            NewTaskSpec spec = steps[i];
            if (spec.DependsOnIndices is null || spec.DependsOnIndices.Count == 0)
            {
                continue;
            }

            foreach (int depIndex in spec.DependsOnIndices.Distinct())
            {
                if (depIndex < 0 || depIndex >= persistedSteps.Count || depIndex == i)
                {
                    continue;
                }

                dbContext.PersistedTaskDependencies.Add(
                    new PersistedTaskDependency
                    {
                        TaskId = persistedSteps[i].Id,
                        DependsOnTaskId = persistedSteps[depIndex].Id,
                        Condition = spec.DependencyCondition,
                    }
                );
                hasDeps = true;
            }
        }

        if (hasDeps)
        {
            await dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        if (tx is not null)
        {
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        if (!string.IsNullOrWhiteSpace(job.StagingKey))
        {
            SpoolAdmission.Pin(job.StagingKey);
        }

        foreach (PersistedTask task in persistedSteps)
        {
            if (task.Data is DeleteMangaTask deleteTask)
            {
                _deletionMarkers?.MarkMangaForDeletion(
                    task.Id,
                    deleteTask.MangaId,
                    deleteTask.RecoverySnapshot?.LibraryId,
                    deleteTask.RecoverySnapshot?.Chapters.Select(c => c.ChapterId).ToArray()
                );
            }

            await NotifyTaskChangedAsync(task).ConfigureAwait(false);
        }

        await NotifyJobChangedAsync(job).ConfigureAwait(false);
        SignalWorkAvailable();
        return job;
    }

    public async Task<ClaimedTaskLease?> TryClaimForWorkerAsync(
        string workerId,
        CancellationToken cancellationToken = default,
        bool allowPrefetch = true
    )
    {
        WorkerRegistration worker;
        long expectedGeneration;
        lock (_stateLock)
        {
            if (!_workers.TryGetValue(workerId, out var entry))
            {
                return null;
            }

            worker = entry.Reg;
            expectedGeneration = entry.Generation;
        }

        if (IsWorkerEffectivelyPaused(worker))
        {
            return null;
        }

        await _claimGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using IServiceScope scope = _scopeFactory.CreateScope();
            var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            DateTime now = DateTime.UtcNow;

            List<PersistedTask> pending = await dbContext
                .PersistedTasks.Include(t => t.Locks)
                .Include(t => t.Dependencies)
                    .ThenInclude(d => d.DependsOnTask)
                .Include(t => t.Job)
                .Where(t => t.Status == PersistedTaskStatus.Pending)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            if (pending.Count == 0)
            {
                return null;
            }

            bool boostConsumers = SpoolAdmission.ShouldBoostConsumers();
            pending.Sort((a, b) => CompareCandidates(a, b, boostConsumers));

            Dictionary<int, IReadOnlyList<ResolvedLockTarget>> resolvedLocks =
                await TaskLockResolver
                    .ResolveBatchAsync(dbContext, pending, cancellationToken)
                    .ConfigureAwait(false);

            List<ResolvedLockTarget> pendingBarriers = [];
            HashSet<string> connectedEngineIdentities;
            lock (_stateLock)
            {
                connectedEngineIdentities = _workers
                    .Values.Select(w => w.Reg.EngineIdentity)
                    .Where(id => !string.IsNullOrWhiteSpace(id))
                    .Cast<string>()
                    .ToHashSet(StringComparer.Ordinal);
            }

            foreach (PersistedTask candidate in pending)
            {
                cancellationToken.ThrowIfCancellationRequested();

                // 1. Backoff / NotBeforeUtc gate
                if (candidate.NotBeforeUtc.HasValue && candidate.NotBeforeUtc.Value > now)
                {
                    candidate.WaitingReason = "Waiting for retry backoff";
                    continue;
                }

                // 2. DAG dependency gate
                if (!AreDependenciesSatisfied(candidate, out string? depReason))
                {
                    candidate.WaitingReason = depReason;
                    continue;
                }

                // 2.5. Per-candidate quiet hours gate
                bool obeysQuiet =
                    worker.ObeysQuietHours
                    || _workerSettings?.GetQuietHoursOverride(worker.WorkerId) is not null;
                if (obeysQuiet)
                {
                    bool isQuiet = _workerSettings is not null
                        ? _workerSettings.IsQuietNowForWorker(
                            worker.WorkerId,
                            candidate.Job?.Origin
                        )
                        : (worker.ObeysQuietHours && _quietHours?.Current.IsQuiet == true);
                    if (isQuiet)
                    {
                        candidate.WaitingReason = "Waiting for quiet hours";
                        continue;
                    }
                }

                // 3. Locality & capability match
                bool localityMatch =
                    candidate.Locality == TaskLocality.RemoteAllowed
                    || worker.Kind == WorkerKind.Local;
                IReadOnlySet<string> disabledCaps = _workerSettings?.GetDisabledCapabilities(
                    worker.WorkerId
                ) ?? worker.DisabledCapabilities;
                bool capsMatch =
                    localityMatch
                    && candidate.RequiredCapabilities.All(cap =>
                        worker.Capabilities.Contains(cap) && !disabledCaps.Contains(cap)
                    );

                // 4. Live lock conflict check (and writer-preference barrier for exclusive waiters)
                IReadOnlyList<ResolvedLockTarget> reqLocks = resolvedLocks.GetValueOrDefault(
                    candidate.Id
                ) ?? [];

                bool activeConflict = _lockTable.HasConflict(
                    reqLocks,
                    excludeTaskId: candidate.Id,
                    out ResolvedLockTarget? activeHolder
                );
                if (activeConflict)
                {
                    candidate.WaitingReason = activeHolder is { } h
                        ? $"Waiting for {TaskLockConflictRules.DescribeConflict(reqLocks[0], h)}"
                        : "Waiting for conflicting task";

                    // Only runnable-style tasks with an active blocker place a writer-preference
                    // barrier so an offline GPU cannot block unrelated LocalIo tasks.
                    if (
                        reqLocks.Any(l => l.Mode == TaskLockMode.Exclusive)
                        && (capsMatch || HasAnyCapableWorker(candidate))
                    )
                    {
                        pendingBarriers.AddRange(reqLocks);
                    }

                    continue;
                }

                if (TaskLockConflictRules.AnyConflict(reqLocks, pendingBarriers))
                {
                    candidate.WaitingReason = "Waiting behind earlier task on same entity";
                    continue;
                }

                if (!capsMatch)
                {
                    continue;
                }

                // 5. Engine identity resume affinity (brief window so a dead worker never stalls work)
                if (
                    !string.IsNullOrWhiteSpace(candidate.PreferredEngineIdentity)
                    && !string.Equals(
                        candidate.PreferredEngineIdentity,
                        worker.EngineIdentity,
                        StringComparison.Ordinal
                    )
                    && connectedEngineIdentities.Contains(candidate.PreferredEngineIdentity)
                    && candidate.LastHeartbeatUtc is DateTime lastHb
                    && now - lastHb < EngineAffinityWindow
                )
                {
                    candidate.WaitingReason = "Preferring worker with warm spool attempt";
                    continue;
                }

                // 6. Spool admission control (high-water pauses *new* producers; resumed continue)
                bool isResuming = candidate.Attempt > 0;
                if (
                    candidate.SpoolRole == SpoolRole.Producer
                    && !SpoolAdmission.CanDispatchProducer(isResuming)
                )
                {
                    candidate.WaitingReason = "Paused: spool high-water mark";
                    continue;
                }

                // 7. Processor group weighted slot check
                ProcessorGroupState? group;
                bool workerStillValid;
                lock (_stateLock)
                {
                    workerStillValid =
                        _workers.TryGetValue(worker.WorkerId, out var currentEntry)
                        && currentEntry.Generation == expectedGeneration;
                    if (!workerStillValid)
                    {
                        return null;
                    }

                    if (!_groups.TryGetValue(worker.GroupId, out group))
                    {
                        return null;
                    }

                    if (
                        !group.TryAcquire(
                            candidate.Id,
                            candidate.SlotPolicy,
                            candidate.SpoolRole,
                            worker.WorkerId
                        )
                    )
                    {
                        if (
                            !allowPrefetch
                            || worker.PrefetchCapacity <= 0
                            || !group.TryAcquirePrefetch(
                                candidate.Id,
                                worker.WorkerId,
                                worker.PrefetchCapacity,
                                candidate.SlotPolicy,
                                candidate.SpoolRole
                            )
                        )
                        {
                            continue;
                        }
                    }
                }

                bool locksAcquired = false;
                bool groupReleased = false;
                bool leaseCommitted = false;
                bool rowClaimed = false;
                int nextAttempt = candidate.Attempt + 1;
                ClaimedTaskLease lease;
                try
                {
                    // 8. Atomic lock acquisition
                    if (!_lockTable.TryAcquireTaskLocks(candidate.Id, reqLocks))
                    {
                        continue;
                    }

                    locksAcquired = true;

                    // Re-verify worker registration generation immediately before DB claim so a
                    // concurrent disconnect/re-registration cannot leave a claim assigned to a stale
                    // generation.
                    bool validBeforeClaim;
                    lock (_stateLock)
                    {
                        validBeforeClaim =
                            _workers.TryGetValue(worker.WorkerId, out var preClaimEntry)
                            && preClaimEntry.Generation == expectedGeneration;
                    }

                    if (!validBeforeClaim)
                    {
                        return null;
                    }

                    // 9. Compare-and-set DB claim
                    DateTime leaseExpires = now + worker.LeaseDuration;
                    int affected = await TryClaimRowAsync(
                            dbContext,
                            candidate.Id,
                            worker.WorkerId,
                            nextAttempt,
                            now,
                            leaseExpires,
                            cancellationToken
                        )
                        .ConfigureAwait(false);

                    if (affected == 0)
                    {
                        continue;
                    }

                    rowClaimed = true;

                    bool registeredAfterClaim;
                    lock (_stateLock)
                    {
                        registeredAfterClaim =
                            _workers.TryGetValue(worker.WorkerId, out var postClaimEntry)
                            && postClaimEntry.Generation == expectedGeneration;
                    }

                    if (!registeredAfterClaim)
                    {
                        // Worker disconnected or re-registered while the DB claim was in flight;
                        // revert the exact claimed attempt back to Pending so it is not stranded.
                        await TryRevertClaimedRowAsync(
                                dbContext,
                                candidate.Id,
                                worker.WorkerId,
                                nextAttempt,
                                CancellationToken.None
                            )
                            .ConfigureAwait(false);
                        rowClaimed = false;
                        SignalWorkAvailable();
                        return null;
                    }

                    if (candidate.JobId.HasValue && candidate.Job is not null)
                    {
                        await MarkJobProcessingAsync(dbContext, candidate.Job, cancellationToken)
                            .ConfigureAwait(false);
                    }

                    candidate.Status = PersistedTaskStatus.Processing;
                    candidate.AssignedWorkerId = worker.WorkerId;
                    candidate.Attempt = nextAttempt;
                    candidate.StartedAt = now;
                    candidate.LastHeartbeatUtc = now;
                    candidate.LeaseExpiresAtUtc = leaseExpires;
                    candidate.LastKeepAlive = now;
                    candidate.IsRemote = worker.Kind == WorkerKind.Remote;
                    candidate.WaitingReason = null;
                    candidate.IsCancellable =
                        _definitions.GetFor(candidate.Data).DefaultIsCancellableRunning
                        && candidate.Data.CanCancelRunning;
                    candidate.Data.Progress.ResetRuntimeState(candidate.IsCancellable);

                    string? stagingKey = candidate.Job?.StagingKey;
                    if (!string.IsNullOrWhiteSpace(stagingKey))
                    {
                        SpoolAdmission.Pin(stagingKey);
                    }

                    int capturedTaskId = candidate.Id;
                    var execScope = new TaskExecutionScope(
                        capturedTaskId,
                        candidate.JobId,
                        nextAttempt,
                        worker.WorkerId,
                        stagingKey,
                        candidate.Data.Progress,
                        onCancellableChanged: isCancellable =>
                            _ = PersistCancellableFlagAsync(capturedTaskId, isCancellable),
                        tryAcquireLease: (scopes, ct) =>
                            TryAcquireDynamicLeaseAsync(scopes, capturedTaskId, ct),
                        acquireLease: (scopes, ct) =>
                            AcquireDynamicLeaseAsync(scopes, capturedTaskId, ct)
                    );

                    lease = new ClaimedTaskLease
                    {
                        Task = candidate,
                        Worker = worker,
                        Locks = reqLocks,
                        ExecutionScope = execScope,
                        StagingKey = stagingKey,
                        ClaimedAtUtc = now,
                        LastHeartbeatUtc = now,
                    };

                    bool insertedLease;
                    lock (_stateLock)
                    {
                        insertedLease =
                            _workers.TryGetValue(worker.WorkerId, out var finalEntry)
                            && finalEntry.Generation == expectedGeneration;
                        if (insertedLease)
                        {
                            // Re-read prefetch state under _stateLock in case an active task released
                            // and promoted this allocation while TryClaimRowAsync was awaiting.
                            lease.IsPrefetch = group.IsPrefetchAllocation(candidate.Id);
                            _activeLeases[candidate.Id] = lease;
                            leaseCommitted = true;
                        }
                        else
                        {
                            ReleaseGroupAllocationLocked(group, candidate.Id);
                            groupReleased = true;
                        }
                    }

                    if (!insertedLease)
                    {
                        lease.Released.TrySetResult();
                        lease.DisposeCts();
                        await TryRevertClaimedRowAsync(
                                dbContext,
                                candidate.Id,
                                worker.WorkerId,
                                nextAttempt,
                                CancellationToken.None
                            )
                            .ConfigureAwait(false);
                        rowClaimed = false;
                        SignalWorkAvailable();
                        return null;
                    }
                }
                catch
                {
                    if (rowClaimed)
                    {
                        try
                        {
                            await TryRevertClaimedRowAsync(
                                    dbContext,
                                    candidate.Id,
                                    worker.WorkerId,
                                    nextAttempt,
                                    CancellationToken.None
                                )
                                .ConfigureAwait(false);
                        }
                        catch (Exception revertEx)
                        {
                            _logger.LogWarning(
                                revertEx,
                                "Failed to revert claimed task {TaskId} (attempt {Attempt}) during claim unwind.",
                                candidate.Id,
                                nextAttempt
                            );
                        }
                    }

                    throw;
                }
                finally
                {
                    if (!leaseCommitted)
                    {
                        if (locksAcquired)
                        {
                            _lockTable.ReleaseTaskLocks(candidate.Id);
                        }

                        if (!groupReleased)
                        {
                            lock (_stateLock)
                            {
                                ReleaseGroupAllocationLocked(group, candidate.Id);
                            }
                        }

                        if (rowClaimed)
                        {
                            SignalWorkAvailable();
                        }
                    }
                }

                await NotifyTaskChangedAsync(candidate).ConfigureAwait(false);
                if (candidate.JobId is int claimedJobId)
                {
                    // The lease is already committed above: keep the full-job snapshot refresh
                    // best-effort with CancellationToken.None so a canceled token or transient DB
                    // error can never throw out of TryClaimForWorkerAsync and strand the lease.
                    try
                    {
                        TaskJob? fullJob = await dbContext
                            .TaskJobs.AsNoTracking()
                            .Include(j => j.Tasks)
                                .ThenInclude(t => t.Dependencies)
                            .Include(j => j.Tasks)
                                .ThenInclude(t => t.Locks)
                            .FirstOrDefaultAsync(j => j.Id == claimedJobId, CancellationToken.None)
                            .ConfigureAwait(false);
                        if (fullJob is not null)
                        {
                            await NotifyJobChangedAsync(fullJob).ConfigureAwait(false);
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(
                            ex,
                            "Could not refresh full job snapshot for job {JobId} after committing lease on task {TaskId}.",
                            claimedJobId,
                            candidate.Id
                        );
                    }
                }

                return lease;
            }

            return null;
        }
        finally
        {
            _claimGate.Release();
        }
    }

    public async Task<ClaimedTaskLease?> WaitAndClaimForWorkerAsync(
        string workerId,
        CancellationToken cancellationToken,
        bool allowPrefetch = true
    )
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            long version = CurrentSignalVersion;
            ClaimedTaskLease? lease = await TryClaimForWorkerAsync(
                    workerId,
                    cancellationToken,
                    allowPrefetch
                )
                .ConfigureAwait(false);
            if (lease is not null)
            {
                return lease;
            }

            await WaitForWorkSignalAsync(version, TimeSpan.FromSeconds(5), cancellationToken)
                .ConfigureAwait(false);
        }

        return null;
    }

    public bool Heartbeat(
        int taskId,
        string? workerId = null,
        int? total = null,
        int? current = null,
        string? phase = null
    )
    {
        ClaimedTaskLease? lease;
        lock (_stateLock)
        {
            if (!_activeLeases.TryGetValue(taskId, out lease))
            {
                return false;
            }

            if (
                workerId is not null
                && !string.Equals(lease.Worker.WorkerId, workerId, StringComparison.Ordinal)
            )
            {
                return false;
            }

            if (lease.CancelRequested)
            {
                return false;
            }

            DateTime now = DateTime.UtcNow;
            lease.LastHeartbeatUtc = now;
            lease.Task.LastKeepAlive = now;
            lease.Task.LastHeartbeatUtc = now;
            lease.Task.LeaseExpiresAtUtc = now + lease.Worker.LeaseDuration;

            if (total.HasValue)
            {
                lease.Task.Data.Progress.Total = total.Value;
            }

            if (current.HasValue)
            {
                lease.Task.Data.Progress.Current = current.Value;
            }

            if (phase is not null)
            {
                lease.Task.Data.Progress.Phase = phase;
            }
        }

        _ = NotifyTaskChangedAsync(lease.Task);
        return true;
    }

    public async Task CompleteAsync(
        int taskId,
        TaskOutcome outcome,
        CancellationToken cancellationToken = default
    )
    {
        ClaimedTaskLease? lease = GetActiveLease(taskId);
        if (lease is null)
        {
            return;
        }

        try
        {
            if (outcome is TaskOutcome.DeferredOutcome deferred)
            {
                await DeferInternalAsync(lease, deferred.Delay, deferred.Reason, cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            using IServiceScope scope = _scopeFactory.CreateScope();
            var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            DateTime now = DateTime.UtcNow;

            PersistedTaskStatus terminalStatus =
                outcome is TaskOutcome.SkippedOutcome
                    ? PersistedTaskStatus.Skipped
                    : PersistedTaskStatus.Completed;
            string? summary = outcome is TaskOutcome.SkippedOutcome skipped ? skipped.Reason : null;

            int affected = await TryTransitionTerminalAsync(
                    dbContext,
                    taskId,
                    terminalStatus,
                    summary,
                    now,
                    cancellationToken
                )
                .ConfigureAwait(false);

            if (affected > 0)
            {
                lease.Task.Status = terminalStatus;
                lease.Task.ProcessedAt = now;
                lease.Task.ErrorSummary = summary;
                lease.Task.WaitingReason = null;

                if (
                    outcome is TaskOutcome.ExpandOutcome expand
                    && expand.NextSteps.Count > 0
                    && lease.Task.JobId is int jobId
                )
                {
                    await AppendStepsToJobAsync(
                            dbContext,
                            jobId,
                            taskId,
                            expand.NextSteps,
                            cancellationToken
                        )
                        .ConfigureAwait(false);
                }

                if (lease.Task.Data is DeleteMangaTask)
                {
                    _deletionMarkers?.UnmarkMangaForDeletion(taskId);
                }

                if (lease.Task.JobId is int checkJobId)
                {
                    if (
                        lease.Task.Status
                        is PersistedTaskStatus.Skipped
                            or PersistedTaskStatus.Canceled
                    )
                    {
                        await PropagateUpstreamTerminalOutcomeAsync(
                                dbContext,
                                checkJobId,
                                taskId,
                                lease.Task.Status,
                                cancellationToken
                            )
                            .ConfigureAwait(false);
                    }

                    await UpdateJobAggregateStatusAsync(dbContext, checkJobId, cancellationToken)
                        .ConfigureAwait(false);
                }

                await NotifyTaskChangedAsync(lease.Task).ConfigureAwait(false);
            }
        }
        finally
        {
            ReleaseLease(taskId);
        }
    }

    public async Task FailAsync(
        int taskId,
        string? errorSummary,
        bool isInfrastructureRecovery = false,
        CancellationToken cancellationToken = default
    )
    {
        ClaimedTaskLease? lease = GetActiveLease(taskId);
        try
        {
            using IServiceScope scope = _scopeFactory.CreateScope();
            var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            string? sanitized = SanitizeSummary(errorSummary);

            if (isInfrastructureRecovery)
            {
                int requeued = await TryRequeueRowAsync(
                        dbContext,
                        taskId,
                        preferredEngineIdentity: lease?.Worker.EngineIdentity,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
                if (requeued > 0 && lease is not null)
                {
                    lease.Task.Status = PersistedTaskStatus.Pending;
                    lease.Task.AssignedWorkerId = null;
                    lease.Task.IsRemote = false;
                    lease.Task.PreferredEngineIdentity = lease.Worker.EngineIdentity;
                    lease.Task.LastHeartbeatUtc = DateTime.UtcNow;
                    lease.Task.WaitingReason = sanitized ?? "Recovering from worker disconnect";
                    await NotifyTaskChangedAsync(lease.Task).ConfigureAwait(false);
                }

                return;
            }

            PersistedTask? row = await dbContext
                .PersistedTasks.FirstOrDefaultAsync(t => t.Id == taskId, cancellationToken)
                .ConfigureAwait(false);
            if (
                row is null
                || row.Status is not (PersistedTaskStatus.Pending or PersistedTaskStatus.Processing)
            )
            {
                return;
            }

            int nextRetry = row.RetryCount + 1;
            int maxRetries = Math.Max(row.Data?.RetryFor ?? 0, 0);
            bool willRetry = nextRetry <= maxRetries && row.RetryCount < maxRetries;
            DateTime now = DateTime.UtcNow;

            if (willRetry)
            {
                TimeSpan backoff = TimeSpan.FromSeconds(Math.Min(30, 1 << Math.Min(nextRetry, 5)));
                row.Status = PersistedTaskStatus.Pending;
                row.RetryCount = nextRetry;
                row.ErrorSummary = sanitized;
                row.AssignedWorkerId = null;
                row.NotBeforeUtc = now + backoff;
                row.LeaseExpiresAtUtc = null;
                await dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

                if (lease is not null)
                {
                    lease.Task.Status = PersistedTaskStatus.Pending;
                    lease.Task.RetryCount = nextRetry;
                    lease.Task.ErrorSummary = sanitized;
                    lease.Task.AssignedWorkerId = null;
                    lease.Task.IsRemote = false;
                    lease.Task.NotBeforeUtc = row.NotBeforeUtc;
                    lease.Task.WaitingReason = $"Retrying ({nextRetry}/{maxRetries})";
                    await NotifyTaskChangedAsync(lease.Task).ConfigureAwait(false);
                }
            }
            else
            {
                row.Status = PersistedTaskStatus.Failed;
                row.RetryCount = nextRetry;
                row.ProcessedAt = now;
                row.ErrorSummary = sanitized;
                row.AssignedWorkerId = null;
                row.LeaseExpiresAtUtc = null;
                await dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

                if (lease is not null)
                {
                    lease.Task.Status = PersistedTaskStatus.Failed;
                    lease.Task.RetryCount = nextRetry;
                    lease.Task.ProcessedAt = now;
                    lease.Task.ErrorSummary = sanitized;
                    lease.Task.AssignedWorkerId = null;
                    lease.Task.IsRemote = false;
                    lease.Task.WaitingReason = null;
                    await NotifyTaskChangedAsync(lease.Task).ConfigureAwait(false);
                }

                if (row.JobId is int jobId)
                {
                    await PropagateUpstreamTerminalOutcomeAsync(
                            dbContext,
                            jobId,
                            row.Id,
                            PersistedTaskStatus.Failed,
                            cancellationToken
                        )
                        .ConfigureAwait(false);
                    await UpdateJobAggregateStatusAsync(dbContext, jobId, cancellationToken)
                        .ConfigureAwait(false);
                }
            }
        }
        finally
        {
            if (lease is not null)
            {
                ReleaseLease(taskId);
            }
        }
    }

    public async Task<bool> ReleaseTaskForPauseAsync(
        int taskId,
        string reason,
        CancellationToken cancellationToken = default,
        string? expectedWorkerId = null,
        int? expectedAttempt = null
    )
    {
        ClaimedTaskLease? lease = GetActiveLease(taskId);
        if (
            lease is not null
            && (
                (
                    !string.IsNullOrWhiteSpace(expectedWorkerId)
                    && !string.Equals(
                        lease.Worker.WorkerId,
                        expectedWorkerId,
                        StringComparison.Ordinal
                    )
                ) || (expectedAttempt.HasValue && lease.Task.Attempt != expectedAttempt.Value)
            )
        )
        {
            _logger.LogWarning(
                "Ignoring ReleaseTask for task {TaskId} from stale worker {CallerWorkerId} (attempt {ExpectedAttempt}); active lease belongs to {OwnerWorkerId} (attempt {OwnerAttempt}).",
                taskId,
                expectedWorkerId,
                expectedAttempt,
                lease.Worker.WorkerId,
                lease.Task.Attempt
            );
            return false;
        }

        int affected;
        bool releaseLease = false;
        PersistedTask? row = null;
        try
        {
            using IServiceScope scope = _scopeFactory.CreateScope();
            var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            if (dbContext.Database.IsRelational())
            {
                IQueryable<PersistedTask> query = dbContext.PersistedTasks.Where(t =>
                    t.Id == taskId && t.Status == PersistedTaskStatus.Processing
                );
                if (!string.IsNullOrWhiteSpace(expectedWorkerId))
                {
                    query = query.Where(t => t.AssignedWorkerId == expectedWorkerId);
                }

                if (expectedAttempt.HasValue)
                {
                    int attempt = expectedAttempt.Value;
                    query = query.Where(t => t.Attempt == attempt);
                }

                affected = await query
                    .ExecuteUpdateAsync(
                        s =>
                            s.SetProperty(t => t.Status, PersistedTaskStatus.Pending)
                                .SetProperty(t => t.AssignedWorkerId, (string?)null)
                                .SetProperty(t => t.LeaseExpiresAtUtc, (DateTime?)null)
                                .SetProperty(t => t.NotBeforeUtc, (DateTime?)null),
                        cancellationToken
                    )
                    .ConfigureAwait(false);
                if (affected > 0)
                {
                    releaseLease = true;
                    if (lease is null)
                    {
                        row = await dbContext
                            .PersistedTasks.AsNoTracking()
                            .FirstOrDefaultAsync(t => t.Id == taskId, cancellationToken)
                            .ConfigureAwait(false);
                    }
                }
            }
            else
            {
                row = await dbContext
                    .PersistedTasks.FirstOrDefaultAsync(
                        t => t.Id == taskId && t.Status == PersistedTaskStatus.Processing,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
                if (
                    row is not null
                    && (
                        (
                            !string.IsNullOrWhiteSpace(expectedWorkerId)
                            && !string.Equals(
                                row.AssignedWorkerId,
                                expectedWorkerId,
                                StringComparison.Ordinal
                            )
                        ) || (expectedAttempt.HasValue && row.Attempt != expectedAttempt.Value)
                    )
                )
                {
                    _logger.LogWarning(
                        "Ignoring ReleaseTask for task {TaskId} from stale worker {CallerWorkerId} (attempt {ExpectedAttempt}); DB row belongs to {OwnerWorkerId} (attempt {OwnerAttempt}).",
                        taskId,
                        expectedWorkerId,
                        expectedAttempt,
                        row.AssignedWorkerId,
                        row.Attempt
                    );
                    return false;
                }

                if (row is not null)
                {
                    releaseLease = true;
                    row.Status = PersistedTaskStatus.Pending;
                    row.AssignedWorkerId = null;
                    row.LeaseExpiresAtUtc = null;
                    row.NotBeforeUtc = null;
                    row.WaitingReason = reason;
                    row.IsRemote = false;
                    await dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                    affected = 1;
                }
                else
                {
                    affected = 0;
                }
            }

            if (affected > 0 && lease is not null)
            {
                lease.Task.Status = PersistedTaskStatus.Pending;
                lease.Task.AssignedWorkerId = null;
                lease.Task.LeaseExpiresAtUtc = null;
                lease.Task.NotBeforeUtc = null;
                lease.Task.WaitingReason = reason;
                lease.Task.IsRemote = false;
                await NotifyTaskChangedAsync(lease.Task).ConfigureAwait(false);
            }
            else if (affected > 0 && row is not null)
            {
                row.WaitingReason = reason;
                row.IsRemote = false;
                await NotifyTaskChangedAsync(row).ConfigureAwait(false);
            }
        }
        finally
        {
            if (releaseLease && lease is not null)
            {
                ReleaseLease(taskId, lease);
            }
        }

        if (affected > 0)
        {
            SignalWorkAvailable();
        }

        return affected > 0;
    }

    public async Task CancelFinishedAsync(
        int taskId,
        bool requeue,
        CancellationToken cancellationToken = default
    )
    {
        ClaimedTaskLease? lease = GetActiveLease(taskId);
        try
        {
            using IServiceScope scope = _scopeFactory.CreateScope();
            var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            PersistedTaskStatus target = requeue
                ? PersistedTaskStatus.Pending
                : PersistedTaskStatus.Canceled;

            int affected = requeue
                ? await TryRequeueRowAsync(
                        dbContext,
                        taskId,
                        preferredEngineIdentity: lease?.Worker.EngineIdentity,
                        cancellationToken
                    )
                    .ConfigureAwait(false)
                : await TryTransitionTerminalAsync(
                        dbContext,
                        taskId,
                        target,
                        errorSummary: null,
                        DateTime.UtcNow,
                        cancellationToken
                    )
                    .ConfigureAwait(false);

            if (affected > 0 && lease is not null)
            {
                lease.Task.Status = target;
                lease.Task.AssignedWorkerId = null;
                lease.Task.IsRemote = false;
                if (!requeue)
                {
                    lease.Task.ProcessedAt = DateTime.UtcNow;
                    if (lease.Task.Data is DeleteMangaTask)
                    {
                        _deletionMarkers?.UnmarkMangaForDeletion(taskId);
                    }
                }

                if (lease.Task.JobId is int jobId)
                {
                    await UpdateJobAggregateStatusAsync(dbContext, jobId, cancellationToken)
                        .ConfigureAwait(false);
                }

                await NotifyTaskChangedAsync(lease.Task).ConfigureAwait(false);
            }
        }
        finally
        {
            if (lease is not null)
            {
                ReleaseLease(taskId);
            }
        }
    }

    public virtual async Task<PendingCancelOutcome> TryCancelPendingAsync(
        int taskId,
        CancellationToken cancellationToken = default
    )
    {
        using IServiceScope scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        PersistedTask? row = await dbContext
            .PersistedTasks.AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == taskId, cancellationToken)
            .ConfigureAwait(false);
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

        bool hasDependents = await dbContext
            .PersistedTaskDependencies.AsNoTracking()
            .AnyAsync(d => d.DependsOnTaskId == taskId, cancellationToken)
            .ConfigureAwait(false);

        int affected;
        if (hasDependents)
        {
            DateTime now = DateTime.UtcNow;
            // Use a tracked update rather than ExecuteUpdateAsync because Status uses a string
            // value converter on both SQLite and PostgreSQL.
            PersistedTask? tracked = await dbContext
                .PersistedTasks.FirstOrDefaultAsync(
                    t => t.Id == taskId && t.Status == PersistedTaskStatus.Pending,
                    cancellationToken
                )
                .ConfigureAwait(false);
            if (tracked is null)
            {
                affected = 0;
            }
            else
            {
                tracked.Status = PersistedTaskStatus.Canceled;
                tracked.ProcessedAt = now;
                await dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                affected = 1;
                row.Status = PersistedTaskStatus.Canceled;
                row.ProcessedAt = now;
            }
        }
        else
        {
            affected = await TryDeletePendingRowAsync(dbContext, taskId, cancellationToken)
                .ConfigureAwait(false);
        }

        if (affected == 0)
        {
            return PendingCancelOutcome.NotPending;
        }

        if (row.Data is DeleteMangaTask)
        {
            _deletionMarkers?.UnmarkMangaForDeletion(taskId);
        }

        if (row.JobId is int jobId)
        {
            if (hasDependents)
            {
                await PropagateUpstreamTerminalOutcomeAsync(
                        dbContext,
                        jobId,
                        taskId,
                        PersistedTaskStatus.Canceled,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }

            await UpdateJobAggregateStatusAsync(dbContext, jobId, cancellationToken)
                .ConfigureAwait(false);
        }

        if (hasDependents)
        {
            await NotifyTaskChangedAsync(row).ConfigureAwait(false);
        }
        else
        {
            await NotifyTaskRemovedAsync(row).ConfigureAwait(false);
        }

        SignalWorkAvailable();
        return PendingCancelOutcome.Removed;
    }

    public virtual async Task<RunningCancelOutcome> TryCancelRunningAsync(
        int taskId,
        CancellationToken cancellationToken = default
    )
    {
        ClaimedTaskLease? lease = GetActiveLease(taskId);
        if (lease is null)
        {
            using IServiceScope scope = _scopeFactory.CreateScope();
            var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            PersistedTask? row = await dbContext
                .PersistedTasks.AsNoTracking()
                .FirstOrDefaultAsync(t => t.Id == taskId, cancellationToken)
                .ConfigureAwait(false);
            if (row is null)
            {
                return RunningCancelOutcome.NotFound;
            }

            if (row.Status != PersistedTaskStatus.Processing)
            {
                return RunningCancelOutcome.NotProcessing;
            }

            return RunningCancelOutcome.NotCancellable;
        }

        if (!lease.Task.IsCancellable || !TaskLockingPolicy.CanCancelRunning(lease.Task))
        {
            return RunningCancelOutcome.NotCancellable;
        }

        if (!lease.Task.Data.Progress.TryRequestCancellation())
        {
            return RunningCancelOutcome.NotCancellable;
        }

        lease.RequestCancel(TaskCancellationReason.UserCancel);
        await NotifyTaskChangedAsync(lease.Task).ConfigureAwait(false);
        return RunningCancelOutcome.Requested;
    }

    public async Task CancelJobAsync(int jobId, CancellationToken cancellationToken = default)
    {
        using IServiceScope scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        List<PersistedTask> tasks = await dbContext
            .PersistedTasks.AsNoTracking()
            .Where(t => t.JobId == jobId)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        if (tasks.Count == 0)
        {
            // Clean up empty/ghost jobs that have no remaining tasks; if already deleted in DB,
            // still notify listeners so any stale in-memory card in TaskRegistry is evicted.
            bool exists = await dbContext
                .TaskJobs.AsNoTracking()
                .AnyAsync(j => j.Id == jobId, cancellationToken)
                .ConfigureAwait(false);
            if (exists)
            {
                await UpdateJobAggregateStatusAsync(dbContext, jobId, cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                await NotifyJobChangedAsync(
                        new TaskJob { Id = jobId, Status = TaskJobStatus.Canceled }
                    )
                    .ConfigureAwait(false);
            }

            return;
        }

        foreach (PersistedTask task in tasks)
        {
            if (task.Status == PersistedTaskStatus.Pending)
            {
                await TryCancelPendingAsync(task.Id, cancellationToken).ConfigureAwait(false);
            }
            else if (task.Status == PersistedTaskStatus.Processing)
            {
                await TryCancelRunningAsync(task.Id, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    public async Task<IDisposable?> TryAcquireDynamicLeaseAsync(
        IReadOnlyCollection<TaskLockRequest> scopes,
        int? ownerTaskId = null,
        CancellationToken cancellationToken = default
    )
    {
        if (scopes.Count == 0)
        {
            return NoOpLease.Instance;
        }

        using IServiceScope scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        IReadOnlyList<ResolvedLockTarget> resolved = await TaskLockResolver
            .ResolveAsync(dbContext, scopes, cancellationToken)
            .ConfigureAwait(false);
        return _lockTable.TryAcquireDynamicLease(resolved, ownerTaskId);
    }

    public async Task<IDisposable> AcquireDynamicLeaseAsync(
        IReadOnlyCollection<TaskLockRequest> scopes,
        int? ownerTaskId = null,
        CancellationToken cancellationToken = default
    )
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            long version = CurrentSignalVersion;
            IDisposable? lease = await TryAcquireDynamicLeaseAsync(
                    scopes,
                    ownerTaskId,
                    cancellationToken
                )
                .ConfigureAwait(false);
            if (lease is not null)
            {
                return lease;
            }

            await WaitForWorkSignalAsync(version, TimeSpan.FromSeconds(1), cancellationToken)
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    ///     Cancels cancellable active tasks overlapping <paramref name="scopes" /> and waits until
    ///     their leases actually release (replacing <c>Task.Delay(50–100ms)</c> polling).
    /// </summary>
    public virtual async Task<IDisposable?> AcquireExclusiveOrPreemptAsync(
        IReadOnlyCollection<TaskLockRequest> scopes,
        string reason,
        TimeSpan? waitTimeout = null,
        CancellationToken cancellationToken = default
    )
    {
        if (scopes.Count == 0)
        {
            return NoOpLease.Instance;
        }

        using IServiceScope scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        IReadOnlyList<ResolvedLockTarget> resolved = await TaskLockResolver
            .ResolveAsync(dbContext, scopes, cancellationToken)
            .ConfigureAwait(false);

        IReadOnlyList<int> conflicts = _lockTable.FindConflictingTaskIds(resolved);
        var waitTasks = new List<Task>(conflicts.Count);
        foreach (int conflictId in conflicts)
        {
            ClaimedTaskLease? lease = GetActiveLease(conflictId);
            if (lease is null)
            {
                continue;
            }

            if (lease.Task.IsCancellable && lease.Task.Data.Progress.TryRequestCancellation())
            {
                _logger.LogInformation(
                    "Preempting task {TaskId} ({TaskType}): {Reason}",
                    conflictId,
                    lease.Task.TaskType,
                    reason
                );
                lease.RequestCancel(TaskCancellationReason.Preempted);
            }

            waitTasks.Add(lease.Released.Task);
        }

        if (waitTasks.Count > 0)
        {
            TimeSpan timeout = waitTimeout ?? TimeSpan.FromSeconds(15);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken
            );
            timeoutCts.CancelAfter(timeout);
            try
            {
                await Task.WhenAll(waitTasks).WaitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning(
                    "Timed out waiting for preempted tasks to release locks for: {Reason}",
                    reason
                );
            }
        }

        return _lockTable.TryAcquireDynamicLease(resolved);
    }

    public async Task ReapExpiredLeasesAsync(CancellationToken cancellationToken = default)
    {
        DateTime now = DateTime.UtcNow;
        List<ClaimedTaskLease> expired;
        lock (_stateLock)
        {
            expired = _activeLeases
                .Values.Where(l =>
                    l.Worker.Kind == WorkerKind.Remote
                    && l.LastHeartbeatUtc + l.Worker.LeaseDuration < now
                )
                .ToList();
        }

        foreach (ClaimedTaskLease lease in expired)
        {
            _logger.LogInformation(
                "Reaping expired remote lease for task {TaskId} on worker {WorkerId}.",
                lease.Task.Id,
                lease.Worker.WorkerId
            );
            await FailAsync(
                    lease.Task.Id,
                    "Worker heartbeat expired; requeued",
                    isInfrastructureRecovery: true,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        // Remove remote workers that have gone idle without holding any active lease.
        UnregisterStaleWorkers(TimeSpan.FromMinutes(5));
    }

    /// <summary>
    ///     Single-flight startup gate ensuring <see cref="ReconcileStartupAsync" /> runs exactly
    ///     once across <c>TaskQueue</c>, <c>LocalWorkerHost</c>, and <c>TaskRegistry</c> before
    ///     any consumer reads the scheduler's in-memory snapshot.
    /// </summary>
    public async Task EnsureStartupReconciledAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _startupReconciled))
        {
            return;
        }

        await _reconcileGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_startupReconciled)
            {
                return;
            }

            await ReconcileStartupCoreAsync(cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref _startupReconciled, true);
        }
        finally
        {
            _reconcileGate.Release();
        }
    }

    public async Task ReconcileStartupAsync(CancellationToken cancellationToken = default)
    {
        await _reconcileGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await ReconcileStartupCoreAsync(cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref _startupReconciled, true);
        }
        finally
        {
            _reconcileGate.Release();
        }
    }

    private async Task ReconcileStartupCoreAsync(CancellationToken cancellationToken)
    {
        // Strict lock ordering: _reconcileGate -> _enqueueGate -> _claimGate -> _snapshotLock.
        // Holding enqueue/claim prevents any concurrent enqueue or claim from committing between
        // the reconciliation queries and the initial in-memory snapshot seed.
        await _enqueueGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _claimGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                using IServiceScope scope = _scopeFactory.CreateScope();
                var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

                // Return stranded Processing rows back to Pending (no RetryCount penalty).
                List<PersistedTask> stranded = await dbContext
                    .PersistedTasks.Where(t => t.Status == PersistedTaskStatus.Processing)
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);
                foreach (PersistedTask task in stranded)
                {
                    task.Status = PersistedTaskStatus.Pending;
                    task.AssignedWorkerId = null;
                    task.LeaseExpiresAtUtc = null;
                }

                if (stranded.Count > 0)
                {
                    await dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                }

                // Cancel any Pending DAG tasks whose upstream dependency is already in an
                // unsatisfiable terminal state before re-pinning staging keys.
                List<PersistedTask> pendingWithJob = await dbContext
                    .PersistedTasks.AsNoTracking()
                    .Include(t => t.Dependencies)
                        .ThenInclude(d => d.DependsOnTask)
                    .Where(t => t.Status == PersistedTaskStatus.Pending && t.JobId != null)
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);

                var affectedJobIds = new HashSet<int>();
                foreach (PersistedTask pending in pendingWithJob)
                {
                    if (pending.JobId is not int jobId)
                    {
                        continue;
                    }

                    foreach (PersistedTaskDependency dep in pending.Dependencies)
                    {
                        PersistedTaskStatus upstreamStatus = dep.DependsOnTask.Status;
                        if (
                            upstreamStatus
                                is PersistedTaskStatus.Failed
                                    or PersistedTaskStatus.Canceled
                                    or PersistedTaskStatus.Skipped
                            && !IsDependencySatisfiable(dep.Condition, upstreamStatus)
                        )
                        {
                            await PropagateUpstreamTerminalOutcomeAsync(
                                    dbContext,
                                    jobId,
                                    dep.DependsOnTaskId,
                                    upstreamStatus,
                                    cancellationToken
                                )
                                .ConfigureAwait(false);
                            affectedJobIds.Add(jobId);
                        }
                    }
                }

                foreach (int jobId in affectedJobIds)
                {
                    await UpdateJobAggregateStatusAsync(dbContext, jobId, cancellationToken)
                        .ConfigureAwait(false);
                }

                // Prune any orphaned empty TaskJobs left by crashes or prior bugs before re-pinning.
                List<TaskJob> emptyJobs = await dbContext
                    .TaskJobs.Where(j => !j.Tasks.Any())
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);
                if (emptyJobs.Count > 0)
                {
                    foreach (TaskJob emptyJob in emptyJobs)
                    {
                        if (!string.IsNullOrWhiteSpace(emptyJob.StagingKey))
                        {
                            SpoolAdmission.Unpin(emptyJob.StagingKey);
                        }
                    }

                    dbContext.TaskJobs.RemoveRange(emptyJobs);
                    await dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                    foreach (TaskJob emptyJob in emptyJobs)
                    {
                        // TaskRegistry may have loaded these before startup reconciliation ran; notify as
                        // Canceled so any in-memory cards are evicted immediately.
                        emptyJob.Status = TaskJobStatus.Canceled;
                        await NotifyJobChangedAsync(emptyJob).ConfigureAwait(false);
                    }

                    _logger.LogInformation(
                        "Pruned {Count} orphaned empty TaskJob row(s) during startup recovery.",
                        emptyJobs.Count
                    );
                }

                // Load the post-reconciliation active state into the scheduler's authoritative in-memory
                // store so TaskRegistry and UI consumers observe the exact reconciled view (including
                // Failed jobs/tasks so they stay visible across restarts until retried or cleared).
                List<TaskJob> activeJobs = await dbContext
                    .TaskJobs.AsNoTracking()
                    .Include(j => j.Tasks)
                        .ThenInclude(t => t.Dependencies)
                    .Include(j => j.Tasks)
                        .ThenInclude(t => t.Locks)
                    .Where(j =>
                        j.Status == TaskJobStatus.Pending
                        || j.Status == TaskJobStatus.Processing
                        || j.Status == TaskJobStatus.Failed
                    )
                    .OrderByDescending(j => j.CreatedAt)
                    .ThenByDescending(j => j.Id)
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);

                List<PersistedTask> activeTasks = await dbContext
                    .PersistedTasks.AsNoTracking()
                    .Where(t =>
                        t.Status == PersistedTaskStatus.Pending
                        || t.Status == PersistedTaskStatus.Processing
                        || t.Status == PersistedTaskStatus.Failed
                    )
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);

                lock (_snapshotLock)
                {
                    // Seed _trackedTasks first so job snapshots can graft live Data from it.
                    // Startup recovery normally converts Processing rows to Pending above, but
                    // keeping the construction identical to NotifyJobChangedAsync avoids a
                    // second divergent snapshot path.
                    _trackedTasks.Clear();
                    foreach (PersistedTask task in activeTasks)
                    {
                        _trackedTasks[task.Id] = CloneTaskShallow(task);
                    }

                    _trackedJobs.Clear();
                    foreach (TaskJob job in activeJobs)
                    {
                        _trackedJobs[job.Id] = CloneJobSnapshot(job, _trackedTasks);
                    }

                    _activeJobsSnapshot = _trackedJobs
                        .Values.OrderByDescending(j => j.CreatedAt)
                        .ThenByDescending(j => j.Id)
                        .ToArray();
                    _activeTasksSnapshot = _trackedTasks.Values.ToArray();
                }

                // Re-pin all staging keys owned by non-terminal jobs so the spool sweep protects them.
                List<string> activeKeys = await dbContext
                    .TaskJobs.AsNoTracking()
                    .Where(j =>
                        j.StagingKey != null
                        && (
                            j.Status == TaskJobStatus.Pending
                            || j.Status == TaskJobStatus.Processing
                        )
                    )
                    .Select(j => j.StagingKey!)
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);
                SpoolAdmission.ReplacePinnedKeys(activeKeys);

                SignalWorkAvailable();
            }
            finally
            {
                _claimGate.Release();
            }
        }
        finally
        {
            _enqueueGate.Release();
        }
    }

    public async Task RetryAsync(PersistedTask task, CancellationToken cancellationToken = default)
    {
        using IServiceScope scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        PersistedTask? row = await dbContext
            .PersistedTasks.FirstOrDefaultAsync(t => t.Id == task.Id, cancellationToken)
            .ConfigureAwait(false);
        if (
            row is null
            || row.Status is not (PersistedTaskStatus.Failed or PersistedTaskStatus.Canceled)
        )
        {
            return;
        }

        if (_taskLockService is not null)
        {
            // Allow retrying a DeleteMangaTask even when its own marker is active; block other
            // resurrections refused by the task lock service.
            bool isOwnDelete = row.Data is DeleteMangaTask;
            if (!isOwnDelete)
            {
                try
                {
                    await _taskLockService
                        .EnsureCanEnqueueAsync(row.Data, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (InvalidOperationException ex)
                {
                    _logger.LogInformation(
                        ex,
                        "Refusing retry for task {TaskId} ({TaskType}) due to task lock policy.",
                        row.Id,
                        row.Data.GetType().Name
                    );
                    return;
                }
            }
        }

        row.Status = PersistedTaskStatus.Pending;
        row.NotBeforeUtc = null;
        row.ErrorSummary = null;
        row.AssignedWorkerId = null;
        await dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        // Mirror the persisted transition onto the caller's detached object (expected by existing
        // queue callers/tests). Shared UI snapshot callers pass a shallow clone so sibling circuits
        // never observe in-place field mutations mid-render.
        task.Status = PersistedTaskStatus.Pending;
        task.NotBeforeUtc = null;
        task.ErrorSummary = null;
        task.AssignedWorkerId = null;

        if (row.JobId is int jobId)
        {
            TaskJob? job = await dbContext
                .TaskJobs.Include(j => j.Tasks)
                    .ThenInclude(t => t.Dependencies)
                .Include(j => j.Tasks)
                    .ThenInclude(t => t.Locks)
                .FirstOrDefaultAsync(j => j.Id == jobId, cancellationToken)
                .ConfigureAwait(false);
            if (job is not null)
            {
                job.Status = TaskJobStatus.Pending;
                job.FinishedAt = null;
                job.ErrorSummary = null;
                await dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(job.StagingKey))
                {
                    SpoolAdmission.Pin(job.StagingKey);
                }

                await NotifyJobChangedAsync(job).ConfigureAwait(false);
            }
        }

        if (row.Data is DeleteMangaTask deleteTask)
        {
            _deletionMarkers?.MarkMangaForDeletion(
                row.Id,
                deleteTask.MangaId,
                deleteTask.RecoverySnapshot?.LibraryId,
                deleteTask.RecoverySnapshot?.Chapters.Select(c => c.ChapterId).ToArray()
            );
        }

        await NotifyTaskChangedAsync(row).ConfigureAwait(false);
        SignalWorkAvailable();
    }

    /// <summary>
    ///     Refreshes the ordering fields of tracked job snapshot steps after pending rows were
    ///     re-prioritized or reordered. Merges into the current in-memory snapshot under
    ///     <see cref="_snapshotLock" /> instead of re-reading the DB so a concurrent claim or
    ///     completion notification can never be overwritten by a stale query result.
    /// </summary>
    private async Task NotifyJobStepOrderingChangedAsync(
        IReadOnlyCollection<PersistedTask> updatedTasks
    )
    {
        if (updatedTasks.Count == 0)
        {
            return;
        }

        Dictionary<int, PersistedTask> updatedById = updatedTasks
            .GroupBy(t => t.Id)
            .ToDictionary(g => g.Key, g => g.First());

        List<TaskJob> changedSnapshots = [];
        lock (_snapshotLock)
        {
            foreach (
                int jobId in updatedTasks
                    .Select(t => t.JobId)
                    .Where(jobId => jobId.HasValue)
                    .Select(jobId => jobId!.Value)
                    .Distinct()
            )
            {
                if (!_trackedJobs.TryGetValue(jobId, out TaskJob? tracked))
                {
                    continue;
                }

                // CloneJobSnapshot re-grafts live Data from the latest _trackedTasks; the callers
                // run NotifyTaskChangedAsync first so the tracked rows carry the new scalars.
                TaskJob updated = CloneJobSnapshot(tracked, _trackedTasks);
                if (updated.Tasks is null)
                {
                    continue;
                }

                foreach (PersistedTask step in updated.Tasks)
                {
                    if (updatedById.TryGetValue(step.Id, out PersistedTask? row))
                    {
                        // Copy only the ordering fields: the updated row may predate a newer
                        // Processing/Completed transition, so Status/Data/WaitingReason/
                        // AssignedWorkerId must stay whatever the live snapshot carries.
                        step.Priority = row.Priority;
                        step.Order = row.Order;
                        step.NotBeforeUtc = row.NotBeforeUtc;
                    }
                }

                _trackedJobs[jobId] = updated;
                changedSnapshots.Add(updated);
            }

            if (changedSnapshots.Count > 0)
            {
                _activeJobsSnapshot = _trackedJobs
                    .Values.OrderByDescending(j => j.CreatedAt)
                    .ThenByDescending(j => j.Id)
                    .ToArray();
            }
        }

        Func<TaskJob, Task>? handler = JobChanged;
        if (handler is not null)
        {
            foreach (TaskJob snapshot in changedSnapshots)
            {
                await handler(snapshot).ConfigureAwait(false);
            }
        }
    }

    public async Task MoveToFrontAsync(
        PersistedTask task,
        CancellationToken cancellationToken = default
    )
    {
        using IServiceScope scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        int minOrder = (
            await dbContext
                .PersistedTasks.MinAsync(t => (int?)t.Order, cancellationToken)
                .ConfigureAwait(false)
        ) ?? 0;

        PersistedTask? row = await dbContext
            .PersistedTasks.FirstOrDefaultAsync(t => t.Id == task.Id, cancellationToken)
            .ConfigureAwait(false);
        if (row is null)
        {
            return;
        }

        row.Priority = Math.Max(row.Priority, PriorityRunNow);
        row.Order = minOrder - 1;
        row.NotBeforeUtc = null;
        await dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        await NotifyTaskChangedAsync(row).ConfigureAwait(false);
        await NotifyJobStepOrderingChangedAsync([row]).ConfigureAwait(false);

        SignalWorkAvailable();
    }

    /// <summary>
    ///     Promotes multiple pending tasks to the front of the queue in a single transaction.
    ///     When <paramref name="sortChaptersNaturally" /> is <c>true</c>, chapter jobs for each
    ///     manga are ordered naturally by <see cref="Chapter.FileName" /> while preserving
    ///     first-seen manga order and keeping steps within each job in <c>(Order, Id)</c> order.
    ///     Non-chapter tasks keep their original <c>(Order, Id)</c> positions.
    /// </summary>
    public async Task<int> PromoteTasksAsync(
        IReadOnlyCollection<int> taskIds,
        CancellationToken cancellationToken = default,
        bool sortChaptersNaturally = true
    )
    {
        List<int> distinctIds = taskIds.Distinct().ToList();
        if (distinctIds.Count == 0)
        {
            return 0;
        }

        using IServiceScope scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        int minOrder = (
            await dbContext
                .PersistedTasks.MinAsync(t => (int?)t.Order, cancellationToken)
                .ConfigureAwait(false)
        ) ?? 0;

        List<PersistedTask> rows = await dbContext
            .PersistedTasks.Where(t =>
                distinctIds.Contains(t.Id) && t.Status == PersistedTaskStatus.Pending
            )
            .OrderBy(t => t.Order)
            .ThenBy(t => t.Id)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        if (rows.Count == 0)
        {
            return 0;
        }

        List<PersistedTask> orderedRows =
            sortChaptersNaturally && rows.Count > 1
                ? await OrderPromotedTasksNaturallyAsync(dbContext, rows, cancellationToken)
                    .ConfigureAwait(false)
                : rows;

        int nextOrder = minOrder - orderedRows.Count;
        foreach (PersistedTask row in orderedRows)
        {
            row.Priority = Math.Max(row.Priority, PriorityRunNow);
            row.Order = nextOrder++;
            row.NotBeforeUtc = null;
        }

        await dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        foreach (PersistedTask row in orderedRows)
        {
            await NotifyTaskChangedAsync(row).ConfigureAwait(false);
        }

        await NotifyJobStepOrderingChangedAsync(orderedRows).ConfigureAwait(false);

        SignalWorkAvailable();
        return orderedRows.Count;
    }

    private static readonly string[] ReorderableUpscaleTaskTypes =
    [
        nameof(UpscaleTask),
        nameof(RepairUpscaleTask),
        nameof(UpscalePagesTask),
        nameof(FinalizeUpscaleTask),
        nameof(PrepareRepairTask),
        nameof(CommitRepairTask),
    ];

    /// <summary>
    ///     Reorders pending upscale and repair chapter jobs belonging to <paramref name="mangaId" />
    ///     into natural <see cref="Chapter.FileName" /> order within each
    ///     <c>(Priority, IsManual)</c> band, reusing only the existing
    ///     <see cref="PersistedTask.Order" /> slots owned by that manga so other mangas and
    ///     explicit promotions remain undisturbed. Steps within each job keep their original
    ///     <c>(Order, Id)</c> order so prerequisites never move behind dependents.
    /// </summary>
    /// <returns>The number of task rows whose <see cref="PersistedTask.Order" /> changed.</returns>
    public async Task<int> ReorderPendingUpscaleJobsForMangaAsync(
        int mangaId,
        CancellationToken cancellationToken = default
    )
    {
        if (mangaId <= 0)
        {
            return 0;
        }

        List<PersistedTask> changedRows = [];

        await _enqueueGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using IServiceScope scope = _scopeFactory.CreateScope();
            var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

            // Lightweight AsNoTracking pre-filter: bail early if the manga has fewer than 2
            // chapters, and avoid materializing/tracking unrelated mangas' rows under _enqueueGate.
            Dictionary<int, (int MangaId, string FileName)> chapterInfo = await dbContext
                .Chapters.AsNoTracking()
                .Where(c => c.MangaId == mangaId)
                .Select(c => new
                {
                    c.Id,
                    c.MangaId,
                    c.FileName,
                })
                .ToDictionaryAsync(c => c.Id, c => (c.MangaId, c.FileName), cancellationToken)
                .ConfigureAwait(false);

            if (chapterInfo.Count == 0)
            {
                return 0;
            }

            var lightweightPending = await dbContext
                .PersistedTasks.AsNoTracking()
                .Where(t =>
                    t.Status == PersistedTaskStatus.Pending
                    && ReorderableUpscaleTaskTypes.Contains(t.TaskType)
                    && (t.Job == null || t.Job.Status == TaskJobStatus.Pending)
                )
                .Select(t => new
                {
                    t.Id,
                    t.JobId,
                    t.Priority,
                    t.Data,
                })
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            if (lightweightPending.Count < 2)
            {
                return 0;
            }

            // Skip partially-promoted jobs (e.g. MoveToFrontAsync promoted only the first step)
            // so a job's dependent steps are never split across priority bands or delayed behind
            // unrelated chapters.
            HashSet<int> mixedPriorityJobIds = lightweightPending
                .Where(t => t.JobId.HasValue)
                .GroupBy(t => t.JobId!.Value)
                .Where(g => g.Select(t => t.Priority).Distinct().Count() > 1)
                .Select(g => g.Key)
                .ToHashSet();

            List<int> targetTaskIds = lightweightPending
                .Where(t =>
                    (!t.JobId.HasValue || !mixedPriorityJobIds.Contains(t.JobId.Value))
                    && t.Data is IChapterTask { ChapterId: > 0 } chapterTask
                    && chapterInfo.ContainsKey(chapterTask.ChapterId)
                )
                .Select(t => t.Id)
                .ToList();

            if (targetTaskIds.Count < 2)
            {
                return 0;
            }

            List<PersistedTask> mangaTasks = await dbContext
                .PersistedTasks.Include(t => t.Job)
                .Where(t => targetTaskIds.Contains(t.Id))
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            if (mangaTasks.Count < 2)
            {
                return 0;
            }

            var naturalComparer = new NaturalSortComparer<ChapterJobEntry>(x => x.FileName);

            foreach (
                var band in mangaTasks.GroupBy(t =>
                    (t.Priority, IsManual: TaskJob.IsManualOrigin(t.Job?.Origin))
                )
            )
            {
                List<PersistedTask> bandTasks = band.ToList();
                if (bandTasks.Count < 2)
                {
                    continue;
                }

                List<ChapterJobEntry> jobs = bandTasks
                    .GroupBy(t => t.JobId ?? -t.Id)
                    .Select(g =>
                    {
                        List<PersistedTask> steps = g.OrderBy(t => t.Order)
                            .ThenBy(t => t.Id)
                            .ToList();
                        int chapterId = ((IChapterTask)steps[0].Data).ChapterId;
                        string fileName = chapterInfo[chapterId].FileName;
                        return new ChapterJobEntry(
                            steps,
                            mangaId,
                            chapterId,
                            fileName,
                            steps[0].Order,
                            steps[0].Id
                        );
                    })
                    .ToList();

                if (jobs.Count < 2)
                {
                    continue;
                }

                List<int> slots = bandTasks.Select(t => t.Order).OrderBy(o => o).ToList();

                jobs.Sort((a, b) => CompareChapterJobs(a, b, naturalComparer));

                int slotIndex = 0;
                foreach (ChapterJobEntry job in jobs)
                {
                    foreach (PersistedTask step in job.Steps)
                    {
                        int targetOrder = slots[slotIndex++];
                        if (step.Order != targetOrder)
                        {
                            step.Order = targetOrder;
                            changedRows.Add(step);
                        }
                    }
                }
            }

            if (changedRows.Count == 0)
            {
                return 0;
            }

            await dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _enqueueGate.Release();
        }

        foreach (PersistedTask row in changedRows)
        {
            await NotifyTaskChangedAsync(row).ConfigureAwait(false);
        }

        await NotifyJobStepOrderingChangedAsync(changedRows).ConfigureAwait(false);

        SignalWorkAvailable();
        return changedRows.Count;
    }

    private static async Task<List<PersistedTask>> OrderPromotedTasksNaturallyAsync(
        ApplicationDbContext dbContext,
        List<PersistedTask> rows,
        CancellationToken cancellationToken
    )
    {
        List<int> chapterIds = rows.Where(t => t.Data is IChapterTask { ChapterId: > 0 })
            .Select(t => ((IChapterTask)t.Data).ChapterId)
            .Distinct()
            .ToList();

        if (chapterIds.Count < 2)
        {
            return rows;
        }

        Dictionary<int, (int MangaId, string FileName)> chapterInfo = await dbContext
            .Chapters.AsNoTracking()
            .Where(c => chapterIds.Contains(c.Id))
            .Select(c => new
            {
                c.Id,
                c.MangaId,
                c.FileName,
            })
            .ToDictionaryAsync(c => c.Id, c => (c.MangaId, c.FileName), cancellationToken)
            .ConfigureAwait(false);

        if (chapterInfo.Count < 2)
        {
            return rows;
        }

        List<List<PersistedTask>> jobGroups = rows.GroupBy(t => t.JobId ?? -t.Id)
            .Select(g => g.OrderBy(t => t.Order).ThenBy(t => t.Id).ToList())
            .OrderBy(g => g[0].Order)
            .ThenBy(g => g[0].Id)
            .ToList();

        var orderedJobs = new List<PersistedTask>?[jobGroups.Count];
        var chapterEntries = new List<ChapterJobEntry>();
        var openSlots = new List<int>();

        for (int i = 0; i < jobGroups.Count; i++)
        {
            List<PersistedTask> steps = jobGroups[i];
            PersistedTask? chapterStep = steps.FirstOrDefault(s =>
                s.Data is IChapterTask { ChapterId: > 0 } ch
                && chapterInfo.ContainsKey(ch.ChapterId)
            );
            if (chapterStep is null)
            {
                orderedJobs[i] = steps;
                continue;
            }

            int chapterId = ((IChapterTask)chapterStep.Data).ChapterId;
            (int mangaId, string fileName) = chapterInfo[chapterId];
            chapterEntries.Add(
                new ChapterJobEntry(
                    steps,
                    mangaId,
                    chapterId,
                    fileName,
                    steps[0].Order,
                    steps[0].Id
                )
            );
            openSlots.Add(i);
        }

        if (chapterEntries.Count < 2)
        {
            return rows;
        }

        var naturalComparer = new NaturalSortComparer<ChapterJobEntry>(x => x.FileName);
        int openIndex = 0;
        foreach (var mangaGroup in chapterEntries.GroupBy(e => e.MangaId))
        {
            List<ChapterJobEntry> sortedMangaJobs = mangaGroup.ToList();
            sortedMangaJobs.Sort((a, b) => CompareChapterJobs(a, b, naturalComparer));
            foreach (ChapterJobEntry entry in sortedMangaJobs)
            {
                orderedJobs[openSlots[openIndex++]] = entry.Steps;
            }
        }

        var result = new List<PersistedTask>(rows.Count);
        foreach (List<PersistedTask>? steps in orderedJobs)
        {
            if (steps is not null)
            {
                result.AddRange(steps);
            }
        }

        return result;
    }

    private static int CompareChapterJobs(
        ChapterJobEntry a,
        ChapterJobEntry b,
        NaturalSortComparer<ChapterJobEntry> naturalComparer
    )
    {
        int cmp = naturalComparer.Compare(a, b);
        if (cmp != 0)
        {
            return cmp;
        }

        cmp = a.ChapterId.CompareTo(b.ChapterId);
        if (cmp != 0)
        {
            return cmp;
        }

        cmp = a.FirstOrder.CompareTo(b.FirstOrder);
        return cmp != 0 ? cmp : a.FirstId.CompareTo(b.FirstId);
    }

    private sealed record ChapterJobEntry(
        List<PersistedTask> Steps,
        int MangaId,
        int ChapterId,
        string FileName,
        int FirstOrder,
        int FirstId
    );

    public async Task RemoveTasksAsync(
        IEnumerable<PersistedTask> tasks,
        CancellationToken cancellationToken = default
    )
    {
        List<int> ids = tasks.Select(t => t.Id).Distinct().ToList();
        if (ids.Count == 0)
        {
            return;
        }

        using IServiceScope scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        List<PersistedTask> rows = await dbContext
            .PersistedTasks.Where(t => ids.Contains(t.Id))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var foundIds = rows.Select(r => r.Id).ToHashSet();
        var missingTasks = tasks.Where(t => !foundIds.Contains(t.Id)).ToList();

        var removable = rows.Where(TaskLockingPolicy.CanRemove).ToList();
        var actuallyRemoved = new List<PersistedTask>();
        if (removable.Count > 0)
        {
            var removableIds = removable.Select(r => r.Id).ToList();
            List<PersistedTaskDependency> deps = await dbContext
                .PersistedTaskDependencies.Where(d =>
                    removableIds.Contains(d.TaskId) || removableIds.Contains(d.DependsOnTaskId)
                )
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            if (dbContext.Database.IsRelational())
            {
                if (deps.Count > 0)
                {
                    dbContext.PersistedTaskDependencies.RemoveRange(deps);
                    await dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                }

                // Conditional delete so a concurrent Pending -> Processing claim wins cleanly.
                foreach (PersistedTask candidate in removable)
                {
                    int deleted;
                    try
                    {
                        deleted = await dbContext
                            .PersistedTasks.Where(t =>
                                t.Id == candidate.Id && t.Status == candidate.Status
                            )
                            .ExecuteDeleteAsync(cancellationToken)
                            .ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                        when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(
                            ex,
                            "Failed to delete task {TaskId} during batch removal; leaving it in place.",
                            candidate.Id
                        );
                        continue;
                    }

                    if (deleted > 0)
                    {
                        actuallyRemoved.Add(candidate);
                    }
                    else
                    {
                        // Re-check whether the row was concurrently deleted (still notify removed)
                        // or claimed into Processing (keep it tracked).
                        PersistedTask? after = await dbContext
                            .PersistedTasks.AsNoTracking()
                            .FirstOrDefaultAsync(t => t.Id == candidate.Id, cancellationToken)
                            .ConfigureAwait(false);
                        if (after is null)
                        {
                            missingTasks.Add(candidate);
                        }
                    }
                }
            }
            else
            {
                dbContext.PersistedTaskDependencies.RemoveRange(deps);
                dbContext.PersistedTasks.RemoveRange(removable);
                await dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                actuallyRemoved.AddRange(removable);
            }
        }

        var touchedJobs = actuallyRemoved
            .Where(r => r.JobId.HasValue)
            .Select(r => r.JobId!.Value)
            .Distinct()
            .ToList();
        if (touchedJobs.Count > 0)
        {
            // ExecuteDeleteAsync bypasses EF Core's change tracker, so detach only the deleted
            // PersistedTask entries before UpdateJobAggregateStatusAsync reloads job.Tasks —
            // otherwise EF relationship fix-up stitches the deleted rows back in and leaves empty
            // ghost TaskJobs behind. Avoid ChangeTracker.Clear() so unrelated tracked entities
            // stay intact when a caller shares one DbContext instance across scopes (e.g. tests).
            var removedIdSet = actuallyRemoved.Select(r => r.Id).ToHashSet();
            foreach (
                var entry in dbContext
                    .ChangeTracker.Entries<PersistedTask>()
                    .Where(e => removedIdSet.Contains(e.Entity.Id))
                    .ToList()
            )
            {
                entry.State = EntityState.Detached;
            }
        }

        foreach (int jobId in touchedJobs)
        {
            await UpdateJobAggregateStatusAsync(dbContext, jobId, cancellationToken)
                .ConfigureAwait(false);
        }

        foreach (PersistedTask row in actuallyRemoved)
        {
            if (row.Data is DeleteMangaTask)
            {
                _deletionMarkers?.UnmarkMangaForDeletion(row.Id);
            }

            await NotifyTaskRemovedAsync(row).ConfigureAwait(false);
        }

        foreach (PersistedTask missing in missingTasks)
        {
            await NotifyTaskRemovedAsync(missing).ConfigureAwait(false);
        }
    }

    /// <summary>
    ///     Releases only the worker's <see cref="ProcessorGroupState" /> execution slot for
    ///     <paramref name="taskId" /> while keeping the task's lease and entity locks held until
    ///     server-side assembly finishes. Safe to call before <see cref="ReleaseLease" />.
    /// </summary>
    private void ReleaseGroupAllocationLocked(ProcessorGroupState group, int taskId)
    {
        IReadOnlyList<int> promoted = group.Release(taskId);
        foreach (int promotedTaskId in promoted)
        {
            if (_activeLeases.TryGetValue(promotedTaskId, out ClaimedTaskLease? promotedLease))
            {
                promotedLease.IsPrefetch = false;
            }
        }
    }

    public void ReleaseWorkerSlot(int taskId)
    {
        lock (_stateLock)
        {
            if (
                _activeLeases.TryGetValue(taskId, out ClaimedTaskLease? lease)
                && _groups.TryGetValue(lease.Worker.GroupId, out ProcessorGroupState? group)
            )
            {
                ReleaseGroupAllocationLocked(group, taskId);
            }
        }

        SignalWorkAvailable();
    }

    private void ReleaseLease(int taskId, ClaimedTaskLease? expectedLease = null)
    {
        ClaimedTaskLease? lease = null;
        lock (_stateLock)
        {
            if (
                _activeLeases.TryGetValue(taskId, out ClaimedTaskLease? existing)
                && (expectedLease is null || ReferenceEquals(existing, expectedLease))
            )
            {
                _activeLeases.Remove(taskId);
                lease = existing;
                if (_groups.TryGetValue(lease.Worker.GroupId, out ProcessorGroupState? group))
                {
                    ReleaseGroupAllocationLocked(group, taskId);
                }
            }
        }

        if (lease is null && expectedLease is not null)
        {
            return;
        }

        _lockTable.ReleaseTaskLocks(taskId);
        if (lease is not null)
        {
            lease.Released.TrySetResult();
            lease.DisposeCts();
        }

        SignalWorkAvailable();
    }

    private async Task DeferInternalAsync(
        ClaimedTaskLease lease,
        TimeSpan delay,
        string reason,
        CancellationToken cancellationToken
    )
    {
        using IServiceScope scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        DateTime notBefore = DateTime.UtcNow + delay;

        PersistedTask? row = await dbContext
            .PersistedTasks.FirstOrDefaultAsync(t => t.Id == lease.Task.Id, cancellationToken)
            .ConfigureAwait(false);
        if (
            row is not null
            && row.Status is PersistedTaskStatus.Pending or PersistedTaskStatus.Processing
        )
        {
            row.Status = PersistedTaskStatus.Pending;
            row.AssignedWorkerId = null;
            row.LeaseExpiresAtUtc = null;
            row.NotBeforeUtc = notBefore;
            await dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            lease.Task.Status = PersistedTaskStatus.Pending;
            lease.Task.AssignedWorkerId = null;
            lease.Task.IsRemote = false;
            lease.Task.NotBeforeUtc = notBefore;
            lease.Task.WaitingReason = reason;
            await NotifyTaskChangedAsync(lease.Task).ConfigureAwait(false);
        }
    }

    private async Task AppendStepsToJobAsync(
        ApplicationDbContext dbContext,
        int jobId,
        int parentTaskId,
        IReadOnlyList<NewTaskSpec> nextSteps,
        CancellationToken cancellationToken
    )
    {
        int nextOrder = (
            await dbContext
                .PersistedTasks.MaxAsync(t => (int?)t.Order, cancellationToken)
                .ConfigureAwait(false)
        ) ?? 0;

        var added = new List<PersistedTask>(nextSteps.Count);
        for (int i = 0; i < nextSteps.Count; i++)
        {
            NewTaskSpec spec = nextSteps[i];
            ITaskDefinition def = _definitions.GetFor(spec.Payload);
            var child = new PersistedTask
            {
                JobId = jobId,
                TaskType =
                    def.TaskType == nameof(BaseTask) ? spec.Payload.GetType().Name : def.TaskType,
                Data = spec.Payload,
                Locality = def.Locality,
                RequiredCapabilities = def.GetRequiredCapabilities(spec.Payload).ToList(),
                PreferredEngineIdentity = spec.PreferredEngineIdentity,
                SlotPolicy = def.SlotPolicy,
                SpoolRole = def.SpoolRole,
                DedupKey = spec.DedupKeyOverride ?? def.GetDedupKey(spec.Payload),
                Status = PersistedTaskStatus.Pending,
                Priority = spec.PriorityOverride ?? PriorityNormal,
                GroupKey = spec.GroupKeyOverride ?? def.GetGroupKey(spec.Payload),
                SortOrder = spec.SortOrderOverride ?? nextOrder + i + 1,
                NotBeforeUtc = spec.NotBeforeUtc,
                CreatedAt = DateTime.UtcNow,
                Order = nextOrder + i + 1,
                IsCancellable = def.DefaultIsCancellableRunning && spec.Payload.CanCancelRunning,
            };
            foreach (TaskLockRequest lockReq in def.GetLocks(spec.Payload).Distinct())
            {
                child.Locks.Add(
                    new PersistedTaskLock
                    {
                        ScopeKind = lockReq.ScopeKind,
                        ScopeId = lockReq.ScopeId,
                        Mode = lockReq.Mode,
                    }
                );
            }

            dbContext.PersistedTasks.Add(child);
            added.Add(child);
        }

        await dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        for (int i = 0; i < nextSteps.Count; i++)
        {
            NewTaskSpec spec = nextSteps[i];
            if (spec.DependsOnIndices is { Count: > 0 })
            {
                foreach (int depIndex in spec.DependsOnIndices.Distinct())
                {
                    if (depIndex >= 0 && depIndex < added.Count && depIndex != i)
                    {
                        dbContext.PersistedTaskDependencies.Add(
                            new PersistedTaskDependency
                            {
                                TaskId = added[i].Id,
                                DependsOnTaskId = added[depIndex].Id,
                                Condition = spec.DependencyCondition,
                            }
                        );
                    }
                }
            }
            else
            {
                dbContext.PersistedTaskDependencies.Add(
                    new PersistedTaskDependency
                    {
                        TaskId = added[i].Id,
                        DependsOnTaskId = parentTaskId,
                        Condition = spec.DependencyCondition,
                    }
                );
            }
        }

        await dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        foreach (PersistedTask child in added)
        {
            await NotifyTaskChangedAsync(child).ConfigureAwait(false);
        }
    }

    private async Task PropagateUpstreamTerminalOutcomeAsync(
        ApplicationDbContext dbContext,
        int jobId,
        int upstreamTaskId,
        PersistedTaskStatus upstreamStatus,
        CancellationToken cancellationToken
    )
    {
        List<PersistedTask> jobTasks = await dbContext
            .PersistedTasks.Include(t => t.Dependencies)
            .Where(t => t.JobId == jobId)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var queue = new Queue<(int Id, PersistedTaskStatus Status)>();
        queue.Enqueue((upstreamTaskId, upstreamStatus));
        var newlyCanceled = new List<PersistedTask>();
        DateTime now = DateTime.UtcNow;

        while (queue.Count > 0)
        {
            (int failedId, PersistedTaskStatus failedStatus) = queue.Dequeue();
            foreach (PersistedTask candidate in jobTasks)
            {
                if (candidate.Status != PersistedTaskStatus.Pending)
                {
                    continue;
                }

                PersistedTaskDependency? brokenDep = candidate.Dependencies.FirstOrDefault(d =>
                    d.DependsOnTaskId == failedId
                    && !IsDependencySatisfiable(d.Condition, failedStatus)
                );
                if (brokenDep is null)
                {
                    continue;
                }

                candidate.Status = PersistedTaskStatus.Canceled;
                candidate.ProcessedAt = now;
                candidate.ErrorSummary = $"Upstream step #{failedId} ended as {failedStatus}.";
                newlyCanceled.Add(candidate);
                queue.Enqueue((candidate.Id, PersistedTaskStatus.Canceled));
            }
        }

        if (newlyCanceled.Count == 0)
        {
            return;
        }

        await dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        foreach (PersistedTask canceled in newlyCanceled)
        {
            await NotifyTaskChangedAsync(canceled).ConfigureAwait(false);
        }
    }

    private static bool IsDependencySatisfiable(
        TaskDependencyCondition condition,
        PersistedTaskStatus upstreamStatus
    ) =>
        condition switch
        {
            TaskDependencyCondition.OnCompleted => upstreamStatus == PersistedTaskStatus.Completed,
            TaskDependencyCondition.OnCompletedOrSkipped => upstreamStatus
                is PersistedTaskStatus.Completed
                    or PersistedTaskStatus.Skipped,
            _ => upstreamStatus == PersistedTaskStatus.Completed,
        };

    /// <summary>
    ///     Updates <paramref name="task" />'s <see cref="PersistedTask.Order" /> in the database
    ///     and publishes the updated snapshot through the scheduler's single state owner.
    /// </summary>
    public async Task ReorderTaskAsync(
        PersistedTask task,
        int newOrder,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(task);
        using IServiceScope scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        int affected;
        if (dbContext.Database.IsRelational())
        {
            affected = await dbContext
                .PersistedTasks.Where(t => t.Id == task.Id)
                .ExecuteUpdateAsync(
                    setters => setters.SetProperty(t => t.Order, newOrder),
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
        else
        {
            PersistedTask? row = await dbContext
                .PersistedTasks.FirstOrDefaultAsync(t => t.Id == task.Id, cancellationToken)
                .ConfigureAwait(false);
            if (row is null)
            {
                affected = 0;
            }
            else
            {
                row.Order = newOrder;
                try
                {
                    await dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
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
            _logger.LogDebug("Task {TaskId} was not reordered; it no longer exists.", task.Id);
            return;
        }

        PersistedTask updated = CloneTaskShallow(task);
        updated.Order = newOrder;
        await NotifyTaskChangedAsync(updated).ConfigureAwait(false);
    }

    /// <summary>
    ///     Replays pending tasks and requeues retryable failed tasks whose lock policy allows
    ///     resurrection, keeping deletion markers, owning <see cref="TaskJob" /> aggregates, and
    ///     in-memory scheduler snapshots consistent.
    /// </summary>
    public async Task ReplayPendingOrFailedAsync(CancellationToken cancellationToken = default)
    {
        using IServiceScope scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        IDeletionMarkerManager? deletionMarkers =
            scope.ServiceProvider.GetService<IDeletionMarkerManager>() ?? _deletionMarkers;
        ITaskLockService? taskLockService = scope.ServiceProvider.GetService<ITaskLockService>()
            ?? _taskLockService;

        List<PersistedTask> candidates = await dbContext
            .PersistedTasks.AsNoTracking()
            .Where(t =>
                t.Status == PersistedTaskStatus.Pending || t.Status == PersistedTaskStatus.Failed
            )
            .OrderBy(t => t.Order)
            .ThenBy(t => t.Id)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var touchedJobIds = new HashSet<int>();
        try
        {
            foreach (PersistedTask task in candidates)
            {
                bool transitionedFromFailed = false;
                if (task.Status == PersistedTaskStatus.Failed)
                {
                    if (task.Data is null || task.RetryCount >= task.Data.RetryFor)
                    {
                        continue;
                    }

                    if (taskLockService is not null)
                    {
                        bool allowed = true;
                        try
                        {
                            await taskLockService
                                .EnsureCanEnqueueAsync(task.Data, cancellationToken)
                                .ConfigureAwait(false);
                        }
                        catch (InvalidOperationException ex)
                        {
                            allowed = false;
                            _logger.LogInformation(
                                ex,
                                "Skipping replay of failed task {TaskId} ({TaskType}) due to task lock policy.",
                                task.Id,
                                task.Data.GetType().Name
                            );
                        }

                        if (!allowed)
                        {
                            continue;
                        }
                    }

                    int updated;
                    if (dbContext.Database.IsRelational())
                    {
                        updated = await dbContext
                            .PersistedTasks.Where(t =>
                                t.Id == task.Id && t.Status == PersistedTaskStatus.Failed
                            )
                            .ExecuteUpdateAsync(
                                setters =>
                                    setters
                                        .SetProperty(t => t.Status, PersistedTaskStatus.Pending)
                                        .SetProperty(t => t.NotBeforeUtc, (DateTime?)null)
                                        .SetProperty(t => t.ErrorSummary, (string?)null)
                                        .SetProperty(t => t.AssignedWorkerId, (string?)null),
                                cancellationToken
                            )
                            .ConfigureAwait(false);
                    }
                    else
                    {
                        PersistedTask? tracked = await dbContext
                            .PersistedTasks.FirstOrDefaultAsync(
                                t => t.Id == task.Id && t.Status == PersistedTaskStatus.Failed,
                                cancellationToken
                            )
                            .ConfigureAwait(false);
                        if (tracked is null)
                        {
                            continue;
                        }

                        tracked.Status = PersistedTaskStatus.Pending;
                        tracked.NotBeforeUtc = null;
                        tracked.ErrorSummary = null;
                        tracked.AssignedWorkerId = null;
                        updated = await dbContext
                            .SaveChangesAsync(cancellationToken)
                            .ConfigureAwait(false);
                    }

                    if (updated == 0)
                    {
                        continue;
                    }

                    task.Status = PersistedTaskStatus.Pending;
                    task.NotBeforeUtc = null;
                    task.ErrorSummary = null;
                    task.AssignedWorkerId = null;
                    task.Data.Progress.ResetRuntimeState(task.Data.CanCancelRunning);
                    transitionedFromFailed = true;
                    if (task.JobId is int jobId)
                    {
                        touchedJobIds.Add(jobId);
                    }
                }

                if (task.Data is DeleteMangaTask deleteTask)
                {
                    deletionMarkers?.MarkMangaForDeletion(
                        task.Id,
                        deleteTask.MangaId,
                        deleteTask.RecoverySnapshot?.LibraryId,
                        deleteTask.RecoverySnapshot?.Chapters.Select(c => c.ChapterId).ToArray()
                    );
                }

                if (transitionedFromFailed)
                {
                    await NotifyTaskChangedAsync(task).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            try
            {
                CancellationToken aggregateCt = cancellationToken.IsCancellationRequested
                    ? CancellationToken.None
                    : cancellationToken;
                foreach (int jobId in touchedJobIds)
                {
                    try
                    {
                        await UpdateJobAggregateStatusAsync(dbContext, jobId, aggregateCt)
                            .ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(
                            ex,
                            "Failed to update aggregate status for job {JobId} after replay.",
                            jobId
                        );
                    }
                }
            }
            finally
            {
                SignalWorkAvailable();
            }
        }
    }

    private async Task UpdateJobAggregateStatusAsync(
        ApplicationDbContext dbContext,
        int jobId,
        CancellationToken cancellationToken
    )
    {
        TaskJob? job = await dbContext
            .TaskJobs.Include(j => j.Tasks)
                .ThenInclude(t => t.Dependencies)
            .Include(j => j.Tasks)
                .ThenInclude(t => t.Locks)
            .FirstOrDefaultAsync(j => j.Id == jobId, cancellationToken)
            .ConfigureAwait(false);
        if (job is null)
        {
            return;
        }

        if (job.Tasks.Count == 0)
        {
            if (!string.IsNullOrWhiteSpace(job.StagingKey))
            {
                SpoolAdmission.Unpin(job.StagingKey);
            }

            dbContext.TaskJobs.Remove(job);
            await dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            job.Status = TaskJobStatus.Canceled;
            await NotifyJobChangedAsync(job).ConfigureAwait(false);
            return;
        }

        TaskJobStatus newStatus;
        if (job.Tasks.Any(t => t.Status == PersistedTaskStatus.Processing))
        {
            newStatus = TaskJobStatus.Processing;
        }
        else if (job.Tasks.Any(t => t.Status == PersistedTaskStatus.Pending))
        {
            newStatus = TaskJobStatus.Pending;
        }
        else if (job.Tasks.Any(t => t.Status == PersistedTaskStatus.Failed))
        {
            newStatus = TaskJobStatus.Failed;
        }
        else if (job.Tasks.Any(t => t.Status == PersistedTaskStatus.Canceled))
        {
            newStatus = TaskJobStatus.Canceled;
        }
        else
        {
            newStatus = TaskJobStatus.Completed;
        }

        bool isTerminal =
            newStatus is TaskJobStatus.Completed or TaskJobStatus.Failed or TaskJobStatus.Canceled;
        job.Status = newStatus;
        job.FinishedAt = isTerminal ? DateTime.UtcNow : null;
        job.ErrorSummary = job
            .Tasks.FirstOrDefault(t =>
                t.Status == PersistedTaskStatus.Failed && !string.IsNullOrEmpty(t.ErrorSummary)
            )
            ?.ErrorSummary;
        await dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(job.StagingKey))
        {
            if (isTerminal)
            {
                SpoolAdmission.Unpin(job.StagingKey);
            }
            else
            {
                SpoolAdmission.Pin(job.StagingKey);
            }
        }

        await NotifyJobChangedAsync(job).ConfigureAwait(false);
    }

    private async Task MarkJobProcessingAsync(
        ApplicationDbContext dbContext,
        TaskJob job,
        CancellationToken cancellationToken
    )
    {
        if (job.Status == TaskJobStatus.Processing)
        {
            return;
        }

        job.Status = TaskJobStatus.Processing;
        if (dbContext.Database.IsRelational())
        {
            await dbContext
                .TaskJobs.Where(j => j.Id == job.Id && j.Status == TaskJobStatus.Pending)
                .ExecuteUpdateAsync(
                    s => s.SetProperty(j => j.Status, TaskJobStatus.Processing),
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
        else
        {
            TaskJob? tracked = await dbContext
                .TaskJobs.FirstOrDefaultAsync(j => j.Id == job.Id, cancellationToken)
                .ConfigureAwait(false);
            if (tracked is not null && tracked.Status == TaskJobStatus.Pending)
            {
                tracked.Status = TaskJobStatus.Processing;
                await dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private bool HasAnyCapableWorker(PersistedTask candidate)
    {
        lock (_stateLock)
        {
            return _workers.Values.Any(w =>
                (candidate.Locality == TaskLocality.RemoteAllowed || w.Reg.Kind == WorkerKind.Local)
                && candidate.RequiredCapabilities.All(cap => w.Reg.Capabilities.Contains(cap))
            );
        }
    }

    private static int CompareCandidates(PersistedTask a, PersistedTask b, bool boostConsumers) =>
        TaskQueueOrdering.Compare(
            TaskQueueOrdering.GetTaskKey(a, a.Job?.Origin, boostConsumers),
            TaskQueueOrdering.GetTaskKey(b, b.Job?.Origin, boostConsumers)
        );

    private static bool AreDependenciesSatisfied(PersistedTask task, out string? reason)
    {
        if (task.Dependencies.Count == 0)
        {
            reason = null;
            return true;
        }

        foreach (PersistedTaskDependency dep in task.Dependencies)
        {
            PersistedTaskStatus status = dep.DependsOnTask.Status;
            bool ok = dep.Condition switch
            {
                TaskDependencyCondition.OnCompleted => status == PersistedTaskStatus.Completed,
                TaskDependencyCondition.OnCompletedOrSkipped => status
                    is PersistedTaskStatus.Completed
                        or PersistedTaskStatus.Skipped,
                _ => status == PersistedTaskStatus.Completed,
            };

            if (!ok)
            {
                reason = $"Waiting for step #{dep.DependsOnTaskId} ({status})";
                return false;
            }
        }

        reason = null;
        return true;
    }

    private static async Task<int> ResolveDefaultSortOrderAsync(
        ApplicationDbContext dbContext,
        BaseTask payload,
        int fallback,
        CancellationToken cancellationToken
    )
    {
        if (payload is not IChapterTask ch || ch.ChapterId <= 0)
        {
            return fallback;
        }

        string? fileName = await dbContext
            .Chapters.AsNoTracking()
            .Where(c => c.Id == ch.ChapterId)
            .Select(c => c.FileName)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        if (string.IsNullOrEmpty(fileName))
        {
            return fallback;
        }

        string? numStr = ChapterNumberHelper.ExtractChapterNumber(fileName);
        if (
            numStr is not null
            && decimal.TryParse(
                numStr,
                NumberStyles.Number,
                CultureInfo.InvariantCulture,
                out decimal num
            )
        )
        {
            // Scale by 1000 so fractional chapters like 12.3 sort cleanly between 12 and 13.
            return (int)Math.Clamp(num * 1000m, int.MinValue / 2, int.MaxValue / 2);
        }

        return fallback;
    }

    private static async Task<MangaDeletionRecoverySnapshot?> CaptureDeletionSnapshotAsync(
        ApplicationDbContext dbContext,
        int mangaId,
        CancellationToken cancellationToken
    )
    {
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
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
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

    private async Task PersistCancellableFlagAsync(int taskId, bool isCancellable)
    {
        try
        {
            using IServiceScope scope = _scopeFactory.CreateScope();
            var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            if (dbContext.Database.IsRelational())
            {
                await dbContext
                    .PersistedTasks.Where(t => t.Id == taskId)
                    .ExecuteUpdateAsync(s => s.SetProperty(t => t.IsCancellable, isCancellable))
                    .ConfigureAwait(false);
            }
            else
            {
                PersistedTask? row = await dbContext
                    .PersistedTasks.FirstOrDefaultAsync(t => t.Id == taskId)
                    .ConfigureAwait(false);
                if (row is not null)
                {
                    row.IsCancellable = isCancellable;
                    await dbContext.SaveChangesAsync().ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not persist IsCancellable for task {TaskId}.", taskId);
        }
    }

    private static async Task<int> TryRevertClaimedRowAsync(
        ApplicationDbContext dbContext,
        int taskId,
        string workerId,
        int attempt,
        CancellationToken cancellationToken
    )
    {
        if (dbContext.Database.IsRelational())
        {
            return await dbContext
                .PersistedTasks.Where(t =>
                    t.Id == taskId
                    && t.Status == PersistedTaskStatus.Processing
                    && t.AssignedWorkerId == workerId
                    && t.Attempt == attempt
                )
                .ExecuteUpdateAsync(
                    s =>
                        s.SetProperty(t => t.Status, PersistedTaskStatus.Pending)
                            .SetProperty(t => t.AssignedWorkerId, (string?)null)
                            .SetProperty(t => t.LeaseExpiresAtUtc, (DateTime?)null)
                            .SetProperty(t => t.NotBeforeUtc, (DateTime?)null),
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        PersistedTask? row = await dbContext
            .PersistedTasks.FirstOrDefaultAsync(
                t =>
                    t.Id == taskId
                    && t.Status == PersistedTaskStatus.Processing
                    && t.AssignedWorkerId == workerId
                    && t.Attempt == attempt,
                cancellationToken
            )
            .ConfigureAwait(false);
        if (row is null)
        {
            return 0;
        }

        row.Status = PersistedTaskStatus.Pending;
        row.AssignedWorkerId = null;
        row.LeaseExpiresAtUtc = null;
        row.NotBeforeUtc = null;
        await dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return 1;
    }

    private static async Task<int> TryClaimRowAsync(
        ApplicationDbContext dbContext,
        int taskId,
        string workerId,
        int attempt,
        DateTime now,
        DateTime leaseExpires,
        CancellationToken cancellationToken
    )
    {
        if (dbContext.Database.IsRelational())
        {
            return await dbContext
                .PersistedTasks.Where(t =>
                    t.Id == taskId && t.Status == PersistedTaskStatus.Pending
                )
                .ExecuteUpdateAsync(
                    s =>
                        s.SetProperty(t => t.Status, PersistedTaskStatus.Processing)
                            .SetProperty(t => t.AssignedWorkerId, workerId)
                            .SetProperty(t => t.Attempt, attempt)
                            .SetProperty(t => t.StartedAt, now)
                            .SetProperty(t => t.LastHeartbeatUtc, now)
                            .SetProperty(t => t.LeaseExpiresAtUtc, leaseExpires),
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        PersistedTask? row = await dbContext
            .PersistedTasks.FirstOrDefaultAsync(
                t => t.Id == taskId && t.Status == PersistedTaskStatus.Pending,
                cancellationToken
            )
            .ConfigureAwait(false);
        if (row is null)
        {
            return 0;
        }

        row.Status = PersistedTaskStatus.Processing;
        row.AssignedWorkerId = workerId;
        row.Attempt = attempt;
        row.StartedAt = now;
        row.LastHeartbeatUtc = now;
        row.LeaseExpiresAtUtc = leaseExpires;
        await dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return 1;
    }

    private static async Task<int> TryTransitionTerminalAsync(
        ApplicationDbContext dbContext,
        int taskId,
        PersistedTaskStatus terminalStatus,
        string? errorSummary,
        DateTime now,
        CancellationToken cancellationToken
    )
    {
        if (dbContext.Database.IsRelational())
        {
            return await dbContext
                .PersistedTasks.Where(t =>
                    t.Id == taskId
                    && (
                        t.Status == PersistedTaskStatus.Pending
                        || t.Status == PersistedTaskStatus.Processing
                    )
                )
                .ExecuteUpdateAsync(
                    s =>
                        s.SetProperty(t => t.Status, terminalStatus)
                            .SetProperty(t => t.ProcessedAt, now)
                            .SetProperty(t => t.ErrorSummary, errorSummary)
                            .SetProperty(t => t.AssignedWorkerId, (string?)null)
                            .SetProperty(t => t.LeaseExpiresAtUtc, (DateTime?)null),
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        PersistedTask? row = await dbContext
            .PersistedTasks.FirstOrDefaultAsync(
                t =>
                    t.Id == taskId
                    && (
                        t.Status == PersistedTaskStatus.Pending
                        || t.Status == PersistedTaskStatus.Processing
                    ),
                cancellationToken
            )
            .ConfigureAwait(false);
        if (row is null)
        {
            return 0;
        }

        row.Status = terminalStatus;
        row.ProcessedAt = now;
        row.ErrorSummary = errorSummary;
        row.AssignedWorkerId = null;
        row.LeaseExpiresAtUtc = null;
        await dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return 1;
    }

    private static async Task<int> TryRequeueRowAsync(
        ApplicationDbContext dbContext,
        int taskId,
        string? preferredEngineIdentity,
        CancellationToken cancellationToken
    )
    {
        DateTime now = DateTime.UtcNow;
        if (dbContext.Database.IsRelational())
        {
            return await dbContext
                .PersistedTasks.Where(t =>
                    t.Id == taskId
                    && (
                        t.Status == PersistedTaskStatus.Pending
                        || t.Status == PersistedTaskStatus.Processing
                    )
                )
                .ExecuteUpdateAsync(
                    s =>
                        s.SetProperty(t => t.Status, PersistedTaskStatus.Pending)
                            .SetProperty(t => t.AssignedWorkerId, (string?)null)
                            .SetProperty(t => t.LeaseExpiresAtUtc, (DateTime?)null)
                            .SetProperty(t => t.LastHeartbeatUtc, now)
                            .SetProperty(t => t.PreferredEngineIdentity, preferredEngineIdentity),
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        PersistedTask? row = await dbContext
            .PersistedTasks.FirstOrDefaultAsync(
                t =>
                    t.Id == taskId
                    && (
                        t.Status == PersistedTaskStatus.Pending
                        || t.Status == PersistedTaskStatus.Processing
                    ),
                cancellationToken
            )
            .ConfigureAwait(false);
        if (row is null)
        {
            return 0;
        }

        row.Status = PersistedTaskStatus.Pending;
        row.AssignedWorkerId = null;
        row.LeaseExpiresAtUtc = null;
        row.LastHeartbeatUtc = now;
        row.PreferredEngineIdentity = preferredEngineIdentity;
        await dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return 1;
    }

    private static async Task<int> TryDeletePendingRowAsync(
        ApplicationDbContext dbContext,
        int taskId,
        CancellationToken cancellationToken
    )
    {
        if (dbContext.Database.IsRelational())
        {
            return await dbContext
                .PersistedTasks.Where(t =>
                    t.Id == taskId && t.Status == PersistedTaskStatus.Pending
                )
                .ExecuteDeleteAsync(cancellationToken)
                .ConfigureAwait(false);
        }

        PersistedTask? row = await dbContext
            .PersistedTasks.FirstOrDefaultAsync(
                t => t.Id == taskId && t.Status == PersistedTaskStatus.Pending,
                cancellationToken
            )
            .ConfigureAwait(false);
        if (row is null)
        {
            return 0;
        }

        dbContext.PersistedTasks.Remove(row);
        await dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return 1;
    }

    private static string? SanitizeSummary(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return null;
        }

        string trimmed = message.Trim();
        return trimmed.Length <= 512 ? trimmed : trimmed[..512];
    }

    private static readonly string[] ProfileTaskTypes =
    [
        nameof(UpscaleTask),
        nameof(UpscalePagesTask),
        nameof(FinalizeUpscaleTask),
        nameof(RepairUpscaleTask),
        nameof(PrepareRepairTask),
        nameof(CommitRepairTask),
    ];

    /// <summary>
    ///     Acquires the scheduler's claim gate so a caller can atomically replace a profile row and
    ///     repoint pending tasks inside its own database transaction without racing a concurrent
    ///     claim. Always acquire this <em>before</em> opening a database transaction to preserve
    ///     lock ordering on single-writer providers (SQLite).
    /// </summary>
    public async Task<IDisposable> AcquireClaimGateAsync(
        CancellationToken cancellationToken = default
    )
    {
        await _claimGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        return new SemaphoreReleaser(_claimGate);
    }

    /// <summary>
    ///     Repoints pending upscale/repair tasks (that have not yet started running) from
    ///     <paramref name="oldProfileId" /> to <paramref name="newProfileId" /> inside the caller's
    ///     <paramref name="dbContext" /> transaction. Downstream steps whose profile-carrying
    ///     upstream step is already running or finished are left unchanged so in-flight jobs keep
    ///     a consistent profile id. Call <see cref="NotifyTasksChangedAsync" /> after committing.
    /// </summary>
    public async Task<IReadOnlyList<PersistedTask>> RepointPendingUpscalerProfileAsync(
        ApplicationDbContext dbContext,
        int oldProfileId,
        int newProfileId,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        if (oldProfileId == newProfileId)
        {
            return [];
        }

        List<PersistedTask> pendingTasks = await dbContext
            .PersistedTasks.Where(t =>
                t.Status == PersistedTaskStatus.Pending && ProfileTaskTypes.Contains(t.TaskType)
            )
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        if (pendingTasks.Count == 0)
        {
            return [];
        }

        // Skip any job where a profile-carrying step (e.g. PrepareRepair or UpscalePages) has
        // already started or finished, checking across the whole job so multi-hop downstream steps
        // (e.g. PrepareRepair [Completed] -> UpscalePages [Pending] -> CommitRepair [Pending])
        // stay consistent with the profile captured in the manifest/stage. Non-profile upstream
        // steps (e.g. ApplySplits [Completed] -> UpscalePages [Pending]) do not block updates.
        HashSet<int> candidateJobIds = pendingTasks
            .Where(t => t.JobId.HasValue)
            .Select(t => t.JobId!.Value)
            .ToHashSet();

        HashSet<int> startedProfileJobIds =
            candidateJobIds.Count > 0
                ? (
                    await dbContext
                        .PersistedTasks.AsNoTracking()
                        .Where(t =>
                            t.JobId.HasValue
                            && candidateJobIds.Contains(t.JobId.Value)
                            && ProfileTaskTypes.Contains(t.TaskType)
                            && t.Status != PersistedTaskStatus.Pending
                        )
                        .Select(t => t.JobId!.Value)
                        .Distinct()
                        .ToListAsync(cancellationToken)
                        .ConfigureAwait(false)
                ).ToHashSet()
                : [];

        var updated = new List<PersistedTask>();
        foreach (PersistedTask task in pendingTasks)
        {
            if (task.JobId.HasValue && startedProfileJobIds.Contains(task.JobId.Value))
            {
                continue;
            }

            if (TryRepointTaskProfileId(task.Data, oldProfileId, newProfileId))
            {
                // PersistedTask.Data uses a JSON value converter without a ValueComparer, so EF
                // does not detect in-place property mutations automatically.
                dbContext.Entry(task).Property(t => t.Data).IsModified = true;
                updated.Add(task);
            }
        }

        return updated;
    }

    /// <summary>
    ///     Notifies listeners (e.g. the task dashboard) about tasks updated inside an external
    ///     transaction after that transaction has committed.
    /// </summary>
    public async Task NotifyTasksChangedAsync(IEnumerable<PersistedTask> tasks)
    {
        foreach (PersistedTask task in tasks)
        {
            await NotifyTaskChangedAsync(task).ConfigureAwait(false);
        }
    }

    private static bool TryRepointTaskProfileId(BaseTask data, int oldProfileId, int newProfileId)
    {
        switch (data)
        {
            case UpscaleTask upscale when upscale.UpscalerProfileId == oldProfileId:
                upscale.UpscalerProfileId = newProfileId;
                return true;
            case UpscalePagesTask upscalePages when upscalePages.UpscalerProfileId == oldProfileId:
                upscalePages.UpscalerProfileId = newProfileId;
                return true;
            case FinalizeUpscaleTask finalize when finalize.UpscalerProfileId == oldProfileId:
                finalize.UpscalerProfileId = newProfileId;
                return true;
            case RepairUpscaleTask repair when repair.UpscalerProfileId == oldProfileId:
                repair.UpscalerProfileId = newProfileId;
                return true;
            case PrepareRepairTask prepare when prepare.UpscalerProfileId == oldProfileId:
                prepare.UpscalerProfileId = newProfileId;
                return true;
            case CommitRepairTask commit when commit.UpscalerProfileId == oldProfileId:
                commit.UpscalerProfileId = newProfileId;
                return true;
            default:
                return false;
        }
    }

    /// <summary>
    ///     Publishes a task state change produced by a legacy fallback persistence path (outside
    ///     the scheduler's own lease lifecycle) so the single in-memory snapshot stays consistent.
    /// </summary>
    internal Task NotifyExternalTaskChangedAsync(PersistedTask task) =>
        NotifyTaskChangedAsync(task);

    private Task NotifyTaskChangedAsync(PersistedTask task)
    {
        bool keepTracked =
            task.Status
            is PersistedTaskStatus.Pending
                or PersistedTaskStatus.Processing
                or PersistedTaskStatus.Failed;
        lock (_snapshotLock)
        {
            if (keepTracked)
            {
                _trackedTasks[task.Id] = CloneTaskShallow(task);
                _activeTasksSnapshot = _trackedTasks.Values.ToArray();
            }
            else if (_trackedTasks.Remove(task.Id))
            {
                // Evict Completed/Canceled/Skipped rows so _trackedTasks stays bounded to active
                // and failed tasks; subscribers still receive the event for terminal UI counts.
                _activeTasksSnapshot = _trackedTasks.Values.ToArray();
            }
        }

        Func<PersistedTask, Task>? handler = TaskChanged;
        return handler is null ? Task.CompletedTask : handler(task);
    }

    private Task NotifyTaskRemovedAsync(PersistedTask task)
    {
        lock (_snapshotLock)
        {
            if (_trackedTasks.Remove(task.Id))
            {
                _activeTasksSnapshot = _trackedTasks.Values.ToArray();
            }
        }

        Func<PersistedTask, Task>? handler = TaskRemoved;
        return handler is null ? Task.CompletedTask : handler(task);
    }

    private Task NotifyJobChangedAsync(TaskJob job)
    {
        lock (_snapshotLock)
        {
            bool active =
                job.Status
                is TaskJobStatus.Pending
                    or TaskJobStatus.Processing
                    or TaskJobStatus.Failed;
            if (active)
            {
                // Graft live Data from the tracked tasks so in-flight ProgressInfo (not
                // persisted) survives into the job snapshot the /tasks page renders.
                _trackedJobs[job.Id] = CloneJobSnapshot(job, _trackedTasks);
            }
            else
            {
                _trackedJobs.Remove(job.Id);
            }

            _activeJobsSnapshot = _trackedJobs
                .Values.OrderByDescending(j => j.CreatedAt)
                .ThenByDescending(j => j.Id)
                .ToArray();
        }

        Func<TaskJob, Task>? handler = JobChanged;
        return handler is null ? Task.CompletedTask : handler(job);
    }

    /// <summary>
    ///     Builds a detached snapshot clone of a <see cref="TaskJob" /> graph (including steps,
    ///     dependencies, and locks) so UI circuits never share mutable or EF-tracked job objects
    ///     with the scheduler or each other. When <paramref name="liveTasks" /> is supplied, steps
    ///     that are currently executing have their in-memory <c>Data</c> grafted from the live
    ///     tracked instance, because freshly deserialized snapshots lose the un-persisted
    ///     <c>ProgressInfo</c>.
    /// </summary>
    internal static TaskJob CloneJobSnapshot(
        TaskJob src,
        IReadOnlyDictionary<int, PersistedTask>? liveTasks = null
    )
    {
        var copy = new TaskJob
        {
            Id = src.Id,
            Kind = src.Kind,
            Status = src.Status,
            Origin = src.Origin,
            StagingKey = src.StagingKey,
            CreatedAt = src.CreatedAt,
            FinishedAt = src.FinishedAt,
            ErrorSummary = src.ErrorSummary,
        };

        if (src.Tasks is { Count: > 0 })
        {
            var tasks = new List<PersistedTask>(src.Tasks.Count);
            foreach (PersistedTask step in src.Tasks)
            {
                PersistedTask stepCopy = CloneTaskShallow(step);
                if (
                    liveTasks is not null
                    && step.Status == PersistedTaskStatus.Processing
                    && liveTasks.TryGetValue(step.Id, out PersistedTask? live)
                    && live.Status == PersistedTaskStatus.Processing
                )
                {
                    // ProgressInfo is [NotMapped] on BaseTask, so the executing lease task's
                    // Data is the only live instance carrying real progress; a re-deserialized
                    // snapshot would show Total=0. Both sides must still be Processing:
                    // _trackedTasks holds shallow clones whose Status is not refreshed when
                    // lease.Task.Status is mutated in place (CompleteAsync updates the job
                    // aggregate before NotifyTaskChangedAsync), so a live row can still read
                    // Processing while the step has already moved on. Pending/Failed steps are
                    // deliberately not grafted: a failed/retried step is re-deserialized fresh,
                    // and grafting its old instance would resurrect stale progress.
                    stepCopy.Data = live.Data;
                }

                if (step.Dependencies is { Count: > 0 })
                {
                    stepCopy.Dependencies = step
                        .Dependencies.Select(d => new PersistedTaskDependency
                        {
                            TaskId = d.TaskId,
                            DependsOnTaskId = d.DependsOnTaskId,
                            Condition = d.Condition,
                        })
                        .ToList();
                }

                if (step.Locks is { Count: > 0 })
                {
                    stepCopy.Locks = step
                        .Locks.Select(l => new PersistedTaskLock
                        {
                            TaskId = l.TaskId,
                            ScopeKind = l.ScopeKind,
                            ScopeId = l.ScopeId,
                            Mode = l.Mode,
                        })
                        .ToList();
                }

                tasks.Add(stepCopy);
            }

            copy.Tasks = tasks;
        }

        return copy;
    }

    /// <summary>
    ///     Shallow copy of a <see cref="PersistedTask" /> used to isolate in-memory snapshots from
    ///     EF Core tracking collisions across <see cref="ApplicationDbContext" /> scopes.
    /// </summary>
    internal static PersistedTask CloneTaskShallow(PersistedTask src) =>
        new()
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

    private static TaskCompletionSource NewSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class SemaphoreReleaser(SemaphoreSlim semaphore) : IDisposable
    {
        private SemaphoreSlim? _semaphore = semaphore;

        public void Dispose()
        {
            Interlocked.Exchange(ref _semaphore, null)?.Release();
        }
    }

    private sealed class NoOpLease : IDisposable
    {
        public static readonly NoOpLease Instance = new();

        public void Dispose() { }
    }

    internal sealed class NonRemoteWorkerException(string message)
        : InvalidOperationException(message);
}
