using System.Collections.Concurrent;

namespace MangaIngestWithUpscaling.Services.LibraryIntegrity;

public partial class LibraryIntegrityChecker
{
    private readonly IntegrityCounters _counters = new();

    /// <summary>Number of usable mutation commit epochs created for this checker instance.</summary>
    internal int MutationEpochCreateCount => _counters.ReadEpochCreate();

    /// <summary>
    /// Number of fresh original archive index loads performed for mutation epochs. In scenarios
    /// that reuse one mutation batch this is the exact epoch-load count (one per batch). It does
    /// not include cached-index republication reloads after a batch commits: those are separate
    /// and stay bounded rather than per chapter.
    /// </summary>
    internal long MutationEpochOriginalIndexLoadCount => _counters.ReadEpochIndexLoad();

    /// <summary>Number of fresh all-root filename map builds performed inside mutation epochs.</summary>
    internal long MutationEpochFilenameMapBuildCount => _counters.ReadEpochFilenameMapBuild();

    /// <summary>Number of library-wide candidate-ownership title snapshots built by this checker.</summary>
    internal long CandidateOwnershipLibrarySnapshotBuildCount =>
        _counters.ReadOwnershipSnapshotBuild();

    /// <summary>Number of row candidates evaluated by moved-original conflict detection.</summary>
    internal long MovedOriginalConflictRowEvaluationCount =>
        _counters.ReadMovedOriginalConflictRowEvaluations();

    /// <summary>
    /// Number of full library chapter-snapshot loads performed for orphan scans: the initial
    /// snapshot load plus any fail-closed full reload after the snapshot was marked dirty.
    /// </summary>
    internal long OrphanSnapshotFullReloadCount => _counters.ReadOrphanSnapshotFullReload();

    /// <summary>
    /// Number of chapter rows read into an orphan scan snapshot, across the initial load, any
    /// full reloads and targeted delta refreshes.
    /// </summary>
    internal long OrphanSnapshotRowsLoadedCount => _counters.ReadOrphanSnapshotRowsLoaded();

    /// <summary>
    /// Number of targeted chapter-key refresh queries applied to an orphan scan snapshot
    /// (fresh lookups by id, relative path or manga/file-name key plus fresh slow-path checks).
    /// </summary>
    internal long OrphanSnapshotTargetedRefreshCount =>
        _counters.ReadOrphanSnapshotTargetedRefresh();

    /// <summary>Number of recursive filename-map builds for <paramref name="root" />.</summary>
    internal int GetFilenameMapBuildCount(string root) => _counters.GetFilenameMapBuildCount(root);

    /// <summary>Per-root recursive filename-map build counts for this checker instance.</summary>
    internal IReadOnlyDictionary<string, int> FilenameMapBuildCountsByRoot =>
        _counters.ReadFilenameMapBuildCounts();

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
            _filenameMapBuildsByRoot.TryGetValue(NormalizeCounterRoot(root), out int count)
                ? count
                : 0;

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

        public long ReadOrphanSnapshotFullReload() =>
            Interlocked.Read(ref _orphanSnapshotFullReload);

        public long ReadOrphanSnapshotRowsLoaded() =>
            Interlocked.Read(ref _orphanSnapshotRowsLoaded);

        public long ReadOrphanSnapshotTargetedRefresh() =>
            Interlocked.Read(ref _orphanSnapshotTargetedRefresh);
    }
}
