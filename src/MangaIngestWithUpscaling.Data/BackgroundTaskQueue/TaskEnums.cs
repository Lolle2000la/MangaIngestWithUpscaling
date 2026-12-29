namespace MangaIngestWithUpscaling.Data.BackgroundTaskQueue;

/// <summary>
///     Where a task step is allowed to execute.
/// </summary>
public enum TaskLocality
{
    /// <summary>Requires direct access to the server's local filesystem and database.</summary>
    LocalOnly = 0,

    /// <summary>Operates solely through a page-stream transport and may run locally or remotely.</summary>
    RemoteAllowed = 1,
}

/// <summary>
///     How a task step consumes capacity within its executing <c>ProcessorGroup</c>.
/// </summary>
public enum TaskSlotPolicy
{
    /// <summary>Consumes a single slot and may run alongside other light or reserved-drain steps.</summary>
    Light = 0,

    /// <summary>
    ///     Heavy multi-threaded sweep (e.g. integrity check, image filtering, ingest). Serialized
    ///     against other heavy tasks while leaving reserved light/consumer capacity available so
    ///     fast commits and spool drains cannot starve behind it.
    /// </summary>
    Heavy = 1,

    /// <summary>Consumes the entire capacity of its executing processor group.</summary>
    ExclusiveGroup = 2,
}

/// <summary>
///     How a task step interacts with the durable page spool for admission control and eviction
///     pinning.
/// </summary>
public enum SpoolRole
{
    None = 0,

    /// <summary>Adds bytes to the spool; paused when usage reaches the high-water mark.</summary>
    Producer = 1,

    /// <summary>
    ///     Consumes/publishes staged spool data; never blocked by backpressure and boosted above
    ///     the low-water mark so the spool drains promptly.
    /// </summary>
    Consumer = 2,
}

/// <summary>
///     Lock scope family for a <see cref="PersistedTaskLock" /> row.
///     <see cref="Library" />, <see cref="Manga" />, and <see cref="Chapter" /> participate in
///     ancestor-resolved hierarchical conflict checks; the remaining scopes are singleton job keys
///     that never block unrelated entities.
/// </summary>
public enum TaskLockScopeKind
{
    Library = 0,
    Manga = 1,
    Chapter = 2,
    Ingest = 3,
    Integrity = 4,
    ImageFilters = 5,
    PerceptualHashMigration = 6,
}

/// <summary>Lock compatibility mode for a <see cref="PersistedTaskLock" />.</summary>
public enum TaskLockMode
{
    Shared = 0,
    Exclusive = 1,
}

/// <summary>When a downstream DAG dependency is considered satisfied.</summary>
public enum TaskDependencyCondition
{
    OnCompleted = 0,
    OnCompletedOrSkipped = 1,
}

/// <summary>Aggregate lifecycle status of a <see cref="TaskJob" />.</summary>
public enum TaskJobStatus
{
    Pending = 0,
    Processing = 1,
    Completed = 2,
    Failed = 3,
    Canceled = 4,
}

/// <summary>
///     Well-known capability tokens advertised by workers and required by task steps.
///     Matching is a simple subset check (<c>required ⊆ worker.Capabilities</c>).
/// </summary>
public static class TaskCapabilities
{
    public const string LocalIo = "io.local";
    public const string MlUpscale = "ml.upscale";
    public const string MlSplitDetect = "ml.split-detect";

    public static string DetectorVersion(int version) => $"detector:v{version}";

    public static string UpscalerMethod(string methodName) =>
        $"upscaler:{methodName.ToLowerInvariant()}";

    public static string ModelArchitecture(string architecture) =>
        $"model:{architecture.Trim().ToLowerInvariant()}";
}
