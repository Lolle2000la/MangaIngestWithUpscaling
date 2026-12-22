namespace MangaIngestWithUpscaling.Shared.Services.Upscaling.Spool;

/// <summary>
///     What is known about a source page before it is upscaled: its pixel shape, whether it is
///     grayscale, and whether that determination is confident. Unknown or low-confidence metadata
///     must not be grouped with anything — a wrong group key would batch pages that cannot share a
///     session — so such pages stay singletons.
/// </summary>
/// <param name="Width">Pixel width.</param>
/// <param name="Height">Pixel height.</param>
/// <param name="IsGrayscale">Null when the determination is unknown.</param>
/// <param name="HasConfidence">False when the metadata came from a cheap heuristic.</param>
public sealed record PageImageMetadata(
    int Width,
    int Height,
    bool? IsGrayscale,
    bool HasConfidence = true
);

/// <summary>
///     The full session-shaping key of a page: pages that agree on every field can share one
///     upscaling session (same model, shape, scale, colour mode, output format and precision), so
///     the planner batches them to avoid rebuilding sessions per page.
/// </summary>
public readonly record struct PagePlanKey(
    string? ModelHint,
    int Width,
    int Height,
    int Scale,
    bool? IsGrayscale,
    string Format,
    bool IsFp16,
    string Backend
);

/// <summary>One page's planned execution unit.</summary>
/// <param name="PageIndex">Zero-based page index.</param>
/// <param name="Key">The session-shaping key this page currently resolves to.</param>
/// <param name="LowConfidence">True when the page's metadata is not trustworthy enough to group.</param>
public sealed record PagePlanEntry(int PageIndex, PagePlanKey Key, bool LowConfidence);

/// <summary>
///     Decides the order pages execute in so pages that can share an upscaling session run
///     contiguously, without reordering pages whose grouping is unknown or untrustworthy.
/// </summary>
public static class PageGroupingPlanner
{
    /// <summary>
    ///     Plans the execution order for <paramref name="entries"/>. With grouping disabled (or no
    ///     entries) the original index order is returned unchanged. Otherwise confident entries are
    ///     batched by <see cref="PagePlanKey"/>: each group starts at the original position of its
    ///     first occurrence, and members keep their original relative order inside the group.
    ///     Low-confidence or grayscale-unknown entries are singletons placed at their own original
    ///     position. When no group is reused at all (every group has one member), the fallback is
    ///     the original order.
    /// </summary>
    public static IReadOnlyList<int> Plan(
        IReadOnlyList<PagePlanEntry> entries,
        bool groupingEnabled
    )
    {
        if (!groupingEnabled || entries.Count == 0)
        {
            return entries.Select(entry => entry.PageIndex).ToList();
        }

        // Groups in creation order: a key's group is created at its first occurrence, and every
        // singleton gets its own group at its occurrence, so singleton positions are preserved
        // relative to the groups around them.
        var groups = new List<List<int>>();
        var groupByKey = new Dictionary<PagePlanKey, int>();

        foreach (PagePlanEntry entry in entries)
        {
            bool singleton = entry.LowConfidence || entry.Key.IsGrayscale is null;
            if (singleton)
            {
                groups.Add([entry.PageIndex]);
                continue;
            }

            if (!groupByKey.TryGetValue(entry.Key, out int groupIndex))
            {
                groupIndex = groups.Count;
                groupByKey[entry.Key] = groupIndex;
                groups.Add([]);
            }

            groups[groupIndex].Add(entry.PageIndex);
        }

        // No reuse anywhere: batching would only shuffle pages for nothing.
        bool anyReuse = groups.Any(group => group.Count > 1);
        if (!anyReuse)
        {
            return entries.Select(entry => entry.PageIndex).ToList();
        }

        return groups.SelectMany(group => group).ToList();
    }

    /// <summary>
    ///     Re-plans after <paramref name="observedPageIndex"/> turned out to resolve to
    ///     <paramref name="observedKey"/> (its planned key was wrong). The observed entry's key is
    ///     updated and only the <paramref name="remainingPageIndexes"/> are re-planned, in their
    ///     original order; the already-executed prefix is untouched.
    /// </summary>
    public static IReadOnlyList<int> Replan(
        IReadOnlyList<PagePlanEntry> entries,
        IReadOnlyCollection<int> remainingPageIndexes,
        int observedPageIndex,
        PagePlanKey observedKey,
        bool groupingEnabled
    )
    {
        var updated = entries
            .Select(entry =>
                entry.PageIndex == observedPageIndex ? entry with { Key = observedKey } : entry
            )
            .ToList();

        var remaining = new HashSet<int>(remainingPageIndexes);
        IReadOnlyList<PagePlanEntry> subset = updated
            .Where(entry => remaining.Contains(entry.PageIndex))
            .ToList();

        return Plan(subset, groupingEnabled);
    }

    /// <summary>
    ///     A canonical, deterministic string for a plan key, for logs and test assertions. Field
    ///     order is fixed and the nullable model hint renders as <c>-</c>, so two equal keys always
    ///     render equal and two different keys never render equal.
    /// </summary>
    public static string KeyString(PagePlanKey key) =>
        string.Join(
            '|',
            key.ModelHint ?? "-",
            key.Width,
            key.Height,
            key.Scale,
            key.IsGrayscale?.ToString() ?? "?",
            key.Format,
            key.IsFp16 ? "fp16" : "fp32",
            key.Backend
        );
}
