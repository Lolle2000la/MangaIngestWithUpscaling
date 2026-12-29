using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.ImageFiltering;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using ChapterPage = MangaIngestWithUpscaling.Data.LibraryManagement.ChapterPage;

namespace MangaIngestWithUpscaling.Tests.Services.BackgroundTaskQueue.Tasks;

public class ApplyImageFiltersTaskPerceptualHashFastPathTests
{
    [Fact]
    public void FindMatchedPageIds_MatchesExactContentHashAndPerceptualHash()
    {
        IImageFilterService filterService = Substitute.For<IImageFilterService>();
        filterService.CalculateImageSimilarity(0x1111UL, 0x9999UL).Returns(50.0);
        filterService
            .CalculateImageSimilarity(0x9999UL, 0x9999UL)
            .Returns(ImageFilterService.MinSimilarityPercentage);

        var filters = new[]
        {
            new FilteredImage
            {
                Library = new Library { Name = "L", NotUpscaledLibraryPath = "/orig" },
                OriginalFileName = "ad.png",
                ContentHash = "abc123",
                PerceptualHash = 0x9999UL,
            },
        };

        var pages = new[]
        {
            new ApplyImageFiltersTask.ChapterPageHashProjection(
                1,
                10,
                "001.jpg",
                0x1111UL,
                "other"
            ),
            new ApplyImageFiltersTask.ChapterPageHashProjection(
                2,
                10,
                "002.jpg",
                0x1111UL,
                "abc123"
            ),
            new ApplyImageFiltersTask.ChapterPageHashProjection(
                3,
                10,
                "003.jpg",
                0x9999UL,
                "other2"
            ),
        };

        List<int> matched = ApplyImageFiltersTask.FindMatchedPageIds(pages, filters, filterService);
        Assert.Equal([2, 3], matched);
    }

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
        filterService.CalculateImageSimilarity(Arg.Any<ulong>(), Arg.Any<ulong>()).Returns(10.0);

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
}
