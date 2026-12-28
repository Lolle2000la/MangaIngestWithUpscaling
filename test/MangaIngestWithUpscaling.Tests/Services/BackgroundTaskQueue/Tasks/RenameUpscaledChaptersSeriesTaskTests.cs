using System.Data.Common;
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
using MangaIngestWithUpscaling.Services.MangaManagement;
using MangaIngestWithUpscaling.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using MudBlazor;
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
        // RenameUpscaledChaptersSeriesTask.ProcessAsync resolves the marker query through
        // GetRequiredService, so the fixture must register the in-memory marker service
        // (mirrors ServiceRegistration).
        services.AddSingleton<DeletionMarkerService>();
        services.AddSingleton<IDeletionMarkerManager>(sp =>
            sp.GetRequiredService<DeletionMarkerService>()
        );
        services.AddSingleton<IDeletionMarkerQuery>(sp =>
            sp.GetRequiredService<DeletionMarkerService>()
        );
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
                    Arg.Any<string>(),
                    Arg.Any<OriginalArchiveIndex>(),
                    Arg.Any<LibraryMutationBatch>()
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
                    Arg.Any<string>(),
                    Arg.Any<OriginalArchiveIndex>(),
                    Arg.Any<LibraryMutationBatch>()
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

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ProcessAsync_WhenUpscaledRootIsUnavailable_RefusesWithoutMovingOrApplyingTitle()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string notUpscaledRoot = Directory
            .CreateTempSubdirectory("rename-unavailable-original-")
            .FullName;
        string missingUpscaledRoot = Path.Combine(
            Path.GetTempPath(),
            "rename-missing-upscaled-" + Guid.NewGuid().ToString("N")
        );
        try
        {
            const string relativePath = "Series/Chapter 1.cbz";
            string sourcePath = Path.Combine(notUpscaledRoot, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
            byte[] originalBytes = [1, 2, 3, 4];
            await File.WriteAllBytesAsync(sourcePath, originalBytes, ct);
            int chapterId = await SeedChapterAsync(
                notUpscaledRoot,
                missingUpscaledRoot,
                relativePath,
                ct
            );

            var task = new RenameUpscaledChaptersSeriesTask(chapterId, sourcePath, "New Title");

            InvalidOperationException exception =
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    task.ProcessAsync(_provider, ct)
                );

            Assert.Contains("unavailable", exception.Message);
            Assert.Equal(originalBytes, await File.ReadAllBytesAsync(sourcePath, ct));
            await _metadataChanger
                .DidNotReceive()
                .ApplyMangaTitleToUpscaledAsync(
                    Arg.Any<Chapter>(),
                    Arg.Any<string>(),
                    Arg.Any<string>(),
                    Arg.Any<OriginalArchiveIndex>(),
                    Arg.Any<LibraryMutationBatch>()
                );
        }
        finally
        {
            Directory.Delete(notUpscaledRoot, recursive: true);
            if (Directory.Exists(missingUpscaledRoot))
            {
                Directory.Delete(missingUpscaledRoot, recursive: true);
            }
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ProcessAsync_WhenUpscaledPathIsCrossChapterOriginalSymlink_RefusesWithoutApplyingTitle()
    {
        Assert.SkipWhen(
            OperatingSystem.IsWindows(),
            "Symbolic links require elevated privileges on Windows."
        );

        CancellationToken ct = TestContext.Current.CancellationToken;
        string notUpscaledRoot = Directory
            .CreateTempSubdirectory("rename-cross-original-")
            .FullName;
        string upscaledRoot = Directory.CreateTempSubdirectory("rename-cross-upscaled-").FullName;
        string? upscaledPath = null;
        try
        {
            const string relativePath = "Series/Chapter 1.cbz";
            const string otherRelative = "Series/Other.cbz";
            string otherOriginalPath = Path.Combine(notUpscaledRoot, otherRelative);
            upscaledPath = Path.Combine(upscaledRoot, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(otherOriginalPath)!);
            Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);
            byte[] otherBytes = [9, 8, 7, 6];
            await File.WriteAllBytesAsync(otherOriginalPath, otherBytes, ct);
            bool linked = true;
            try
            {
                File.CreateSymbolicLink(upscaledPath, otherOriginalPath);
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

            int chapterId;
            await using (ApplicationDbContext seed = await _database.CreateContextAsync(ct))
            {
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
                    FileName = "Chapter 1.cbz",
                    RelativePath = relativePath,
                    IsUpscaled = true,
                };
                var otherChapter = new Chapter
                {
                    Manga = manga,
                    FileName = "Other.cbz",
                    RelativePath = otherRelative,
                };
                manga.Chapters.Add(chapter);
                manga.Chapters.Add(otherChapter);
                library.MangaSeries.Add(manga);
                seed.Libraries.Add(library);
                await seed.SaveChangesAsync(ct);
                chapterId = chapter.Id;
            }

            var task = new RenameUpscaledChaptersSeriesTask(chapterId, upscaledPath, "New Title");

            InvalidOperationException exception =
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    task.ProcessAsync(_provider, ct)
                );

            Assert.Contains("original archive protection", exception.Message);
            Assert.Equal(otherBytes, await File.ReadAllBytesAsync(otherOriginalPath, ct));
            Assert.NotNull(new FileInfo(upscaledPath).LinkTarget);
            await _metadataChanger
                .DidNotReceive()
                .ApplyMangaTitleToUpscaledAsync(
                    Arg.Any<Chapter>(),
                    Arg.Any<string>(),
                    Arg.Any<string>(),
                    Arg.Any<OriginalArchiveIndex>(),
                    Arg.Any<LibraryMutationBatch>()
                );
        }
        finally
        {
            if (upscaledPath is not null && File.Exists(upscaledPath))
            {
                File.Delete(upscaledPath);
            }

            Directory.Delete(notUpscaledRoot, recursive: true);
            Directory.Delete(upscaledRoot, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ProcessAsync_AfterLibraryMoveWithUpscaledArchiveInOldLibrary_RelocatesArchiveAndUpdatesSeries()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string tempRoot = Directory.CreateTempSubdirectory("rename-mover-flow-").FullName;
        try
        {
            var sourceLibrary = new Library
            {
                Name = "Source Library",
                NotUpscaledLibraryPath = Path.Combine(tempRoot, "source_not_upscaled"),
                UpscaledLibraryPath = Path.Combine(tempRoot, "source_upscaled"),
            };
            var targetLibrary = new Library
            {
                Name = "Target Library",
                NotUpscaledLibraryPath = Path.Combine(tempRoot, "target_not_upscaled"),
                UpscaledLibraryPath = Path.Combine(tempRoot, "target_upscaled"),
            };
            Directory.CreateDirectory(sourceLibrary.NotUpscaledLibraryPath);
            Directory.CreateDirectory(sourceLibrary.UpscaledLibraryPath!);
            Directory.CreateDirectory(targetLibrary.NotUpscaledLibraryPath);
            Directory.CreateDirectory(targetLibrary.UpscaledLibraryPath!);

            int chapterId;
            int sourceLibraryId;
            await using (ApplicationDbContext seed = await _database.CreateContextAsync(ct))
            {
                var manga = new Manga { PrimaryTitle = "Series Title", Library = sourceLibrary };
                var chapter = new Chapter
                {
                    Manga = manga,
                    FileName = "Chapter 1.cbz",
                    RelativePath = ChapterArchivePath.Relative("Series Title", "Chapter 1.cbz"),
                    IsUpscaled = true,
                };
                manga.Chapters.Add(chapter);
                sourceLibrary.MangaSeries.Add(manga);
                seed.Libraries.AddRange(sourceLibrary, targetLibrary);
                await seed.SaveChangesAsync(ct);
                chapterId = chapter.Id;
                sourceLibraryId = sourceLibrary.Id;
            }

            string relativePath = ChapterArchivePath.Relative("Series Title", "Chapter 1.cbz");
            string sourceOriginalPath = Path.Combine(
                sourceLibrary.NotUpscaledLibraryPath,
                relativePath
            );
            Directory.CreateDirectory(Path.GetDirectoryName(sourceOriginalPath)!);
            await File.WriteAllTextAsync(sourceOriginalPath, "original-content", ct);
            string sourceUpscaledPath = Path.Combine(
                sourceLibrary.UpscaledLibraryPath!,
                relativePath
            );
            CreateCbz(
                sourceUpscaledPath,
                ["001.png"],
                ComicInfoXml("Wrong Series", "Chapter 1", "1")
            );
            string expectedOriginalPath = Path.Combine(
                targetLibrary.NotUpscaledLibraryPath,
                relativePath
            );
            string expectedUpscaledPath = Path.Combine(
                targetLibrary.UpscaledLibraryPath!,
                relativePath
            );

            var taskQueue = Substitute.For<ITaskQueue>();
            var enqueued = new List<RenameUpscaledChaptersSeriesTask>();
            taskQueue
                .When(q => q.EnqueueAsync(Arg.Any<RenameUpscaledChaptersSeriesTask>()))
                .Do(call => enqueued.Add(call.Arg<RenameUpscaledChaptersSeriesTask>()));

            await using (ApplicationDbContext moverContext = await _database.CreateContextAsync(ct))
            {
                Manga moverManga = await moverContext
                    .MangaSeries.Include(m => m.Library)
                    .Include(m => m.Chapters)
                    .FirstAsync(m => m.Chapters.Any(c => c.Id == chapterId), ct);
                Library moverTargetLibrary = await moverContext.Libraries.FirstAsync(
                    l => l.Id != sourceLibraryId && l.Name == "Target Library",
                    ct
                );
                var mover = new MangaLibraryMover(
                    Substitute.For<ILogger<MangaLibraryMover>>(),
                    moverContext,
                    taskQueue,
                    new GenericFileSystem(),
                    TestSchedulerFactory.CreateSubstitute()
                );

                await mover.MoveMangaAsync(moverManga, moverTargetLibrary, ct);
            }

            RenameUpscaledChaptersSeriesTask task = Assert.Single(enqueued);
            Assert.Equal(chapterId, task.ChapterId);
            Assert.Equal(sourceUpscaledPath, task.ChapterFullPath);

            var realMetadataHandling = new MetadataHandlingService(
                Substitute.For<ILogger<MetadataHandlingService>>(),
                new GenericFileSystem()
            );
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddDbContext<ApplicationDbContext>(options => _database.Configure(options));
            services.AddSingleton<IFileSystem>(new GenericFileSystem());
            services.AddSingleton<IMetadataHandlingService>(realMetadataHandling);
            services.AddSingleton(
                Substitute.For<IStringLocalizer<RenameUpscaledChaptersSeriesTask>>()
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
            // Same marker registration as the fixture provider: the task resolves the query
            // through GetRequiredService before doing any work.
            services.AddSingleton<DeletionMarkerService>();
            services.AddSingleton<IDeletionMarkerManager>(sp =>
                sp.GetRequiredService<DeletionMarkerService>()
            );
            services.AddSingleton<IDeletionMarkerQuery>(sp =>
                sp.GetRequiredService<DeletionMarkerService>()
            );
            await using ServiceProvider provider = services.BuildServiceProvider();

            await task.ProcessAsync(provider, ct);

            Assert.False(File.Exists(sourceUpscaledPath));
            Assert.True(File.Exists(expectedUpscaledPath));
            Assert.False(File.Exists(sourceOriginalPath));
            Assert.True(File.Exists(expectedOriginalPath));
            ComicInfoReadResult metadata = await realMetadataHandling.ReadComicInfoAsync(
                expectedUpscaledPath
            );
            Assert.True(metadata.HasComicInfo);
            Assert.Equal("Series Title", metadata.Metadata.Series);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ProcessAsync_WhenOldLibraryUpscaledPathIsCrossChapterOriginalSymlink_RefusesWithoutApplyingTitle()
    {
        Assert.SkipWhen(
            OperatingSystem.IsWindows(),
            "Symbolic links require elevated privileges on Windows."
        );

        CancellationToken ct = TestContext.Current.CancellationToken;
        string tempRoot = Directory.CreateTempSubdirectory("rename-old-symlink-").FullName;
        try
        {
            string oldNotUpscaledRoot = Path.Combine(tempRoot, "old_not_upscaled");
            string oldUpscaledRoot = Path.Combine(tempRoot, "old_upscaled");
            string newNotUpscaledRoot = Path.Combine(tempRoot, "new_not_upscaled");
            string newUpscaledRoot = Path.Combine(tempRoot, "new_upscaled");
            foreach (
                string root in new[]
                {
                    oldNotUpscaledRoot,
                    oldUpscaledRoot,
                    newNotUpscaledRoot,
                    newUpscaledRoot,
                }
            )
            {
                Directory.CreateDirectory(root);
            }

            const string relativePath = "Series Title/Chapter 1.cbz";
            string otherOriginalPath = Path.Combine(oldNotUpscaledRoot, "Other/Other.cbz");
            Directory.CreateDirectory(Path.GetDirectoryName(otherOriginalPath)!);
            byte[] otherBytes = [9, 8, 7, 6];
            await File.WriteAllBytesAsync(otherOriginalPath, otherBytes, ct);

            string upscaledPath = Path.Combine(oldUpscaledRoot, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);
            bool linked = true;
            try
            {
                File.CreateSymbolicLink(upscaledPath, otherOriginalPath);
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

            int chapterId;
            await using (ApplicationDbContext seed = await _database.CreateContextAsync(ct))
            {
                var oldLibrary = new Library
                {
                    Name = "Old Library",
                    NotUpscaledLibraryPath = oldNotUpscaledRoot,
                    UpscaledLibraryPath = oldUpscaledRoot,
                };
                var newLibrary = new Library
                {
                    Name = "New Library",
                    NotUpscaledLibraryPath = newNotUpscaledRoot,
                    UpscaledLibraryPath = newUpscaledRoot,
                };
                var otherManga = new Manga { PrimaryTitle = "Other Series", Library = oldLibrary };
                var otherChapter = new Chapter
                {
                    Manga = otherManga,
                    FileName = "Other.cbz",
                    RelativePath = "Other/Other.cbz",
                };
                otherManga.Chapters.Add(otherChapter);
                var movedManga = new Manga { PrimaryTitle = "Series Title", Library = newLibrary };
                var movedChapter = new Chapter
                {
                    Manga = movedManga,
                    FileName = "Chapter 1.cbz",
                    RelativePath = relativePath,
                    IsUpscaled = true,
                };
                movedManga.Chapters.Add(movedChapter);
                oldLibrary.MangaSeries.Add(otherManga);
                newLibrary.MangaSeries.Add(movedManga);
                seed.Libraries.AddRange(oldLibrary, newLibrary);
                await seed.SaveChangesAsync(ct);
                chapterId = movedChapter.Id;
            }

            var task = new RenameUpscaledChaptersSeriesTask(
                chapterId,
                upscaledPath,
                "Series Title"
            );

            InvalidOperationException exception =
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    task.ProcessAsync(_provider, ct)
                );

            Assert.Contains("original archive protection", exception.Message);
            Assert.Equal(otherBytes, await File.ReadAllBytesAsync(otherOriginalPath, ct));
            Assert.NotNull(new FileInfo(upscaledPath).LinkTarget);
            await _metadataChanger
                .DidNotReceive()
                .ApplyMangaTitleToUpscaledAsync(
                    Arg.Any<Chapter>(),
                    Arg.Any<string>(),
                    Arg.Any<string>(),
                    Arg.Any<OriginalArchiveIndex>(),
                    Arg.Any<LibraryMutationBatch>()
                );
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenMultipleUpscaledChaptersNeedCanonicalRelocation_LoadsLibraryIndexOncePerOperation()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string tempRoot = Directory.CreateTempSubdirectory("rename-load-count-").FullName;
        try
        {
            const string title = "New Title";
            const string oldTitle = "Old Title";
            string notUpscaledRoot = Path.Combine(tempRoot, "not_upscaled");
            string upscaledRoot = Path.Combine(tempRoot, "upscaled");
            Directory.CreateDirectory(notUpscaledRoot);
            Directory.CreateDirectory(upscaledRoot);
            string[] chapterFiles = ["Chapter 1.cbz", "Chapter 2.cbz", "Chapter 3.cbz"];
            var seededChapters = new List<(int ChapterId, string FileName)>();

            await using (ApplicationDbContext seed = await _database.CreateContextAsync(ct))
            {
                var library = new Library
                {
                    Name = "Library",
                    NotUpscaledLibraryPath = notUpscaledRoot,
                    UpscaledLibraryPath = upscaledRoot,
                };
                var manga = new Manga { PrimaryTitle = title, Library = library };
                foreach (string fileName in chapterFiles)
                {
                    var chapter = new Chapter
                    {
                        Manga = manga,
                        FileName = fileName,
                        RelativePath = ChapterArchivePath.Relative(title, fileName),
                        IsUpscaled = true,
                    };
                    manga.Chapters.Add(chapter);
                }

                library.MangaSeries.Add(manga);
                seed.Libraries.Add(library);
                await seed.SaveChangesAsync(ct);
                seededChapters.AddRange(manga.Chapters.Select(c => (c.Id, c.FileName)));
            }

            var chapterLocations =
                new List<(int ChapterId, string FileName, string OldUpscaledPath)>();
            foreach ((int chapterId, string fileName) in seededChapters)
            {
                string originalPath = Path.Combine(
                    notUpscaledRoot,
                    ChapterArchivePath.Relative(title, fileName)
                );
                Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
                await File.WriteAllTextAsync(originalPath, "original bytes", ct);
                string oldUpscaledPath = Path.Combine(
                    upscaledRoot,
                    ChapterArchivePath.Relative(oldTitle, fileName)
                );
                CreateCbz(
                    oldUpscaledPath,
                    ["001.png"],
                    ComicInfoXml(oldTitle, Path.GetFileNameWithoutExtension(fileName), "1")
                );
                chapterLocations.Add((chapterId, fileName, oldUpscaledPath));
            }

            var counter = new IndexChapterProjectionCounterInterceptor();
            var realMetadataHandling = new MetadataHandlingService(
                Substitute.For<ILogger<MetadataHandlingService>>(),
                new GenericFileSystem()
            );
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddDbContext<ApplicationDbContext>(options =>
            {
                _database.Configure(options);
                options.AddInterceptors(counter);
            });
            services.AddSingleton<IFileSystem>(new GenericFileSystem());
            services.AddSingleton<IMetadataHandlingService>(realMetadataHandling);
            services.AddSingleton(
                Substitute.For<IStringLocalizer<RenameUpscaledChaptersSeriesTask>>()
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
            // Same marker registration as the fixture provider: the task resolves the query
            // through GetRequiredService before doing any work.
            services.AddSingleton<DeletionMarkerService>();
            services.AddSingleton<IDeletionMarkerManager>(sp =>
                sp.GetRequiredService<DeletionMarkerService>()
            );
            services.AddSingleton<IDeletionMarkerQuery>(sp =>
                sp.GetRequiredService<DeletionMarkerService>()
            );
            await using ServiceProvider provider = services.BuildServiceProvider();

            foreach ((int chapterId, string fileName, string oldUpscaledPath) in chapterLocations)
            {
                counter.Reset();
                var task = new RenameUpscaledChaptersSeriesTask(chapterId, oldUpscaledPath, title);

                await task.ProcessAsync(provider, ct);

                // One versioned original-archive index load serves both the pre-flight session and
                // the Apply relocation session; the supplied validated snapshot is reused instead
                // of reloading the library index per session.
                Assert.Equal(1, counter.Count);
                string expectedUpscaledPath = Path.Combine(
                    upscaledRoot,
                    ChapterArchivePath.Relative(title, fileName)
                );
                Assert.True(File.Exists(expectedUpscaledPath));
                Assert.False(File.Exists(oldUpscaledPath));
            }
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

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

    private sealed class IndexChapterProjectionCounterInterceptor : DbCommandInterceptor
    {
        private int _count;

        public int Count => Volatile.Read(ref _count);

        public void Reset() => Interlocked.Exchange(ref _count, 0);

        public override ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            DbDataReader result,
            CancellationToken cancellationToken = default
        )
        {
            CountIfChapterIndexProjection(command);
            return ValueTask.FromResult(result);
        }

        public override DbDataReader ReaderExecuted(
            DbCommand command,
            CommandExecutedEventData eventData,
            DbDataReader result
        )
        {
            CountIfChapterIndexProjection(command);
            return result;
        }

        private void CountIfChapterIndexProjection(DbCommand command)
        {
            string text = command.CommandText;
            if (
                text.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)
                && text.Contains("Chapters", StringComparison.OrdinalIgnoreCase)
                && text.Contains("RelativePath", StringComparison.OrdinalIgnoreCase)
                && !text.Contains("IsUpscaled", StringComparison.OrdinalIgnoreCase)
            )
            {
                Interlocked.Increment(ref _count);
            }
        }
    }
}
