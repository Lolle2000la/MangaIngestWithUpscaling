using System.IO.Compression;
using System.Text;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.ChapterManagement;
using MangaIngestWithUpscaling.Services.Integrations;
using MangaIngestWithUpscaling.Services.MetadataHandling;
using MangaIngestWithUpscaling.Services.Upscaling;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using MangaIngestWithUpscaling.Testing;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.BackgroundTaskQueue.Tasks;

/// <summary>
///     Covers the per-page metadata persistence at the end of <see cref="UpscaleTask"/>'s
///     post-compute transaction: after the published archive is reconciled and the chapter row is
///     marked, the rows written depend on what the run captured — the engine's per-page metadata
///     when it returned some, otherwise a sync from the published archive's own marker (legacy or
///     absent).
/// </summary>
public sealed class UpscaleTaskPageMetadataTests : IAsyncDisposable
{
    private static readonly DateTime CapturedAtUtc = new(2026, 3, 14, 15, 9, 2, DateTimeKind.Utc);

    private readonly TestDatabase _database;
    private readonly ServiceProvider _provider;
    private readonly string _root;
    private readonly IUpscalerWithMetadata _upscaler;
    private readonly ITaskQueue _taskQueue;
    private readonly IMetadataHandlingService _metadataHandling;

    public UpscaleTaskPageMetadataTests()
    {
        _database = TestDatabaseFactory.Create();
        _root = Directory.CreateTempSubdirectory("upscale-page-metadata-").FullName;

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<ApplicationDbContext>(options => _database.Configure(options));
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
        _upscaler = Substitute.For<IUpscalerWithMetadata>();
        _taskQueue = Substitute.For<ITaskQueue>();
        // UpscaleTask resolves IUpscaler and checks the metadata capability on the resolved
        // instance, so the same fake is registered under both service types.
        services.AddSingleton<IUpscaler>(_upscaler);
        services.AddSingleton<IUpscalerWithMetadata>(_upscaler);
        services.AddSingleton(Substitute.For<IChapterChangedNotifier>());
        services.AddSingleton(_taskQueue);
        services.AddSingleton(Substitute.For<IStringLocalizer<UpscaleTask>>());
        // UpscaleTask.ProcessAsync resolves IDeletionMarkerQuery unconditionally; a fresh
        // DeletionMarkerService starts with no markers, matching a non-deleted chapter at runtime.
        services.AddSingleton<IDeletionMarkerQuery>(new DeletionMarkerService());
        // The post-compute persistence resolves the real metadata/sync services so the rows are
        // asserted for real against the test database.
        services.AddScoped<IChapterUpscaleMetadataService>(sp => new ChapterUpscaleMetadataService(
            sp.GetRequiredService<ApplicationDbContext>()
        ));
        services.AddScoped<IChapterUpscaleSyncService>(sp => new ChapterUpscaleSyncService(
            sp.GetRequiredService<ApplicationDbContext>(),
            new UpscalerJsonHandlingService(
                NullLogger<UpscalerJsonHandlingService>.Instance,
                new GenericFileSystem()
            ),
            NullLogger<ChapterUpscaleSyncService>.Instance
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
    public async Task ProcessAsync_CapturedPageMetadata_WritesRowsSyncedWithArchiveFingerprint()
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

        var capturedPages = new List<PageUpscaleMetadata>
        {
            new()
            {
                PageIndex = 0,
                Model = UpscaleModel.MangaJaNai2x1200pV1Esrgan70k,
                ExecutionSide = UpscaleExecutionSide.Server,
                UpscaledAtUtc = CapturedAtUtc,
                OriginalWidth = 1000,
                OriginalHeight = 1400,
                UpscaledWidth = 2000,
                UpscaledHeight = 2800,
                ScaleFactor = ScaleFactor.TwoX,
            },
            new()
            {
                PageIndex = 1,
                Model = UpscaleModel.MangaJaNai2x1200pV1Esrgan70k,
                ExecutionSide = UpscaleExecutionSide.Server,
                UpscaledAtUtc = CapturedAtUtc,
                OriginalWidth = 1000,
                OriginalHeight = 1400,
                UpscaledWidth = 2000,
                UpscaledHeight = 2800,
                ScaleFactor = ScaleFactor.TwoX,
            },
        };
        StubUpscalerWithResult(capturedPages, writeMarker: true);

        var task = new UpscaleTask { ChapterId = chapterId, UpscalerProfileId = profileId };
        await task.ProcessAsync(_provider, ct);

        Assert.True(File.Exists(destinationPath));
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter chapter = await verify.Chapters.SingleAsync(c => c.Id == chapterId, ct);
        Assert.True(chapter.IsUpscaled);

        List<ChapterPageUpscale> rows = await verify
            .ChapterPageUpscales.AsNoTracking()
            .Include(p => p.ChapterPage)
            .Where(p => p.ChapterPage.ChapterId == chapterId)
            .OrderBy(p => p.ChapterPage.PageIndex)
            .ToListAsync(ct);
        Assert.Equal(new[] { 0, 1 }, rows.Select(r => r.ChapterPage.PageIndex).ToArray());
        Assert.All(rows, r =>
        {
            Assert.Equal(UpscaleModel.MangaJaNai2x1200pV1Esrgan70k, r.Model);
            Assert.Equal(UpscaleExecutionSide.Server, r.ExecutionSide);
            Assert.Equal(CapturedAtUtc, r.UpscaledAtUtc);
            Assert.Equal(1000, r.ChapterPage.Width);
            Assert.Equal(1400, r.ChapterPage.Height);
            Assert.Equal(2000, r.UpscaledWidth);
            Assert.Equal(2800, r.UpscaledHeight);
            Assert.Equal(ScaleFactor.TwoX, r.ScaleFactor);
        });

        ChapterUpscaleSyncState syncState = await verify
            .ChapterUpscaleSyncStates.AsNoTracking()
            .SingleAsync(s => s.ChapterId == chapterId, ct);
        Assert.Equal(ChapterUpscaleSyncStatus.Synced, syncState.Status);
        Assert.Equal(new FileInfo(destinationPath).Length, syncState.ArchiveLength);
        Assert.NotNull(syncState.ArchiveLastWriteUtc);
        await _taskQueue
            .DidNotReceive()
            .EnqueueAsync(Arg.Is<LibraryIntegrityCheckTask>(t => t.LibraryId == libraryId));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_NoCapturedPages_LegacyMarkerRowsComeFromThePublishedMarker()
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

        // The run captured no per-page metadata, but the published archive carries a legacy
        // (profile-only) marker: the rows must be generated from that marker by the sync.
        StubUpscalerWithResult(null, writeMarker: true, legacyMarker: true);

        var task = new UpscaleTask { ChapterId = chapterId, UpscalerProfileId = profileId };
        await task.ProcessAsync(_provider, ct);

        Assert.True(File.Exists(destinationPath));
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        List<ChapterPageUpscale> rows = await verify
            .ChapterPageUpscales.AsNoTracking()
            .Include(p => p.ChapterPage)
            .Where(p => p.ChapterPage.ChapterId == chapterId)
            .OrderBy(p => p.ChapterPage.PageIndex)
            .ToListAsync(ct);
        // One row per image entry of the published archive (the marker and ComicInfo are not pages).
        Assert.Equal(new[] { 0, 1 }, rows.Select(r => r.ChapterPage.PageIndex).ToArray());
        Assert.All(rows, r => Assert.Equal(ScaleFactor.TwoX, r.ScaleFactor));
        Assert.All(rows, r => Assert.Null(r.Model));
        Assert.All(rows, r => Assert.Null(r.UpscaledAtUtc));

        ChapterUpscaleSyncState syncState = await verify
            .ChapterUpscaleSyncStates.AsNoTracking()
            .SingleAsync(s => s.ChapterId == chapterId, ct);
        Assert.Equal(ChapterUpscaleSyncStatus.LegacyMarker, syncState.Status);
        Assert.Equal(new FileInfo(destinationPath).Length, syncState.ArchiveLength);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_NoCapturedPages_NoMarkerInTheArchive_ClearsRowsAndRecordsNoMarker()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (string notUpscaledRoot, string upscaledRoot, string relativePath) = CreateRoots();
        string sourcePath = Path.Combine(notUpscaledRoot, relativePath);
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

        // Pre-existing stale rows must not survive a run whose published archive has no marker.
        await using (ApplicationDbContext seed = await _database.CreateContextAsync(ct))
        {
            var page0 = new MangaIngestWithUpscaling.Data.LibraryManagement.ChapterPage
            {
                ChapterId = chapterId,
                PageIndex = 0,
            };
            var page1 = new MangaIngestWithUpscaling.Data.LibraryManagement.ChapterPage
            {
                ChapterId = chapterId,
                PageIndex = 1,
            };
            var page2 = new MangaIngestWithUpscaling.Data.LibraryManagement.ChapterPage
            {
                ChapterId = chapterId,
                PageIndex = 2,
            };
            seed.ChapterPages.AddRange(page0, page1, page2);
            await seed.SaveChangesAsync(ct);

            seed.ChapterPageUpscales.AddRange(
                new ChapterPageUpscale { ChapterPageId = page0.Id },
                new ChapterPageUpscale { ChapterPageId = page1.Id },
                new ChapterPageUpscale { ChapterPageId = page2.Id }
            );
            await seed.SaveChangesAsync(ct);
        }

        // The run captured no per-page metadata and the published archive carries no marker.
        StubUpscalerWithResult(null, writeMarker: false);

        var task = new UpscaleTask { ChapterId = chapterId, UpscalerProfileId = profileId };
        await task.ProcessAsync(_provider, ct);

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.Equal(
            0,
            await verify.ChapterPageUpscales.CountAsync(
                p => p.ChapterPage.ChapterId == chapterId,
                ct
            )
        );
        ChapterUpscaleSyncState syncState = await verify
            .ChapterUpscaleSyncStates.AsNoTracking()
            .SingleAsync(s => s.ChapterId == chapterId, ct);
        Assert.Equal(ChapterUpscaleSyncStatus.NoMarker, syncState.Status);
    }

    private (string NotUpscaledRoot, string UpscaledRoot, string RelativePath) CreateRoots()
    {
        string notUpscaledRoot = Path.Combine(_root, "not_upscaled");
        string upscaledRoot = Path.Combine(_root, "upscaled");
        Directory.CreateDirectory(notUpscaledRoot);
        Directory.CreateDirectory(upscaledRoot);
        return (notUpscaledRoot, upscaledRoot, Path.Combine("Series", "Chapter 1.cbz"));
    }

    private void StubUpscalerWithResult(
        IReadOnlyList<PageUpscaleMetadata>? pages,
        bool writeMarker,
        bool legacyMarker = false
    )
    {
        _upscaler
            .UpscaleWithMetadataAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<UpscalerProfile>(),
                Arg.Any<IProgress<UpscaleProgress>>(),
                Arg.Any<PageUpscaleSpoolContext?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(callInfo =>
            {
                string outputPath = callInfo.ArgAt<string>(1);
                List<(string Name, byte[] Content)> entries =
                [
                    ("001.webp", new byte[] { 3, 2, 1 }),
                    ("002.webp", new byte[] { 6, 5, 4 }),
                    ("ComicInfo.xml", ComicInfo("Series")),
                ];
                if (writeMarker)
                {
                    entries.Add(
                        (
                            "upscaler.json",
                            Encoding.UTF8.GetBytes(legacyMarker ? LegacyMarkerJson : FullMarkerJson)
                        )
                    );
                }

                CreateCbz(outputPath, entries.ToArray());
                return Task.FromResult(new UpscaledChapterResult(pages));
            });
    }

    // The seeded profile: "Test Profile", MangaJaNai, 2x, PNG, quality 90. The legacy marker is
    // the five-field root without schemaVersion/pages; the full marker adds the captured pages.
    private const string LegacyMarkerJson =
        """{"name":"Test Profile","upscalerMethod":0,"scalingFactor":2,"compressionFormat":1,"quality":90}""";

    private const string FullMarkerJson =
        """{"name":"Test Profile","upscalerMethod":0,"scalingFactor":2,"compressionFormat":1,"quality":90,"schemaVersion":2,"pages":[{"pageIndex":0,"model":1,"executionSide":1,"scaleFactor":2},{"pageIndex":1,"model":1,"executionSide":1,"scaleFactor":2}]}""";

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
}
