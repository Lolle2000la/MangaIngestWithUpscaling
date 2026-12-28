using System.Collections.Concurrent;
using MangaIngestWithUpscaling.Shared.Services.Upscaling.Spool;

namespace MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling;

/// <summary>Spool pressure band driving producer backpressure and consumer priority boost.</summary>
public enum SpoolPressureLevel
{
    Normal = 0,
    LowWater = 1,
    HighWater = 2,
}

/// <summary>
///     Tracks job-pinned staging keys (protecting unlocked attempts between DAG steps from
///     soft-limit LRU eviction) and exposes hysteresis-based spool admission control.
/// </summary>
public sealed class SpoolAdmissionController
{
    public const double DefaultLowWaterRatio = 0.75;
    public const double DefaultHighWaterRatio = 0.90;

    private readonly ConcurrentDictionary<string, byte> _pinnedStagingKeys = new(
        StringComparer.Ordinal
    );
    private readonly ConcurrentDictionary<string, byte> _pinnedDirectoryNames = new(
        StringComparer.Ordinal
    );
    private readonly Func<long> _currentBytesProvider;
    private readonly Func<long> _softLimitBytesProvider;
    private int _pressureState;

    public SpoolAdmissionController(
        Func<long> currentBytesProvider,
        Func<long> softLimitBytesProvider,
        double lowWaterRatio = DefaultLowWaterRatio,
        double highWaterRatio = DefaultHighWaterRatio
    )
    {
        _currentBytesProvider = currentBytesProvider;
        _softLimitBytesProvider = softLimitBytesProvider;
        LowWaterRatio = Math.Clamp(lowWaterRatio, 0.1, 0.99);
        HighWaterRatio = Math.Clamp(highWaterRatio, LowWaterRatio, 1.0);
    }

    public double LowWaterRatio { get; }
    public double HighWaterRatio { get; }

    public void Pin(string? stagingKey)
    {
        if (!string.IsNullOrWhiteSpace(stagingKey))
        {
            _pinnedStagingKeys[stagingKey] = 0;
            _pinnedDirectoryNames[PageSpoolStore.GetSanitizedTaskKey(stagingKey)] = 0;
        }
    }

    public void Unpin(string? stagingKey)
    {
        if (!string.IsNullOrWhiteSpace(stagingKey))
        {
            _pinnedStagingKeys.TryRemove(stagingKey, out _);
            _pinnedDirectoryNames.TryRemove(PageSpoolStore.GetSanitizedTaskKey(stagingKey), out _);
        }
    }

    public void ReplacePinnedKeys(IEnumerable<string> activeStagingKeys)
    {
        var keep = new HashSet<string>(
            activeStagingKeys.Where(k => !string.IsNullOrWhiteSpace(k)),
            StringComparer.Ordinal
        );
        var keepDirs = keep.Select(PageSpoolStore.GetSanitizedTaskKey)
            .ToHashSet(StringComparer.Ordinal);

        foreach (string key in keep)
        {
            _pinnedStagingKeys[key] = 0;
        }

        foreach (string dir in keepDirs)
        {
            _pinnedDirectoryNames[dir] = 0;
        }

        foreach (string existing in _pinnedStagingKeys.Keys.ToList())
        {
            if (!keep.Contains(existing))
            {
                _pinnedStagingKeys.TryRemove(existing, out _);
            }
        }

        foreach (string existingDir in _pinnedDirectoryNames.Keys.ToList())
        {
            if (!keepDirs.Contains(existingDir))
            {
                _pinnedDirectoryNames.TryRemove(existingDir, out _);
            }
        }
    }

    /// <summary>
    ///     Returns true when <paramref name="taskKey" /> (raw or sanitized directory name) belongs
    ///     to a pinned non-terminal job and must not be evicted by <see cref="PageSpoolStore.Sweep" />.
    /// </summary>
    public bool IsTaskKeyPinned(string taskKey)
    {
        if (string.IsNullOrWhiteSpace(taskKey))
        {
            return false;
        }

        return _pinnedStagingKeys.ContainsKey(taskKey)
            || _pinnedDirectoryNames.ContainsKey(taskKey);
    }

    public SpoolPressureLevel GetPressureLevel()
    {
        long limit = _softLimitBytesProvider();
        if (limit <= 0)
        {
            Interlocked.Exchange(ref _pressureState, (int)SpoolPressureLevel.Normal);
            return SpoolPressureLevel.Normal;
        }

        long bytes = _currentBytesProvider();
        double ratio = (double)bytes / limit;
        var current = (SpoolPressureLevel)Volatile.Read(ref _pressureState);

        SpoolPressureLevel next = current switch
        {
            SpoolPressureLevel.HighWater when ratio > LowWaterRatio => SpoolPressureLevel.HighWater,
            SpoolPressureLevel.HighWater => SpoolPressureLevel.Normal,
            _ when ratio >= HighWaterRatio => SpoolPressureLevel.HighWater,
            _ when ratio >= LowWaterRatio => SpoolPressureLevel.LowWater,
            _ => SpoolPressureLevel.Normal,
        };

        if (next != current)
        {
            Interlocked.Exchange(ref _pressureState, (int)next);
        }

        return next;
    }

    /// <summary>
    ///     Whether a spool-producing step may be dispatched right now. Resumed attempts (those
    ///     that already have staged bytes in the spool) are allowed to finish even at high-water
    ///     so they release their space rather than stalling indefinitely.
    /// </summary>
    public bool CanDispatchProducer(bool isResumingExistingAttempt)
    {
        if (isResumingExistingAttempt)
        {
            return true;
        }

        return GetPressureLevel() != SpoolPressureLevel.HighWater;
    }

    /// <summary>Whether spool-consuming steps should receive a priority boost right now.</summary>
    public bool ShouldBoostConsumers() => GetPressureLevel() != SpoolPressureLevel.Normal;
}
