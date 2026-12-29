using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Shared.Configuration;

namespace MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling;

/// <summary>A lock request declared by a task definition before database persistence.</summary>
public readonly record struct TaskLockRequest(
    TaskLockScopeKind ScopeKind,
    int ScopeId,
    TaskLockMode Mode = TaskLockMode.Exclusive
)
{
    public static TaskLockRequest Library(int id, TaskLockMode mode = TaskLockMode.Exclusive) =>
        new(TaskLockScopeKind.Library, id, mode);

    public static TaskLockRequest Manga(int id, TaskLockMode mode = TaskLockMode.Exclusive) =>
        new(TaskLockScopeKind.Manga, id, mode);

    public static TaskLockRequest Chapter(int id, TaskLockMode mode = TaskLockMode.Exclusive) =>
        new(TaskLockScopeKind.Chapter, id, mode);

    public static TaskLockRequest Ingest(int libraryId) =>
        new(TaskLockScopeKind.Ingest, libraryId, TaskLockMode.Exclusive);

    public static TaskLockRequest Integrity(int libraryId) =>
        new(TaskLockScopeKind.Integrity, libraryId, TaskLockMode.Exclusive);

    public static TaskLockRequest ImageFilters(int libraryId) =>
        new(TaskLockScopeKind.ImageFilters, libraryId, TaskLockMode.Exclusive);

    public static TaskLockRequest PerceptualHashMigration() =>
        new(TaskLockScopeKind.PerceptualHashMigration, 0, TaskLockMode.Exclusive);
}

/// <summary>Specification for a single step within a newly enqueued or expanded <see cref="TaskJob" />.</summary>
public sealed record NewTaskSpec(
    BaseTask Payload,
    IReadOnlyList<int>? DependsOnIndices = null,
    TaskDependencyCondition DependencyCondition = TaskDependencyCondition.OnCompletedOrSkipped,
    int? PriorityOverride = null,
    string? GroupKeyOverride = null,
    int? SortOrderOverride = null,
    string? DedupKeyOverride = null,
    DateTime? NotBeforeUtc = null,
    string? PreferredEngineIdentity = null
);

/// <summary>Why a task's execution cancellation token fired.</summary>
public enum TaskCancellationReason
{
    None = 0,
    Shutdown = 1,
    UserCancel = 2,
    Preempted = 3,
    Removed = 4,
}

/// <summary>Structured outcome returned by an <see cref="ITaskHandler" />.</summary>
public abstract record TaskOutcome
{
    private TaskOutcome() { }

    public static TaskOutcome Completed() => CompletedOutcome.Instance;

    public static TaskOutcome Skipped(string reason) => new SkippedOutcome(reason);

    public static TaskOutcome Defer(TimeSpan delay, string reason) =>
        new DeferredOutcome(delay, reason);

    public static TaskOutcome ExpandAndComplete(IReadOnlyList<NewTaskSpec> nextSteps) =>
        new ExpandOutcome(nextSteps);

    public sealed record CompletedOutcome : TaskOutcome
    {
        public static readonly CompletedOutcome Instance = new();
    }

    public sealed record SkippedOutcome(string Reason) : TaskOutcome;

    public sealed record DeferredOutcome(TimeSpan Delay, string Reason) : TaskOutcome;

    public sealed record ExpandOutcome(IReadOnlyList<NewTaskSpec> NextSteps) : TaskOutcome;
}

/// <summary>Metadata describing how a concrete task payload is routed, locked, and scheduled.</summary>
public interface ITaskDefinition
{
    Type PayloadType { get; }
    string TaskType { get; }
    TaskLocality Locality { get; }
    TaskSlotPolicy SlotPolicy { get; }
    SpoolRole SpoolRole { get; }
    bool DefaultIsCancellablePending { get; }
    bool DefaultIsCancellableRunning { get; }
    int DefaultMaxRetries { get; }

    IReadOnlyCollection<string> GetRequiredCapabilities(BaseTask payload);
    IReadOnlyCollection<TaskLockRequest> GetLocks(BaseTask payload);
    string? GetDedupKey(BaseTask payload);
    string? GetGroupKey(BaseTask payload);
}

/// <summary>Typed metadata definition for a concrete task payload.</summary>
public interface ITaskDefinition<in TPayload> : ITaskDefinition
    where TPayload : BaseTask
{
    IReadOnlyCollection<string> GetRequiredCapabilities(TPayload payload);
    IReadOnlyCollection<TaskLockRequest> GetLocks(TPayload payload);
    string? GetDedupKey(TPayload payload) => null;
    string? GetGroupKey(TPayload payload) => null;

    Type ITaskDefinition.PayloadType => typeof(TPayload);

    IReadOnlyCollection<string> ITaskDefinition.GetRequiredCapabilities(BaseTask payload) =>
        GetRequiredCapabilities((TPayload)payload);

    IReadOnlyCollection<TaskLockRequest> ITaskDefinition.GetLocks(BaseTask payload) =>
        GetLocks((TPayload)payload);

    string? ITaskDefinition.GetDedupKey(BaseTask payload) => GetDedupKey((TPayload)payload);

    string? ITaskDefinition.GetGroupKey(BaseTask payload) => GetGroupKey((TPayload)payload);
}

/// <summary>Non-generic execution interface invoked by the scheduler.</summary>
public interface ITaskHandler
{
    Type PayloadType { get; }

    Task<TaskOutcome> ExecuteAsync(
        BaseTask payload,
        TaskExecutionScope context,
        CancellationToken cancellationToken
    );
}

/// <summary>Typed, DI-injected handler for a task payload.</summary>
public interface ITaskHandler<in TPayload> : ITaskHandler
    where TPayload : BaseTask
{
    Task<TaskOutcome> ExecuteAsync(
        TPayload payload,
        TaskExecutionScope context,
        CancellationToken cancellationToken
    );

    Type ITaskHandler.PayloadType => typeof(TPayload);

    Task<TaskOutcome> ITaskHandler.ExecuteAsync(
        BaseTask payload,
        TaskExecutionScope context,
        CancellationToken cancellationToken
    ) => ExecuteAsync((TPayload)payload, context, cancellationToken);
}

/// <summary>Kind of registered execution worker.</summary>
public enum WorkerKind
{
    Local = 0,
    Remote = 1,
}

/// <summary>Registration descriptor for a local or remote execution worker.</summary>
public sealed class WorkerRegistration
{
    public required string WorkerId { get; init; }
    public required string GroupId { get; init; }
    public required WorkerKind Kind { get; init; }
    public required IReadOnlySet<string> Capabilities { get; init; }
    public int GroupCapacity { get; init; } = 1;
    public int MaxHeavyInGroup { get; init; } = 1;
    public int ReservedLightSlotsInGroup { get; init; }

    /// <summary>
    ///     Number of additional prefetch leases this worker may hold beyond its execution slots
    ///     so the next chapter can be buffered while the current one executes.
    /// </summary>
    public int PrefetchCapacity { get; init; }
    public bool ObeysQuietHours { get; init; }
    public string? EngineIdentity { get; init; }
    public TimeSpan LeaseDuration { get; init; } = TimeSpan.FromMinutes(1);
    public string? DisplayName { get; init; }
    public bool IsEphemeral { get; init; }
    public bool IsPaused { get; set; }
    public IReadOnlySet<string> DisabledCapabilities { get; set; } =
        new HashSet<string>(StringComparer.Ordinal);
    public bool ManualJobsBypassQuietHours { get; set; }
    public QuietHoursConfig? QuietHoursOverride { get; set; }
}
