namespace MangaIngestWithUpscaling.Shared.Services.Upscaling.Spool;

/// <summary>
///     The lifecycle state of a semi-durable page-spool attempt, persisted in the attempt's
///     <c>STATE</c> file so a later process (or a restarted chapter) can tell what the attempt is.
/// </summary>
public enum PageSpoolState
{
    /// <summary>The attempt is open and accepting pages.</summary>
    Active,

    /// <summary>The owning process died or shut down mid-attempt; pages may be adopted.</summary>
    Interrupted,

    /// <summary>Every manifest page is committed; the attempt awaits assembly/publication.</summary>
    Committed,

    /// <summary>The assembled CBZ was published; the attempt is done.</summary>
    Published,

    /// <summary>Superseded by a newer attempt for the same task key; kept for cleanup only.</summary>
    Abandoned,

    /// <summary>Unusable (corrupt or newer-schema manifest); quarantined, never adopted.</summary>
    Quarantined,
}

/// <summary>Outcome of committing one spooled page.</summary>
public enum PageSpoolCommitResult
{
    /// <summary>The page was moved into place and recorded in the journal.</summary>
    Committed,

    /// <summary>
    ///     The page was already committed with byte-identical content; the temp file carries no new
    ///     bytes and the caller may delete it.
    /// </summary>
    Duplicate,

    /// <summary>Committing the page would exceed the per-task byte budget.</summary>
    OverBudget,

    /// <summary>
    ///     The page no longer belongs to this attempt (stale temp, descriptor mismatch, or the
    ///     attempt was closed); the page was dropped.
    /// </summary>
    IdentityMismatch,

    /// <summary>The attempt is closed or not active; the page was dropped.</summary>
    AttemptClosed,

    /// <summary>The spool is at capacity and stopped admitting work.</summary>
    CapacityExceeded,
}

/// <summary>Base type for the page-spool failure modes that callers can reason about by type.</summary>
public class PageSpoolException : IOException
{
    public PageSpoolException(string message)
        : base(message) { }

    public PageSpoolException(string message, Exception inner)
        : base(message, inner) { }
}

/// <summary>
///     Another owner (process or store instance) holds a lock this operation needs. Never delete or
///     quarantine the contender: it is busy, not broken.
/// </summary>
public sealed class PageSpoolContentionException : PageSpoolException
{
    public PageSpoolContentionException(string message)
        : base(message) { }
}

/// <summary>
///     The spool is over its soft limit and every remaining attempt is active, so no new work is
///     admitted until a sweep can reclaim idle attempts.
/// </summary>
public sealed class PageSpoolCapacityException : PageSpoolException
{
    public PageSpoolCapacityException(string message)
        : base(message) { }
}

/// <summary>One page of a spooled task, in source-archive order.</summary>
/// <param name="Index">Zero-based page index within the task.</param>
/// <param name="SourceName">The page's name in the source archive.</param>
/// <param name="OutputName">The name the page gets in the assembled CBZ.</param>
public sealed record PageSpoolPageDescriptor(int Index, string SourceName, string OutputName);

/// <summary>
///     What a caller wants from <see cref="PageSpoolStore.OpenOrAdopt"/>: the task's identity
///     (content, engine, pipeline, source and destination fingerprints), the page descriptors it
///     expects, and the per-task byte budget. An existing attempt is only adopted when every one of
///     those matches; anything else gets a fresh attempt beside the old one.
/// </summary>
public sealed record PageSpoolOpenRequest(
    string TaskKey,
    int? TaskId,
    string Identity,
    string EngineIdentity,
    string PipelineFingerprint,
    string SourceFingerprint,
    string? DestinationIdentity,
    IReadOnlyList<PageSpoolPageDescriptor> Pages,
    long MaxTaskBytes,
    string? SourcePath = null
);
