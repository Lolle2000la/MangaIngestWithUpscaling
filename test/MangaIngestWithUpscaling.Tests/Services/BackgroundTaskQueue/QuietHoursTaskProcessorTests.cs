using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Services.QuietHours;
using Microsoft.Extensions.Options;

namespace MangaIngestWithUpscaling.Tests.Services.BackgroundTaskQueue;

/// <summary>
///     Minimal coverage for <see cref="IQuietHoursGate" /> retained after
///     <c>UpscaleTaskProcessor</c> was removed in favor of <c>UnifiedTaskScheduler</c> /
///     <c>LocalWorkerHost</c>.
/// </summary>
public class QuietHoursTaskProcessorTests
{
    private static TimeSpan WrapAroundDay(TimeSpan value)
    {
        long ticksPerDay = TimeSpan.FromDays(1).Ticks;
        long ticks = value.Ticks % ticksPerDay;
        return TimeSpan.FromTicks(ticks < 0 ? ticks + ticksPerDay : ticks);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void GateCoveringNow_ReportsQuiet()
    {
        TimeSpan now = TimeProvider.System.GetLocalNow().TimeOfDay;
        var gate = new QuietHoursGate(
            Options.Create(
                new QuietHoursConfig
                {
                    Enabled = true,
                    Start = WrapAroundDay(now - TimeSpan.FromHours(1)),
                    End = WrapAroundDay(now + TimeSpan.FromHours(1)),
                }
            ),
            TimeProvider.System
        );

        Assert.True(gate.Current.IsQuiet);
    }
}
