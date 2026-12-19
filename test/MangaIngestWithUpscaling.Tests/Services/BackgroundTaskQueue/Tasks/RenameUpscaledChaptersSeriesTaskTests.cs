using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.BackgroundTaskQueue.Tasks;

public class RenameUpscaledChaptersSeriesTaskTests : IAsyncDisposable
{
    private readonly TestDatabase _database;
    private readonly ServiceProvider _provider;
    private readonly IMangaMetadataChanger _metadataChanger =
        Substitute.For<IMangaMetadataChanger>();
    private readonly IFileSystem _fileSystem = Substitute.For<IFileSystem>();

    public RenameUpscaledChaptersSeriesTaskTests()
    {
        _database = TestDatabaseFactory.Create();
        using (ApplicationDbContext schema = _database.CreateContext()) { }

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<ApplicationDbContext>(options => _database.Configure(options));
        services.AddSingleton(_metadataChanger);
        services.AddSingleton(_fileSystem);
        services.AddSingleton(Substitute.For<IStringLocalizer<RenameUpscaledChaptersSeriesTask>>());
        _provider = services.BuildServiceProvider();
    }

    public async ValueTask DisposeAsync()
    {
        await _provider.DisposeAsync();
        await _database.DisposeAsync();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ProcessAsync_WhenLibraryRootsAreEqual_RefusesWithoutMovingOrApplyingTitle()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string sharedRoot = Directory.CreateTempSubdirectory("rename-equal-root-").FullName;
        try
        {
            const string relativePath = "Series/Chapter 1.cbz";
            string sourcePath = Path.Combine(sharedRoot, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
            byte[] originalBytes = [1, 2, 3, 4];
            await File.WriteAllBytesAsync(sourcePath, originalBytes, ct);
            int chapterId = await SeedChapterAsync(sharedRoot, sharedRoot, relativePath, ct);

            var task = new RenameUpscaledChaptersSeriesTask(chapterId, sourcePath, "New Title");

            InvalidOperationException exception =
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    task.ProcessAsync(_provider, ct)
                );

            Assert.Contains("same path or aliased", exception.Message);
            Assert.Equal(originalBytes, await File.ReadAllBytesAsync(sourcePath, ct));
            await _metadataChanger
                .DidNotReceive()
                .ApplyMangaTitleToUpscaledAsync(
                    Arg.Any<Chapter>(),
                    Arg.Any<string>(),
                    Arg.Any<string>()
                );
        }
        finally
        {
            Directory.Delete(sharedRoot, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ProcessAsync_WhenUpscaledRootIsSymlinkToNotUpscaledRoot_RefusesWithoutMoving()
    {
        Assert.SkipWhen(
            OperatingSystem.IsWindows(),
            "Symbolic links require elevated privileges on Windows."
        );

        CancellationToken ct = TestContext.Current.CancellationToken;
        string originalRoot = Directory.CreateTempSubdirectory("rename-symlink-original-").FullName;
        string linkedRoot = Path.Combine(
            Path.GetTempPath(),
            "rename-symlink-root-" + Guid.NewGuid()
        );
        try
        {
            bool linked = true;
            try
            {
                Directory.CreateSymbolicLink(linkedRoot, originalRoot);
            }
            catch (Exception ex)
                when (ex
                        is IOException
                            or UnauthorizedAccessException
                            or PlatformNotSupportedException
                            or System.Security.SecurityException
                )
            {
                linked = false;
            }

            Assert.SkipWhen(!linked, "Symbolic links are not supported in this environment.");

            const string relativePath = "Series/Chapter 1.cbz";
            string sourcePath = Path.Combine(originalRoot, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
            byte[] originalBytes = [5, 6, 7, 8];
            await File.WriteAllBytesAsync(sourcePath, originalBytes, ct);
            int chapterId = await SeedChapterAsync(originalRoot, linkedRoot, relativePath, ct);

            var task = new RenameUpscaledChaptersSeriesTask(chapterId, sourcePath, "New Title");

            InvalidOperationException exception =
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    task.ProcessAsync(_provider, ct)
                );

            Assert.Contains("same path or aliased", exception.Message);
            Assert.Equal(originalBytes, await File.ReadAllBytesAsync(sourcePath, ct));
            await _metadataChanger
                .DidNotReceive()
                .ApplyMangaTitleToUpscaledAsync(
                    Arg.Any<Chapter>(),
                    Arg.Any<string>(),
                    Arg.Any<string>()
                );
        }
        finally
        {
            if (Directory.Exists(linkedRoot))
            {
                Directory.Delete(linkedRoot);
            }

            Directory.Delete(originalRoot, recursive: true);
        }
    }

    private async Task<int> SeedChapterAsync(
        string notUpscaledRoot,
        string upscaledRoot,
        string relativePath,
        CancellationToken cancellationToken
    )
    {
        await using ApplicationDbContext seed = await _database.CreateContextAsync(
            cancellationToken
        );
        var library = new Library
        {
            Name = "Library",
            NotUpscaledLibraryPath = notUpscaledRoot,
            UpscaledLibraryPath = upscaledRoot,
        };
        var manga = new Manga { PrimaryTitle = "Series", Library = library };
        var chapter = new Chapter
        {
            Manga = manga,
            FileName = Path.GetFileName(relativePath),
            RelativePath = relativePath,
            IsUpscaled = true,
        };
        manga.Chapters.Add(chapter);
        library.MangaSeries.Add(manga);
        seed.Libraries.Add(library);
        await seed.SaveChangesAsync(cancellationToken);
        return chapter.Id;
    }
}
