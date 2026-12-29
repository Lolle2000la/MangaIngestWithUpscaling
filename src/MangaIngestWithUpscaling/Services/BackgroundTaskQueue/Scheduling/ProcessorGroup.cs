using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;

namespace MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling;

/// <summary>
///     Tracks weighted execution capacity within one host/device group (for example
///     <c>server-local</c>, <c>local-gpu-0</c>, or <c>remote:&lt;worker&gt;</c>).
///     Heavy tasks serialize up to <see cref="MaxHeavy" /> while leaving at least
///     <see cref="ReservedLightSlots" /> free so light commits and spool consumers never starve
///     behind long-running sweeps.
/// </summary>
public sealed class ProcessorGroupState
{
    private sealed record ActiveAllocation(TaskSlotPolicy Policy, string? WorkerId);

    private sealed record PrefetchAllocation(
        int TaskId,
        string WorkerId,
        TaskSlotPolicy Policy,
        SpoolRole SpoolRole
    );

    private readonly Dictionary<int, ActiveAllocation> _activeAllocations = new();
    private readonly List<PrefetchAllocation> _prefetchAllocations = [];
    private int _usedSlots;
    private int _activeHeavy;
    private bool _exclusiveActive;

    public ProcessorGroupState(
        string groupId,
        int capacity,
        int maxHeavy = 1,
        int reservedLightSlots = 0
    )
    {
        GroupId = groupId;
        Capacity = Math.Max(1, capacity);
        MaxHeavy = Math.Clamp(maxHeavy, 1, Capacity);
        // Only reserve drain slots when the group actually has more than 1 slot.
        ReservedLightSlots = Capacity > 1 ? Math.Clamp(reservedLightSlots, 0, Capacity - 1) : 0;
    }

    public string GroupId { get; }
    public int Capacity { get; }
    public int MaxHeavy { get; }
    public int ReservedLightSlots { get; }

    public int UsedSlots => _usedSlots;
    public int ActiveHeavy => _activeHeavy;
    public bool ExclusiveActive => _exclusiveActive;
    public int PrefetchUsedSlots => _prefetchAllocations.Count;

    public int GetPrefetchCountForWorker(string workerId)
    {
        int count = 0;
        foreach (PrefetchAllocation entry in _prefetchAllocations)
        {
            if (string.Equals(entry.WorkerId, workerId, StringComparison.Ordinal))
            {
                count++;
            }
        }

        return count;
    }

    public bool IsPrefetchAllocation(int taskId) =>
        _prefetchAllocations.Any(p => p.TaskId == taskId);

    private bool HasActiveAllocationForWorker(string workerId)
    {
        foreach (ActiveAllocation entry in _activeAllocations.Values)
        {
            if (string.Equals(entry.WorkerId, workerId, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    public bool CanAcquire(TaskSlotPolicy policy, SpoolRole spoolRole)
    {
        if (_exclusiveActive)
        {
            return false;
        }

        switch (policy)
        {
            case TaskSlotPolicy.ExclusiveGroup:
                return _activeAllocations.Count == 0 && _prefetchAllocations.Count == 0;

            case TaskSlotPolicy.Heavy:
                if (_activeHeavy >= MaxHeavy)
                {
                    return false;
                }

                // Heavy work may never eat into the reserved light/drain headroom.
                int availableForHeavy = Capacity - ReservedLightSlots - _usedSlots;
                return availableForHeavy >= 1;

            case TaskSlotPolicy.Light:
            default:
                // Consumers and light tasks can use the full Capacity, including reserved slots.
                _ = spoolRole;
                return _usedSlots < Capacity;
        }
    }

    public bool TryAcquire(
        int taskId,
        TaskSlotPolicy policy,
        SpoolRole spoolRole,
        string? workerId = null
    )
    {
        if (!CanAcquire(policy, spoolRole))
        {
            return false;
        }

        RecordActiveAllocation(taskId, policy, workerId);
        return true;
    }

    /// <summary>
    ///     Acquires a prefetch lease for <paramref name="workerId" /> without consuming an execution
    ///     slot. Refused unless <paramref name="workerId" /> already holds an active allocation in
    ///     this group, when exclusive work is active, when the candidate requires exclusive access,
    ///     or when the worker already holds <paramref name="prefetchCapacity" /> prefetch leases.
    /// </summary>
    public bool TryAcquirePrefetch(
        int taskId,
        string workerId,
        int prefetchCapacity,
        TaskSlotPolicy policy,
        SpoolRole spoolRole
    )
    {
        if (
            prefetchCapacity <= 0
            || _exclusiveActive
            || policy == TaskSlotPolicy.ExclusiveGroup
            || _activeAllocations.ContainsKey(taskId)
            || _prefetchAllocations.Any(p => p.TaskId == taskId)
            || !HasActiveAllocationForWorker(workerId)
        )
        {
            return false;
        }

        if (GetPrefetchCountForWorker(workerId) >= prefetchCapacity)
        {
            return false;
        }

        _prefetchAllocations.Add(new PrefetchAllocation(taskId, workerId, policy, spoolRole));
        return true;
    }

    /// <summary>
    ///     Releases an active execution slot or prefetch allocation for <paramref name="taskId" />.
    ///     When an active slot is released, eligible prefetch allocations belonging to the
    ///     releasing worker are promoted first in FIFO order, followed by any other eligible
    ///     prefetch allocations in FIFO order.
    /// </summary>
    public IReadOnlyList<int> Release(int taskId)
    {
        if (!_activeAllocations.Remove(taskId, out ActiveAllocation? active))
        {
            int prefetchIdx = _prefetchAllocations.FindIndex(p => p.TaskId == taskId);
            if (prefetchIdx >= 0)
            {
                _prefetchAllocations.RemoveAt(prefetchIdx);
            }

            return [];
        }

        switch (active.Policy)
        {
            case TaskSlotPolicy.ExclusiveGroup:
                _exclusiveActive = false;
                _usedSlots = 0;
                break;
            case TaskSlotPolicy.Heavy:
                _activeHeavy = Math.Max(0, _activeHeavy - 1);
                _usedSlots = Math.Max(0, _usedSlots - 1);
                break;
            case TaskSlotPolicy.Light:
            default:
                _usedSlots = Math.Max(0, _usedSlots - 1);
                break;
        }

        return PromoteEligiblePrefetches(active.WorkerId);
    }

    private void RecordActiveAllocation(int taskId, TaskSlotPolicy policy, string? workerId)
    {
        _activeAllocations[taskId] = new ActiveAllocation(policy, workerId);
        switch (policy)
        {
            case TaskSlotPolicy.ExclusiveGroup:
                _exclusiveActive = true;
                _usedSlots = Capacity;
                break;
            case TaskSlotPolicy.Heavy:
                _activeHeavy++;
                _usedSlots++;
                break;
            case TaskSlotPolicy.Light:
            default:
                _usedSlots++;
                break;
        }
    }

    private List<int> PromoteEligiblePrefetches(string? releasingWorkerId)
    {
        if (_prefetchAllocations.Count == 0)
        {
            return [];
        }

        List<int>? promoted = null;
        if (!string.IsNullOrEmpty(releasingWorkerId))
        {
            PromoteMatching(releasingWorkerId, matchReleasingWorker: true, ref promoted);
        }

        PromoteMatching(releasingWorkerId, matchReleasingWorker: false, ref promoted);
        return promoted ?? [];
    }

    private void PromoteMatching(
        string? releasingWorkerId,
        bool matchReleasingWorker,
        ref List<int>? promoted
    )
    {
        for (int i = 0; i < _prefetchAllocations.Count; )
        {
            PrefetchAllocation entry = _prefetchAllocations[i];
            bool isSameWorker = string.Equals(
                entry.WorkerId,
                releasingWorkerId,
                StringComparison.Ordinal
            );
            if (isSameWorker != matchReleasingWorker)
            {
                i++;
                continue;
            }

            if (CanAcquire(entry.Policy, entry.SpoolRole))
            {
                _prefetchAllocations.RemoveAt(i);
                RecordActiveAllocation(entry.TaskId, entry.Policy, entry.WorkerId);
                promoted ??= [];
                promoted.Add(entry.TaskId);
            }
            else
            {
                i++;
            }
        }
    }
}
