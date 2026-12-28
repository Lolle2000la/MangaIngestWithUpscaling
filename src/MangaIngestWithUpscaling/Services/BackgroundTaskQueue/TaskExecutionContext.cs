using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;

namespace MangaIngestWithUpscaling.Services.BackgroundTaskQueue;

/// <summary>
///     Execution context passed to task handlers and mirrored onto the ambient async flow so
///     existing collaborators (such as <see cref="ITaskLockService" /> and
///     <see cref="DeleteMangaTask" />) can identify the currently running task without threading
///     extra parameters everywhere.
/// </summary>
public sealed class TaskExecutionScope
{
    private readonly Action<bool>? _onCancellableChanged;
    private readonly Func<
        IReadOnlyCollection<TaskLockRequest>,
        CancellationToken,
        Task<IDisposable?>
    >? _tryAcquireLease;
    private readonly Func<
        IReadOnlyCollection<TaskLockRequest>,
        CancellationToken,
        Task<IDisposable>
    >? _acquireLease;
    private int _cancellationReason;

    public TaskExecutionScope(
        int taskId,
        int? jobId = null,
        int attempt = 1,
        string? assignedWorkerId = null,
        string? stagingKey = null,
        ProgressInfo? progress = null,
        Action<bool>? onCancellableChanged = null,
        Func<
            IReadOnlyCollection<TaskLockRequest>,
            CancellationToken,
            Task<IDisposable?>
        >? tryAcquireLease = null,
        Func<
            IReadOnlyCollection<TaskLockRequest>,
            CancellationToken,
            Task<IDisposable>
        >? acquireLease = null
    )
    {
        TaskId = taskId;
        JobId = jobId;
        Attempt = attempt;
        AssignedWorkerId = assignedWorkerId;
        StagingKey = stagingKey;
        Progress = progress ?? new ProgressInfo();
        _onCancellableChanged = onCancellableChanged;
        _tryAcquireLease = tryAcquireLease;
        _acquireLease = acquireLease;
    }

    public int TaskId { get; }
    public int? JobId { get; }
    public int Attempt { get; }
    public string? AssignedWorkerId { get; }
    public string? StagingKey { get; }
    public ProgressInfo Progress { get; }

    public TaskCancellationReason CancellationReason =>
        (TaskCancellationReason)Volatile.Read(ref _cancellationReason);

    internal void SetCancellationReason(TaskCancellationReason reason) =>
        Interlocked.Exchange(ref _cancellationReason, (int)reason);

    /// <summary>
    ///     Updates the running task's cancellability gate (for example, flipping to <c>false</c>
    ///     once a rename reaches its point-of-no-return commit).
    /// </summary>
    public bool SetCancellable(bool isCancellable)
    {
        if (!isCancellable)
        {
            bool entered = Progress.TryEnterNonCancellablePhase();
            if (entered)
            {
                _onCancellableChanged?.Invoke(false);
            }

            return entered;
        }

        _onCancellableChanged?.Invoke(true);
        return true;
    }

    /// <summary>
    ///     Cooperatively attempts to acquire short-lived per-item locks during a multi-entity
    ///     sweep without stalling the whole library. Returns <c>null</c> when another task holds
    ///     a conflicting lock.
    /// </summary>
    public Task<IDisposable?> TryAcquireDynamicLeaseAsync(
        IReadOnlyCollection<TaskLockRequest> scopes,
        CancellationToken cancellationToken = default
    )
    {
        if (_tryAcquireLease is null || scopes.Count == 0)
        {
            return Task.FromResult<IDisposable?>(NoOpLease.Instance);
        }

        return _tryAcquireLease(scopes, cancellationToken);
    }

    /// <summary>
    ///     Waits until short-lived per-item locks can be acquired for this sweep step.
    /// </summary>
    public Task<IDisposable> AcquireDynamicLeaseAsync(
        IReadOnlyCollection<TaskLockRequest> scopes,
        CancellationToken cancellationToken = default
    )
    {
        if (_acquireLease is null || scopes.Count == 0)
        {
            return Task.FromResult<IDisposable>(NoOpLease.Instance);
        }

        return _acquireLease(scopes, cancellationToken);
    }

    private sealed class NoOpLease : IDisposable
    {
        public static readonly NoOpLease Instance = new();

        public void Dispose() { }
    }
}

/// <summary>
///     Ambient identity of the task whose handler is currently executing on this async flow.
/// </summary>
public static class TaskExecutionContext
{
    private static readonly AsyncLocal<TaskExecutionScope?> CurrentScopeHolder = new();

    /// <summary>The rich execution scope of the current task, or <c>null</c> outside one.</summary>
    public static TaskExecutionScope? Current => CurrentScopeHolder.Value;

    /// <summary>The id of the task being processed on this flow, or <c>null</c> outside one.</summary>
    public static int? CurrentTaskId => CurrentScopeHolder.Value?.TaskId;

    /// <summary>
    ///     Runs <paramref name="taskId" /> as the current task for the duration of the returned
    ///     scope. The previous scope is restored on disposal.
    /// </summary>
    public static IDisposable Begin(int taskId) => Begin(new TaskExecutionScope(taskId));

    /// <summary>
    ///     Runs <paramref name="scope" /> as the current execution scope for the duration of the
    ///     returned handle. The previous scope is restored on disposal.
    /// </summary>
    public static IDisposable Begin(TaskExecutionScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        TaskExecutionScope? previous = CurrentScopeHolder.Value;
        CurrentScopeHolder.Value = scope;
        return new ScopeHandle(previous);
    }

    private sealed class ScopeHandle(TaskExecutionScope? previousScope) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            CurrentScopeHolder.Value = previousScope;
        }
    }
}
