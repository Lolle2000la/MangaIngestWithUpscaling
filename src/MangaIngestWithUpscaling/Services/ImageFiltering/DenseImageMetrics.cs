namespace MangaIngestWithUpscaling.Services.ImageFiltering;

/// <summary>Precomputed mean and inverse L2 norm of a luminance grid.</summary>
/// <param name="Mean">Arithmetic mean of the grid values.</param>
/// <param name="InverseNorm">
/// Reciprocal of the centered L2 norm, or <c>0</c> when the grid is constant (zero variance).
/// </param>
public readonly record struct ByteGridStats(double Mean, double InverseNorm);

/// <summary>Per-tile statistics of a 512x512 luminance grid split into 8x8 tiles of 64x64.</summary>
/// <param name="Means">Mean luminance of each tile in row-major tile order.</param>
/// <param name="InverseNorms">Reciprocal centered norm of each tile, 0 for a constant tile.</param>
/// <param name="StdDevs">Population standard deviation (ddof=0) of each tile on the 0..255 scale.</param>
public sealed record TileStats(double[] Means, double[] InverseNorms, double[] StdDevs);

/// <summary>Half-open pixel rectangle in full-resolution image coordinates.</summary>
public readonly record struct PixelBox(int Left, int Top, int Width, int Height);

/// <summary>
/// Pure dense-descriptor math matching the measurement study's Python reference
/// (<c>descriptors.py</c> / <c>task2_features.py</c>): Pearson NCC, per-tile NCC with a
/// page-side informative-tile threshold, numpy-compatible gradient-magnitude cosine, Otsu ink
/// classification and the minority-ink collapse/bbox helpers.
/// </summary>
public static class DenseImageMetrics
{
    /// <summary>Coarse grid dimension (16x16).</summary>
    public const int Grid16 = 16;

    /// <summary>Otsu grid dimension (256x256).</summary>
    public const int Grid256 = 256;

    /// <summary>Fine grid dimension (512x512).</summary>
    public const int Grid512 = 512;

    /// <summary>Tile side length on the 512 grid (64x64 tiles).</summary>
    public const int TileSize = 64;

    /// <summary>Number of tiles per side on the 512 grid.</summary>
    public const int TileGrid = Grid512 / TileSize;

    /// <summary>Collapse map side length (32x32 blocks of 8x8 on the 256 grid).</summary>
    public const int CollapseGrid = 32;

    /// <summary>Block side length of one collapse cell on the 256 grid.</summary>
    public const int CollapseBlockSize = Grid256 / CollapseGrid;

    /// <summary>Builds the 256-bin histogram of the 0..255 luminance bytes.</summary>
    public static int[] BuildHistogram256(ReadOnlySpan<byte> luma256)
    {
        int[] histogram = new int[256];
        foreach (byte value in luma256)
        {
            histogram[value]++;
        }

        return histogram;
    }

    /// <summary>
    /// Replicates <c>descriptors.py::otsu_threshold</c> exactly: 256-bin histogram over 0..255,
    /// loop t=0..255 accumulating the foreground weight, stop when the remaining weight is 0 and
    /// default to 128. The updates happen in the same order as the Python reference.
    /// </summary>
    public static int OtsuThreshold(ReadOnlySpan<int> histogram)
    {
        if (histogram.Length != 256)
        {
            throw new ArgumentException("The histogram must have 256 bins.", nameof(histogram));
        }

        long total = 0;
        for (int i = 0; i < 256; i++)
        {
            total += histogram[i];
        }

        if (total == 0)
        {
            return 128;
        }

        double sumTotal = 0;
        for (int i = 0; i < 256; i++)
        {
            sumTotal += i * (double)histogram[i];
        }

        double sumBackground = 0;
        double weightBackground = 0;
        double bestVariance = -1;
        int bestThreshold = 128;
        for (int t = 0; t < 256; t++)
        {
            weightBackground += histogram[t];
            if (weightBackground == 0)
            {
                continue;
            }

            double weightForeground = total - weightBackground;
            if (weightForeground == 0)
            {
                break;
            }

            sumBackground += t * (double)histogram[t];
            double meanBackground = sumBackground / weightBackground;
            double meanForeground = (sumTotal - sumBackground) / weightForeground;
            double between =
                weightBackground
                * weightForeground
                * (meanBackground - meanForeground)
                * (meanBackground - meanForeground);
            if (between > bestVariance)
            {
                bestVariance = between;
                bestThreshold = t;
            }
        }

        return bestThreshold;
    }

    /// <summary>
    /// Classifies a 256x256 luminance grid from its Otsu ink fraction
    /// (<c>f = fraction(luma &lt; threshold)</c>) and minority ink fraction
    /// <c>m = min(f, 1 - f)</c>. Class order: Empty (<c>m &lt; 0.001</c>), NearBlack
    /// (<c>f &gt; 0.5</c>), LowInk (<c>m &lt; 0.0046</c>), Ordinary.
    /// </summary>
    public static DenseImageClass Classify(
        ReadOnlySpan<byte> luma256,
        out int otsuThreshold,
        out double inkFraction
    )
    {
        int[] histogram = BuildHistogram256(luma256);
        otsuThreshold = OtsuThreshold(histogram);
        int below = 0;
        foreach (byte value in luma256)
        {
            if (value < otsuThreshold)
            {
                below++;
            }
        }

        inkFraction = luma256.Length == 0 ? 0 : below / (double)luma256.Length;
        return ClassifyInkFraction(inkFraction);
    }

    /// <summary>
    /// Maps a raw Otsu ink fraction <c>f</c> to its dense class using
    /// <c>m = min(f, 1 - f)</c> and the boundaries in
    /// <see cref="DenseImageMatchPolicy" />: Empty (<c>m &lt; 0.001</c>), NearBlack
    /// (<c>f &gt; 0.5</c>), LowInk (<c>m &lt; 0.0046</c>), Ordinary.
    /// </summary>
    public static DenseImageClass ClassifyInkFraction(double inkFraction)
    {
        double minorityFraction = Math.Min(inkFraction, 1.0 - inkFraction);
        if (minorityFraction < DenseImageMatchPolicy.EmptyMinorityInkFractionThreshold)
        {
            return DenseImageClass.Empty;
        }

        if (inkFraction > DenseImageMatchPolicy.NearBlackInkFractionThreshold)
        {
            return DenseImageClass.NearBlack;
        }

        if (minorityFraction < DenseImageMatchPolicy.LowInkMinorityInkFractionThreshold)
        {
            return DenseImageClass.LowInk;
        }

        return DenseImageClass.Ordinary;
    }

    /// <summary>
    /// Returns the minority-ink boolean mask (1 = ink) for the 256 grid: ink is
    /// <c>luma &lt; otsuThreshold</c>, inverted when the raw ink fraction exceeds 0.5 so near-black
    /// pages track their sparse light content instead.
    /// </summary>
    public static byte[] BuildMinorityInkMask(
        ReadOnlySpan<byte> luma256,
        int otsuThreshold,
        double rawInkFraction
    )
    {
        bool invert = rawInkFraction > DenseImageMatchPolicy.NearBlackInkFractionThreshold;
        byte[] mask = new byte[luma256.Length];
        for (int i = 0; i < luma256.Length; i++)
        {
            bool ink = luma256[i] < otsuThreshold;
            if (invert)
            {
                ink = !ink;
            }

            mask[i] = ink ? (byte)1 : (byte)0;
        }

        return mask;
    }

    /// <summary>
    /// Computes the 32x32 minority-ink collapse map (block mean of the 8x8 blocks on the 256 grid)
    /// and returns it as a zero-mean unit-norm vector; a constant map (e.g. an empty mask) yields
    /// an all-zero vector so NCC with anything is 0.
    /// </summary>
    public static double[] ComputeCollapse32Normalized(ReadOnlySpan<byte> luma256)
    {
        Classify(luma256, out int otsuThreshold, out double inkFraction);
        byte[] mask = BuildMinorityInkMask(luma256, otsuThreshold, inkFraction);
        return ComputeCollapse32NormalizedFromMask(mask);
    }

    /// <summary>
    /// Computes the 32x32 collapse map of a 256x256 mask as a zero-mean unit-norm vector.
    /// </summary>
    public static double[] ComputeCollapse32NormalizedFromMask(ReadOnlySpan<byte> mask256)
    {
        double[] map = new double[CollapseGrid * CollapseGrid];
        for (int by = 0; by < CollapseGrid; by++)
        {
            for (int bx = 0; bx < CollapseGrid; bx++)
            {
                int sum = 0;
                for (int dy = 0; dy < CollapseBlockSize; dy++)
                {
                    int rowOffset = ((by * CollapseBlockSize) + dy) * Grid256;
                    for (int dx = 0; dx < CollapseBlockSize; dx++)
                    {
                        sum += mask256[rowOffset + (bx * CollapseBlockSize) + dx];
                    }
                }

                map[(by * CollapseGrid) + bx] =
                    sum / (double)(CollapseBlockSize * CollapseBlockSize);
            }
        }

        return NormalizeVector(map);
    }

    /// <summary>
    /// Odd-axis numpy gradient: first-order differences at the boundaries, central differences
    /// divided by 2 in the interior, then magnitude <c>sqrt(gx^2 + gy^2)</c>.
    /// </summary>
    public static float[] ComputeGradientMagnitude(ReadOnlySpan<byte> luma512)
    {
        if (luma512.Length != Grid512 * Grid512)
        {
            throw new ArgumentException("Expected a 512x512 grid.", nameof(luma512));
        }

        float[] magnitude = new float[Grid512 * Grid512];
        for (int y = 0; y < Grid512; y++)
        {
            int row = y * Grid512;
            int rowAbove = y > 0 ? row - Grid512 : row;
            int rowBelow = y < Grid512 - 1 ? row + Grid512 : row;
            for (int x = 0; x < Grid512; x++)
            {
                double gy;
                if (y == 0)
                {
                    gy = luma512[row + Grid512 + x] - luma512[row + x];
                }
                else if (y == Grid512 - 1)
                {
                    gy = luma512[row + x] - luma512[row - Grid512 + x];
                }
                else
                {
                    gy = (luma512[rowBelow + x] - luma512[rowAbove + x]) * 0.5;
                }

                double gx;
                if (x == 0)
                {
                    gx = luma512[row + 1] - luma512[row];
                }
                else if (x == Grid512 - 1)
                {
                    gx = luma512[row + Grid512 - 1] - luma512[row + Grid512 - 2];
                }
                else
                {
                    gx = (luma512[row + x + 1] - luma512[row + x - 1]) * 0.5;
                }

                magnitude[row + x] = (float)Math.Sqrt((gx * gx) + (gy * gy));
            }
        }

        return magnitude;
    }

    /// <summary>Returns the inverse L2 norm of a gradient-magnitude field, or 0 when all zero.</summary>
    public static double ComputeInverseNorm(ReadOnlySpan<float> values)
    {
        double sumSquares = 0;
        foreach (float value in values)
        {
            sumSquares += (double)value * value;
        }

        return sumSquares == 0 ? 0 : 1.0 / Math.Sqrt(sumSquares);
    }

    /// <summary>
    /// Cosine similarity between two gradient-magnitude fields, 0 when either norm is zero.
    /// </summary>
    public static double GradientCosine(
        ReadOnlySpan<float> magnitudeA,
        double inverseNormA,
        ReadOnlySpan<float> magnitudeB,
        double inverseNormB
    )
    {
        if (inverseNormA == 0 || inverseNormB == 0)
        {
            return 0;
        }

        double dot = 0;
        for (int i = 0; i < magnitudeA.Length; i++)
        {
            dot += (double)magnitudeA[i] * magnitudeB[i];
        }

        return dot * inverseNormA * inverseNormB;
    }

    /// <summary>Computes the mean and reciprocal centered norm of a byte grid.</summary>
    public static ByteGridStats ComputeByteStats(ReadOnlySpan<byte> values)
    {
        double sum = 0;
        foreach (byte value in values)
        {
            sum += value;
        }

        double mean = values.Length == 0 ? 0 : sum / values.Length;
        double sumSquares = 0;
        foreach (byte value in values)
        {
            double delta = value - mean;
            sumSquares += delta * delta;
        }

        return new ByteGridStats(mean, sumSquares == 0 ? 0 : 1.0 / Math.Sqrt(sumSquares));
    }

    /// <summary>
    /// Zero-mean unit-norm Pearson NCC between two byte grids given their precomputed stats;
    /// returns 0 when either grid is constant.
    /// </summary>
    public static double Ncc(
        ReadOnlySpan<byte> a,
        ByteGridStats statsA,
        ReadOnlySpan<byte> b,
        ByteGridStats statsB
    )
    {
        if (statsA.InverseNorm == 0 || statsB.InverseNorm == 0)
        {
            return 0;
        }

        double dot = 0;
        for (int i = 0; i < a.Length; i++)
        {
            dot += (a[i] - statsA.Mean) * (b[i] - statsB.Mean);
        }

        return dot * statsA.InverseNorm * statsB.InverseNorm;
    }

    /// <summary>
    /// Dot product of a centered byte grid against a pre-normalized (zero-mean unit-norm) vector,
    /// equivalently the NCC between the grid and the vector's source grid. Returns 0 when the byte
    /// grid is constant.
    /// </summary>
    public static double NccAgainstNormalized(
        ReadOnlySpan<byte> values,
        ByteGridStats stats,
        ReadOnlySpan<double> normalizedOther
    )
    {
        if (stats.InverseNorm == 0)
        {
            return 0;
        }

        double dot = 0;
        for (int i = 0; i < values.Length; i++)
        {
            dot += (values[i] - stats.Mean) * normalizedOther[i];
        }

        return dot * stats.InverseNorm;
    }

    /// <summary>
    /// Returns a zero-mean unit-norm copy of <paramref name="values" />, or an all-zero vector
    /// when it has zero variance.
    /// </summary>
    public static double[] NormalizeVector(ReadOnlySpan<double> values)
    {
        double[] normalized = new double[values.Length];
        if (values.Length == 0)
        {
            return normalized;
        }

        double sum = 0;
        foreach (double value in values)
        {
            sum += value;
        }

        double mean = sum / values.Length;
        double sumSquares = 0;
        for (int i = 0; i < values.Length; i++)
        {
            double centered = values[i] - mean;
            normalized[i] = centered;
            sumSquares += centered * centered;
        }

        if (sumSquares == 0)
        {
            return new double[values.Length];
        }

        double inverseNorm = 1.0 / Math.Sqrt(sumSquares);
        for (int i = 0; i < normalized.Length; i++)
        {
            normalized[i] *= inverseNorm;
        }

        return normalized;
    }

    /// <summary>
    /// Returns a zero-mean unit-norm vector of a byte grid, or an all-zero vector when the grid is
    /// constant.
    /// </summary>
    public static double[] NormalizeBytesToUnitVector(ReadOnlySpan<byte> values)
    {
        double[] vector = new double[values.Length];
        for (int i = 0; i < values.Length; i++)
        {
            vector[i] = values[i];
        }

        return NormalizeVector(vector);
    }

    /// <summary>Dot product of two normalized vectors (the NCC of their source grids).</summary>
    public static double DotNormalized(ReadOnlySpan<double> a, ReadOnlySpan<double> b)
    {
        double dot = 0;
        for (int i = 0; i < a.Length; i++)
        {
            dot += a[i] * b[i];
        }

        return dot;
    }

    /// <summary>Computes per-tile means, inverse norms and population standard deviations.</summary>
    public static TileStats ComputeTileStats(ReadOnlySpan<byte> luma512)
    {
        if (luma512.Length != Grid512 * Grid512)
        {
            throw new ArgumentException("Expected a 512x512 grid.", nameof(luma512));
        }

        int tileCount = TileGrid * TileGrid;
        double[] means = new double[tileCount];
        double[] inverseNorms = new double[tileCount];
        double[] stdDevs = new double[tileCount];
        const int tilePixels = TileSize * TileSize;
        for (int ty = 0; ty < TileGrid; ty++)
        {
            for (int tx = 0; tx < TileGrid; tx++)
            {
                int tileIndex = (ty * TileGrid) + tx;
                long sum = 0;
                for (int dy = 0; dy < TileSize; dy++)
                {
                    int rowOffset = ((ty * TileSize) + dy) * Grid512 + (tx * TileSize);
                    for (int dx = 0; dx < TileSize; dx++)
                    {
                        sum += luma512[rowOffset + dx];
                    }
                }

                double mean = sum / (double)tilePixels;
                double sumSquares = 0;
                for (int dy = 0; dy < TileSize; dy++)
                {
                    int rowOffset = ((ty * TileSize) + dy) * Grid512 + (tx * TileSize);
                    for (int dx = 0; dx < TileSize; dx++)
                    {
                        double delta = luma512[rowOffset + dx] - mean;
                        sumSquares += delta * delta;
                    }
                }

                means[tileIndex] = mean;
                inverseNorms[tileIndex] = sumSquares == 0 ? 0 : 1.0 / Math.Sqrt(sumSquares);
                stdDevs[tileIndex] = Math.Sqrt(sumSquares / tilePixels);
            }
        }

        return new TileStats(means, inverseNorms, stdDevs);
    }

    /// <summary>
    /// Tile NCC median over the tiles whose page-side population standard deviation exceeds 5.0
    /// (matching <c>descriptors.py::tile_ncc</c> with the page as the first image). Even counts
    /// average the two middle scores; no informative tiles yields 0.
    /// </summary>
    public static double TileNccMedian(
        ReadOnlySpan<byte> pageLuma512,
        TileStats pageStats,
        ReadOnlySpan<byte> filterLuma512,
        TileStats filterStats
    )
    {
        int tileCount = TileGrid * TileGrid;
        Span<double> scores = stackalloc double[tileCount];
        int count = 0;
        for (int ty = 0; ty < TileGrid; ty++)
        {
            for (int tx = 0; tx < TileGrid; tx++)
            {
                int tileIndex = (ty * TileGrid) + tx;
                if (
                    pageStats.StdDevs[tileIndex]
                    <= DenseImageMatchPolicy.InformativeTileStdDevThreshold
                )
                {
                    continue;
                }

                double pageMean = pageStats.Means[tileIndex];
                double filterMean = filterStats.Means[tileIndex];
                double dot = 0;
                for (int dy = 0; dy < TileSize; dy++)
                {
                    int rowOffset = ((ty * TileSize) + dy) * Grid512 + (tx * TileSize);
                    for (int dx = 0; dx < TileSize; dx++)
                    {
                        int index = rowOffset + dx;
                        dot +=
                            (pageLuma512[index] - pageMean) * (filterLuma512[index] - filterMean);
                    }
                }

                double pageInv = pageStats.InverseNorms[tileIndex];
                double filterInv = filterStats.InverseNorms[tileIndex];
                scores[count++] = pageInv == 0 || filterInv == 0 ? 0 : dot * pageInv * filterInv;
            }
        }

        if (count == 0)
        {
            return 0;
        }

        Span<double> used = scores[..count];
        used.Sort();
        if ((count & 1) == 1)
        {
            return used[count / 2];
        }

        return (used[(count / 2) - 1] + used[count / 2]) / 2.0;
    }

    /// <summary>
    /// Computes the full-resolution crop box of the minority-ink mask on the 256 grid, padded by
    /// 5% of the longer side, matching <c>task2_features.py</c>. Returns null when the mask is
    /// empty.
    /// </summary>
    public static PixelBox? ComputeMinorityInkCropBox(
        ReadOnlySpan<byte> mask256,
        int imageWidth,
        int imageHeight
    )
    {
        if (mask256.Length != Grid256 * Grid256)
        {
            throw new ArgumentException("Expected a 256x256 mask.", nameof(mask256));
        }

        int minX = int.MaxValue;
        int maxX = -1;
        int minY = int.MaxValue;
        int maxY = -1;
        for (int y = 0; y < Grid256; y++)
        {
            int rowOffset = y * Grid256;
            for (int x = 0; x < Grid256; x++)
            {
                if (mask256[rowOffset + x] == 0)
                {
                    continue;
                }

                if (x < minX)
                {
                    minX = x;
                }

                if (x > maxX)
                {
                    maxX = x;
                }

                if (y < minY)
                {
                    minY = y;
                }

                if (y > maxY)
                {
                    maxY = y;
                }
            }
        }

        if (maxX < 0)
        {
            return null;
        }

        double x0 = (minX / (double)Grid256) * imageWidth;
        double x1 = ((maxX + 1) / (double)Grid256) * imageWidth;
        double y0 = (minY / (double)Grid256) * imageHeight;
        double y1 = ((maxY + 1) / (double)Grid256) * imageHeight;
        double pad = 0.05 * Math.Max(x1 - x0, y1 - y0);
        int left = Math.Max(0, (int)Math.Round(x0 - pad));
        int top = Math.Max(0, (int)Math.Round(y0 - pad));
        int right = Math.Min(imageWidth, (int)Math.Round(x1 + pad));
        int bottom = Math.Min(imageHeight, (int)Math.Round(y1 + pad));
        if (right <= left || bottom <= top)
        {
            return null;
        }

        return new PixelBox(left, top, right - left, bottom - top);
    }
}
