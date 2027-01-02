using System.Buffers.Binary;
using MangaIngestWithUpscaling.Services.ImageFiltering;

namespace MangaIngestWithUpscaling.Tests.Services.ImageFiltering;

public class DenseImageMetricsTests
{
    [Fact]
    public void OtsuThreshold_MatchesReferenceImplementation()
    {
        int[] uniform = Enumerable.Repeat(1, 256).ToArray();
        Assert.Equal(127, DenseImageMetrics.OtsuThreshold(uniform));

        int[] bimodal = new int[256];
        bimodal[0] = 100;
        bimodal[100] = 300;
        Assert.Equal(0, DenseImageMetrics.OtsuThreshold(bimodal));

        int[] ramp = Enumerable.Range(0, 256).Select(i => 256 - i).ToArray();
        Assert.Equal(97, DenseImageMetrics.OtsuThreshold(ramp));

        int[] zeros = new int[256];
        Assert.Equal(128, DenseImageMetrics.OtsuThreshold(zeros));
    }

    [Theory]
    [InlineData(0.0, DenseImageClass.Empty)]
    [InlineData(0.000999, DenseImageClass.Empty)]
    [InlineData(0.001, DenseImageClass.LowInk)]
    [InlineData(0.004599, DenseImageClass.LowInk)]
    [InlineData(0.0046, DenseImageClass.Ordinary)]
    [InlineData(0.5, DenseImageClass.Ordinary)]
    [InlineData(0.5000001, DenseImageClass.NearBlack)]
    [InlineData(0.9991, DenseImageClass.Empty)]
    public void ClassifyInkFraction_AppliesClassBoundariesInOrder(
        double inkFraction,
        DenseImageClass expected
    )
    {
        Assert.Equal(expected, DenseImageMetrics.ClassifyInkFraction(inkFraction));
    }

    [Fact]
    public void Classify_ComputesInkFractionBelowOtsuThresholdOnLuma256()
    {
        // 25% of the pixels sit in the dark mode, 75% in the bright mode; Otsu separates them.
        byte[] luma = new byte[256 * 256];
        for (int y = 0; y < 256; y++)
        {
            for (int x = 0; x < 256; x++)
            {
                int index = (y * 256) + x;
                bool dark = y < 64;
                // Spread values across a few bins so Otsu picks a threshold between the modes '
                // rather than t=0 for a pure two-valued histogram.
                luma[index] = dark ? (byte)(20 + (x % 20)) : (byte)(220 + (x % 30));
            }
        }

        DenseImageClass imageClass = DenseImageMetrics.Classify(
            luma,
            out int threshold,
            out double inkFraction
        );

        Assert.InRange(threshold, 20, 200);
        Assert.InRange(inkFraction, 0.23, 0.26);
        Assert.Equal(DenseImageClass.Ordinary, imageClass);
    }

    [Fact]
    public void Ncc_ReturnsPearsonCorrelationAndZeroForConstantGrids()
    {
        byte[] a = Enumerable.Range(0, 256).Select(i => (byte)((i * 7) % 256)).ToArray();
        byte[] b = a.Select(v => (byte)(255 - v)).ToArray();
        byte[] constant = Enumerable.Repeat((byte)42, 256).ToArray();
        byte[] same = a.ToArray();

        ByteGridStats statsA = DenseImageMetrics.ComputeByteStats(a);
        ByteGridStats statsB = DenseImageMetrics.ComputeByteStats(b);
        ByteGridStats statsConstant = DenseImageMetrics.ComputeByteStats(constant);

        Assert.Equal(1.0, DenseImageMetrics.Ncc(a, statsA, same, statsA), 10);
        Assert.Equal(-1.0, DenseImageMetrics.Ncc(a, statsA, b, statsB), 10);
        Assert.Equal(0.0, DenseImageMetrics.Ncc(a, statsA, constant, statsConstant), 10);
        Assert.Equal(0.0, DenseImageMetrics.Ncc(constant, statsConstant, a, statsA), 10);
        Assert.Equal(0.0, statsConstant.InverseNorm);
    }

    [Fact]
    public void NccAgainstNormalized_EqualsNccForNormalizedOtherGrid()
    {
        byte[] a = Enumerable.Range(0, 256).Select(i => (byte)((i * 13) % 251)).ToArray();
        byte[] b = Enumerable.Range(0, 256).Select(i => (byte)((i * 29 + 17) % 241)).ToArray();
        ByteGridStats statsA = DenseImageMetrics.ComputeByteStats(a);
        ByteGridStats statsB = DenseImageMetrics.ComputeByteStats(b);
        double[] bNormalized = DenseImageMetrics.NormalizeBytesToUnitVector(b);

        double expected = DenseImageMetrics.Ncc(a, statsA, b, statsB);
        double actual = DenseImageMetrics.NccAgainstNormalized(a, statsA, bNormalized);

        Assert.Equal(expected, actual, 10);
    }

    [Fact]
    public void ComputeGradientMagnitude_MatchesNumpyBoundaryAndCentralDifferences()
    {
        byte[] luma = new byte[512 * 512];
        for (int y = 0; y < 512; y++)
        {
            for (int x = 0; x < 512; x++)
            {
                luma[(y * 512) + x] = (byte)((x * 3 + y * 5) % 256);
            }
        }

        float[] magnitude = DenseImageMetrics.ComputeGradientMagnitude(luma);

        // Values verified against numpy.gradient(a) with default edge_order=1.
        Assert.Equal(5.830951690673828, magnitude[0], 4);
        Assert.Equal(251.01792907714844, magnitude[511], 3);
        Assert.Equal(5.830951690673828, magnitude[(511 * 512) + 511], 4);
        Assert.Equal(5.830951690673828, magnitude[(100 * 512) + 100], 4);

        // Horizontal pattern x%200: non-wrap central and boundary gx are 1, gy is 0.
        byte[] horizontal = new byte[512 * 512];
        for (int y = 0; y < 512; y++)
        {
            for (int x = 0; x < 512; x++)
            {
                horizontal[(y * 512) + x] = (byte)(x % 200);
            }
        }

        float[] horizontalMagnitude = DenseImageMetrics.ComputeGradientMagnitude(horizontal);
        Assert.Equal(1f, horizontalMagnitude[0], 5);
        Assert.Equal(1f, horizontalMagnitude[(256 * 512) + 50], 5);
        Assert.Equal(1f, horizontalMagnitude[511], 5);
    }

    [Fact]
    public void GradientCosine_IsOneForIdenticalZeroForOrthogonalAndZeroForConstant()
    {
        byte[] leftActive = new byte[512 * 512];
        byte[] rightActive = new byte[512 * 512];
        byte[] constant = Enumerable.Repeat((byte)5, 512 * 512).ToArray();
        for (int y = 0; y < 512; y++)
        {
            for (int x = 0; x < 512; x++)
            {
                // Horizontal change only in the left region, vertical change only in the right
                // region, so the gradient-magnitude supports are disjoint and the cosine is 0.
                leftActive[(y * 512) + x] = x < 200 ? (byte)(x % 200) : (byte)50;
                rightActive[(y * 512) + x] = x >= 300 ? (byte)(y % 200) : (byte)50;
            }
        }

        float[] magHorizontal = DenseImageMetrics.ComputeGradientMagnitude(leftActive);
        float[] magVertical = DenseImageMetrics.ComputeGradientMagnitude(rightActive);
        float[] magConstant = DenseImageMetrics.ComputeGradientMagnitude(constant);
        double invHorizontal = DenseImageMetrics.ComputeInverseNorm(magHorizontal);
        double invVertical = DenseImageMetrics.ComputeInverseNorm(magVertical);
        double invConstant = DenseImageMetrics.ComputeInverseNorm(magConstant);

        Assert.Equal(
            1.0,
            DenseImageMetrics.GradientCosine(
                magHorizontal,
                invHorizontal,
                magHorizontal,
                invHorizontal
            ),
            10
        );
        Assert.Equal(
            0.0,
            DenseImageMetrics.GradientCosine(
                magHorizontal,
                invHorizontal,
                magVertical,
                invVertical
            ),
            10
        );
        Assert.Equal(0.0, invConstant);
        Assert.Equal(
            0.0,
            DenseImageMetrics.GradientCosine(
                magHorizontal,
                invHorizontal,
                magConstant,
                invConstant
            ),
            10
        );
    }

    private static byte[] CreateTilePattern(int offset)
    {
        byte[] grid = Enumerable.Repeat((byte)100, 512 * 512).ToArray();
        for (int dy = 0; dy < 64; dy++)
        {
            for (int dx = 0; dx < 64; dx++)
            {
                grid[(dy * 512) + dx] = (byte)(offset + dx + dy);
            }
        }

        return grid;
    }

    [Fact]
    public void TileNccMedian_UsesPageSideInformativeTilesOnlyAndEvenCountAverage()
    {
        byte[] page = CreateTilePattern(0);
        byte[] filterSame = CreateTilePattern(0);

        TileStats pageStats = DenseImageMetrics.ComputeTileStats(page);
        TileStats sameStats = DenseImageMetrics.ComputeTileStats(filterSame);

        Assert.True(pageStats.StdDevs[0] > 5.0);
        Assert.Equal(0.0, pageStats.StdDevs[1]);
        Assert.Equal(
            1.0,
            DenseImageMetrics.TileNccMedian(page, pageStats, filterSame, sameStats),
            10
        );

        // Second informative tile has a constant filter counterpart (NCC 0), first scores 1;
        // the median of the even set [0, 1] is 0.5. The page's other tiles stay constant (not
        // informative), and the filter only shares the first tile's pattern.
        byte[] pageTwo = (byte[])page.Clone();
        byte[] mixedFilter = Enumerable.Repeat((byte)100, 512 * 512).ToArray();
        for (int dy = 0; dy < 64; dy++)
        {
            for (int dx = 0; dx < 64; dx++)
            {
                byte pattern = (byte)(dx + dy);
                pageTwo[(dy * 512) + (64 + dx)] = pattern;
                mixedFilter[(dy * 512) + dx] = pattern;
            }
        }

        TileStats pageTwoStats = DenseImageMetrics.ComputeTileStats(pageTwo);
        TileStats mixedFilterStats = DenseImageMetrics.ComputeTileStats(mixedFilter);
        Assert.True(pageTwoStats.StdDevs[0] > 5.0);
        Assert.True(pageTwoStats.StdDevs[1] > 5.0);
        for (int tile = 2; tile < 64; tile++)
        {
            Assert.Equal(0.0, pageTwoStats.StdDevs[tile]);
        }

        double median = DenseImageMetrics.TileNccMedian(
            pageTwo,
            pageTwoStats,
            mixedFilter,
            mixedFilterStats
        );
        Assert.Equal(0.5, median, 10);
    }

    [Fact]
    public void TileNccMedian_InformativeThresholdIsStrictlyGreaterThanFiveAndEmptySetIsZero()
    {
        // Alternating 0/10 tile has population std exactly 5.0, so it is NOT informative.
        byte[] atThreshold = Enumerable.Repeat((byte)100, 512 * 512).ToArray();
        for (int dy = 0; dy < 64; dy++)
        {
            for (int dx = 0; dx < 64; dx++)
            {
                atThreshold[(dy * 512) + dx] = (byte)((dx & 1) == 0 ? 0 : 10);
            }
        }

        TileStats atThresholdStats = DenseImageMetrics.ComputeTileStats(atThreshold);
        Assert.Equal(5.0, atThresholdStats.StdDevs[0], 10);
        Assert.Equal(
            0.0,
            DenseImageMetrics.TileNccMedian(
                atThreshold,
                atThresholdStats,
                atThreshold,
                atThresholdStats
            )
        );

        // 0/11 alternating tile has std 5.5 > 5, so it is informative.
        byte[] aboveThreshold = Enumerable.Repeat((byte)100, 512 * 512).ToArray();
        for (int dy = 0; dy < 64; dy++)
        {
            for (int dx = 0; dx < 64; dx++)
            {
                aboveThreshold[(dy * 512) + dx] = (byte)((dx & 1) == 0 ? 0 : 11);
            }
        }

        TileStats aboveStats = DenseImageMetrics.ComputeTileStats(aboveThreshold);
        Assert.True(aboveStats.StdDevs[0] > 5.0);
        Assert.Equal(
            1.0,
            DenseImageMetrics.TileNccMedian(aboveThreshold, aboveStats, aboveThreshold, aboveStats),
            10
        );
    }

    [Fact]
    public void Collapse32Normalized_UsesBlockMeansAndZeroVarianceYieldsZeroVector()
    {
        byte[] mask = new byte[256 * 256];
        int blockY = 3;
        int blockX = 5;
        for (int dy = 0; dy < 8; dy++)
        {
            for (int dx = 0; dx < 8; dx++)
            {
                mask[(((blockY * 8) + dy) * 256) + (blockX * 8) + dx] = 1;
            }
        }

        double[] normalized = DenseImageMetrics.ComputeCollapse32NormalizedFromMask(mask);
        int positiveIndex = (blockY * 32) + blockX;
        Assert.Equal(1.0, DenseImageMetrics.DotNormalized(normalized, normalized), 10);
        Assert.True(normalized[positiveIndex] > 0);
        double expectedNegative = -normalized[positiveIndex] / 1023.0;
        for (int i = 0; i < normalized.Length; i++)
        {
            if (i == positiveIndex)
            {
                continue;
            }

            Assert.Equal(expectedNegative, normalized[i], 10);
        }

        byte[] emptyMask = new byte[256 * 256];
        double[] empty = DenseImageMetrics.ComputeCollapse32NormalizedFromMask(emptyMask);
        Assert.All(empty, value => Assert.Equal(0.0, value));
    }

    [Fact]
    public void ComputeMinorityInkCropBox_MatchesPaddedFormulaAndClampsToImage()
    {
        byte[] mask = new byte[256 * 256];
        byte[] noMask = new byte[256 * 256];
        for (int y = 32; y <= 63; y++)
        {
            for (int x = 64; x <= 95; x++)
            {
                mask[(y * 256) + x] = 1;
            }
        }

        PixelBox? box = DenseImageMetrics.ComputeMinorityInkCropBox(mask, 1000, 1500);
        Assert.NotNull(box);
        Assert.Equal(241, box!.Value.Left);
        Assert.Equal(178, box.Value.Top);
        Assert.Equal(143, box.Value.Width);
        Assert.Equal(206, box.Value.Height);
        Assert.Null(DenseImageMetrics.ComputeMinorityInkCropBox(noMask, 1000, 1500));
    }

    [Fact]
    public void DenseDescriptorCodec_RoundTripsAndRejectsVersionCorruptionAndTruncation()
    {
        DenseImageDescriptor descriptor = CreateDescriptor(DenseImageClass.NearBlack);
        byte[] blob = DenseDescriptorCodec.Encode(descriptor);

        Assert.True(DenseDescriptorCodec.TryDecode(blob, out DenseImageDescriptor? decoded));
        Assert.NotNull(decoded);
        Assert.Equal(DenseImageClass.NearBlack, decoded!.Class);
        Assert.Equal(descriptor.Coarse16, decoded.Coarse16);
        Assert.Equal(descriptor.Luma256, decoded.Luma256);
        Assert.Equal(descriptor.Luma512, decoded.Luma512);
        Assert.Equal(descriptor.Luma512Crop, decoded.Luma512Crop);
        // Compressing constant-ish data keeps the blob far below the raw ~590 KiB payload.
        Assert.True(blob.Length < DenseDescriptorCodec.PayloadLength / 2);

        byte[] wrongVersion = (byte[])blob.Clone();
        wrongVersion[4] = (byte)(DenseDescriptorCodec.FormatVersion + 1);
        Assert.False(DenseDescriptorCodec.TryDecode(wrongVersion, out _));

        byte[] corruptPayload = (byte[])blob.Clone();
        corruptPayload[blob.Length / 2] ^= 0xFF;
        Assert.False(DenseDescriptorCodec.TryDecode(corruptPayload, out _));

        byte[] truncated = blob[..(blob.Length / 2)];
        Assert.False(DenseDescriptorCodec.TryDecode(truncated, out _));
        Assert.False(DenseDescriptorCodec.TryDecode(null, out _));
    }

    [Fact]
    public void DenseDescriptorCodec_HeaderCarriesClassAndTryReadClassValidatesWithoutInflating()
    {
        foreach (DenseImageClass imageClass in Enum.GetValues<DenseImageClass>())
        {
            DenseImageDescriptor descriptor = CreateDescriptor(imageClass);
            byte[] blob = DenseDescriptorCodec.Encode(descriptor);

            // Header layout: magic (4) + version (1) + class (1) + length (4) + checksum (4).
            Assert.Equal((byte)'M', blob[0]);
            Assert.Equal((byte)'I', blob[1]);
            Assert.Equal((byte)'D', blob[2]);
            Assert.Equal((byte)'D', blob[3]);
            Assert.Equal(DenseDescriptorCodec.FormatVersion, blob[4]);
            Assert.Equal((byte)imageClass, blob[5]);
            Assert.Equal(
                DenseDescriptorCodec.PayloadLength,
                BinaryPrimitives.ReadInt32LittleEndian(blob.AsSpan(6, 4))
            );

            Assert.True(DenseDescriptorCodec.TryReadClass(blob, out DenseImageClass readClass));
            Assert.Equal(imageClass, readClass);
            Assert.True(DenseDescriptorCodec.TryDecode(blob, out DenseImageDescriptor? decoded));
            Assert.Equal(imageClass, decoded!.Class);
        }

        byte[] ordinary = DenseDescriptorCodec.Encode(CreateDescriptor(DenseImageClass.Ordinary));

        // A header class that disagrees with the payload class is corrupt.
        byte[] mismatched = (byte[])ordinary.Clone();
        mismatched[5] = (byte)DenseImageClass.Empty;
        Assert.True(DenseDescriptorCodec.TryReadClass(mismatched, out DenseImageClass headerClass));
        Assert.Equal(DenseImageClass.Empty, headerClass);
        Assert.False(DenseDescriptorCodec.TryDecode(mismatched, out _));

        // Header-only validation rejects bad blobs without inflating the payload.
        Assert.False(DenseDescriptorCodec.TryReadClass(null, out _));
        Assert.False(DenseDescriptorCodec.TryReadClass([1, 2, 3], out _));
        Assert.False(DenseDescriptorCodec.TryReadClass(ordinary[..10], out _));

        byte[] wrongMagic = (byte[])ordinary.Clone();
        wrongMagic[0] = (byte)'X';
        Assert.False(DenseDescriptorCodec.TryReadClass(wrongMagic, out _));

        byte[] wrongVersion = (byte[])ordinary.Clone();
        wrongVersion[4] = (byte)(DenseDescriptorCodec.FormatVersion + 1);
        Assert.False(DenseDescriptorCodec.TryReadClass(wrongVersion, out _));
        Assert.False(DenseDescriptorCodec.TryDecode(wrongVersion, out _));

        byte[] wrongLength = (byte[])ordinary.Clone();
        BinaryPrimitives.WriteInt32LittleEndian(
            wrongLength.AsSpan(6, 4),
            DenseDescriptorCodec.PayloadLength - 1
        );
        Assert.False(DenseDescriptorCodec.TryReadClass(wrongLength, out _));

        byte[] undefinedClass = (byte[])ordinary.Clone();
        undefinedClass[5] = 99;
        Assert.False(DenseDescriptorCodec.TryReadClass(undefinedClass, out _));
        Assert.False(DenseDescriptorCodec.TryDecode(undefinedClass, out _));
    }

    [Fact]
    public void CoarseDescriptorCodec_RoundTripsAndRejectsInvalidBlobs()
    {
        byte[] grid = Enumerable.Range(0, 256).Select(i => (byte)(i % 251)).ToArray();
        byte[] blob = CoarseDescriptorCodec.Encode(DenseImageClass.LowInk, grid);

        Assert.Equal(258, blob.Length);
        Assert.Equal(CoarseDescriptorCodec.FormatVersion, blob[0]);
        Assert.Equal((byte)DenseImageClass.LowInk, blob[1]);
        Assert.True(
            CoarseDescriptorCodec.TryParse(blob, out DenseImageClass cls, out byte[]? parsed)
        );
        Assert.Equal(DenseImageClass.LowInk, cls);
        Assert.Equal(grid, parsed);

        byte[] wrongVersion = (byte[])blob.Clone();
        wrongVersion[0] = 2;
        Assert.False(CoarseDescriptorCodec.TryParse(wrongVersion, out _, out _));

        byte[] unknownClass = (byte[])blob.Clone();
        unknownClass[1] = 99;
        Assert.False(CoarseDescriptorCodec.TryParse(unknownClass, out _, out _));

        Assert.False(CoarseDescriptorCodec.TryParse(blob[..^1], out _, out _));
        Assert.False(CoarseDescriptorCodec.TryParse(null, out _, out _));
    }

    private static DenseImageDescriptor CreateDescriptor(DenseImageClass imageClass)
    {
        byte[] coarse = Enumerable.Range(0, 256).Select(i => (byte)((i * 3) % 255)).ToArray();
        byte[] luma256 = Enumerable.Range(0, 256 * 256).Select(i => (byte)(i % 251)).ToArray();
        byte[] luma512 = Enumerable
            .Range(0, 512 * 512)
            .Select(i => (byte)((i * 7) % 250))
            .ToArray();
        byte[] crop = Enumerable.Range(0, 512 * 512).Select(i => (byte)((i * 11) % 249)).ToArray();
        return new DenseImageDescriptor(imageClass, coarse, luma256, luma512, crop);
    }
}
