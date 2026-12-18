using System.IO.Compression;
using System.Text;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.Integrations;
using MangaIngestWithUpscaling.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using MudBlazor;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.BackgroundTaskQueue.Tasks;

/// <summary>
/// A rename can commit while the upscaler is still working, so the result it writes lands at the
/// old title's path with stale ComicInfo.xml metadata. The task must move/reconcile the finished
/// archive to the chapter's new path instead of leaving an orphaned old-title archive.
/// </summary>
public sealed class UpscaleTaskRenameTests : IAsyncDisposable
{
    private readonly TestDatabase _database;
    private readonly ServiceProvider _provider;
    private readonly string _root;

    public UpscaleTaskRenameTests()
    {
        _database = TestDatabaseFactory.Create();
        _root = Directory.CreateTempSubdirectory("upscale-rename-test-").FullName;

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<ApplicationDbContext>(options => _database.Configure(options));
        services.AddSingleton<IFileSystem>(new GenericFileSystem());
        services.AddSingleton<IMetadataHandlingService>(sp => new MetadataHandlingService(
            sp.GetRequiredService<ILogger<MetadataHandlingService>>(),
            new GenericFileSystem()
        ));
        services.AddSingleton<IPreprocessedInputCache>(new PreprocessedInputCache());
        services.AddSingleton(Substitute.For<IUpscaler>());
        services.AddSingleton(Substitute.For<IChapterChangedNotifier>());
        services.AddSingleton(Substitute.For<IDialogService>());
        services.AddSingleton(Substitute.For<ITaskQueue>());
        services.AddSingleton(Substitute.For<IStringLocalizer<UpscaleTask>>());
        services.AddSingleton(Substitute.For<IStringLocalizer<MangaMetadataChanger>>());
        services.AddSingleton<IMangaMetadataChanger>(sp => new MangaMetadataChanger(
            sp.GetRequiredService<IMetadataHandlingService>(),
            sp.GetRequiredService<ApplicationDbContext>(),
            sp.GetRequiredService<IDialogService>(),
            sp.GetRequiredService<ILogger<MangaMetadataChanger>>(),
            sp.GetRequiredService<ITaskQueue>(),
            sp.GetRequiredService<IFileSystem>(),
            sp.GetRequiredService<IChapterChangedNotifier>(),
            sp.GetRequiredService<IStringLocalizer<MangaMetadataChanger>>()
        ));
        _provider = services.BuildServiceProvider();
    }

    public async ValueTask DisposeAsync()
    {
        await _provider.DisposeAsync();
        await _database.DisposeAsync();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenMangaIsRenamedWhileUpscaling_MovesOutputToNewTitleAndUpdatesMetadata()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        string notUpscaledRoot = Path.Combine(_root, "not_upscaled");
        string upscaledRoot = Path.Combine(_root, "upscaled");
        Directory.CreateDirectory(notUpscaledRoot);
        Directory.CreateDirectory(upscaledRoot);

        string relativePath = Path.Combine("Old Title", "Chapter 1.cbz");
        string oldSourcePath = Path.Combine(notUpscaledRoot, relativePath);
        string oldUpscaledPath = Path.Combine(upscaledRoot, relativePath);
        string newRelativePath = ChapterArchivePath.Relative("New Title", "Chapter 1.cbz");
        string newSourcePath = Path.Combine(notUpscaledRoot, newRelativePath);
        string newUpscaledPath = Path.Combine(upscaledRoot, newRelativePath);

        Directory.CreateDirectory(Path.GetDirectoryName(oldSourcePath)!);
        CreateCbz(
            oldSourcePath,
            ("001.jpg", new byte[] { 1, 2, 3 }),
            ("002.jpg", new byte[] { 4, 5, 6 }),
            ("ComicInfo.xml", ComicInfo("Old Title"))
        );

        int chapterId;
        int profileId;
        int mangaId;
        await using (ApplicationDbContext seed = await _database.CreateContextAsync(ct))
        {
            var profile = new UpscalerProfile
            {
                Name = "Test Profile",
                ScalingFactor = ScaleFactor.TwoX,
                CompressionFormat = CompressionFormat.Png,
                Quality = 90,
            };
            var library = new Library
            {
                Name = "Test Library",
                NotUpscaledLibraryPath = notUpscaledRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            var manga = new Manga
            {
                PrimaryTitle = "Old Title",
                Library = library,
                UpscalerProfilePreference = profile,
            };
            var chapter = new Chapter
            {
                Manga = manga,
                FileName = "Chapter 1.cbz",
                RelativePath = relativePath,
                UpscalerProfile = profile,
                IsUpscaled = false,
            };
            manga.Chapters.Add(chapter);
            seed.AddRange(library, profile, manga, chapter);
            await seed.SaveChangesAsync(ct);
            chapterId = chapter.Id;
            profileId = profile.Id;
            mangaId = manga.Id;
        }

        var upscaler = _provider.GetRequiredService<IUpscaler>();
        upscaler
            .Upscale(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<UpscalerProfile>(),
                Arg.Any<IProgress<UpscaleProgress>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(async callInfo =>
            {
                string outputPath = callInfo.ArgAt<string>(1);

                // Simulate a concurrent title rename committed in its own context while the
                // upscaler was working: the original moves to the new title directory and the DB
                // row points there, but the upscaler still writes its result to the old target.
                await RenameMangaAsync(mangaId, ct);

                Assert.Equal(oldUpscaledPath, outputPath);
                Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
                CreateCbz(
                    outputPath,
                    ("001.webp", new byte[] { 3, 2, 1 }),
                    ("002.webp", new byte[] { 6, 5, 4 }),
                    ("ComicInfo.xml", ComicInfo("Old Title"))
                );
            });

        var task = new UpscaleTask { ChapterId = chapterId, UpscalerProfileId = profileId };

        // Act
        await task.ProcessAsync(_provider, ct);

        // Assert
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter verifiedChapter = await verify
            .Chapters.Include(c => c.Manga)
            .FirstAsync(c => c.Id == chapterId, ct);
        Assert.Equal("New Title", verifiedChapter.Manga.PrimaryTitle);
        Assert.Equal(newRelativePath, verifiedChapter.RelativePath);
        Assert.True(verifiedChapter.IsUpscaled);

        Assert.True(File.Exists(newSourcePath));
        Assert.False(File.Exists(oldSourcePath));

        Assert.True(File.Exists(newUpscaledPath));
        Assert.False(File.Exists(oldUpscaledPath));
        Assert.False(Directory.Exists(Path.GetDirectoryName(oldUpscaledPath)!));

        ExtractedMetadata metadata = await _provider
            .GetRequiredService<IMetadataHandlingService>()
            .GetSeriesAndTitleFromComicInfoAsync(newUpscaledPath);
        Assert.Equal("New Title", metadata.Series);
        Assert.Equal("Chapter 1", metadata.ChapterTitle);
        Assert.Equal("1", metadata.Number);

        using ZipArchive archive = ZipFile.OpenRead(newUpscaledPath);
        Assert.Equal(new byte[] { 3, 2, 1 }, ReadEntry(archive, "001.webp"));
        Assert.Equal(new byte[] { 6, 5, 4 }, ReadEntry(archive, "002.webp"));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenRenameAdoptsValidTargetAndUpscalerWritesStaleOutput_PreservesAdoptedTarget()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        string notUpscaledRoot = Path.Combine(_root, "not_upscaled");
        string upscaledRoot = Path.Combine(_root, "upscaled");
        Directory.CreateDirectory(notUpscaledRoot);
        Directory.CreateDirectory(upscaledRoot);

        string relativePath = Path.Combine("Old Title", "Chapter 1.cbz");
        string oldSourcePath = Path.Combine(notUpscaledRoot, relativePath);
        string oldUpscaledPath = Path.Combine(upscaledRoot, relativePath);
        string newRelativePath = ChapterArchivePath.Relative("New Title", "Chapter 1.cbz");
        string newSourcePath = Path.Combine(notUpscaledRoot, newRelativePath);
        string newUpscaledPath = Path.Combine(upscaledRoot, newRelativePath);

        Directory.CreateDirectory(Path.GetDirectoryName(oldSourcePath)!);
        CreateCbz(
            oldSourcePath,
            ("001.jpg", new byte[] { 1, 2, 3 }),
            ("002.jpg", new byte[] { 4, 5, 6 }),
            ("ComicInfo.xml", ComicInfo("Old Title"))
        );

        int chapterId;
        int profileId;
        int mangaId;
        await using (ApplicationDbContext seed = await _database.CreateContextAsync(ct))
        {
            var profile = new UpscalerProfile
            {
                Name = "Test Profile",
                ScalingFactor = ScaleFactor.TwoX,
                CompressionFormat = CompressionFormat.Png,
                Quality = 90,
            };
            var library = new Library
            {
                Name = "Test Library",
                NotUpscaledLibraryPath = notUpscaledRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            var manga = new Manga
            {
                PrimaryTitle = "Old Title",
                Library = library,
                UpscalerProfilePreference = profile,
            };
            var chapter = new Chapter
            {
                Manga = manga,
                FileName = "Chapter 1.cbz",
                RelativePath = relativePath,
                UpscalerProfile = profile,
                IsUpscaled = false,
            };
            manga.Chapters.Add(chapter);
            seed.AddRange(library, profile, manga, chapter);
            await seed.SaveChangesAsync(ct);
            chapterId = chapter.Id;
            profileId = profile.Id;
            mangaId = manga.Id;
        }

        byte[] adoptedPage1 = [9, 9, 9];
        byte[] adoptedPage2 = [8, 8, 8];
        var upscaler = _provider.GetRequiredService<IUpscaler>();
        upscaler
            .Upscale(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<UpscalerProfile>(),
                Arg.Any<IProgress<UpscaleProgress>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(async callInfo =>
            {
                string outputPath = callInfo.ArgAt<string>(1);

                // The concurrent rename already adopted a valid upscaled archive at the new
                // canonical path.
                await RenameMangaAsync(mangaId, ct);
                CreateCbz(
                    newUpscaledPath,
                    ("001.webp", adoptedPage1),
                    ("002.webp", adoptedPage2),
                    ("ComicInfo.xml", ComicInfo("Old Title"))
                );

                // The upscaler still writes its (valid but redundant) result to the old path.
                Assert.Equal(oldUpscaledPath, outputPath);
                CreateCbz(
                    outputPath,
                    ("001.webp", new byte[] { 1, 1, 1 }),
                    ("002.webp", new byte[] { 2, 2, 2 }),
                    ("ComicInfo.xml", ComicInfo("Old Title"))
                );
            });

        var task = new UpscaleTask { ChapterId = chapterId, UpscalerProfileId = profileId };

        // Act
        await task.ProcessAsync(_provider, ct);

        // Assert: canonical adopted bytes win over the stale output, which is removed as a verified duplicate.
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter verifiedChapter = await verify
            .Chapters.Include(c => c.Manga)
            .FirstAsync(c => c.Id == chapterId, ct);
        Assert.Equal("New Title", verifiedChapter.Manga.PrimaryTitle);
        Assert.Equal(newRelativePath, verifiedChapter.RelativePath);
        Assert.True(verifiedChapter.IsUpscaled);

        Assert.True(File.Exists(newSourcePath));
        Assert.False(File.Exists(oldSourcePath));
        Assert.True(File.Exists(newUpscaledPath));
        Assert.False(File.Exists(oldUpscaledPath));
        Assert.False(Directory.Exists(Path.GetDirectoryName(oldUpscaledPath)!));

        using ZipArchive archive = ZipFile.OpenRead(newUpscaledPath);
        Assert.Equal(adoptedPage1, ReadEntry(archive, "001.webp"));
        Assert.Equal(adoptedPage2, ReadEntry(archive, "002.webp"));

        ExtractedMetadata metadata = await _provider
            .GetRequiredService<IMetadataHandlingService>()
            .GetSeriesAndTitleFromComicInfoAsync(newUpscaledPath);
        Assert.Equal("New Title", metadata.Series);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenRelativePathChangesWithSameTitleAndFileName_MovesOutputToCanonicalPath()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        string notUpscaledRoot = Path.Combine(_root, "not_upscaled");
        string upscaledRoot = Path.Combine(_root, "upscaled");
        Directory.CreateDirectory(notUpscaledRoot);
        Directory.CreateDirectory(upscaledRoot);

        const string title = "Old Title";
        const string fileName = "Chapter 1.cbz";
        string legacyRelative = Path.Combine("Legacy", fileName);
        string legacySource = Path.Combine(notUpscaledRoot, legacyRelative);
        string legacyUpscaled = Path.Combine(upscaledRoot, legacyRelative);
        string canonicalRelative = ChapterArchivePath.Relative(title, fileName);
        string canonicalSource = Path.Combine(notUpscaledRoot, canonicalRelative);
        string canonicalUpscaled = Path.Combine(upscaledRoot, canonicalRelative);

        Directory.CreateDirectory(Path.GetDirectoryName(legacySource)!);
        CreateCbz(
            legacySource,
            ("001.jpg", new byte[] { 1, 2, 3 }),
            ("002.jpg", new byte[] { 4, 5, 6 }),
            ("ComicInfo.xml", ComicInfo(title))
        );

        int chapterId;
        int profileId;
        await using (ApplicationDbContext seed = await _database.CreateContextAsync(ct))
        {
            var profile = new UpscalerProfile
            {
                Name = "Test Profile",
                ScalingFactor = ScaleFactor.TwoX,
                CompressionFormat = CompressionFormat.Png,
                Quality = 90,
            };
            var library = new Library
            {
                Name = "Test Library",
                NotUpscaledLibraryPath = notUpscaledRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            var manga = new Manga
            {
                PrimaryTitle = title,
                Library = library,
                UpscalerProfilePreference = profile,
            };
            var chapter = new Chapter
            {
                Manga = manga,
                FileName = fileName,
                RelativePath = legacyRelative,
                UpscalerProfile = profile,
                IsUpscaled = false,
            };
            manga.Chapters.Add(chapter);
            seed.AddRange(library, profile, manga, chapter);
            await seed.SaveChangesAsync(ct);
            chapterId = chapter.Id;
            profileId = profile.Id;
        }

        var upscaler = _provider.GetRequiredService<IUpscaler>();
        upscaler
            .Upscale(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<UpscalerProfile>(),
                Arg.Any<IProgress<UpscaleProgress>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(async callInfo =>
            {
                string outputPath = callInfo.ArgAt<string>(1);

                // Title and file name are unchanged; only the chapter's relative path moves to the
                // canonical title directory while the upscaler is still running.
                await using (ApplicationDbContext moveDb = await _database.CreateContextAsync(ct))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(canonicalSource)!);
                    File.Move(legacySource, canonicalSource);
                    Chapter chapterToMove = await moveDb.Chapters.FirstAsync(
                        c => c.Id == chapterId,
                        ct
                    );
                    chapterToMove.RelativePath = canonicalRelative;
                    await moveDb.SaveChangesAsync(ct);
                }

                Assert.Equal(legacyUpscaled, outputPath);
                CreateCbz(
                    outputPath,
                    ("001.webp", new byte[] { 3, 2, 1 }),
                    ("002.webp", new byte[] { 6, 5, 4 }),
                    ("ComicInfo.xml", ComicInfo("Stale Series"))
                );
            });

        var task = new UpscaleTask { ChapterId = chapterId, UpscalerProfileId = profileId };

        // Act
        await task.ProcessAsync(_provider, ct);

        // Assert
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter verifiedChapter = await verify
            .Chapters.Include(c => c.Manga)
            .FirstAsync(c => c.Id == chapterId, ct);
        Assert.Equal(title, verifiedChapter.Manga.PrimaryTitle);
        Assert.Equal(fileName, verifiedChapter.FileName);
        Assert.Equal(canonicalRelative, verifiedChapter.RelativePath);
        Assert.True(verifiedChapter.IsUpscaled);

        Assert.True(File.Exists(canonicalSource));
        Assert.False(File.Exists(legacySource));
        Assert.True(File.Exists(canonicalUpscaled));
        Assert.False(File.Exists(legacyUpscaled));
        Assert.False(Directory.Exists(Path.GetDirectoryName(legacyUpscaled)!));

        ExtractedMetadata metadata = await _provider
            .GetRequiredService<IMetadataHandlingService>()
            .GetSeriesAndTitleFromComicInfoAsync(canonicalUpscaled);
        Assert.Equal(title, metadata.Series);

        using ZipArchive archive = ZipFile.OpenRead(canonicalUpscaled);
        Assert.Equal(new byte[] { 3, 2, 1 }, ReadEntry(archive, "001.webp"));
        Assert.Equal(new byte[] { 6, 5, 4 }, ReadEntry(archive, "002.webp"));
    }

    private async Task RenameMangaAsync(int mangaId, CancellationToken cancellationToken)
    {
        await using ApplicationDbContext renameDb = await _database.CreateContextAsync(
            cancellationToken
        );
        Manga mangaToRename = await renameDb
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .FirstAsync(m => m.Id == mangaId, cancellationToken);
        var renameChanger = new MangaMetadataChanger(
            _provider.GetRequiredService<IMetadataHandlingService>(),
            renameDb,
            Substitute.For<IDialogService>(),
            Substitute.For<ILogger<MangaMetadataChanger>>(),
            Substitute.For<ITaskQueue>(),
            new GenericFileSystem(),
            Substitute.For<IChapterChangedNotifier>(),
            Substitute.For<IStringLocalizer<MangaMetadataChanger>>()
        );
        RenameResult result = await renameChanger.ChangeMangaTitle(
            mangaToRename,
            "New Title",
            cancellationToken: cancellationToken
        );
        Assert.Equal(RenameResult.Ok, result);
    }

    private static byte[] ComicInfo(string series) =>
        Encoding.UTF8.GetBytes(
            $"<ComicInfo><Title>Chapter 1</Title><Series>{series}</Series><Number>1</Number></ComicInfo>"
        );

    private static void CreateCbz(string path, params (string Name, byte[] Content)[] entries)
    {
        string? directory = Path.GetDirectoryName(path);
        if (directory is not null)
        {
            Directory.CreateDirectory(directory);
        }

        if (File.Exists(path))
        {
            File.Delete(path);
        }

        using FileStream stream = File.Create(path);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
        foreach ((string name, byte[] content) in entries)
        {
            ZipArchiveEntry entry = archive.CreateEntry(name);
            using Stream entryStream = entry.Open();
            entryStream.Write(content);
        }
    }

    private static byte[] ReadEntry(ZipArchive archive, string name)
    {
        using Stream stream = archive.GetEntry(name)!.Open();
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }
}
