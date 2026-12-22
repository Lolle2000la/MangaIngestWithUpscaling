using System.Diagnostics;
using MangaIngestWithUpscaling.Shared.Services.Inference;
using Xunit;

namespace MangaIngestWithUpscaling.Shared.Tests.Services.Inference;

/// <summary>
/// The calibration sampler's polling interval. The loop's sleep is injected, so the test pins the
/// interval without a device and without real-time waits.
/// </summary>
public class DeviceMemorySamplerTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public void Measure_SamplesNoFasterThanTheInterval()
    {
        // The interval the calibration is allowed to spend probing. Pinned as a literal, not just
        // through the constant the loop reads, so lowering the constant fails here too: the ~1 ms
        // interval this replaced made the probe — a subprocess per reading — the dominant cost of
        // the measurement it fed.
        Assert.Equal(20, DeviceMemorySampler.SamplingIntervalMs);

        List<int> intervals = [];
        int reads = 0;
        const long baseline = 1024;
        const long peak = 4096;

        var sampler = new DeviceMemorySampler(
            read: _ => Interlocked.Increment(ref reads) == 1 ? baseline : peak,
            sleep: ms =>
            {
                lock (intervals)
                {
                    intervals.Add(ms);
                }
            }
        );

        long observed = sampler.Measure(deviceId: 0, action: () =>
        {
            // Keep the action alive until the sampler has read a few times, so the loop has
            // certainly run — and slept — by the time Measure cancels it. The deadline only
            // bounds the wait; a healthy run reaches the count in microseconds.
            long deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 5;
            while (Volatile.Read(ref reads) < 3 && Stopwatch.GetTimestamp() < deadline)
            {
                Thread.Sleep(1);
            }
        });

        // The peak the loop caught, not the baseline it started from.
        Assert.Equal(peak, observed);

        lock (intervals)
        {
            // At least the loop's own sleep plus the catch-up sleep before the final reading.
            Assert.True(intervals.Count >= 2, "the sampler loop never waited between readings");
            Assert.All(intervals, interval =>
                Assert.Equal(DeviceMemorySampler.SamplingIntervalMs, interval)
            );
        }
    }
}
