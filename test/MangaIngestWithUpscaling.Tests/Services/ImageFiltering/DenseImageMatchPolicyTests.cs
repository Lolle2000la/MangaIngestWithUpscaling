using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.ImageFiltering;

namespace MangaIngestWithUpscaling.Tests.Services.ImageFiltering;

public class DenseImageMatchPolicyTests
{
    private const double Epsilon = 0.0001;

    [Fact]
    public void ThresholdPredicates_AcceptAtBoundaryAndRejectJustBelow()
    {
        Assert.Equal(0.92, DenseImageMatchPolicy.GlobalNcc512Threshold);
        Assert.Equal(0.90, DenseImageMatchPolicy.TileNccMedianThreshold);
        Assert.Equal(0.90, DenseImageMatchPolicy.GradientCosineThreshold);
        Assert.Equal(0.95, DenseImageMatchPolicy.NearBlackCropNccThreshold);
        Assert.Equal(0.92, DenseImageMatchPolicy.NearBlackCollapse32NccThreshold);
        Assert.Equal(0.95, DenseImageMatchPolicy.LowInkCollapse32NccThreshold);
        Assert.Equal(0.90, DenseImageMatchPolicy.LowInkGlobalNcc512Threshold);
        Assert.Equal(0.95, DenseImageMatchPolicy.CoarseNcc16Threshold);

        Assert.True(DenseImageMatchPolicy.MeetsOrdinaryDenseGates(0.92, 0.90, 0.90));
        Assert.False(DenseImageMatchPolicy.MeetsOrdinaryDenseGates(0.92 - Epsilon, 0.90, 0.90));
        Assert.False(DenseImageMatchPolicy.MeetsOrdinaryDenseGates(0.92, 0.90 - Epsilon, 0.90));
        Assert.False(DenseImageMatchPolicy.MeetsOrdinaryDenseGates(0.92, 0.90, 0.90 - Epsilon));

        Assert.True(DenseImageMatchPolicy.MeetsLowInkDenseGates(0.95, 0.90));
        Assert.False(DenseImageMatchPolicy.MeetsLowInkDenseGates(0.95 - Epsilon, 0.90));
        Assert.False(DenseImageMatchPolicy.MeetsLowInkDenseGates(0.95, 0.90 - Epsilon));

        Assert.True(DenseImageMatchPolicy.MeetsNearBlackDenseGates(0.95, 0.0));
        Assert.True(DenseImageMatchPolicy.MeetsNearBlackDenseGates(0.0, 0.92));
        Assert.False(
            DenseImageMatchPolicy.MeetsNearBlackDenseGates(0.95 - Epsilon, 0.92 - Epsilon)
        );

        Assert.True(DenseImageMatchPolicy.MeetsCoarseNccGate(0.95));
        Assert.False(DenseImageMatchPolicy.MeetsCoarseNccGate(0.95 - Epsilon));
    }

    [Fact]
    public void TryMatchDense_EmptyPageNeverMatchesEvenIdenticalEmptyFilter()
    {
        DenseImageDescriptor empty = CreateDescriptor(DenseImageClass.Empty);
        var prepared = new PreparedDenseDescriptor(empty);

        Assert.False(
            DenseImageMatchPolicy.TryMatchDense(prepared, prepared, out DenseMatchResult result)
        );
        Assert.Equal("Empty", result.Reason);
        Assert.False(ImageFilterMatchPolicy.IsDenseMatch(prepared, prepared, out _));
    }

    [Fact]
    public void TryMatchDense_OrdinaryRequiresAllThreeGates()
    {
        DenseImageDescriptor ordinary = CreateDescriptor(DenseImageClass.Ordinary);
        DenseImageDescriptor unrelated = CreateUnrelatedOrdinaryDescriptor();
        var page = new PreparedDenseDescriptor(ordinary);
        var filter = new PreparedDenseDescriptor(ordinary);
        var unrelatedFilter = new PreparedDenseDescriptor(unrelated);

        Assert.True(DenseImageMatchPolicy.TryMatchDense(page, filter, out DenseMatchResult match));
        Assert.Equal("Ordinary", match.Reason);
        Assert.Equal(1.0, match.GlobalNcc512, 10);
        Assert.Equal(1.0, match.TileNccMedian, 10);
        Assert.Equal(1.0, match.GradientCosine, 10);

        Assert.False(
            DenseImageMatchPolicy.TryMatchDense(page, unrelatedFilter, out DenseMatchResult miss)
        );
        Assert.Equal("OrdinaryRejected", miss.Reason);
        Assert.True(miss.GlobalNcc512 < 0.92);
    }

    [Fact]
    public void TryMatchDense_NearBlackAcceptsViaCropOrCollapse()
    {
        DenseImageDescriptor nearBlackCrop = CreateDescriptor(DenseImageClass.NearBlack);
        var page = new PreparedDenseDescriptor(nearBlackCrop);

        // Identical crop and collapse -> match with the crop reason.
        Assert.True(
            DenseImageMatchPolicy.TryMatchDense(page, page, out DenseMatchResult cropMatch)
        );
        Assert.Equal("NearBlackCrop", cropMatch.Reason);
        Assert.Equal(1.0, cropMatch.CropNcc, 10);

        // Unrelated crop but identical collapse map -> match via collapse32.
        byte[] collapseLuma = CreateSingleBlockLuma256(5);
        DenseImageDescriptor unrelatedCrop = new(
            DenseImageClass.NearBlack,
            new byte[256],
            collapseLuma,
            DenseImageMatchPolicyTests.CreatePattern512(),
            CreatePattern512(seed: 99)
        );
        DenseImageDescriptor collapseOnly = new(
            DenseImageClass.NearBlack,
            new byte[256],
            CreateSingleBlockLuma256(5),
            CreatePattern512(),
            Enumerable.Repeat((byte)0, 512 * 512).ToArray()
        );
        Assert.True(
            DenseImageMatchPolicy.TryMatchDense(
                new PreparedDenseDescriptor(unrelatedCrop),
                new PreparedDenseDescriptor(collapseOnly),
                out DenseMatchResult collapseMatch
            )
        );
        Assert.Equal("NearBlackCollapse32", collapseMatch.Reason);
        Assert.True(collapseMatch.CropNcc < 0.95);
        Assert.True(collapseMatch.Collapse32Ncc >= 0.92);

        // Different collapse blocks and unrelated crops -> reject.
        DenseImageDescriptor different = new(
            DenseImageClass.NearBlack,
            new byte[256],
            CreateSingleBlockLuma256(70),
            CreatePattern512(),
            CreatePattern512(seed: 7)
        );
        Assert.False(
            DenseImageMatchPolicy.TryMatchDense(
                page,
                new PreparedDenseDescriptor(different),
                out DenseMatchResult miss
            )
        );
        Assert.Equal("NearBlackRejected", miss.Reason);
    }

    [Fact]
    public void TryMatchDense_LowInkRequiresCollapseAndGlobalNcc()
    {
        byte[] pattern = CreatePattern512();
        DenseImageDescriptor lowInk = new(
            DenseImageClass.LowInk,
            new byte[256],
            CreateSingleBlockLuma256(9),
            pattern,
            new byte[512 * 512]
        );
        DenseImageDescriptor same = new(
            DenseImageClass.Ordinary,
            new byte[256],
            CreateSingleBlockLuma256(9),
            pattern,
            new byte[512 * 512]
        );
        DenseImageDescriptor zeroGlobal = new(
            DenseImageClass.LowInk,
            new byte[256],
            CreateSingleBlockLuma256(9),
            new byte[512 * 512],
            new byte[512 * 512]
        );
        DenseImageDescriptor differentCollapse = new(
            DenseImageClass.LowInk,
            new byte[256],
            CreateSingleBlockLuma256(80),
            pattern,
            new byte[512 * 512]
        );

        Assert.True(
            DenseImageMatchPolicy.TryMatchDense(
                new PreparedDenseDescriptor(lowInk),
                new PreparedDenseDescriptor(same),
                out DenseMatchResult match
            )
        );
        Assert.Equal("LowInk", match.Reason);

        Assert.False(
            DenseImageMatchPolicy.TryMatchDense(
                new PreparedDenseDescriptor(lowInk),
                new PreparedDenseDescriptor(zeroGlobal),
                out DenseMatchResult missGlobal
            )
        );
        Assert.Equal(0.0, missGlobal.GlobalNcc512);
        Assert.Equal(1.0, missGlobal.Collapse32Ncc, 10);

        Assert.False(
            DenseImageMatchPolicy.TryMatchDense(
                new PreparedDenseDescriptor(lowInk),
                new PreparedDenseDescriptor(differentCollapse),
                out DenseMatchResult missCollapse
            )
        );
        Assert.Equal(1.0, missCollapse.GlobalNcc512, 10);
        Assert.True(missCollapse.Collapse32Ncc < 0.95);
    }

    [Theory]
    [InlineData(PerceptualHashProvenance.LegacyUnknown, false)]
    [InlineData(PerceptualHashProvenance.ThumbnailDerived, false)]
    [InlineData(PerceptualHashProvenance.Original, true)]
    public void TryGetUsableDenseDescriptor_RequiresOriginalProvenanceSupportedBlobAndNonEmptyClass(
        PerceptualHashProvenance provenance,
        bool expected
    )
    {
        FilteredImage filter = CreateFilterWithDescriptor(
            provenance,
            DenseDescriptorCodec.Encode(CreateDescriptor(DenseImageClass.Ordinary))
        );

        Assert.Equal(expected, DenseImageMatchPolicy.TryGetUsableDenseDescriptor(filter, out _));
    }

    [Fact]
    public void TryGetUsableDenseDescriptor_RejectsEmptyClassMissingCorruptAndUnsupportedVersion()
    {
        FilteredImage empty = CreateFilterWithDescriptor(
            PerceptualHashProvenance.Original,
            DenseDescriptorCodec.Encode(CreateDescriptor(DenseImageClass.Empty))
        );
        Assert.False(DenseImageMatchPolicy.TryGetUsableDenseDescriptor(empty, out _));

        FilteredImage missing = CreateFilterWithDescriptor(PerceptualHashProvenance.Original, null);
        Assert.False(DenseImageMatchPolicy.TryGetUsableDenseDescriptor(missing, out _));

        byte[] blob = DenseDescriptorCodec.Encode(CreateDescriptor(DenseImageClass.Ordinary));
        byte[] wrongVersion = (byte[])blob.Clone();
        wrongVersion[4] = 99;
        FilteredImage unsupported = CreateFilterWithDescriptor(
            PerceptualHashProvenance.Original,
            wrongVersion
        );
        Assert.False(DenseImageMatchPolicy.TryGetUsableDenseDescriptor(unsupported, out _));

        FilteredImage corrupt = CreateFilterWithDescriptor(
            PerceptualHashProvenance.Original,
            [1, 2, 3]
        );
        Assert.False(DenseImageMatchPolicy.TryGetUsableDenseDescriptor(corrupt, out _));
    }

    [Fact]
    public void PrepareUsableCoarseFilters_SkipsUnusableFiltersAndKeepsUsableOnes()
    {
        FilteredImage usable = CreateFilterWithDescriptor(
            PerceptualHashProvenance.Original,
            DenseDescriptorCodec.Encode(CreateDescriptor(DenseImageClass.Ordinary))
        );
        FilteredImage thumbnail = CreateFilterWithDescriptor(
            PerceptualHashProvenance.ThumbnailDerived,
            DenseDescriptorCodec.Encode(CreateDescriptor(DenseImageClass.Ordinary))
        );
        FilteredImage legacy = CreateFilterWithDescriptor(
            PerceptualHashProvenance.LegacyUnknown,
            DenseDescriptorCodec.Encode(CreateDescriptor(DenseImageClass.Ordinary))
        );
        FilteredImage empty = CreateFilterWithDescriptor(
            PerceptualHashProvenance.Original,
            DenseDescriptorCodec.Encode(CreateDescriptor(DenseImageClass.Empty))
        );

        IReadOnlyList<PreparedCoarseFilter> prepared =
            DenseImageMatchPolicy.PrepareUsableCoarseFilters([usable, thumbnail, legacy, empty]);

        PreparedCoarseFilter only = Assert.Single(prepared);
        Assert.Same(usable, only.Filter);
        Assert.Equal(DenseImageClass.Ordinary, only.Class);
        Assert.Equal(256, only.Coarse16Normalized.Length);
        Assert.Equal(
            1.0,
            DenseImageMetrics.DotNormalized(only.Coarse16Normalized, only.Coarse16Normalized),
            10
        );

        IReadOnlyList<PreparedDenseFilter> full = DenseImageMatchPolicy.PrepareUsableDenseFilters([
            usable,
            thumbnail,
            legacy,
            empty,
        ]);
        Assert.Same(usable, Assert.Single(full).Filter);
    }

    [Fact]
    public void IsCoarseCandidate_HandlesEmptyLowInkAndNccBoundary()
    {
        byte[] pageGrid = Enumerable.Range(0, 256).Select(i => (byte)(i % 251)).ToArray();
        double[] pageNormalized = DenseImageMetrics.NormalizeBytesToUnitVector(pageGrid);
        double[] inverted = pageNormalized.Select(v => -v).ToArray();

        Assert.True(
            DenseImageMatchPolicy.IsCoarseCandidate(
                DenseImageClass.Ordinary,
                pageGrid,
                DenseImageClass.Ordinary,
                pageNormalized,
                out double identicalNcc
            )
        );
        Assert.Equal(1.0, identicalNcc, 10);

        Assert.False(
            DenseImageMatchPolicy.IsCoarseCandidate(
                DenseImageClass.Ordinary,
                pageGrid,
                DenseImageClass.Ordinary,
                inverted,
                out double invertedNcc
            )
        );
        Assert.Equal(-1.0, invertedNcc, 10);

        // Empty never becomes a candidate, even for identical grids.
        Assert.False(
            DenseImageMatchPolicy.IsCoarseCandidate(
                DenseImageClass.Empty,
                pageGrid,
                DenseImageClass.Ordinary,
                pageNormalized,
                out _
            )
        );
        Assert.False(
            DenseImageMatchPolicy.IsCoarseCandidate(
                DenseImageClass.Ordinary,
                pageGrid,
                DenseImageClass.Empty,
                pageNormalized,
                out _
            )
        );

        // LowInk fails open on either side, regardless of the grid similarity.
        Assert.True(
            DenseImageMatchPolicy.IsCoarseCandidate(
                DenseImageClass.LowInk,
                pageGrid,
                DenseImageClass.Ordinary,
                inverted,
                out _
            )
        );
        Assert.True(
            DenseImageMatchPolicy.IsCoarseCandidate(
                DenseImageClass.Ordinary,
                pageGrid,
                DenseImageClass.LowInk,
                inverted,
                out _
            )
        );

        // NearBlack is not failed open: it uses the NCC threshold like Ordinary.
        Assert.False(
            DenseImageMatchPolicy.IsCoarseCandidate(
                DenseImageClass.NearBlack,
                pageGrid,
                DenseImageClass.Ordinary,
                inverted,
                out _
            )
        );
        Assert.True(
            DenseImageMatchPolicy.IsCoarseCandidate(
                DenseImageClass.NearBlack,
                pageGrid,
                DenseImageClass.Ordinary,
                pageNormalized,
                out _
            )
        );
    }

    [Fact]
    public void CoarseCandidate_AgreesWithFullDenseGateOnRealDescriptorPair()
    {
        // A dense-positive pair must never be dropped by the coarse screen (when it is not in the
        // LowInk fail-open band): if TryMatchDense accepts, IsCoarseCandidate must propose it.
        DenseImageDescriptor descriptor = CreateDescriptor(DenseImageClass.Ordinary);
        var page = new PreparedDenseDescriptor(descriptor);
        var filter = new PreparedDenseDescriptor(descriptor);
        Assert.True(DenseImageMatchPolicy.TryMatchDense(page, filter, out _));
        double[] filterCoarse = DenseImageMetrics.NormalizeBytesToUnitVector(descriptor.Coarse16);
        Assert.True(
            DenseImageMatchPolicy.IsCoarseCandidate(
                descriptor.Class,
                descriptor.Coarse16,
                descriptor.Class,
                filterCoarse,
                out double ncc16
            )
        );
        Assert.True(ncc16 >= DenseImageMatchPolicy.CoarseNcc16Threshold);

        // Conversely, a pair the coarse screen rejects is never accepted by the full gate either
        // (the full gate is strictly stricter for Ordinary/NearBlack pairs).
        DenseImageDescriptor unrelated = CreateUnrelatedOrdinaryDescriptor();
        double[] unrelatedCoarse = DenseImageMetrics.NormalizeBytesToUnitVector(unrelated.Coarse16);
        bool candidate = DenseImageMatchPolicy.IsCoarseCandidate(
            descriptor.Class,
            descriptor.Coarse16,
            unrelated.Class,
            unrelatedCoarse,
            out _
        );
        bool dense = DenseImageMatchPolicy.TryMatchDense(
            page,
            new PreparedDenseDescriptor(unrelated),
            out _
        );
        Assert.False(dense);
        if (!candidate)
        {
            Assert.False(dense);
        }
    }

    private static FilteredImage CreateFilterWithDescriptor(
        PerceptualHashProvenance provenance,
        byte[]? denseDescriptor
    ) =>
        new()
        {
            OriginalFileName = "filter.png",
            Library = new Library { Name = "L", NotUpscaledLibraryPath = "/orig" },
            PerceptualHashProvenance = provenance,
            DenseDescriptor = denseDescriptor,
        };

    private static DenseImageDescriptor CreateDescriptor(DenseImageClass imageClass)
    {
        byte[] coarse = Enumerable.Range(0, 256).Select(i => (byte)((i * 5) % 251)).ToArray();
        byte[] luma256 = CreatePattern256();
        byte[] luma512 = CreatePattern512();
        byte[] crop = CreatePattern512(seed: 3);
        return new DenseImageDescriptor(imageClass, coarse, luma256, luma512, crop);
    }

    private static DenseImageDescriptor CreateUnrelatedOrdinaryDescriptor() =>
        new(
            DenseImageClass.Ordinary,
            Enumerable.Range(0, 256).Select(i => (byte)((255 - i) % 251)).ToArray(),
            CreatePattern256(offset: 77),
            CreatePattern512(seed: 13, invert: true),
            CreatePattern512(seed: 17)
        );

    private static byte[] CreatePattern256(int offset = 0) =>
        Enumerable.Range(0, 256 * 256).Select(i => (byte)(((i * 7) + offset) % 251)).ToArray();

    internal static byte[] CreatePattern512(int seed = 0, bool invert = false) =>
        Enumerable
            .Range(0, 512 * 512)
            .Select(i =>
            {
                byte value = (byte)(((i * 11) + (seed * 37)) % 251);
                return invert ? (byte)(255 - value) : value;
            })
            .ToArray();

    private static byte[] CreateSingleBlockLuma256(int blockIndex)
    {
        byte[] luma = new byte[256 * 256];
        int blockX = blockIndex % 32;
        int blockY = blockIndex / 32;
        for (int y = 0; y < 256; y++)
        {
            for (int x = 0; x < 256; x++)
            {
                int index = (y * 256) + x;
                bool insideBlock =
                    x >= blockX * 8
                    && x < (blockX + 1) * 8
                    && y >= blockY * 8
                    && y < (blockY + 1) * 8;
                luma[index] = insideBlock
                    ? (byte)(5 + ((x + y) % 15))
                    : (byte)(220 + ((x + y) % 20));
            }
        }

        return luma;
    }
}
