using System.IO.Compression;
using System.Security.Cryptography;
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
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.ImageProcessing;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using MangaIngestWithUpscaling.Testing;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using MudBlazor;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.BackgroundTaskQueue.Tasks;

/// <summary>
/// Pins the page-spool context <see cref="UpscaleTask"/> hands to a spool-aware upscaler: the
/// task key and destination identity stay stable across GUID-named snapshot/staging retries, and
/// the source fingerprint is the full SHA-256 of the raw source on both the normal snapshot path
/// and a validated private prefetch path, changing only when the source content changes.
/// </summary>
public sealed class UpscaleTaskSpoolContextTests : IAsyncDisposable
{
    private readonly TestDatabase _database;
    private readonly ServiceProvider _provider;
    private readonly string _root;
    private readonly RecordingSpoolUpscaler _upscaler;
    private readonly IMetadataHandlingService _metadataHandling;

    public UpscaleTaskSpoolContextTests()
    {
        _database = TestDatabaseFactory.Create();
        _root = Directory.CreateTempSubdirectory("upscale-spool-context-").FullName;

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<ApplicationDbContext>(options =>
        {
            _database.Configure(options);
        });
        services.AddSingleton<IFileSystem>(new GenericFileSystem());
        var realMetadata = new MetadataHandlingService(
            Substitute.For<ILogger<MetadataHandlingService>>(),
            new GenericFileSystem()
        );
        _metadataHandling = Substitute.For<IMetadataHandlingService>();
        _metadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(ci => realMetadata.GetSeriesAndTitleFromComicInfoAsync(ci.ArgAt<string>(0)));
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
            .Returns(ci => realMetadata.ReadComicInfoAsync(ci.ArgAt<string>(0)));
        services.AddSingleton(_metadataHandling);
        services.AddSingleton<IPreprocessedInputCache>(new PreprocessedInputCache());
        _upscaler = new RecordingSpoolUpscaler();
        services.AddSingleton<IUpscaler>(_upscaler);
        services.AddSingleton<ISpoolContextUpscaler>(_upscaler);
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
    public async Task ProcessAsync_SpoolContext_IsStableAcrossRetriesWithDifferentSnapshotAndStagingPaths()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (int chapterId, int profileId, string sourcePath, string targetPath) = await SeedAsync(
            "spool-stable",
            ct
        );
        byte[] sourceBytes = await File.ReadAllBytesAsync(sourcePath, ct);
        string expectedFingerprint = Convert.ToHexStringLower(SHA256.HashData(sourceBytes));

        await RunTaskAsync(chapterId, profileId, ct);
        await ResetChapterAsync(chapterId, targetPath, ct);
        await RunTaskAsync(chapterId, profileId, ct);

        Assert.Equal(2, _upscaler.Calls.Count);
        CapturedCall first = _upscaler.Calls[0];
        CapturedCall second = _upscaler.Calls[1];
        Assert.Equal("Upscale", first.Method);
        Assert.Equal("Upscale", second.Method);
        PageUpscaleSpoolContext firstContext = Assert.IsType<PageUpscaleSpoolContext>(
            first.Context
        );
        PageUpscaleSpoolContext secondContext = Assert.IsType<PageUpscaleSpoolContext>(
            second.Context
        );

        Assert.Equal($"chapter-{chapterId}", firstContext.TaskKey);
        Assert.Equal($"chapter-{chapterId}", secondContext.TaskKey);
        Assert.Equal(expectedFingerprint, firstContext.SourceFingerprint);
        Assert.Equal(expectedFingerprint, secondContext.SourceFingerprint);
        Assert.Equal(targetPath, firstContext.DestinationIdentity);
        Assert.Equal(targetPath, secondContext.DestinationIdentity);

        // The run-private snapshot and staging artifacts are GUID-named per attempt, but the spool
        // identity above stayed stable.
        Assert.NotEqual(first.InputPath, second.InputPath);
        Assert.NotEqual(first.OutputPath, second.OutputPath);
        Assert.NotEqual(firstContext.SourcePath, secondContext.SourcePath);
        Assert.StartsWith(".miwu-upscale-", Path.GetFileName(first.InputPath));
        Assert.EndsWith(".source.cbz", first.InputPath, StringComparison.Ordinal);
        Assert.Equal(targetPath, firstContext.DestinationIdentity);
        Assert.NotEqual(first.OutputPath, firstContext.DestinationIdentity);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_SpoolContext_SourceFingerprintChangesWhenSourceContentChanges()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (int chapterId, int profileId, string sourcePath, string targetPath) = await SeedAsync(
            "spool-source-change",
            ct
        );
        byte[] firstBytes = await File.ReadAllBytesAsync(sourcePath, ct);
        string firstFingerprint = Convert.ToHexStringLower(SHA256.HashData(firstBytes));

        await RunTaskAsync(chapterId, profileId, ct);
        await ResetChapterAsync(chapterId, targetPath, ct);

        CreateCbz(
            sourcePath,
            ("001.jpg", new byte[] { 7, 8, 9 }),
            ("ComicInfo.xml", ComicInfo("Series"))
        );
        byte[] secondBytes = await File.ReadAllBytesAsync(sourcePath, ct);
        string secondFingerprint = Convert.ToHexStringLower(SHA256.HashData(secondBytes));
        Assert.NotEqual(firstFingerprint, secondFingerprint);

        await RunTaskAsync(chapterId, profileId, ct);

        Assert.Equal(2, _upscaler.Calls.Count);
        PageUpscaleSpoolContext firstContext = _upscaler.Calls[0].Context!;
        PageUpscaleSpoolContext secondContext = _upscaler.Calls[1].Context!;
        Assert.Equal($"chapter-{chapterId}", firstContext.TaskKey);
        Assert.Equal(firstContext.TaskKey, secondContext.TaskKey);
        Assert.Equal(firstFingerprint, firstContext.SourceFingerprint);
        Assert.Equal(secondFingerprint, secondContext.SourceFingerprint);
        Assert.NotEqual(firstContext.SourceFingerprint, secondContext.SourceFingerprint);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_SpoolContext_ValidatedPrefetchAndSnapshotRunsShareTheSameFullSourceFingerprint()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (int chapterId, int profileId, string sourcePath, string targetPath) = await SeedAsync(
            "spool-prefetch",
            ct
        );
        byte[] sourceBytes = await File.ReadAllBytesAsync(sourcePath, ct);
        string expectedFingerprint = Convert.ToHexStringLower(SHA256.HashData(sourceBytes));
        Assert.True(
            SourceArchiveFingerprint.TryCapture(
                sourcePath,
                out SourceArchiveFingerprint? prefetchedFingerprint
            )
        );
        IPreprocessedInputCache cache = _provider.GetRequiredService<IPreprocessedInputCache>();
        var privateInput = new FakePrivatePreprocessedInput(sourcePath, prefetchedFingerprint);
        cache.StartPrefetch(chapterId).TrySetResult(privateInput);

        await RunTaskAsync(chapterId, profileId, ct);
        Assert.Equal("UpscalePreprocessedAsync", _upscaler.Calls[0].Method);
        Assert.Equal(1, privateInput.DisposeCount);
        await ResetChapterAsync(chapterId, targetPath, ct);

        await RunTaskAsync(chapterId, profileId, ct);

        Assert.Equal(2, _upscaler.Calls.Count);
        Assert.Equal("Upscale", _upscaler.Calls[1].Method);
        PageUpscaleSpoolContext prefetchedContext = _upscaler.Calls[0].Context!;
        PageUpscaleSpoolContext snapshotContext = _upscaler.Calls[1].Context!;
        Assert.Equal($"chapter-{chapterId}", prefetchedContext.TaskKey);
        Assert.Equal(expectedFingerprint, prefetchedContext.SourceFingerprint);
        Assert.Equal(expectedFingerprint, snapshotContext.SourceFingerprint);
        Assert.Equal(prefetchedContext.SourceFingerprint, snapshotContext.SourceFingerprint);
        Assert.DoesNotContain("prefetch|", prefetchedContext.SourceFingerprint);
    }

    private async Task RunTaskAsync(int chapterId, int profileId, CancellationToken ct)
    {
        var task = new UpscaleTask { ChapterId = chapterId, UpscalerProfileId = profileId };
        await task.ProcessAsync(_provider, ct);
    }

    private async Task ResetChapterAsync(int chapterId, string targetPath, CancellationToken ct)
    {
        await using (ApplicationDbContext db = await _database.CreateContextAsync(ct))
        {
            Chapter chapter = await db.Chapters.FirstAsync(c => c.Id == chapterId, ct);
            chapter.IsUpscaled = false;
            await db.SaveChangesAsync(ct);
        }

        if (File.Exists(targetPath))
        {
            File.Delete(targetPath);
        }
    }

    private async Task<(
        int ChapterId,
        int ProfileId,
        string SourcePath,
        string TargetPath
    )> SeedAsync(string name, CancellationToken ct)
    {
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
            manga.Chapters.Add(chapter);
            seed.AddRange(library, profile, manga, chapter);
            await seed.SaveChangesAsync(ct);
            chapterId = chapter.Id;
            profileId = profile.Id;
        }

        return (chapterId, profileId, sourcePath, targetPath);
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

        using FileStream stream = File.Create(path);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
        foreach ((string name, byte[] content) in entries)
        {
            ZipArchiveEntry entry = archive.CreateEntry(name);
            using Stream entryStream = entry.Open();
            if (
                Path.GetExtension(name).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".webp"
            )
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

    private sealed record CapturedCall(
        string Method,
        string InputPath,
        string OutputPath,
        PageUpscaleSpoolContext? Context,
        IReadOnlyDictionary<string, PreprocessedPageMetadata>? PageMetadata = null
    );

    private sealed class RecordingSpoolUpscaler : ISpoolContextUpscaler
    {
        public List<CapturedCall> Calls { get; } = [];

        public Task Upscale(
            string inputPath,
            string outputPath,
            UpscalerProfile profile,
            CancellationToken cancellationToken
        ) => Record("Upscale", inputPath, outputPath, null);

        public Task Upscale(
            string inputPath,
            string outputPath,
            UpscalerProfile profile,
            IProgress<UpscaleProgress> progress,
            CancellationToken cancellationToken
        ) => Upscale(inputPath, outputPath, profile, cancellationToken);

        public Task Upscale(
            string inputPath,
            string outputPath,
            UpscalerProfile profile,
            IProgress<UpscaleProgress>? progress,
            PageUpscaleSpoolContext? spoolContext,
            CancellationToken cancellationToken
        ) => Record("Upscale", inputPath, outputPath, spoolContext);

        public Task<IPreprocessedInput> PreprocessAsync(
            string inputPath,
            UpscalerProfile profile,
            CancellationToken cancellationToken
        ) => Task.FromResult<IPreprocessedInput>(new PassThroughPreprocessedInput(inputPath));

        public Task UpscalePreprocessedAsync(
            IPreprocessedInput preprocessed,
            string outputPath,
            UpscalerProfile profile,
            IProgress<UpscaleProgress>? progress,
            CancellationToken cancellationToken
        ) =>
            Record(
                "UpscalePreprocessedAsync",
                preprocessed.InputPath,
                outputPath,
                null,
                preprocessed.PageMetadata
            );

        public Task UpscalePreprocessedAsync(
            IPreprocessedInput preprocessed,
            string outputPath,
            UpscalerProfile profile,
            IProgress<UpscaleProgress>? progress,
            PageUpscaleSpoolContext? spoolContext,
            CancellationToken cancellationToken
        ) =>
            Record(
                "UpscalePreprocessedAsync",
                preprocessed.InputPath,
                outputPath,
                spoolContext,
                preprocessed.PageMetadata
            );

        public Task DownloadModelsIfNecessary(CancellationToken cancellationToken) =>
            Task.CompletedTask;

        private Task Record(
            string method,
            string inputPath,
            string outputPath,
            PageUpscaleSpoolContext? context,
            IReadOnlyDictionary<string, PreprocessedPageMetadata>? pageMetadata = null
        )
        {
            Calls.Add(new CapturedCall(method, inputPath, outputPath, context, pageMetadata));
            CreateCbz(
                outputPath,
                ("001.webp", new byte[] { 3, 2, 1 }),
                ("ComicInfo.xml", ComicInfo("Series"))
            );
            return Task.CompletedTask;
        }
    }

    private sealed class PassThroughPreprocessedInput(string inputPath) : IPreprocessedInput
    {
        public string InputPath { get; } = inputPath;

        public void Dispose() { }
    }

    private sealed class FakePrivatePreprocessedInput(
        string inputPath,
        SourceArchiveFingerprint? fingerprint
    ) : IPrivatePreprocessedInput
    {
        public string InputPath { get; } = inputPath;

        public SourceArchiveFingerprint? SourceFingerprint { get; } = fingerprint;

        public int DisposeCount { get; private set; }

        public void Dispose() => DisposeCount++;
    }
}
