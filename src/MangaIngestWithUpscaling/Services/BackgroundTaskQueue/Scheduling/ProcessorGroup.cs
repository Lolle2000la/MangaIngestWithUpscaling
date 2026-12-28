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
    private readonly Dictionary<int, TaskSlotPolicy> _activeAllocations = new();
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

    public bool CanAcquire(TaskSlotPolicy policy, SpoolRole spoolRole)
    {
        if (_exclusiveActive)
        {
            return false;
        }

        switch (policy)
        {
            case TaskSlotPolicy.ExclusiveGroup:
                return _activeAllocations.Count == 0;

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

    public bool TryAcquire(int taskId, TaskSlotPolicy policy, SpoolRole spoolRole)
    {
        if (!CanAcquire(policy, spoolRole))
        {
            return false;
        }

        _activeAllocations[taskId] = policy;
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

        return true;
    }

    public void Release(int taskId)
    {
        if (!_activeAllocations.Remove(taskId, out TaskSlotPolicy policy))
        {
            return;
        }

        switch (policy)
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
    }
}
