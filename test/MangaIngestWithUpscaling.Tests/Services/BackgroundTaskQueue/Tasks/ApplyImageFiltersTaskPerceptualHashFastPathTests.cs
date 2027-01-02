using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.ImageFiltering;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using ChapterPage = MangaIngestWithUpscaling.Data.LibraryManagement.ChapterPage;

namespace MangaIngestWithUpscaling.Tests.Services.BackgroundTaskQueue.Tasks;

public class ApplyImageFiltersTaskPerceptualHashFastPathTests
{
    // A normal 64-bit pHash has popcount 32. FilterHash has bits 16-31 and 48-63 set.
    private const ulong FilterHash = 0xFFFF_0000_FFFF_0000UL;

    // Distance 2 from FilterHash while keeping popcount 32: one set bit (16) turned off and
    // one clear bit (0) turned on.
    private const ulong PageHashAtDistanceTwo = FilterHash ^ 0x0000_0000_0001_0001UL;

    // Distance 4 from FilterHash while keeping popcount 32: two set bits (16, 17) turned off and
    // two clear bits (0, 1) turned on.
    private const ulong PageHashAtDistanceFour = FilterHash ^ 0x0000_0000_0003_0003UL;

    // Distance 1 from FilterHash, so popcount 33 (degenerate): impossible for a normal page hash.
    private const ulong DegenerateHashAtDistanceOne = FilterHash ^ 0x0000_0000_0000_0001UL;

    [Fact]
    public void FindMatchedPageIds_MatchesExactContentHashAndPerceptualHash()
    {
        var filters = new[]
        {
            new FilteredImage
            {
                Library = new Library { Name = "L", NotUpscaledLibraryPath = "/orig" },
                OriginalFileName = "ad.png",
                ContentHash = "abc123",
                PerceptualHash = FilterHash,
            },
        };

        var pages = new[]
        {
            new ApplyImageFiltersTask.ChapterPageHashProjection(
                1,
                10,
                "001.jpg",
                PageHashAtDistanceFour,
                "other"
            ),
            new ApplyImageFiltersTask.ChapterPageHashProjection(
                2,
                10,
                "002.jpg",
                PageHashAtDistanceFour,
                "abc123"
            ),
            new ApplyImageFiltersTask.ChapterPageHashProjection(
                3,
                10,
                "003.jpg",
                FilterHash,
                "other2"
            ),
        };

        List<int> matched = ApplyImageFiltersTask.FindMatchedPageIds(pages, filters);
        Assert.Equal([2, 3], matched);
    }

    [Fact]
    public void FindMatchedPageIds_MatchesPerceptualHashAtHammingDistanceTwo()
    {
        var filters = new[] { CreateFilter("ad.png", "unrelated", FilterHash) };
        var pages = new[]
        {
            new ApplyImageFiltersTask.ChapterPageHashProjection(
                7,
                10,
                "007.jpg",
                PageHashAtDistanceTwo,
                "page-content"
            ),
        };

        List<int> matched = ApplyImageFiltersTask.FindMatchedPageIds(pages, filters);
        Assert.Equal([7], matched);
    }

    [Fact]
    public void FindMatchedPageIds_RejectsPerceptualHashAtHammingDistanceFour()
    {
        var filters = new[] { CreateFilter("ad.png", "unrelated", FilterHash) };
        var pages = new[]
        {
            new ApplyImageFiltersTask.ChapterPageHashProjection(
                7,
                10,
                "007.jpg",
                PageHashAtDistanceFour,
                "page-content"
            ),
        };

        List<int> matched = ApplyImageFiltersTask.FindMatchedPageIds(pages, filters);
        Assert.Empty(matched);
    }

    [Fact]
    public void FindMatchedPageIds_RejectsDistanceOnePerceptualMatchBecauseHashesAreDegenerate()
    {
        var filters = new[] { CreateFilter("ad.png", "unrelated", FilterHash) };
        var pages = new[]
        {
            new ApplyImageFiltersTask.ChapterPageHashProjection(
                7,
                10,
                "007.jpg",
                DegenerateHashAtDistanceOne,
                "page-content"
            ),
        };

        Assert.Equal(33, System.Numerics.BitOperations.PopCount(DegenerateHashAtDistanceOne));
        List<int> matched = ApplyImageFiltersTask.FindMatchedPageIds(pages, filters);
        Assert.Empty(matched);
    }

    [Fact]
    public void FindMatchedPageIds_RejectsBlankPageHashSharedWithFilterAtDistanceZero()
    {
        const ulong blankHash = 0xF1D1_D0D0_2E28_0ED0UL;
        var filters = new[] { CreateFilter("blank-page.png", "unrelated", blankHash) };
        var pages = new[]
        {
            new ApplyImageFiltersTask.ChapterPageHashProjection(
                11,
                10,
                "011.jpg",
                blankHash,
                "page-content"
            ),
            new ApplyImageFiltersTask.ChapterPageHashProjection(12, 10, "012.jpg", 0UL, "other"),
        };
        // Distance-zero blank pages must not match: the blank hash has popcount 27, not 32.
        var zeroFilter = new[] { CreateFilter("zero.png", "unrelated", 0UL) };

        Assert.Empty(ApplyImageFiltersTask.FindMatchedPageIds(pages, filters));
        Assert.Empty(ApplyImageFiltersTask.FindMatchedPageIds(pages, zeroFilter));
    }

    [Fact]
    public void FindMatchedPageIds_MatchesExactContentHashEvenWhenPerceptualHashesAreDegenerate()
    {
        var filters = new[]
        {
            CreateFilter("blank-page.png", "exact-md5", 0xF1D1_D0D0_2E28_0ED0UL),
        };
        var pages = new[]
        {
            new ApplyImageFiltersTask.ChapterPageHashProjection(
                11,
                10,
                "011.jpg",
                0xF1D1_D0D0_2E28_0ED0UL,
                "exact-md5"
            ),
            new ApplyImageFiltersTask.ChapterPageHashProjection(12, 10, "012.jpg", 0UL, "other"),
        };

        List<int> matched = ApplyImageFiltersTask.FindMatchedPageIds(pages, filters);
        Assert.Equal([11], matched);
    }

    [Fact]
    public void FindMatchedPageIds_RejectsEmptyClassFilterByPerceptualHashButMatchesExactContentHash()
    {
        FilteredImage filter = CreateFilter(
            "blank.png",
            "exact-md5",
            FilterHash,
            PerceptualHashProvenance.Original
        );
        filter.DenseDescriptor = EncodeDescriptor(DenseImageClass.Empty);
        Assert.True(
            DenseDescriptorCodec.TryReadClass(filter.DenseDescriptor, out DenseImageClass cls)
        );
        Assert.Equal(DenseImageClass.Empty, cls);

        var pages = new[]
        {
            new ApplyImageFiltersTask.ChapterPageHashProjection(
                11,
                10,
                "011.jpg",
                FilterHash,
                "other"
            ),
            new ApplyImageFiltersTask.ChapterPageHashProjection(
                12,
                10,
                "012.jpg",
                FilterHash,
                "exact-md5"
            ),
        };

        Assert.Equal([12], ApplyImageFiltersTask.FindMatchedPageIds(pages, [filter]));
    }

    [Fact]
    public void FindMatchedPageIds_KnownEmptyPageIdsRejectPerceptualHashButKeepExactContentHash()
    {
        FilteredImage filter = CreateFilter("normal.png", "exact-md5", FilterHash);
        var pages = new[]
        {
            new ApplyImageFiltersTask.ChapterPageHashProjection(
                11,
                10,
                "011.jpg",
                FilterHash,
                "other"
            ),
            new ApplyImageFiltersTask.ChapterPageHashProjection(
                12,
                10,
                "012.jpg",
                FilterHash,
                "exact-md5"
            ),
            new ApplyImageFiltersTask.ChapterPageHashProjection(
                13,
                10,
                "013.jpg",
                FilterHash,
                "other-2"
            ),
        };

        List<int> matched = ApplyImageFiltersTask.FindMatchedPageIds(
            pages,
            [filter],
            knownEmptyPageIds: new HashSet<int> { 11 }
        );

        Assert.Equal([12, 13], matched);
    }

    [Fact]
    public void FindMatchedPageIds_RejectsThumbnailDerivedFilterEvenAtDistanceZero()
    {
        FilteredImage filter = CreateFilter(
            "thumb.png",
            "unrelated",
            FilterHash,
            PerceptualHashProvenance.ThumbnailDerived
        );
        var pages = new[]
        {
            new ApplyImageFiltersTask.ChapterPageHashProjection(
                11,
                10,
                "011.jpg",
                FilterHash,
                "page-content"
            ),
        };

        Assert.Empty(ApplyImageFiltersTask.FindMatchedPageIds(pages, [filter]));
    }

    [Theory]
    [InlineData(PerceptualHashProvenance.LegacyUnknown)]
    [InlineData(PerceptualHashProvenance.Original)]
    public void FindMatchedPageIds_AcceptsLegacyUnknownAndOriginalPerceptualMatch(
        PerceptualHashProvenance provenance
    )
    {
        FilteredImage filter = CreateFilter("ad.png", "unrelated", FilterHash, provenance);
        var pages = new[]
        {
            new ApplyImageFiltersTask.ChapterPageHashProjection(
                11,
                10,
                "011.jpg",
                FilterHash,
                "page-content"
            ),
        };

        Assert.Equal([11], ApplyImageFiltersTask.FindMatchedPageIds(pages, [filter]));
    }

    [Fact]
    public void FindMatchedPageIds_ExactContentHashStillMatchesThumbnailDerivedFilter()
    {
        FilteredImage filter = CreateFilter(
            "thumb.png",
            "exact-md5",
            FilterHash,
            PerceptualHashProvenance.ThumbnailDerived
        );
        var pages = new[]
        {
            new ApplyImageFiltersTask.ChapterPageHashProjection(
                11,
                10,
                "011.jpg",
                FilterHash,
                "exact-md5"
            ),
            new ApplyImageFiltersTask.ChapterPageHashProjection(12, 10, "012.jpg", 0UL, "other"),
        };

        Assert.Equal([11], ApplyImageFiltersTask.FindMatchedPageIds(pages, [filter]));
    }

    [Fact]
    public void FindMatchedPageIds_WithDebugDisabled_MatchesIdenticallyAndSkipsDebugLogging()
    {
        var matchingFilter = CreateFilter("match.png", "unrelated", FilterHash);
        var thumbnailFilter = CreateFilter(
            "thumb.png",
            "unrelated-2",
            PageHashAtDistanceFour,
            PerceptualHashProvenance.ThumbnailDerived
        );
        var degenerateFilter = CreateFilter("degenerate.png", "unrelated-3", 0UL);
        var pages = new[]
        {
            new ApplyImageFiltersTask.ChapterPageHashProjection(
                11,
                10,
                "011.jpg",
                FilterHash,
                "page-content"
            ),
            new ApplyImageFiltersTask.ChapterPageHashProjection(
                12,
                10,
                "012.jpg",
                PageHashAtDistanceFour,
                "other"
            ),
        };
        var disabledLogger = new DisabledDebugLogger();

        // Page 11 exercises the match log branch, page 12 the thumbnail-skip and degenerate-hash
        // log branches. With debug disabled none of them may invoke the logger.
        List<int> matched = ApplyImageFiltersTask.FindMatchedPageIds(
            pages,
            [matchingFilter, thumbnailFilter, degenerateFilter],
            disabledLogger
        );

        Assert.Equal([11], matched);
        Assert.Equal(0, disabledLogger.LogCalls);
    }

    private static byte[] EncodeDescriptor(DenseImageClass imageClass) =>
        DenseDescriptorCodec.Encode(
            new DenseImageDescriptor(
                imageClass,
                new byte[256],
                new byte[256 * 256],
                new byte[512 * 512],
                new byte[512 * 512]
            )
        );

    private static FilteredImage CreateFilter(
        string name,
        string contentHash,
        ulong perceptualHash
    ) => CreateFilter(name, contentHash, perceptualHash, PerceptualHashProvenance.LegacyUnknown);

    private static FilteredImage CreateFilter(
        string name,
        string contentHash,
        ulong perceptualHash,
        PerceptualHashProvenance provenance
    ) =>
        new()
        {
            Library = new Library { Name = "L", NotUpscaledLibraryPath = "/orig" },
            OriginalFileName = name,
            ContentHash = contentHash,
            PerceptualHash = perceptualHash,
            PerceptualHashProvenance = provenance,
        };

    [Fact]
    public async Task ProcessAsync_SkipsUnhashedAndNonMatchingChapters_WithoutOpeningCbz()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabaseHelper.TestDbContext testDb = TestDatabaseHelper.CreateDatabase();
        ApplicationDbContext db = testDb.Context;

        var library = new Library
        {
            Name = "DbOnlyLib",
            NotUpscaledLibraryPath = Path.Combine(
                Path.GetTempPath(),
                "miwu-dbonly-" + Guid.NewGuid().ToString("N")
            ),
        };
        var filter = new FilteredImage
        {
            Library = library,
            OriginalFileName = "ad.png",
            ContentHash = "deadbeef",
            PerceptualHash = 0xFFFF_FFFF_FFFF_FFFFUL,
        };
        library.FilteredImages.Add(filter);
        db.Libraries.Add(library);

        var manga = new Manga { PrimaryTitle = "DbOnlyManga", Library = library };
        var indexedNonMatching = new Chapter
        {
            Manga = manga,
            FileName = "ch1.cbz",
            RelativePath = "DbOnlyManga/ch1.cbz",
        };
        var unhashedChapter = new Chapter
        {
            Manga = manga,
            FileName = "ch2.cbz",
            RelativePath = "DbOnlyManga/ch2.cbz",
        };
        db.Chapters.AddRange(indexedNonMatching, unhashedChapter);
        await db.SaveChangesAsync(ct);

        db.ChapterPages.AddRange(
            new ChapterPage
            {
                ChapterId = indexedNonMatching.Id,
                PageIndex = 0,
                EntryName = "001.jpg",
                PerceptualHash = 0x0000_0000_0000_0001UL,
                ContentHash = "1111",
            },
            new ChapterPage
            {
                ChapterId = indexedNonMatching.Id,
                PageIndex = 1,
                EntryName = "002.jpg",
                PerceptualHash = 0x0000_0000_0000_0002UL,
                ContentHash = "2222",
            }
        );
        await db.SaveChangesAsync(ct);

        IImageFilterService filterService = Substitute.For<IImageFilterService>();

        var services = new ServiceCollection();
        services.AddSingleton(db);
        services.AddSingleton(filterService);
        services.AddLogging();
        using ServiceProvider provider = services.BuildServiceProvider();

        var task = new ApplyImageFiltersTask { LibraryId = library.Id, LibraryName = library.Name };
        await task.ProcessAsync(provider, ct);

        await filterService
            .DidNotReceive()
            .ApplyFiltersToChapterAsync(
                Arg.Any<string>(),
                Arg.Any<string?>(),
                Arg.Any<IEnumerable<FilteredImage>>(),
                Arg.Any<ImageFilterLibraryMutationScope>(),
                Arg.Any<CancellationToken>()
            );
        Assert.Equal(2, task.Progress.Current);
    }

    private sealed class DisabledDebugLogger : ILogger
    {
        public int LogCalls { get; private set; }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => false;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        ) => LogCalls++;
    }
}
