using System.Numerics;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.ImageFiltering;

namespace MangaIngestWithUpscaling.Tests.Services.ImageFiltering;

public class ImageFilterMatchPolicyTests
{
    // Normal 64-bit pHash (popcount 32): bits 16-31 and 48-63 set.
    private const ulong NormalHash = 0xFFFF_0000_FFFF_0000UL;

    // Distance 2 while keeping popcount 32: one set bit (16) turned off and one clear bit (0) on.
    private const ulong NormalHashAtDistanceTwo = NormalHash ^ 0x0000_0000_0001_0001UL;

    // Distance 4 while keeping popcount 32: two set bits (16, 17) off and two clear bits (0, 1) on.
    private const ulong NormalHashAtDistanceFour = NormalHash ^ 0x0000_0000_0003_0003UL;

    // Distance 1 flips a clear bit on, moving the popcount from 32 to 33.
    private const ulong HashAtDistanceOneWithPopcount33 = NormalHash ^ 0x0000_0000_0000_0001UL;

    // Distance 1 flips a set bit off, moving the popcount from 32 to 31.
    private const ulong HashAtDistanceOneWithPopcount31 = NormalHash ^ 0x0000_0000_0001_0000UL;

    // Measured live blank-page pHash; popcount 27.
    private const ulong BlankPageHash = 0xF1D1_D0D0_2E28_0ED0UL;

    [Fact]
    public void IsWithinPerceptualThreshold_AcceptsZeroOneTwoAndRejectsThreeAndAbove()
    {
        Assert.True(ImageFilterMatchPolicy.IsWithinPerceptualThreshold(0));
        Assert.True(ImageFilterMatchPolicy.IsWithinPerceptualThreshold(1));
        Assert.True(ImageFilterMatchPolicy.IsWithinPerceptualThreshold(2));
        Assert.False(ImageFilterMatchPolicy.IsWithinPerceptualThreshold(3));
        Assert.False(ImageFilterMatchPolicy.IsWithinPerceptualThreshold(4));
        Assert.False(ImageFilterMatchPolicy.IsWithinPerceptualThreshold(64));
        Assert.False(ImageFilterMatchPolicy.IsWithinPerceptualThreshold(-1));
        Assert.Equal(2, ImageFilterMatchPolicy.MaxPerceptualHashHammingDistance);
    }

    [Fact]
    public void IsDegeneratePerceptualHash_FlagsZeroBlankAndNon32PopcountHashes()
    {
        Assert.True(ImageFilterMatchPolicy.IsDegeneratePerceptualHash(0UL));
        Assert.True(ImageFilterMatchPolicy.IsDegeneratePerceptualHash(BlankPageHash));
        Assert.True(
            ImageFilterMatchPolicy.IsDegeneratePerceptualHash(HashAtDistanceOneWithPopcount31)
        );
        Assert.True(
            ImageFilterMatchPolicy.IsDegeneratePerceptualHash(HashAtDistanceOneWithPopcount33)
        );
        // 64 set bits is as far from a normal pHash as 0.
        Assert.True(ImageFilterMatchPolicy.IsDegeneratePerceptualHash(0xFFFF_FFFF_FFFF_FFFFUL));

        Assert.False(ImageFilterMatchPolicy.IsUsablePerceptualHash(0UL));
        Assert.False(ImageFilterMatchPolicy.IsUsablePerceptualHash(BlankPageHash));

        Assert.False(ImageFilterMatchPolicy.IsDegeneratePerceptualHash(NormalHash));
        Assert.False(ImageFilterMatchPolicy.IsDegeneratePerceptualHash(NormalHashAtDistanceTwo));
        Assert.True(ImageFilterMatchPolicy.IsUsablePerceptualHash(NormalHash));
        Assert.True(ImageFilterMatchPolicy.IsUsablePerceptualHash(NormalHashAtDistanceTwo));
    }

    [Fact]
    public void MeasuredBlankPageHash_HasPopcountTwentySevenAndFailsDegenerateGuard()
    {
        // Pins the measured live-data rationale: the blank-page hash is not a popcount-32 pHash.
        Assert.Equal(27, BitOperations.PopCount(BlankPageHash));
        Assert.Equal(32, ImageFilterMatchPolicy.ExpectedPerceptualHashPopcount);
    }

    [Fact]
    public void TryMatchPerceptualHash_AcceptsIdenticalNormalHashAtDistanceZero()
    {
        bool matched = ImageFilterMatchPolicy.TryMatchPerceptualHash(
            NormalHash,
            NormalHash,
            out int distance
        );

        Assert.True(matched);
        Assert.Equal(0, distance);
    }

    [Fact]
    public void TryMatchPerceptualHash_AcceptsNormalHashesAtDistanceTwo()
    {
        bool matched = ImageFilterMatchPolicy.TryMatchPerceptualHash(
            NormalHashAtDistanceTwo,
            NormalHash,
            out int distance
        );

        Assert.True(matched);
        Assert.Equal(2, distance);
        Assert.Equal(32, BitOperations.PopCount(NormalHashAtDistanceTwo));
    }

    [Fact]
    public void TryMatchPerceptualHash_RejectsNormalHashesAtDistanceFour()
    {
        // Two popcount-32 hashes only ever differ by an even distance, so the first distance above
        // the threshold that can actually occur is 4, not 3.
        bool matched = ImageFilterMatchPolicy.TryMatchPerceptualHash(
            NormalHashAtDistanceFour,
            NormalHash,
            out int distance
        );

        Assert.False(matched);
        Assert.Equal(4, distance);
        Assert.Equal(32, BitOperations.PopCount(NormalHashAtDistanceFour));
        Assert.False(ImageFilterMatchPolicy.IsWithinPerceptualThreshold(distance));
    }

    [Fact]
    public void TryMatchPerceptualHash_RejectsDistanceThreeBecauseThresholdRejectsIt()
    {
        ulong hashAtDistanceThree = NormalHash ^ 0b111UL;

        Assert.Equal(3, BitOperations.PopCount(NormalHash ^ hashAtDistanceThree));
        Assert.False(ImageFilterMatchPolicy.IsWithinPerceptualThreshold(3));

        bool matched = ImageFilterMatchPolicy.TryMatchPerceptualHash(
            hashAtDistanceThree,
            NormalHash,
            out int distance
        );

        Assert.False(matched);
        Assert.Equal(3, distance);
    }

    [Fact]
    public void TryMatchPerceptualHash_RejectsDistanceOneEvenThoughThresholdAcceptsIt_BecauseSideIsDegenerate()
    {
        // A distance of 1 is accepted by the raw threshold predicate but is impossible between two
        // popcount-32 hashes; flipping one bit always changes the popcount, so the degenerate
        // guard rejects it in both directions.
        Assert.True(ImageFilterMatchPolicy.IsWithinPerceptualThreshold(1));

        Assert.False(
            ImageFilterMatchPolicy.TryMatchPerceptualHash(
                HashAtDistanceOneWithPopcount31,
                NormalHash,
                out int distance31
            )
        );
        Assert.Equal(1, distance31);

        Assert.False(
            ImageFilterMatchPolicy.TryMatchPerceptualHash(
                HashAtDistanceOneWithPopcount33,
                NormalHash,
                out int distance33
            )
        );
        Assert.Equal(1, distance33);
    }

    [Fact]
    public void TryMatchPerceptualHash_RejectsDegenerateHashesEvenAtDistanceZero()
    {
        foreach (
            ulong degenerate in new[]
            {
                0UL,
                BlankPageHash,
                HashAtDistanceOneWithPopcount31,
                HashAtDistanceOneWithPopcount33,
            }
        )
        {
            Assert.False(
                ImageFilterMatchPolicy.TryMatchPerceptualHash(
                    degenerate,
                    degenerate,
                    out int distance
                )
            );
            Assert.Equal(0, distance);
        }

        Assert.False(
            ImageFilterMatchPolicy.TryMatchPerceptualHash(NormalHash, BlankPageHash, out _)
        );
        Assert.False(
            ImageFilterMatchPolicy.TryMatchPerceptualHash(BlankPageHash, NormalHash, out _)
        );
    }

    [Fact]
    public void TryMatchPerceptualHash_FilterAware_RejectsThumbnailDerivedEvenWhenHashIsIdentical()
    {
        FilteredImage filter = CreateFilter(NormalHash, PerceptualHashProvenance.ThumbnailDerived);

        bool matched = ImageFilterMatchPolicy.TryMatchPerceptualHash(
            NormalHash,
            filter,
            out int distance
        );

        Assert.False(matched);
        Assert.Equal(0, distance);
        Assert.False(ImageFilterMatchPolicy.IsPerceptualMatchEligible(filter));
    }

    [Theory]
    [InlineData(PerceptualHashProvenance.LegacyUnknown)]
    [InlineData(PerceptualHashProvenance.Original)]
    public void TryMatchPerceptualHash_FilterAware_AcceptsLegacyAndOriginalAtDistanceZeroAndTwo(
        PerceptualHashProvenance provenance
    )
    {
        FilteredImage filter = CreateFilter(NormalHash, provenance);

        Assert.True(ImageFilterMatchPolicy.IsPerceptualMatchEligible(filter));
        Assert.True(
            ImageFilterMatchPolicy.TryMatchPerceptualHash(NormalHash, filter, out int distance0)
        );
        Assert.Equal(0, distance0);

        Assert.True(
            ImageFilterMatchPolicy.TryMatchPerceptualHash(
                NormalHashAtDistanceTwo,
                filter,
                out int distance2
            )
        );
        Assert.Equal(2, distance2);

        Assert.False(
            ImageFilterMatchPolicy.TryMatchPerceptualHash(
                NormalHashAtDistanceFour,
                filter,
                out int distance4
            )
        );
        Assert.Equal(4, distance4);
    }

    [Fact]
    public void IsPerceptualMatchEligible_RejectsEmptyClassFilterButKeepsCorruptDescriptorEligible()
    {
        FilteredImage emptyFilter = CreateFilter(NormalHash, PerceptualHashProvenance.Original);
        emptyFilter.DenseDescriptor = DenseDescriptorCodec.Encode(
            new DenseImageDescriptor(
                DenseImageClass.Empty,
                new byte[256],
                new byte[256 * 256],
                new byte[512 * 512],
                new byte[512 * 512]
            )
        );

        Assert.True(ImageFilterMatchPolicy.IsUsablePerceptualHash(NormalHash));
        Assert.False(ImageFilterMatchPolicy.IsPerceptualMatchEligible(emptyFilter));
        Assert.False(
            ImageFilterMatchPolicy.TryMatchPerceptualHash(NormalHash, emptyFilter, out int distance)
        );
        Assert.Equal(0, distance);
        Assert.False(DenseImageMatchPolicy.TryGetUsableDenseDescriptor(emptyFilter, out _));

        // A corrupt/unreadable descriptor must not newly disable a legacy hash; only a valid
        // Empty header does.
        FilteredImage corruptFilter = CreateFilter(
            NormalHash,
            PerceptualHashProvenance.LegacyUnknown
        );
        corruptFilter.DenseDescriptor = [1, 2, 3];
        Assert.True(ImageFilterMatchPolicy.IsPerceptualMatchEligible(corruptFilter));
        Assert.True(
            ImageFilterMatchPolicy.TryMatchPerceptualHash(
                NormalHash,
                corruptFilter,
                out int corruptDistance
            )
        );
        Assert.Equal(0, corruptDistance);
    }

    [Fact]
    public void TryMatchPerceptualHash_FilterAware_RejectsFilterWithoutHash()
    {
        FilteredImage filter = CreateFilter(null, PerceptualHashProvenance.LegacyUnknown);

        Assert.False(ImageFilterMatchPolicy.IsPerceptualMatchEligible(filter));
        Assert.False(
            ImageFilterMatchPolicy.TryMatchPerceptualHash(NormalHash, filter, out int distance)
        );
        Assert.Equal(-1, distance);
    }

    [Fact]
    public void PreparedPerceptualMatching_AgreesWithFilterOverloadAndPreparationAcrossProvenances()
    {
        FilteredImage emptyClassFilter = CreateFilter(
            NormalHash,
            PerceptualHashProvenance.Original
        );
        emptyClassFilter.DenseDescriptor = DenseDescriptorCodec.Encode(
            new DenseImageDescriptor(
                DenseImageClass.Empty,
                new byte[256],
                new byte[256 * 256],
                new byte[512 * 512],
                new byte[512 * 512]
            )
        );
        FilteredImage corruptDescriptorFilter = CreateFilter(
            NormalHash,
            PerceptualHashProvenance.LegacyUnknown
        );
        corruptDescriptorFilter.DenseDescriptor = [1, 2, 3];

        FilteredImage[] filters =
        [
            CreateFilter(NormalHash, PerceptualHashProvenance.Original),
            CreateFilter(NormalHash, PerceptualHashProvenance.LegacyUnknown),
            CreateFilter(NormalHash, PerceptualHashProvenance.ThumbnailDerived),
            emptyClassFilter,
            corruptDescriptorFilter,
            CreateFilter(null, PerceptualHashProvenance.LegacyUnknown),
        ];
        ulong[] pageHashes = [NormalHash, NormalHashAtDistanceTwo, NormalHashAtDistanceFour];

        IReadOnlyList<PreparedPerceptualFilter> preparedList =
            ImageFilterMatchPolicy.PreparePerceptualFilters(filters);
        Assert.Equal(filters.Length, preparedList.Count);

        foreach (FilteredImage filter in filters)
        {
            PreparedPerceptualFilter prepared = ImageFilterMatchPolicy.PreparePerceptualFilter(
                filter
            );
            Assert.Equal(
                ImageFilterMatchPolicy.IsPerceptualMatchEligible(filter),
                prepared.IsEligible
            );
            Assert.Equal(
                filter.PerceptualHash.HasValue
                    && ImageFilterMatchPolicy.IsUsablePerceptualHash(filter.PerceptualHash.Value),
                prepared.IsHashUsable
            );

            foreach (ulong pageHash in pageHashes)
            {
                bool directMatch = ImageFilterMatchPolicy.TryMatchPerceptualHash(
                    pageHash,
                    filter,
                    out int directDistance
                );
                bool preparedMatch = ImageFilterMatchPolicy.TryMatchPerceptualHash(
                    pageHash,
                    prepared,
                    out int preparedDistance
                );

                Assert.Equal(directMatch, preparedMatch);
                Assert.Equal(directDistance, preparedDistance);
            }
        }

        // The batch preparation produces the same state as preparing each filter individually.
        for (int i = 0; i < filters.Length; i++)
        {
            Assert.Equal(filters[i], preparedList[i].Filter);
            Assert.Equal(filters[i].PerceptualHash, preparedList[i].FilterHash);
            Assert.Equal(preparedList[i].IsEligible, Prepare(filters[i]).IsEligible);
        }

        static PreparedPerceptualFilter Prepare(FilteredImage filter) =>
            ImageFilterMatchPolicy.PreparePerceptualFilter(filter);
    }

    private static FilteredImage CreateFilter(
        ulong? perceptualHash,
        PerceptualHashProvenance provenance
    ) =>
        new()
        {
            Library = new Library { Name = "L", NotUpscaledLibraryPath = "/orig" },
            OriginalFileName = "ad.png",
            PerceptualHash = perceptualHash,
            PerceptualHashProvenance = provenance,
        };
}
