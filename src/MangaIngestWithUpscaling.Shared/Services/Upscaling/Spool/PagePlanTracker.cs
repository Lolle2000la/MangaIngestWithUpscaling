using System.Diagnostics.CodeAnalysis;

namespace MangaIngestWithUpscaling.Shared.Services.Upscaling.Spool;

/// <summary>
///     Shared planning state for one chapter or lookahead window: the page plan entries, the
///     execution order from <see cref="PageGroupingPlanner" />, the processed set, and the observed
///     session lookup with observed-key replanning. The local whole-CBZ engine feeds observed session
///     feedback into it; the streamed worker uses the same state for its per-window plan.
/// </summary>
/// <typeparam name="TObserved">
///     The engine's observed-session value (the local engine stores its resolved model/variant; a
///     planner without observed feedback can use any placeholder type).
/// </typeparam>
public sealed class PagePlanTracker<TObserved>
{
    private readonly Dictionary<int, PagePlanEntry> _entries;
    private readonly HashSet<int> _processed = [];
    private readonly Dictionary<PagePlanKey, TObserved> _observedByKey = [];
    private readonly bool _groupingEnabled;
    private IReadOnlyList<int> _order;

    public PagePlanTracker(IEnumerable<PagePlanEntry> entries, bool groupingEnabled)
    {
        _entries = entries.ToDictionary(entry => entry.PageIndex);
        _groupingEnabled = groupingEnabled;
        _order = PageGroupingPlanner.Plan(CurrentEntries(), groupingEnabled);
    }

    /// <summary>The current execution order (updated by observed-key replanning).</summary>
    public IReadOnlyList<int> Order => _order;

    /// <summary>The page indexes in the plan, ascending.</summary>
    public IReadOnlyList<int> PageIndexes => _entries.Keys.Order().ToList();

    /// <summary>All entries in original page-index order.</summary>
    public IReadOnlyList<PagePlanEntry> CurrentEntries() =>
        _entries.Values.OrderBy(entry => entry.PageIndex).ToList();

    /// <summary>Looks up a page's current entry.</summary>
    public bool TryGetEntry(int pageIndex, [MaybeNullWhen(false)] out PagePlanEntry entry) =>
        _entries.TryGetValue(pageIndex, out entry);

    /// <summary>The current entry for a planned page index.</summary>
    public PagePlanEntry GetEntry(int pageIndex) => _entries[pageIndex];

    /// <summary>Marks a page as executed, so it is skipped by ordering helpers and remaining sets.</summary>
    public void MarkProcessed(int pageIndex) => _processed.Add(pageIndex);

    /// <summary>True when the page has been executed.</summary>
    public bool IsProcessed(int pageIndex) => _processed.Contains(pageIndex);

    /// <summary>
    ///     The next planned page that has not been executed yet, or null when every planned page is
    ///     done.
    /// </summary>
    public int? NextUpcomingIndex()
    {
        foreach (int candidate in _order)
        {
            if (!_processed.Contains(candidate) && _entries.ContainsKey(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    /// <summary>Looks up the observed session recorded for a plan key (planned or observed).</summary>
    public bool TryGetObserved(PagePlanKey key, [MaybeNullWhen(false)] out TObserved observed) =>
        _observedByKey.TryGetValue(key, out observed);

    /// <summary>
    ///     Records that <paramref name="pageIndex" /> resolved to <paramref name="observedKey" /> and
    ///     updates its entry. When the observed model contradicts a provisional hint, every other entry
    ///     still carrying the predicted key is corrected to the observed key and, with grouping enabled,
    ///     the remaining (unprocessed) pages are replanned; the already-executed prefix is untouched.
    /// </summary>
    /// <returns>True when a provisional model-hint mismatch was corrected.</returns>
    public bool UpdateObserved(int pageIndex, PagePlanKey observedKey, TObserved observed)
    {
        PagePlanEntry plannedEntry = _entries[pageIndex];
        PagePlanKey predictedKey = plannedEntry.Key;
        _observedByKey[predictedKey] = observed;
        _observedByKey[observedKey] = observed;
        _entries[pageIndex] = plannedEntry with { Key = observedKey };

        bool meaningfulMismatch =
            predictedKey.ModelHint is not null
            && !string.Equals(
                predictedKey.ModelHint,
                observedKey.ModelHint,
                StringComparison.Ordinal
            );
        if (!meaningfulMismatch)
        {
            return false;
        }

        foreach (int otherIndex in _entries.Keys.ToList())
        {
            if (otherIndex == pageIndex)
            {
                continue;
            }

            PagePlanEntry other = _entries[otherIndex];
            if (other.Key == predictedKey)
            {
                _entries[otherIndex] = other with { Key = observedKey };
            }
        }

        if (!_groupingEnabled)
        {
            return true;
        }

        List<int> remaining = _entries
            .Keys.Where(index => !_processed.Contains(index) && index != pageIndex)
            .ToList();
        if (remaining.Count > 0)
        {
            _order = PageGroupingPlanner.Replan(
                CurrentEntries(),
                remaining,
                pageIndex,
                observedKey,
                groupingEnabled: true
            );
        }

        return true;
    }
}
