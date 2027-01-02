using System.Runtime.CompilerServices;
using MangaIngestWithUpscaling.Data.LibraryManagement;

namespace MangaIngestWithUpscaling.Services.ImageFiltering;

/// <summary>
/// Result of the full dense luminance gate for one page/filter pair. The scores are populated only
/// for the metrics evaluated on the selected branch; unused metrics stay 0. The ordinary branch
/// short-circuits: once the global NCC or the tile median fails its gate, later metrics
/// (gradients, and for the tile gate any further tile work) are not computed and stay 0.
/// </summary>
/// <param name="IsMatch">Whether the selected branch accepted the pair.</param>
/// <param name="Reason">Branch and rule that decided the result (for logging and tests).</param>
/// <param name="GlobalNcc512">Global Pearson NCC on the 512x512 luminance grid.</param>
/// <param name="TileNccMedian">Median NCC over the informative 64x64 tiles of the 512 grid.</param>
/// <param name="GradientCosine">Cosine of the 512 gradient-magnitude fields.</param>
/// <param name="CropNcc">NCC of the minority-ink bounding-box 512 crops.</param>
/// <param name="Collapse32Ncc">NCC of the 32x32 minority-ink collapse maps.</param>
public readonly record struct DenseMatchResult(
    bool IsMatch,
    string Reason,
    double GlobalNcc512,
    double TileNccMedian,
    double GradientCosine,
    double CropNcc,
    double Collapse32Ncc
);

/// <summary>
/// Prepared in-memory view of a <see cref="DenseImageDescriptor" /> with lazily computed metric
/// statistics so the 512 grids are normalized at most once per descriptor. The lazy fields are
/// thread-safe because cached prepared descriptors are shared across parallel chapter scans.
/// </summary>
public sealed class PreparedDenseDescriptor
{
    private readonly DenseImageDescriptor _descriptor;
    private readonly Lazy<ByteGridStats> _lumaStats;
    private readonly Lazy<ByteGridStats> _cropStats;
    private readonly Lazy<TileStats> _tileStats;
    private readonly Lazy<(float[] Magnitude, double InverseNorm)> _gradient;
    private readonly Lazy<double[]> _collapse32Normalized;
    private readonly Lazy<double[]> _coarse16Normalized;

    /// <summary>Wraps a full descriptor for matching.</summary>
    public PreparedDenseDescriptor(DenseImageDescriptor descriptor)
    {
        _descriptor = descriptor ?? throw new ArgumentNullException(nameof(descriptor));
        _lumaStats = new Lazy<ByteGridStats>(() =>
            DenseImageMetrics.ComputeByteStats(_descriptor.Luma512)
        );
        _cropStats = new Lazy<ByteGridStats>(() =>
            DenseImageMetrics.ComputeByteStats(_descriptor.Luma512Crop)
        );
        _tileStats = new Lazy<TileStats>(() =>
            DenseImageMetrics.ComputeTileStats(_descriptor.Luma512)
        );
        _gradient = new Lazy<(float[] Magnitude, double InverseNorm)>(() =>
        {
            float[] magnitude = DenseImageMetrics.ComputeGradientMagnitude(_descriptor.Luma512);
            return (magnitude, DenseImageMetrics.ComputeInverseNorm(magnitude));
        });
        _collapse32Normalized = new Lazy<double[]>(() =>
            DenseImageMetrics.ComputeCollapse32Normalized(_descriptor.Luma256)
        );
        _coarse16Normalized = new Lazy<double[]>(() =>
            DenseImageMetrics.NormalizeBytesToUnitVector(_descriptor.Coarse16)
        );
    }

    /// <summary>Content class of this image.</summary>
    public DenseImageClass Class => _descriptor.Class;

    internal byte[] Coarse16 => _descriptor.Coarse16;

    internal byte[] Luma512 => _descriptor.Luma512;

    internal byte[] Luma512Crop => _descriptor.Luma512Crop;

    internal ByteGridStats Luma512Stats => _lumaStats.Value;

    internal ByteGridStats CropStats => _cropStats.Value;

    internal TileStats TileStats => _tileStats.Value;

    internal (float[] Magnitude, double InverseNorm) Gradient => _gradient.Value;

    internal double[] Collapse32Normalized => _collapse32Normalized.Value;

    internal double[] Coarse16Normalized => _coarse16Normalized.Value;
}

/// <summary>
/// Prepared filter-side coarse descriptor for the DB fast path: only the class and the normalized
/// 16x16 luminance vector are kept after decoding the filter's dense blob once.
/// </summary>
/// <param name="Filter">The filter entity this descriptor belongs to.</param>
/// <param name="Class">Content class of the filter image.</param>
/// <param name="Coarse16Normalized">Zero-mean unit-norm 16x16 luminance vector.</param>
public sealed record PreparedCoarseFilter(
    FilteredImage Filter,
    DenseImageClass Class,
    double[] Coarse16Normalized
);

/// <summary>Filter paired with its prepared full dense descriptor for the archive scan path.</summary>
/// <param name="Filter">The filter entity this descriptor belongs to.</param>
/// <param name="Descriptor">Prepared dense descriptor of the filter image.</param>
public sealed record PreparedDenseFilter(FilteredImage Filter, PreparedDenseDescriptor Descriptor);

/// <summary>
/// Shared dense luminance matching policy for both the full archive scan
/// (<see cref="ImageFilterService" />) and the DB-only fast path
/// (<see cref="Services.BackgroundTaskQueue.Tasks.ApplyImageFiltersTask" />). Thresholds and
/// class boundaries are named constants measured against the live library; both paths call these
/// methods so the coarse candidate screen and the full gate can never disagree.
/// </summary>
public static class DenseImageMatchPolicy
{
    // Filter descriptor blobs are immutable arrays shared by reference across chapters; caching by
    // reference avoids re-inflating and re-verifying ~590 KiB per candidate chapter. Failed decodes
    // are never cached. The table holds keys weakly, so dropped blobs do not leak.
    private static readonly ConditionalWeakTable<byte[], CachedDenseDescriptor> DescriptorCache =
        new();

    private sealed class CachedDenseDescriptor
    {
        public CachedDenseDescriptor(DenseImageDescriptor descriptor)
        {
            Descriptor = descriptor;
            Prepared = new PreparedDenseDescriptor(descriptor);
        }

        public DenseImageDescriptor Descriptor { get; }

        public PreparedDenseDescriptor Prepared { get; }
    }

    // --- Class boundaries (Otsu ink fraction on the 256 grid, m = min(f, 1 - f)) ---

    /// <summary>
    /// Minority ink below 0.1% is treated as information-free (measured: pure blanks have f=0).
    /// Such pages are never perceptually or densely auto-deleted, only exact-MD5 matched.
    /// </summary>
    public const double EmptyMinorityInkFractionThreshold = 0.001;

    /// <summary>
    /// Raw ink fraction above 0.5 marks the near-black branch with an inverted minority mask
    /// (measured: the "ゼロクル" publisher-credit page has f=0.991).
    /// </summary>
    public const double NearBlackInkFractionThreshold = 0.5;

    /// <summary>
    /// The 0.001..0.0046 minority-ink band has no calibration page in the library (smallest real
    /// non-blank ink is 0.00462), so it uses the conservative low-ink rule and fails the coarse
    /// screen open to the authoritative scan.
    /// </summary>
    public const double LowInkMinorityInkFractionThreshold = 0.0046;

    // --- Ordinary branch gates (measured over all 13.48M page pairs) ---
    // Genuine-negative maxima: ncc_512 0.8724, tile_med 0.8416, grad 0.6184; positive floors:
    // 0.9859 / 0.9830 / 0.9751. Thresholds leave >0.04 margin on every metric with 0 false
    // positives on the measured corpus.

    /// <summary>Global NCC on the 512x512 luma grid; measured negative max 0.8724, positive floor 0.9859.</summary>
    public const double GlobalNcc512Threshold = 0.92;

    /// <summary>Median NCC of the informative 64x64 tiles on the 512 grid; negative max 0.8416, positive floor 0.9830.</summary>
    public const double TileNccMedianThreshold = 0.90;

    /// <summary>Cosine of the 512 gradient-magnitude fields; negative max 0.6184, positive floor 0.9751.</summary>
    public const double GradientCosineThreshold = 0.90;

    /// <summary>Page-side tile population std above which a 64x64 tile is informative.</summary>
    public const double InformativeTileStdDevThreshold = 5.0;

    // --- Near-black branch gates (inverted minority ink) ---
    // Measured on the black credit-page pair: crop NCC 0.9960, collapse32 NCC 0.9945; black-vs-
    // sparse negatives <=0.097 (crop) and <=0.758 (collapse).

    /// <summary>Minority-ink bounding-box crop NCC gate for near-black pages; measured pair 0.9960.</summary>
    public const double NearBlackCropNccThreshold = 0.95;

    /// <summary>32x32 collapse-map NCC gate for near-black pages; measured pair 0.9945, max negative 0.758.</summary>
    public const double NearBlackCollapse32NccThreshold = 0.92;

    // --- Low-ink branch gates (unmeasured 0.001..0.0046 band) ---
    // Conservative: both descriptors are gamma/JPEG stable in the measured sparse sample.

    /// <summary>32x32 collapse-map NCC gate for the low-ink band.</summary>
    public const double LowInkCollapse32NccThreshold = 0.95;

    /// <summary>Global 512 NCC gate for the low-ink band.</summary>
    public const double LowInkGlobalNcc512Threshold = 0.90;

    // --- Coarse fast-path screen ---
    // Measured in /tmp/opencode/coarse-screen: 0 false negatives across all full-gate positives
    // (min NCC16 0.9927), 0 false candidate pages against 30 filters / 5,192 pages, and only 11
    // of 13.48M page pairs pass (all scan-verified). The screen only proposes candidates; the
    // scan remains the authority that may remove a page.

    /// <summary>16x16 coarse luminance NCC gate; measured min positive 0.9927, max negative tail 0.9637.</summary>
    public const double CoarseNcc16Threshold = 0.95;

    /// <summary>
    /// True when a filter's dense descriptor may take part in automatic dense deletion: the blob
    /// must be present, decode under the supported format version, have a non-Empty class and the
    /// filter must carry <see cref="PerceptualHashProvenance.Original" /> provenance. Legacy or
    /// thumbnail-derived filters stay provisional/review-only.
    /// </summary>
    public static bool TryGetUsableDenseDescriptor(
        FilteredImage filter,
        out DenseImageDescriptor? descriptor
    )
    {
        descriptor = null;
        if (!TryGetUsableCachedDescriptor(filter, out CachedDenseDescriptor? cached))
        {
            return false;
        }

        descriptor = cached!.Descriptor;
        return true;
    }

    private static bool TryGetUsableCachedDescriptor(
        FilteredImage filter,
        out CachedDenseDescriptor? cached
    )
    {
        cached = null;
        if (filter.DenseDescriptor is null)
        {
            return false;
        }

        if (filter.PerceptualHashProvenance != PerceptualHashProvenance.Original)
        {
            return false;
        }

        CachedDenseDescriptor? entry = GetOrDecodeDenseDescriptor(filter.DenseDescriptor);
        if (entry is null || entry.Descriptor.Class == DenseImageClass.Empty)
        {
            return false;
        }

        cached = entry;
        return true;
    }

    private static CachedDenseDescriptor? GetOrDecodeDenseDescriptor(byte[] blob)
    {
        if (DescriptorCache.TryGetValue(blob, out CachedDenseDescriptor? cached))
        {
            return cached;
        }

        if (
            !DenseDescriptorCodec.TryDecode(blob, out DenseImageDescriptor? decoded)
            || decoded is null
        )
        {
            return null;
        }

        // GetValue guarantees one shared instance even when parallel chapter workers decode the
        // same blob at the same time.
        return DescriptorCache.GetValue(blob, _ => new CachedDenseDescriptor(decoded));
    }

    /// <summary>
    /// Prepares the usable full dense descriptors for the scan path, reusing the cached decode and
    /// prepared view per filter blob reference so repeated scans never re-inflate a blob. Provenance
    /// and class checks still run on every call. Unusable filters (missing/unsupported blob,
    /// non-Original provenance or an Empty class) are skipped and logged at debug level.
    /// </summary>
    public static IReadOnlyList<PreparedDenseFilter> PrepareUsableDenseFilters(
        IEnumerable<FilteredImage> filters,
        ILogger? logger = null
    )
    {
        List<PreparedDenseFilter> prepared = [];
        foreach (FilteredImage filter in filters)
        {
            if (filter.DenseDescriptor is null)
            {
                continue;
            }

            if (!TryGetUsableCachedDescriptor(filter, out CachedDenseDescriptor? cached))
            {
                logger?.LogDebug(
                    "Skipping dense descriptor for filter {FilterFileName}: present but not usable (provenance={Provenance}).",
                    filter.OriginalFileName,
                    filter.PerceptualHashProvenance
                );
                continue;
            }

            prepared.Add(new PreparedDenseFilter(filter, cached!.Prepared));
        }

        return prepared;
    }

    /// <summary>
    /// Prepares the usable coarse filter descriptors for the DB fast path, decoding each blob
    /// once and retaining only the class and normalized 16x16 vector.
    /// </summary>
    public static IReadOnlyList<PreparedCoarseFilter> PrepareUsableCoarseFilters(
        IEnumerable<FilteredImage> filters
    )
    {
        List<PreparedCoarseFilter> prepared = [];
        foreach (FilteredImage filter in filters)
        {
            if (!TryGetUsableDenseDescriptor(filter, out DenseImageDescriptor? descriptor))
            {
                continue;
            }

            prepared.Add(
                new PreparedCoarseFilter(
                    filter,
                    descriptor!.Class,
                    DenseImageMetrics.NormalizeBytesToUnitVector(descriptor.Coarse16)
                )
            );
        }

        return prepared;
    }

    /// <summary>
    /// Ordinary-branch gate: global NCC, informative-tile median NCC and gradient cosine must
    /// all meet their thresholds.
    /// </summary>
    public static bool MeetsOrdinaryDenseGates(
        double globalNcc512,
        double tileNccMedian,
        double gradientCosine
    ) =>
        globalNcc512 >= GlobalNcc512Threshold
        && tileNccMedian >= TileNccMedianThreshold
        && gradientCosine >= GradientCosineThreshold;

    /// <summary>
    /// Low-ink branch gate: collapse-map NCC and global NCC must both meet their thresholds.
    /// </summary>
    public static bool MeetsLowInkDenseGates(double collapse32Ncc, double globalNcc512) =>
        collapse32Ncc >= LowInkCollapse32NccThreshold
        && globalNcc512 >= LowInkGlobalNcc512Threshold;

    /// <summary>
    /// Near-black branch gate: either the minority-ink crop NCC or the collapse-map NCC passes.
    /// </summary>
    public static bool MeetsNearBlackDenseGates(double cropNcc, double collapse32Ncc) =>
        cropNcc >= NearBlackCropNccThreshold || collapse32Ncc >= NearBlackCollapse32NccThreshold;

    /// <summary>
    /// Full dense gate for a page/filter pair. Branch selection: if either side is Empty there is
    /// no dense match; else if either side is NearBlack the near-black rule applies; else if
    /// either side is LowInk the low-ink rule applies; otherwise the ordinary gates apply.
    /// </summary>
    public static bool TryMatchDense(
        PreparedDenseDescriptor page,
        PreparedDenseDescriptor filter,
        out DenseMatchResult result
    )
    {
        ArgumentNullException.ThrowIfNull(page);
        ArgumentNullException.ThrowIfNull(filter);

        if (page.Class == DenseImageClass.Empty || filter.Class == DenseImageClass.Empty)
        {
            result = new DenseMatchResult(false, "Empty", 0, 0, 0, 0, 0);
            return false;
        }

        bool nearBlack =
            page.Class == DenseImageClass.NearBlack || filter.Class == DenseImageClass.NearBlack;
        bool lowInk =
            page.Class == DenseImageClass.LowInk || filter.Class == DenseImageClass.LowInk;

        if (nearBlack)
        {
            double cropNcc = DenseImageMetrics.Ncc(
                page.Luma512Crop,
                page.CropStats,
                filter.Luma512Crop,
                filter.CropStats
            );
            double collapseNcc = DenseImageMetrics.DotNormalized(
                page.Collapse32Normalized,
                filter.Collapse32Normalized
            );
            bool matched = MeetsNearBlackDenseGates(cropNcc, collapseNcc);
            string reason = matched
                ? (cropNcc >= NearBlackCropNccThreshold ? "NearBlackCrop" : "NearBlackCollapse32")
                : "NearBlackRejected";
            result = new DenseMatchResult(matched, reason, 0, 0, 0, cropNcc, collapseNcc);
            return matched;
        }

        if (lowInk)
        {
            double collapseNcc = DenseImageMetrics.DotNormalized(
                page.Collapse32Normalized,
                filter.Collapse32Normalized
            );
            double globalNcc = DenseImageMetrics.Ncc(
                page.Luma512,
                page.Luma512Stats,
                filter.Luma512,
                filter.Luma512Stats
            );
            bool matched = MeetsLowInkDenseGates(collapseNcc, globalNcc);
            result = new DenseMatchResult(
                matched,
                matched ? "LowInk" : "LowInkRejected",
                globalNcc,
                0,
                0,
                0,
                collapseNcc
            );
            return matched;
        }

        double global = DenseImageMetrics.Ncc(
            page.Luma512,
            page.Luma512Stats,
            filter.Luma512,
            filter.Luma512Stats
        );
        if (global < GlobalNcc512Threshold)
        {
            result = new DenseMatchResult(false, "OrdinaryRejected", global, 0, 0, 0, 0);
            return false;
        }

        double tile = DenseImageMetrics.TileNccMedian(
            page.Luma512,
            page.TileStats,
            filter.Luma512,
            filter.TileStats
        );
        if (tile < TileNccMedianThreshold)
        {
            result = new DenseMatchResult(false, "OrdinaryRejected", global, tile, 0, 0, 0);
            return false;
        }

        var pageGradient = page.Gradient;
        var filterGradient = filter.Gradient;
        double gradient = DenseImageMetrics.GradientCosine(
            pageGradient.Magnitude,
            pageGradient.InverseNorm,
            filterGradient.Magnitude,
            filterGradient.InverseNorm
        );
        bool ordinaryMatched = MeetsOrdinaryDenseGates(global, tile, gradient);
        result = new DenseMatchResult(
            ordinaryMatched,
            ordinaryMatched ? "Ordinary" : "OrdinaryRejected",
            global,
            tile,
            gradient,
            0,
            0
        );
        return ordinaryMatched;
    }

    /// <summary>Coarse NCC16 gate predicate; measured min positive 0.9927, threshold 0.95.</summary>
    public static bool MeetsCoarseNccGate(double ncc16) => ncc16 >= CoarseNcc16Threshold;

    /// <summary>
    /// Coarse fast-path candidate predicate over a page's stored 258-byte coarse descriptor and
    /// a prepared filter coarse descriptor. Returns false when either side is Empty; fails open
    /// (true) when either side is LowInk; otherwise accepts iff NCC16 is at least
    /// <see cref="CoarseNcc16Threshold" />. The screen only proposes candidates for the
    /// authoritative scan and never removes a page itself.
    /// </summary>
    public static bool IsCoarseCandidate(
        DenseImageClass pageClass,
        ReadOnlySpan<byte> pageCoarse16,
        ByteGridStats pageStats,
        DenseImageClass filterClass,
        ReadOnlySpan<double> filterCoarse16Normalized,
        out double ncc16
    )
    {
        ncc16 = 0;
        if (pageClass == DenseImageClass.Empty || filterClass == DenseImageClass.Empty)
        {
            return false;
        }

        if (pageClass == DenseImageClass.LowInk || filterClass == DenseImageClass.LowInk)
        {
            return true;
        }

        ncc16 = DenseImageMetrics.NccAgainstNormalized(
            pageCoarse16,
            pageStats,
            filterCoarse16Normalized
        );
        return MeetsCoarseNccGate(ncc16);
    }

    /// <summary>
    /// Convenience coarse candidate overload that computes the page statistics itself. Prefer
    /// the overload taking <see cref="ByteGridStats" /> when evaluating many filters per page.
    /// </summary>
    public static bool IsCoarseCandidate(
        DenseImageClass pageClass,
        ReadOnlySpan<byte> pageCoarse16,
        DenseImageClass filterClass,
        ReadOnlySpan<double> filterCoarse16Normalized,
        out double ncc16
    ) =>
        IsCoarseCandidate(
            pageClass,
            pageCoarse16,
            DenseImageMetrics.ComputeByteStats(pageCoarse16),
            filterClass,
            filterCoarse16Normalized,
            out ncc16
        );
}
