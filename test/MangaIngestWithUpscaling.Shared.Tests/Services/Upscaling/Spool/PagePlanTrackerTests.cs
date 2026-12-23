using MangaIngestWithUpscaling.Shared.Services.Upscaling.Spool;

namespace MangaIngestWithUpscaling.Shared.Tests.Services.Upscaling.Spool;

public class PagePlanTrackerTests
{
    private static readonly PagePlanKey KeyA = new(
        "model-a",
        100,
        100,
        2,
        true,
        ".png",
        true,
        "CPU"
    );
    private static readonly PagePlanKey KeyB = new(
        "model-b",
        100,
        100,
        2,
        true,
        ".png",
        true,
        "CPU"
    );
    private static readonly PagePlanKey ObservedKeyA = KeyA with { ModelHint = "real-a.onnx" };

    private static PagePlanEntry Entry(int index, PagePlanKey key) => new(index, key, false);

    [Fact]
    public void Constructor_PlansOrderAndNextUpcomingSkipsProcessedPages()
    {
        var tracker = new PagePlanTracker<object?>(
            [Entry(0, KeyA), Entry(1, KeyB), Entry(2, KeyA)],
            groupingEnabled: true
        );

        Assert.Equal([0, 2, 1], tracker.Order);
        Assert.Equal(0, tracker.NextUpcomingIndex());

        tracker.MarkProcessed(0);
        Assert.True(tracker.IsProcessed(0));
        Assert.Equal(2, tracker.NextUpcomingIndex());

        tracker.MarkProcessed(2);
        tracker.MarkProcessed(1);
        Assert.Null(tracker.NextUpcomingIndex());
    }

    [Fact]
    public void UpdateObserved_ModelMismatch_CorrectsKeysAndReplansOnlyRemaining()
    {
        var tracker = new PagePlanTracker<string>(
            [Entry(0, KeyA), Entry(1, KeyB), Entry(2, KeyA)],
            groupingEnabled: true
        );
        tracker.MarkProcessed(0);

        bool mismatch = tracker.UpdateObserved(0, ObservedKeyA, "session-a");

        Assert.True(mismatch);
        Assert.Equal(ObservedKeyA, tracker.GetEntry(0).Key);
        Assert.Equal(ObservedKeyA, tracker.GetEntry(2).Key);
        // Page 1 (KeyB) and page 2 (now ObservedKeyA) share no key in the remaining subset, so the
        // original relative order is restored instead of the pre-observation [2, 1].
        Assert.Equal([1, 2], tracker.Order);
        Assert.True(tracker.TryGetObserved(KeyA, out string? planned));
        Assert.Equal("session-a", planned);
        Assert.True(tracker.TryGetObserved(ObservedKeyA, out string? observed));
        Assert.Equal("session-a", observed);
    }

    [Fact]
    public void UpdateObserved_NoPredictedHint_DoesNotTreatObservedHintAsMismatch()
    {
        PagePlanKey planned = KeyA with { ModelHint = null };
        var tracker = new PagePlanTracker<string>(
            [Entry(0, planned), Entry(1, KeyB), Entry(2, planned)],
            groupingEnabled: true
        );

        bool mismatch = tracker.UpdateObserved(0, ObservedKeyA, "session-a");

        Assert.False(mismatch);
        // The observed page gets the concrete key, the other predicted entry is not rewritten, and
        // the initial plan order is left alone.
        Assert.Equal(ObservedKeyA, tracker.GetEntry(0).Key);
        Assert.Equal(planned, tracker.GetEntry(2).Key);
        Assert.Equal([0, 2, 1], tracker.Order);
    }

    [Fact]
    public void UpdateObserved_GroupingDisabled_CorrectsKeysButKeepsOrder()
    {
        var tracker = new PagePlanTracker<string>(
            [Entry(0, KeyA), Entry(1, KeyB), Entry(2, KeyA)],
            groupingEnabled: false
        );

        bool mismatch = tracker.UpdateObserved(0, ObservedKeyA, "session-a");

        Assert.True(mismatch);
        Assert.Equal(ObservedKeyA, tracker.GetEntry(2).Key);
        Assert.Equal([0, 1, 2], tracker.Order);
    }
}
