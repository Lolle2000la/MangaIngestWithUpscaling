namespace MangaIngestWithUpscaling.Data.BackgroundTaskQueue;

/// <summary>
///     Normalized entity/job lock declared by a <see cref="PersistedTask" />. Stores only the
///     semantic target (never cached ancestor ids, which go stale when entities move or merge);
///     the scheduler resolves live hierarchy ancestry at dispatch time.
/// </summary>
public class PersistedTaskLock
{
    public int TaskId { get; set; }
    public PersistedTask Task { get; set; } = null!;

    public TaskLockScopeKind ScopeKind { get; set; }

    /// <summary>Entity id for entity/library scopes; <c>0</c> for global singletons.</summary>
    public int ScopeId { get; set; }

    public TaskLockMode Mode { get; set; } = TaskLockMode.Exclusive;
}
