namespace MangaIngestWithUpscaling.Services.ChapterManagement;

/// <summary>
///     Seed of one active persisted <c>DeleteMangaTask</c> row, used to rebuild the in-memory
///     manga deletion markers at startup (see <see cref="IDeletionMarkerSeeder" />).
/// </summary>
public sealed record MangaDeletionTaskMarkerSeed(
    int TaskId,
    int MangaId,
    int? LibraryId = null,
    IReadOnlyCollection<int>? ChapterIds = null
);

/// <summary>
///     Read side of the in-memory deletion markers. Every method is a lock-protected O(1) lookup
///     against the derived indexes and never touches the database.
/// </summary>
public interface IDeletionMarkerQuery
{
    /// <summary>True when the manga has an active deletion marker; non-positive ids are never marked.</summary>
    bool IsMangaMarkedForDeletion(int mangaId);

    /// <summary>True when the chapter has an active deletion marker; non-positive ids are never marked.</summary>
    bool IsChapterMarkedForDeletion(int chapterId);

    /// <summary>
    ///     True when a library could be affected by an active marker: an exact library match or
    ///     any marker whose library is unknown (fail closed). Non-positive library ids are never
    ///     matched.
    /// </summary>
    bool HasActiveDeletionMarkerInLibrary(int libraryId);

    /// <summary>Snapshot of every manga id currently marked.</summary>
    IReadOnlyCollection<int> GetMarkedMangaIds();

    /// <summary>Snapshot of every chapter id currently marked.</summary>
    IReadOnlyCollection<int> GetMarkedChapterIds();

    /// <summary>True when any manga or chapter marker is active.</summary>
    bool HasAnyActiveMarker { get; }
}

/// <summary>
///     Write side of the in-memory deletion markers.
/// </summary>
public interface IDeletionMarkerManager
{
    /// <summary>
    ///     Marks (or re-marks) the manga owned by persisted task <paramref name="taskId" />. A
    ///     non-positive <paramref name="mangaId" /> is a no-op; a non-positive task id is a caller
    ///     error. Chapter ids are kept as given (non-positive ones dropped, duplicates removed)
    ///     and a non-positive library id counts as unknown.
    /// </summary>
    void MarkMangaForDeletion(
        int taskId,
        int mangaId,
        int? libraryId = null,
        IReadOnlyCollection<int>? chapterIds = null
    );

    /// <summary>Removes the marker owned by <paramref name="taskId" />; an unknown id is a no-op.</summary>
    void UnmarkMangaForDeletion(int taskId);

    /// <summary>
    ///     Replaces the task markers wholesale from <paramref name="activeTasks" /> (the persisted
    ///     rows are the source of truth at startup). Inline chapter deletion scopes are not
    ///     touched.
    /// </summary>
    void SeedMangaDeletionTasks(IEnumerable<MangaDeletionTaskMarkerSeed> activeTasks);

    /// <summary>
    ///     Marks one chapter for the duration of an inline deletion scope; disposing the returned
    ///     scope (idempotently) removes only that marker.
    /// </summary>
    IDisposable BeginChapterDeletion(int mangaId, int chapterId, int libraryId);

    /// <summary>Removes every manga and chapter marker.</summary>
    void Clear();
}

/// <summary>
///     In-memory deletion markers for the main app process.
///     <para>
///         Manga markers are derived from the presence and state of active persisted
///         <c>DeleteMangaTask</c> rows: the persisted task id is the owner key, so two concurrent
///         deletion tasks cannot clear each other's markers, and a restart re-derives every marker
///         from the rows that are still active (see <see cref="IDeletionMarkerSeeder" />).
///     </para>
///     <para>
///         Chapter markers exist only in memory for the duration of an inline chapter deletion
///         scope (<see cref="IDeletionMarkerManager.BeginChapterDeletion" />); they are never
///         persisted.
///     </para>
///     <para>
///         All reads are lock-protected, atomic O(1) lookups against derived indexes with no
///         database access. Single-process assumption: the markers live in this process only and
///         are not coordinated across multiple app replicas.
///     </para>
/// </summary>
public sealed class DeletionMarkerService : IDeletionMarkerManager, IDeletionMarkerQuery
{
    /// <summary>One active persisted DeleteMangaTask row that owns a manga marker.</summary>
    private sealed record TaskMarker(int MangaId, int? LibraryId, HashSet<int> ChapterIds);

    /// <summary>One in-memory inline chapter deletion scope.</summary>
    private sealed record ChapterMarker(int MangaId, int ChapterId, int? LibraryId);

    private readonly object _lock = new();
    private readonly Dictionary<int, TaskMarker> _taskMarkers = new();
    private readonly Dictionary<Guid, ChapterMarker> _chapterMarkers = new();

    // Derived read indexes, rebuilt under the lock on every mutation so reads stay O(1).
    private readonly HashSet<int> _markedMangaIds = [];
    private readonly HashSet<int> _markedChapterIds = [];
    private readonly HashSet<int> _markerLibraries = [];
    private bool _hasUnscopedMarker;

    /// <inheritdoc />
    public bool IsMangaMarkedForDeletion(int mangaId)
    {
        if (mangaId <= 0)
        {
            return false;
        }

        lock (_lock)
        {
            return _markedMangaIds.Contains(mangaId);
        }
    }

    /// <inheritdoc />
    public bool IsChapterMarkedForDeletion(int chapterId)
    {
        if (chapterId <= 0)
        {
            return false;
        }

        lock (_lock)
        {
            return _markedChapterIds.Contains(chapterId);
        }
    }

    /// <inheritdoc />
    public bool HasActiveDeletionMarkerInLibrary(int libraryId)
    {
        if (libraryId <= 0)
        {
            return false;
        }

        lock (_lock)
        {
            // Fail closed: a marker whose library is unknown blocks every library, because
            // "unknown" must not read as "nothing to block here".
            return _markerLibraries.Contains(libraryId) || _hasUnscopedMarker;
        }
    }

    /// <inheritdoc />
    public IReadOnlyCollection<int> GetMarkedMangaIds()
    {
        lock (_lock)
        {
            return _markedMangaIds.ToArray();
        }
    }

    /// <inheritdoc />
    public IReadOnlyCollection<int> GetMarkedChapterIds()
    {
        lock (_lock)
        {
            return _markedChapterIds.ToArray();
        }
    }

    /// <inheritdoc />
    public bool HasAnyActiveMarker
    {
        get
        {
            lock (_lock)
            {
                return _taskMarkers.Count > 0 || _chapterMarkers.Count > 0;
            }
        }
    }

    /// <inheritdoc />
    public void MarkMangaForDeletion(
        int taskId,
        int mangaId,
        int? libraryId = null,
        IReadOnlyCollection<int>? chapterIds = null
    )
    {
        // A non-positive manga id means "nothing to mark" rather than a caller error; the task id
        // is the owner key and must be positive so markers cannot collide across tasks.
        if (mangaId <= 0)
        {
            return;
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(taskId, 1);

        lock (_lock)
        {
            // Replace rather than merge: the marker belongs to this task row alone, so re-marking
            // the same row must not keep chapter ids from an earlier attempt.
            _taskMarkers[taskId] = new TaskMarker(
                mangaId,
                libraryId is > 0 ? libraryId : null,
                FilterPositiveChapterIds(chapterIds)
            );
            RebuildIndexes();
        }
    }

    /// <inheritdoc />
    public void UnmarkMangaForDeletion(int taskId)
    {
        lock (_lock)
        {
            // Rebuild only when a marker was actually removed; an unknown task id is a no-op.
            if (_taskMarkers.Remove(taskId))
            {
                RebuildIndexes();
            }
        }
    }

    /// <inheritdoc />
    public void SeedMangaDeletionTasks(IEnumerable<MangaDeletionTaskMarkerSeed> activeTasks)
    {
        // First valid seed per task id wins; the persisted rows are distinct anyway, the
        // DistinctBy only makes the replacement deterministic for duplicate seeds.
        Dictionary<int, TaskMarker> seeded = [];
        foreach (
            MangaDeletionTaskMarkerSeed seed in activeTasks
                .Where(seed => seed.MangaId > 0)
                .DistinctBy(seed => seed.TaskId)
        )
        {
            seeded[seed.TaskId] = new TaskMarker(
                seed.MangaId,
                seed.LibraryId is > 0 ? seed.LibraryId : null,
                FilterPositiveChapterIds(seed.ChapterIds)
            );
        }

        lock (_lock)
        {
            // Replace the task markers wholesale — the persisted rows are the source of truth at
            // startup — and leave the process-local chapter scopes untouched.
            _taskMarkers.Clear();
            foreach ((int taskId, TaskMarker marker) in seeded)
            {
                _taskMarkers.Add(taskId, marker);
            }

            RebuildIndexes();
        }
    }

    /// <inheritdoc />
    public IDisposable BeginChapterDeletion(int mangaId, int chapterId, int libraryId)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(mangaId, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(chapterId, 1);

        Guid key = Guid.NewGuid();
        lock (_lock)
        {
            _chapterMarkers.Add(
                key,
                new ChapterMarker(mangaId, chapterId, libraryId is > 0 ? libraryId : null)
            );
            RebuildIndexes();
        }

        return new ChapterDeletionScope(this, key);
    }

    /// <inheritdoc />
    public void Clear()
    {
        lock (_lock)
        {
            _taskMarkers.Clear();
            _chapterMarkers.Clear();
            RebuildIndexes();
        }
    }

    private void RemoveChapterMarker(Guid key)
    {
        lock (_lock)
        {
            if (_chapterMarkers.Remove(key))
            {
                RebuildIndexes();
            }
        }
    }

    private static HashSet<int> FilterPositiveChapterIds(IReadOnlyCollection<int>? chapterIds)
    {
        HashSet<int> filtered = [];
        if (chapterIds is not null)
        {
            foreach (int chapterId in chapterIds)
            {
                if (chapterId > 0)
                {
                    filtered.Add(chapterId);
                }
            }
        }

        return filtered;
    }

    // Must be called under the lock.
    private void RebuildIndexes()
    {
        _markedMangaIds.Clear();
        _markedChapterIds.Clear();
        _markerLibraries.Clear();
        _hasUnscopedMarker = false;

        foreach (TaskMarker marker in _taskMarkers.Values)
        {
            _markedMangaIds.Add(marker.MangaId);
            foreach (int chapterId in marker.ChapterIds)
            {
                _markedChapterIds.Add(chapterId);
            }

            RecordLibrary(marker.LibraryId);
        }

        foreach (ChapterMarker marker in _chapterMarkers.Values)
        {
            if (marker.MangaId > 0)
            {
                _markedMangaIds.Add(marker.MangaId);
            }

            _markedChapterIds.Add(marker.ChapterId);
            RecordLibrary(marker.LibraryId);
        }
    }

    // A marker without a positive library id blocks every library (fail closed).
    private void RecordLibrary(int? libraryId)
    {
        if (libraryId is > 0)
        {
            _markerLibraries.Add(libraryId.Value);
        }
        else
        {
            _hasUnscopedMarker = true;
        }
    }

    /// <summary>Removes its chapter marker exactly once, even when disposed twice.</summary>
    private sealed class ChapterDeletionScope(DeletionMarkerService markers, Guid key) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                markers.RemoveChapterMarker(key);
            }
        }
    }
}
