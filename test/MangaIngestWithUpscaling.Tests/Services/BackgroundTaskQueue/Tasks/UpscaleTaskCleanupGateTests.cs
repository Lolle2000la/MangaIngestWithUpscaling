using System.IO.Compression;
using System.Text;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.Integrations;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.BackgroundTaskQueue.Tasks;

/// <summary>
/// After a publish refusal/failure the task must not remove library-root directories or staging
/// files outside the library mutation gate: cleanup is serialized, versioned only when it actually
/// removes something, and never deletes a directory a concurrent writer populated.
/// </summary>
public sealed class UpscaleTaskCleanupGateTests : IAsyncDisposable
{
    private readonly TestDatabase _database;
    private readonly ServiceProvider _provider;
    private readonly string _root;
    private readonly HookedFileSystem _fileSystem;
    private readonly IUpscaler _upscaler;

    public UpscaleTaskCleanupGateTests()
    {
        _database = TestDatabaseFactory.Create();
        _root = Directory.CreateTempSubdirectory("upscale-cleanup-gate-").FullName;
        _fileSystem = new HookedFileSystem();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<ApplicationDbContext>(options => _database.Configure(options));
        services.AddSingleton<IFileSystem>(_fileSystem);
        services.AddSingleton(Substitute.For<IMetadataHandlingService>());
        services.AddSingleton<IPreprocessedInputCache>(new PreprocessedInputCache());
        _upscaler = Substitute.For<IUpscaler>();
        services.AddSingleton(_upscaler);
        services.AddSingleton(Substitute.For<IChapterChangedNotifier>());
        services.AddSingleton(Substitute.For<ITaskQueue>());
        services.AddSingleton(Substitute.For<IStringLocalizer<UpscaleTask>>());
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
    public async Task PublishFailure_CleansCreatedLibraryDirectoryAndStagingFileUnderGateAndPublishesVersions()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (
            int chapterId,
            int profileId,
            int mangaId,
            string notUpscaledRoot,
            string upscaledRoot,
            string newUpscaledPath
        ) = await SeedAsync("failure-cleanup", ct);
        long upscaledAtPublishMove = 0;
        long notUpscaledAtPublishMove = 0;
        _fileSystem.OnMove = (_, destination, _) =>
        {
            if (string.Equals(destination, newUpscaledPath, StringComparison.Ordinal))
            {
                upscaledAtPublishMove = LibraryArchiveMutationGate.GetMutationVersion([
                    upscaledRoot,
                ]);
                notUpscaledAtPublishMove = LibraryArchiveMutationGate.GetMutationVersion([
                    notUpscaledRoot,
                ]);
                throw new IOException("injected publish move failure");
            }
        };
        ConfigureUpscaler(mangaId, ct);

        var task = new UpscaleTask { ChapterId = chapterId, UpscalerProfileId = profileId };
        await Assert.ThrowsAsync<IOException>(() => task.ProcessAsync(_provider, ct));

        string publishDirectory = Path.GetDirectoryName(newUpscaledPath)!;
        string oldStagingDirectory = Path.Combine(upscaledRoot, "Old Title");
        Assert.False(Directory.Exists(publishDirectory));
        Assert.Empty(Directory.GetFiles(oldStagingDirectory, ".miwu-upscale-*"));
        Assert.True(upscaledAtPublishMove > 0);
        Assert.Equal(
            upscaledAtPublishMove + 3,
            LibraryArchiveMutationGate.GetMutationVersion([upscaledRoot])
        );
        Assert.Equal(
            notUpscaledAtPublishMove + 2,
            LibraryArchiveMutationGate.GetMutationVersion([notUpscaledRoot])
        );
        Assert.False(LibraryArchiveMutationGate.IsTracked(upscaledRoot));
        Assert.False(LibraryArchiveMutationGate.IsTracked(notUpscaledRoot));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task PublishFailure_CannotDeleteDirectoryPopulatedAfterGateRelease()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (
            int chapterId,
            int profileId,
            int mangaId,
            string notUpscaledRoot,
            string upscaledRoot,
            string newUpscaledPath
        ) = await SeedAsync("concurrent-directory", ct);
        string publishDirectory = Path.GetDirectoryName(newUpscaledPath)!;
        string concurrentFile = Path.Combine(publishDirectory, "concurrent.cbz");
        long upscaledAtPublishMove = 0;
        long notUpscaledAtPublishMove = 0;
        Task? waiterTask = null;
        _fileSystem.OnMove = (_, destination, _) =>
        {
            if (string.Equals(destination, newUpscaledPath, StringComparison.Ordinal))
            {
                upscaledAtPublishMove = LibraryArchiveMutationGate.GetMutationVersion([
                    upscaledRoot,
                ]);
                notUpscaledAtPublishMove = LibraryArchiveMutationGate.GetMutationVersion([
                    notUpscaledRoot,
                ]);
                waiterTask = Task.Run(async () =>
                {
                    await using LibraryMutationBatch batch =
                        await LibraryArchiveMutationGate.AcquireBatchAsync(
                            [upscaledRoot],
                            CancellationToken.None
                        );
                    Directory.CreateDirectory(publishDirectory);
                    await File.WriteAllBytesAsync(
                        concurrentFile,
                        "concurrent"u8.ToArray(),
                        CancellationToken.None
                    );
                });
                DateTime deadline = DateTime.UtcNow.AddSeconds(5);
                while (
                    LibraryArchiveMutationGate.ReferencesFor(upscaledRoot) < 2
                    && DateTime.UtcNow < deadline
                )
                {
                    Thread.Sleep(5);
                }

                Assert.True(LibraryArchiveMutationGate.ReferencesFor(upscaledRoot) >= 2);
                throw new IOException("injected publish move failure");
            }
        };
        ConfigureUpscaler(mangaId, ct);

        var task = new UpscaleTask { ChapterId = chapterId, UpscalerProfileId = profileId };
        await Assert.ThrowsAsync<IOException>(() => task.ProcessAsync(_provider, ct));
        Assert.NotNull(waiterTask);
        await waiterTask!.WaitAsync(TimeSpan.FromSeconds(5), ct);

        Assert.True(Directory.Exists(publishDirectory));
        Assert.True(File.Exists(concurrentFile));
        Assert.True(upscaledAtPublishMove > 0);
        // Publish batch publication (+1) and staging-file cleanup under gate (+1); the directory
        // cleanup must skip both marking and deletion because the concurrent writer populated it.
        Assert.Equal(
            upscaledAtPublishMove + 2,
            LibraryArchiveMutationGate.GetMutationVersion([upscaledRoot])
        );
        Assert.Equal(
            notUpscaledAtPublishMove + 1,
            LibraryArchiveMutationGate.GetMutationVersion([notUpscaledRoot])
        );
        Assert.False(LibraryArchiveMutationGate.IsTracked(upscaledRoot));
        Assert.False(LibraryArchiveMutationGate.IsTracked(notUpscaledRoot));
    }

    private static string GetOldRelative() => Path.Combine("Old Title", "Chapter 1.cbz");

    private void ConfigureUpscaler(int mangaId, CancellationToken ct)
    {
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
                string outputPath = callInfo.ArgAt<string>(1);
                await RenameMangaAsync(mangaId, ct);
                CreateCbz(
                    outputPath,
                    ("001.webp", new byte[] { 3, 2, 1 }),
                    ("ComicInfo.xml", ComicInfo("Old Title"))
                );
            });
    }

    private async Task<(
        int ChapterId,
        int ProfileId,
        int MangaId,
        string NotUpscaledRoot,
        string UpscaledRoot,
        string NewUpscaledPath
    )> SeedAsync(string name, CancellationToken ct)
    {
        string notUpscaledRoot = Path.Combine(_root, name, "not_upscaled");
        string upscaledRoot = Path.Combine(_root, name, "upscaled");
        Directory.CreateDirectory(notUpscaledRoot);
        Directory.CreateDirectory(upscaledRoot);
        string relativePath = GetOldRelative();
        string oldSourcePath = Path.Combine(notUpscaledRoot, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(oldSourcePath)!);
        CreateCbz(
            oldSourcePath,
            ("001.jpg", new byte[] { 1, 2, 3 }),
            ("ComicInfo.xml", ComicInfo("Old Title"))
        );
        string newRelativePath = ChapterArchivePath.Relative("New Title", "Chapter 1.cbz");
        string newUpscaledPath = Path.Combine(upscaledRoot, newRelativePath);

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

        return (chapterId, profileId, mangaId, notUpscaledRoot, upscaledRoot, newUpscaledPath);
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
            entryStream.Write(content);
        }
    }

    private sealed class HookedFileSystem : IFileSystem
    {
        private readonly GenericFileSystem _inner = new();

        public Action<string, string, bool>? OnMove { get; set; }

        public void Move(string sourceFileName, string destFileName) =>
            Move(sourceFileName, destFileName, overwrite: false);

        public void Move(string sourceFileName, string destFileName, bool overwrite)
        {
            OnMove?.Invoke(sourceFileName, destFileName, overwrite);
            _inner.Move(sourceFileName, destFileName, overwrite);
        }

        public void CreateDirectory(string path) => _inner.CreateDirectory(path);

        public void ApplyPermissions(string path) => _inner.ApplyPermissions(path);

        public bool FileExists(string path) => _inner.FileExists(path);
    }
}
