using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.ChapterManagement;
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
    ///     then dispatches to the scheduler (or remote processor if running remotely). This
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

    // Convenience to promote multiple pending tasks to the front while preserving relative order
    Task<int> PromoteTasksAsync(
        IReadOnlyCollection<int> taskIds,
        CancellationToken cancellationToken = default
    ) => Task.FromResult(0);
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
    private readonly ILogger<TaskQueue> _logger;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly UnifiedTaskScheduler _scheduler;

    [ActivatorUtilitiesConstructor]
    public TaskQueue(
        IServiceScopeFactory scopeFactory,
        ILogger<TaskQueue> logger,
        UnifiedTaskScheduler scheduler
    )
    {
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _scheduler = scheduler ?? throw new ArgumentNullException(nameof(scheduler));
        _scheduler.TaskChanged += task => TaskEnqueuedOrChanged?.Invoke(task) ?? Task.CompletedTask;
        _scheduler.TaskRemoved += task => TaskRemoved?.Invoke(task) ?? Task.CompletedTask;
    }

    public event Func<PersistedTask, Task>? TaskEnqueuedOrChanged;
    public event Func<PersistedTask, Task>? TaskRemoved;

    public Task StartAsync(CancellationToken cancellationToken) =>
        _scheduler.EnsureStartupReconciledAsync(cancellationToken);

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public IReadOnlyList<PersistedTask> GetStandardSnapshot() => QuerySnapshot(isUpscale: false);

    public IReadOnlyList<PersistedTask> GetUpscaleSnapshot() => QuerySnapshot(isUpscale: true);

    private IReadOnlyList<PersistedTask> QuerySnapshot(bool isUpscale)
    {
        try
        {
            using IServiceScope scope = _scopeFactory.CreateScope();
            var dbContext = scope.ServiceProvider.GetService<ApplicationDbContext>();
            if (dbContext is null)
            {
                return [];
            }

            List<PersistedTask> rows = dbContext
                .PersistedTasks.AsNoTracking()
                .Where(t =>
                    t.Status == PersistedTaskStatus.Pending
                    || t.Status == PersistedTaskStatus.Processing
                )
                .OrderBy(t => t.Order)
                .ThenBy(t => t.Id)
                .ToList();
            return rows.Where(t => IsUpscaleTask(t.Data) == isUpscale).ToList();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Failed to query {QueueKind} task snapshot from database.",
                isUpscale ? "upscale" : "standard"
            );
            return [];
        }
    }

    public static bool IsUpscaleTask(BaseTask data) => TaskClassifier.IsUpscaleTask(data);

    public async Task EnqueueAsync<T>(T taskData)
        where T : BaseTask
    {
        await _scheduler.EnqueueAsync(taskData);
    }

    public Task ReorderTaskAsync(PersistedTask task, int newOrder) =>
        _scheduler.ReorderTaskAsync(task, newOrder);

    public Task MoveToFrontAsync(
        PersistedTask task,
        CancellationToken cancellationToken = default
    ) => _scheduler.MoveToFrontAsync(task, cancellationToken);

    public Task<int> PromoteTasksAsync(
        IReadOnlyCollection<int> taskIds,
        CancellationToken cancellationToken = default
    ) => _scheduler.PromoteTasksAsync(taskIds, cancellationToken);

    public async Task RemoveTaskAsync(PersistedTask task)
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

        PersistedTask? remaining = await policyDb
            .PersistedTasks.AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == task.Id);
        if (remaining is not null && !TaskLockingPolicy.CanRemove(remaining))
        {
            throw new InvalidOperationException(DescribeRemovalRefusal(remaining));
        }
    }

    public Task RemoveTasksAsync(IEnumerable<PersistedTask> tasks) =>
        _scheduler.RemoveTasksAsync(tasks);

    public Task<PendingCancelOutcome> TryCancelPendingAsync(int taskId) =>
        _scheduler.TryCancelPendingAsync(taskId);

    public async Task<RunningCancelOutcome> TryCancelRunningAsync(int taskId)
    {
        if (_scheduler.IsTaskRunning(taskId))
        {
            return await _scheduler.TryCancelRunningAsync(taskId);
        }

        using IServiceScope scope = _scopeFactory.CreateScope();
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

        DistributedUpscaleTaskProcessor? distributedProcessor =
            scope.ServiceProvider.GetService<DistributedUpscaleTaskProcessor>();
        if (distributedProcessor is not null && await distributedProcessor.CancelCurrent(row))
        {
            return RunningCancelOutcome.Requested;
        }

        return RunningCancelOutcome.NotCancellable;
    }

    public Task RetryAsync(PersistedTask task) => _scheduler.RetryAsync(task);

    public Task ReplayPendingOrFailed(CancellationToken cancellationToken = default) =>
        _scheduler.ReplayPendingOrFailedAsync(cancellationToken);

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
}
