using MangaIngestWithUpscaling.Services.ImageFiltering;
using Microsoft.Extensions.Logging.Abstractions;
using NetVips;

namespace MangaIngestWithUpscaling.Tests.Services.ImageFiltering;

public class DenseImageMatchGateTests
{
    [Fact]
    public void TryMatchDense_IdenticalRescaledJpegAndSmallBlockVariantPassOrdinaryGate()
    {
        byte[] page = CreatePage(900, 1200, seed: 42);
        var pageDescriptor = new PreparedDenseDescriptor(
            DenseImageDescriptorFactory.CreateFromImageBytes(page)
        );
        Assert.Equal(DenseImageClass.Ordinary, pageDescriptor.Class);

        byte[] rescaled = ResizePng(page, 0.75);
        byte[] jpeg = Jpeg(page, 20);
        byte[] blockVariant = AddCentralHomogeneousBlock(page, fraction: 0.01);

        // The block variant is the dense-only case: a visible homogeneous block shifts the pHash
        // by more than the pHash gate while dense luminance still confirms the page.
        var hasher = new NetVipsPerceptualHash();
        ulong pageHash = hasher.Hash(page, NullLogger.Instance);
        ulong blockHash = hasher.Hash(blockVariant, NullLogger.Instance);
        Assert.True(
            NetVipsPerceptualHash.CalculateHammingDistance(pageHash, blockHash)
                > ImageFilterMatchPolicy.MaxPerceptualHashHammingDistance
        );

        foreach (byte[] variant in new[] { page, rescaled, jpeg, blockVariant })
        {
            var filterDescriptor = new PreparedDenseDescriptor(
                DenseImageDescriptorFactory.CreateFromImageBytes(variant)
            );
            Assert.True(
                DenseImageMatchPolicy.TryMatchDense(
                    pageDescriptor,
                    filterDescriptor,
                    out DenseMatchResult result
                ),
                $"variant should pass dense gate, got {result}"
            );
            Assert.Equal("Ordinary", result.Reason);
            Assert.True(result.GlobalNcc512 >= DenseImageMatchPolicy.GlobalNcc512Threshold);
            Assert.True(result.TileNccMedian >= DenseImageMatchPolicy.TileNccMedianThreshold);
            Assert.True(result.GradientCosine >= DenseImageMatchPolicy.GradientCosineThreshold);
        }

        // The block variant also stays a coarse candidate (the fast path must select it).
        double[] pageCoarse = DenseImageMetrics.NormalizeBytesToUnitVector(
            DenseImageDescriptorFactory.CreateFromImageBytes(page).Coarse16
        );
        DenseImageDescriptor blockDescriptor = DenseImageDescriptorFactory.CreateFromImageBytes(
            blockVariant
        );
        Assert.True(
            DenseImageMatchPolicy.IsCoarseCandidate(
                blockDescriptor.Class,
                blockDescriptor.Coarse16,
                DenseImageClass.Ordinary,
                pageCoarse,
                out double ncc16
            )
        );
        Assert.True(ncc16 >= DenseImageMatchPolicy.CoarseNcc16Threshold);
    }

    [Fact]
    public void TryMatchDense_UnrelatedImageFailsAllGates()
    {
        byte[] page = CreatePage(900, 1200, seed: 42);
        byte[] unrelated = CreatePage(900, 1200, seed: 99);
        var pagePrepared = new PreparedDenseDescriptor(
            DenseImageDescriptorFactory.CreateFromImageBytes(page)
        );
        var unrelatedPrepared = new PreparedDenseDescriptor(
            DenseImageDescriptorFactory.CreateFromImageBytes(unrelated)
        );

        Assert.False(
            DenseImageMatchPolicy.TryMatchDense(
                pagePrepared,
                unrelatedPrepared,
                out DenseMatchResult result
            )
        );
        Assert.Equal("OrdinaryRejected", result.Reason);
        Assert.True(result.GlobalNcc512 < DenseImageMatchPolicy.GlobalNcc512Threshold);
        // The global gate fails first, so the tile and gradient metrics are never computed.
        Assert.Equal(0d, result.TileNccMedian);
        Assert.Equal(0d, result.GradientCosine);
    }

    [Fact]
    public void TryMatchDense_GlobalPassesButInformativeTileFailsShortCircuitsBeforeGradient()
    {
        const int grid = 512;
        const int tileSize = 64;
        const int tilesPerSide = grid / tileSize;
        byte[] pageLuma = new byte[grid * grid];
        byte[] filterLuma = new byte[grid * grid];
        for (int ty = 0; ty < tilesPerSide; ty++)
        {
            for (int tx = 0; tx < tilesPerSide; tx++)
            {
                int tileIndex = (ty * tilesPerSide) + tx;
                bool informative = tileIndex == 0;
                int baseValue = informative ? 0 : tileIndex * 3;
                for (int dy = 0; dy < tileSize; dy++)
                {
                    int rowOffset = ((ty * tileSize) + dy) * grid + (tx * tileSize);
                    for (int dx = 0; dx < tileSize; dx++)
                    {
                        byte pageValue;
                        byte filterValue;
                        if (informative)
                        {
                            // A 0/30 checkerboard has page-side stddev 15 (> 5), so this tile is
                            // informative; the filter is its exact inverse, giving tile NCC -1.
                            bool high = ((dx + dy) & 1) == 0;
                            pageValue = high ? (byte)30 : (byte)0;
                            filterValue = high ? (byte)0 : (byte)30;
                        }
                        else
                        {
                            // A local 0..14 ramp keeps every other tile's page stddev at ~4.3
                            // (<= 5, not informative), while the per-tile base makes the global
                            // variance large. The two sides match here, so global NCC stays high.
                            pageValue = (byte)(baseValue + (dx % 15));
                            filterValue = pageValue;
                        }

                        pageLuma[rowOffset + dx] = pageValue;
                        filterLuma[rowOffset + dx] = filterValue;
                    }
                }
            }
        }

        var page = new PreparedDenseDescriptor(
            new DenseImageDescriptor(
                DenseImageClass.Ordinary,
                new byte[256],
                new byte[256 * 256],
                pageLuma,
                new byte[512 * 512]
            )
        );
        var filter = new PreparedDenseDescriptor(
            new DenseImageDescriptor(
                DenseImageClass.Ordinary,
                new byte[256],
                new byte[256 * 256],
                filterLuma,
                new byte[512 * 512]
            )
        );

        Assert.False(
            DenseImageMatchPolicy.TryMatchDense(page, filter, out DenseMatchResult result)
        );
        Assert.Equal("OrdinaryRejected", result.Reason);
        Assert.True(
            result.GlobalNcc512 >= DenseImageMatchPolicy.GlobalNcc512Threshold,
            $"global={result.GlobalNcc512}"
        );
        Assert.True(
            result.TileNccMedian < DenseImageMatchPolicy.TileNccMedianThreshold,
            $"tile={result.TileNccMedian}"
        );
        // The tile gate rejects before the gradient field is touched.
        Assert.Equal(0d, result.GradientCosine);
    }

    [Fact]
    public void TryMatchDense_BlankWhiteAndBlackPagesAreEmptyAndNeverMatch()
    {
        foreach (byte value in new byte[] { 0, 255 })
        {
            byte[] pixels = Enumerable.Repeat(value, 900 * 1200).ToArray();
            using Image image = Image.NewFromMemory(pixels, 900, 1200, 1, Enums.BandFormat.Uchar);
            byte[] png = image.PngsaveBuffer();
            DenseImageDescriptor descriptor = DenseImageDescriptorFactory.CreateFromImageBytes(png);
            Assert.Equal(DenseImageClass.Empty, descriptor.Class);

            var prepared = new PreparedDenseDescriptor(descriptor);
            Assert.False(DenseImageMatchPolicy.TryMatchDense(prepared, prepared, out _));
            Assert.Equal(
                DenseImageClass.Empty,
                DenseImageDescriptorFactory.ClassifyImageBytes(png)
            );
        }
    }

    [Fact]
    public void TryMatchDense_NearBlackPatternVariantsPassViaNearBlackBranch()
    {
        byte[] page = CreateNearBlackPage(900, 1200, seed: 7);
        var pagePrepared = new PreparedDenseDescriptor(
            DenseImageDescriptorFactory.CreateFromImageBytes(page)
        );
        Assert.Equal(DenseImageClass.NearBlack, pagePrepared.Class);

        foreach (
            byte[] variant in new[]
            {
                page,
                ResizePng(page, 0.75),
                ResizePng(page, 0.5),
                Jpeg(page, 70),
            }
        )
        {
            var variantPrepared = new PreparedDenseDescriptor(
                DenseImageDescriptorFactory.CreateFromImageBytes(variant)
            );
            Assert.Equal(DenseImageClass.NearBlack, variantPrepared.Class);
            Assert.True(
                DenseImageMatchPolicy.TryMatchDense(
                    pagePrepared,
                    variantPrepared,
                    out DenseMatchResult result
                ),
                $"near-black variant should match, got {result}"
            );
            Assert.StartsWith("NearBlack", result.Reason);
            Assert.True(
                result.CropNcc >= DenseImageMatchPolicy.NearBlackCropNccThreshold
                    || result.Collapse32Ncc >= DenseImageMatchPolicy.NearBlackCollapse32NccThreshold
            );
        }
    }

    [Fact]
    public void TryMatchDense_LowInkPatternVariantsPassViaLowInkBranch()
    {
        byte[] page = CreateLowInkPage(900, 1200, seed: 9);
        var pagePrepared = new PreparedDenseDescriptor(
            DenseImageDescriptorFactory.CreateFromImageBytes(page)
        );
        Assert.Equal(DenseImageClass.LowInk, pagePrepared.Class);

        foreach (byte[] variant in new[] { page, ResizePng(page, 0.75), Jpeg(page, 70) })
        {
            var variantPrepared = new PreparedDenseDescriptor(
                DenseImageDescriptorFactory.CreateFromImageBytes(variant)
            );
            Assert.Equal(DenseImageClass.LowInk, variantPrepared.Class);
            Assert.True(
                DenseImageMatchPolicy.TryMatchDense(
                    pagePrepared,
                    variantPrepared,
                    out DenseMatchResult result
                ),
                $"low-ink variant should match, got {result}"
            );
            Assert.Equal("LowInk", result.Reason);
            Assert.True(result.Collapse32Ncc >= DenseImageMatchPolicy.LowInkCollapse32NccThreshold);
            Assert.True(result.GlobalNcc512 >= DenseImageMatchPolicy.LowInkGlobalNcc512Threshold);
        }
    }

    internal static byte[] CreatePage(int width, int height, int seed)
    {
        byte[] rgb = CreateGrayRgb(width, height);
        uint state = (uint)seed;
        for (int i = 0; i < width * height; i++)
        {
            state = unchecked((state * 1664525u) + 1013904223u);
            byte value = (byte)(225 + (state % 25));
            SetGray(rgb, i, value);
        }

        var rects = new List<(int X0, int Y0, int X1, int Y1)>();
        uint rectState = unchecked(((uint)seed * 2654435761u) + 17u);
        int blockWidth = width / 6;
        int blockHeight = height / 12;
        for (int k = 0; k < 14; k++)
        {
            rectState = unchecked((rectState * 1664525u) + 1013904223u);
            int x0 = (int)(rectState % (uint)Math.Max(1, width - blockWidth));
            rectState = unchecked((rectState * 1664525u) + 1013904223u);
            int y0 = (int)(rectState % (uint)Math.Max(1, height - blockHeight));
            rects.Add((x0, y0, x0 + blockWidth, y0 + blockHeight));
        }

        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                bool ink = false;
                foreach ((int x0, int y0, int x1, int y1) in rects)
                {
                    if (x < x0 || x >= x1 || y < y0 || y >= y1)
                    {
                        continue;
                    }

                    int dx = x - x0;
                    int dy = y - y0;
                    ink = ((dx / 6) + (dy / 8)) % 3 != 0;
                    break;
                }

                if (!ink)
                {
                    continue;
                }

                uint noise = unchecked((uint)((x * 73856093) ^ (y * 19349663) ^ (seed * 83492791)));
                SetGray(rgb, (y * width) + x, (byte)(20 + (noise % 40)));
            }
        }

        return EncodePng(rgb, width, height);
    }

    internal static byte[] CreateNearBlackPage(int width, int height, int seed)
    {
        byte[] rgb = CreateGrayRgb(width, height);
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                bool light =
                    (x >= width * 3 / 4 && x < width * 7 / 8 && y >= height / 10 && y < height / 5)
                    || (x >= width / 10 && x < width / 8 && y >= height / 2 && y < height * 9 / 10);
                uint noise = unchecked((uint)((x * 73856093) ^ (y * 19349663) ^ (seed * 83492791)));
                byte value = light ? (byte)(230 + (noise % 25)) : (byte)(noise % 16);
                SetGray(rgb, (y * width) + x, value);
            }
        }

        return EncodePng(rgb, width, height);
    }

    internal static byte[] CreateLowInkPage(int width, int height, int seed)
    {
        byte[] rgb = CreateGrayRgb(width, height);
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                bool dark =
                    x >= width * 4 / 5
                    && x < (width * 4 / 5) + (width / 15)
                    && y >= height * 3 / 4
                    && y < (height * 3 / 4) + (height / 20);
                uint noise = unchecked((uint)((x * 73856093) ^ (y * 19349663) ^ (seed * 83492791)));
                byte value = dark ? (byte)(5 + (noise % 30)) : (byte)(225 + (noise % 27));
                SetGray(rgb, (y * width) + x, value);
            }
        }

        return EncodePng(rgb, width, height);
    }

    internal static byte[] ResizePng(byte[] png, double scale)
    {
        using Image image = Image.NewFromBuffer(png);
        using Image resized = image.Resize(scale, kernel: Enums.Kernel.Lanczos3);
        return resized.PngsaveBuffer();
    }

    internal static byte[] Jpeg(byte[] png, int quality)
    {
        using Image image = Image.NewFromBuffer(png);
        return image.WriteToBuffer($".jpg[Q={quality}]");
    }

    internal static byte[] AddCentralHomogeneousBlock(byte[] png, double fraction)
    {
        using Image image = Image.NewFromBuffer(png);
        int blockWidth = (int)(image.Width * Math.Sqrt(fraction));
        int blockHeight = (int)(image.Height * Math.Sqrt(fraction));
        using Image block = Image.Black(blockWidth, blockHeight) + 20;
        using Image composited = image.Composite(
            block,
            Enums.BlendMode.Over,
            (image.Width - blockWidth) / 2,
            (image.Height - blockHeight) / 2
        );
        return composited.PngsaveBuffer();
    }

    private static byte[] CreateGrayRgb(int width, int height) => new byte[width * height * 3];

    private static void SetGray(byte[] rgb, int pixelIndex, byte value)
    {
        int offset = pixelIndex * 3;
        rgb[offset] = value;
        rgb[offset + 1] = value;
        rgb[offset + 2] = value;
    }

    private static byte[] EncodePng(byte[] rgb, int width, int height)
    {
        using Image image = Image.NewFromMemory(rgb, width, height, 3, Enums.BandFormat.Uchar);
        return image.PngsaveBuffer();
    }
}
