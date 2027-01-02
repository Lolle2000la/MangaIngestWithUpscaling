using System.Numerics;
using MangaIngestWithUpscaling.Data.LibraryManagement;

namespace MangaIngestWithUpscaling.Services.ImageFiltering;

/// <summary>
/// Precomputed perceptual matching state for one filter. Preparing a filter once per scan or
/// task run hoists the descriptor-header read and hash-popcount checks out of the hot
/// page×filter loops.
/// </summary>
/// <param name="Filter">The filter entity.</param>
/// <param name="FilterHash">The filter's perceptual hash, or null when it has none.</param>
/// <param name="IsEligible">
/// Same value as <see cref="ImageFilterMatchPolicy.IsPerceptualMatchEligible(FilteredImage)" />:
/// the filter may take part in perceptual matching at all.
/// </param>
/// <param name="IsHashUsable">
/// True when the filter carries a non-degenerate (popcount 32) perceptual hash.
/// </param>
public sealed record PreparedPerceptualFilter(
    FilteredImage Filter,
    ulong? FilterHash,
    bool IsEligible,
    bool IsHashUsable
);

/// <summary>
/// Shared matching policy for deciding whether a page image matches a
/// <see cref="MangaIngestWithUpscaling.Data.LibraryManagement.FilteredImage" />. Both the full
/// archive scan (<see cref="ImageFilterService" />) and the DB-only fast path
/// (<see cref="Services.BackgroundTaskQueue.Tasks.ApplyImageFiltersTask" />) must go through this
/// class so the two paths never disagree on what counts as a match.
/// </summary>
/// <remarks>
/// Exact MD5 (<c>ContentHash</c>) matching is unconditional and is always checked before the
/// perceptual checks. Only the perceptual fallback is gated here. The third matching layer is the
/// dense luminance gate, implemented in <see cref="DenseImageMatchPolicy" /> (which exposes the
/// measured thresholds, <c>IsDenseMatch</c>/<see cref="DenseImageMatchPolicy.TryMatchDense" /> and
/// the coarse fast-path candidate predicate). Both paths call the same methods and constants.
/// <para>
/// Provenance guarantee: only <see cref="PerceptualHashProvenance.Original" /> means the hash is
/// known to come from real decoded page bytes. Legacy pre-provenance rows
/// (<see cref="PerceptualHashProvenance.LegacyUnknown" />) remain eligible in the same d&lt;=2
/// window for backwards compatibility (historical matches include such rows) and are upgraded to
/// <c>Original</c> by the verified-source backfill / Update All Filter Fingerprints action.
/// <see cref="PerceptualHashProvenance.ThumbnailDerived" /> is reserved and excluded from
/// perceptual auto-delete; no production writer emits it today, and it is kept so a hash known to
/// be derived from the lossy thumbnail can never silently auto-delete a page.
/// </para>
/// </remarks>
public static class ImageFilterMatchPolicy
{
    /// <summary>
    /// Maximum Hamming distance between two perceptual hashes that still counts as a match.
    /// Measured against live data (589,650 chapter pages against 30 filters): the nearest genuine
    /// match at d=2 covered 29 pages, d=3..8 matched none, and the nearest non-match was d=14.
    /// Do not loosen this further without new measurements.
    /// </summary>
    public const int MaxPerceptualHashHammingDistance = 2;

    /// <summary>
    /// Popcount of a normal 64-bit pHash: the hash sets one bit per DCT coefficient above the
    /// median, so exactly half of the 64 coefficients (32) are set.
    /// </summary>
    /// <remarks>
    /// Two popcount-32 hashes always differ by an even Hamming distance. An odd distance such as
    /// 1 is only possible when at least one side is degenerate, so
    /// <see cref="TryMatchPerceptualHash" /> rejects it via the degenerate-hash guard.
    /// </remarks>
    public const int ExpectedPerceptualHashPopcount = 32;

    /// <summary>
    /// Returns true when <paramref name="hammingDistance" /> is within the perceptual match
    /// threshold. This checks the distance only; <see cref="TryMatchPerceptualHash" /> is the
    /// full decision that also applies the degenerate-hash guard.
    /// </summary>
    /// <param name="hammingDistance">Number of differing bits between two hashes (0-64).</param>
    public static bool IsWithinPerceptualThreshold(int hammingDistance) =>
        hammingDistance >= 0 && hammingDistance <= MaxPerceptualHashHammingDistance;

    /// <summary>
    /// Returns true when <paramref name="hash" /> does not have the shape of a normal pHash
    /// (popcount other than <see cref="ExpectedPerceptualHashPopcount" />). Examples seen in live
    /// data: 0, and the blank-page hash <c>0xf1d1d0d02e280ed0</c> (popcount 27), shared by 164
    /// pages.
    /// </summary>
    /// <remarks>
    /// Such a hash can sit at distance 0 from many unrelated pages, so treating it as a match
    /// would delete real pages. Never auto-remove a page on a perceptual match when either side
    /// is degenerate.
    /// </remarks>
    public static bool IsDegeneratePerceptualHash(ulong hash) =>
        BitOperations.PopCount(hash) != ExpectedPerceptualHashPopcount;

    /// <summary>
    /// Returns true when <paramref name="hash" /> has the expected popcount of a normal pHash
    /// (see <see cref="IsDegeneratePerceptualHash" />).
    /// </summary>
    public static bool IsUsablePerceptualHash(ulong hash) => !IsDegeneratePerceptualHash(hash);

    /// <summary>
    /// Full perceptual match decision: returns true only when both hashes are usable
    /// (popcount 32) and their Hamming distance is at most
    /// <see cref="MaxPerceptualHashHammingDistance" />.
    /// </summary>
    /// <param name="pageHash">Perceptual hash of the chapter page image.</param>
    /// <param name="filterHash">Perceptual hash stored on the filtered image.</param>
    /// <param name="distance">Hamming distance between the two hashes, even when rejected.</param>
    public static bool TryMatchPerceptualHash(ulong pageHash, ulong filterHash, out int distance)
    {
        distance = NetVipsPerceptualHash.CalculateHammingDistance(pageHash, filterHash);
        return IsUsablePerceptualHash(pageHash)
            && IsUsablePerceptualHash(filterHash)
            && IsWithinPerceptualThreshold(distance);
    }

    /// <summary>
    /// Returns true when a <paramref name="filter" /> may take part in perceptual matching: it
    /// must carry a perceptual hash, that hash must not be
    /// <see cref="PerceptualHashProvenance.ThumbnailDerived" /> (a thumbnail's lossy 150 px JPEG
    /// shifts the pHash, so such a hash is not a reliable visual fingerprint), and a filter created
    /// from a blank/information-free image (<see cref="DenseImageClass.Empty" />, read from the
    /// dense descriptor header without inflating it) must only match by exact MD5. A corrupt or
    /// unreadable descriptor does not newly disable a legacy hash; only a valid Empty header does.
    /// </summary>
    public static bool IsPerceptualMatchEligible(FilteredImage filter) =>
        PreparePerceptualFilter(filter).IsEligible;

    /// <summary>
    /// Precomputes the eligibility and hash state of one filter for
    /// <see cref="TryMatchPerceptualHash(ulong, PreparedPerceptualFilter, out int)" />.
    /// </summary>
    public static PreparedPerceptualFilter PreparePerceptualFilter(FilteredImage filter)
    {
        ulong? filterHash = filter.PerceptualHash;
        bool isEligible =
            filterHash.HasValue
            && filter.PerceptualHashProvenance != PerceptualHashProvenance.ThumbnailDerived
            && !IsEmptyClassFilter(filter);
        bool isHashUsable = filterHash.HasValue && IsUsablePerceptualHash(filterHash.Value);
        return new PreparedPerceptualFilter(filter, filterHash, isEligible, isHashUsable);
    }

    /// <summary>
    /// Prepares all <paramref name="filters" /> once so a scan or task run does not re-read each
    /// descriptor header and re-popcount each hash for every page.
    /// </summary>
    public static IReadOnlyList<PreparedPerceptualFilter> PreparePerceptualFilters(
        IEnumerable<FilteredImage> filters
    )
    {
        List<PreparedPerceptualFilter> prepared = [];
        foreach (FilteredImage filter in filters)
        {
            prepared.Add(PreparePerceptualFilter(filter));
        }

        return prepared;
    }

    private static bool IsEmptyClassFilter(FilteredImage filter) =>
        filter.DenseDescriptor is not null
        && DenseDescriptorCodec.TryReadClass(
            filter.DenseDescriptor,
            out DenseImageClass filterClass
        )
        && filterClass == DenseImageClass.Empty;

    /// <summary>
    /// Filter-aware full perceptual match decision using precomputed filter state: requires the
    /// prepared filter to be eligible and then applies the degenerate-hash guard plus Hamming
    /// distance threshold, identical to the <see cref="FilteredImage" /> overload.
    /// </summary>
    /// <param name="pageHash">Perceptual hash of the chapter page image.</param>
    /// <param name="filter">Prepared filter candidate.</param>
    /// <param name="distance">
    /// Hamming distance between the page hash and the filter's hash when it has one; <c>-1</c>
    /// when the filter carries no perceptual hash.
    /// </param>
    public static bool TryMatchPerceptualHash(
        ulong pageHash,
        PreparedPerceptualFilter filter,
        out int distance
    )
    {
        if (filter.FilterHash is not ulong filterHash)
        {
            distance = -1;
            return false;
        }

        distance = NetVipsPerceptualHash.CalculateHammingDistance(pageHash, filterHash);
        return filter.IsEligible
            && filter.IsHashUsable
            && IsUsablePerceptualHash(pageHash)
            && IsWithinPerceptualThreshold(distance);
    }

    /// <summary>
    /// Filter-aware full perceptual match decision: requires the filter to be
    /// <see cref="IsPerceptualMatchEligible" /> and then applies
    /// <see cref="TryMatchPerceptualHash(ulong, ulong, out int)" /> (degenerate-hash guard plus
    /// Hamming distance threshold).
    /// </summary>
    /// <param name="pageHash">Perceptual hash of the chapter page image.</param>
    /// <param name="filter">Filtered image candidate.</param>
    /// <param name="distance">
    /// Hamming distance between the page hash and the filter's hash when it has one; <c>-1</c>
    /// when the filter carries no perceptual hash.
    /// </param>
    public static bool TryMatchPerceptualHash(
        ulong pageHash,
        FilteredImage filter,
        out int distance
    ) => TryMatchPerceptualHash(pageHash, PreparePerceptualFilter(filter), out distance);

    /// <summary>
    /// Convenience entry point for the dense luminance gate, forwarding to
    /// <see cref="DenseImageMatchPolicy.TryMatchDense" /> so callers that already use this policy
    /// class for MD5/pHash decisions find the dense decision in the same place.
    /// </summary>
    public static bool IsDenseMatch(
        PreparedDenseDescriptor page,
        PreparedDenseDescriptor filter,
        out DenseMatchResult result
    ) => DenseImageMatchPolicy.TryMatchDense(page, filter, out result);
}
