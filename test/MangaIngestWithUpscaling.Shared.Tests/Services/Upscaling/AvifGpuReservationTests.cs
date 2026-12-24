using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling.AvifGpu;
using Xunit;

namespace MangaIngestWithUpscaling.Shared.Tests.Services.Upscaling;

/// <summary>
/// The pure GPU AVIF reservation arithmetic: the size-aware encode estimate (with its floor and
/// saturation rules), the output pixel helper that keeps huge int inputs from wrapping, and the
/// eviction headroom. All pure, so every boundary is testable on any host.
/// </summary>
public class AvifGpuReservationTests
{
    private const long MiB = 1024L * 1024;

    [Fact]
    [Trait("Category", "Unit")]
    public void TwelveGiBCard_BudgetArithmeticStaysSane()
    {
        const long TwelveGiB = 12L * 1024 * 1024 * 1024;
        const long OneGiB = 1024L * 1024 * 1024;

        // With 1 GiB used the card counts as shared (> the 350 MiB exclusive threshold), so the
        // adaptive 15% margin (1.8 GiB of 12 GiB) leaves ~9.2 GiB budget: above 8 GiB and below free.
        long budget = OnnxTiler.CalculateVramBudget(TwelveGiB, OneGiB);
        Assert.InRange(budget, 9L * OneGiB + 150L * MiB, 9L * OneGiB + 250L * MiB);
        Assert.True(budget < TwelveGiB - OneGiB, $"budget {budget} must stay below free");

        // Tiny or zero free must still give a positive, non-sentinel budget: the 512 MiB floor
        // when the margin exceeds free, and the documented 4 GiB safe fallback on a full card.
        Assert.Equal(512L * MiB, OnnxTiler.CalculateVramBudget(TwelveGiB, TwelveGiB - 64L * MiB));
        Assert.Equal(4L * OneGiB, OnnxTiler.CalculateVramBudget(TwelveGiB, TwelveGiB));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Estimate_AtTheMaximumPage_Tiled_IsTheDocumentedValue()
    {
        // 512 MiB fixed + 32 B/px at 67,108,864 px (2048 MiB) + 256 MiB safety = 2816 MiB.
        Assert.Equal(
            2816L * MiB,
            AvifGpuSelection.EstimateGpuAvifEncodeBytes(67_108_864, wholePage: false)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Estimate_AtTheMaximumPage_WholePage_IsTheDocumentedValue()
    {
        // 256 MiB fixed + 53 B/px at 67,108,864 px (3392 MiB) + 256 MiB safety = 3904 MiB.
        Assert.Equal(
            3904L * MiB,
            AvifGpuSelection.EstimateGpuAvifEncodeBytes(67_108_864, wholePage: true)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Estimate_AtThe46Point7MegapixelAnchor_MatchesTheTiledValue()
    {
        // 512 MiB + 32 B/px at 46,727,168 px (1426 MiB) + 256 MiB = 2194 MiB.
        Assert.Equal(
            2194L * MiB,
            AvifGpuSelection.EstimateGpuAvifEncodeBytes(46_727_168, wholePage: false)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Estimate_WholePageAtThe46Point7MegapixelAnchor_ExceedsMeasuredAndTiled()
    {
        // Measured ~2.5 GiB whole-page at 46.7 MP; the estimate must exceed it and the tiled one.
        long whole = AvifGpuSelection.EstimateGpuAvifEncodeBytes(46_727_168, wholePage: true);
        long tiled = AvifGpuSelection.EstimateGpuAvifEncodeBytes(46_727_168, wholePage: false);

        Assert.True(whole > 2560L * MiB, $"whole-page estimate {whole} must exceed 2560 MiB");
        Assert.True(whole > tiled);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Estimate_WholePageAtTheMaximumPage_ExceedsTiled()
    {
        long whole = AvifGpuSelection.EstimateGpuAvifEncodeBytes(67_108_864, wholePage: true);
        long tiled = AvifGpuSelection.EstimateGpuAvifEncodeBytes(67_108_864, wholePage: false);

        Assert.True(whole > tiled);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Estimate_CoversTheMeasuredIsolatedPeaks()
    {
        // Measured isolated av1gpu peaks: ~1874 MiB @46.7 MP tiled, ~2560 MiB @67.1 MP tiled and
        // ~3584 MiB @67.1 MP whole-page. Both modes must estimate at or above their anchors.
        Assert.True(
            AvifGpuSelection.EstimateGpuAvifEncodeBytes(46_727_168, wholePage: false) >= 1874L * MiB
        );
        Assert.True(
            AvifGpuSelection.EstimateGpuAvifEncodeBytes(67_108_864, wholePage: false) >= 2560L * MiB
        );
        Assert.True(
            AvifGpuSelection.EstimateGpuAvifEncodeBytes(67_108_864, wholePage: true) >= 3584L * MiB
        );
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(294_912)]
    [InlineData(1_000_000)]
    public void Estimate_SmallPagesFloorAtTheReservation(long outputPixels)
    {
        Assert.Equal(
            1280L * MiB,
            AvifGpuSelection.EstimateGpuAvifEncodeBytes(outputPixels, wholePage: false)
        );
        Assert.Equal(
            1280L * MiB,
            AvifGpuSelection.EstimateGpuAvifEncodeBytes(outputPixels, wholePage: true)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Estimate_NegativePixelsFloorAtTheReservation()
    {
        Assert.Equal(
            1280L * MiB,
            AvifGpuSelection.EstimateGpuAvifEncodeBytes(-1, wholePage: false)
        );
        Assert.Equal(
            1280L * MiB,
            AvifGpuSelection.EstimateGpuAvifEncodeBytes(long.MinValue, wholePage: true)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Estimate_SaturatesInsteadOfWrapping()
    {
        Assert.Equal(
            long.MaxValue,
            AvifGpuSelection.EstimateGpuAvifEncodeBytes(long.MaxValue, wholePage: false)
        );
        Assert.Equal(
            long.MaxValue,
            AvifGpuSelection.EstimateGpuAvifEncodeBytes(long.MaxValue, wholePage: true)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void OutputPixelCount_HugeIntsSaturateInsteadOfWrapping()
    {
        Assert.Equal(
            long.MaxValue,
            AvifGpuSelection.OutputPixelCount(int.MaxValue, int.MaxValue, int.MaxValue)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void OutputPixelCount_NormalPageComputesExactly()
    {
        Assert.Equal(46_727_168, AvifGpuSelection.OutputPixelCount(5704, 8192, 1));
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData(0, 8192, 1)]
    [InlineData(5704, 0, 1)]
    [InlineData(-1, 8192, 1)]
    [InlineData(5704, -1, 1)]
    [InlineData(5704, 8192, 0)]
    [InlineData(5704, 8192, -1)]
    public void OutputPixelCount_ZeroOrNegativeInputsAreZero(int width, int height, int scale)
    {
        Assert.Equal(0, AvifGpuSelection.OutputPixelCount(width, height, scale));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ReservationFloorAndEvictionHeadroomArePinned()
    {
        Assert.Equal(1280L * MiB, AvifGpuSelection.GpuReservationBytes);
        Assert.Equal(256L * MiB, AvifGpuSelection.EvictionHeadroomBytes);
    }
}
