using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.ImageFiltering;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.BackgroundTaskQueue.Tasks;

/// <summary>
/// Regression guard for <see cref="ApplyImageFiltersTask"/>: the chapter path properties dereference
/// <c>Manga.Library</c>, which relationship fixup only fills in while the chapters are tracked.
/// Loading them with <c>AsNoTracking()</c> left <c>Manga.Library</c> null, so every chapter threw a
/// NullReferenceException that the per-chapter catch swallowed — the task silently filtered nothing.
/// </summary>
public class ApplyImageFiltersTaskTests : IAsyncDisposable
{
    private readonly TestDatabase _database;
    private readonly ServiceProvider _provider;
    private readonly IImageFilterService _imageFilterService =
        Substitute.For<IImageFilterService>();

    public ApplyImageFiltersTaskTests()
    {
        _database = TestDatabaseFactory.Create();
        using (ApplicationDbContext schema = _database.CreateContext()) { }

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<ApplicationDbContext>(options => _database.Configure(options));
        services.AddSingleton(_imageFilterService);
        _provider = services.BuildServiceProvider();

        _imageFilterService
            .ApplyFiltersToChapterAsync(
                Arg.Any<string>(),
                Arg.Any<string?>(),
                Arg.Any<IEnumerable<FilteredImage>>(),
                Arg.Any<ImageFilterLibraryMutationScope>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(new ImageFilterResult { FilteredCount = 0 });
    }

    public async ValueTask DisposeAsync()
    {
        await _provider.DisposeAsync();
        await _database.DisposeAsync();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ResolveChapterConcurrency_BoundsWorkerCount()
    {
        Assert.Equal(8, ApplyImageFiltersTask.ResolveChapterConcurrency(64));
        Assert.Equal(8, ApplyImageFiltersTask.ResolveChapterConcurrency(9));
        Assert.Equal(8, ApplyImageFiltersTask.ResolveChapterConcurrency(8));
        Assert.Equal(4, ApplyImageFiltersTask.ResolveChapterConcurrency(4));
        Assert.Equal(1, ApplyImageFiltersTask.ResolveChapterConcurrency(1));
        Assert.Equal(1, ApplyImageFiltersTask.ResolveChapterConcurrency(0));
    }

    [Fact]
    public async Task ProcessAsync_ResolvesChapterPathsThroughMangaLibrary()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        string libraryRoot = Directory.CreateTempSubdirectory("apply-filters-").FullName;
        try
        {
            const string relativePath = "Series/Chapter 1.cbz";
            string fullPath = Path.Combine(libraryRoot, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            await File.WriteAllTextAsync(fullPath, "dummy", ct);

            int libraryId;
            int chapterId;
            await using (var setup = _provider.CreateAsyncScope())
            {
                var db = setup.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                var library = new Library
                {
                    Name = "Library",
                    NotUpscaledLibraryPath = libraryRoot,
                };
                var filter = new FilteredImage
                {
                    Library = library,
                    OriginalFileName = "blocked.png",
                    ContentHash = "blocked-hash",
                    PerceptualHash = 0xCAFEUL,
                };
                library.FilteredImages.Add(filter);
                var manga = new Manga { PrimaryTitle = "Series", Library = library };
                var chapter = new Chapter
                {
                    Manga = manga,
                    FileName = "Chapter 1.cbz",
                    RelativePath = relativePath,
                };
                manga.Chapters.Add(chapter);
                library.MangaSeries.Add(manga);
                db.Libraries.Add(library);
                await db.SaveChangesAsync(ct);
                db.ChapterPages.Add(
                    new MangaIngestWithUpscaling.Data.LibraryManagement.ChapterPage
                    {
                        ChapterId = chapter.Id,
                        PageIndex = 0,
                        EntryName = "blocked.png",
                        ContentHash = filter.ContentHash,
                        PerceptualHash = filter.PerceptualHash,
                    }
                );
                await db.SaveChangesAsync(ct);
                libraryId = library.Id;
                chapterId = chapter.Id;
            }

            var task = new ApplyImageFiltersTask { LibraryId = libraryId, LibraryName = "Library" };
            await task.ProcessAsync(_provider, ct);

            // If fixup is broken the path dereference throws and is swallowed, so the filter service
            // is never called with the resolved path.
            await _imageFilterService
                .Received(1)
                .ApplyFiltersToChapterAsync(
                    fullPath,
                    null,
                    Arg.Any<IEnumerable<FilteredImage>>(),
                    Arg.Is<ImageFilterLibraryMutationScope>(scope =>
                        scope.OwnerChapterId == chapterId
                        && scope.Mode == ImageFilterMutationScopeMode.Library
                        && scope.LibraryRoots.Contains(libraryRoot)
                        && scope.OriginalLibraryRoots.Contains(libraryRoot)
                        && scope.FreshOriginalsLoader != null
                        && scope.OriginalsWorkspace != null
                        && scope.OriginalsWorkspaceSlot != null
                        && scope.OriginalsWorkspaceRoots != null
                    ),
                    Arg.Any<CancellationToken>()
                );
        }
        finally
        {
            Directory.Delete(libraryRoot, recursive: true);
        }
    }
}
