using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.ImageFiltering;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using ChapterPage = MangaIngestWithUpscaling.Data.LibraryManagement.ChapterPage;

namespace MangaIngestWithUpscaling.Tests.Services.BackgroundTaskQueue.Tasks;

public class ApplyImageFiltersTaskPerceptualHashFastPathTests
{
    [Fact]
    public void ShouldSkipChapterByPerceptualHash_ReturnsTrueOnlyWhenAllPagesHashedAndNoneMatch()
    {
        IImageFilterService filterService = Substitute.For<IImageFilterService>();
        filterService.CalculateImageSimilarity(0x1111UL, 0x9999UL).Returns(50.0);
        filterService.CalculateImageSimilarity(0x2222UL, 0x9999UL).Returns(60.0);
        filterService
            .CalculateImageSimilarity(0x9999UL, 0x9999UL)
            .Returns(ImageFilterService.MinSimilarityPercentage);

        var nonMatchingAllHashed = new[]
        {
            new ApplyImageFiltersTask.ChapterPageHashProjection(1, 10, "001.jpg", 0x1111UL),
            new ApplyImageFiltersTask.ChapterPageHashProjection(2, 10, "002.jpg", 0x2222UL),
        };
        Assert.True(
            ApplyImageFiltersTask.ShouldSkipChapterByPerceptualHash(
                nonMatchingAllHashed,
                [0x9999UL],
                filterService
            )
        );

        var partiallyHashed = new[]
        {
            new ApplyImageFiltersTask.ChapterPageHashProjection(1, 10, "001.jpg", 0x1111UL),
            new ApplyImageFiltersTask.ChapterPageHashProjection(2, 10, "002.jpg", null),
        };
        Assert.False(
            ApplyImageFiltersTask.ShouldSkipChapterByPerceptualHash(
                partiallyHashed,
                [0x9999UL],
                filterService
            )
        );

        var matchingPage = new[]
        {
            new ApplyImageFiltersTask.ChapterPageHashProjection(1, 10, "001.jpg", 0x1111UL),
            new ApplyImageFiltersTask.ChapterPageHashProjection(2, 10, "002.jpg", 0x9999UL),
        };
        Assert.False(
            ApplyImageFiltersTask.ShouldSkipChapterByPerceptualHash(
                matchingPage,
                [0x9999UL],
                filterService
            )
        );
    }

    [Fact]
    public async Task ProcessAsync_SkipsOpeningCbz_WhenAllPagesAreHashedAndNoFilterMatches()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabaseHelper.TestDbContext testDb = TestDatabaseHelper.CreateDatabase();
        ApplicationDbContext db = testDb.Context;

        var library = new Library
        {
            Name = "FastPathLib",
            NotUpscaledLibraryPath = Path.Combine(
                Path.GetTempPath(),
                "miwu-fastpath-" + Guid.NewGuid().ToString("N")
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

        var manga = new Manga { PrimaryTitle = "FastPathManga", Library = library };
        var chapter = new Chapter
        {
            Manga = manga,
            FileName = "ch1.cbz",
            RelativePath = "FastPathManga/ch1.cbz",
        };
        db.Chapters.Add(chapter);
        await db.SaveChangesAsync(ct);

        db.ChapterPages.AddRange(
            new ChapterPage
            {
                ChapterId = chapter.Id,
                PageIndex = 0,
                EntryName = "001.jpg",
                PerceptualHash = 0x0000_0000_0000_0001UL,
            },
            new ChapterPage
            {
                ChapterId = chapter.Id,
                PageIndex = 1,
                EntryName = "002.jpg",
                PerceptualHash = 0x0000_0000_0000_0002UL,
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
        Assert.Equal(1, task.Progress.Current);
    }
}
