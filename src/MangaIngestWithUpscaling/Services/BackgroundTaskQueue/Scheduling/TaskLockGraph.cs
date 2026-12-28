using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;

namespace MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling;

/// <summary>
///     Live ancestor chain resolved for a hierarchical entity lock scope.
/// </summary>
public readonly record struct ResolvedLockTarget(
    TaskLockScopeKind ScopeKind,
    int ScopeId,
    TaskLockMode Mode,
    int? LibraryId,
    int? MangaId,
    int? ChapterId
);

/// <summary>
///     Pure conflict logic for hierarchical entity locks (<c>Library -&gt; Manga -&gt; Chapter</c>)
///     plus non-hierarchical singleton job keys (<c>Ingest</c>, <c>Integrity</c>,
///     <c>ImageFilters</c>, <c>PerceptualHashMigration</c>).
/// </summary>
public static class TaskLockConflictRules
{
    public static bool IsHierarchical(TaskLockScopeKind kind) =>
        kind is TaskLockScopeKind.Library or TaskLockScopeKind.Manga or TaskLockScopeKind.Chapter;

    /// <summary>
    ///     Returns true when <paramref name="a" /> and <paramref name="b" /> conflict and cannot be
    ///     held simultaneously by two different tasks.
    /// </summary>
    public static bool Conflicts(ResolvedLockTarget a, ResolvedLockTarget b)
    {
        // Two shared locks never conflict.
        if (a.Mode == TaskLockMode.Shared && b.Mode == TaskLockMode.Shared)
        {
            return false;
        }

        // Singleton job keys conflict only with the exact same (ScopeKind, ScopeId).
        if (!IsHierarchical(a.ScopeKind) || !IsHierarchical(b.ScopeKind))
        {
            return a.ScopeKind == b.ScopeKind && a.ScopeId == b.ScopeId;
        }

        // Exact same entity scope.
        if (a.ScopeKind == b.ScopeKind && a.ScopeId == b.ScopeId)
        {
            return true;
        }

        // Ancestor/descendant containment.
        return IsAncestorOf(a, b) || IsAncestorOf(b, a);
    }

    private static bool IsAncestorOf(ResolvedLockTarget ancestor, ResolvedLockTarget descendant)
    {
        return ancestor.ScopeKind switch
        {
            TaskLockScopeKind.Library => descendant.LibraryId.HasValue
                && descendant.LibraryId.Value == ancestor.ScopeId,
            TaskLockScopeKind.Manga => descendant.MangaId.HasValue
                && descendant.MangaId.Value == ancestor.ScopeId
                && descendant.ScopeKind == TaskLockScopeKind.Chapter,
            _ => false,
        };
    }

    public static bool AnyConflict(
        IReadOnlyList<ResolvedLockTarget> requested,
        IReadOnlyList<ResolvedLockTarget> held
    )
    {
        for (int i = 0; i < requested.Count; i++)
        {
            ResolvedLockTarget r = requested[i];
            for (int j = 0; j < held.Count; j++)
            {
                if (Conflicts(r, held[j]))
                {
                    return true;
                }
            }
        }

        return false;
    }

    public static string DescribeConflict(
        ResolvedLockTarget requested,
        ResolvedLockTarget holder
    ) =>
        holder.ScopeKind switch
        {
            TaskLockScopeKind.Library => $"Library {holder.ScopeId}",
            TaskLockScopeKind.Manga => $"Manga {holder.ScopeId}",
            TaskLockScopeKind.Chapter => $"Chapter {holder.ScopeId}",
            TaskLockScopeKind.Ingest => $"Ingest (Library {holder.ScopeId})",
            TaskLockScopeKind.Integrity => $"Integrity check (Library {holder.ScopeId})",
            TaskLockScopeKind.ImageFilters => $"Image filters (Library {holder.ScopeId})",
            TaskLockScopeKind.PerceptualHashMigration => "Perceptual hash migration",
            _ => $"{holder.ScopeKind} {holder.ScopeId}",
        };
}

/// <summary>
///     In-memory snapshot of currently held locks (from running tasks and cooperative dynamic
///     per-item leases) plus a helper for resolving live hierarchy chains from the database.
/// </summary>
public sealed class TaskLockTable
{
    private readonly object _sync = new();
    private readonly Dictionary<int, IReadOnlyList<ResolvedLockTarget>> _taskLocks = new();
    private readonly Dictionary<Guid, IReadOnlyList<ResolvedLockTarget>> _dynamicLeases = new();

    public bool TryAcquireTaskLocks(int taskId, IReadOnlyList<ResolvedLockTarget> requested)
    {
        if (requested.Count == 0)
        {
            return true;
        }

        lock (_sync)
        {
            if (HasConflictCore(requested, excludeTaskId: taskId, excludeLeaseId: null))
            {
                return false;
            }

            _taskLocks[taskId] = requested;
            return true;
        }
    }

    public bool HasConflict(
        IReadOnlyList<ResolvedLockTarget> requested,
        int? excludeTaskId,
        out ResolvedLockTarget? firstConflictingHolder
    )
    {
        if (requested.Count == 0)
        {
            firstConflictingHolder = null;
            return false;
        }

        lock (_sync)
        {
            return HasConflictWithHolderCore(
                requested,
                excludeTaskId,
                excludeLeaseId: null,
                out firstConflictingHolder
            );
        }
    }

    public void ReleaseTaskLocks(int taskId)
    {
        lock (_sync)
        {
            _taskLocks.Remove(taskId);
        }
    }

    public IDisposable? TryAcquireDynamicLease(
        IReadOnlyList<ResolvedLockTarget> requested,
        int? ownerTaskId = null
    )
    {
        if (requested.Count == 0)
        {
            return NoOpLease.Instance;
        }

        lock (_sync)
        {
            if (HasConflictCore(requested, excludeTaskId: ownerTaskId, excludeLeaseId: null))
            {
                return null;
            }

            Guid leaseId = Guid.NewGuid();
            _dynamicLeases[leaseId] = requested;
            return new DynamicLeaseHandle(this, leaseId);
        }
    }

    public IReadOnlyList<int> FindConflictingTaskIds(IReadOnlyList<ResolvedLockTarget> requested)
    {
        if (requested.Count == 0)
        {
            return [];
        }

        lock (_sync)
        {
            var result = new List<int>();
            foreach ((int taskId, IReadOnlyList<ResolvedLockTarget> held) in _taskLocks)
            {
                if (TaskLockConflictRules.AnyConflict(requested, held))
                {
                    result.Add(taskId);
                }
            }

            return result;
        }
    }

    private void ReleaseDynamicLease(Guid leaseId)
    {
        lock (_sync)
        {
            _dynamicLeases.Remove(leaseId);
        }
    }

    private bool HasConflictCore(
        IReadOnlyList<ResolvedLockTarget> requested,
        int? excludeTaskId,
        Guid? excludeLeaseId
    ) => HasConflictWithHolderCore(requested, excludeTaskId, excludeLeaseId, out _);

    private bool HasConflictWithHolderCore(
        IReadOnlyList<ResolvedLockTarget> requested,
        int? excludeTaskId,
        Guid? excludeLeaseId,
        out ResolvedLockTarget? firstHolder
    )
    {
        foreach ((int taskId, IReadOnlyList<ResolvedLockTarget> held) in _taskLocks)
        {
            if (excludeTaskId.HasValue && taskId == excludeTaskId.Value)
            {
                continue;
            }

            for (int i = 0; i < requested.Count; i++)
            {
                for (int j = 0; j < held.Count; j++)
                {
                    if (TaskLockConflictRules.Conflicts(requested[i], held[j]))
                    {
                        firstHolder = held[j];
                        return true;
                    }
                }
            }
        }

        foreach ((Guid leaseId, IReadOnlyList<ResolvedLockTarget> held) in _dynamicLeases)
        {
            if (excludeLeaseId.HasValue && leaseId == excludeLeaseId.Value)
            {
                continue;
            }

            for (int i = 0; i < requested.Count; i++)
            {
                for (int j = 0; j < held.Count; j++)
                {
                    if (TaskLockConflictRules.Conflicts(requested[i], held[j]))
                    {
                        firstHolder = held[j];
                        return true;
                    }
                }
            }
        }

        firstHolder = null;
        return false;
    }

    private sealed class DynamicLeaseHandle(TaskLockTable table, Guid leaseId) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                table.ReleaseDynamicLease(leaseId);
            }
        }
    }

    private sealed class NoOpLease : IDisposable
    {
        public static readonly NoOpLease Instance = new();

        public void Dispose() { }
    }
}
