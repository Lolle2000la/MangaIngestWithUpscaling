using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.ChapterManagement;
using MangaIngestWithUpscaling.Services.Integrations;
using MangaIngestWithUpscaling.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using MudBlazor;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.BackgroundTaskQueue.Tasks;

/// <summary>
///     Orphan-free publish invariant for the series-rename task: an active deletion marker owns
///     the chapter's (or its manga's) files, so the task must refuse to move/rename them instead
///     of recreating files for a chapter being deleted. The marker is in-memory (the
///     <see cref="DeletionMarkerService" /> singleton the task resolves through DI), committed
///     before the deletion acquires the library gate, so a marker visible under the held gate
///     always wins — these tests plant the marker before the task starts, which is exactly the
///     interleaving the check exists for. A marker that does not cover the chapter must not block
///     the rename.
/// </summary>
public class RenameUpscaledChaptersSeriesTaskDeletionMarkerTests : IAsyncDisposable
{
    private readonly TestDatabase _database;

    public RenameUpscaledChaptersSeriesTaskDeletionMarkerTests()
    {
        _database = TestDatabaseFactory.Create();
        using (ApplicationDbContext schema = _database.CreateContext()) { }
    }

    public async ValueTask DisposeAsync() => await _database.DisposeAsync();

    private async Task<(
        Library Library,
        Manga Manga,
        Chapter Chapter,
        string UpscaledPath
    )> SeedAsync(CancellationToken cancellationToken)
    {
        string tempRoot = Directory.CreateTempSubdirectory("rename-marker-").FullName;
        string notUpscaledRoot = Path.Combine(tempRoot, "not_upscaled");
        string upscaledRoot = Path.Combine(tempRoot, "upscaled");
        Directory.CreateDirectory(notUpscaledRoot);
        Directory.CreateDirectory(upscaledRoot);

        const string title = "Series Title";
        const string oldTitle = "Old Title";
        await using (
            ApplicationDbContext seed = await _database.CreateContextAsync(cancellationToken)
        )
        {
            var library = new Library
            {
                Name = "Library",
                NotUpscaledLibraryPath = notUpscaledRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            var manga = new Manga { PrimaryTitle = title, Library = library };
            var chapter = new Chapter
            {
                Manga = manga,
                FileName = "Chapter 1.cbz",
                RelativePath = ChapterArchivePath.Relative(title, "Chapter 1.cbz"),
                IsUpscaled = true,
            };
            manga.Chapters.Add(chapter);
            library.MangaSeries.Add(manga);
            seed.Libraries.Add(library);
            await seed.SaveChangesAsync(cancellationToken);

            // The original archive the pre-flight index protects, and the staged upscaled
            // archive the task is about to relocate under the new title.
            string originalPath = Path.Combine(
                notUpscaledRoot,
                ChapterArchivePath.Relative(title, "Chapter 1.cbz")
            );
            Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
            await File.WriteAllTextAsync(originalPath, "original bytes", cancellationToken);
            string upscaledPath = Path.Combine(
                upscaledRoot,
                ChapterArchivePath.Relative(oldTitle, "Chapter 1.cbz")
            );
            CreateCbz(upscaledPath, ["001.png"], ComicInfoXml(oldTitle, "Chapter 1", "1"));
            return (library, manga, chapter, upscaledPath);
        }
    }

    private ServiceProvider BuildProvider(DeletionMarkerService markers)
    {
        MetadataHandlingService realMetadataHandling = BuildMetadataHandling();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<ApplicationDbContext>(options => _database.Configure(options));
        services.AddSingleton<IFileSystem>(new GenericFileSystem());
        services.AddSingleton<IMetadataHandlingService>(realMetadataHandling);
        services.AddSingleton(Substitute.For<IStringLocalizer<RenameUpscaledChaptersSeriesTask>>());
        // Mirrors ServiceRegistration: one singleton instance under both marker interfaces so the
        // planted markers are the ones the task's ProcessAsync reads.
        services.AddSingleton(markers);
        services.AddSingleton<IDeletionMarkerManager>(sp =>
            sp.GetRequiredService<DeletionMarkerService>()
        );
        services.AddSingleton<IDeletionMarkerQuery>(sp =>
            sp.GetRequiredService<DeletionMarkerService>()
        );
        services.AddSingleton<IMangaMetadataChanger>(provider => new MangaMetadataChanger(
            realMetadataHandling,
            provider.GetRequiredService<ApplicationDbContext>(),
            Substitute.For<IDialogService>(),
            Substitute.For<ILogger<MangaMetadataChanger>>(),
            Substitute.For<ITaskQueue>(),
            provider.GetRequiredService<IFileSystem>(),
            Substitute.For<IChapterChangedNotifier>(),
            Substitute.For<IStringLocalizer<MangaMetadataChanger>>(),
            TestSchedulerFactory.CreateSubstitute()
        ));
        return services.BuildServiceProvider();
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenChapterScopedMarkerActive_RefusesWithoutMovingFiles()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga, Chapter chapter, string upscaledPath) = await SeedAsync(ct);
        DeletionMarkerService markers = new();
        // The chapter-deletion scope is alive across the task run, exactly like the inline
        // chapter-deletion flow that owns the marker while it deletes.
        using IDisposable scope = markers.BeginChapterDeletion(manga.Id, chapter.Id, library.Id);

        var task = new RenameUpscaledChaptersSeriesTask(chapter.Id, upscaledPath, "New Title");
        await using ServiceProvider provider = BuildProvider(markers);

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () =>
                task.ProcessAsync(provider, ct)
        );

        Assert.Contains("active deletion marker", exception.Message, StringComparison.Ordinal);
        // Nothing was moved or renamed: the deletion flow still owns these files.
        Assert.True(File.Exists(upscaledPath));
        Assert.False(
            File.Exists(
                Path.Combine(
                    Path.GetDirectoryName(Path.GetDirectoryName(upscaledPath))!,
                    ChapterArchivePath.Relative("New Title", "Chapter 1.cbz")
                )
            )
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenMangaScopedMarkerActive_RefusesWithoutMovingFiles()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga, Chapter chapter, string upscaledPath) = await SeedAsync(ct);
        // A manga-scoped marker (planted without chapter ids) covers every chapter of the
        // manga, including this one.
        DeletionMarkerService markers = new();
        markers.MarkMangaForDeletion(1, manga.Id, library.Id);

        var task = new RenameUpscaledChaptersSeriesTask(chapter.Id, upscaledPath, "New Title");
        await using ServiceProvider provider = BuildProvider(markers);

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () =>
                task.ProcessAsync(provider, ct)
        );

        Assert.Contains("active deletion marker", exception.Message, StringComparison.Ordinal);
        Assert.True(File.Exists(upscaledPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenMarkerDoesNotCoverTheChapter_ProceedsAndRelocates()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga, Chapter chapter, string upscaledPath) = await SeedAsync(ct);
        // A marker for another chapter of another manga must not collide: neither the
        // chapter-scoped nor the manga-scoped clause matches.
        DeletionMarkerService markers = new();
        using IDisposable scope = markers.BeginChapterDeletion(
            manga.Id + 1000,
            chapter.Id + 1000,
            library.Id
        );

        var task = new RenameUpscaledChaptersSeriesTask(chapter.Id, upscaledPath, "New Title");
        await using ServiceProvider provider = BuildProvider(markers);

        await task.ProcessAsync(provider, ct);

        string expectedUpscaledPath = Path.Combine(
            Path.GetDirectoryName(Path.GetDirectoryName(upscaledPath))!,
            ChapterArchivePath.Relative("New Title", "Chapter 1.cbz")
        );
        Assert.False(File.Exists(upscaledPath));
        Assert.True(File.Exists(expectedUpscaledPath));
        MetadataHandlingService metadataHandling = BuildMetadataHandling();
        ComicInfoReadResult metadata = await metadataHandling.ReadComicInfoAsync(
            expectedUpscaledPath
        );
        Assert.True(metadata.HasComicInfo);
        Assert.Equal("New Title", metadata.Metadata.Series);
    }

    private MetadataHandlingService BuildMetadataHandling() =>
        new(Substitute.For<ILogger<MetadataHandlingService>>(), new GenericFileSystem());

    private static string ComicInfoXml(string? series, string? title, string? number)
    {
        var root = new XElement("ComicInfo");
        if (series is not null)
        {
            root.Add(new XElement("Series", series));
        }

        if (title is not null)
        {
            root.Add(new XElement("Title", title));
        }

        if (number is not null)
        {
            root.Add(new XElement("Number", number));
        }

        return new XDocument(root).ToString(SaveOptions.DisableFormatting);
    }

    private static void CreateCbz(string path, IReadOnlyList<string> pages, string? comicInfoXml)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using FileStream stream = File.Create(path);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
        foreach (string page in pages)
        {
            ZipArchiveEntry entry = archive.CreateEntry(page);
            using Stream entryStream = entry.Open();
            entryStream.Write([1, 2, 3]);
        }

        if (comicInfoXml is not null)
        {
            ZipArchiveEntry entry = archive.CreateEntry("ComicInfo.xml");
            using Stream entryStream = entry.Open();
            entryStream.Write(Encoding.UTF8.GetBytes(comicInfoXml));
        }
    }
}
