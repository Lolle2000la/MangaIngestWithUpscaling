using MangaIngestWithUpscaling.Shared.Services.Upscaling.Spool;

namespace MangaIngestWithUpscaling.Shared.Tests.Services.Upscaling.Spool;

public class PageStreamSpoolMetricsTests
{
    [Fact]
    public void RemainingBytes_IsClampedAtZeroAndExhaustedAtTheBudget()
    {
        var under = new PageStreamSpoolMetrics(CommittedBytes: 30, MaxTaskBytes: 100);
        Assert.Equal(70, under.RemainingBytes);
        Assert.False(under.IsExhausted);

        var exact = new PageStreamSpoolMetrics(CommittedBytes: 100, MaxTaskBytes: 100);
        Assert.Equal(0, exact.RemainingBytes);
        Assert.True(exact.IsExhausted);

        var over = new PageStreamSpoolMetrics(CommittedBytes: 120, MaxTaskBytes: 100);
        Assert.Equal(0, over.RemainingBytes);
        Assert.True(over.IsExhausted);
    }

    [Fact]
    public void WouldExceed_AllowsReachingTheBudgetExactlyAndDiscountsAReplacedPage()
    {
        var metrics = new PageStreamSpoolMetrics(CommittedBytes: 30, MaxTaskBytes: 100);

        Assert.False(metrics.WouldExceed(70));
        Assert.Equal(100, metrics.ProjectedCommittedBytes(70));
        Assert.True(metrics.WouldExceed(71));

        // Re-uploading page 0 replaces its 10 committed bytes instead of adding to them.
        Assert.False(metrics.WouldExceed(70, replacedBytes: 10));
        Assert.Equal(90, metrics.ProjectedCommittedBytes(70, replacedBytes: 10));
        Assert.True(metrics.WouldExceed(81, replacedBytes: 10));
    }
}
