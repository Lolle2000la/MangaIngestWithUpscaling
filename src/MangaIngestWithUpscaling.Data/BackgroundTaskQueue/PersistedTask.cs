using System.ComponentModel.DataAnnotations.Schema;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;

namespace MangaIngestWithUpscaling.Data.BackgroundTaskQueue;

public class PersistedTask
{
    public int Id { get; set; }

    /// <summary>
    ///     Owning <see cref="TaskJob" /> id. Nullable so direct unit-test inserts without a job
    ///     remain valid; the scheduler always attaches a job on enqueue.
    /// </summary>
    public int? JobId { get; set; }
    public TaskJob? Job { get; set; }

    /// <summary>Concrete payload type discriminator (matches JSON <c>$type</c>).</summary>
    public string TaskType { get; set; } = string.Empty;

    public BaseTask Data { get; set; } = null!;

    public TaskLocality Locality { get; set; } = TaskLocality.LocalOnly;

    /// <summary>Capability tokens required on the executing worker.</summary>
    public List<string> RequiredCapabilities { get; set; } = [];

    /// <summary>
    ///     Optional engine identity preferred when resuming a spool-backed ML step so already
    ///     spooled pages can be adopted instead of restarting the chapter.
    /// </summary>
    public string? PreferredEngineIdentity { get; set; }

    public TaskSlotPolicy SlotPolicy { get; set; } = TaskSlotPolicy.Light;

    public SpoolRole SpoolRole { get; set; } = SpoolRole.None;

    /// <summary>
    ///     Optional deduplication key. When set, active duplicates (Pending/Processing) are skipped
    ///     by dedup-aware enqueue paths without JSON SQL queries.
    /// </summary>
    public string? DedupKey { get; set; }

    public PersistedTaskStatus Status { get; set; } = PersistedTaskStatus.Pending;

    /// <summary>Higher values dispatch first (e.g. RunNow = 100, Normal = 0, Maintenance = -10).</summary>
    public int Priority { get; set; }

    /// <summary>
    ///     Optional ordering group (e.g. <c>manga:42</c>) used with <see cref="SortOrder" /> to
    ///     preserve natural chapter order without shifting unrelated rows in the database.
    /// </summary>
    public string? GroupKey { get; set; }

    public int SortOrder { get; set; }

    /// <summary>Optional earliest UTC timestamp at which the scheduler may dispatch this task.</summary>
    public DateTime? NotBeforeUtc { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public int RetryCount { get; set; }
    public DateTime? StartedAt { get; set; }
    public DateTime? ProcessedAt { get; set; }
    public int Order { get; set; }

    public string? AssignedWorkerId { get; set; }
    public int Attempt { get; set; }
    public DateTime? LastHeartbeatUtc { get; set; }
    public DateTime? LeaseExpiresAtUtc { get; set; }

    /// <summary>
    ///     Whether this task currently accepts cancellation requests (initialized from the task
    ///     definition and updated when a handler enters a non-cancellable phase).
    /// </summary>
    public bool IsCancellable { get; set; } = true;

    /// <summary>Short sanitized failure or skip summary persisted for the UI.</summary>
    public string? ErrorSummary { get; set; }

    public ICollection<PersistedTaskLock> Locks { get; set; } = new List<PersistedTaskLock>();
    public ICollection<PersistedTaskDependency> Dependencies { get; set; } =
        new List<PersistedTaskDependency>();

    /// <summary>
    /// The last time the task was kept alive.
    /// Kept in memory for high-frequency remote heartbeat tracking between DB flushes.
    /// </summary>
    [NotMapped]
    public DateTime LastKeepAlive { get; set; } = DateTime.UtcNow;

    /// <summary>
    ///     Human-readable reason this pending task is currently waiting (e.g. lock contention or
    ///     spool high-water backpressure). Populated in memory by the scheduler for the UI.
    /// </summary>
    [NotMapped]
    public string? WaitingReason { get; set; }

    /// <summary>True when this task is currently executing on a remote worker.</summary>
    [NotMapped]
    public bool IsRemote { get; set; }

    // override object.Equals
    public override bool Equals(object? obj)
    {
        if (obj is not null and PersistedTask task)
        {
            return GetHashCode() == task.GetHashCode();
        }

        return false;
    }

    // override object.GetHashCode
    public override int GetHashCode()
    {
        return HashCode.Combine(
            Id,
            Status,
            CreatedAt,
            ProcessedAt,
            RetryCount,
            AssignedWorkerId,
            IsCancellable
        );
    }

    /// <summary>
    /// Gets the sort priority for the task status.
    /// Lower values appear first in the UI.
    /// </summary>
    public int GetStatusSortPriority()
    {
        return Status switch
        {
            PersistedTaskStatus.Completed
            or PersistedTaskStatus.Skipped
            or PersistedTaskStatus.Canceled
            or PersistedTaskStatus.Failed => 0,
            PersistedTaskStatus.Processing => 1,
            PersistedTaskStatus.Pending => 2,
            _ => 3,
        };
    }
}
