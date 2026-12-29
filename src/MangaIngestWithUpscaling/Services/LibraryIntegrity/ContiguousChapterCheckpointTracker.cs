namespace MangaIngestWithUpscaling.Services.LibraryIntegrity;

/// <summary>
///     Tracks completed chapter IDs from concurrent workers and advances a strictly contiguous
///     low-water mark so resumption never skips an unfinished lower chapter ID.
/// </summary>
internal sealed class ContiguousChapterCheckpointTracker
{
    private readonly int[] _orderedChapterIds;
    private readonly Dictionary<int, int> _indexByChapterId;
    private readonly bool[] _completed;
    private readonly object _sync = new();
    private int _nextIndex;
    private int? _lowWaterMarkChapterId;

    public ContiguousChapterCheckpointTracker(
        IReadOnlyList<int> orderedRemainingChapterIds,
        int? initialLowWaterMarkChapterId = null
    )
    {
        ArgumentNullException.ThrowIfNull(orderedRemainingChapterIds);

        _orderedChapterIds = new int[orderedRemainingChapterIds.Count];
        _indexByChapterId = new Dictionary<int, int>(orderedRemainingChapterIds.Count);
        for (int i = 0; i < orderedRemainingChapterIds.Count; i++)
        {
            int id = orderedRemainingChapterIds[i];
            if (i > 0 && id <= _orderedChapterIds[i - 1])
            {
                throw new ArgumentException(
                    "Chapter IDs must be strictly ascending.",
                    nameof(orderedRemainingChapterIds)
                );
            }

            _orderedChapterIds[i] = id;
            _indexByChapterId[id] = i;
        }

        _completed = new bool[_orderedChapterIds.Length];
        _lowWaterMarkChapterId = initialLowWaterMarkChapterId;
    }

    public int? LowWaterMarkChapterId
    {
        get
        {
            lock (_sync)
            {
                return _lowWaterMarkChapterId;
            }
        }
    }

    public bool IsComplete
    {
        get
        {
            lock (_sync)
            {
                return _nextIndex >= _orderedChapterIds.Length;
            }
        }
    }

    /// <summary>
    ///     Marks <paramref name="chapterId" /> complete and advances <see cref="LowWaterMarkChapterId" />
    ///     across every now-contiguous completed chapter.
    /// </summary>
    public int? MarkCompleted(int chapterId)
    {
        lock (_sync)
        {
            if (!_indexByChapterId.TryGetValue(chapterId, out int index) || _completed[index])
            {
                return _lowWaterMarkChapterId;
            }

            _completed[index] = true;
            while (_nextIndex < _completed.Length && _completed[_nextIndex])
            {
                _lowWaterMarkChapterId = _orderedChapterIds[_nextIndex];
                _nextIndex++;
            }

            return _lowWaterMarkChapterId;
        }
    }
}
