using System.Data.Common;
using System.IO.Compression;
using System.Text;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.ChapterManagement;
using MangaIngestWithUpscaling.Services.Integrations;
using MangaIngestWithUpscaling.Services.MetadataHandling;
using MangaIngestWithUpscaling.Services.Upscaling;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.ImageProcessing;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using MangaIngestWithUpscaling.Testing;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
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
    private readonly IUpscaler _upscaler;
    private readonly ITaskQueue _taskQueue;
    private readonly IMetadataHandlingService _metadataHandling;
    private readonly RecordingUpscaleTaskLogger _upscaleTaskLogger = new();
    private Func<Task>? _metadataReadHook;
    private string? _metadataHookPath;
    private readonly ClassifierDbFaultInterceptor _classifierDbFault = new();

    public UpscaleTaskRenameTests()
    {
        _database = TestDatabaseFactory.Create();
        _root = Directory.CreateTempSubdirectory("upscale-rename-test-").FullName;

        var services = new ServiceCollection();
        services.AddLogging();
        // Resolved in preference to the logging-factory logger so tests can assert on the task's
        // own messages (e.g. durable-artifact attribution warnings).
        services.AddSingleton<ILogger<UpscaleTask>>(_upscaleTaskLogger);
        services.AddDbContext<ApplicationDbContext>(options =>
        {
            _database.Configure(options);
            // Only contexts resolved from this provider (the task's own context) carry the fault
            // interceptor; test-owned contexts stay unaffected.
            options.AddInterceptors(_classifierDbFault);
        });
        services.AddSingleton<IFileSystem>(new GenericFileSystem());
        var realMetadata = new MetadataHandlingService(
            Substitute.For<ILogger<MetadataHandlingService>>(),
            new GenericFileSystem()
        );
        _metadataHandling = Substitute.For<IMetadataHandlingService>();
        _metadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(ci => ReadMetadataAsync(ci.Arg<string>(), realMetadata));
        _metadataHandling
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>())
            .Returns(ci =>
                realMetadata.WriteComicInfoAsync(
                    ci.ArgAt<string>(0),
                    ci.ArgAt<ExtractedMetadata>(1)
                )
            );
        _metadataHandling
            .PagesEqualAsync(Arg.Any<string?>(), Arg.Any<string?>())
            .Returns(ci =>
                realMetadata.PagesEqualAsync(ci.ArgAt<string?>(0), ci.ArgAt<string?>(1))
            );
        _metadataHandling
            .ReadComicInfoAsync(Arg.Any<string>())
            .Returns(ci => realMetadata.ReadComicInfoAsync(ci.Arg<string>()));
        services.AddSingleton(_metadataHandling);
        services.AddSingleton<IPreprocessedInputCache>(new PreprocessedInputCache());
        _upscaler = Substitute.For<IUpscaler>();
        _taskQueue = Substitute.For<ITaskQueue>();
        services.AddSingleton(_upscaler);
        services.AddSingleton(Substitute.For<IChapterChangedNotifier>());
        services.AddSingleton(Substitute.For<IDialogService>());
        services.AddSingleton(_taskQueue);
        services.AddTestUnifiedTaskScheduler();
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
            sp.GetRequiredService<IStringLocalizer<MangaMetadataChanger>>(),
            TestSchedulerFactory.CreateSubstitute()
        ));
        // UpscaleTask.ProcessAsync resolves the marker query through GetRequiredService, so the
        // fixture must register the in-memory marker service (mirrors ServiceRegistration).
        services.AddSingleton<DeletionMarkerService>();
        services.AddSingleton<IDeletionMarkerManager>(sp =>
            sp.GetRequiredService<DeletionMarkerService>()
        );
        services.AddSingleton<IDeletionMarkerQuery>(sp =>
            sp.GetRequiredService<DeletionMarkerService>()
        );
        _provider = services.BuildServiceProvider();
    }

    private async Task<ExtractedMetadata> ReadMetadataAsync(
        string path,
        MetadataHandlingService realMetadata
    )
    {
        Func<Task>? hook = _metadataReadHook;
        if (
            hook is not null
            && _metadataHookPath is not null
            && string.Equals(path, _metadataHookPath, StringComparison.Ordinal)
        )
        {
            _metadataReadHook = null;
            _metadataHookPath = null;
            await hook();
        }

        return await realMetadata.GetSeriesAndTitleFromComicInfoAsync(path);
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

                Assert.Equal(upscaledRoot, Path.GetDirectoryName(outputPath));
                Assert.StartsWith(".miwu-upscale-", Path.GetFileName(outputPath));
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
        Assert.Equal(
            StructuralImageFixtures.WithPayload(".webp", new byte[] { 3, 2, 1 }),
            ReadRawEntry(archive, "001.webp")
        );
        Assert.Equal(
            StructuralImageFixtures.WithPayload(".webp", new byte[] { 6, 5, 4 }),
            ReadRawEntry(archive, "002.webp")
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenRenameAdoptsDifferingTargetAndUpscalerWritesOutput_PreservesBothAndDoesNotMarkUpscaled()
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
        int libraryId;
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
            libraryId = library.Id;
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

                // The upscaler still writes its (differing) result to the run's staging path.
                Assert.Equal(upscaledRoot, Path.GetDirectoryName(outputPath));
                Assert.StartsWith(".miwu-upscale-", Path.GetFileName(outputPath));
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

        // Assert: differing-byte archives are never overwritten or deleted. The existing target
        // survives byte-for-byte, the new output is preserved at a durable staged sibling, the row
        // is not falsely marked upscaled, and integrity recovery is queued.
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter verifiedChapter = await verify
            .Chapters.Include(c => c.Manga)
            .FirstAsync(c => c.Id == chapterId, ct);
        Assert.Equal("New Title", verifiedChapter.Manga.PrimaryTitle);
        Assert.Equal(newRelativePath, verifiedChapter.RelativePath);
        Assert.False(verifiedChapter.IsUpscaled);

        Assert.True(File.Exists(newSourcePath));
        Assert.False(File.Exists(oldSourcePath));
        Assert.True(File.Exists(newUpscaledPath));
        Assert.False(File.Exists(oldUpscaledPath));

        string stagedPath = Assert.Single(
            Directory.GetFiles(Path.GetDirectoryName(newUpscaledPath)!, ".miwu-staged-*")
        );
        Assert.Empty(
            Directory.GetFiles(Path.GetDirectoryName(newUpscaledPath)!, ".miwu-upscale-*")
        );
        // The run's private root-level source snapshot and staging path are cleaned up too.
        Assert.Empty(Directory.GetFiles(upscaledRoot, ".miwu-upscale-*"));

        using (ZipArchive archive = ZipFile.OpenRead(newUpscaledPath))
        {
            Assert.Equal(adoptedPage1, ReadFixturePayload(archive, "001.webp"));
            Assert.Equal(adoptedPage2, ReadFixturePayload(archive, "002.webp"));
        }

        using (ZipArchive archive = ZipFile.OpenRead(stagedPath))
        {
            Assert.Equal(
                StructuralImageFixtures.WithPayload(".webp", new byte[] { 1, 1, 1 }),
                ReadRawEntry(archive, "001.webp")
            );
            Assert.Equal(
                StructuralImageFixtures.WithPayload(".webp", new byte[] { 2, 2, 2 }),
                ReadRawEntry(archive, "002.webp")
            );
        }

        // The conflicted canonical target is left untouched (stale series, not rewritten).
        ExtractedMetadata targetMetadata =
            await _metadataHandling.GetSeriesAndTitleFromComicInfoAsync(newUpscaledPath);
        Assert.Equal("Old Title", targetMetadata.Series);

        List<PersistedTask> checks = (await verify.PersistedTasks.AsNoTracking().ToListAsync(ct))
            .Where(t => t.Data is LibraryIntegrityCheckTask check && check.LibraryId == libraryId)
            .ToList();
        Assert.Single(checks);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenRecoveryCheckAlreadyPending_DoesNotEnqueueDuplicateIntegrityCheck()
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
        int libraryId;
        int existingCheckId;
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
            libraryId = library.Id;

            var existingCheck = new PersistedTask
            {
                Data = new LibraryIntegrityCheckTask(library),
                Status = PersistedTaskStatus.Pending,
                Order = 1,
                DedupKey = $"integrity:lib:{library.Id}",
            };
            seed.PersistedTasks.Add(existingCheck);
            await seed.SaveChangesAsync(ct);
            existingCheckId = existingCheck.Id;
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

                await RenameMangaAsync(mangaId, ct);
                CreateCbz(
                    newUpscaledPath,
                    ("001.webp", new byte[] { 9, 9, 9 }),
                    ("002.webp", new byte[] { 8, 8, 8 }),
                    ("ComicInfo.xml", ComicInfo("Old Title"))
                );
                Assert.Equal(upscaledRoot, Path.GetDirectoryName(outputPath));
                Assert.StartsWith(".miwu-upscale-", Path.GetFileName(outputPath));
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

        // Assert: the conflict still leaves the existing target untouched, preserves the new output
        // at a durable staged sibling, and leaves the row not upscaled; the already-pending integrity
        // check suppresses the duplicate enqueue.
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter verifiedChapter = await verify
            .Chapters.Include(c => c.Manga)
            .FirstAsync(c => c.Id == chapterId, ct);
        Assert.Equal(newRelativePath, verifiedChapter.RelativePath);
        Assert.False(verifiedChapter.IsUpscaled);
        Assert.True(File.Exists(newUpscaledPath));
        Assert.False(File.Exists(oldUpscaledPath));
        Assert.Single(
            Directory.GetFiles(Path.GetDirectoryName(newUpscaledPath)!, ".miwu-staged-*")
        );
        await _taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<LibraryIntegrityCheckTask>());

        List<PersistedTask> checks = (await verify.PersistedTasks.AsNoTracking().ToListAsync(ct))
            .Where(t => t.Data is LibraryIntegrityCheckTask check && check.LibraryId == libraryId)
            .ToList();
        PersistedTask existing = Assert.Single(checks);
        Assert.Equal(existingCheckId, existing.Id);
        Assert.Equal(PersistedTaskStatus.Pending, existing.Status);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenRenameCommitsAfterPostUpscaleReload_MovesOutputToNewTitleAndUpdatesMetadata()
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

        _upscaler
            .Upscale(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<UpscalerProfile>(),
                Arg.Any<IProgress<UpscaleProgress>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(callInfo =>
            {
                string outputPath = callInfo.ArgAt<string>(1);
                Assert.Equal(upscaledRoot, Path.GetDirectoryName(outputPath));
                Assert.StartsWith(".miwu-upscale-", Path.GetFileName(outputPath));
                CreateCbz(
                    outputPath,
                    ("001.webp", new byte[] { 3, 2, 1 }),
                    ("002.webp", new byte[] { 6, 5, 4 }),
                    ("ComicInfo.xml", ComicInfo("Old Title"))
                );
                return Task.CompletedTask;
            });

        // Trigger the rename only on the first metadata read after the upscale/reload: the
        // reconciliation's first iteration has already reloaded the old title and now writes the
        // metadata; the rename commits while that is in flight, leaving the output at the old path.
        _metadataHookPath = oldUpscaledPath;
        _metadataReadHook = () => SimulateRenameDbAndOriginalAsync(mangaId, "New Title", ct);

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

        ExtractedMetadata metadata = await _metadataHandling.GetSeriesAndTitleFromComicInfoAsync(
            newUpscaledPath
        );
        Assert.Equal("New Title", metadata.Series);
        Assert.Equal("Chapter 1", metadata.ChapterTitle);

        using ZipArchive archive = ZipFile.OpenRead(newUpscaledPath);
        Assert.Equal(
            StructuralImageFixtures.WithPayload(".webp", new byte[] { 3, 2, 1 }),
            ReadRawEntry(archive, "001.webp")
        );
        Assert.Equal(
            StructuralImageFixtures.WithPayload(".webp", new byte[] { 6, 5, 4 }),
            ReadRawEntry(archive, "002.webp")
        );

        await _taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<LibraryIntegrityCheckTask>());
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

                Assert.Equal(upscaledRoot, Path.GetDirectoryName(outputPath));
                Assert.StartsWith(".miwu-upscale-", Path.GetFileName(outputPath));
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
        Assert.Equal(
            StructuralImageFixtures.WithPayload(".webp", new byte[] { 3, 2, 1 }),
            ReadRawEntry(archive, "001.webp")
        );
        Assert.Equal(
            StructuralImageFixtures.WithPayload(".webp", new byte[] { 6, 5, 4 }),
            ReadRawEntry(archive, "002.webp")
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenUpscaledRootEqualsNotUpscaledRoot_RefusesToUpscaleAndPreservesOriginal()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string sharedRoot = Path.Combine(_root, "shared-root");
        Directory.CreateDirectory(sharedRoot);
        string relativePath = Path.Combine("Series", "Chapter 1.cbz");
        string sourcePath = Path.Combine(sharedRoot, relativePath);
        CreateCbz(
            sourcePath,
            ("001.jpg", new byte[] { 1, 2, 3 }),
            ("002.jpg", new byte[] { 4, 5, 6 }),
            ("ComicInfo.xml", ComicInfo("Series"))
        );

        (int chapterId, int profileId) = await SeedUpscaleGuardChapterAsync(
            sharedRoot,
            sharedRoot,
            relativePath,
            ct
        );

        var task = new UpscaleTask { ChapterId = chapterId, UpscalerProfileId = profileId };

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () =>
                task.ProcessAsync(_provider, ct)
        );

        Assert.Contains("resolve to the same physical file", exception.Message);
        Assert.True(File.Exists(sourcePath));
        using (ZipArchive archive = ZipFile.OpenRead(sourcePath))
        {
            Assert.Equal(
                new[] { "001.jpg", "002.jpg", "ComicInfo.xml" },
                archive.Entries.Select(e => e.FullName).ToArray()
            );
            Assert.Equal(new byte[] { 1, 2, 3 }, ReadFixturePayload(archive, "001.jpg"));
            Assert.Equal(new byte[] { 4, 5, 6 }, ReadFixturePayload(archive, "002.jpg"));
        }

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter verified = await verify
            .Chapters.Include(c => c.Manga)
            .FirstAsync(c => c.Id == chapterId, ct);
        Assert.False(verified.IsUpscaled);
        await _upscaler
            .DidNotReceive()
            .Upscale(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<UpscalerProfile>(),
                Arg.Any<IProgress<UpscaleProgress>>(),
                Arg.Any<CancellationToken>()
            );
        await _taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<LibraryIntegrityCheckTask>());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenUpscaledRootIsSymlinkToNotUpscaledRoot_RefusesToUpscaleAndPreservesOriginal()
    {
        Assert.SkipWhen(
            OperatingSystem.IsWindows(),
            "Symbolic links require elevated privileges on Windows."
        );

        CancellationToken ct = TestContext.Current.CancellationToken;
        string realRoot = Path.Combine(_root, "real-root");
        string linkedRoot = Path.Combine(_root, "linked-root");
        Directory.CreateDirectory(realRoot);
        string relativePath = Path.Combine("Series", "Chapter 1.cbz");
        string sourcePath = Path.Combine(realRoot, relativePath);
        CreateCbz(
            sourcePath,
            ("001.jpg", new byte[] { 1, 2, 3 }),
            ("002.jpg", new byte[] { 4, 5, 6 }),
            ("ComicInfo.xml", ComicInfo("Series"))
        );

        bool linked = true;
        try
        {
            Directory.CreateSymbolicLink(linkedRoot, realRoot);
        }
        catch (Exception ex)
            when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            linked = false;
        }

        Assert.SkipWhen(!linked, "Symbolic links are not supported in this environment.");

        (int chapterId, int profileId) = await SeedUpscaleGuardChapterAsync(
            realRoot,
            linkedRoot,
            relativePath,
            ct
        );

        var task = new UpscaleTask { ChapterId = chapterId, UpscalerProfileId = profileId };

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () =>
                task.ProcessAsync(_provider, ct)
        );

        Assert.Contains("resolve to the same physical file", exception.Message);
        Assert.True(File.Exists(sourcePath));
        Assert.True(File.Exists(Path.Combine(linkedRoot, relativePath)));
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter verified = await verify
            .Chapters.Include(c => c.Manga)
            .FirstAsync(c => c.Id == chapterId, ct);
        Assert.False(verified.IsUpscaled);
        await _upscaler
            .DidNotReceive()
            .Upscale(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<UpscalerProfile>(),
                Arg.Any<IProgress<UpscaleProgress>>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task ProcessAsync_WhenUpscaledLibraryPathIsNullOrEmpty_ThrowsBeforeUpscaling(
        string? upscaledLibraryPath
    )
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string notUpscaledRoot = Path.Combine(_root, "not-upscaled-null-check");
        Directory.CreateDirectory(notUpscaledRoot);
        string relativePath = Path.Combine("Series", "Chapter 1.cbz");
        CreateCbz(
            Path.Combine(notUpscaledRoot, relativePath),
            ("001.jpg", new byte[] { 1, 2, 3 }),
            ("ComicInfo.xml", ComicInfo("Series"))
        );

        (int chapterId, int profileId) = await SeedUpscaleGuardChapterAsync(
            notUpscaledRoot,
            upscaledLibraryPath,
            relativePath,
            ct
        );

        var task = new UpscaleTask { ChapterId = chapterId, UpscalerProfileId = profileId };

        await Assert.ThrowsAsync<InvalidOperationException>(() => task.ProcessAsync(_provider, ct));
        await _upscaler
            .DidNotReceive()
            .Upscale(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<UpscalerProfile>(),
                Arg.Any<IProgress<UpscaleProgress>>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenUpscalerThrows_PreservesPreExistingUpscaledArchive()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string notUpscaledRoot = Path.Combine(_root, "not-upscaled-throw");
        string upscaledRoot = Path.Combine(_root, "upscaled-throw");
        Directory.CreateDirectory(notUpscaledRoot);
        Directory.CreateDirectory(upscaledRoot);
        string relativePath = Path.Combine("Series", "Chapter 1.cbz");
        string sourcePath = Path.Combine(notUpscaledRoot, relativePath);
        string targetPath = Path.Combine(upscaledRoot, relativePath);
        CreateCbz(
            sourcePath,
            ("001.jpg", new byte[] { 1, 2, 3 }),
            ("002.jpg", new byte[] { 4, 5, 6 }),
            ("ComicInfo.xml", ComicInfo("Series"))
        );
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        byte[] existingBytes = "pre-existing valid upscaled archive"u8.ToArray();
        await File.WriteAllBytesAsync(targetPath, existingBytes, ct);

        (int chapterId, int profileId) = await SeedUpscaleGuardChapterAsync(
            notUpscaledRoot,
            upscaledRoot,
            relativePath,
            ct
        );
        _upscaler
            .Upscale(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<UpscalerProfile>(),
                Arg.Any<IProgress<UpscaleProgress>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromException(new IOException("upscaler failed")));

        var task = new UpscaleTask { ChapterId = chapterId, UpscalerProfileId = profileId };

        await Assert.ThrowsAsync<IOException>(() => task.ProcessAsync(_provider, ct));

        Assert.True(File.Exists(targetPath));
        Assert.Equal(existingBytes, await File.ReadAllBytesAsync(targetPath, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenCancelledDuringUpscale_PreservesPreExistingUpscaledArchiveAndPropagatesCancellation()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string notUpscaledRoot = Path.Combine(_root, "not-upscaled-cancel");
        string upscaledRoot = Path.Combine(_root, "upscaled-cancel");
        Directory.CreateDirectory(notUpscaledRoot);
        Directory.CreateDirectory(upscaledRoot);
        string relativePath = Path.Combine("Series", "Chapter 1.cbz");
        string sourcePath = Path.Combine(notUpscaledRoot, relativePath);
        string targetPath = Path.Combine(upscaledRoot, relativePath);
        CreateCbz(
            sourcePath,
            ("001.jpg", new byte[] { 1, 2, 3 }),
            ("002.jpg", new byte[] { 4, 5, 6 }),
            ("ComicInfo.xml", ComicInfo("Series"))
        );
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        byte[] existingBytes = "pre-existing valid upscaled archive"u8.ToArray();
        await File.WriteAllBytesAsync(targetPath, existingBytes, ct);

        (int chapterId, int profileId) = await SeedUpscaleGuardChapterAsync(
            notUpscaledRoot,
            upscaledRoot,
            relativePath,
            ct
        );
        _upscaler
            .Upscale(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<UpscalerProfile>(),
                Arg.Any<IProgress<UpscaleProgress>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromException(new OperationCanceledException()));

        var task = new UpscaleTask { ChapterId = chapterId, UpscalerProfileId = profileId };

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            task.ProcessAsync(_provider, ct)
        );

        Assert.True(File.Exists(targetPath));
        Assert.Equal(existingBytes, await File.ReadAllBytesAsync(targetPath, ct));
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter verified = await verify
            .Chapters.Include(c => c.Manga)
            .FirstAsync(c => c.Id == chapterId, ct);
        Assert.False(verified.IsUpscaled);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenUpscalerCreatesTargetThenThrows_CleansUpCreatedArtifact()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string notUpscaledRoot = Path.Combine(_root, "not-upscaled-created");
        string upscaledRoot = Path.Combine(_root, "upscaled-created");
        Directory.CreateDirectory(notUpscaledRoot);
        Directory.CreateDirectory(upscaledRoot);
        string relativePath = Path.Combine("Series", "Chapter 1.cbz");
        string sourcePath = Path.Combine(notUpscaledRoot, relativePath);
        string targetPath = Path.Combine(upscaledRoot, relativePath);
        CreateCbz(
            sourcePath,
            ("001.jpg", new byte[] { 1, 2, 3 }),
            ("002.jpg", new byte[] { 4, 5, 6 }),
            ("ComicInfo.xml", ComicInfo("Series"))
        );
        byte[] originalBytes = await File.ReadAllBytesAsync(sourcePath, ct);

        (int chapterId, int profileId) = await SeedUpscaleGuardChapterAsync(
            notUpscaledRoot,
            upscaledRoot,
            relativePath,
            ct
        );
        _upscaler
            .Upscale(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<UpscalerProfile>(),
                Arg.Any<IProgress<UpscaleProgress>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(callInfo =>
            {
                string outputPath = callInfo.ArgAt<string>(1);
                Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
                File.WriteAllBytes(outputPath, new byte[] { 7, 7, 7 });
                return Task.FromException(new IOException("upscaler failed after writing"));
            });

        var task = new UpscaleTask { ChapterId = chapterId, UpscalerProfileId = profileId };

        await Assert.ThrowsAsync<IOException>(() => task.ProcessAsync(_provider, ct));

        Assert.False(File.Exists(targetPath));
        Assert.Equal(originalBytes, await File.ReadAllBytesAsync(sourcePath, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenUpscaledRootIsUnavailable_RefusesBeforeUpscalingAndPreservesOriginal()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string notUpscaledRoot = Path.Combine(_root, "not-upscaled-unavailable");
        string missingUpscaledRoot = Path.Combine(_root, "missing-upscaled-root");
        Directory.CreateDirectory(notUpscaledRoot);
        string relativePath = Path.Combine("Series", "Chapter 1.cbz");
        string sourcePath = Path.Combine(notUpscaledRoot, relativePath);
        CreateCbz(
            sourcePath,
            ("001.jpg", new byte[] { 1, 2, 3 }),
            ("002.jpg", new byte[] { 4, 5, 6 }),
            ("ComicInfo.xml", ComicInfo("Series"))
        );
        byte[] originalBytes = await File.ReadAllBytesAsync(sourcePath, ct);

        (int chapterId, int profileId) = await SeedUpscaleGuardChapterAsync(
            notUpscaledRoot,
            missingUpscaledRoot,
            relativePath,
            ct
        );

        var task = new UpscaleTask { ChapterId = chapterId, UpscalerProfileId = profileId };

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () =>
                task.ProcessAsync(_provider, ct)
        );
        Assert.Contains("unavailable", exception.Message);
        Assert.Equal(originalBytes, await File.ReadAllBytesAsync(sourcePath, ct));
        await _upscaler
            .DidNotReceive()
            .Upscale(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<UpscalerProfile>(),
                Arg.Any<IProgress<UpscaleProgress>>(),
                Arg.Any<CancellationToken>()
            );
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter verified = await verify
            .Chapters.Include(c => c.Manga)
            .FirstAsync(c => c.Id == chapterId, ct);
        Assert.False(verified.IsUpscaled);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenTargetIsCrossChapterOriginalSymlink_RefusesAndPreservesOriginals()
    {
        Assert.SkipWhen(
            OperatingSystem.IsWindows(),
            "Symbolic links require elevated privileges on Windows."
        );
        CancellationToken ct = TestContext.Current.CancellationToken;
        string notUpscaledRoot = Path.Combine(_root, "not-upscaled-cross");
        string upscaledRoot = Path.Combine(_root, "upscaled-cross");
        Directory.CreateDirectory(notUpscaledRoot);
        Directory.CreateDirectory(upscaledRoot);
        string relativePath = Path.Combine("Series", "Chapter 1.cbz");
        string sourcePath = Path.Combine(notUpscaledRoot, relativePath);
        string otherRelative = Path.Combine("Series", "Other.cbz");
        string otherOriginal = Path.Combine(notUpscaledRoot, otherRelative);
        string targetPath = Path.Combine(upscaledRoot, relativePath);
        CreateCbz(
            sourcePath,
            ("001.jpg", new byte[] { 1, 2, 3 }),
            ("ComicInfo.xml", ComicInfo("Series"))
        );
        CreateCbz(
            otherOriginal,
            ("001.jpg", new byte[] { 9, 9, 9 }),
            ("ComicInfo.xml", ComicInfo("Series"))
        );
        byte[] otherBytes = await File.ReadAllBytesAsync(otherOriginal, ct);
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        try
        {
            File.CreateSymbolicLink(targetPath, otherOriginal);
        }
        catch (Exception ex)
            when (ex
                    is IOException
                        or UnauthorizedAccessException
                        or PlatformNotSupportedException
                        or System.Security.SecurityException
            )
        {
            Assert.Skip("Symbolic links are not supported in this environment.");
        }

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
                PrimaryTitle = "Series",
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
            var otherChapter = new Chapter
            {
                Manga = manga,
                FileName = "Other.cbz",
                RelativePath = otherRelative,
            };
            manga.Chapters.Add(chapter);
            manga.Chapters.Add(otherChapter);
            seed.AddRange(library, profile, manga, chapter, otherChapter);
            await seed.SaveChangesAsync(ct);
            chapterId = chapter.Id;
            profileId = profile.Id;
        }

        var task = new UpscaleTask { ChapterId = chapterId, UpscalerProfileId = profileId };

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () =>
                task.ProcessAsync(_provider, ct)
        );

        Assert.Contains("original archive protection", exception.Message);
        Assert.Equal(otherBytes, await File.ReadAllBytesAsync(otherOriginal, ct));
        Assert.NotNull(new FileInfo(targetPath).LinkTarget);
        await _upscaler
            .DidNotReceive()
            .Upscale(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<UpscalerProfile>(),
                Arg.Any<IProgress<UpscaleProgress>>(),
                Arg.Any<CancellationToken>()
            );
    }

    private const string ValidUpscalerJson =
        "{\"name\":\"test\",\"upscalerMethod\":0,\"scalingFactor\":2,\"compressionFormat\":1,\"quality\":80}";

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenConcurrentWriterCreatesDestinationThenUpscalerFails_PreservesDestinationAndRemovesStaging()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string notUpscaledRoot = Path.Combine(_root, "not-upscaled-concurrent");
        string upscaledRoot = Path.Combine(_root, "upscaled-concurrent");
        Directory.CreateDirectory(notUpscaledRoot);
        Directory.CreateDirectory(upscaledRoot);
        string relativePath = Path.Combine("Series", "Chapter 1.cbz");
        string sourcePath = Path.Combine(notUpscaledRoot, relativePath);
        string targetPath = Path.Combine(upscaledRoot, relativePath);
        CreateCbz(
            sourcePath,
            ("001.jpg", new byte[] { 1, 2, 3 }),
            ("002.jpg", new byte[] { 4, 5, 6 }),
            ("ComicInfo.xml", ComicInfo("Series"))
        );

        (int chapterId, int profileId) = await SeedUpscaleGuardChapterAsync(
            notUpscaledRoot,
            upscaledRoot,
            relativePath,
            ct
        );

        byte[] concurrentWriterBytes = "another writer's valid archive"u8.ToArray();
        _upscaler
            .Upscale(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<UpscalerProfile>(),
                Arg.Any<IProgress<UpscaleProgress>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(callInfo =>
            {
                string outputPath = callInfo.ArgAt<string>(1);
                Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
                Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
                File.WriteAllBytes(targetPath, concurrentWriterBytes);
                File.WriteAllBytes(outputPath, new byte[] { 7, 7, 7 });
                return Task.FromException(new IOException("upscaler failed"));
            });

        var task = new UpscaleTask { ChapterId = chapterId, UpscalerProfileId = profileId };

        await Assert.ThrowsAsync<IOException>(() => task.ProcessAsync(_provider, ct));

        // The concurrent writer's destination is preserved byte-for-byte; only the run's own
        // staging artifact is removed.
        Assert.True(File.Exists(targetPath));
        Assert.Equal(concurrentWriterBytes, await File.ReadAllBytesAsync(targetPath, ct));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(targetPath)!, ".miwu-upscale-*"));

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter verified = await verify
            .Chapters.Include(c => c.Manga)
            .FirstAsync(c => c.Id == chapterId, ct);
        Assert.False(verified.IsUpscaled);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenExistingUnverifiedDestination_DifferentOutputIsStagedDurablyAndNotOverwritten()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string notUpscaledRoot = Path.Combine(_root, "not-upscaled-unverified");
        string upscaledRoot = Path.Combine(_root, "upscaled-unverified");
        Directory.CreateDirectory(notUpscaledRoot);
        Directory.CreateDirectory(upscaledRoot);
        string relativePath = Path.Combine("Series", "Chapter 1.cbz");
        string sourcePath = Path.Combine(notUpscaledRoot, relativePath);
        string targetPath = Path.Combine(upscaledRoot, relativePath);
        CreateCbz(
            sourcePath,
            ("001.jpg", new byte[] { 1, 2, 3 }),
            ("002.jpg", new byte[] { 4, 5, 6 }),
            ("ComicInfo.xml", ComicInfo("Series"))
        );
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        byte[] existingBytes = "existing unverified destination"u8.ToArray();
        await File.WriteAllBytesAsync(targetPath, existingBytes, ct);

        (int chapterId, int profileId) = await SeedUpscaleGuardChapterAsync(
            notUpscaledRoot,
            upscaledRoot,
            relativePath,
            ct
        );
        _upscaler
            .Upscale(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<UpscalerProfile>(),
                Arg.Any<IProgress<UpscaleProgress>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(callInfo =>
            {
                string outputPath = callInfo.ArgAt<string>(1);
                CreateCbz(
                    outputPath,
                    ("001.webp", new byte[] { 3, 2, 1 }),
                    ("002.webp", new byte[] { 6, 5, 4 }),
                    ("ComicInfo.xml", ComicInfo("Series"))
                );
                return Task.CompletedTask;
            });

        var task = new UpscaleTask { ChapterId = chapterId, UpscalerProfileId = profileId };

        await task.ProcessAsync(_provider, ct);

        Assert.True(File.Exists(targetPath));
        Assert.Equal(existingBytes, await File.ReadAllBytesAsync(targetPath, ct));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(targetPath)!, ".miwu-upscale-*"));
        string stagedPath = Assert.Single(
            Directory.GetFiles(Path.GetDirectoryName(targetPath)!, ".miwu-staged-*")
        );
        using (ZipArchive staged = ZipFile.OpenRead(stagedPath))
        {
            Assert.Equal(
                StructuralImageFixtures.WithPayload(".webp", new byte[] { 3, 2, 1 }),
                ReadRawEntry(staged, "001.webp")
            );
            Assert.Equal(
                StructuralImageFixtures.WithPayload(".webp", new byte[] { 6, 5, 4 }),
                ReadRawEntry(staged, "002.webp")
            );
        }

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter verified = await verify
            .Chapters.Include(c => c.Manga)
            .FirstAsync(c => c.Id == chapterId, ct);
        Assert.False(verified.IsUpscaled);
        List<PersistedTask> checks = (await verify.PersistedTasks.AsNoTracking().ToListAsync(ct))
            .Where(t =>
                t.Data is LibraryIntegrityCheckTask check
                && check.LibraryId == verified.Manga.LibraryId
            )
            .ToList();
        Assert.Single(checks);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenUpdateIfProfileNewAndExistingTargetVerified_BacksUpPreviousAndPublishesNew()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string notUpscaledRoot = Path.Combine(_root, "not-upscaled-reupscale");
        string upscaledRoot = Path.Combine(_root, "upscaled-reupscale");
        Directory.CreateDirectory(notUpscaledRoot);
        Directory.CreateDirectory(upscaledRoot);
        string relativePath = Path.Combine("Series", "Chapter 1.cbz");
        string sourcePath = Path.Combine(notUpscaledRoot, relativePath);
        string targetPath = Path.Combine(upscaledRoot, relativePath);
        CreateCbz(
            sourcePath,
            ("001.jpg", new byte[] { 1, 2, 3 }),
            ("002.jpg", new byte[] { 4, 5, 6 }),
            ("ComicInfo.xml", ComicInfo("Series"))
        );
        CreateCbz(
            targetPath,
            ("001.webp", new byte[] { 9, 9, 9 }),
            ("002.webp", new byte[] { 8, 8, 8 }),
            ("ComicInfo.xml", ComicInfo("Series")),
            ("upscaler.json", Encoding.UTF8.GetBytes(ValidUpscalerJson))
        );
        byte[] previousBytes = await File.ReadAllBytesAsync(targetPath, ct);

        (int chapterId, int oldProfileId) = await SeedUpscaleGuardChapterAsync(
            notUpscaledRoot,
            upscaledRoot,
            relativePath,
            ct
        );
        int newProfileId;
        await using (ApplicationDbContext seed = await _database.CreateContextAsync(ct))
        {
            var newProfile = new UpscalerProfile
            {
                Name = "New Profile",
                ScalingFactor = ScaleFactor.TwoX,
                CompressionFormat = CompressionFormat.Webp,
                Quality = 70,
            };
            seed.UpscalerProfiles.Add(newProfile);
            Chapter chapter = await seed.Chapters.FirstAsync(c => c.Id == chapterId, ct);
            chapter.IsUpscaled = true;
            chapter.UpscalerProfileId = oldProfileId;
            await seed.SaveChangesAsync(ct);
            newProfileId = newProfile.Id;
        }

        _upscaler
            .Upscale(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<UpscalerProfile>(),
                Arg.Any<IProgress<UpscaleProgress>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(callInfo =>
            {
                string outputPath = callInfo.ArgAt<string>(1);
                CreateCbz(
                    outputPath,
                    ("001.webp", new byte[] { 3, 2, 1 }),
                    ("002.webp", new byte[] { 6, 5, 4 }),
                    ("ComicInfo.xml", ComicInfo("Series"))
                );
                return Task.CompletedTask;
            });

        var task = new UpscaleTask
        {
            ChapterId = chapterId,
            UpscalerProfileId = newProfileId,
            UpdateIfProfileNew = true,
        };

        await task.ProcessAsync(_provider, ct);

        using (ZipArchive current = ZipFile.OpenRead(targetPath))
        {
            Assert.Equal(
                StructuralImageFixtures.WithPayload(".webp", new byte[] { 3, 2, 1 }),
                ReadRawEntry(current, "001.webp")
            );
            Assert.Equal(
                StructuralImageFixtures.WithPayload(".webp", new byte[] { 6, 5, 4 }),
                ReadRawEntry(current, "002.webp")
            );
        }

        string backupPath = Assert.Single(
            Directory.GetFiles(Path.GetDirectoryName(targetPath)!, ".miwu-backup-*")
        );
        Assert.Equal(previousBytes, await File.ReadAllBytesAsync(backupPath, ct));

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter verified = await verify
            .Chapters.Include(c => c.Manga)
            .FirstAsync(c => c.Id == chapterId, ct);
        Assert.True(verified.IsUpscaled);
        Assert.Equal(newProfileId, verified.UpscalerProfileId);
    }

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProcessAsync_WhenLibraryUpscaledRootChangesDuringInference_RelocatesStagingAndPublishesToNewRoot(
        bool preexistingDifferingDestination
    )
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string name = preexistingDifferingDestination
            ? "root-change-preserve"
            : "root-change-publish";
        string notUpscaledRoot = Path.Combine(_root, name, "not_upscaled");
        string oldUpscaledRoot = Path.Combine(_root, name, "upscaled_old");
        string newUpscaledRoot = Path.Combine(_root, name, "upscaled_new");
        Directory.CreateDirectory(notUpscaledRoot);
        Directory.CreateDirectory(oldUpscaledRoot);
        Directory.CreateDirectory(newUpscaledRoot);
        const string relativePath = "Series/Volume/Chapter 1.cbz";
        string sourcePath = Path.Combine(notUpscaledRoot, relativePath);
        string oldTargetPath = Path.Combine(oldUpscaledRoot, relativePath);
        string newTargetPath = Path.Combine(newUpscaledRoot, relativePath);
        CreateCbz(
            sourcePath,
            ("001.jpg", new byte[] { 1, 2, 3 }),
            ("ComicInfo.xml", ComicInfo("Series"))
        );
        // Empty nested directories under the old root: after the library root moves during
        // inference they lie outside every root the held batch covers and must not be deleted.
        Directory.CreateDirectory(Path.Combine(oldUpscaledRoot, "Series", "Volume"));
        byte[] existingDifferentBytes = "pre-existing differing destination"u8.ToArray();
        if (preexistingDifferingDestination)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(newTargetPath)!);
            await File.WriteAllBytesAsync(newTargetPath, existingDifferentBytes, ct);
        }

        (int chapterId, int profileId) = await SeedUpscaleGuardChapterAsync(
            notUpscaledRoot,
            oldUpscaledRoot,
            relativePath,
            ct
        );
        int libraryId;
        await using (ApplicationDbContext lookup = await _database.CreateContextAsync(ct))
        {
            libraryId = (
                await lookup.Libraries.FirstAsync(l => l.UpscaledLibraryPath == oldUpscaledRoot, ct)
            ).Id;
        }

        var inferenceEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var releaseInference = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        string observedOutput = string.Empty;
        _upscaler
            .Upscale(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<UpscalerProfile>(),
                Arg.Any<IProgress<UpscaleProgress>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(async callInfo =>
            {
                observedOutput = callInfo.ArgAt<string>(1);
                inferenceEntered.TrySetResult();
                await releaseInference.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
                CreateCbz(
                    observedOutput,
                    ("001.webp", new byte[] { 3, 2, 1 }),
                    ("ComicInfo.xml", ComicInfo("Series"))
                );
            });

        var task = new UpscaleTask { ChapterId = chapterId, UpscalerProfileId = profileId };
        Task processTask = task.ProcessAsync(_provider, ct);
        await inferenceEntered.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);

        // Simulate a library configuration/relocation change of the upscaled root while inference
        // runs: the staging artifact was written under the old upscaled root.
        await using (ApplicationDbContext changeDb = await _database.CreateContextAsync(ct))
        {
            Library library = await changeDb.Libraries.FirstAsync(l => l.Id == libraryId, ct);
            library.UpscaledLibraryPath = newUpscaledRoot;
            await changeDb.SaveChangesAsync(ct);
        }

        Assert.Equal(oldUpscaledRoot, Path.GetDirectoryName(observedOutput));
        Assert.StartsWith(".miwu-upscale-", Path.GetFileName(observedOutput));
        Assert.False(processTask.IsCompleted);

        releaseInference.TrySetResult();
        await processTask.WaitAsync(TimeSpan.FromSeconds(15), ct);

        // The run staging artifact was relocated into the new root and published/cleaned there; no
        // run-owned private artifact remains in either root.
        Assert.Empty(Directory.GetFiles(oldUpscaledRoot, ".miwu-upscale-*"));
        Assert.Empty(Directory.GetFiles(newUpscaledRoot, ".miwu-upscale-*"));
        Assert.False(File.Exists(oldTargetPath));

        // The library root moved during inference: the old root's empty nested directories lie
        // outside every root the held batch covers, so the run must leave them (and the stale old
        // root itself) untouched instead of performing an untracked mutation.
        Assert.True(Directory.Exists(Path.Combine(oldUpscaledRoot, "Series", "Volume")));
        Assert.True(Directory.Exists(Path.Combine(oldUpscaledRoot, "Series")));
        Assert.True(Directory.Exists(oldUpscaledRoot));

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter verifiedChapter = await verify
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .FirstAsync(c => c.Id == chapterId, ct);
        Assert.Equal(newUpscaledRoot, verifiedChapter.Manga.Library.UpscaledLibraryPath);
        Assert.Equal(newTargetPath, verifiedChapter.UpscaledFullPath);

        if (!preexistingDifferingDestination)
        {
            Assert.True(verifiedChapter.IsUpscaled);
            Assert.True(File.Exists(newTargetPath));
            using (ZipArchive archive = ZipFile.OpenRead(newTargetPath))
            {
                Assert.Equal(
                    StructuralImageFixtures.WithPayload(".webp", new byte[] { 3, 2, 1 }),
                    ReadRawEntry(archive, "001.webp")
                );
            }

            ExtractedMetadata metadata =
                await _metadataHandling.GetSeriesAndTitleFromComicInfoAsync(newTargetPath);
            Assert.Equal("Series", metadata.Series);
            await _taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<LibraryIntegrityCheckTask>());
        }
        else
        {
            // A pre-existing differing destination at the new root is preserved byte-for-byte; the
            // relocated output is staged durably for recovery and the chapter is not marked upscaled.
            Assert.False(verifiedChapter.IsUpscaled);
            Assert.True(File.Exists(newTargetPath));
            Assert.Equal(existingDifferentBytes, await File.ReadAllBytesAsync(newTargetPath, ct));
            string stagedPath = Assert.Single(
                Directory.GetFiles(
                    Path.GetDirectoryName(newTargetPath)!,
                    TempSiblingPath.StagedSafetyPrefix + "*"
                )
            );
            using (ZipArchive staged = ZipFile.OpenRead(stagedPath))
            {
                Assert.Equal(
                    StructuralImageFixtures.WithPayload(".webp", new byte[] { 3, 2, 1 }),
                    ReadRawEntry(staged, "001.webp")
                );
            }

            await using ApplicationDbContext verifyCheck = await _database.CreateContextAsync(ct);
            List<PersistedTask> checks = (
                await verifyCheck.PersistedTasks.AsNoTracking().ToListAsync(ct)
            )
                .Where(t =>
                    t.Data is LibraryIntegrityCheckTask check && check.LibraryId == libraryId
                )
                .ToList();
            Assert.Single(checks);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_DoesNotHoldLibraryGateDuringInferenceAndWaitsForActiveBatchAtPublish()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string notUpscaledRoot = Path.Combine(_root, "not-upscaled-serialize");
        string upscaledRoot = Path.Combine(_root, "upscaled-serialize");
        Directory.CreateDirectory(notUpscaledRoot);
        Directory.CreateDirectory(upscaledRoot);
        const string relativePath = "Series/Chapter 1.cbz";
        string sourcePath = Path.Combine(notUpscaledRoot, relativePath);
        string targetPath = Path.Combine(upscaledRoot, relativePath);
        CreateCbz(
            sourcePath,
            ("001.jpg", new byte[] { 1, 2, 3 }),
            ("ComicInfo.xml", ComicInfo("Series"))
        );
        (int chapterId, int profileId) = await SeedUpscaleGuardChapterAsync(
            notUpscaledRoot,
            upscaledRoot,
            relativePath,
            ct
        );

        var inferenceEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var releaseInference = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        bool upscalerCalled = false;
        _upscaler
            .Upscale(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<UpscalerProfile>(),
                Arg.Any<IProgress<UpscaleProgress>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(async callInfo =>
            {
                upscalerCalled = true;
                string outputPath = callInfo.ArgAt<string>(1);
                inferenceEntered.TrySetResult();
                await releaseInference.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
                CreateCbz(
                    outputPath,
                    ("001.webp", new byte[] { 3, 2, 1 }),
                    ("ComicInfo.xml", ComicInfo("Series"))
                );
            });

        long versionBefore = MutationGateTestSupport.Version([notUpscaledRoot, upscaledRoot]);
        var task = new UpscaleTask { ChapterId = chapterId, UpscalerProfileId = profileId };
        Task processTask = task.ProcessAsync(_provider, ct);

        await inferenceEntered.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
        Assert.True(upscalerCalled);

        // While the (slow) inference runs, no library mutation gate is held: another mutation
        // session acquires it immediately and keeps it across the end of inference.
        await using ApplicationDbContext gateDb = await _database.CreateContextAsync(ct);
        Library gateLibrary = await gateDb.Libraries.FirstAsync(
            l => l.UpscaledLibraryPath == upscaledRoot,
            ct
        );
        LibraryMutationSession? concurrentSession = await LibraryMutationSession.TryAcquireAsync(
            [notUpscaledRoot, upscaledRoot],
            snapshot: null,
            freshOriginalsLoader: token =>
                OriginalArchiveIndex.LoadForLibraryAsync(gateDb, gateLibrary, token),
            cancellationToken: ct
        );
        Assert.NotNull(concurrentSession);
        try
        {
            releaseInference.TrySetResult();

            // The post-compute publish/reconcile must wait for the active library mutation batch
            // (gate keys are acquired in sorted order, so the waiter queues on the first key).
            await LibraryArchiveMutationGate.WaitForReferencesAtLeastAsync(
                notUpscaledRoot,
                expected: 2,
                ct
            );
            Assert.False(processTask.IsCompleted);
        }
        finally
        {
            await concurrentSession!.DisposeAsync();
        }

        await processTask.WaitAsync(TimeSpan.FromSeconds(15), ct);
        Assert.True(File.Exists(targetPath));
        Assert.True(
            MutationGateTestSupport.Version([notUpscaledRoot, upscaledRoot]) > versionBefore
        );
        Assert.Empty(Directory.GetFiles(upscaledRoot, ".miwu-upscale-*"));
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter verified = await verify
            .Chapters.Include(c => c.Manga)
            .FirstAsync(c => c.Id == chapterId, ct);
        Assert.True(verified.IsUpscaled);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_DuringSlowInference_HoldsNoLibraryMutationGate()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string notUpscaledRoot = Path.Combine(_root, "not-upscaled-snapshot");
        string upscaledRoot = Path.Combine(_root, "upscaled-snapshot");
        Directory.CreateDirectory(notUpscaledRoot);
        Directory.CreateDirectory(upscaledRoot);
        const string relativePath = "Series/Chapter 1.cbz";
        string sourcePath = Path.Combine(notUpscaledRoot, relativePath);
        string targetPath = Path.Combine(upscaledRoot, relativePath);
        CreateCbz(
            sourcePath,
            ("001.jpg", new byte[] { 1, 2, 3 }),
            ("ComicInfo.xml", ComicInfo("Series"))
        );
        (int chapterId, int profileId) = await SeedUpscaleGuardChapterAsync(
            notUpscaledRoot,
            upscaledRoot,
            relativePath,
            ct
        );

        var inferenceEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var releaseInference = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        string observedInput = string.Empty;
        string observedOutput = string.Empty;
        bool snapshotExistedDuringInference = false;
        _upscaler
            .Upscale(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<UpscalerProfile>(),
                Arg.Any<IProgress<UpscaleProgress>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(async callInfo =>
            {
                observedInput = callInfo.ArgAt<string>(0);
                observedOutput = callInfo.ArgAt<string>(1);
                snapshotExistedDuringInference = File.Exists(observedInput);
                inferenceEntered.TrySetResult();
                await releaseInference.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
                CreateCbz(
                    observedOutput,
                    ("001.webp", new byte[] { 3, 2, 1 }),
                    ("ComicInfo.xml", ComicInfo("Series"))
                );
            });

        var task = new UpscaleTask { ChapterId = chapterId, UpscalerProfileId = profileId };
        Task processTask = task.ProcessAsync(_provider, ct);
        await inferenceEntered.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);

        // No library-wide mutation gate is held while inference is blocked.
        LibraryMutationBatch? probe = LibraryArchiveMutationGate.TryAcquireBatch([
            notUpscaledRoot,
            upscaledRoot,
        ]);
        Assert.NotNull(probe);
        await probe!.DisposeAsync();

        // The upscaler reads a private run-owned snapshot under the upscaled root, not the live
        // original path, and writes its staging output at the root (not under a series directory).
        Assert.NotEqual(sourcePath, observedInput);
        Assert.Equal(upscaledRoot, Path.GetDirectoryName(observedInput));
        Assert.StartsWith(".miwu-upscale-", Path.GetFileName(observedInput));
        Assert.EndsWith(".source.cbz", observedInput, StringComparison.Ordinal);
        Assert.True(snapshotExistedDuringInference);
        Assert.True(File.Exists(observedInput));
        Assert.Equal(upscaledRoot, Path.GetDirectoryName(observedOutput));
        Assert.StartsWith(".miwu-upscale-", Path.GetFileName(observedOutput));
        Assert.False(processTask.IsCompleted);

        releaseInference.TrySetResult();
        await processTask.WaitAsync(TimeSpan.FromSeconds(15), ct);

        Assert.True(File.Exists(targetPath));
        Assert.Empty(Directory.GetFiles(upscaledRoot, ".miwu-upscale-*"));
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter verified = await verify
            .Chapters.Include(c => c.Manga)
            .FirstAsync(c => c.Id == chapterId, ct);
        Assert.True(verified.IsUpscaled);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenRealRenameCompletesDuringInference_PublishesToNewPathAndCurrentSeries()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string notUpscaledRoot = Path.Combine(_root, "not_upscaled_real_rename");
        string upscaledRoot = Path.Combine(_root, "upscaled_real_rename");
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

        var inferenceEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var releaseInference = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        string observedInput = string.Empty;
        string observedOutput = string.Empty;
        _upscaler
            .Upscale(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<UpscalerProfile>(),
                Arg.Any<IProgress<UpscaleProgress>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(async callInfo =>
            {
                observedInput = callInfo.ArgAt<string>(0);
                observedOutput = callInfo.ArgAt<string>(1);
                inferenceEntered.TrySetResult();
                await releaseInference.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
                CreateCbz(
                    observedOutput,
                    ("001.webp", new byte[] { 3, 2, 1 }),
                    ("002.webp", new byte[] { 6, 5, 4 }),
                    ("ComicInfo.xml", ComicInfo("Old Title"))
                );
            });

        var task = new UpscaleTask { ChapterId = chapterId, UpscalerProfileId = profileId };
        Task processTask = task.ProcessAsync(_provider, ct);
        await inferenceEntered.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
        Assert.False(processTask.IsCompleted);

        // A real rename runs in its own DI scope/context while the task is blocked inside
        // inference. It must acquire the library mutation gate itself and complete.
        await using ApplicationDbContext renameDb = await _database.CreateContextAsync(ct);
        Manga mangaToRename = await renameDb
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .FirstAsync(m => m.Id == mangaId, ct);
        var renameChanger = new MangaMetadataChanger(
            _metadataHandling,
            renameDb,
            Substitute.For<IDialogService>(),
            Substitute.For<ILogger<MangaMetadataChanger>>(),
            Substitute.For<ITaskQueue>(),
            new GenericFileSystem(),
            Substitute.For<IChapterChangedNotifier>(),
            Substitute.For<IStringLocalizer<MangaMetadataChanger>>(),
            TestSchedulerFactory.CreateSubstitute()
        );
        RenameResult renameResult = await renameChanger.ChangeMangaTitle(
            mangaToRename,
            "New Title",
            cancellationToken: ct
        );
        Assert.Equal(RenameResult.Ok, renameResult);
        Assert.False(processTask.IsCompleted);
        Assert.True(File.Exists(newSourcePath));
        Assert.False(File.Exists(oldSourcePath));
        Assert.False(File.Exists(oldUpscaledPath));
        Assert.False(File.Exists(newUpscaledPath));

        releaseInference.TrySetResult();
        await processTask.WaitAsync(TimeSpan.FromSeconds(15), ct);

        Assert.StartsWith(".miwu-upscale-", Path.GetFileName(observedInput));
        Assert.Equal(upscaledRoot, Path.GetDirectoryName(observedOutput));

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
        Assert.Empty(Directory.GetFiles(upscaledRoot, ".miwu-upscale-*"));

        ExtractedMetadata metadata = await _metadataHandling.GetSeriesAndTitleFromComicInfoAsync(
            newUpscaledPath
        );
        Assert.Equal("New Title", metadata.Series);
        Assert.Equal("Chapter 1", metadata.ChapterTitle);
        Assert.Equal("1", metadata.Number);

        using ZipArchive archive = ZipFile.OpenRead(newUpscaledPath);
        Assert.Equal(
            StructuralImageFixtures.WithPayload(".webp", new byte[] { 3, 2, 1 }),
            ReadRawEntry(archive, "001.webp")
        );
        Assert.Equal(
            StructuralImageFixtures.WithPayload(".webp", new byte[] { 6, 5, 4 }),
            ReadRawEntry(archive, "002.webp")
        );

        await _taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<LibraryIntegrityCheckTask>());
    }

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProcessAsync_WhenInferenceFailsOrCancels_CleansOnlyRunOwnedArtifactsAndReleasesGate(
        bool cancel
    )
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string name = cancel ? "inference-cancel-cleanup" : "inference-error-cleanup";
        string notUpscaledRoot = Path.Combine(_root, name, "not_upscaled");
        string upscaledRoot = Path.Combine(_root, name, "upscaled");
        Directory.CreateDirectory(notUpscaledRoot);
        Directory.CreateDirectory(upscaledRoot);
        const string relativePath = "Series/Chapter 1.cbz";
        string sourcePath = Path.Combine(notUpscaledRoot, relativePath);
        string targetPath = Path.Combine(upscaledRoot, relativePath);
        CreateCbz(
            sourcePath,
            ("001.jpg", new byte[] { 1, 2, 3 }),
            ("ComicInfo.xml", ComicInfo("Series"))
        );
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        byte[] existingBytes = "pre-existing valid upscaled archive"u8.ToArray();
        await File.WriteAllBytesAsync(targetPath, existingBytes, ct);
        byte[] originalBytes = await File.ReadAllBytesAsync(sourcePath, ct);

        // Another run's private artifact must never be removed by this run's cleanup.
        string otherRunArtifact = Path.Combine(
            upscaledRoot,
            $"{TempSiblingPath.UpscaleRunArtifactPrefix}otherrun.cbz"
        );
        byte[] otherRunBytes = "other run artifact"u8.ToArray();
        await File.WriteAllBytesAsync(otherRunArtifact, otherRunBytes, ct);

        (int chapterId, int profileId) = await SeedUpscaleGuardChapterAsync(
            notUpscaledRoot,
            upscaledRoot,
            relativePath,
            ct
        );

        _upscaler
            .Upscale(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<UpscalerProfile>(),
                Arg.Any<IProgress<UpscaleProgress>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(callInfo =>
            {
                string outputPath = callInfo.ArgAt<string>(1);
                File.WriteAllBytes(outputPath, new byte[] { 7, 7, 7 });
                return cancel
                    ? Task.FromException(new OperationCanceledException())
                    : Task.FromException(new IOException("inference failed"));
            });

        var task = new UpscaleTask { ChapterId = chapterId, UpscalerProfileId = profileId };

        if (cancel)
        {
            await Assert.ThrowsAsync<OperationCanceledException>(() =>
                task.ProcessAsync(_provider, ct)
            );
        }
        else
        {
            await Assert.ThrowsAsync<IOException>(() => task.ProcessAsync(_provider, ct));
        }

        // Pre-existing destination and original are untouched.
        Assert.True(File.Exists(targetPath));
        Assert.Equal(existingBytes, await File.ReadAllBytesAsync(targetPath, ct));
        Assert.True(File.Exists(sourcePath));
        Assert.Equal(originalBytes, await File.ReadAllBytesAsync(sourcePath, ct));

        // Only this run's private staging/source snapshot were removed; the other run's artifact
        // is preserved byte-for-byte.
        Assert.True(File.Exists(otherRunArtifact));
        Assert.Equal(otherRunBytes, await File.ReadAllBytesAsync(otherRunArtifact, ct));
        Assert.Equal(
            otherRunArtifact,
            Assert.Single(Directory.GetFiles(upscaledRoot, ".miwu-upscale-*"))
        );

        // No library mutation gate remains held after failure/cancellation.
        LibraryMutationBatch? probe = LibraryArchiveMutationGate.TryAcquireBatch([
            notUpscaledRoot,
            upscaledRoot,
        ]);
        Assert.NotNull(probe);
        await probe!.DisposeAsync();

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter verified = await verify
            .Chapters.Include(c => c.Manga)
            .FirstAsync(c => c.Id == chapterId, ct);
        Assert.False(verified.IsUpscaled);
    }

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreprocessForPrefetchAsync_DisposesNonPrivateResultAndReturnsPrivateResultAsIs(
        bool isPrivate
    )
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string notUpscaledRoot = Path.Combine(_root, "prefetch-private-guard");
        string upscaledRoot = Path.Combine(_root, "prefetch-private-guard-upscaled");
        Directory.CreateDirectory(notUpscaledRoot);
        Directory.CreateDirectory(upscaledRoot);
        const string relativePath = "Series/Chapter 1.cbz";
        string sourcePath = Path.Combine(notUpscaledRoot, relativePath);
        CreateCbz(
            sourcePath,
            ("001.jpg", new byte[] { 1, 2, 3 }),
            ("ComicInfo.xml", ComicInfo("Series"))
        );

        (int chapterId, int profileId) = await SeedUpscaleGuardChapterAsync(
            notUpscaledRoot,
            upscaledRoot,
            relativePath,
            ct
        );

        var metadata = new Dictionary<string, PreprocessedPageMetadata>(StringComparer.Ordinal)
        {
            ["001.jpg"] = new("001.jpg", 100, 200, true, HasConfidence: true),
        };
        FakeRecordingPreprocessedInput fake = isPrivate
            ? new FakePrivatePreprocessedInput(sourcePath) { PageMetadata = metadata }
            : new FakePassThroughPreprocessedInput(sourcePath);
        _upscaler
            .PreprocessAsync(
                Arg.Any<string>(),
                Arg.Any<UpscalerProfile>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult<IPreprocessedInput>(fake));

        var task = new UpscaleTask { ChapterId = chapterId, UpscalerProfileId = profileId };
        IPreprocessedInput? result = await task.PreprocessForPrefetchAsync(_provider, ct);

        if (isPrivate)
        {
            // A private input owns its bytes: it is handed over wrapped with the source fingerprint
            // captured around preprocessing, so the wrapper is not the exact handle.
            Assert.NotNull(result);
            Assert.NotSame(fake, result);
            Assert.Equal(fake.InputPath, result!.InputPath);

            IPrivatePreprocessedInput wrapped = Assert.IsAssignableFrom<IPrivatePreprocessedInput>(
                result
            );
            Assert.Same(metadata, wrapped.PageMetadata);
            SourceArchiveFingerprint? captured = wrapped.SourceFingerprint;
            Assert.NotNull(captured);
            Assert.True(
                SourceArchiveFingerprint.TryCapture(
                    fake.InputPath,
                    out SourceArchiveFingerprint? expected
                )
            );
            Assert.True(captured!.Matches(expected));

            // Disposing the wrapper disposes the inner handle exactly once.
            result.Dispose();
            Assert.True(fake.Disposed);
        }
        else
        {
            // A pass-through input only references the live library path, which a concurrent
            // rename may move before the consumer reads it: never hand it over, dispose it.
            Assert.Null(result);
            Assert.True(fake.Disposed);
        }

        await _upscaler
            .Received(1)
            .PreprocessAsync(sourcePath, Arg.Any<UpscalerProfile>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenPassThroughPrefetchAndRealRenameCompleteDuringInference_PublishesFromPrivateSnapshotToNewPath()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string notUpscaledRoot = Path.Combine(_root, "not_upscaled_passthrough_rename");
        string upscaledRoot = Path.Combine(_root, "upscaled_passthrough_rename");
        Directory.CreateDirectory(notUpscaledRoot);
        Directory.CreateDirectory(upscaledRoot);

        string relativePath = Path.Combine("Old Title", "Chapter 1.cbz");
        string oldSourcePath = Path.Combine(notUpscaledRoot, relativePath);
        string oldUpscaledPath = Path.Combine(upscaledRoot, relativePath);
        string newRelativePath = ChapterArchivePath.Relative("New Title", "Chapter 1.cbz");
        string newSourcePath = Path.Combine(notUpscaledRoot, newRelativePath);
        string newUpscaledPath = Path.Combine(upscaledRoot, newRelativePath);
        string oldSourceDirectory = Path.GetDirectoryName(oldSourcePath)!;
        Directory.CreateDirectory(oldSourceDirectory);
        CreateCbz(
            oldSourcePath,
            ("001.jpg", new byte[] { 1, 2, 3 }),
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

        // Seed the prefetch pipeline with a pass-through (non-private) input referencing the
        // live library source path.
        IPreprocessedInputCache preprocessedCache =
            _provider.GetRequiredService<IPreprocessedInputCache>();
        var passThrough = new FakePassThroughPreprocessedInput(oldSourcePath);
        preprocessedCache.StartPrefetch(chapterId).TrySetResult(passThrough);

        var inferenceEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var releaseInference = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        string observedInput = string.Empty;
        string observedOutput = string.Empty;
        // The pass-through fallback runs the full pipeline from the private snapshot: Upscale
        // (not UpscalePreprocessedAsync) receives the raw snapshot path.
        _upscaler
            .Upscale(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<UpscalerProfile>(),
                Arg.Any<IProgress<UpscaleProgress>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(async callInfo =>
            {
                observedInput = callInfo.ArgAt<string>(0);
                observedOutput = callInfo.ArgAt<string>(1);
                inferenceEntered.TrySetResult();
                await releaseInference.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
                CreateCbz(
                    observedOutput,
                    ("001.webp", new byte[] { 3, 2, 1 }),
                    ("ComicInfo.xml", ComicInfo("Old Title"))
                );
            });

        var task = new UpscaleTask { ChapterId = chapterId, UpscalerProfileId = profileId };
        Task processTask = task.ProcessAsync(_provider, ct);
        await inferenceEntered.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
        Assert.False(processTask.IsCompleted);

        // The pass-through handle only referenced the live path, so inference must have run from
        // the materialized private source snapshot instead.
        Assert.StartsWith(".miwu-upscale-", Path.GetFileName(observedInput));
        Assert.EndsWith(".source.cbz", Path.GetFileName(observedInput));
        Assert.Equal(upscaledRoot, Path.GetDirectoryName(observedInput));

        // A real rename commits while inference runs, in its own scope/context.
        await using ApplicationDbContext renameDb = await _database.CreateContextAsync(ct);
        Manga mangaToRename = await renameDb
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .FirstAsync(m => m.Id == mangaId, ct);
        var renameChanger = new MangaMetadataChanger(
            _metadataHandling,
            renameDb,
            Substitute.For<IDialogService>(),
            Substitute.For<ILogger<MangaMetadataChanger>>(),
            Substitute.For<ITaskQueue>(),
            new GenericFileSystem(),
            Substitute.For<IChapterChangedNotifier>(),
            Substitute.For<IStringLocalizer<MangaMetadataChanger>>(),
            TestSchedulerFactory.CreateSubstitute()
        );
        RenameResult renameResult = await renameChanger.ChangeMangaTitle(
            mangaToRename,
            "New Title",
            cancellationToken: ct
        );
        Assert.Equal(RenameResult.Ok, renameResult);
        Assert.True(File.Exists(newSourcePath));
        Assert.False(File.Exists(oldSourcePath));
        bool oldSourceDirectoryAfterRename = Directory.Exists(oldSourceDirectory);

        releaseInference.TrySetResult();
        await processTask.WaitAsync(TimeSpan.FromSeconds(15), ct);

        // The run finished from its private snapshot and published to the chapter's new path
        // with the current series metadata.
        Assert.Equal(upscaledRoot, Path.GetDirectoryName(observedOutput));
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter verifiedChapter = await verify
            .Chapters.Include(c => c.Manga)
            .FirstAsync(c => c.Id == chapterId, ct);
        Assert.Equal("New Title", verifiedChapter.Manga.PrimaryTitle);
        Assert.True(verifiedChapter.IsUpscaled);
        Assert.True(File.Exists(newUpscaledPath));
        Assert.False(File.Exists(oldUpscaledPath));

        ExtractedMetadata metadata = await _metadataHandling.GetSeriesAndTitleFromComicInfoAsync(
            newUpscaledPath
        );
        Assert.Equal("New Title", metadata.Series);

        using ZipArchive archive = ZipFile.OpenRead(newUpscaledPath);
        Assert.Equal(
            StructuralImageFixtures.WithPayload(".webp", new byte[] { 3, 2, 1 }),
            ReadRawEntry(archive, "001.webp")
        );

        // The consuming task disposed the pass-through handle, removed all run-owned private
        // artifacts, and left the old path's state exactly as the rename left it (no untracked
        // cleanup of paths outside this run's private artifacts).
        Assert.True(passThrough.Disposed);
        Assert.Empty(Directory.GetFiles(upscaledRoot, ".miwu-upscale-*"));
        Assert.Equal(oldSourceDirectoryAfterRename, Directory.Exists(oldSourceDirectory));
        Assert.False(Directory.Exists(Path.GetDirectoryName(oldUpscaledPath)!));

        await _upscaler
            .DidNotReceive()
            .UpscalePreprocessedAsync(
                Arg.Any<IPreprocessedInput>(),
                Arg.Any<string>(),
                Arg.Any<UpscalerProfile>(),
                Arg.Any<IProgress<UpscaleProgress>?>(),
                Arg.Any<CancellationToken>()
            );
        await _taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<LibraryIntegrityCheckTask>());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenPassThroughPrefetchAndSourceDeletedDuringInference_CompletesFromPrivateSnapshot()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string notUpscaledRoot = Path.Combine(_root, "not_upscaled_passthrough_deleted");
        string upscaledRoot = Path.Combine(_root, "upscaled_passthrough_deleted");
        Directory.CreateDirectory(notUpscaledRoot);
        Directory.CreateDirectory(upscaledRoot);

        const string relativePath = "Series/Chapter 1.cbz";
        string sourcePath = Path.Combine(notUpscaledRoot, relativePath);
        string upscaledPath = Path.Combine(upscaledRoot, relativePath);
        CreateCbz(
            sourcePath,
            ("001.jpg", new byte[] { 1, 2, 3 }),
            ("ComicInfo.xml", ComicInfo("Series"))
        );

        (int chapterId, int profileId) = await SeedUpscaleGuardChapterAsync(
            notUpscaledRoot,
            upscaledRoot,
            relativePath,
            ct
        );

        IPreprocessedInputCache preprocessedCache =
            _provider.GetRequiredService<IPreprocessedInputCache>();
        var passThrough = new FakePassThroughPreprocessedInput(sourcePath);
        preprocessedCache.StartPrefetch(chapterId).TrySetResult(passThrough);

        var inferenceEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var releaseInference = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        string observedInput = string.Empty;
        string observedOutput = string.Empty;
        // The pass-through fallback runs the full pipeline from the private snapshot: Upscale
        // (not UpscalePreprocessedAsync) receives the raw snapshot path.
        _upscaler
            .Upscale(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<UpscalerProfile>(),
                Arg.Any<IProgress<UpscaleProgress>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(async callInfo =>
            {
                observedInput = callInfo.ArgAt<string>(0);
                observedOutput = callInfo.ArgAt<string>(1);
                inferenceEntered.TrySetResult();
                await releaseInference.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
                CreateCbz(
                    observedOutput,
                    ("001.webp", new byte[] { 3, 2, 1 }),
                    ("ComicInfo.xml", ComicInfo("Series"))
                );
            });

        var task = new UpscaleTask { ChapterId = chapterId, UpscalerProfileId = profileId };
        Task processTask = task.ProcessAsync(_provider, ct);
        await inferenceEntered.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
        Assert.False(processTask.IsCompleted);
        Assert.EndsWith(".source.cbz", Path.GetFileName(observedInput));

        // The live source disappears while inference runs; the private snapshot already holds
        // the bytes, so the run must still complete and publish.
        File.Delete(sourcePath);

        releaseInference.TrySetResult();
        await processTask.WaitAsync(TimeSpan.FromSeconds(15), ct);

        Assert.Equal(upscaledRoot, Path.GetDirectoryName(observedOutput));
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter verifiedChapter = await verify
            .Chapters.Include(c => c.Manga)
            .FirstAsync(c => c.Id == chapterId, ct);
        Assert.True(verifiedChapter.IsUpscaled);
        Assert.True(File.Exists(upscaledPath));
        Assert.False(File.Exists(sourcePath));

        using ZipArchive archive = ZipFile.OpenRead(upscaledPath);
        Assert.Equal(
            StructuralImageFixtures.WithPayload(".webp", new byte[] { 3, 2, 1 }),
            ReadRawEntry(archive, "001.webp")
        );

        Assert.True(passThrough.Disposed);
        Assert.Empty(Directory.GetFiles(upscaledRoot, ".miwu-upscale-*"));
        await _upscaler
            .DidNotReceive()
            .UpscalePreprocessedAsync(
                Arg.Any<IPreprocessedInput>(),
                Arg.Any<string>(),
                Arg.Any<UpscalerProfile>(),
                Arg.Any<IProgress<UpscaleProgress>?>(),
                Arg.Any<CancellationToken>()
            );
        await _taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<LibraryIntegrityCheckTask>());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenUpscaledRootChangesDuringInferenceAndRelocationTargetCollides_ThrowsRetryableIOException()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string name = "root-change-relocation-collision";
        string notUpscaledRoot = Path.Combine(_root, name, "not_upscaled");
        string oldUpscaledRoot = Path.Combine(_root, name, "upscaled_old");
        string newUpscaledRoot = Path.Combine(_root, name, "upscaled_new");
        Directory.CreateDirectory(notUpscaledRoot);
        Directory.CreateDirectory(oldUpscaledRoot);
        Directory.CreateDirectory(newUpscaledRoot);
        const string relativePath = "Series/Chapter 1.cbz";
        string sourcePath = Path.Combine(notUpscaledRoot, relativePath);
        string newTargetPath = Path.Combine(newUpscaledRoot, relativePath);
        CreateCbz(
            sourcePath,
            ("001.jpg", new byte[] { 1, 2, 3 }),
            ("ComicInfo.xml", ComicInfo("Series"))
        );

        (int chapterId, int profileId) = await SeedUpscaleGuardChapterAsync(
            notUpscaledRoot,
            oldUpscaledRoot,
            relativePath,
            ct
        );
        int libraryId;
        await using (ApplicationDbContext lookup = await _database.CreateContextAsync(ct))
        {
            libraryId = (
                await lookup.Libraries.FirstAsync(l => l.UpscaledLibraryPath == oldUpscaledRoot, ct)
            ).Id;
        }

        var inferenceEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var releaseInference = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        string observedOutput = string.Empty;
        _upscaler
            .Upscale(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<UpscalerProfile>(),
                Arg.Any<IProgress<UpscaleProgress>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(async callInfo =>
            {
                observedOutput = callInfo.ArgAt<string>(1);
                inferenceEntered.TrySetResult();
                await releaseInference.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
                CreateCbz(
                    observedOutput,
                    ("001.webp", new byte[] { 3, 2, 1 }),
                    ("ComicInfo.xml", ComicInfo("Series"))
                );
            });

        var task = new UpscaleTask { ChapterId = chapterId, UpscalerProfileId = profileId };
        Task processTask = task.ProcessAsync(_provider, ct);
        await inferenceEntered.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);

        // The upscaled root moves during inference, and a foreign file occupies the exact name
        // the run's staging archive would be relocated to under the new root.
        await using (ApplicationDbContext changeDb = await _database.CreateContextAsync(ct))
        {
            Library library = await changeDb.Libraries.FirstAsync(l => l.Id == libraryId, ct);
            library.UpscaledLibraryPath = newUpscaledRoot;
            await changeDb.SaveChangesAsync(ct);
        }

        string collisionPath = Path.Combine(newUpscaledRoot, Path.GetFileName(observedOutput));
        byte[] collisionBytes = "foreign file at the relocation target"u8.ToArray();
        await File.WriteAllBytesAsync(collisionPath, collisionBytes, ct);

        releaseInference.TrySetResult();
        IOException ioException = await Assert.ThrowsAsync<IOException>(async () =>
            await processTask
        );

        // The failure is retryable (not a silent success or a recovery handoff): the collision
        // file survives byte-for-byte, the destination was never created or overwritten, and the
        // run left no staging artifact behind in either root.
        Assert.Contains("retried", ioException.Message, StringComparison.Ordinal);
        Assert.True(File.Exists(collisionPath));
        Assert.Equal(collisionBytes, await File.ReadAllBytesAsync(collisionPath, ct));
        Assert.False(File.Exists(newTargetPath));
        Assert.Empty(Directory.GetFiles(oldUpscaledRoot, ".miwu-upscale-*"));
        Assert.Equal(
            collisionPath,
            Assert.Single(Directory.GetFiles(newUpscaledRoot, ".miwu-upscale-*"))
        );

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter verifiedChapter = await verify
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .FirstAsync(c => c.Id == chapterId, ct);
        Assert.False(verifiedChapter.IsUpscaled);
        Assert.Equal(newUpscaledRoot, verifiedChapter.Manga.Library.UpscaledLibraryPath);

        await _taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<LibraryIntegrityCheckTask>());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenUpscaledRootClearedDuringInference_ThrowsRetryableIOExceptionAndPreservesExistingDestination()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string name = "root-cleared-during-inference";
        string notUpscaledRoot = Path.Combine(_root, name, "not_upscaled");
        string upscaledRoot = Path.Combine(_root, name, "upscaled");
        Directory.CreateDirectory(notUpscaledRoot);
        Directory.CreateDirectory(upscaledRoot);
        const string relativePath = "Series/Chapter 1.cbz";
        string sourcePath = Path.Combine(notUpscaledRoot, relativePath);
        string existingTargetPath = Path.Combine(upscaledRoot, relativePath);
        CreateCbz(
            sourcePath,
            ("001.jpg", new byte[] { 1, 2, 3 }),
            ("ComicInfo.xml", ComicInfo("Series"))
        );
        byte[] existingBytes = "pre-existing upscaled output"u8.ToArray();
        Directory.CreateDirectory(Path.GetDirectoryName(existingTargetPath)!);
        await File.WriteAllBytesAsync(existingTargetPath, existingBytes, ct);

        (int chapterId, int profileId) = await SeedUpscaleGuardChapterAsync(
            notUpscaledRoot,
            upscaledRoot,
            relativePath,
            ct
        );
        int libraryId;
        await using (ApplicationDbContext lookup = await _database.CreateContextAsync(ct))
        {
            libraryId = (
                await lookup.Libraries.FirstAsync(l => l.UpscaledLibraryPath == upscaledRoot, ct)
            ).Id;
        }

        var inferenceEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var releaseInference = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        _upscaler
            .Upscale(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<UpscalerProfile>(),
                Arg.Any<IProgress<UpscaleProgress>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(async callInfo =>
            {
                inferenceEntered.TrySetResult();
                await releaseInference.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
                CreateCbz(
                    callInfo.ArgAt<string>(1),
                    ("001.webp", new byte[] { 3, 2, 1 }),
                    ("ComicInfo.xml", ComicInfo("Series"))
                );
            });

        var task = new UpscaleTask { ChapterId = chapterId, UpscalerProfileId = profileId };
        Task processTask = task.ProcessAsync(_provider, ct);
        await inferenceEntered.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);

        // The upscaled library root is cleared while inference runs: the run no longer has a
        // publish target when it finishes.
        await using (ApplicationDbContext changeDb = await _database.CreateContextAsync(ct))
        {
            Library library = await changeDb.Libraries.FirstAsync(l => l.Id == libraryId, ct);
            library.UpscaledLibraryPath = null;
            await changeDb.SaveChangesAsync(ct);
        }

        releaseInference.TrySetResult();
        IOException ioException = await Assert.ThrowsAsync<IOException>(async () =>
            await processTask
        );

        // The task never reports success: it fails retryably instead, the pre-existing
        // destination and the original survive untouched, and no run artifact is left behind.
        Assert.Contains("retried", ioException.Message, StringComparison.Ordinal);
        Assert.True(File.Exists(existingTargetPath));
        Assert.Equal(existingBytes, await File.ReadAllBytesAsync(existingTargetPath, ct));
        Assert.True(File.Exists(sourcePath));
        Assert.Empty(Directory.GetFiles(upscaledRoot, ".miwu-upscale-*"));

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter verifiedChapter = await verify
            .Chapters.Include(c => c.Manga)
            .FirstAsync(c => c.Id == chapterId, ct);
        Assert.False(verifiedChapter.IsUpscaled);

        await _taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<LibraryIntegrityCheckTask>());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenPublishRefusedWithoutRecoveryPathAndNoOwnDurableArtifact_ThrowsRetryableIOException()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string name = "refused-no-durable-artifact";
        string notUpscaledRoot = Path.Combine(_root, name, "not_upscaled");
        string upscaledRoot = Path.Combine(_root, name, "upscaled");
        Directory.CreateDirectory(notUpscaledRoot);
        Directory.CreateDirectory(upscaledRoot);
        const string relativePath = "Series/Chapter 1.cbz";
        string sourcePath = Path.Combine(notUpscaledRoot, relativePath);
        CreateCbz(
            sourcePath,
            ("001.jpg", new byte[] { 1, 2, 3 }),
            ("ComicInfo.xml", ComicInfo("Series"))
        );
        byte[] originalBytes = await File.ReadAllBytesAsync(sourcePath, ct);

        (int chapterId, int profileId) = await SeedUpscaleGuardChapterAsync(
            notUpscaledRoot,
            upscaledRoot,
            relativePath,
            ct
        );

        // The upscaler completes without producing any output: the run's staging archive does not
        // exist when it reaches the publish boundary, so the boundary refuses it without a recovery
        // artifact.
        _upscaler
            .Upscale(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<UpscalerProfile>(),
                Arg.Any<IProgress<UpscaleProgress>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(callInfo => Task.CompletedTask);

        var task = new UpscaleTask { ChapterId = chapterId, UpscalerProfileId = profileId };
        IOException ioException = await Assert.ThrowsAsync<IOException>(() =>
            task.ProcessAsync(_provider, ct)
        );

        // A refused publish with no recovery artifact and no durable artifact of this run's own must
        // fail retryably — never silently succeed and never hand off to integrity recovery: the
        // message reports the boundary's reason and that the task will be retried.
        Assert.Contains("retried", ioException.Message, StringComparison.Ordinal);
        Assert.Contains("does not exist", ioException.Message, StringComparison.Ordinal);

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter verifiedChapter = await verify
            .Chapters.Include(c => c.Manga)
            .FirstAsync(c => c.Id == chapterId, ct);
        Assert.False(verifiedChapter.IsUpscaled);

        // The original is untouched, no run-private artifact remains, and the destination directory
        // the run created for the publish was cleaned up.
        Assert.True(File.Exists(sourcePath));
        Assert.Equal(originalBytes, await File.ReadAllBytesAsync(sourcePath, ct));
        Assert.Empty(Directory.GetFiles(upscaledRoot, ".miwu-upscale-*"));
        Assert.False(Directory.Exists(Path.Combine(upscaledRoot, "Series")));

        await _taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<LibraryIntegrityCheckTask>());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenUpscaledRootClearedDuringInferenceWithUnrelatedDurableArtifact_ThrowsRetryableIOExceptionInsteadOfRecoveryHandoff()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string name = "root-cleared-unrelated-durable";
        string notUpscaledRoot = Path.Combine(_root, name, "not_upscaled");
        string upscaledRoot = Path.Combine(_root, name, "upscaled");
        Directory.CreateDirectory(notUpscaledRoot);
        Directory.CreateDirectory(upscaledRoot);
        const string relativePath = "Series/Chapter 1.cbz";
        string sourcePath = Path.Combine(notUpscaledRoot, relativePath);
        CreateCbz(
            sourcePath,
            ("001.jpg", new byte[] { 1, 2, 3 }),
            ("ComicInfo.xml", ComicInfo("Series"))
        );

        // A durable safety artifact from an unrelated run/diagnosis already sits in the upscaled
        // (staging) root. This run never published, so it produced no durable artifact of its own.
        string unrelatedArtifact = Path.Combine(upscaledRoot, ".miwu-staged-unrelated.cbz");
        byte[] unrelatedBytes = "unrelated durable artifact"u8.ToArray();
        await File.WriteAllBytesAsync(unrelatedArtifact, unrelatedBytes, ct);

        (int chapterId, int profileId) = await SeedUpscaleGuardChapterAsync(
            notUpscaledRoot,
            upscaledRoot,
            relativePath,
            ct
        );
        int libraryId;
        await using (ApplicationDbContext lookup = await _database.CreateContextAsync(ct))
        {
            libraryId = (
                await lookup.Libraries.FirstAsync(l => l.UpscaledLibraryPath == upscaledRoot, ct)
            ).Id;
        }

        var inferenceEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var releaseInference = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        _upscaler
            .Upscale(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<UpscalerProfile>(),
                Arg.Any<IProgress<UpscaleProgress>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(async callInfo =>
            {
                inferenceEntered.TrySetResult();
                await releaseInference.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
                CreateCbz(
                    callInfo.ArgAt<string>(1),
                    ("001.webp", new byte[] { 3, 2, 1 }),
                    ("ComicInfo.xml", ComicInfo("Series"))
                );
            });

        var task = new UpscaleTask { ChapterId = chapterId, UpscalerProfileId = profileId };
        Task processTask = task.ProcessAsync(_provider, ct);
        await inferenceEntered.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);

        // The upscaled library root is cleared while inference runs: the run has no publish target
        // when it finishes.
        await using (ApplicationDbContext changeDb = await _database.CreateContextAsync(ct))
        {
            Library library = await changeDb.Libraries.FirstAsync(l => l.Id == libraryId, ct);
            library.UpscaledLibraryPath = null;
            await changeDb.SaveChangesAsync(ct);
        }

        releaseInference.TrySetResult();
        IOException ioException = await Assert.ThrowsAsync<IOException>(async () =>
            await processTask
        );

        // The unrelated durable artifact must not be mistaken for this run's own: no publish was
        // attempted, so the run produced no durable artifact and the task fails retryably instead of
        // handing off to integrity recovery.
        Assert.Contains("retried", ioException.Message, StringComparison.Ordinal);
        Assert.True(File.Exists(unrelatedArtifact));
        Assert.Equal(unrelatedBytes, await File.ReadAllBytesAsync(unrelatedArtifact, ct));
        Assert.Empty(Directory.GetFiles(upscaledRoot, ".miwu-upscale-*"));

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter verifiedChapter = await verify
            .Chapters.Include(c => c.Manga)
            .FirstAsync(c => c.Id == chapterId, ct);
        Assert.False(verifiedChapter.IsUpscaled);

        await _taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<LibraryIntegrityCheckTask>());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenNotUpscaledRootClearedDuringInference_ThrowsRetryableIOExceptionForUnvalidatableIndex()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string name = "not-upscaled-root-cleared";
        string notUpscaledRoot = Path.Combine(_root, name, "not_upscaled");
        string upscaledRoot = Path.Combine(_root, name, "upscaled");
        Directory.CreateDirectory(notUpscaledRoot);
        Directory.CreateDirectory(upscaledRoot);
        const string relativePath = "Series/Chapter 1.cbz";
        string sourcePath = Path.Combine(notUpscaledRoot, relativePath);
        CreateCbz(
            sourcePath,
            ("001.jpg", new byte[] { 1, 2, 3 }),
            ("ComicInfo.xml", ComicInfo("Series"))
        );

        // An unrelated durable artifact sits in the upscaled root so the old directory-wide scan
        // would have mistaken it for this run's own and handed off to integrity recovery.
        string unrelatedArtifact = Path.Combine(upscaledRoot, ".miwu-staged-unrelated.cbz");
        byte[] unrelatedBytes = "unrelated durable artifact"u8.ToArray();
        await File.WriteAllBytesAsync(unrelatedArtifact, unrelatedBytes, ct);

        (int chapterId, int profileId) = await SeedUpscaleGuardChapterAsync(
            notUpscaledRoot,
            upscaledRoot,
            relativePath,
            ct
        );
        int libraryId;
        await using (ApplicationDbContext lookup = await _database.CreateContextAsync(ct))
        {
            libraryId = (
                await lookup.Libraries.FirstAsync(l => l.UpscaledLibraryPath == upscaledRoot, ct)
            ).Id;
        }

        var inferenceEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var releaseInference = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        _upscaler
            .Upscale(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<UpscalerProfile>(),
                Arg.Any<IProgress<UpscaleProgress>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(async callInfo =>
            {
                inferenceEntered.TrySetResult();
                await releaseInference.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
                CreateCbz(
                    callInfo.ArgAt<string>(1),
                    ("001.webp", new byte[] { 3, 2, 1 }),
                    ("ComicInfo.xml", ComicInfo("Series"))
                );
            });

        var task = new UpscaleTask { ChapterId = chapterId, UpscalerProfileId = profileId };
        Task processTask = task.ProcessAsync(_provider, ct);
        await inferenceEntered.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);

        // The not-upscaled library root is cleared while inference runs: the fresh original archive
        // index can no longer be loaded as complete, so the mutation session cannot be validated.
        await using (ApplicationDbContext changeDb = await _database.CreateContextAsync(ct))
        {
            Library library = await changeDb.Libraries.FirstAsync(l => l.Id == libraryId, ct);
            library.NotUpscaledLibraryPath = string.Empty;
            await changeDb.SaveChangesAsync(ct);
        }

        releaseInference.TrySetResult();
        IOException ioException = await Assert.ThrowsAsync<IOException>(async () =>
            await processTask
        );

        // No publish was attempted (the index could not be validated), so the task fails retryably
        // for the unvalidatable index rather than handing off to integrity recovery over the
        // unrelated durable artifact.
        Assert.Contains("retried", ioException.Message, StringComparison.Ordinal);
        Assert.Contains("original archive index", ioException.Message, StringComparison.Ordinal);
        Assert.True(File.Exists(unrelatedArtifact));
        Assert.Equal(unrelatedBytes, await File.ReadAllBytesAsync(unrelatedArtifact, ct));
        Assert.Empty(Directory.GetFiles(upscaledRoot, ".miwu-upscale-*"));

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter verifiedChapter = await verify
            .Chapters.Include(c => c.Manga)
            .FirstAsync(c => c.Id == chapterId, ct);
        Assert.False(verifiedChapter.IsUpscaled);

        await _taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<LibraryIntegrityCheckTask>());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenSourceReplacedAfterPrefetch_InfersFromFreshSnapshotAndDisposesStaleInputOnce()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string name = "prefetch-source-replaced";
        string notUpscaledRoot = Path.Combine(_root, name, "not_upscaled");
        string upscaledRoot = Path.Combine(_root, name, "upscaled");
        Directory.CreateDirectory(notUpscaledRoot);
        Directory.CreateDirectory(upscaledRoot);
        const string relativePath = "Series/Chapter 1.cbz";
        string sourcePath = Path.Combine(notUpscaledRoot, relativePath);
        CreateCbz(
            sourcePath,
            ("001.jpg", new byte[] { 1, 2, 3 }),
            ("ComicInfo.xml", ComicInfo("Series"))
        );

        (int chapterId, int profileId) = await SeedUpscaleGuardChapterAsync(
            notUpscaledRoot,
            upscaledRoot,
            relativePath,
            ct
        );

        // Fingerprint the source, then replace it: the prefetched private input was produced from the
        // pre-replacement bytes, so it is stale by the time the consuming task validates it.
        Assert.True(
            SourceArchiveFingerprint.TryCapture(
                sourcePath,
                out SourceArchiveFingerprint? fingerprint
            )
        );
        CreateCbz(
            sourcePath,
            ("001.jpg", new byte[] { 9, 9, 9 }),
            ("ComicInfo.xml", ComicInfo("Series"))
        );

        IPreprocessedInputCache preprocessedCache =
            _provider.GetRequiredService<IPreprocessedInputCache>();
        var staleFake = new FakePrivatePreprocessedInput(sourcePath, fingerprint);
        preprocessedCache.StartPrefetch(chapterId).TrySetResult(staleFake);

        string observedInput = string.Empty;
        string observedOutput = string.Empty;
        // Model the full pipeline: the stale fallback feeds the raw private snapshot to Upscale,
        // which preprocesses it before inference. UpscalePreprocessedAsync must never see it.
        _upscaler
            .PreprocessAsync(
                Arg.Any<string>(),
                Arg.Any<UpscalerProfile>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ci =>
                Task.FromResult<IPreprocessedInput>(
                    new FakePassThroughPreprocessedInput(ci.ArgAt<string>(0))
                )
            );
        _upscaler
            .Upscale(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<UpscalerProfile>(),
                Arg.Any<IProgress<UpscaleProgress>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(async callInfo =>
            {
                observedInput = callInfo.ArgAt<string>(0);
                observedOutput = callInfo.ArgAt<string>(1);
                using IPreprocessedInput preprocessed = await _upscaler.PreprocessAsync(
                    observedInput,
                    callInfo.ArgAt<UpscalerProfile>(2),
                    callInfo.ArgAt<CancellationToken>(4)
                );
                CreateCbz(
                    observedOutput,
                    ("001.webp", new byte[] { 3, 2, 1 }),
                    ("ComicInfo.xml", ComicInfo("Series"))
                );
            });

        var task = new UpscaleTask { ChapterId = chapterId, UpscalerProfileId = profileId };
        await task.ProcessAsync(_provider, ct);

        // The stale prefetched bytes were discarded: the full pipeline ran from a fresh private
        // source snapshot, and the stale handle was disposed exactly once (by the run's
        // using-disposal).
        Assert.StartsWith(".miwu-upscale-", Path.GetFileName(observedInput));
        Assert.EndsWith(".source.cbz", Path.GetFileName(observedInput));
        Assert.Equal(upscaledRoot, Path.GetDirectoryName(observedInput));
        Assert.NotEqual(sourcePath, observedInput);
        Assert.Equal(1, staleFake.DisposeCount);
        await _upscaler
            .DidNotReceive()
            .UpscalePreprocessedAsync(
                Arg.Any<IPreprocessedInput>(),
                Arg.Any<string>(),
                Arg.Any<UpscalerProfile>(),
                Arg.Any<IProgress<UpscaleProgress>?>(),
                Arg.Any<CancellationToken>()
            );

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter verifiedChapter = await verify
            .Chapters.Include(c => c.Manga)
            .FirstAsync(c => c.Id == chapterId, ct);
        Assert.True(verifiedChapter.IsUpscaled);
        string upscaledPath = Path.Combine(upscaledRoot, relativePath);
        Assert.True(File.Exists(upscaledPath));
        using (ZipArchive archive = ZipFile.OpenRead(upscaledPath))
        {
            Assert.Equal(
                StructuralImageFixtures.WithPayload(".webp", new byte[] { 3, 2, 1 }),
                ReadRawEntry(archive, "001.webp")
            );
        }

        Assert.Empty(Directory.GetFiles(upscaledRoot, ".miwu-upscale-*"));
        await _taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<LibraryIntegrityCheckTask>());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenChapterMovedAfterPrefetch_InfersFromFreshSnapshotInsteadOfStalePrefetchedInput()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string name = "prefetch-chapter-moved";
        string notUpscaledRoot = Path.Combine(_root, name, "not_upscaled");
        string upscaledRoot = Path.Combine(_root, name, "upscaled");
        Directory.CreateDirectory(notUpscaledRoot);
        Directory.CreateDirectory(upscaledRoot);
        const string relativePath = "Series/Chapter 1.cbz";
        string sourcePath = Path.Combine(notUpscaledRoot, relativePath);
        CreateCbz(
            sourcePath,
            ("001.jpg", new byte[] { 1, 2, 3 }),
            ("ComicInfo.xml", ComicInfo("Series"))
        );

        (int chapterId, int profileId) = await SeedUpscaleGuardChapterAsync(
            notUpscaledRoot,
            upscaledRoot,
            relativePath,
            ct
        );

        // Fingerprint the source at its original path, then move the chapter (row + original file)
        // to a new series directory: the prefetched input points at the old path and is stale.
        Assert.True(
            SourceArchiveFingerprint.TryCapture(
                sourcePath,
                out SourceArchiveFingerprint? fingerprint
            )
        );
        const string newRelativePath = "Series 2/Chapter 1.cbz";
        string newSourcePath = Path.Combine(notUpscaledRoot, newRelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(newSourcePath)!);
        File.Move(sourcePath, newSourcePath);
        await using (ApplicationDbContext changeDb = await _database.CreateContextAsync(ct))
        {
            Chapter chapter = await changeDb.Chapters.FirstAsync(c => c.Id == chapterId, ct);
            chapter.RelativePath = newRelativePath;
            await changeDb.SaveChangesAsync(ct);
        }

        IPreprocessedInputCache preprocessedCache =
            _provider.GetRequiredService<IPreprocessedInputCache>();
        var staleFake = new FakePrivatePreprocessedInput(sourcePath, fingerprint);
        preprocessedCache.StartPrefetch(chapterId).TrySetResult(staleFake);

        string observedInput = string.Empty;
        // Model the full pipeline: the stale fallback feeds the raw private snapshot to Upscale,
        // which preprocesses it before inference. UpscalePreprocessedAsync must never see it.
        _upscaler
            .PreprocessAsync(
                Arg.Any<string>(),
                Arg.Any<UpscalerProfile>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ci =>
                Task.FromResult<IPreprocessedInput>(
                    new FakePassThroughPreprocessedInput(ci.ArgAt<string>(0))
                )
            );
        _upscaler
            .Upscale(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<UpscalerProfile>(),
                Arg.Any<IProgress<UpscaleProgress>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(async callInfo =>
            {
                observedInput = callInfo.ArgAt<string>(0);
                CreateCbz(
                    callInfo.ArgAt<string>(1),
                    ("001.webp", new byte[] { 3, 2, 1 }),
                    ("ComicInfo.xml", ComicInfo("Series"))
                );
            });

        var task = new UpscaleTask { ChapterId = chapterId, UpscalerProfileId = profileId };
        await task.ProcessAsync(_provider, ct);

        // The stale prefetched input (old path) was discarded: the full pipeline ran from a fresh
        // private snapshot of the chapter's current source, and the stale handle was disposed once.
        Assert.StartsWith(".miwu-upscale-", Path.GetFileName(observedInput));
        Assert.EndsWith(".source.cbz", Path.GetFileName(observedInput));
        Assert.NotEqual(sourcePath, observedInput);
        Assert.Equal(1, staleFake.DisposeCount);
        await _upscaler
            .DidNotReceive()
            .UpscalePreprocessedAsync(
                Arg.Any<IPreprocessedInput>(),
                Arg.Any<string>(),
                Arg.Any<UpscalerProfile>(),
                Arg.Any<IProgress<UpscaleProgress>?>(),
                Arg.Any<CancellationToken>()
            );

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter verifiedChapter = await verify
            .Chapters.Include(c => c.Manga)
            .FirstAsync(c => c.Id == chapterId, ct);
        Assert.True(verifiedChapter.IsUpscaled);
        string upscaledPath = Path.Combine(upscaledRoot, newRelativePath);
        Assert.True(File.Exists(upscaledPath));
        using (ZipArchive archive = ZipFile.OpenRead(upscaledPath))
        {
            Assert.Equal(
                StructuralImageFixtures.WithPayload(".webp", new byte[] { 3, 2, 1 }),
                ReadRawEntry(archive, "001.webp")
            );
        }

        Assert.Empty(Directory.GetFiles(upscaledRoot, ".miwu-upscale-*"));
        await _taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<LibraryIntegrityCheckTask>());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenSourceUnchangedAfterPrefetch_InfersFromPrefetchedInputDirectly()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string name = "prefetch-source-unchanged";
        string notUpscaledRoot = Path.Combine(_root, name, "not_upscaled");
        string upscaledRoot = Path.Combine(_root, name, "upscaled");
        Directory.CreateDirectory(notUpscaledRoot);
        Directory.CreateDirectory(upscaledRoot);
        const string relativePath = "Series/Chapter 1.cbz";
        string sourcePath = Path.Combine(notUpscaledRoot, relativePath);
        CreateCbz(
            sourcePath,
            ("001.jpg", new byte[] { 1, 2, 3 }),
            ("ComicInfo.xml", ComicInfo("Series"))
        );

        (int chapterId, int profileId) = await SeedUpscaleGuardChapterAsync(
            notUpscaledRoot,
            upscaledRoot,
            relativePath,
            ct
        );

        // The source is untouched between prefetch and consumption: the fingerprint still matches, so
        // the prefetched private input is valid and is fed to inference directly (no fresh snapshot).
        Assert.True(
            SourceArchiveFingerprint.TryCapture(
                sourcePath,
                out SourceArchiveFingerprint? fingerprint
            )
        );

        IPreprocessedInputCache preprocessedCache =
            _provider.GetRequiredService<IPreprocessedInputCache>();
        var validFake = new FakePrivatePreprocessedInput(sourcePath, fingerprint);
        preprocessedCache.StartPrefetch(chapterId).TrySetResult(validFake);

        string observedInput = string.Empty;
        _upscaler
            .UpscalePreprocessedAsync(
                Arg.Any<IPreprocessedInput>(),
                Arg.Any<string>(),
                Arg.Any<UpscalerProfile>(),
                Arg.Any<IProgress<UpscaleProgress>?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(async callInfo =>
            {
                observedInput = callInfo.ArgAt<IPreprocessedInput>(0).InputPath;
                CreateCbz(
                    callInfo.ArgAt<string>(1),
                    ("001.webp", new byte[] { 3, 2, 1 }),
                    ("ComicInfo.xml", ComicInfo("Series"))
                );
            });

        var task = new UpscaleTask { ChapterId = chapterId, UpscalerProfileId = profileId };
        await task.ProcessAsync(_provider, ct);

        // The valid prefetched input was used directly: inference read the library source path, not a
        // private snapshot, and no source snapshot was created.
        Assert.Equal(sourcePath, observedInput);
        Assert.Equal(1, validFake.DisposeCount);

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter verifiedChapter = await verify
            .Chapters.Include(c => c.Manga)
            .FirstAsync(c => c.Id == chapterId, ct);
        Assert.True(verifiedChapter.IsUpscaled);
        Assert.True(File.Exists(Path.Combine(upscaledRoot, relativePath)));
        Assert.Empty(Directory.GetFiles(upscaledRoot, ".miwu-upscale-*"));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenSourceTailRewrittenInPlaceAfterPrefetch_WithSameLengthAndTimestamps_DiscardsStalePrefetchAndRunsFullPipeline()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string name = "prefetch-source-tail-rewritten";
        string notUpscaledRoot = Path.Combine(_root, name, "not_upscaled");
        string upscaledRoot = Path.Combine(_root, name, "upscaled");
        Directory.CreateDirectory(notUpscaledRoot);
        Directory.CreateDirectory(upscaledRoot);
        const string relativePath = "Series/Chapter 1.cbz";
        string sourcePath = Path.Combine(notUpscaledRoot, relativePath);
        // A source comfortably larger than the fingerprint's 8 KiB sampled head+tail, with the
        // mutable payload in the middle so a byte inside the tail sample region can be flipped
        // without touching the head sample.
        byte[] filler = new byte[16 * 1024];
        new Random(42).NextBytes(filler);
        CreateCbz(
            sourcePath,
            ("001.jpg", new byte[] { 1, 2, 3 }),
            ("filler.bin", filler),
            ("ComicInfo.xml", ComicInfo("Series"))
        );
        Assert.True(new FileInfo(sourcePath).Length > 12 * 1024);

        (int chapterId, int profileId) = await SeedUpscaleGuardChapterAsync(
            notUpscaledRoot,
            upscaledRoot,
            relativePath,
            ct
        );

        Assert.True(
            SourceArchiveFingerprint.TryCapture(
                sourcePath,
                out SourceArchiveFingerprint? fingerprint
            )
        );

        // Replace the source in place with the same length, restoring the last-write time; the
        // in-place overwrite keeps the inode, so the creation time is preserved too. Only bytes in
        // the tail sample region differ, so the content sample hash is all the fingerprint has to
        // catch the replacement.
        byte[] bytes = await File.ReadAllBytesAsync(sourcePath, ct);
        bytes[bytes.Length - 1000] ^= 0xFF;
        await File.WriteAllBytesAsync(sourcePath, bytes, ct);
        File.SetLastWriteTimeUtc(sourcePath, fingerprint!.LastWriteTimeUtc);

        IPreprocessedInputCache preprocessedCache =
            _provider.GetRequiredService<IPreprocessedInputCache>();
        var staleFake = new FakePrivatePreprocessedInput(sourcePath, fingerprint);
        preprocessedCache.StartPrefetch(chapterId).TrySetResult(staleFake);

        string observedInput = string.Empty;
        // Model the full pipeline: the stale fallback feeds the raw private snapshot to Upscale,
        // which preprocesses it before inference. UpscalePreprocessedAsync must never see it.
        _upscaler
            .PreprocessAsync(
                Arg.Any<string>(),
                Arg.Any<UpscalerProfile>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ci =>
                Task.FromResult<IPreprocessedInput>(
                    new FakePassThroughPreprocessedInput(ci.ArgAt<string>(0))
                )
            );
        _upscaler
            .Upscale(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<UpscalerProfile>(),
                Arg.Any<IProgress<UpscaleProgress>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(async callInfo =>
            {
                observedInput = callInfo.ArgAt<string>(0);
                CreateCbz(
                    callInfo.ArgAt<string>(1),
                    ("001.webp", new byte[] { 3, 2, 1 }),
                    ("ComicInfo.xml", ComicInfo("Series"))
                );
            });

        var task = new UpscaleTask { ChapterId = chapterId, UpscalerProfileId = profileId };
        await task.ProcessAsync(_provider, ct);

        // The same-length/same-timestamp tail replacement was still detected as stale: the full
        // pipeline ran from a fresh private snapshot and the stale handle was disposed once.
        Assert.StartsWith(".miwu-upscale-", Path.GetFileName(observedInput));
        Assert.EndsWith(".source.cbz", Path.GetFileName(observedInput));
        Assert.Equal(1, staleFake.DisposeCount);
        await _upscaler
            .DidNotReceive()
            .UpscalePreprocessedAsync(
                Arg.Any<IPreprocessedInput>(),
                Arg.Any<string>(),
                Arg.Any<UpscalerProfile>(),
                Arg.Any<IProgress<UpscaleProgress>?>(),
                Arg.Any<CancellationToken>()
            );

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter verifiedChapter = await verify
            .Chapters.Include(c => c.Manga)
            .FirstAsync(c => c.Id == chapterId, ct);
        Assert.True(verifiedChapter.IsUpscaled);
        string upscaledPath = Path.Combine(upscaledRoot, relativePath);
        Assert.True(File.Exists(upscaledPath));
        using (ZipArchive archive = ZipFile.OpenRead(upscaledPath))
        {
            Assert.Equal(
                StructuralImageFixtures.WithPayload(".webp", new byte[] { 3, 2, 1 }),
                ReadRawEntry(archive, "001.webp")
            );
        }

        Assert.Empty(Directory.GetFiles(upscaledRoot, ".miwu-upscale-*"));
        await _taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<LibraryIntegrityCheckTask>());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenPublishRefusedWithUnrelatedDurableArtifacts_ThrowsRetryableIOExceptionAndPreservesThem()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string name = "refused-unrelated-durable-artifacts";
        string notUpscaledRoot = Path.Combine(_root, name, "not_upscaled");
        string upscaledRoot = Path.Combine(_root, name, "upscaled");
        Directory.CreateDirectory(notUpscaledRoot);
        Directory.CreateDirectory(upscaledRoot);
        const string relativePath = "Series/Chapter 1.cbz";
        string sourcePath = Path.Combine(notUpscaledRoot, relativePath);
        CreateCbz(
            sourcePath,
            ("001.jpg", new byte[] { 1, 2, 3 }),
            ("ComicInfo.xml", ComicInfo("Series"))
        );

        // Durable artifacts from an unrelated run/diagnosis already sit in the staging directory.
        // This run's publish produces nothing of its own, so the before/after durable-artifact
        // scan must exclude both pre-existing files and fail retryably instead of attributing
        // them to this run or handing them off to recovery.
        string unrelatedStaged = Path.Combine(upscaledRoot, ".miwu-staged-unrelated.cbz");
        string unrelatedBackup = Path.Combine(upscaledRoot, ".miwu-backup-unrelated.cbz");
        byte[] unrelatedStagedBytes = "unrelated staged artifact"u8.ToArray();
        byte[] unrelatedBackupBytes = "unrelated backup artifact"u8.ToArray();
        await File.WriteAllBytesAsync(unrelatedStaged, unrelatedStagedBytes, ct);
        await File.WriteAllBytesAsync(unrelatedBackup, unrelatedBackupBytes, ct);

        (int chapterId, int profileId) = await SeedUpscaleGuardChapterAsync(
            notUpscaledRoot,
            upscaledRoot,
            relativePath,
            ct
        );

        // The upscaler completes without producing any output: the run's staging archive does not
        // exist when it reaches the publish boundary, so the boundary refuses it.
        _upscaler
            .Upscale(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<UpscalerProfile>(),
                Arg.Any<IProgress<UpscaleProgress>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(callInfo => Task.CompletedTask);

        var task = new UpscaleTask { ChapterId = chapterId, UpscalerProfileId = profileId };
        IOException ioException = await Assert.ThrowsAsync<IOException>(() =>
            task.ProcessAsync(_provider, ct)
        );

        // The refusal went through the publish boundary and the before/after scan (the boundary's
        // reason is embedded), and the run produced no own durable artifact: fail retryably.
        Assert.Contains("retried", ioException.Message, StringComparison.Ordinal);
        Assert.Contains("does not exist", ioException.Message, StringComparison.Ordinal);

        // Both unrelated durable artifacts are preserved byte-for-byte; this run created no
        // durable artifact of its own.
        Assert.True(File.Exists(unrelatedStaged));
        Assert.Equal(unrelatedStagedBytes, await File.ReadAllBytesAsync(unrelatedStaged, ct));
        Assert.True(File.Exists(unrelatedBackup));
        Assert.Equal(unrelatedBackupBytes, await File.ReadAllBytesAsync(unrelatedBackup, ct));
        Assert.Equal(
            unrelatedStaged,
            Assert.Single(Directory.GetFiles(upscaledRoot, ".miwu-staged-*"))
        );
        Assert.Equal(
            unrelatedBackup,
            Assert.Single(Directory.GetFiles(upscaledRoot, ".miwu-backup-*"))
        );
        Assert.Empty(Directory.GetFiles(upscaledRoot, ".miwu-upscale-*"));

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter verifiedChapter = await verify
            .Chapters.Include(c => c.Manga)
            .FirstAsync(c => c.Id == chapterId, ct);
        Assert.False(verifiedChapter.IsUpscaled);

        await _taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<LibraryIntegrityCheckTask>());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenOwnDurableArtifactStagedAlongsideUnrelatedArtifact_HandsOffRecoveryAttributingOnlyOwnArtifact()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string name = "staged-own-alongside-unrelated";
        string notUpscaledRoot = Path.Combine(_root, name, "not_upscaled");
        string upscaledRoot = Path.Combine(_root, name, "upscaled");
        Directory.CreateDirectory(notUpscaledRoot);
        Directory.CreateDirectory(upscaledRoot);
        const string relativePath = "Series/Chapter 1.cbz";
        string sourcePath = Path.Combine(notUpscaledRoot, relativePath);
        string targetPath = Path.Combine(upscaledRoot, relativePath);
        string targetDirectory = Path.GetDirectoryName(targetPath)!;
        CreateCbz(
            sourcePath,
            ("001.jpg", new byte[] { 1, 2, 3 }),
            ("ComicInfo.xml", ComicInfo("Series"))
        );
        Directory.CreateDirectory(targetDirectory);

        // A pre-existing unverified destination forces PreserveAndStage, and an unrelated durable
        // staged artifact already sits beside where this run's own staged artifact will land.
        byte[] existingBytes = "existing unverified destination"u8.ToArray();
        await File.WriteAllBytesAsync(targetPath, existingBytes, ct);
        string unrelatedStaged = Path.Combine(targetDirectory, ".miwu-staged-unrelated.cbz");
        byte[] unrelatedStagedBytes = "unrelated staged artifact"u8.ToArray();
        await File.WriteAllBytesAsync(unrelatedStaged, unrelatedStagedBytes, ct);

        _upscaleTaskLogger.Messages.Clear();

        (int chapterId, int profileId) = await SeedUpscaleGuardChapterAsync(
            notUpscaledRoot,
            upscaledRoot,
            relativePath,
            ct
        );
        _upscaler
            .Upscale(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<UpscalerProfile>(),
                Arg.Any<IProgress<UpscaleProgress>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(callInfo =>
            {
                CreateCbz(
                    callInfo.ArgAt<string>(1),
                    ("001.webp", new byte[] { 3, 2, 1 }),
                    ("ComicInfo.xml", ComicInfo("Series"))
                );
                return Task.CompletedTask;
            });

        var task = new UpscaleTask { ChapterId = chapterId, UpscalerProfileId = profileId };
        await task.ProcessAsync(_provider, ct);

        // The pre-existing destination is preserved and both staged files exist: the run's own
        // new .miwu-staged-* artifact plus the unrelated pre-existing one.
        Assert.True(File.Exists(targetPath));
        Assert.Equal(existingBytes, await File.ReadAllBytesAsync(targetPath, ct));
        Assert.True(File.Exists(unrelatedStaged));
        Assert.Equal(unrelatedStagedBytes, await File.ReadAllBytesAsync(unrelatedStaged, ct));
        string ownStagedPath = Assert.Single(
            Directory.GetFiles(targetDirectory, ".miwu-staged-*"),
            file => !string.Equals(file, unrelatedStaged, StringComparison.Ordinal)
        );
        using (ZipArchive staged = ZipFile.OpenRead(ownStagedPath))
        {
            Assert.Equal(
                StructuralImageFixtures.WithPayload(".webp", new byte[] { 3, 2, 1 }),
                ReadRawEntry(staged, "001.webp")
            );
        }

        // The recovery handoff attributes only this run's own artifact: the warning names it and
        // never the unrelated one.
        string ownStagedName = Path.GetFileName(ownStagedPath);
        Assert.Contains(_upscaleTaskLogger.Messages, message =>
            message.Contains(ownStagedName, StringComparison.Ordinal)
            && message.Contains("recovery artifact", StringComparison.Ordinal)
        );
        Assert.DoesNotContain(_upscaleTaskLogger.Messages, message =>
            message.Contains(".miwu-staged-unrelated", StringComparison.Ordinal)
        );

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter verified = await verify
            .Chapters.Include(c => c.Manga)
            .FirstAsync(c => c.Id == chapterId, ct);
        Assert.False(verified.IsUpscaled);
        List<PersistedTask> checks = (await verify.PersistedTasks.AsNoTracking().ToListAsync(ct))
            .Where(t =>
                t.Data is LibraryIntegrityCheckTask check
                && check.LibraryId == verified.Manga.LibraryId
            )
            .ToList();
        Assert.Single(checks);
        Assert.Empty(Directory.GetFiles(upscaledRoot, ".miwu-upscale-*"));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenDurableArtifactScanUnreliableWithUnrelatedArtifact_ThrowsRetryableIOException()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string name = "unreliable-scan-unrelated-durable";
        string notUpscaledRoot = Path.Combine(_root, name, "not_upscaled");
        string upscaledRoot = Path.Combine(_root, name, "upscaled");
        Directory.CreateDirectory(notUpscaledRoot);
        Directory.CreateDirectory(upscaledRoot);
        const string relativePath = "Series/Chapter 1.cbz";
        string sourcePath = Path.Combine(notUpscaledRoot, relativePath);
        CreateCbz(
            sourcePath,
            ("001.jpg", new byte[] { 1, 2, 3 }),
            ("ComicInfo.xml", ComicInfo("Series"))
        );

        // An unrelated durable artifact already sits in the staging directory. The publish will
        // fail, and the durable-artifact scan must report "unreliable" rather than conclude that
        // no durable artifact exists.
        string unrelatedStaged = Path.Combine(upscaledRoot, ".miwu-staged-unrelated.cbz");
        byte[] unrelatedStagedBytes = "unrelated staged artifact"u8.ToArray();
        await File.WriteAllBytesAsync(unrelatedStaged, unrelatedStagedBytes, ct);

        (int chapterId, int profileId) = await SeedUpscaleGuardChapterAsync(
            notUpscaledRoot,
            upscaledRoot,
            relativePath,
            ct
        );

        // The upscaler completes without producing any output: the run's staging archive does not
        // exist when it reaches the publish boundary, so the boundary refuses it.
        _upscaler
            .Upscale(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<UpscalerProfile>(),
                Arg.Any<IProgress<UpscaleProgress>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(callInfo => Task.CompletedTask);

        string normalizedUpscaledRoot = Path.GetFullPath(upscaledRoot);
        LocalChapterUpscaleExecutor.EnumerateFilesForTests = directory =>
        {
            if (
                string.Equals(
                    Path.GetFullPath(directory),
                    normalizedUpscaledRoot,
                    StringComparison.Ordinal
                )
            )
            {
                throw new IOException("simulated uninspectable durable-artifact directory");
            }

            return Directory.EnumerateFiles(directory);
        };
        try
        {
            var task = new UpscaleTask { ChapterId = chapterId, UpscalerProfileId = profileId };
            IOException ioException = await Assert.ThrowsAsync<IOException>(() =>
                task.ProcessAsync(_provider, ct)
            );

            // An unreliable before/after scan must fail closed with a retryable error instead of
            // handing off to recovery over an unknown state.
            Assert.Contains("could not be examined", ioException.Message, StringComparison.Ordinal);
            Assert.Contains("retried", ioException.Message, StringComparison.Ordinal);
        }
        finally
        {
            LocalChapterUpscaleExecutor.EnumerateFilesForTests = null;
        }

        // The unrelated durable artifact is preserved and this run created no durable artifact of
        // its own.
        Assert.True(File.Exists(unrelatedStaged));
        Assert.Equal(unrelatedStagedBytes, await File.ReadAllBytesAsync(unrelatedStaged, ct));
        Assert.Empty(Directory.GetFiles(upscaledRoot, ".miwu-upscale-*"));

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter verifiedChapter = await verify
            .Chapters.Include(c => c.Manga)
            .FirstAsync(c => c.Id == chapterId, ct);
        Assert.False(verifiedChapter.IsUpscaled);

        await _taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<LibraryIntegrityCheckTask>());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task PreprocessForPrefetchAsync_WhenSourceReplacedDuringPreprocess_DisposesResultAndReturnsNull()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string notUpscaledRoot = Path.Combine(_root, "prefetch-source-replaced-during");
        string upscaledRoot = Path.Combine(_root, "prefetch-source-replaced-during-upscaled");
        Directory.CreateDirectory(notUpscaledRoot);
        Directory.CreateDirectory(upscaledRoot);
        const string relativePath = "Series/Chapter 1.cbz";
        string sourcePath = Path.Combine(notUpscaledRoot, relativePath);
        CreateCbz(
            sourcePath,
            ("001.jpg", new byte[] { 1, 2, 3 }),
            ("ComicInfo.xml", ComicInfo("Series"))
        );

        (int chapterId, int profileId) = await SeedUpscaleGuardChapterAsync(
            notUpscaledRoot,
            upscaledRoot,
            relativePath,
            ct
        );

        FakePrivatePreprocessedInput fake = new(sourcePath);
        _upscaler
            .PreprocessAsync(
                Arg.Any<string>(),
                Arg.Any<UpscalerProfile>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(callInfo =>
            {
                // The source archive is rewritten while preprocessing runs, so the fingerprint
                // captured before and after preprocessing no longer match.
                CreateCbz(
                    sourcePath,
                    ("001.jpg", new byte[] { 9, 9, 9 }),
                    ("ComicInfo.xml", ComicInfo("Series"))
                );
                return Task.FromResult<IPreprocessedInput>(fake);
            });

        var task = new UpscaleTask { ChapterId = chapterId, UpscalerProfileId = profileId };
        IPreprocessedInput? result = await task.PreprocessForPrefetchAsync(_provider, ct);

        // The source was not stable across preprocessing: the result is discarded (never cached) and
        // its handle is disposed exactly once.
        Assert.Null(result);
        Assert.Equal(1, fake.DisposeCount);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenUpscaledRootClearedWhileWaitingForHeldLibraryGateAfterInference_ThrowsRetryableIOException()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string name = "root-cleared-while-waiting-gate";
        string notUpscaledRoot = Path.Combine(_root, name, "not_upscaled");
        string upscaledRoot = Path.Combine(_root, name, "upscaled");
        Directory.CreateDirectory(notUpscaledRoot);
        Directory.CreateDirectory(upscaledRoot);
        const string relativePath = "Series/Chapter 1.cbz";
        string sourcePath = Path.Combine(notUpscaledRoot, relativePath);
        CreateCbz(
            sourcePath,
            ("001.jpg", new byte[] { 1, 2, 3 }),
            ("ComicInfo.xml", ComicInfo("Series"))
        );
        byte[] sourceBytes = await File.ReadAllBytesAsync(sourcePath, ct);
        string destinationPath = Path.Combine(upscaledRoot, relativePath);
        CreateCbz(
            destinationPath,
            ("001.webp", new byte[] { 7, 7, 7 }),
            ("ComicInfo.xml", ComicInfo("Series"))
        );
        byte[] destinationBytes = await File.ReadAllBytesAsync(destinationPath, ct);

        (int chapterId, int profileId) = await SeedUpscaleGuardChapterAsync(
            notUpscaledRoot,
            upscaledRoot,
            relativePath,
            ct
        );
        int libraryId;
        await using (ApplicationDbContext lookup = await _database.CreateContextAsync(ct))
        {
            libraryId = (
                await lookup.Libraries.FirstAsync(l => l.UpscaledLibraryPath == upscaledRoot, ct)
            ).Id;
        }

        var inferenceEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var releaseInference = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        _upscaler
            .Upscale(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<UpscalerProfile>(),
                Arg.Any<IProgress<UpscaleProgress>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(async callInfo =>
            {
                inferenceEntered.TrySetResult();
                await releaseInference.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
                CreateCbz(
                    callInfo.ArgAt<string>(1),
                    ("001.webp", new byte[] { 3, 2, 1 }),
                    ("ComicInfo.xml", ComicInfo("Series"))
                );
            });

        var task = new UpscaleTask { ChapterId = chapterId, UpscalerProfileId = profileId };
        Task processTask = task.ProcessAsync(_provider, ct);
        await inferenceEntered.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);

        // An external mutation batch holds the library gate before inference ends, so the task's
        // post-compute transaction reloads the chapter (pre-session) and then queues at the gate.
        LibraryMutationBatch heldBatch = await LibraryArchiveMutationGate.AcquireBatchAsync(
            [notUpscaledRoot, upscaledRoot],
            ct
        );
        try
        {
            releaseInference.TrySetResult();
            await LibraryArchiveMutationGate.WaitForReferencesAtLeastAsync(
                notUpscaledRoot,
                expected: 2,
                ct
            );

            // While the task waits for the gate, the library row loses its upscaled root. The
            // pre-session reload already saw the old root, so the session is acquired; the reload
            // under the held gate then finds no publish target.
            await using (ApplicationDbContext changeDb = await _database.CreateContextAsync(ct))
            {
                Library library = await changeDb.Libraries.FirstAsync(l => l.Id == libraryId, ct);
                library.UpscaledLibraryPath = null;
                await changeDb.SaveChangesAsync(ct);
            }
        }
        finally
        {
            await heldBatch.DisposeAsync();
        }

        IOException ioException = await Assert.ThrowsAsync<IOException>(async () =>
            await processTask
        );

        // No publish was attempted, so the run owns no durable recovery artifact: the task must
        // fail retryably instead of reporting success and handing nothing to integrity recovery.
        Assert.Contains("retried", ioException.Message, StringComparison.Ordinal);
        Assert.Contains(
            "No publish was attempted, so no durable recovery artifact exists",
            ioException.Message,
            StringComparison.Ordinal
        );
        Assert.Contains(
            "no current upscaled path or library root",
            ioException.Message,
            StringComparison.Ordinal
        );
        // Pins the inner under-gate branch rather than the outer pre-session check.
        Assert.Contains(
            "could not be published after waiting for the library mutation gate",
            ioException.Message,
            StringComparison.Ordinal
        );

        // The pre-existing destination and the original survive byte-for-byte, no run-private or
        // durable safety artifact is left behind, and the chapter is not marked upscaled.
        Assert.Equal(destinationBytes, await File.ReadAllBytesAsync(destinationPath, ct));
        Assert.Equal(sourceBytes, await File.ReadAllBytesAsync(sourcePath, ct));
        Assert.Empty(Directory.GetFiles(upscaledRoot, ".miwu-upscale-*"));
        Assert.Empty(Directory.GetFiles(upscaledRoot, TempSiblingPath.StagedSafetyPrefix + "*"));
        Assert.Empty(Directory.GetFiles(upscaledRoot, TempSiblingPath.BackupSafetyPrefix + "*"));

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter verifiedChapter = await verify
            .Chapters.Include(c => c.Manga)
            .FirstAsync(c => c.Id == chapterId, ct);
        Assert.False(verifiedChapter.IsUpscaled);

        await _taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<LibraryIntegrityCheckTask>());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenDifferingDestinationAppearsDuringInferenceAndClassifierReadThrows_ThrowsRetryableIOException()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string name = "classifier-db-fault";
        string notUpscaledRoot = Path.Combine(_root, name, "not_upscaled");
        string upscaledRoot = Path.Combine(_root, name, "upscaled");
        Directory.CreateDirectory(notUpscaledRoot);
        Directory.CreateDirectory(upscaledRoot);
        const string relativePath = "Series/Chapter 1.cbz";
        string sourcePath = Path.Combine(notUpscaledRoot, relativePath);
        CreateCbz(
            sourcePath,
            ("001.jpg", new byte[] { 1, 2, 3 }),
            ("ComicInfo.xml", ComicInfo("Series"))
        );
        byte[] sourceBytes = await File.ReadAllBytesAsync(sourcePath, ct);
        string destinationPath = Path.Combine(upscaledRoot, relativePath);

        (int chapterId, int profileId) = await SeedUpscaleGuardChapterAsync(
            notUpscaledRoot,
            upscaledRoot,
            relativePath,
            ct
        );

        var inferenceEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var releaseInference = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        _upscaler
            .Upscale(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<UpscalerProfile>(),
                Arg.Any<IProgress<UpscaleProgress>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(async callInfo =>
            {
                // A differing destination appears after the task's pre-inference destination check
                // ran (it did not exist then), so the publish boundary must classify it.
                CreateCbz(
                    destinationPath,
                    ("001.webp", new byte[] { 7, 7, 7 }),
                    ("ComicInfo.xml", ComicInfo("Series"))
                );
                inferenceEntered.TrySetResult();
                await releaseInference.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
                CreateCbz(
                    callInfo.ArgAt<string>(1),
                    ("001.webp", new byte[] { 3, 2, 1 }),
                    ("ComicInfo.xml", ComicInfo("Series"))
                );
            });

        var task = new UpscaleTask { ChapterId = chapterId, UpscalerProfileId = profileId };
        Task processTask = task.ProcessAsync(_provider, ct);
        await inferenceEntered.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
        byte[] existingDestinationBytes = await File.ReadAllBytesAsync(destinationPath, ct);

        // Hold the publish boundary at its chapter write gate (taken immediately before the
        // existing-target classifier runs), then arm the database fault so the classifier's own
        // chapter reload is the read that throws.
        IDisposable chapterGateHold = await ChapterArchiveWriteGate.AcquireAsync(
            [destinationPath],
            ct
        );
        try
        {
            releaseInference.TrySetResult();
            await ChapterArchiveWriteGate.WaitForReferencesAtLeastAsync(
                [destinationPath],
                expected: 2,
                ct
            );
            _classifierDbFault.Arm();
        }
        finally
        {
            chapterGateHold.Dispose();
        }

        IOException ioException;
        try
        {
            ioException = await Assert.ThrowsAsync<IOException>(async () => await processTask);
        }
        finally
        {
            _classifierDbFault.Disarm();
        }

        // The boundary returned Refused with no recovery path (the classifier threw before any
        // durable artifact existed) and the task must fail retryably instead of handing off to
        // integrity recovery: the boundary's classifier reason is embedded in the retry error.
        Assert.Contains("retried", ioException.Message, StringComparison.Ordinal);
        Assert.Contains("could not be classified", ioException.Message, StringComparison.Ordinal);
        Assert.Contains(
            "simulated classifier database read failure",
            ioException.Message,
            StringComparison.Ordinal
        );

        // The differing destination and the original survive byte-for-byte, no run-private or
        // durable safety artifact is left behind, and the chapter is not marked upscaled.
        Assert.Equal(existingDestinationBytes, await File.ReadAllBytesAsync(destinationPath, ct));
        Assert.Equal(sourceBytes, await File.ReadAllBytesAsync(sourcePath, ct));
        Assert.Empty(Directory.GetFiles(upscaledRoot, ".miwu-upscale-*"));
        string destinationDirectory = Path.GetDirectoryName(destinationPath)!;
        Assert.Empty(
            Directory.GetFiles(destinationDirectory, TempSiblingPath.StagedSafetyPrefix + "*")
        );
        Assert.Empty(
            Directory.GetFiles(destinationDirectory, TempSiblingPath.BackupSafetyPrefix + "*")
        );

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter verifiedChapter = await verify
            .Chapters.Include(c => c.Manga)
            .FirstAsync(c => c.Id == chapterId, ct);
        Assert.False(verifiedChapter.IsUpscaled);

        await _taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<LibraryIntegrityCheckTask>());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenUpscaledRootChangesOnEveryGateWait_ThrowsRetryableIOExceptionAfterMaxAttempts()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string name = "root-changes-every-attempt";
        string notUpscaledRoot = Path.Combine(_root, name, "not_upscaled");
        string root0 = Path.Combine(_root, name, "upscaled_0");
        string root1 = Path.Combine(_root, name, "upscaled_1");
        string root2 = Path.Combine(_root, name, "upscaled_2");
        string root3 = Path.Combine(_root, name, "upscaled_3");
        string root4 = Path.Combine(_root, name, "upscaled_4");
        string[] roots = [root0, root1, root2, root3, root4];
        Directory.CreateDirectory(notUpscaledRoot);
        foreach (string root in roots)
        {
            Directory.CreateDirectory(root);
        }

        const string relativePath = "Series/Chapter 1.cbz";
        string sourcePath = Path.Combine(notUpscaledRoot, relativePath);
        CreateCbz(
            sourcePath,
            ("001.jpg", new byte[] { 1, 2, 3 }),
            ("ComicInfo.xml", ComicInfo("Series"))
        );
        byte[] sourceBytes = await File.ReadAllBytesAsync(sourcePath, ct);

        (int chapterId, int profileId) = await SeedUpscaleGuardChapterAsync(
            notUpscaledRoot,
            root0,
            relativePath,
            ct
        );
        int libraryId;
        await using (ApplicationDbContext lookup = await _database.CreateContextAsync(ct))
        {
            libraryId = (
                await lookup.Libraries.FirstAsync(l => l.UpscaledLibraryPath == root0, ct)
            ).Id;
        }

        var inferenceEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var releaseInference = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        _upscaler
            .Upscale(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<UpscalerProfile>(),
                Arg.Any<IProgress<UpscaleProgress>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(async callInfo =>
            {
                inferenceEntered.TrySetResult();
                await releaseInference.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
                CreateCbz(
                    callInfo.ArgAt<string>(1),
                    ("001.webp", new byte[] { 3, 2, 1 }),
                    ("ComicInfo.xml", ComicInfo("Series"))
                );
            });

        var task = new UpscaleTask { ChapterId = chapterId, UpscalerProfileId = profileId };
        Task processTask = task.ProcessAsync(_provider, ct);
        await inferenceEntered.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);

        // Hold the upscaled root the task will need for its first post-compute attempt, then
        // change the library root while it waits for the gate. Repeating that for every attempt
        // keeps each session's batch from covering the roots required after the under-gate reload.
        LibraryMutationBatch? held = await LibraryArchiveMutationGate.AcquireBatchAsync(
            [root0],
            ct
        );
        try
        {
            releaseInference.TrySetResult();
            for (int attempt = 0; attempt < 4; attempt++)
            {
                await LibraryArchiveMutationGate.WaitForReferencesAtLeastAsync(
                    roots[attempt],
                    expected: 2,
                    ct
                );
                LibraryMutationBatch? next =
                    attempt < 3
                        ? await LibraryArchiveMutationGate.AcquireBatchAsync(
                            [roots[attempt + 1]],
                            ct
                        )
                        : null;
                await using (ApplicationDbContext changeDb = await _database.CreateContextAsync(ct))
                {
                    Library library = await changeDb.Libraries.FirstAsync(
                        l => l.Id == libraryId,
                        ct
                    );
                    library.UpscaledLibraryPath = roots[attempt + 1];
                    await changeDb.SaveChangesAsync(ct);
                }

                await held!.DisposeAsync();
                held = next;
            }
        }
        finally
        {
            if (held is not null)
            {
                await held.DisposeAsync();
            }
        }

        IOException ioException = await Assert.ThrowsAsync<IOException>(async () =>
            await processTask
        );

        // Every attempt's session batch was invalidated by a root change, so the bounded retry
        // expires and the task fails retryably — no publish was attempted and no durable artifact
        // exists to hand off to integrity recovery.
        Assert.Contains("retried", ioException.Message, StringComparison.Ordinal);
        Assert.Contains(
            "kept changing while waiting for the library mutation gate",
            ioException.Message,
            StringComparison.Ordinal
        );
        Assert.Contains(
            "No publish was attempted, so no durable recovery artifact exists",
            ioException.Message,
            StringComparison.Ordinal
        );

        // The original survives, no destination was written, no run-private or durable safety
        // artifact is left behind, and the chapter is not marked upscaled.
        Assert.Equal(sourceBytes, await File.ReadAllBytesAsync(sourcePath, ct));
        foreach (string root in roots)
        {
            Assert.Empty(Directory.GetFiles(root, ".miwu-upscale-*"));
            Assert.Empty(Directory.GetFiles(root, TempSiblingPath.StagedSafetyPrefix + "*"));
            Assert.Empty(Directory.GetFiles(root, TempSiblingPath.BackupSafetyPrefix + "*"));
            Assert.False(File.Exists(Path.Combine(root, relativePath)));
        }

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter verifiedChapter = await verify
            .Chapters.Include(c => c.Manga)
            .FirstAsync(c => c.Id == chapterId, ct);
        Assert.False(verifiedChapter.IsUpscaled);

        await _taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<LibraryIntegrityCheckTask>());
    }

    /// <summary>
    ///     Fault injection for the task's DI-resolved <see cref="ApplicationDbContext" />: while
    ///     armed, the next database read throws, simulating a database failure inside the publish
    ///     boundary's existing-target classifier. Test-owned contexts are created directly from the
    ///     database helper and never carry this interceptor.
    /// </summary>
    private sealed class ClassifierDbFaultInterceptor : DbCommandInterceptor
    {
        private int _armed;

        public void Arm() => Volatile.Write(ref _armed, 1);

        public void Disarm() => Volatile.Write(ref _armed, 0);

        private void ThrowIfArmed()
        {
            if (Volatile.Read(ref _armed) == 1)
            {
                throw new InvalidOperationException("simulated classifier database read failure");
            }
        }

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result
        )
        {
            ThrowIfArmed();
            return base.ReaderExecuting(command, eventData, result);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            ThrowIfArmed();
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private abstract class FakeRecordingPreprocessedInput(string inputPath) : IPreprocessedInput
    {
        public string InputPath { get; } = inputPath;

        public IReadOnlyDictionary<string, PreprocessedPageMetadata>? PageMetadata { get; init; }

        public bool Disposed => DisposeCount > 0;

        public int DisposeCount { get; private set; }

        public void Dispose() => DisposeCount++;
    }

    private sealed class FakePassThroughPreprocessedInput(string inputPath)
        : FakeRecordingPreprocessedInput(inputPath) { }

    private sealed class FakePrivatePreprocessedInput(
        string inputPath,
        SourceArchiveFingerprint? fingerprint = null
    ) : FakeRecordingPreprocessedInput(inputPath), IPrivatePreprocessedInput
    {
        public SourceArchiveFingerprint? SourceFingerprint { get; } = fingerprint;
    }

    private sealed class RecordingUpscaleTaskLogger : ILogger<UpscaleTask>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        ) => Messages.Add(formatter(state, exception));
    }

    private async Task<(int ChapterId, int ProfileId)> SeedUpscaleGuardChapterAsync(
        string notUpscaledRoot,
        string? upscaledRoot,
        string relativePath,
        CancellationToken cancellationToken
    )
    {
        await using ApplicationDbContext seed = await _database.CreateContextAsync(
            cancellationToken
        );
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
            PrimaryTitle = "Series",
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
        await seed.SaveChangesAsync(cancellationToken);
        return (chapter.Id, profile.Id);
    }

    private async Task SimulateRenameDbAndOriginalAsync(
        int mangaId,
        string newTitle,
        CancellationToken cancellationToken
    )
    {
        await using ApplicationDbContext renameDb = await _database.CreateContextAsync(
            cancellationToken
        );
        Manga mangaToRename = await renameDb
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .FirstAsync(m => m.Id == mangaId, cancellationToken);
        Chapter chapter = mangaToRename.Chapters.First();
        Library library = mangaToRename.Library!;
        string newRelative = ChapterArchivePath.Relative(newTitle, chapter.FileName);
        string oldSource = Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath);
        string newSource = Path.Combine(library.NotUpscaledLibraryPath, newRelative);
        if (File.Exists(oldSource))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(newSource)!);
            File.Move(oldSource, newSource);
        }

        // Deliberately update only the row and the original archive: the upscaled output is still
        // at the old title path when reconciliation resumes.
        chapter.RelativePath = newRelative;
        mangaToRename.PrimaryTitle = newTitle;
        await renameDb.SaveChangesAsync(cancellationToken);
    }

    private async Task RenameMangaAsync(int mangaId, CancellationToken cancellationToken)
    {
        // Simulate a rename that commits its database row and original archive move in another
        // context while the upscaler holds the library mutation gate for its staging write. The
        // upscaled output is still at the old title path when reconciliation resumes.
        await using ApplicationDbContext renameDb = await _database.CreateContextAsync(
            cancellationToken
        );
        Manga mangaToRename = await renameDb
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .FirstAsync(m => m.Id == mangaId, cancellationToken);
        Chapter chapter = mangaToRename.Chapters.First();
        Library library = mangaToRename.Library!;
        const string newTitle = "New Title";
        string oldRelative = chapter.RelativePath;
        string newRelative = ChapterArchivePath.Relative(newTitle, chapter.FileName);
        string oldSource = Path.Combine(library.NotUpscaledLibraryPath, oldRelative);
        string newSource = Path.Combine(library.NotUpscaledLibraryPath, newRelative);
        if (File.Exists(oldSource))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(newSource)!);
            File.Move(oldSource, newSource);
        }

        if (!string.IsNullOrWhiteSpace(library.UpscaledLibraryPath))
        {
            string oldUpscaled = Path.Combine(library.UpscaledLibraryPath, oldRelative);
            string newUpscaled = Path.Combine(library.UpscaledLibraryPath, newRelative);
            if (File.Exists(oldUpscaled))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(newUpscaled)!);
                File.Move(oldUpscaled, newUpscaled);
            }
        }

        chapter.RelativePath = newRelative;
        mangaToRename.PrimaryTitle = newTitle;
        await renameDb.SaveChangesAsync(cancellationToken);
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
            if (IsWrappedImageEntry(name))
            {
                entryStream.Write(
                    StructuralImageFixtures.WithPayload(Path.GetExtension(name), content)
                );
            }
            else
            {
                entryStream.Write(content);
            }
        }
    }

    private static bool IsWrappedImageEntry(string name) =>
        Path.GetExtension(name).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".webp";

    // Fixture-written pages (original/adopted/backup content) must still carry the structural
    // wrapper with its payload marker; a raw byte comparison would silently accept a dropped wrapper.
    private static byte[] ReadFixturePayload(ZipArchive archive, string name) =>
        StructuralImageFixtures.ExtractPayload(ReadRawEntry(archive, name));

    // Pages produced by the fake upscaler are expected byte-for-byte, wrapper included.
    private static byte[] ReadRawEntry(ZipArchive archive, string name)
    {
        using Stream stream = archive.GetEntry(name)!.Open();
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }
}
