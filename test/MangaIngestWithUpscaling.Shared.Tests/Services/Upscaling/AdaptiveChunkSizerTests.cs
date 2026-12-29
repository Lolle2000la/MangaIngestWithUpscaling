using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using Xunit;

namespace MangaIngestWithUpscaling.Shared.Tests.Services.Upscaling;

public class AdaptiveChunkSizerTests
{
    private const int MiB = 1024 * 1024;

    [Fact]
    public void DefaultChunkBytes_Is256KiB()
    {
        var sizer = new AdaptiveChunkSizer();

        Assert.Equal(AdaptiveChunkSizer.DefaultChunkBytes, sizer.CurrentChunkBytes);
        Assert.Equal(256 * 1024, sizer.CurrentChunkBytes);
    }

    [Fact]
    public void RecordTransfer_AdaptsAcrossThroughputTiers()
    {
        var sizer = new AdaptiveChunkSizer();

        // Slow (< 5 MiB/s) -> 128 KiB
        sizer.RecordTransfer(2 * MiB, TimeSpan.FromSeconds(1));
        Assert.Equal(AdaptiveChunkSizer.MinChunkBytes, sizer.CurrentChunkBytes);

        // Mid (5–25 MiB/s) -> 256 KiB
        for (int i = 0; i < 10; i++)
        {
            sizer.RecordTransfer(15 * MiB, TimeSpan.FromSeconds(1));
        }

        Assert.Equal(AdaptiveChunkSizer.DefaultChunkBytes, sizer.CurrentChunkBytes);

        // Fast (25–80 MiB/s) -> 512 KiB
        for (int i = 0; i < 10; i++)
        {
            sizer.RecordTransfer(50 * MiB, TimeSpan.FromSeconds(1));
        }

        Assert.Equal(512 * 1024, sizer.CurrentChunkBytes);

        // Very fast (>= 80 MiB/s) -> 1 MiB
        for (int i = 0; i < 10; i++)
        {
            sizer.RecordTransfer(120 * MiB, TimeSpan.FromSeconds(1));
        }

        Assert.Equal(AdaptiveChunkSizer.MaxChunkBytes, sizer.CurrentChunkBytes);
    }

    [Fact]
    public void FixedChunkBytes_StaysConstantAfterSamples()
    {
        var sizer = new AdaptiveChunkSizer(fixedChunkBytes: 384 * 1024);

        Assert.Equal(384 * 1024, sizer.CurrentChunkBytes);

        sizer.RecordTransfer(1 * MiB, TimeSpan.FromSeconds(1));
        Assert.Equal(384 * 1024, sizer.CurrentChunkBytes);

        sizer.RecordTransfer(200 * MiB, TimeSpan.FromSeconds(1));
        Assert.Equal(384 * 1024, sizer.CurrentChunkBytes);
    }

    [Fact]
    public void RecordTransfer_IgnoresNonPositiveBytesOrElapsed()
    {
        var sizer = new AdaptiveChunkSizer();

        sizer.RecordTransfer(0, TimeSpan.FromSeconds(1));
        sizer.RecordTransfer(-1024, TimeSpan.FromSeconds(1));
        sizer.RecordTransfer(1 * MiB, TimeSpan.Zero);
        sizer.RecordTransfer(1 * MiB, TimeSpan.FromMilliseconds(-50));

        Assert.Equal(AdaptiveChunkSizer.DefaultChunkBytes, sizer.CurrentChunkBytes);
    }

    [Fact]
    public void RecordTransfer_IsThreadSafeUnderParallelCalls()
    {
        var sizer = new AdaptiveChunkSizer();

        Parallel.For(0, 1000, i =>
        {
            int bytes = ((i % 4) + 1) * 20 * MiB;
            sizer.RecordTransfer(bytes, TimeSpan.FromSeconds(1));
            int current = sizer.CurrentChunkBytes;
            Assert.InRange(
                current,
                AdaptiveChunkSizer.MinChunkBytes,
                AdaptiveChunkSizer.MaxChunkBytes
            );
        });
    }
}
