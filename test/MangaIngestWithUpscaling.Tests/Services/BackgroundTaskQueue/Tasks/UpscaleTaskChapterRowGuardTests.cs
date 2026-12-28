using System.Data.Common;
using System.IO.Compression;
using System.Text;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.ChapterManagement;
using MangaIngestWithUpscaling.Services.Integrations;
using MangaIngestWithUpscaling.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using MangaIngestWithUpscaling.Testing;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.BackgroundTaskQueue.Tasks;

/// <summary>
///     Covers the deferred chapter-row guard at the end of <see cref="UpscaleTask"/>'s post-compute
///     transaction: after files are published/reconciled, a concurrent chapter delete or rename
///     must not be overwritten/resurrected by a stale tracked save. When this run created the
///     published destination itself, the run removes that destination under the still-held gate
///     and schedules no integrity recovery (the orphan scan would otherwise create a chapter
///     entity for the orphaned file); a pre-existing destination is never deleted by the run.
/// </summary>
public sealed class UpscaleTaskChapterRowGuardTests : IAsyncDisposable
{
    private readonly TestDatabase _database;
    private readonly ServiceProvider _provider;
    private readonly string _root;
    private readonly IUpscaler _upscaler;
    private readonly ITaskQueue _taskQueue;
    private readonly IMetadataHandlingService _metadataHandling;
    private readonly GuardedChapterUpdateInterceptor _chapterRowUpdate = new();

    public UpscaleTaskChapterRowGuardTests()
    {
        _database = TestDatabaseFactory.Create();
        _root = Directory.CreateTempSubdirectory("upscale-row-guard-").FullName;

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<ApplicationDbContext>(options =>
        {
            _database.Configure(options);
            options.AddInterceptors(_chapterRowUpdate);
        });
        services.AddSingleton<IFileSystem>(new GenericFileSystem());
        var realMetadata = new MetadataHandlingService(
            Substitute.For<ILogger<MetadataHandlingService>>(),
            new GenericFileSystem()
        );
        _metadataHandling = Substitute.For<IMetadataHandlingService>();
        _metadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(ci => realMetadata.GetSeriesAndTitleFromComicInfoAsync(ci.Arg<string>()));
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
        services.AddSingleton(_taskQueue);
        services.AddSingleton(Substitute.For<IStringLocalizer<UpscaleTask>>());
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
    public async Task ProcessAsync_NormalSuccess_MarksChapterUpscaledWithProfileAndEnqueuesNoRecovery()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (string notUpscaledRoot, string upscaledRoot, string relativePath) = CreateRoots();
        string sourcePath = Path.Combine(notUpscaledRoot, relativePath);
        string destinationPath = Path.Combine(upscaledRoot, relativePath);
        CreateCbz(
            sourcePath,
            ("001.jpg", new byte[] { 1, 2, 3 }),
            ("002.jpg", new byte[] { 4, 5, 6 }),
            ("ComicInfo.xml", ComicInfo("Series"))
        );
        (int chapterId, int profileId, int libraryId) = await SeedAsync(
            notUpscaledRoot,
            upscaledRoot,
            relativePath,
            ct
        );
        StubUpscaler();

        var task = new UpscaleTask { ChapterId = chapterId, UpscalerProfileId = profileId };
        await task.ProcessAsync(_provider, ct);

        Assert.Equal(0, _chapterRowUpdate.TriggeredCount);
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter chapter = await verify.Chapters.SingleAsync(c => c.Id == chapterId, ct);
        Assert.True(chapter.IsUpscaled);
        Assert.Equal(profileId, chapter.UpscalerProfileId);
        Assert.False(chapter.ModifiedAt == default);
        Assert.True(File.Exists(destinationPath));
        await _taskQueue
            .DidNotReceive()
            .EnqueueAsync(Arg.Is<LibraryIntegrityCheckTask>(t => t.LibraryId == libraryId));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_ChapterDeletedBeforeGuardedMark_DiscardsCreatedDestinationAndEnqueuesNoRecovery()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (string notUpscaledRoot, string upscaledRoot, string relativePath) = CreateRoots();
        string sourcePath = Path.Combine(notUpscaledRoot, relativePath);
        string destinationPath = Path.Combine(upscaledRoot, relativePath);
        CreateCbz(
            sourcePath,
            ("001.jpg", new byte[] { 1, 2, 3 }),
            ("002.jpg", new byte[] { 4, 5, 6 }),
            ("ComicInfo.xml", ComicInfo("Series"))
        );
        (int chapterId, int profileId, _) = await SeedAsync(
            notUpscaledRoot,
            upscaledRoot,
            relativePath,
            ct
        );
        StubUpscaler();
        ApplicationDbContext taskDb = _provider.GetRequiredService<ApplicationDbContext>();

        _chapterRowUpdate.Arm(async () =>
        {
            await using ApplicationDbContext concurrent = await _database.CreateContextAsync(ct);
            Chapter row = await concurrent.Chapters.SingleAsync(c => c.Id == chapterId, ct);
            concurrent.Chapters.Remove(row);
            await concurrent.SaveChangesAsync(ct);
        });

        var task = new UpscaleTask { ChapterId = chapterId, UpscalerProfileId = profileId };
        await task.ProcessAsync(_provider, ct);

        Assert.Equal(1, _chapterRowUpdate.TriggeredCount);
        // The row was deleted after the publish. This run created the destination itself, so the
        // run removes it under the still-held gate instead of preserving an artifact for an
        // intentionally deleted chapter — the integrity orphan scan would otherwise create a
        // chapter entity for the orphaned file and resurrect the chapter.
        Assert.False(File.Exists(destinationPath));
        // No orphaned artifact is left anywhere under the upscaled root: the created destination
        // is gone and the run's private staging/snapshot files were cleaned up.
        Assert.Empty(Directory.EnumerateFiles(upscaledRoot, "*", SearchOption.AllDirectories));
        // Pre-existing data is untouched: the not-upscaled source archive still exists.
        Assert.True(File.Exists(sourcePath));
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.False(await verify.Chapters.AnyAsync(c => c.Id == chapterId, ct));
        Assert.DoesNotContain(taskDb.ChangeTracker.Entries<Chapter>(), entry =>
            entry.State == EntityState.Modified
        );
        // No integrity recovery is scheduled for the intentionally deleted chapter.
        await _taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<LibraryIntegrityCheckTask>());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_ChapterRenamedBeforeGuardedMark_PreservesRenameAndDiscardsCreatedDestinationWithoutRecovery()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (string notUpscaledRoot, string upscaledRoot, string relativePath) = CreateRoots();
        string sourcePath = Path.Combine(notUpscaledRoot, relativePath);
        string destinationPath = Path.Combine(upscaledRoot, relativePath);
        CreateCbz(
            sourcePath,
            ("001.jpg", new byte[] { 1, 2, 3 }),
            ("002.jpg", new byte[] { 4, 5, 6 }),
            ("ComicInfo.xml", ComicInfo("Series"))
        );
        (int chapterId, int profileId, _) = await SeedAsync(
            notUpscaledRoot,
            upscaledRoot,
            relativePath,
            ct
        );
        StubUpscaler();
        ApplicationDbContext taskDb = _provider.GetRequiredService<ApplicationDbContext>();
        const string renamedFileName = "Chapter 1-renamed.cbz";
        string renamedRelativePath = Path.Combine("Renamed Series", renamedFileName);

        _chapterRowUpdate.Arm(async () =>
        {
            await using ApplicationDbContext concurrent = await _database.CreateContextAsync(ct);
            Chapter row = await concurrent.Chapters.SingleAsync(c => c.Id == chapterId, ct);
            row.FileName = renamedFileName;
            row.RelativePath = renamedRelativePath;
            await concurrent.SaveChangesAsync(ct);
        });

        var task = new UpscaleTask { ChapterId = chapterId, UpscalerProfileId = profileId };
        await task.ProcessAsync(_provider, ct);

        Assert.Equal(1, _chapterRowUpdate.TriggeredCount);
        // The row was renamed after the publish: this run's created destination no longer matches
        // the row's identity, so the run removes it under the still-held gate instead of
        // preserving an orphan the integrity scan could turn into a duplicate chapter entity.
        Assert.False(File.Exists(destinationPath));
        // No orphaned artifact is left anywhere under the upscaled root.
        Assert.Empty(Directory.EnumerateFiles(upscaledRoot, "*", SearchOption.AllDirectories));
        // Pre-existing data is untouched: the not-upscaled source archive still exists.
        Assert.True(File.Exists(sourcePath));
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter chapter = await verify.Chapters.SingleAsync(c => c.Id == chapterId, ct);
        Assert.Equal(renamedFileName, chapter.FileName);
        Assert.Equal(renamedRelativePath, chapter.RelativePath);
        Assert.False(chapter.IsUpscaled);
        // The concurrent rename survives and the pre-existing profile assignment is preserved;
        // the stale guard does not write IsUpscaled or overwrite the row.
        Assert.Equal(profileId, chapter.UpscalerProfileId);
        Assert.DoesNotContain(taskDb.ChangeTracker.Entries<Chapter>(), entry =>
            entry.State == EntityState.Modified
        );
        // No integrity recovery is scheduled: the stale destination is gone, not orphaned.
        await _taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<LibraryIntegrityCheckTask>());
    }

    private (string NotUpscaledRoot, string UpscaledRoot, string RelativePath) CreateRoots()
    {
        string notUpscaledRoot = Path.Combine(_root, "not_upscaled");
        string upscaledRoot = Path.Combine(_root, "upscaled");
        Directory.CreateDirectory(notUpscaledRoot);
        Directory.CreateDirectory(upscaledRoot);
        return (notUpscaledRoot, upscaledRoot, Path.Combine("Series", "Chapter 1.cbz"));
    }

    private void StubUpscaler()
    {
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
    }

    private async Task<(int ChapterId, int ProfileId, int LibraryId)> SeedAsync(
        string notUpscaledRoot,
        string upscaledRoot,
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
            FileName = Path.GetFileName(relativePath),
            RelativePath = relativePath,
            UpscalerProfile = profile,
            IsUpscaled = false,
        };
        manga.Chapters.Add(chapter);
        seed.AddRange(library, profile, manga, chapter);
        await seed.SaveChangesAsync(cancellationToken);
        return (chapter.Id, profile.Id, library.Id);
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
            if (Path.GetExtension(name).Equals(".webp", StringComparison.OrdinalIgnoreCase))
            {
                entryStream.Write(StructuralImageFixtures.WithPayload(".webp", content));
            }
            else
            {
                entryStream.Write(content);
            }
        }
    }

    /// <summary>
    ///     Fires a test callback immediately before the guarded conditional update on the
    ///     <c>Chapters</c> table, simulating a concurrent delete/rename after reconciliation but
    ///     before the final mark's predicate runs.
    /// </summary>
    private sealed class GuardedChapterUpdateInterceptor : DbCommandInterceptor
    {
        private int _armed;
        private Func<Task>? _beforeUpdate;

        public int TriggeredCount { get; private set; }

        public void Arm(Func<Task> beforeUpdate)
        {
            _beforeUpdate = beforeUpdate;
            Volatile.Write(ref _armed, 1);
        }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            string text = command.CommandText;
            if (
                Volatile.Read(ref _armed) == 1
                && text.Contains("UPDATE \"Chapters\"", StringComparison.Ordinal)
                && text.Contains("\"IsUpscaled\"", StringComparison.Ordinal)
                && text.Contains("\"UpscalerProfileId\"", StringComparison.Ordinal)
                && Interlocked.Exchange(ref _armed, 0) == 1
            )
            {
                TriggeredCount++;
                Func<Task>? beforeUpdate = _beforeUpdate;
                if (beforeUpdate is not null)
                {
                    await beforeUpdate();
                }
            }

            return result;
        }
    }
}
