using System.Collections.Concurrent;

namespace MangaIngestWithUpscaling.Services.LibraryIntegrity;

/// <summary>
/// Per-checker diagnostic counters for cache, mutation-epoch and orphan-snapshot behavior. All
/// updates are thread-safe because chapter workers run in parallel within one scan.
/// </summary>
internal sealed class IntegrityCounters
{
    private int _epochCreate;
    private long _epochIndexLoad;
    private long _epochFilenameMapBuild;
    private long _ownershipSnapshotBuild;
    private long _movedOriginalConflictRowEvaluations;
    private long _orphanSnapshotFullReload;
    private long _orphanSnapshotRowsLoaded;
    private long _orphanSnapshotTargetedRefresh;
    private readonly ConcurrentDictionary<string, int> _filenameMapBuildsByRoot = new(
        StringComparer.Ordinal
    );

    public void IncrementEpochCreate() => Interlocked.Increment(ref _epochCreate);

    public void IncrementEpochIndexLoad() => Interlocked.Increment(ref _epochIndexLoad);

    public void IncrementEpochFilenameMapBuild() =>
        Interlocked.Increment(ref _epochFilenameMapBuild);

    public void IncrementFilenameMapBuild(string root)
    {
        string key = NormalizeCounterRoot(root);
        _filenameMapBuildsByRoot.AddOrUpdate(key, 1, static (_, count) => count + 1);
    }

    public int GetFilenameMapBuildCount(string root) =>
        _filenameMapBuildsByRoot.TryGetValue(NormalizeCounterRoot(root), out int count) ? count : 0;

    public IReadOnlyDictionary<string, int> ReadFilenameMapBuildCounts() =>
        new Dictionary<string, int>(_filenameMapBuildsByRoot, StringComparer.Ordinal);

    private static string NormalizeCounterRoot(string root)
    {
        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        }
        catch
        {
            return root;
        }
    }

    public void IncrementOwnershipSnapshotBuild() =>
        Interlocked.Increment(ref _ownershipSnapshotBuild);

    public void IncrementMovedOriginalConflictRowEvaluation() =>
        Interlocked.Increment(ref _movedOriginalConflictRowEvaluations);

    public void IncrementOrphanSnapshotFullReload() =>
        Interlocked.Increment(ref _orphanSnapshotFullReload);

    public void AddOrphanSnapshotRowsLoaded(int count)
    {
        if (count > 0)
        {
            Interlocked.Add(ref _orphanSnapshotRowsLoaded, count);
        }
    }

    public void IncrementOrphanSnapshotTargetedRefresh() =>
        Interlocked.Increment(ref _orphanSnapshotTargetedRefresh);

    public int ReadEpochCreate() => Volatile.Read(ref _epochCreate);

    public long ReadEpochIndexLoad() => Interlocked.Read(ref _epochIndexLoad);

    public long ReadEpochFilenameMapBuild() => Interlocked.Read(ref _epochFilenameMapBuild);

    public long ReadOwnershipSnapshotBuild() => Interlocked.Read(ref _ownershipSnapshotBuild);

    public long ReadMovedOriginalConflictRowEvaluations() =>
        Interlocked.Read(ref _movedOriginalConflictRowEvaluations);

    public long ReadOrphanSnapshotFullReload() => Interlocked.Read(ref _orphanSnapshotFullReload);

    public long ReadOrphanSnapshotRowsLoaded() => Interlocked.Read(ref _orphanSnapshotRowsLoaded);

    public long ReadOrphanSnapshotTargetedRefresh() =>
        Interlocked.Read(ref _orphanSnapshotTargetedRefresh);
}
