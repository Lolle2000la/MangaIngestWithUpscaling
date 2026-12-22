using MangaIngestWithUpscaling.Shared.Services.Upscaling.Spool;

namespace MangaIngestWithUpscaling.Shared.Tests.Services.Upscaling.Spool;

public class PageGroupingPlannerTests
{
    private static readonly PagePlanKey KeyA = new(
        "model-a",
        100,
        100,
        2,
        false,
        "avif",
        true,
        "cuda"
    );
    private static readonly PagePlanKey KeyB = new(
        "model-b",
        200,
        200,
        2,
        true,
        "avif",
        true,
        "cuda"
    );
    private static readonly PagePlanKey KeyUnknownGrayscale = new(
        "model-a",
        100,
        100,
        2,
        null,
        "avif",
        true,
        "cuda"
    );

    private static PagePlanEntry Entry(int index, PagePlanKey key, bool lowConfidence = false) =>
        new(index, key, lowConfidence);

    [Fact]
    public void Plan_GroupsByKeyInFirstOccurrenceOrderKeepingMemberOrder()
    {
        IReadOnlyList<PagePlanEntry> entries =
        [
            Entry(0, KeyA),
            Entry(1, KeyB),
            Entry(2, KeyA),
            Entry(3, KeyA),
        ];

        // Group A starts at its first occurrence (page 0), group B at page 1; members keep their
        // original relative order inside each group.
        Assert.Equal([0, 2, 3, 1], PageGroupingPlanner.Plan(entries, groupingEnabled: true));
    }

    [Fact]
    public void Plan_LowConfidenceAndUnknownPagesAreSingletonsAtTheirPosition()
    {
        IReadOnlyList<PagePlanEntry> entries =
        [
            Entry(0, KeyA),
            Entry(1, KeyA, lowConfidence: true),
            Entry(2, KeyUnknownGrayscale),
            Entry(3, KeyA),
        ];

        // The singleton groups sit at their own first-occurrence positions; the confident KeyA
        // group batches pages 0 and 3.
        Assert.Equal([0, 3, 1, 2], PageGroupingPlanner.Plan(entries, groupingEnabled: true));
    }

    [Fact]
    public void Plan_NoReuse_FallsBackToOriginalOrder()
    {
        IReadOnlyList<PagePlanEntry> entries = [Entry(0, KeyA), Entry(1, KeyB), Entry(2, KeyA)];

        // KeyA is reused (0 and 2), so grouping applies: [0, 2, 1].
        Assert.Equal([0, 2, 1], PageGroupingPlanner.Plan(entries, groupingEnabled: true));

        IReadOnlyList<PagePlanEntry> noReuse =
        [
            Entry(0, KeyA),
            Entry(1, KeyB),
            Entry(2, KeyUnknownGrayscale),
        ];
        Assert.Equal([0, 1, 2], PageGroupingPlanner.Plan(noReuse, groupingEnabled: true));
    }

    [Fact]
    public void Plan_GroupingDisabledOrEmpty_OriginalOrder()
    {
        IReadOnlyList<PagePlanEntry> entries = [Entry(2, KeyA), Entry(0, KeyB), Entry(1, KeyA)];

        Assert.Equal([2, 0, 1], PageGroupingPlanner.Plan(entries, groupingEnabled: false));
        Assert.Empty(PageGroupingPlanner.Plan([], groupingEnabled: true));
    }

    [Fact]
    public void Replan_UpdatesObservedKeyAndPlansOnlyRemaining()
    {
        IReadOnlyList<PagePlanEntry> entries = [Entry(0, KeyA), Entry(1, KeyA), Entry(2, KeyB)];

        // Page 2 turns out to be KeyA after all; only it is re-planned, and with pages 0-1 already
        // done the remaining subset is just page 2.
        IReadOnlyList<int> replanned = PageGroupingPlanner.Replan(
            entries,
            remainingPageIndexes: [2],
            observedPageIndex: 2,
            observedKey: KeyA,
            groupingEnabled: true
        );

        Assert.Equal([2], replanned);

        // The input list is not mutated: a later re-plan still sees the original key.
        Assert.Equal(KeyB, entries[2].Key);

        // With everything remaining, the corrected key batches all three pages.
        Assert.Equal(
            [0, 1, 2],
            PageGroupingPlanner.Replan(
                entries,
                remainingPageIndexes: [0, 1, 2],
                observedPageIndex: 2,
                observedKey: KeyA,
                groupingEnabled: true
            )
        );
    }

    [Fact]
    public void KeyString_IsCanonicalAndDeterministic()
    {
        Assert.Equal(PageGroupingPlanner.KeyString(KeyA), PageGroupingPlanner.KeyString(KeyA));
        Assert.NotEqual(PageGroupingPlanner.KeyString(KeyA), PageGroupingPlanner.KeyString(KeyB));

        // A null model hint renders deterministically and stays distinct from any real hint.
        PagePlanKey nullHint = KeyA with { ModelHint = null };
        Assert.Contains('|', PageGroupingPlanner.KeyString(nullHint));
        Assert.NotEqual(
            PageGroupingPlanner.KeyString(nullHint),
            PageGroupingPlanner.KeyString(KeyA)
        );
    }
}
