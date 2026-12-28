extern alias remote;

using System.Data.Common;
using System.Globalization;
using System.IO.Compression;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using MangaIngestWithUpscaling.Api.Upscaling;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.Analysis;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.ChapterManagement;
using MangaIngestWithUpscaling.Services.Integrations;
using MangaIngestWithUpscaling.Services.MetadataHandling;
using MangaIngestWithUpscaling.Services.RepairServices;
using MangaIngestWithUpscaling.Services.Upscaling;
using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Data.Analysis;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.Analysis;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.ImageProcessing;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling.Spool;
using MangaIngestWithUpscaling.Testing;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;
using RemoteCheckConnectionRequest = remote::MangaIngestWithUpscaling.Api.Upscaling.CheckConnectionRequest;
using RemoteCheckConnectionResponse = remote::MangaIngestWithUpscaling.Api.Upscaling.CheckConnectionResponse;
using RemoteEngineIdentityProvider = remote::MangaIngestWithUpscaling.RemoteWorker.Background.IEngineIdentityProvider;
using RemoteGetPagesRequest = remote::MangaIngestWithUpscaling.Api.Upscaling.GetPagesRequest;
using RemotePageChunk = remote::MangaIngestWithUpscaling.Api.Upscaling.PageChunk;
using RemotePageManifestRequest = remote::MangaIngestWithUpscaling.Api.Upscaling.PageManifestRequest;
using RemotePageManifestResponse = remote::MangaIngestWithUpscaling.Api.Upscaling.PageManifestResponse;
using RemotePageStreamClient = remote::MangaIngestWithUpscaling.RemoteWorker.Background.PageStreamClient;
using RemotePageStreamRestartException = MangaIngestWithUpscaling.Shared.Services.Upscaling.PageStreamRestartException;
using RemoteServerCapabilities = remote::MangaIngestWithUpscaling.RemoteWorker.Background.ServerCapabilities;
using RemoteUploadDetectionResultResponse = remote::MangaIngestWithUpscaling.Api.Upscaling.UploadDetectionResultResponse;
using RemoteUploadPageChunk = remote::MangaIngestWithUpscaling.Api.Upscaling.UploadPageChunk;
using RemoteUploadPageDetectionRequest = remote::MangaIngestWithUpscaling.Api.Upscaling.UploadPageDetectionRequest;
using RemoteUploadPageResponse = remote::MangaIngestWithUpscaling.Api.Upscaling.UploadPageResponse;
using RemoteUpscalingServiceClient = remote::MangaIngestWithUpscaling.Api.Upscaling.UpscalingService.UpscalingServiceClient;
using SharedCompressionFormat = MangaIngestWithUpscaling.Shared.Data.LibraryManagement.CompressionFormat;
// Both the main app's generated proto types and the shared DTOs are imported above; the proto
// PageUpscaleMetadata and the shared record share a name, so the shared side is qualified.
using SharedPageUpscaleMetadata = MangaIngestWithUpscaling.Shared.Services.Upscaling.PageUpscaleMetadata;
using SharedScaleFactor = MangaIngestWithUpscaling.Shared.Data.LibraryManagement.ScaleFactor;
using SharedUpscalerProfile = MangaIngestWithUpscaling.Shared.Data.LibraryManagement.UpscalerProfile;

namespace MangaIngestWithUpscaling.Tests.Services.Upscaling;

/// <summary>
/// Exercises the page-streaming transport over a real gRPC channel against the real
/// <see cref="UpscalingDistributionService"/>, a real <see cref="PageStreamSpool"/> and a real
/// database, with only the local worker faked. This covers what the stubbed-client test
/// cannot: gRPC serialization, the real handlers, identity/spool persistence and the chapter
/// completion path.
///
/// The remote worker project is referenced with an alias because it and the main app both generate
/// the same protobuf types.
/// </summary>
public sealed class PageStreamServerIntegrationTests : IAsyncLifetime
{
    private TestDatabase _database = null!;
    private WebApplication _app = null!;
    private GrpcChannel _channel = null!;
    private string _root = null!;
    private string _upscaledPath = null!;
    private string _sourcePath = null!;
    private int _taskId;
    private int _detectTaskId;
    private int _repairTaskId;
    private int _chapterId;
    private SharedUpscalerProfile _profile = null!;
    private ISplitProcessingService _splitProcessing = null!;
    private IMetadataHandlingService _metadata = null!;
    private MutableFileSystem _fileSystem = null!;
    private readonly GuardedChapterUpdateInterceptor _chapterRowUpdate = new();

    // Fixed engine identities so the raw-RPC manifest requests, the manual spool seeding and the
    // real PageStreamClient all agree on the engine.
    private const string UpscalerEngineIdentity = "test-upscaler-engine";
    private const string DetectorEngineIdentity = "test-detector-engine";

    private static RemoteEngineIdentityProvider StubEngineIdentity() =>
        new StubEngineIdentityProvider(UpscalerEngineIdentity, DetectorEngineIdentity);

    private static RemotePageStreamClient CreatePageStreamClient(FakeWorkerClient worker) =>
        new(
            worker,
            Substitute.For<IServiceScopeFactory>(),
            Options.Create(new UpscalerConfig { ImageFormatConversionRules = [] }),
            StubEngineIdentity(),
            Substitute.For<ILogger<RemotePageStreamClient>>()
        );

    private sealed class StubEngineIdentityProvider(string upscaler, string detector)
        : RemoteEngineIdentityProvider
    {
        public string Upscaler { get; } = upscaler;
        public string Detector { get; } = detector;
    }

    public async ValueTask InitializeAsync()
    {
        _root = Directory.CreateTempSubdirectory("page_stream_server").FullName;
        string notUpscaledDir = Path.Combine(_root, "not_upscaled");
        string upscaledDir = Path.Combine(_root, "upscaled");
        Directory.CreateDirectory(notUpscaledDir);
        Directory.CreateDirectory(upscaledDir);

        string sourcePath = Path.Combine(notUpscaledDir, "Series", "Chapter 1.cbz");
        _sourcePath = sourcePath;
        _upscaledPath = Path.Combine(upscaledDir, "Series", "Chapter 1.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        CreateSourceCbz(sourcePath);

        _database = TestDatabaseFactory.Create();
        _profile = new SharedUpscalerProfile
        {
            Name = "test",
            CompressionFormat = SharedCompressionFormat.Webp,
            ScalingFactor = SharedScaleFactor.TwoX,
            Quality = 80,
        };

        await SeedAsync(notUpscaledDir, upscaledDir);

        _app = await BuildAppAsync(maxSpoolBytesPerTask: 0);

        TestServer server = _app.GetTestServer();
        _channel = GrpcChannel.ForAddress(
            server.BaseAddress,
            new GrpcChannelOptions { HttpHandler = server.CreateHandler() }
        );
    }

    /// <summary>
    /// Builds and starts a server over the shared test database. <paramref name="maxSpoolBytesPerTask" />
    /// of 0 keeps the production default; a small value drives the handler-level budget checks.
    /// </summary>
    private async Task<WebApplication> BuildAppAsync(
        long maxSpoolBytesPerTask,
        string? spoolDirectory = null,
        string? spoolSoftLimitBytes = null
    )
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddGrpc();
        builder.Services.AddOptions();
        // The server owns preprocessing; disable it here so the streaming tests do not need a real
        // image-resize service on the worker side (the worker now takes its options from the server).
        var upscalerConfig = new UpscalerConfig
        {
            ImageFormatConversionRules = [],
            MaxDimensionBeforeUpscaling = null,
            EnableSmartDownscale = false,
            // Unique per built app by default: the spool task key is deterministic
            // (server-{taskId}), so two apps sharing a spool directory would see each
            // other's locked attempts as contention instead of starting clean. Tests that
            // exercise adoption/contention pass an explicit shared directory.
            SpoolDirectory = spoolDirectory ?? Path.Combine(_root, $"spool-{Guid.NewGuid():N}"),
            MaxSpoolBytesPerTask = maxSpoolBytesPerTask.ToString(CultureInfo.InvariantCulture),
        };
        if (spoolSoftLimitBytes is not null)
        {
            upscalerConfig.SpoolSoftLimitBytes = spoolSoftLimitBytes;
        }

        builder.Services.AddSingleton<IOptions<UpscalerConfig>>(Options.Create(upscalerConfig));
        builder.Services.AddDbContext<ApplicationDbContext>(o =>
        {
            _database.Configure(o);
            o.AddInterceptors(_chapterRowUpdate);
        });
        builder.Services.AddSingleton<TaskQueue>();
        builder.Services.AddScoped<IQueueCleanup, QueueCleanup>();
        builder.Services.AddSingleton<ITaskPersistenceService, TaskPersistenceService>();
        builder.Services.AddSingleton<DistributedUpscaleTaskProcessor>();
        builder.Services.AddSingleton<PageSpoolStore>();
        builder.Services.AddSingleton<PageStreamSpool>();
        builder.Services.AddSingleton<IPageSpoolStore>(sp => new HookedPageSpoolStore(
            sp.GetRequiredService<PageStreamSpool>()
        ));
        // The distribution service persists per-page metadata after a streamed chapter is published;
        // the real services write against the test database so the rows are asserted for real.
        builder.Services.AddScoped<IChapterUpscaleMetadataService>(
            sp => new ChapterUpscaleMetadataService(sp.GetRequiredService<ApplicationDbContext>())
        );
        builder.Services.AddScoped<IChapterUpscaleSyncService>(sp => new ChapterUpscaleSyncService(
            sp.GetRequiredService<ApplicationDbContext>(),
            sp.GetRequiredService<IUpscalerJsonHandlingService>(),
            Substitute.For<ILogger<ChapterUpscaleSyncService>>()
        ));
        builder.Services.AddSingleton<PageContextCache>();
        _fileSystem = new MutableFileSystem();
        IFileSystem fileSystem = _fileSystem;
        builder.Services.AddSingleton<IUpscalerJsonHandlingService>(
            new UpscalerJsonHandlingService(
                Substitute.For<ILogger<UpscalerJsonHandlingService>>(),
                fileSystem
            )
        );
        builder.Services.AddSingleton<IFileSystem>(fileSystem);
        _metadata = Substitute.For<IMetadataHandlingService>();
        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("Series", "Chapter 1", "1")));
        var readMetadata = new MetadataHandlingService(
            Substitute.For<ILogger<MetadataHandlingService>>(),
            fileSystem
        );
        _metadata
            .ReadComicInfoAsync(Arg.Any<string>())
            .Returns(ci => readMetadata.ReadComicInfoAsync(ci.Arg<string>()));
        builder.Services.AddSingleton(_metadata);
        builder.Services.AddSingleton(Substitute.For<IImageResizeService>());
        builder.Services.AddScoped<IRepairService, RepairService>();
        builder.Services.AddSingleton(Substitute.For<IMangaMetadataChanger>());
        builder.Services.AddSingleton(Substitute.For<IChapterChangedNotifier>());
        _splitProcessing = Substitute.For<ISplitProcessingService>();
        builder.Services.AddSingleton(_splitProcessing);
        builder.Services.AddSingleton(Substitute.For<ISplitProcessingCoordinator>());
        // UpscalingDistributionService takes the marker query as a constructor dependency;
        // register one in-memory instance under both marker interfaces (mirrors
        // ServiceRegistration) so MapGrpcService can resolve it.
        builder.Services.AddSingleton<DeletionMarkerService>();
        builder.Services.AddSingleton<IDeletionMarkerManager>(sp =>
            sp.GetRequiredService<DeletionMarkerService>()
        );
        builder.Services.AddSingleton<IDeletionMarkerQuery>(sp =>
            sp.GetRequiredService<DeletionMarkerService>()
        );

        // The distribution service is [Authorize(AuthenticationSchemes = "ApiKey")]; the test
        // authenticates every request so the transport, not auth, is under test.
        builder
            .Services.AddAuthentication("ApiKey")
            .AddScheme<AuthenticationSchemeOptions, TestApiKeyHandler>("ApiKey", null);
        builder.Services.AddAuthorization();

        WebApplication app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapGrpcService<UpscalingDistributionService>();
        await app.StartAsync();
        return app;
    }

    private static GrpcChannel CreateChannel(WebApplication app)
    {
        TestServer server = app.GetTestServer();
        return GrpcChannel.ForAddress(
            server.BaseAddress,
            new GrpcChannelOptions { HttpHandler = server.CreateHandler() }
        );
    }

    public async ValueTask DisposeAsync()
    {
        _channel.Dispose();
        await _app.DisposeAsync();
        await _database.DisposeAsync();
        try
        {
            Directory.Delete(_root, true);
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AssemblyStorageFailure_KeepsTheSpoolAndLeavesTheTaskRetryable()
    {
        var client = new RemoteUpscalingServiceClient(_channel);
        var sut = CreatePageStreamClient(new FakeWorkerClient());

        // A directory where the assembled CBZ belongs makes the final same-filesystem move fail with an
        // IOException — the disk-full/flaky-mount class the page-write path already treats as transient.
        // Terminalising the task here would delete a chapter's worth of already-upscaled pages.
        Directory.CreateDirectory(_upscaledPath);

        try
        {
            await sut.RunAsync(client, _taskId, _profile, TestContext.Current.CancellationToken);
        }
        catch (Exception)
        {
            // The worker surfaces the failed finalize; the server-side state is what this asserts.
        }

        PageStreamSpool spool = _app.Services.GetRequiredService<PageStreamSpool>();
        PageStreamSession? session = spool.TryGetSession(_taskId);
        Assert.NotNull(session);
        Assert.Equal(
            new[] { 0, 1 },
            spool.GetCompletedPages(session!).OrderBy(index => index).ToArray()
        );

        await using ApplicationDbContext context = await _database.CreateContextAsync(
            TestContext.Current.CancellationToken
        );
        PersistedTask task = await context.PersistedTasks.FirstAsync(
            t => t.Id == _taskId,
            TestContext.Current.CancellationToken
        );
        // Never terminalised: the worker restarts the chapter with the spool intact.
        Assert.NotEqual(PersistedTaskStatus.Failed, task.Status);
        Assert.Equal(0, task.RetryCount);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task StagingFailure_PreservesExistingDestination_KeepsSpoolAndDoesNotCompleteTask()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(Path.GetDirectoryName(_upscaledPath)!);
        using (ZipArchive existing = ZipFile.Open(_upscaledPath, ZipArchiveMode.Create))
        {
            WriteEntry(existing, "001.webp", new byte[] { 9, 9, 9 });
            WriteEntry(existing, "002.webp", new byte[] { 8, 8, 8 });
        }

        byte[] existingBytes = await File.ReadAllBytesAsync(_upscaledPath, ct);
        _fileSystem.OnMove = (_, destination, _) =>
            Path.GetFileName(destination)
                .StartsWith(TempSiblingPath.StagedSafetyPrefix, StringComparison.Ordinal)
                ? new IOException("simulated staging storage failure")
                : null;

        var client = new RemoteUpscalingServiceClient(_channel);
        var worker = new FakeWorkerClient();
        var sut = CreatePageStreamClient(worker);
        try
        {
            await sut.RunAsync(client, _taskId, _profile, ct);
        }
        catch (Exception)
        {
            // The worker surfaces the failed finalize; server-side state is what this asserts.
        }

        // The existing destination is preserved byte-for-byte and no durable staged artifact or
        // transient build temp was silently left as the only copy with a completed task.
        Assert.Equal(existingBytes, await File.ReadAllBytesAsync(_upscaledPath, ct));
        Assert.Empty(
            Directory.GetFiles(
                Path.GetDirectoryName(_upscaledPath)!,
                TempSiblingPath.StagedSafetyPrefix + "*"
            )
        );
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(_upscaledPath)!, ".upscaled_*.tmp"));

        PageStreamSpool spool = _app.Services.GetRequiredService<PageStreamSpool>();
        PageStreamSession? session = spool.TryGetSession(_taskId);
        Assert.NotNull(session);
        Assert.Equal(
            new[] { 0, 1 },
            spool.GetCompletedPages(session!).OrderBy(index => index).ToArray()
        );

        await using ApplicationDbContext context = await _database.CreateContextAsync(ct);
        PersistedTask task = await context.PersistedTasks.FirstAsync(t => t.Id == _taskId, ct);
        Assert.NotEqual(PersistedTaskStatus.Completed, task.Status);
        Assert.NotEqual(PersistedTaskStatus.Failed, task.Status);
        Chapter chapter = await context.Chapters.FirstAsync(c => c.Id == _chapterId, ct);
        Assert.False(chapter.IsUpscaled);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task StreamsAChapterOverRealGrpcAndMarksItUpscaled()
    {
        var client = new RemoteUpscalingServiceClient(_channel);
        var worker = new FakeWorkerClient();
        var sut = CreatePageStreamClient(worker);

        await sut.RunAsync(client, _taskId, _profile, TestContext.Current.CancellationToken);

        Assert.Equal(2, worker.ProcessedPages);
        Assert.True(File.Exists(_upscaledPath));

        using ZipArchive zip = ZipFile.OpenRead(_upscaledPath);
        // The exact entry sequence, not a set: a reader uses the archive's physical order, so a
        // reordering regression — pages emitted in source-archive order instead of page order, or the
        // page entries split around the pass-through entries differently — has to fail here. The
        // assembler writes non-page entries first (ComicInfo.xml) and the pages next in page-index
        // order, then the finalizer appends upscaler.json.
        Assert.Equal(
            new[] { "ComicInfo.xml", "001.webp", "002.webp", "upscaler.json" },
            zip.Entries.Select(e => e.FullName)
        );
        Assert.Equal(new byte[] { 3, 2, 1 }, ReadEntry(zip, "001.webp"));
        Assert.Equal(new byte[] { 6, 5, 4 }, ReadEntry(zip, "002.webp"));
        Assert.Equal("<ComicInfo/>"u8.ToArray(), ReadEntry(zip, "ComicInfo.xml"));

        // The finalized attempt is sealed Published and its directory is kept for the sweep, not
        // deleted inline.
        PageStreamSpool spool = _app.Services.GetRequiredService<PageStreamSpool>();
        string taskSpoolDirectory = Path.Combine(
            spool.SpoolParent,
            PageSpoolStore.SanitizeTaskKey(PageStreamSpool.TaskKey(_taskId))
        );
        string attemptDirectory = Assert.Single(
            Directory.GetDirectories(taskSpoolDirectory, "attempt-*")
        );
        Assert.Equal(
            PageSpoolState.Published.ToString(),
            File.ReadAllText(Path.Combine(attemptDirectory, "STATE")).Trim()
        );

        await using ApplicationDbContext context = await _database.CreateContextAsync(
            TestContext.Current.CancellationToken
        );
        Chapter chapter = await context.Chapters.FirstAsync(
            c => c.Id == _chapterId,
            TestContext.Current.CancellationToken
        );
        Assert.True(chapter.IsUpscaled);
        PersistedTask task = await context.PersistedTasks.FirstAsync(
            t => t.Id == _taskId,
            TestContext.Current.CancellationToken
        );
        Assert.Equal(PersistedTaskStatus.Completed, task.Status);

        // This test's worker never negotiates the PageUpscaleMetadata capability, so the server
        // commits degraded records (index, worker side, now) for every page. Those pages are
        // metadata-incomplete, so a full write never produces a partial schema-2 marker: the
        // fresh archive gets the legacy five-field schema-1 profile marker (no pages), while the
        // degraded rows are still persisted below.
        string markerJson = ReadEntryText(zip, "upscaler.json");
        using JsonDocument marker = JsonDocument.Parse(markerJson);
        JsonElement markerRoot = marker.RootElement;
        Assert.False(markerRoot.TryGetProperty("pages", out _));
        Assert.True(
            !markerRoot.TryGetProperty("schemaVersion", out JsonElement markerVersion)
                || markerVersion.GetInt32() == 1
        );
        Assert.Equal(_profile.Name, markerRoot.GetProperty("name").GetString());
        Assert.Equal(
            (int)_profile.ScalingFactor,
            markerRoot.GetProperty("scalingFactor").GetInt32()
        );

        // The rows persisted after the satisfied mark mirror the marker: one row per page with the
        // worker side, a timestamp and the descriptor's entry names, and the unknown enums stored
        // as NULL rather than 0.
        List<ChapterPageUpscale> rows = await context
            .ChapterPageUpscales.AsNoTracking()
            .Where(p => p.ChapterId == _chapterId)
            .OrderBy(p => p.PageIndex)
            .ToListAsync(TestContext.Current.CancellationToken);
        Assert.Equal(new[] { 0, 1 }, rows.Select(r => r.PageIndex).ToArray());
        Assert.All(rows, r =>
        {
            Assert.Equal(UpscaleExecutionSide.Worker, r.ExecutionSide);
            Assert.NotNull(r.UpscaledAtUtc);
            Assert.Null(r.Model);
            Assert.Null(r.ScaleFactor);
            Assert.Null(r.CompressionFormat);
            Assert.Null(r.Quality);
        });
        Assert.Equal("001.jpg", rows[0].SourceEntryName);
        Assert.Equal("001.webp", rows[0].OutputEntryName);
        Assert.Equal("002.jpg", rows[1].SourceEntryName);
        Assert.Equal("002.webp", rows[1].OutputEntryName);
        ChapterUpscaleSyncState syncState = await context
            .ChapterUpscaleSyncStates.AsNoTracking()
            .SingleAsync(s => s.ChapterId == _chapterId, TestContext.Current.CancellationToken);
        Assert.Equal(ChapterUpscaleSyncStatus.Synced, syncState.Status);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ChapterRowDeletedBeforeGuardedMark_DiscardsCreatedDestinationAndEnqueuesNoIntegrityRecovery()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        _chapterRowUpdate.Arm(async () =>
        {
            await using ApplicationDbContext concurrent = await _database.CreateContextAsync(ct);
            Chapter row = await concurrent.Chapters.SingleAsync(c => c.Id == _chapterId, ct);
            concurrent.Chapters.Remove(row);
            await concurrent.SaveChangesAsync(ct);
        });

        var client = new RemoteUpscalingServiceClient(_channel);
        var worker = new FakeWorkerClient();
        var sut = CreatePageStreamClient(worker);

        await sut.RunAsync(client, _taskId, _profile, ct);

        Assert.Equal(1, _chapterRowUpdate.TriggeredCount);
        // The row was deleted after the publish. This run created the destination itself, so the
        // run removes it under the still-held mark batch instead of preserving an artifact for an
        // intentionally deleted chapter — the integrity orphan scan would otherwise create a
        // chapter entity for the orphaned file and resurrect the chapter.
        Assert.False(File.Exists(_upscaledPath));
        // Pre-existing data is untouched: the not-upscaled source archive still exists.
        Assert.True(File.Exists(_sourcePath));
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.False(await verify.Chapters.AnyAsync(c => c.Id == _chapterId, ct));
        PersistedTask task = await verify.PersistedTasks.FirstAsync(t => t.Id == _taskId, ct);
        Assert.Equal(PersistedTaskStatus.Completed, task.Status);
        // No integrity recovery is scheduled for the intentionally deleted chapter.
        List<PersistedTask> allTasks = await verify.PersistedTasks.AsNoTracking().ToListAsync(ct);
        Assert.DoesNotContain(allTasks, t => t.Data is LibraryIntegrityCheckTask);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ChapterRowRenamedBeforeGuardedMark_PreservesRenameAndDiscardsCreatedDestinationWithoutRecovery()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        const string renamedSeries = "Renamed Series";
        string renamedRelative = Path.Combine(renamedSeries, "Chapter 1-renamed.cbz");

        _chapterRowUpdate.Arm(async () =>
        {
            await using ApplicationDbContext concurrent = await _database.CreateContextAsync(ct);
            Chapter row = await concurrent.Chapters.SingleAsync(c => c.Id == _chapterId, ct);
            row.FileName = "Chapter 1-renamed.cbz";
            row.RelativePath = renamedRelative;
            await concurrent.SaveChangesAsync(ct);
        });

        var client = new RemoteUpscalingServiceClient(_channel);
        var worker = new FakeWorkerClient();
        var sut = CreatePageStreamClient(worker);

        await sut.RunAsync(client, _taskId, _profile, ct);

        Assert.Equal(1, _chapterRowUpdate.TriggeredCount);
        // The row was renamed after the publish: this run's created destination no longer matches
        // the row's identity, so the run removes it under the still-held mark batch instead of
        // preserving an orphan the integrity scan could turn into a duplicate chapter entity.
        // The rename itself survives and the chapter is left un-upscaled.
        Assert.False(File.Exists(_upscaledPath));
        Assert.True(File.Exists(_sourcePath));
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter chapter = await verify
            .Chapters.Include(c => c.Manga)
            .SingleAsync(c => c.Id == _chapterId, ct);
        Assert.Equal(renamedRelative, chapter.RelativePath);
        Assert.Equal("Chapter 1-renamed.cbz", chapter.FileName);
        Assert.False(chapter.IsUpscaled);
        Assert.Null(chapter.UpscalerProfileId);
        PersistedTask task = await verify.PersistedTasks.FirstAsync(t => t.Id == _taskId, ct);
        Assert.Equal(PersistedTaskStatus.Completed, task.Status);
        // No integrity recovery is scheduled: the stale destination is gone, not orphaned.
        List<PersistedTask> allTasks = await verify.PersistedTasks.AsNoTracking().ToListAsync(ct);
        Assert.DoesNotContain(allTasks, t => t.Data is LibraryIntegrityCheckTask);
    }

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

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ExistingDestinationWithDifferentPages_IsPreservedAndNewOutputStagedForRecovery()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(Path.GetDirectoryName(_upscaledPath)!);
        using (ZipArchive stale = ZipFile.Open(_upscaledPath, ZipArchiveMode.Create))
        {
            WriteEntry(stale, "001.webp", new byte[] { 9, 9, 9 });
            WriteEntry(stale, "002.webp", new byte[] { 8, 8, 8 });
        }

        int libraryId;
        await using (ApplicationDbContext context = await _database.CreateContextAsync(ct))
        {
            libraryId = await context
                .Libraries.Where(l =>
                    l.MangaSeries.Any(m => m.Chapters.Any(c => c.Id == _chapterId))
                )
                .Select(l => l.Id)
                .FirstAsync(ct);
        }

        var client = new RemoteUpscalingServiceClient(_channel);
        var worker = new FakeWorkerClient();
        var sut = CreatePageStreamClient(worker);

        await sut.RunAsync(client, _taskId, _profile, ct);

        Assert.Equal(2, worker.ProcessedPages);
        // The unverified existing destination is preserved byte-for-byte.
        using (ZipArchive existing = ZipFile.OpenRead(_upscaledPath))
        {
            Assert.Equal(new byte[] { 9, 9, 9 }, ReadEntry(existing, "001.webp"));
            Assert.Equal(new byte[] { 8, 8, 8 }, ReadEntry(existing, "002.webp"));
        }

        // The worker's assembled output is preserved at a durable staged sibling.
        string[] staged = Directory.GetFiles(
            Path.GetDirectoryName(_upscaledPath)!,
            ".miwu-staged-*"
        );
        string stagedPath = Assert.Single(staged);
        using (ZipArchive stagedZip = ZipFile.OpenRead(stagedPath))
        {
            Assert.Equal(new byte[] { 3, 2, 1 }, ReadEntry(stagedZip, "001.webp"));
            Assert.Equal(new byte[] { 6, 5, 4 }, ReadEntry(stagedZip, "002.webp"));
            Assert.Contains(stagedZip.Entries, e => e.FullName == "upscaler.json");
        }

        await _metadata
            .DidNotReceive()
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter verified = await verify
            .Chapters.Include(c => c.Manga)
            .FirstAsync(c => c.Id == _chapterId, ct);
        Assert.False(verified.IsUpscaled);
        PersistedTask task = await verify.PersistedTasks.FirstAsync(t => t.Id == _taskId, ct);
        Assert.Equal(PersistedTaskStatus.Completed, task.Status);
        List<PersistedTask> allTasks = await verify.PersistedTasks.AsNoTracking().ToListAsync(ct);
        Assert.Contains(allTasks, t =>
            t.Data is LibraryIntegrityCheckTask check
            && check.LibraryId == libraryId
            && t.Status == PersistedTaskStatus.Pending
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ExistingEqualButUnverifiedDestination_IsPreservedAndNewOutputStaged()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(Path.GetDirectoryName(_upscaledPath)!);
        // Same page stems (so the old page-name equality guard would have adopted/replaced it) but
        // no valid upscaler marker or matching chapter metadata.
        using (ZipArchive stale = ZipFile.Open(_upscaledPath, ZipArchiveMode.Create))
        {
            WriteEntry(stale, "001.webp", new byte[] { 9, 9, 9 });
            WriteEntry(stale, "002.webp", new byte[] { 8, 8, 8 });
        }

        _metadata.PagesEqualAsync(_sourcePath, _upscaledPath).Returns(true);

        var client = new RemoteUpscalingServiceClient(_channel);
        var worker = new FakeWorkerClient();
        var sut = CreatePageStreamClient(worker);

        await sut.RunAsync(client, _taskId, _profile, ct);

        using (ZipArchive existing = ZipFile.OpenRead(_upscaledPath))
        {
            Assert.Equal(new byte[] { 9, 9, 9 }, ReadEntry(existing, "001.webp"));
            Assert.Equal(new byte[] { 8, 8, 8 }, ReadEntry(existing, "002.webp"));
        }

        string[] staged = Directory.GetFiles(
            Path.GetDirectoryName(_upscaledPath)!,
            ".miwu-staged-*"
        );
        string stagedPath = Assert.Single(staged);
        using (ZipArchive stagedZip = ZipFile.OpenRead(stagedPath))
        {
            Assert.Equal(new byte[] { 3, 2, 1 }, ReadEntry(stagedZip, "001.webp"));
            Assert.Equal(new byte[] { 6, 5, 4 }, ReadEntry(stagedZip, "002.webp"));
        }

        await _metadata
            .DidNotReceive()
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter verified = await verify
            .Chapters.Include(c => c.Manga)
            .FirstAsync(c => c.Id == _chapterId, ct);
        Assert.False(verified.IsUpscaled);
        PersistedTask task = await verify.PersistedTasks.FirstAsync(t => t.Id == _taskId, ct);
        Assert.Equal(PersistedTaskStatus.Completed, task.Status);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task IntentionalReupscale_WithNewProfile_ReplacesVerifiedPreviousArchiveWithRecoverableBackup()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(Path.GetDirectoryName(_upscaledPath)!);
        WriteCbz(
            _upscaledPath,
            new[] { ("001.webp", ValidWebpPage(9)), ("002.webp", ValidWebpPage(8)) },
            ComicInfoXml("Series", "Chapter 1", "1"),
            ValidUpscalerJson
        );

        var newProfile = new SharedUpscalerProfile
        {
            Name = "Updated profile",
            CompressionFormat = SharedCompressionFormat.Webp,
            ScalingFactor = SharedScaleFactor.TwoX,
            Quality = 75,
        };
        int reupscaleTaskId;
        await using (ApplicationDbContext context = await _database.CreateContextAsync(ct))
        {
            context.UpscalerProfiles.Add(newProfile);
            Chapter chapter = await context.Chapters.FirstAsync(c => c.Id == _chapterId, ct);
            chapter.IsUpscaled = true;
            chapter.UpscalerProfileId = _profile.Id;
            await context.SaveChangesAsync(ct);

            var task = new PersistedTask
            {
                Data = new UpscaleTask
                {
                    ChapterId = _chapterId,
                    UpscalerProfileId = newProfile.Id,
                    UpdateIfProfileNew = true,
                },
                Status = PersistedTaskStatus.Pending,
            };
            context.PersistedTasks.Add(task);
            await context.SaveChangesAsync(ct);
            reupscaleTaskId = task.Id;
        }

        var client = new RemoteUpscalingServiceClient(_channel);
        var worker = new FakeWorkerClient();
        var sut = CreatePageStreamClient(worker);

        await sut.RunAsync(client, reupscaleTaskId, newProfile, ct);

        Assert.Equal(2, worker.ProcessedPages);
        using (ZipArchive result = ZipFile.OpenRead(_upscaledPath))
        {
            Assert.Equal(new byte[] { 3, 2, 1 }, ReadEntry(result, "001.webp"));
            Assert.Equal(new byte[] { 6, 5, 4 }, ReadEntry(result, "002.webp"));
        }

        // The previous verified upscale is preserved in a durable backup sibling.
        string[] backups = Directory.GetFiles(
            Path.GetDirectoryName(_upscaledPath)!,
            ".miwu-backup-*"
        );
        string backupPath = Assert.Single(backups);
        using (ZipArchive backup = ZipFile.OpenRead(backupPath))
        {
            Assert.Equal(ValidWebpPage(9), ReadEntry(backup, "001.webp"));
            Assert.Equal(ValidWebpPage(8), ReadEntry(backup, "002.webp"));
        }

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter verified = await verify
            .Chapters.Include(c => c.Manga)
            .FirstAsync(c => c.Id == _chapterId, ct);
        Assert.True(verified.IsUpscaled);
        Assert.Equal(newProfile.Id, verified.UpscalerProfileId);
        PersistedTask persistedTask = await verify.PersistedTasks.FirstAsync(
            t => t.Id == reupscaleTaskId,
            ct
        );
        Assert.Equal(PersistedTaskStatus.Completed, persistedTask.Status);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task IntentionalReupscale_WithUnverifiedExistingDestination_PreservesItAndStagesNewOutput()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(Path.GetDirectoryName(_upscaledPath)!);
        using (ZipArchive stale = ZipFile.Open(_upscaledPath, ZipArchiveMode.Create))
        {
            WriteEntry(stale, "001.webp", new byte[] { 9, 9, 9 });
            WriteEntry(stale, "002.webp", new byte[] { 8, 8, 8 });
        }

        var newProfile = new SharedUpscalerProfile
        {
            Name = "Updated profile",
            CompressionFormat = SharedCompressionFormat.Webp,
            ScalingFactor = SharedScaleFactor.TwoX,
            Quality = 75,
        };
        int reupscaleTaskId;
        await using (ApplicationDbContext context = await _database.CreateContextAsync(ct))
        {
            context.UpscalerProfiles.Add(newProfile);
            await context.SaveChangesAsync(ct);
            var task = new PersistedTask
            {
                Data = new UpscaleTask
                {
                    ChapterId = _chapterId,
                    UpscalerProfileId = newProfile.Id,
                    UpdateIfProfileNew = true,
                },
                Status = PersistedTaskStatus.Pending,
            };
            context.PersistedTasks.Add(task);
            await context.SaveChangesAsync(ct);
            reupscaleTaskId = task.Id;
        }

        var client = new RemoteUpscalingServiceClient(_channel);
        var worker = new FakeWorkerClient();
        var sut = CreatePageStreamClient(worker);

        await sut.RunAsync(client, reupscaleTaskId, newProfile, ct);

        using (ZipArchive existing = ZipFile.OpenRead(_upscaledPath))
        {
            Assert.Equal(new byte[] { 9, 9, 9 }, ReadEntry(existing, "001.webp"));
            Assert.Equal(new byte[] { 8, 8, 8 }, ReadEntry(existing, "002.webp"));
        }

        string[] staged = Directory.GetFiles(
            Path.GetDirectoryName(_upscaledPath)!,
            ".miwu-staged-*"
        );
        string stagedPath = Assert.Single(staged);
        using (ZipArchive stagedZip = ZipFile.OpenRead(stagedPath))
        {
            Assert.Equal(new byte[] { 3, 2, 1 }, ReadEntry(stagedZip, "001.webp"));
            Assert.Equal(new byte[] { 6, 5, 4 }, ReadEntry(stagedZip, "002.webp"));
        }

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter verified = await verify
            .Chapters.Include(c => c.Manga)
            .FirstAsync(c => c.Id == _chapterId, ct);
        Assert.False(verified.IsUpscaled);
        PersistedTask persistedTask = await verify.PersistedTasks.FirstAsync(
            t => t.Id == reupscaleTaskId,
            ct
        );
        Assert.Equal(PersistedTaskStatus.Completed, persistedTask.Status);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AssembleAfterRename_AdoptsValidRenamedTargetWithoutOverwritingIt()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        const string newSeries = "New Series";
        string newRelative = Path.Combine(newSeries, "Chapter 1.cbz");
        string newSource = Path.Combine(_root, "not_upscaled", newRelative);
        string newDestination = Path.Combine(_root, "upscaled", newRelative);

        // A rename moved the original and adopted a valid upscaled archive at the new title path.
        Directory.CreateDirectory(Path.GetDirectoryName(newSource)!);
        File.Move(_sourcePath, newSource);
        Directory.CreateDirectory(Path.GetDirectoryName(newDestination)!);
        using (ZipArchive zip = ZipFile.Open(newDestination, ZipArchiveMode.Create))
        {
            WriteEntry(zip, "001.webp", ValidWebpPage(9));
            WriteEntry(zip, "002.webp", ValidWebpPage(8));
            WriteEntry(
                zip,
                "ComicInfo.xml",
                Encoding.UTF8.GetBytes(ComicInfoXml(newSeries, "Chapter 1", "1"))
            );
            WriteEntry(zip, "upscaler.json", Encoding.UTF8.GetBytes(ValidUpscalerJson));
        }

        await using (ApplicationDbContext context = await _database.CreateContextAsync(ct))
        {
            Chapter chapter = await context
                .Chapters.Include(c => c.Manga)
                .FirstAsync(c => c.Id == _chapterId, ct);
            chapter.RelativePath = newRelative;
            chapter.Manga.PrimaryTitle = newSeries;
            await context.SaveChangesAsync(ct);
        }

        _metadata.PagesEqualAsync(newSource, newDestination).Returns(true);
        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(newDestination)
            .Returns(Task.FromResult(new ExtractedMetadata("Old Series", "Chapter 1", "1")));

        var client = new RemoteUpscalingServiceClient(_channel);
        var worker = new FakeWorkerClient();
        var sut = CreatePageStreamClient(worker);

        await sut.RunAsync(client, _taskId, _profile, ct);

        // The worker's assembled output (reversed bytes) must not replace the valid adopted archive.
        Assert.False(File.Exists(_upscaledPath));
        Assert.True(File.Exists(newDestination));
        using ZipArchive result = ZipFile.OpenRead(newDestination);
        Assert.Equal(ValidWebpPage(9), ReadEntry(result, "001.webp"));
        Assert.Equal(ValidWebpPage(8), ReadEntry(result, "002.webp"));
        await _metadata
            .Received(1)
            .WriteComicInfoAsync(
                newDestination,
                Arg.Is<ExtractedMetadata>(m => m.Series == newSeries)
            );

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter verified = await verify
            .Chapters.Include(c => c.Manga)
            .FirstAsync(c => c.Id == _chapterId, ct);
        Assert.Equal(newRelative, verified.RelativePath);
        Assert.Equal(newSeries, verified.Manga.PrimaryTitle);
        Assert.True(verified.IsUpscaled);
        PersistedTask task = await verify.PersistedTasks.FirstAsync(t => t.Id == _taskId, ct);
        Assert.Equal(PersistedTaskStatus.Completed, task.Status);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AssemblesAtNewTitlePath_WhenRenameCommitsDuringFinalPageUpload()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var realMetadata = new MetadataHandlingService(
            Substitute.For<ILogger<MetadataHandlingService>>(),
            new GenericFileSystem()
        );
        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(ci => realMetadata.GetSeriesAndTitleFromComicInfoAsync(ci.Arg<string>()));
        _metadata
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>())
            .Returns(ci =>
                realMetadata.WriteComicInfoAsync(
                    ci.ArgAt<string>(0),
                    ci.ArgAt<ExtractedMetadata>(1)
                )
            );

        const string newSeries = "New Series";
        string newRelative = Path.Combine(newSeries, "Chapter 1.cbz");
        string newSource = Path.Combine(_root, "not_upscaled", newRelative);
        string newDestination = Path.Combine(_root, "upscaled", newRelative);

        // The final page's UploadPage RPC resolves its PageContext while the chapter is still under
        // the old title. Commit the rename from inside the page commit (after that resolution, before
        // finalize/assembly) so assembly must reload the chapter and fall back to the new source path.
        var spoolStore = (HookedPageSpoolStore)_app.Services.GetRequiredService<IPageSpoolStore>();
        bool renamed = false;
        spoolStore.OnPageCommitted = pageIndex =>
        {
            if (pageIndex != 1 || renamed)
            {
                return;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(newSource)!);
            File.Move(_sourcePath, newSource);
            using ApplicationDbContext context = _database.CreateContext();
            Chapter chapter = context.Chapters.Include(c => c.Manga).First(c => c.Id == _chapterId);
            chapter.RelativePath = newRelative;
            chapter.Manga.PrimaryTitle = newSeries;
            context.SaveChanges();
            renamed = true;
        };

        var client = new RemoteUpscalingServiceClient(_channel);
        var worker = new FakeWorkerClient();
        var sut = CreatePageStreamClient(worker);

        await sut.RunAsync(client, _taskId, _profile, ct);

        Assert.True(renamed);
        Assert.False(File.Exists(_sourcePath));
        Assert.True(File.Exists(newSource));
        Assert.False(File.Exists(_upscaledPath));
        Assert.True(File.Exists(newDestination));

        using ZipArchive result = ZipFile.OpenRead(newDestination);
        Assert.Equal(new byte[] { 3, 2, 1 }, ReadEntry(result, "001.webp"));
        Assert.Equal(new byte[] { 6, 5, 4 }, ReadEntry(result, "002.webp"));
        Assert.Contains(result.Entries, e => e.FullName == "upscaler.json");
        ExtractedMetadata metadata = await realMetadata.GetSeriesAndTitleFromComicInfoAsync(
            newDestination
        );
        Assert.Equal(newSeries, metadata.Series);

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter verified = await verify
            .Chapters.Include(c => c.Manga)
            .FirstAsync(c => c.Id == _chapterId, ct);
        Assert.Equal(newRelative, verified.RelativePath);
        Assert.Equal(newSeries, verified.Manga.PrimaryTitle);
        Assert.True(verified.IsUpscaled);
        PersistedTask task = await verify.PersistedTasks.FirstAsync(t => t.Id == _taskId, ct);
        Assert.Equal(PersistedTaskStatus.Completed, task.Status);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AdoptsRenamedTargetAgainstStillExistingOldSource_WhenDbRenamePrecedesOriginalMove()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        const string newSeries = "New Series";
        string newRelative = Path.Combine(newSeries, "Chapter 1.cbz");
        string newSource = Path.Combine(_root, "not_upscaled", newRelative);
        string newDestination = Path.Combine(_root, "upscaled", newRelative);

        // A valid adopted archive already exists at the new-title path.
        Directory.CreateDirectory(Path.GetDirectoryName(newDestination)!);
        using (ZipArchive zip = ZipFile.Open(newDestination, ZipArchiveMode.Create))
        {
            WriteEntry(zip, "001.webp", ValidWebpPage(9));
            WriteEntry(zip, "002.webp", ValidWebpPage(8));
            WriteEntry(
                zip,
                "ComicInfo.xml",
                Encoding.UTF8.GetBytes(ComicInfoXml(newSeries, "Chapter 1", "1"))
            );
            WriteEntry(zip, "upscaler.json", Encoding.UTF8.GetBytes(ValidUpscalerJson));
        }

        // Production rename order commits the DB row before moving the original. During the final
        // page upload (after the old PageContext was resolved), update the DB title/RelativePath but
        // deliberately leave the old original in place; the new NotUpscaledFullPath does not exist.
        var spoolStore = (HookedPageSpoolStore)_app.Services.GetRequiredService<IPageSpoolStore>();
        bool renamed = false;
        spoolStore.OnPageCommitted = pageIndex =>
        {
            if (pageIndex != 1 || renamed)
            {
                return;
            }

            using ApplicationDbContext context = _database.CreateContext();
            Chapter chapter = context.Chapters.Include(c => c.Manga).First(c => c.Id == _chapterId);
            chapter.RelativePath = newRelative;
            chapter.Manga.PrimaryTitle = newSeries;
            context.SaveChanges();
            renamed = true;
        };

        // Equality must be checked against the old source path actually used for assembly, not the
        // not-yet-moved new path.
        _metadata.PagesEqualAsync(_sourcePath, newDestination).Returns(true);
        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(newDestination)
            .Returns(Task.FromResult(new ExtractedMetadata("Old Series", "Chapter 1", "1")));

        var client = new RemoteUpscalingServiceClient(_channel);
        var worker = new FakeWorkerClient();
        var sut = CreatePageStreamClient(worker);

        await sut.RunAsync(client, _taskId, _profile, ct);

        Assert.True(renamed);
        Assert.True(File.Exists(_sourcePath));
        Assert.False(File.Exists(newSource));
        Assert.True(File.Exists(newDestination));
        Assert.False(File.Exists(_upscaledPath));

        // The valid adopted target keeps its bytes; the worker's output must not replace it.
        using ZipArchive result = ZipFile.OpenRead(newDestination);
        Assert.Equal(ValidWebpPage(9), ReadEntry(result, "001.webp"));
        Assert.Equal(ValidWebpPage(8), ReadEntry(result, "002.webp"));
        await _metadata
            .Received(1)
            .WriteComicInfoAsync(
                newDestination,
                Arg.Is<ExtractedMetadata>(m => m.Series == newSeries)
            );

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter verified = await verify
            .Chapters.Include(c => c.Manga)
            .FirstAsync(c => c.Id == _chapterId, ct);
        Assert.Equal(newRelative, verified.RelativePath);
        Assert.Equal(newSeries, verified.Manga.PrimaryTitle);
        Assert.True(verified.IsUpscaled);
        PersistedTask task = await verify.PersistedTasks.FirstAsync(t => t.Id == _taskId, ct);
        Assert.Equal(PersistedTaskStatus.Completed, task.Status);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AssemblesAndReconcilesToNewTitle_WhenRenameCommitsDuringReconcileMetadataRead()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        const string newSeries = "New Series";
        string newRelative = Path.Combine(newSeries, "Chapter 1.cbz");
        string newSource = Path.Combine(_root, "not_upscaled", newRelative);
        string newDestination = Path.Combine(_root, "upscaled", newRelative);
        var realMetadata = new MetadataHandlingService(
            Substitute.For<ILogger<MetadataHandlingService>>(),
            new GenericFileSystem()
        );
        bool renamed = false;

        async Task<ExtractedMetadata> ReadMetadataAsync(string path)
        {
            if (!renamed && path == _upscaledPath)
            {
                renamed = true;
                await CommitRenameDbAndOriginalAsync(ct, newRelative, newSeries);
            }

            return await realMetadata.GetSeriesAndTitleFromComicInfoAsync(path);
        }

        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(ci => ReadMetadataAsync(ci.Arg<string>()));
        _metadata
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>())
            .Returns(ci =>
                realMetadata.WriteComicInfoAsync(
                    ci.ArgAt<string>(0),
                    ci.ArgAt<ExtractedMetadata>(1)
                )
            );

        var client = new RemoteUpscalingServiceClient(_channel);
        var worker = new FakeWorkerClient();
        var sut = CreatePageStreamClient(worker);

        await sut.RunAsync(client, _taskId, _profile, ct);

        Assert.True(renamed);
        Assert.True(File.Exists(newSource));
        Assert.False(File.Exists(_sourcePath));
        Assert.True(File.Exists(newDestination));
        Assert.False(File.Exists(_upscaledPath));
        Assert.False(Directory.Exists(Path.GetDirectoryName(_upscaledPath)!));

        using (ZipArchive result = ZipFile.OpenRead(newDestination))
        {
            Assert.Equal(new byte[] { 3, 2, 1 }, ReadEntry(result, "001.webp"));
            Assert.Equal(new byte[] { 6, 5, 4 }, ReadEntry(result, "002.webp"));
            Assert.Contains(result.Entries, e => e.FullName == "upscaler.json");
        }

        ExtractedMetadata metadata = await realMetadata.GetSeriesAndTitleFromComicInfoAsync(
            newDestination
        );
        Assert.Equal(newSeries, metadata.Series);

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter verified = await verify
            .Chapters.Include(c => c.Manga)
            .FirstAsync(c => c.Id == _chapterId, ct);
        Assert.Equal(newRelative, verified.RelativePath);
        Assert.Equal(newSeries, verified.Manga.PrimaryTitle);
        Assert.True(verified.IsUpscaled);
        PersistedTask task = await verify.PersistedTasks.FirstAsync(t => t.Id == _taskId, ct);
        Assert.Equal(PersistedTaskStatus.Completed, task.Status);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ConflictAfterAssembly_PreservesBothDifferingFilesAndEnqueuesIntegrityRecovery()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        const string newSeries = "New Series";
        string newRelative = Path.Combine(newSeries, "Chapter 1.cbz");
        string newSource = Path.Combine(_root, "not_upscaled", newRelative);
        string newDestination = Path.Combine(_root, "upscaled", newRelative);
        byte[] adoptedPage1 = [9, 9, 9];
        byte[] adoptedPage2 = [8, 8, 8];
        bool renamed = false;

        async Task<ExtractedMetadata> ReadMetadataAsync(string path)
        {
            if (!renamed && path == _upscaledPath)
            {
                renamed = true;
                // The rename commits after assembly and a different adopted archive already sits at
                // the new canonical path; the committed output stays at the old path.
                await CommitRenameDbAndOriginalAndAdoptedTargetAsync(
                    ct,
                    newRelative,
                    newSeries,
                    newDestination,
                    adoptedPage1,
                    adoptedPage2
                );
            }

            // Matches the old series so the reconciliation does not rewrite old-path metadata bytes.
            return new ExtractedMetadata("Series", "Chapter 1", "1");
        }

        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(ci => ReadMetadataAsync(ci.Arg<string>()));

        int libraryId;
        await using (ApplicationDbContext context = await _database.CreateContextAsync(ct))
        {
            libraryId = await context
                .Libraries.Where(l =>
                    l.MangaSeries.Any(m => m.Chapters.Any(c => c.Id == _chapterId))
                )
                .Select(l => l.Id)
                .FirstAsync(ct);
        }

        var client = new RemoteUpscalingServiceClient(_channel);
        var worker = new FakeWorkerClient();
        var sut = CreatePageStreamClient(worker);

        await sut.RunAsync(client, _taskId, _profile, ct);

        Assert.True(renamed);
        Assert.True(File.Exists(newSource));
        Assert.False(File.Exists(_sourcePath));
        Assert.True(File.Exists(newDestination));
        Assert.True(File.Exists(_upscaledPath));

        using (ZipArchive target = ZipFile.OpenRead(newDestination))
        {
            Assert.Equal(adoptedPage1, ReadEntry(target, "001.webp"));
            Assert.Equal(adoptedPage2, ReadEntry(target, "002.webp"));
        }

        using (ZipArchive output = ZipFile.OpenRead(_upscaledPath))
        {
            Assert.Equal(new byte[] { 3, 2, 1 }, ReadEntry(output, "001.webp"));
            Assert.Equal(new byte[] { 6, 5, 4 }, ReadEntry(output, "002.webp"));
            Assert.Contains(output.Entries, e => e.FullName == "upscaler.json");
        }

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter verified = await verify
            .Chapters.Include(c => c.Manga)
            .FirstAsync(c => c.Id == _chapterId, ct);
        Assert.Equal(newSeries, verified.Manga.PrimaryTitle);
        Assert.Equal(newRelative, verified.RelativePath);
        // Never falsely marked upscaled on an unreconciled conflict.
        Assert.False(verified.IsUpscaled);
        PersistedTask task = await verify.PersistedTasks.FirstAsync(t => t.Id == _taskId, ct);
        Assert.Equal(PersistedTaskStatus.Completed, task.Status);

        List<PersistedTask> allTasks = await verify.PersistedTasks.AsNoTracking().ToListAsync(ct);
        Assert.Contains(allTasks, t =>
            t.Data is LibraryIntegrityCheckTask check
            && check.LibraryId == libraryId
            && t.Status == PersistedTaskStatus.Pending
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task EqualUpscaledAndNotUpscaledRoots_RefusesToAssembleOverOriginalAndFailsTask()
    {
        await AssertRemoteUpscaledRootAliasIsRefusedAsync(Path.Combine(_root, "not_upscaled"));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task SymlinkedUpscaledRootToNotUpscaledRoot_RefusesToAssembleOverOriginalAndFailsTask()
    {
        Assert.SkipWhen(
            OperatingSystem.IsWindows(),
            "Symbolic links require elevated privileges on Windows."
        );

        string linkedUpscaledRoot = Path.Combine(_root, "upscaled-link");
        if (!TryCreateDirectoryLink(linkedUpscaledRoot, Path.Combine(_root, "not_upscaled")))
        {
            Assert.Skip("Symbolic links are not supported in this environment.");
        }

        await AssertRemoteUpscaledRootAliasIsRefusedAsync(linkedUpscaledRoot);
    }

    private async Task AssertRemoteUpscaledRootAliasIsRefusedAsync(string aliasedUpscaledRoot)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        byte[] originalBytes = await File.ReadAllBytesAsync(_sourcePath, ct);

        int libraryId;
        await using (ApplicationDbContext context = await _database.CreateContextAsync(ct))
        {
            Library library = await context.Libraries.FirstAsync(
                l => l.MangaSeries.Any(m => m.Chapters.Any(c => c.Id == _chapterId)),
                ct
            );
            libraryId = library.Id;
            library.UpscaledLibraryPath = aliasedUpscaledRoot;
            await context.SaveChangesAsync(ct);
        }

        var client = new RemoteUpscalingServiceClient(_channel);
        var worker = new FakeWorkerClient();
        var sut = CreatePageStreamClient(worker);

        try
        {
            await sut.RunAsync(client, _taskId, _profile, ct);
        }
        catch (Exception)
        {
            // The worker may surface the server-side task failure as an RPC error; the persisted
            // state and untouched original below are what this test asserts.
        }

        Assert.Equal(originalBytes, await File.ReadAllBytesAsync(_sourcePath, ct));
        Assert.False(File.Exists(_upscaledPath));
        await _metadata.DidNotReceive().PagesEqualAsync(Arg.Any<string?>(), Arg.Any<string?>());
        await _metadata
            .DidNotReceive()
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter verified = await verify
            .Chapters.Include(c => c.Manga)
            .FirstAsync(c => c.Id == _chapterId, ct);
        Assert.False(verified.IsUpscaled);
        PersistedTask task = await verify.PersistedTasks.FirstAsync(t => t.Id == _taskId, ct);
        Assert.Equal(PersistedTaskStatus.Failed, task.Status);
        List<PersistedTask> allTasks = await verify.PersistedTasks.AsNoTracking().ToListAsync(ct);
        Assert.DoesNotContain(allTasks, t =>
            t.Data is LibraryIntegrityCheckTask check && check.LibraryId == libraryId
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CrossChapterInternalSymlink_IsRefusedAndPreservesBothOriginalsWithoutMetadata()
    {
        Assert.SkipWhen(
            OperatingSystem.IsWindows(),
            "Symbolic links require elevated privileges on Windows."
        );
        CancellationToken ct = TestContext.Current.CancellationToken;
        string otherOriginal = Path.Combine(_root, "not_upscaled", "Series", "Other.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(otherOriginal)!);
        CreateSourceCbz(otherOriginal);
        byte[] otherOriginalBytes = await File.ReadAllBytesAsync(otherOriginal, ct);

        int otherChapterId;
        await using (ApplicationDbContext seed = await _database.CreateContextAsync(ct))
        {
            Library library = await seed
                .Libraries.Include(l => l.MangaSeries)
                    .ThenInclude(m => m.Chapters)
                .FirstAsync(
                    l => l.MangaSeries.Any(m => m.Chapters.Any(c => c.Id == _chapterId)),
                    ct
                );
            Manga manga = library.MangaSeries.First(m => m.Chapters.Any(c => c.Id == _chapterId));
            var other = new Chapter
            {
                Manga = manga,
                FileName = "Other.cbz",
                RelativePath = Path.Combine("Series", "Other.cbz"),
            };
            seed.Chapters.Add(other);
            await seed.SaveChangesAsync(ct);
            otherChapterId = other.Id;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(_upscaledPath)!);
        bool linked = TryCreateFileLink(_upscaledPath, otherOriginal);
        Assert.SkipWhen(!linked, "Symbolic links are not supported in this environment.");
        Assert.NotNull(new FileInfo(_upscaledPath).LinkTarget);

        var client = new RemoteUpscalingServiceClient(_channel);
        var worker = new FakeWorkerClient();
        var sut = CreatePageStreamClient(worker);

        try
        {
            await sut.RunAsync(client, _taskId, _profile, ct);
        }
        catch (Exception)
        {
            // The worker may surface the server-side task failure; persisted/untouched files are
            // what this test asserts.
        }

        Assert.True(File.Exists(_upscaledPath));
        Assert.NotNull(new FileInfo(_upscaledPath).LinkTarget);
        Assert.Equal(otherOriginalBytes, await File.ReadAllBytesAsync(otherOriginal, ct));
        await _metadata
            .DidNotReceive()
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
        await _metadata.DidNotReceive().GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>());

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter verified = await verify
            .Chapters.Include(c => c.Manga)
            .FirstAsync(c => c.Id == _chapterId, ct);
        Assert.False(verified.IsUpscaled);
        Chapter verifiedOther = await verify
            .Chapters.Include(c => c.Manga)
            .FirstAsync(c => c.Id == otherChapterId, ct);
        Assert.Equal("Series/Other.cbz", verifiedOther.RelativePath.Replace('\\', '/'));
        PersistedTask task = await verify.PersistedTasks.FirstAsync(t => t.Id == _taskId, ct);
        Assert.Equal(PersistedTaskStatus.Failed, task.Status);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task GetPageManifest_ReturnsAttemptIdDurableSpoolAndPipelineFingerprint()
    {
        var client = new RemoteUpscalingServiceClient(_channel);
        RemotePageManifestResponse manifest = await client.GetPageManifestAsync(
            new RemotePageManifestRequest
            {
                TaskId = _taskId,
                EngineIdentity = UpscalerEngineIdentity,
            },
            cancellationToken: TestContext.Current.CancellationToken
        );

        PageStreamSpool spool = _app.Services.GetRequiredService<PageStreamSpool>();
        PageStreamSession? session = spool.TryGetSession(_taskId);
        Assert.NotNull(session);
        Assert.NotEmpty(manifest.AttemptId);
        Assert.Equal(session!.AttemptId, manifest.AttemptId);
        Assert.True(manifest.DurableSpool);
        Assert.True(manifest.HasSpoolCommittedBytes);
        Assert.Equal(0L, manifest.SpoolCommittedBytes);
        Assert.True(manifest.HasSpoolMaxTaskBytes);
        Assert.Equal(PageStreamSpool.MaxTaskBytes, manifest.SpoolMaxTaskBytes);
        Assert.Equal(
            PageSpoolPipelineFingerprint.Compute(
                manifest.TaskIdentity,
                UpscalerEngineIdentity,
                manifest
                    .Pages.Select(p => new SpoolPageDescriptor(p.Index, p.SourceName, p.OutputName))
                    .ToList()
            ),
            manifest.PipelineFingerprint
        );

        // A repeat manifest for the same pipeline adopts the same attempt instead of opening a new
        // one beside it.
        RemotePageManifestResponse second = await client.GetPageManifestAsync(
            new RemotePageManifestRequest
            {
                TaskId = _taskId,
                EngineIdentity = UpscalerEngineIdentity,
            },
            cancellationToken: TestContext.Current.CancellationToken
        );
        Assert.Equal(manifest.AttemptId, second.AttemptId);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task GetPageManifest_ReportsCommittedBytesAfterAnUploadAndAfterRestartAdoption()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        string spoolDirectory = Path.Combine(_root, "metrics-spool");

        await using WebApplication firstApp = await BuildAppAsync(0, spoolDirectory);
        using GrpcChannel firstChannel = CreateChannel(firstApp);
        var firstClient = new RemoteUpscalingServiceClient(firstChannel);
        RemotePageManifestResponse first = await firstClient.GetPageManifestAsync(
            new RemotePageManifestRequest
            {
                TaskId = _taskId,
                EngineIdentity = UpscalerEngineIdentity,
            },
            cancellationToken: token
        );
        Assert.True(first.HasSpoolCommittedBytes);
        Assert.Equal(0L, first.SpoolCommittedBytes);
        Assert.True(first.HasSpoolMaxTaskBytes);
        Assert.Equal(PageStreamSpool.MaxTaskBytes, first.SpoolMaxTaskBytes);

        RemoteUploadPageResponse uploaded = await UploadPageAsync(
            firstClient,
            _taskId,
            0,
            new byte[] { 1, 2, 3 },
            first.TaskIdentity,
            UpscalerEngineIdentity,
            token,
            attemptId: first.AttemptId
        );
        Assert.True(uploaded.Success);

        RemotePageManifestResponse resumed = await firstClient.GetPageManifestAsync(
            new RemotePageManifestRequest
            {
                TaskId = _taskId,
                EngineIdentity = UpscalerEngineIdentity,
            },
            cancellationToken: token
        );
        Assert.Equal(first.AttemptId, resumed.AttemptId);
        Assert.True(resumed.HasSpoolCommittedBytes);
        Assert.Equal(3L, resumed.SpoolCommittedBytes);
        Assert.Equal(first.SpoolMaxTaskBytes, resumed.SpoolMaxTaskBytes);

        // The same accounting survives a restart: the adopted attempt's committed bytes are reported
        // so a resuming worker budgets against them instead of starting from zero.
        firstApp.Services.GetRequiredService<PageStreamSpool>().ShutdownGracefully();
        await using WebApplication secondApp = await BuildAppAsync(0, spoolDirectory);
        using GrpcChannel secondChannel = CreateChannel(secondApp);
        var secondClient = new RemoteUpscalingServiceClient(secondChannel);
        RemotePageManifestResponse adopted = await secondClient.GetPageManifestAsync(
            new RemotePageManifestRequest
            {
                TaskId = _taskId,
                EngineIdentity = UpscalerEngineIdentity,
            },
            cancellationToken: token
        );
        Assert.True(adopted.HasSpoolCommittedBytes);
        Assert.Equal(3L, adopted.SpoolCommittedBytes);
        Assert.Equal(first.SpoolMaxTaskBytes, adopted.SpoolMaxTaskBytes);
        Assert.Contains(0, adopted.CompletedPages);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UploadPage_RejectsAStaleAttemptNonTerminallyWithoutCommittingThePage()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        var client = new RemoteUpscalingServiceClient(_channel);
        RemotePageManifestResponse manifest = await client.GetPageManifestAsync(
            new RemotePageManifestRequest
            {
                TaskId = _taskId,
                EngineIdentity = UpscalerEngineIdentity,
            },
            cancellationToken: token
        );

        RemoteUploadPageResponse response = await UploadPageAsync(
            client,
            _taskId,
            0,
            new byte[] { 1, 2, 3 },
            manifest.TaskIdentity,
            UpscalerEngineIdentity,
            token,
            attemptId: "attempt-that-was-superseded"
        );

        Assert.False(response.Success);
        // A stale attempt is a restart (request a new manifest), not a terminal failure.
        Assert.False(response.Terminal);
        Assert.Contains("attempt", response.Message);
        Assert.Contains("manifest", response.Message);
        AssertPageNotCommitted(0);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UploadPage_AcceptsTheMatchingAttemptIdAndIsIdempotentOnDuplicateUpload()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        var client = new RemoteUpscalingServiceClient(_channel);
        RemotePageManifestResponse manifest = await client.GetPageManifestAsync(
            new RemotePageManifestRequest
            {
                TaskId = _taskId,
                EngineIdentity = UpscalerEngineIdentity,
            },
            cancellationToken: token
        );
        Assert.NotEmpty(manifest.AttemptId);

        RemoteUploadPageResponse first = await UploadPageAsync(
            client,
            _taskId,
            0,
            new byte[] { 1, 2, 3 },
            manifest.TaskIdentity,
            UpscalerEngineIdentity,
            token,
            attemptId: manifest.AttemptId
        );
        Assert.True(first.Success);

        // Byte-identical re-upload of the same page: idempotent, still success, counted once.
        RemoteUploadPageResponse duplicate = await UploadPageAsync(
            client,
            _taskId,
            0,
            new byte[] { 1, 2, 3 },
            manifest.TaskIdentity,
            UpscalerEngineIdentity,
            token,
            attemptId: manifest.AttemptId
        );
        Assert.True(duplicate.Success);

        PageStreamSpool spool = _app.Services.GetRequiredService<PageStreamSpool>();
        PageStreamSession session = spool.TryGetSession(_taskId)!;
        Assert.Equal(
            new[] { 0 },
            spool.GetCompletedPages(session).OrderBy(index => index).ToArray()
        );
        Assert.Equal(3, spool.GetTotalBytes(session));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UploadPageDetection_RejectsAStaleAttemptNonTerminally()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        var client = new RemoteUpscalingServiceClient(_channel);
        RemotePageManifestResponse manifest = await client.GetPageManifestAsync(
            new RemotePageManifestRequest
            {
                TaskId = _detectTaskId,
                EngineIdentity = DetectorEngineIdentity,
            },
            cancellationToken: token
        );
        Assert.NotEmpty(manifest.AttemptId);

        RemoteUploadDetectionResultResponse stale = await client.UploadPageDetectionAsync(
            new RemoteUploadPageDetectionRequest
            {
                TaskId = _detectTaskId,
                PageIndex = 0,
                ResultJson = "{}",
                TaskIdentity = manifest.TaskIdentity,
                EngineIdentity = DetectorEngineIdentity,
                AttemptId = "attempt-that-was-superseded",
            },
            cancellationToken: token
        );
        Assert.False(stale.Success);
        Assert.False(stale.Terminal);
        Assert.Contains("attempt", stale.Message);

        string validJson = JsonSerializer.Serialize(
            new SplitDetectionResult { ImagePath = manifest.Pages[0].SourceName, Count = 0 },
            SharedJsonContext.Default.SplitDetectionResult
        );
        RemoteUploadDetectionResultResponse accepted = await client.UploadPageDetectionAsync(
            new RemoteUploadPageDetectionRequest
            {
                TaskId = _detectTaskId,
                PageIndex = 0,
                ResultJson = validJson,
                TaskIdentity = manifest.TaskIdentity,
                EngineIdentity = DetectorEngineIdentity,
                AttemptId = manifest.AttemptId,
            },
            cancellationToken: token
        );
        Assert.True(accepted.Success);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckConnection_AdvertisesPageSpoolCapabilitiesAndAcceptsALegacyWorker()
    {
        var client = new RemoteUpscalingServiceClient(_channel);
        int expectedCapabilities = (int)(
            UpscalingCapabilities.DurableSpool
            | UpscalingCapabilities.AttemptBoundUploads
            | UpscalingCapabilities.SessionMetrics
            | UpscalingCapabilities.PageUpscaleMetadata
        );

        // A legacy worker advertises capabilities 0; the handshake still succeeds and the server
        // reports its own supported set.
        RemoteCheckConnectionResponse legacy = await client.CheckConnectionAsync(
            new RemoteCheckConnectionRequest
            {
                ProtocolVersion = UpscalingProtocolVersion.Current,
                MinSupportedProtocolVersion = UpscalingProtocolVersion.MinSupported,
                Capabilities = 0,
            },
            cancellationToken: TestContext.Current.CancellationToken
        );
        Assert.True(legacy.Success);
        Assert.Equal(expectedCapabilities, legacy.Capabilities);
        Assert.True((legacy.Capabilities & (int)UpscalingCapabilities.DurableSpool) != 0);
        Assert.True((legacy.Capabilities & (int)UpscalingCapabilities.AttemptBoundUploads) != 0);
        Assert.True((legacy.Capabilities & (int)UpscalingCapabilities.SessionMetrics) != 0);
        Assert.True((legacy.Capabilities & (int)UpscalingCapabilities.PageUpscaleMetadata) != 0);

        // A worker advertising the same set gets the same response.
        RemoteCheckConnectionResponse modern = await client.CheckConnectionAsync(
            new RemoteCheckConnectionRequest
            {
                ProtocolVersion = UpscalingProtocolVersion.Current,
                MinSupportedProtocolVersion = UpscalingProtocolVersion.MinSupported,
                Capabilities = expectedCapabilities,
            },
            cancellationToken: TestContext.Current.CancellationToken
        );
        Assert.True(modern.Success);
        Assert.Equal(expectedCapabilities, modern.Capabilities);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task GetPageManifest_WhenTheAttemptIsContended_ReturnsUnavailableAndLeavesTheActiveAttemptUntouched()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        string spoolDirectory = Path.Combine(_root, "contended-spool");

        // First replica answers the manifest and holds the attempt lock.
        await using WebApplication firstApp = await BuildAppAsync(0, spoolDirectory);
        using GrpcChannel firstChannel = CreateChannel(firstApp);
        var firstClient = new RemoteUpscalingServiceClient(firstChannel);
        RemotePageManifestResponse first = await firstClient.GetPageManifestAsync(
            new RemotePageManifestRequest
            {
                TaskId = _taskId,
                EngineIdentity = UpscalerEngineIdentity,
            },
            cancellationToken: token
        );
        Assert.NotEmpty(first.AttemptId);

        // A second server instance over the same spool directory cannot acquire the attempt lock: the
        // open must surface Unavailable (retryable), not fail the task or touch the active attempt.
        await using WebApplication secondApp = await BuildAppAsync(0, spoolDirectory);
        using GrpcChannel secondChannel = CreateChannel(secondApp);
        var secondClient = new RemoteUpscalingServiceClient(secondChannel);
        RpcException ex = await Assert.ThrowsAsync<RpcException>(() =>
            secondClient
                .GetPageManifestAsync(
                    new RemotePageManifestRequest
                    {
                        TaskId = _taskId,
                        EngineIdentity = UpscalerEngineIdentity,
                    },
                    cancellationToken: token
                )
                .ResponseAsync
        );
        Assert.Equal(StatusCode.Unavailable, ex.StatusCode);

        PageStreamSpool firstSpool = firstApp.Services.GetRequiredService<PageStreamSpool>();
        PageStreamSession? session = firstSpool.TryGetSession(_taskId);
        Assert.NotNull(session);
        Assert.Equal(first.AttemptId, session!.AttemptId);
        Assert.True(Directory.Exists(session.Directory));

        await using ApplicationDbContext context = await _database.CreateContextAsync(token);
        PersistedTask task = await context.PersistedTasks.FirstAsync(t => t.Id == _taskId, token);
        Assert.Equal(PersistedTaskStatus.Pending, task.Status);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task GetPageManifest_WhenTheSpoolIsAtCapacity_ReturnsUnavailable()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        string spoolDirectory = Path.Combine(_root, "capacity-spool");

        // First replica holds an active attempt with committed bytes.
        await using WebApplication firstApp = await BuildAppAsync(0, spoolDirectory);
        using GrpcChannel firstChannel = CreateChannel(firstApp);
        var firstClient = new RemoteUpscalingServiceClient(firstChannel);
        RemotePageManifestResponse manifest = await firstClient.GetPageManifestAsync(
            new RemotePageManifestRequest
            {
                TaskId = _taskId,
                EngineIdentity = UpscalerEngineIdentity,
            },
            cancellationToken: token
        );
        RemoteUploadPageResponse uploaded = await UploadPageAsync(
            firstClient,
            _taskId,
            0,
            new byte[] { 1, 2, 3 },
            manifest.TaskIdentity,
            UpscalerEngineIdentity,
            token,
            attemptId: manifest.AttemptId
        );
        Assert.True(uploaded.Success);

        // A second replica over the same spool with a 1-byte soft limit cannot reclaim the active
        // attempt, so admitting a new attempt must surface Unavailable rather than deleting it.
        await using WebApplication secondApp = await BuildAppAsync(
            0,
            spoolDirectory,
            spoolSoftLimitBytes: "1"
        );
        using GrpcChannel secondChannel = CreateChannel(secondApp);
        var secondClient = new RemoteUpscalingServiceClient(secondChannel);
        RpcException ex = await Assert.ThrowsAsync<RpcException>(() =>
            secondClient
                .GetPageManifestAsync(
                    new RemotePageManifestRequest
                    {
                        TaskId = _taskId,
                        EngineIdentity = UpscalerEngineIdentity,
                    },
                    cancellationToken: token
                )
                .ResponseAsync
        );
        Assert.Equal(StatusCode.Unavailable, ex.StatusCode);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task GetPageManifest_AdoptsCompletedPagesAfterAServerRestart()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        string spoolDirectory = Path.Combine(_root, "restart-spool");

        await using WebApplication firstApp = await BuildAppAsync(0, spoolDirectory);
        using GrpcChannel firstChannel = CreateChannel(firstApp);
        var firstClient = new RemoteUpscalingServiceClient(firstChannel);
        RemotePageManifestResponse first = await firstClient.GetPageManifestAsync(
            new RemotePageManifestRequest
            {
                TaskId = _taskId,
                EngineIdentity = UpscalerEngineIdentity,
            },
            cancellationToken: token
        );
        Assert.NotEmpty(first.AttemptId);
        RemoteUploadPageResponse uploaded = await UploadPageAsync(
            firstClient,
            _taskId,
            0,
            new byte[] { 1, 2, 3 },
            first.TaskIdentity,
            UpscalerEngineIdentity,
            token,
            attemptId: first.AttemptId
        );
        Assert.True(uploaded.Success);

        // Graceful shutdown releases the attempt lock and marks it Interrupted while keeping the pages.
        firstApp.Services.GetRequiredService<PageStreamSpool>().ShutdownGracefully();

        await using WebApplication secondApp = await BuildAppAsync(0, spoolDirectory);
        using GrpcChannel secondChannel = CreateChannel(secondApp);
        var secondClient = new RemoteUpscalingServiceClient(secondChannel);
        RemotePageManifestResponse adopted = await secondClient.GetPageManifestAsync(
            new RemotePageManifestRequest
            {
                TaskId = _taskId,
                EngineIdentity = UpscalerEngineIdentity,
            },
            cancellationToken: token
        );

        Assert.Equal(first.AttemptId, adopted.AttemptId);
        Assert.True(adopted.DurableSpool);
        Assert.True(adopted.HasSpoolCommittedBytes);
        Assert.Equal(3L, adopted.SpoolCommittedBytes);
        Assert.True(adopted.HasSpoolMaxTaskBytes);
        Assert.Equal(new[] { 0 }, adopted.CompletedPages.OrderBy(index => index).ToArray());
    }

    private static bool TryCreateDirectoryLink(string linkPath, string targetPath)
    {
        try
        {
            Directory.CreateSymbolicLink(linkPath, targetPath);
            return true;
        }
        catch (Exception ex)
            when (ex
                    is IOException
                        or UnauthorizedAccessException
                        or PlatformNotSupportedException
                        or System.Security.SecurityException
            )
        {
            return false;
        }
    }

    private static bool TryCreateFileLink(string linkPath, string targetPath)
    {
        try
        {
            File.CreateSymbolicLink(linkPath, targetPath);
            return true;
        }
        catch (Exception ex)
            when (ex
                    is IOException
                        or UnauthorizedAccessException
                        or PlatformNotSupportedException
                        or System.Security.SecurityException
            )
        {
            return false;
        }
    }

    private const string ValidUpscalerJson =
        "{\"name\":\"test\",\"upscalerMethod\":0,\"scalingFactor\":2,\"compressionFormat\":1,\"quality\":80}";

    private static string ComicInfoXml(string series, string title, string number) =>
        $"<ComicInfo><Title>{title}</Title><Series>{series}</Series><Number>{number}</Number></ComicInfo>";

    private static void WriteCbz(
        string path,
        IEnumerable<(string Name, byte[] Data)> pages,
        string? comicInfoXml = null,
        string? upscalerJson = null
    )
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }

        using ZipArchive zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach ((string name, byte[] data) in pages)
        {
            WriteEntry(zip, name, data);
        }

        if (comicInfoXml is not null)
        {
            WriteEntry(zip, "ComicInfo.xml", Encoding.UTF8.GetBytes(comicInfoXml));
        }

        if (upscalerJson is not null)
        {
            WriteEntry(zip, "upscaler.json", Encoding.UTF8.GetBytes(upscalerJson));
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UploadPage_RejectsATruncatedStreamWithoutTheFinalChunk()
    {
        var client = new RemoteUpscalingServiceClient(_channel);
        RemotePageManifestResponse manifest = await client.GetPageManifestAsync(
            new RemotePageManifestRequest
            {
                TaskId = _taskId,
                EngineIdentity = UpscalerEngineIdentity,
            },
            cancellationToken: TestContext.Current.CancellationToken
        );

        using var call = client.UploadPage(
            cancellationToken: TestContext.Current.CancellationToken
        );
        await call.RequestStream.WriteAsync(
            new RemoteUploadPageChunk
            {
                TaskId = _taskId,
                PageIndex = 0,
                ChunkNumber = 0,
                Chunk = ByteString.CopyFrom(new byte[] { 1, 2, 3 }),
                ContentIdentity = manifest.TaskIdentity,
            },
            TestContext.Current.CancellationToken
        );
        // No IsLast terminator: a gracefully-closed but truncated stream must be rejected rather
        // than committed as a whole page.
        await call.RequestStream.CompleteAsync();
        RemoteUploadPageResponse response = await call.ResponseAsync;

        Assert.False(response.Success);
        Assert.Contains("final chunk", response.Message);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UploadPage_RejectsAnOutOfSequenceChunkWithoutCommittingThePage()
    {
        var client = new RemoteUpscalingServiceClient(_channel);
        RemotePageManifestResponse manifest = await client.GetPageManifestAsync(
            new RemotePageManifestRequest
            {
                TaskId = _taskId,
                EngineIdentity = UpscalerEngineIdentity,
            },
            cancellationToken: TestContext.Current.CancellationToken
        );

        using var call = client.UploadPage(
            cancellationToken: TestContext.Current.CancellationToken
        );
        await call.RequestStream.WriteAsync(
            new RemoteUploadPageChunk
            {
                TaskId = _taskId,
                PageIndex = 0,
                ChunkNumber = 0,
                Chunk = ByteString.CopyFrom(new byte[] { 1, 2, 3 }),
                ContentIdentity = manifest.TaskIdentity,
                EngineIdentity = UpscalerEngineIdentity,
            },
            TestContext.Current.CancellationToken
        );
        // Skip chunk 1: the page would be assembled from a non-contiguous stream, so it must be
        // rejected rather than committed as a silently wrong page.
        await call.RequestStream.WriteAsync(
            new RemoteUploadPageChunk
            {
                TaskId = _taskId,
                PageIndex = 0,
                ChunkNumber = 2,
                Chunk = ByteString.CopyFrom(new byte[] { 4, 5 }),
                ContentIdentity = manifest.TaskIdentity,
                EngineIdentity = UpscalerEngineIdentity,
            },
            TestContext.Current.CancellationToken
        );
        await call.RequestStream.WriteAsync(
            new RemoteUploadPageChunk
            {
                TaskId = _taskId,
                PageIndex = 0,
                ChunkNumber = 3,
                Chunk = ByteString.Empty,
                IsLast = true,
                ContentIdentity = manifest.TaskIdentity,
                EngineIdentity = UpscalerEngineIdentity,
            },
            TestContext.Current.CancellationToken
        );
        await call.RequestStream.CompleteAsync();
        RemoteUploadPageResponse response = await call.ResponseAsync;

        Assert.False(response.Success);
        Assert.True(response.Terminal);
        Assert.Contains("out of sequence", response.Message);
        AssertPageNotCommitted(0);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UploadPage_RejectsAChunkAfterTheFinalChunkWithoutCommittingThePage()
    {
        var client = new RemoteUpscalingServiceClient(_channel);
        RemotePageManifestResponse manifest = await client.GetPageManifestAsync(
            new RemotePageManifestRequest
            {
                TaskId = _taskId,
                EngineIdentity = UpscalerEngineIdentity,
            },
            cancellationToken: TestContext.Current.CancellationToken
        );

        using var call = client.UploadPage(
            cancellationToken: TestContext.Current.CancellationToken
        );
        await call.RequestStream.WriteAsync(
            new RemoteUploadPageChunk
            {
                TaskId = _taskId,
                PageIndex = 0,
                ChunkNumber = 0,
                Chunk = ByteString.CopyFrom(new byte[] { 1, 2, 3 }),
                ContentIdentity = manifest.TaskIdentity,
                EngineIdentity = UpscalerEngineIdentity,
            },
            TestContext.Current.CancellationToken
        );
        await call.RequestStream.WriteAsync(
            new RemoteUploadPageChunk
            {
                TaskId = _taskId,
                PageIndex = 0,
                ChunkNumber = 1,
                Chunk = ByteString.Empty,
                IsLast = true,
                ContentIdentity = manifest.TaskIdentity,
                EngineIdentity = UpscalerEngineIdentity,
            },
            TestContext.Current.CancellationToken
        );
        // Trailing data after the terminator would have been appended verbatim and committed as a
        // whole page; it must be rejected instead.
        await call.RequestStream.WriteAsync(
            new RemoteUploadPageChunk
            {
                TaskId = _taskId,
                PageIndex = 0,
                ChunkNumber = 2,
                Chunk = ByteString.CopyFrom(new byte[] { 4, 5, 6 }),
                ContentIdentity = manifest.TaskIdentity,
                EngineIdentity = UpscalerEngineIdentity,
            },
            TestContext.Current.CancellationToken
        );
        await call.RequestStream.CompleteAsync();
        RemoteUploadPageResponse response = await call.ResponseAsync;

        Assert.False(response.Success);
        Assert.True(response.Terminal);
        Assert.Contains("after the final chunk", response.Message);
        AssertPageNotCommitted(0);
    }

    /// <summary>Asserts that a page was not recorded as committed in the task's spool session.</summary>
    private void AssertPageNotCommitted(int pageIndex)
    {
        // The manifest created the task's session; a rejected upload must not have committed the page
        // to it.
        PageStreamSpool spool = _app.Services.GetRequiredService<PageStreamSpool>();
        PageStreamSession? session = spool.TryGetSession(_taskId);
        bool committed =
            session is not null && spool.GetCompletedPages(session).Contains(pageIndex);
        Assert.False(committed);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UploadPage_RejectsAStaleIdentityOverTheRpcBoundary()
    {
        var client = new RemoteUpscalingServiceClient(_channel);

        using var call = client.UploadPage(
            cancellationToken: TestContext.Current.CancellationToken
        );
        await call.RequestStream.WriteAsync(
            new RemoteUploadPageChunk
            {
                TaskId = _taskId,
                PageIndex = 0,
                ChunkNumber = 0,
                Chunk = ByteString.CopyFrom(new byte[] { 1, 2, 3 }),
                ContentIdentity = "not-the-current-identity",
            },
            TestContext.Current.CancellationToken
        );
        await call.RequestStream.WriteAsync(
            new RemoteUploadPageChunk
            {
                TaskId = _taskId,
                PageIndex = 0,
                ChunkNumber = 1,
                Chunk = ByteString.Empty,
                IsLast = true,
                ContentIdentity = "not-the-current-identity",
            },
            TestContext.Current.CancellationToken
        );
        await call.RequestStream.CompleteAsync();
        RemoteUploadPageResponse response = await call.ResponseAsync;

        Assert.False(response.Success);
        // A stale identity is a restart, not a terminal failure: marking it terminal would make the
        // worker drop the whole spooled chapter.
        Assert.False(response.Terminal);
        Assert.Contains("changed", response.Message);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UploadPage_RejectsAnUploadFromADifferentEngine()
    {
        var client = new RemoteUpscalingServiceClient(_channel);
        RemotePageManifestResponse manifest = await client.GetPageManifestAsync(
            new RemotePageManifestRequest
            {
                TaskId = _taskId,
                EngineIdentity = UpscalerEngineIdentity,
            },
            cancellationToken: TestContext.Current.CancellationToken
        );

        // The chapter is spooled with UpscalerEngineIdentity; a page from another engine must not be
        // committed (it would mix engines in one CBZ).
        using var call = client.UploadPage(
            cancellationToken: TestContext.Current.CancellationToken
        );
        await call.RequestStream.WriteAsync(
            new RemoteUploadPageChunk
            {
                TaskId = _taskId,
                PageIndex = 0,
                ChunkNumber = 0,
                Chunk = ByteString.CopyFrom(new byte[] { 1, 2, 3 }),
                ContentIdentity = manifest.TaskIdentity,
                EngineIdentity = "another-engine",
            },
            TestContext.Current.CancellationToken
        );
        await call.RequestStream.WriteAsync(
            new RemoteUploadPageChunk
            {
                TaskId = _taskId,
                PageIndex = 0,
                ChunkNumber = 1,
                Chunk = ByteString.Empty,
                IsLast = true,
                ContentIdentity = manifest.TaskIdentity,
                EngineIdentity = "another-engine",
            },
            TestContext.Current.CancellationToken
        );
        await call.RequestStream.CompleteAsync();
        RemoteUploadPageResponse response = await call.ResponseAsync;

        Assert.False(response.Success);
        // An engine mismatch is a restart, not a terminal failure.
        Assert.False(response.Terminal);
        Assert.Contains("engine", response.Message);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UploadPage_RejectsAnUploadWithNoSpoolNonTerminally()
    {
        var client = new RemoteUpscalingServiceClient(_channel);
        RemotePageManifestResponse manifest = await client.GetPageManifestAsync(
            new RemotePageManifestRequest
            {
                TaskId = _taskId,
                EngineIdentity = UpscalerEngineIdentity,
            },
            cancellationToken: TestContext.Current.CancellationToken
        );

        // Simulate a finalize landing on a replica that never answered the manifest (the documented
        // single-replica constraint): this instance has no spool for the task.
        _app.Services.GetRequiredService<PageStreamSpool>().Remove(_taskId);

        using var call = client.UploadPage(
            cancellationToken: TestContext.Current.CancellationToken
        );
        await call.RequestStream.WriteAsync(
            new RemoteUploadPageChunk
            {
                TaskId = _taskId,
                PageIndex = 0,
                ChunkNumber = 0,
                Chunk = ByteString.CopyFrom(new byte[] { 1, 2, 3 }),
                ContentIdentity = manifest.TaskIdentity,
            },
            TestContext.Current.CancellationToken
        );
        await call.RequestStream.WriteAsync(
            new RemoteUploadPageChunk
            {
                TaskId = _taskId,
                PageIndex = 0,
                ChunkNumber = 1,
                Chunk = ByteString.Empty,
                IsLast = true,
                ContentIdentity = manifest.TaskIdentity,
            },
            TestContext.Current.CancellationToken
        );
        await call.RequestStream.CompleteAsync();
        RemoteUploadPageResponse response = await call.ResponseAsync;

        // No spool means "wrong replica / skipped manifest": the worker must requeue, not fail the
        // task, so the chapter can still complete once it reaches the right replica.
        Assert.False(response.Success);
        Assert.False(response.Terminal);
        Assert.Contains("spool", response.Message);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UploadPage_RejectsAnEmptyUploadTerminally()
    {
        var client = new RemoteUpscalingServiceClient(_channel);
        RemotePageManifestResponse manifest = await client.GetPageManifestAsync(
            new RemotePageManifestRequest
            {
                TaskId = _taskId,
                EngineIdentity = UpscalerEngineIdentity,
            },
            cancellationToken: TestContext.Current.CancellationToken
        );

        using var call = client.UploadPage(
            cancellationToken: TestContext.Current.CancellationToken
        );
        await call.RequestStream.WriteAsync(
            new RemoteUploadPageChunk
            {
                TaskId = _taskId,
                PageIndex = 0,
                ChunkNumber = 1,
                Chunk = ByteString.Empty,
                IsLast = true,
                ContentIdentity = manifest.TaskIdentity,
                EngineIdentity = UpscalerEngineIdentity,
            },
            TestContext.Current.CancellationToken
        );
        await call.RequestStream.CompleteAsync();
        RemoteUploadPageResponse response = await call.ResponseAsync;

        Assert.False(response.Success);
        Assert.True(response.Terminal);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UploadPage_RejectsAnOutOfRangePageTerminally()
    {
        var client = new RemoteUpscalingServiceClient(_channel);
        RemotePageManifestResponse manifest = await client.GetPageManifestAsync(
            new RemotePageManifestRequest
            {
                TaskId = _taskId,
                EngineIdentity = UpscalerEngineIdentity,
            },
            cancellationToken: TestContext.Current.CancellationToken
        );

        using var call = client.UploadPage(
            cancellationToken: TestContext.Current.CancellationToken
        );
        await call.RequestStream.WriteAsync(
            new RemoteUploadPageChunk
            {
                TaskId = _taskId,
                PageIndex = 999,
                ChunkNumber = 0,
                Chunk = ByteString.CopyFrom(new byte[] { 1, 2, 3 }),
                ContentIdentity = manifest.TaskIdentity,
                EngineIdentity = UpscalerEngineIdentity,
            },
            TestContext.Current.CancellationToken
        );
        await call.RequestStream.WriteAsync(
            new RemoteUploadPageChunk
            {
                TaskId = _taskId,
                PageIndex = 999,
                ChunkNumber = 1,
                Chunk = ByteString.Empty,
                IsLast = true,
                ContentIdentity = manifest.TaskIdentity,
                EngineIdentity = UpscalerEngineIdentity,
            },
            TestContext.Current.CancellationToken
        );
        await call.RequestStream.CompleteAsync();
        RemoteUploadPageResponse response = await call.ResponseAsync;

        Assert.False(response.Success);
        Assert.True(response.Terminal);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UploadPage_RejectsADetectionTaskTerminally()
    {
        var client = new RemoteUpscalingServiceClient(_channel);
        RemotePageManifestResponse manifest = await client.GetPageManifestAsync(
            new RemotePageManifestRequest
            {
                TaskId = _detectTaskId,
                EngineIdentity = DetectorEngineIdentity,
            },
            cancellationToken: TestContext.Current.CancellationToken
        );

        using var call = client.UploadPage(
            cancellationToken: TestContext.Current.CancellationToken
        );
        await call.RequestStream.WriteAsync(
            new RemoteUploadPageChunk
            {
                TaskId = _detectTaskId,
                PageIndex = 0,
                ChunkNumber = 0,
                Chunk = ByteString.CopyFrom(new byte[] { 1, 2, 3 }),
                ContentIdentity = manifest.TaskIdentity,
                EngineIdentity = DetectorEngineIdentity,
            },
            TestContext.Current.CancellationToken
        );
        await call.RequestStream.WriteAsync(
            new RemoteUploadPageChunk
            {
                TaskId = _detectTaskId,
                PageIndex = 0,
                ChunkNumber = 1,
                Chunk = ByteString.Empty,
                IsLast = true,
                ContentIdentity = manifest.TaskIdentity,
                EngineIdentity = DetectorEngineIdentity,
            },
            TestContext.Current.CancellationToken
        );
        await call.RequestStream.CompleteAsync();
        RemoteUploadPageResponse response = await call.ResponseAsync;

        Assert.False(response.Success);
        Assert.True(response.Terminal);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AssemblyCancellation_KeepsTheSpoolAndLeavesTheTaskRetryable()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string destinationDirectory = Path.GetDirectoryName(_upscaledPath)!;
        Assert.False(Directory.Exists(destinationDirectory));
        _fileSystem.OnCreateDirectory = path =>
            string.Equals(path, destinationDirectory, StringComparison.Ordinal)
                ? new OperationCanceledException("simulated assembly cancellation")
                : null;

        var client = new RemoteUpscalingServiceClient(_channel);
        var worker = new FakeWorkerClient();
        var sut = CreatePageStreamClient(worker);

        // The final page's upload finalizes the chapter and enters assembly, where creating the
        // destination directory is cancelled. The worker surfaces that as a non-terminal restart,
        // not a failure that would discard the already-upscaled pages.
        RemotePageStreamRestartException restart =
            await Assert.ThrowsAsync<RemotePageStreamRestartException>(() =>
                sut.RunAsync(client, _taskId, _profile, ct)
            );
        Assert.Contains("simulated assembly cancellation", restart.Message);

        PageStreamSpool spool = _app.Services.GetRequiredService<PageStreamSpool>();
        PageStreamSession? session = spool.TryGetSession(_taskId);
        Assert.NotNull(session);
        Assert.Equal(
            new[] { 0, 1 },
            spool.GetCompletedPages(session!).OrderBy(index => index).ToArray()
        );

        // Nothing was published or left behind by the cancelled assembly.
        Assert.False(Directory.Exists(destinationDirectory));
        Assert.False(File.Exists(_upscaledPath));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(_root, "upscaled")));

        await using ApplicationDbContext context = await _database.CreateContextAsync(ct);
        PersistedTask task = await context.PersistedTasks.FirstAsync(t => t.Id == _taskId, ct);
        Assert.NotEqual(PersistedTaskStatus.Completed, task.Status);
        Assert.NotEqual(PersistedTaskStatus.Failed, task.Status);
        Assert.Equal(0, task.RetryCount);
        Chapter chapter = await context.Chapters.FirstAsync(c => c.Id == _chapterId, ct);
        Assert.False(chapter.IsUpscaled);
        Assert.Null(chapter.UpscalerProfileId);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UploadDetectionResult_WhenFinalizeIsCancelled_KeepsTheSpoolAndLeavesTheTaskRetryable()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var client = new RemoteUpscalingServiceClient(_channel);
        RemotePageManifestResponse manifest = await client.GetPageManifestAsync(
            new RemotePageManifestRequest
            {
                TaskId = _detectTaskId,
                EngineIdentity = DetectorEngineIdentity,
            },
            deadline: DateTime.UtcNow.AddSeconds(30),
            cancellationToken: ct
        );
        Assert.Equal(2, manifest.Pages.Count);

        // Spool every detection result but the last, so the final upload is what triggers finalize.
        var spool = _app.Services.GetRequiredService<PageStreamSpool>();
        PageStreamSession session = spool.GetOrCreateSession(
            _detectTaskId,
            manifest.TaskIdentity,
            DetectorEngineIdentity,
            manifest.Pages.Count
        );
        var firstPage = manifest.Pages[0];
        await spool.WritePageAsync(
            session,
            firstPage.Index,
            new MemoryStream(
                Encoding.UTF8.GetBytes(
                    JsonSerializer.Serialize(
                        new SplitDetectionResult { ImagePath = firstPage.SourceName, Count = 0 },
                        SharedJsonContext.Default.SplitDetectionResult
                    )
                )
            ),
            ct
        );

        _splitProcessing
            .ProcessDetectionResultsAsync(
                Arg.Any<int>(),
                Arg.Any<List<SplitDetectionResult>>(),
                Arg.Any<int>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ci =>
                Task.FromException(new OperationCanceledException("simulated request cancellation"))
            );

        var lastPage = manifest.Pages[1];
        RemoteUploadDetectionResultResponse response = await client.UploadPageDetectionAsync(
            new RemoteUploadPageDetectionRequest
            {
                TaskId = _detectTaskId,
                PageIndex = lastPage.Index,
                ResultJson = JsonSerializer.Serialize(
                    new SplitDetectionResult { ImagePath = lastPage.SourceName, Count = 0 },
                    SharedJsonContext.Default.SplitDetectionResult
                ),
                TaskIdentity = manifest.TaskIdentity,
                EngineIdentity = DetectorEngineIdentity,
            },
            cancellationToken: ct
        );

        // Cancellation is transient on the wire: the worker must retry, not drop the spool.
        Assert.False(response.Success);
        Assert.False(response.Terminal);
        Assert.Contains("simulated request cancellation", response.Message);

        PageStreamSession? kept = spool.TryGetSession(_detectTaskId);
        Assert.NotNull(kept);
        Assert.Equal(
            new[] { 0, 1 },
            spool.GetCompletedPages(kept!).OrderBy(index => index).ToArray()
        );

        await using ApplicationDbContext context = await _database.CreateContextAsync(ct);
        PersistedTask task = await context.PersistedTasks.FirstAsync(
            t => t.Id == _detectTaskId,
            ct
        );
        Assert.NotEqual(PersistedTaskStatus.Completed, task.Status);
        Assert.NotEqual(PersistedTaskStatus.Failed, task.Status);
        Assert.Equal(0, task.RetryCount);
        Chapter chapter = await context.Chapters.FirstAsync(c => c.Id == _chapterId, ct);
        Assert.False(chapter.IsUpscaled);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UploadPageDetection_RejectsADifferentImageTerminally()
    {
        var client = new RemoteUpscalingServiceClient(_channel);
        RemotePageManifestResponse manifest = await client.GetPageManifestAsync(
            new RemotePageManifestRequest
            {
                TaskId = _detectTaskId,
                EngineIdentity = DetectorEngineIdentity,
            },
            cancellationToken: TestContext.Current.CancellationToken
        );

        RemoteUploadDetectionResultResponse response = await client.UploadPageDetectionAsync(
            new RemoteUploadPageDetectionRequest
            {
                TaskId = _detectTaskId,
                PageIndex = 0,
                // Names an image whose stem is not the page's, so the finding would be misattributed.
                ResultJson = "{\"image\":\"some-other-image.png\",\"count\":0}",
                TaskIdentity = manifest.TaskIdentity,
                EngineIdentity = DetectorEngineIdentity,
            },
            cancellationToken: TestContext.Current.CancellationToken
        );

        Assert.False(response.Success);
        Assert.True(response.Terminal);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UploadPageDetection_RejectsAnUploadWithNoSpoolNonTerminally()
    {
        var client = new RemoteUpscalingServiceClient(_channel);
        RemotePageManifestResponse manifest = await client.GetPageManifestAsync(
            new RemotePageManifestRequest
            {
                TaskId = _detectTaskId,
                EngineIdentity = DetectorEngineIdentity,
            },
            cancellationToken: TestContext.Current.CancellationToken
        );
        _app.Services.GetRequiredService<PageStreamSpool>().Remove(_detectTaskId);

        RemoteUploadDetectionResultResponse response = await client.UploadPageDetectionAsync(
            new RemoteUploadPageDetectionRequest
            {
                TaskId = _detectTaskId,
                PageIndex = 0,
                ResultJson = "{}",
                TaskIdentity = manifest.TaskIdentity,
                EngineIdentity = DetectorEngineIdentity,
            },
            cancellationToken: TestContext.Current.CancellationToken
        );

        Assert.False(response.Success);
        Assert.False(response.Terminal);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task GetPages_RejectsAStaleIdentity()
    {
        var client = new RemoteUpscalingServiceClient(_channel);

        using var call = client.GetPages(
            new RemoteGetPagesRequest
            {
                TaskId = _taskId,
                TaskIdentity = "not-the-current-identity",
                PageIndexes = { 0 },
            },
            cancellationToken: TestContext.Current.CancellationToken
        );

        RpcException ex = await Assert.ThrowsAsync<RpcException>(async () =>
        {
            await foreach (
                RemotePageChunk _ in call.ResponseStream.ReadAllAsync(
                    TestContext.Current.CancellationToken
                )
            ) { }
        });
        Assert.Equal(StatusCode.FailedPrecondition, ex.StatusCode);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task GetPages_RestartsWhenARequestedEntryLeftTheSourceArchive()
    {
        var client = new RemoteUpscalingServiceClient(_channel);

        RemotePageManifestResponse manifest = await client.GetPageManifestAsync(
            new RemotePageManifestRequest
            {
                TaskId = _taskId,
                EngineIdentity = UpscalerEngineIdentity,
            },
            cancellationToken: TestContext.Current.CancellationToken
        );

        // Replace "001.jpg" with a same-length non-image entry and restore the mtime, so the archive's
        // identity is unchanged (the cached manifest still lists "001.jpg" at index 0) while the entry
        // itself is gone. The server must ask the worker to restart rather than answer OK with the page
        // silently skipped, which the worker would treat as a permanent failure and drop the spool for.
        DateTime lastWrite = File.GetLastWriteTimeUtc(_sourcePath);
        RewriteSourceWithoutFirstPage(_sourcePath);
        File.SetLastWriteTimeUtc(_sourcePath, lastWrite);

        using var call = client.GetPages(
            new RemoteGetPagesRequest
            {
                TaskId = _taskId,
                TaskIdentity = manifest.TaskIdentity,
                PageIndexes = { 0 },
            },
            cancellationToken: TestContext.Current.CancellationToken
        );

        RpcException ex = await Assert.ThrowsAsync<RpcException>(async () =>
        {
            await foreach (
                RemotePageChunk _ in call.ResponseStream.ReadAllAsync(
                    TestContext.Current.CancellationToken
                )
            ) { }
        });
        Assert.Equal(StatusCode.Unavailable, ex.StatusCode);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task GetPageManifest_ResetsTheSpoolWhenTheEngineChanges()
    {
        var client = new RemoteUpscalingServiceClient(_channel);

        // Spool one page under the test engine (the worker drops after it).
        var dropping = CreatePageStreamClient(new FakeWorkerClient { DropAfterPages = 1 });
        await Assert.ThrowsAnyAsync<Exception>(() =>
            dropping.RunAsync(client, _taskId, _profile, TestContext.Current.CancellationToken)
        );

        RemotePageManifestResponse withSameEngine = await client.GetPageManifestAsync(
            new RemotePageManifestRequest
            {
                TaskId = _taskId,
                EngineIdentity = UpscalerEngineIdentity,
            },
            cancellationToken: TestContext.Current.CancellationToken
        );
        Assert.Single(withSameEngine.CompletedPages);

        // A manifest from a different engine must discard the spool so the two engines never mix.
        RemotePageManifestResponse withOtherEngine = await client.GetPageManifestAsync(
            new RemotePageManifestRequest { TaskId = _taskId, EngineIdentity = "another-engine" },
            cancellationToken: TestContext.Current.CancellationToken
        );
        Assert.Empty(withOtherEngine.CompletedPages);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UploadPageDetection_RejectsAStaleIdentityNonTerminally()
    {
        var client = new RemoteUpscalingServiceClient(_channel);

        // Create the session via the manifest so the rejection is about the identity, not the spool.
        await client.GetPageManifestAsync(
            new RemotePageManifestRequest
            {
                TaskId = _detectTaskId,
                EngineIdentity = DetectorEngineIdentity,
            },
            cancellationToken: TestContext.Current.CancellationToken
        );

        RemoteUploadDetectionResultResponse response = await client.UploadPageDetectionAsync(
            new RemoteUploadPageDetectionRequest
            {
                TaskId = _detectTaskId,
                PageIndex = 0,
                ResultJson = "{}",
                TaskIdentity = "not-the-current-identity",
                EngineIdentity = DetectorEngineIdentity,
            },
            cancellationToken: TestContext.Current.CancellationToken
        );

        // A stale identity means "restart", not "fail", so the worker must not report a failure
        // that would discard every already-detected page.
        Assert.False(response.Success);
        Assert.False(response.Terminal);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UploadPageDetection_RejectsMalformedJsonTerminally()
    {
        var client = new RemoteUpscalingServiceClient(_channel);
        RemotePageManifestResponse manifest = await client.GetPageManifestAsync(
            new RemotePageManifestRequest
            {
                TaskId = _detectTaskId,
                EngineIdentity = DetectorEngineIdentity,
            },
            cancellationToken: TestContext.Current.CancellationToken
        );

        RemoteUploadDetectionResultResponse response = await client.UploadPageDetectionAsync(
            new RemoteUploadPageDetectionRequest
            {
                TaskId = _detectTaskId,
                PageIndex = 0,
                ResultJson = "not json",
                TaskIdentity = manifest.TaskIdentity,
                EngineIdentity = DetectorEngineIdentity,
            },
            cancellationToken: TestContext.Current.CancellationToken
        );

        Assert.False(response.Success);
        Assert.True(response.Terminal);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ResumesAnInterruptedChapterOverRealGrpc()
    {
        var client = new RemoteUpscalingServiceClient(_channel);

        // The first worker drops after the first page, which the real server already spooled.
        var droppingWorker = new FakeWorkerClient { DropAfterPages = 1 };
        var dropping = CreatePageStreamClient(droppingWorker);
        await Assert.ThrowsAnyAsync<Exception>(() =>
            dropping.RunAsync(client, _taskId, _profile, TestContext.Current.CancellationToken)
        );
        Assert.False(File.Exists(_upscaledPath));

        // The retry resumes: the server reports the first page as already spooled and the worker
        // only has to produce the second.
        var recoveringWorker = new FakeWorkerClient();
        var recovering = CreatePageStreamClient(recoveringWorker);
        await recovering.RunAsync(client, _taskId, _profile, TestContext.Current.CancellationToken);

        Assert.Equal(1, recoveringWorker.ProcessedPages);
        Assert.True(File.Exists(_upscaledPath));

        using ZipArchive zip = ZipFile.OpenRead(_upscaledPath);
        Assert.Equal(new byte[] { 3, 2, 1 }, ReadEntry(zip, "001.webp"));
        Assert.Equal(new byte[] { 6, 5, 4 }, ReadEntry(zip, "002.webp"));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task StreamsDetectionOverRealGrpc()
    {
        var client = new RemoteUpscalingServiceClient(_channel);
        var detection = Substitute.For<ISplitDetectionService>();
        detection
            .DetectSplitsAsync(
                Arg.Any<string>(),
                Arg.Any<IProgress<UpscaleProgress>?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ci => new List<SplitDetectionResult>
            {
                new()
                {
                    ImagePath = ci.Arg<string>(),
                    Splits =
                    {
                        new DetectedSplit { YOriginal = 42, Confidence = 0.9 },
                    },
                    Count = 1,
                },
            });

        using ServiceProvider provider = new ServiceCollection()
            .AddSingleton(detection)
            .BuildServiceProvider();
        var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();

        var sut = new RemotePageStreamClient(
            Substitute.For<IMangaJaNaiWorkerClient>(),
            scopeFactory,
            Options.Create(new UpscalerConfig()),
            StubEngineIdentity(),
            Substitute.For<ILogger<RemotePageStreamClient>>()
        );

        await sut.RunDetectionAsync(client, _detectTaskId, TestContext.Current.CancellationToken);

        await _splitProcessing
            .Received(1)
            .ProcessDetectionResultsAsync(
                _chapterId,
                Arg.Is<List<SplitDetectionResult>>(r =>
                    r.Count == 2
                    && r.Select(x => Path.GetFileNameWithoutExtension(x.ImagePath))
                        .OrderBy(x => x)
                        .SequenceEqual(new[] { "001", "002" })
                ),
                1,
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckConnection_RejectsAnUnsupportedWorkerVersion()
    {
        var client = new RemoteUpscalingServiceClient(_channel);

        // The current version is accepted and the server reports its own range back.
        RemoteCheckConnectionResponse ok = await client.CheckConnectionAsync(
            new RemoteCheckConnectionRequest
            {
                ProtocolVersion = UpscalingProtocolVersion.Current,
                MinSupportedProtocolVersion = UpscalingProtocolVersion.MinSupported,
            },
            cancellationToken: TestContext.Current.CancellationToken
        );
        Assert.True(ok.Success);
        Assert.Equal(UpscalingProtocolVersion.Current, ok.ProtocolVersion);
        Assert.Equal(UpscalingProtocolVersion.MinSupported, ok.MinSupportedProtocolVersion);

        // An out-of-range worker (an old one that sent no version arrives as 0) is rejected clearly
        // rather than being left to fail with Unimplemented on every task.
        RpcException ex = await Assert.ThrowsAsync<RpcException>(() =>
            client
                .CheckConnectionAsync(
                    new RemoteCheckConnectionRequest { ProtocolVersion = 0 },
                    cancellationToken: TestContext.Current.CancellationToken
                )
                .ResponseAsync
        );
        Assert.Equal(StatusCode.FailedPrecondition, ex.StatusCode);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task GetPageManifest_FinalizesAnAlreadyCompleteUpscaleStream()
    {
        var client = new RemoteUpscalingServiceClient(_channel);
        RemotePageManifestResponse manifest = await client.GetPageManifestAsync(
            new RemotePageManifestRequest
            {
                TaskId = _taskId,
                EngineIdentity = UpscalerEngineIdentity,
            },
            deadline: DateTime.UtcNow.AddSeconds(30),
            cancellationToken: TestContext.Current.CancellationToken
        );

        // Simulate a previous run that spooled every page but failed to finalize. Use the same page
        // descriptors and destination identity the manifest resolved so the durable attempt is
        // adopted instead of a fresh placeholder attempt being opened beside it.
        var spool = _app.Services.GetRequiredService<PageStreamSpool>();
        PageStreamSession session = await spool.GetOrCreateSessionAsync(
            _taskId,
            manifest.TaskIdentity,
            UpscalerEngineIdentity,
            manifest
                .Pages.Select(p => new SpoolPageDescriptor(p.Index, p.SourceName, p.OutputName))
                .ToList(),
            _sourcePath,
            _upscaledPath,
            TestContext.Current.CancellationToken
        );
        foreach (var page in manifest.Pages)
        {
            await spool.WritePageAsync(
                session,
                page.Index,
                new MemoryStream(new byte[] { (byte)(page.Index + 10) }),
                TestContext.Current.CancellationToken
            );
        }

        RemotePageManifestResponse second = await client.GetPageManifestAsync(
            new RemotePageManifestRequest
            {
                TaskId = _taskId,
                EngineIdentity = UpscalerEngineIdentity,
            },
            deadline: DateTime.UtcNow.AddSeconds(30),
            cancellationToken: TestContext.Current.CancellationToken
        );

        Assert.True(second.Complete);
        Assert.True(File.Exists(_upscaledPath));
        await using ApplicationDbContext context = await _database.CreateContextAsync(
            TestContext.Current.CancellationToken
        );
        Chapter chapter = await context.Chapters.FirstAsync(
            c => c.Id == _chapterId,
            TestContext.Current.CancellationToken
        );
        Assert.True(chapter.IsUpscaled);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task GetPageManifest_FinalizesAnAlreadyCompleteDetectionStream()
    {
        var client = new RemoteUpscalingServiceClient(_channel);
        RemotePageManifestResponse manifest = await client.GetPageManifestAsync(
            new RemotePageManifestRequest
            {
                TaskId = _detectTaskId,
                EngineIdentity = DetectorEngineIdentity,
            },
            deadline: DateTime.UtcNow.AddSeconds(30),
            cancellationToken: TestContext.Current.CancellationToken
        );

        var spool = _app.Services.GetRequiredService<PageStreamSpool>();
        PageStreamSession session = await spool.GetOrCreateSessionAsync(
            _detectTaskId,
            manifest.TaskIdentity,
            DetectorEngineIdentity,
            manifest
                .Pages.Select(p => new SpoolPageDescriptor(p.Index, p.SourceName, p.OutputName))
                .ToList(),
            _sourcePath,
            destinationIdentity: null,
            cancellationToken: TestContext.Current.CancellationToken
        );
        foreach (var page in manifest.Pages)
        {
            string json = JsonSerializer.Serialize(
                new SplitDetectionResult { ImagePath = page.SourceName, Count = 0 },
                SharedJsonContext.Default.SplitDetectionResult
            );
            await spool.WritePageAsync(
                session,
                page.Index,
                new MemoryStream(Encoding.UTF8.GetBytes(json)),
                TestContext.Current.CancellationToken
            );
        }

        RemotePageManifestResponse second = await client.GetPageManifestAsync(
            new RemotePageManifestRequest
            {
                TaskId = _detectTaskId,
                EngineIdentity = DetectorEngineIdentity,
            },
            deadline: DateTime.UtcNow.AddSeconds(30),
            cancellationToken: TestContext.Current.CancellationToken
        );

        Assert.True(second.Complete);
        await _splitProcessing
            .Received(1)
            .ProcessDetectionResultsAsync(
                _chapterId,
                Arg.Is<List<SplitDetectionResult>>(r =>
                    r.Count == 2
                    && r.Select(x => Path.GetFileNameWithoutExtension(x.ImagePath))
                        .OrderBy(x => x)
                        .SequenceEqual(new[] { "001", "002" })
                ),
                1,
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UploadPage_EnforcesThePerTaskBudgetOverGrpc()
    {
        // A dedicated server with a tiny budget, so the handler-level reservation/commit checks can
        // be driven with a few bytes (the production default is 8 GiB).
        await using WebApplication budgetApp = await BuildAppAsync(maxSpoolBytesPerTask: 16);
        TestServer server = budgetApp.GetTestServer();
        using GrpcChannel channel = GrpcChannel.ForAddress(
            server.BaseAddress,
            new GrpcChannelOptions { HttpHandler = server.CreateHandler() }
        );
        var client = new RemoteUpscalingServiceClient(channel);
        CancellationToken token = TestContext.Current.CancellationToken;

        RemotePageManifestResponse manifest = await client.GetPageManifestAsync(
            new RemotePageManifestRequest
            {
                TaskId = _taskId,
                EngineIdentity = UpscalerEngineIdentity,
            },
            cancellationToken: token
        );

        // A page larger than the whole budget is deterministic: no peer releasing a reservation can
        // make it fit, so the rejection must be terminal.
        RemoteUploadPageResponse overflow = await UploadPageAsync(
            client,
            _taskId,
            0,
            new byte[32],
            manifest.TaskIdentity,
            UpscalerEngineIdentity,
            token
        );
        Assert.False(overflow.Success);
        Assert.True(overflow.Terminal);
        Assert.Contains("maximum spooled size", overflow.Message);

        // Seed an in-flight reservation that leaves room for a page by itself, but not alongside the
        // reservation. The next upload is then transiently full and must be retryable, not terminal.
        var spool = budgetApp.Services.GetRequiredService<PageStreamSpool>();
        PageStreamSession session = spool.TryGetSession(_taskId)!;
        Assert.Equal(
            ReserveInFlightResult.Reserved,
            spool.TryReserveInFlight(session, 1, 10, out _)
        );

        RemoteUploadPageResponse transient = await UploadPageAsync(
            client,
            _taskId,
            0,
            new byte[10],
            manifest.TaskIdentity,
            UpscalerEngineIdentity,
            token
        );
        Assert.False(transient.Success);
        Assert.False(transient.Terminal);
        Assert.Contains("temporarily exhausted", transient.Message);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task GetPageManifest_ReportsCompleteWhileAnotherFinalizeIsInFlight()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        var client = new RemoteUpscalingServiceClient(_channel);

        RemotePageManifestResponse manifest = await client.GetPageManifestAsync(
            new RemotePageManifestRequest
            {
                TaskId = _detectTaskId,
                EngineIdentity = DetectorEngineIdentity,
            },
            deadline: DateTime.UtcNow.AddSeconds(30),
            cancellationToken: token
        );

        // Spool every detection result so the next manifest finalizes the chapter.
        var spool = _app.Services.GetRequiredService<PageStreamSpool>();
        PageStreamSession session = await spool.GetOrCreateSessionAsync(
            _detectTaskId,
            manifest.TaskIdentity,
            DetectorEngineIdentity,
            manifest
                .Pages.Select(p => new SpoolPageDescriptor(p.Index, p.SourceName, p.OutputName))
                .ToList(),
            _sourcePath,
            destinationIdentity: null,
            cancellationToken: token
        );
        foreach (var page in manifest.Pages)
        {
            string json = JsonSerializer.Serialize(
                new SplitDetectionResult { ImagePath = page.SourceName, Count = 0 },
                SharedJsonContext.Default.SplitDetectionResult
            );
            await spool.WritePageAsync(
                session,
                page.Index,
                new MemoryStream(Encoding.UTF8.GetBytes(json)),
                token
            );
        }

        // Hold the first finalize inside the detection processing so a second manifest races it.
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _splitProcessing
            .ProcessDetectionResultsAsync(
                Arg.Any<int>(),
                Arg.Any<List<SplitDetectionResult>>(),
                Arg.Any<int>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(async _ =>
            {
                entered.TrySetResult();
                await release.Task;
            });

        var firstCall = client.GetPageManifestAsync(
            new RemotePageManifestRequest
            {
                TaskId = _detectTaskId,
                EngineIdentity = DetectorEngineIdentity,
            },
            deadline: DateTime.UtcNow.AddSeconds(30),
            cancellationToken: token
        );
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(30), token);

        // A second finalize while the first is in flight reports success without redoing the work.
        RemotePageManifestResponse second = await client.GetPageManifestAsync(
            new RemotePageManifestRequest
            {
                TaskId = _detectTaskId,
                EngineIdentity = DetectorEngineIdentity,
            },
            deadline: DateTime.UtcNow.AddSeconds(30),
            cancellationToken: token
        );
        Assert.True(second.Complete);

        release.TrySetResult();
        RemotePageManifestResponse first = await firstCall.ResponseAsync;
        Assert.True(first.Complete);

        // The assembly ran exactly once; the racing finalize did not redo it.
        await _splitProcessing
            .Received(1)
            .ProcessDetectionResultsAsync(
                _chapterId,
                Arg.Any<List<SplitDetectionResult>>(),
                1,
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task GetPageManifest_ResolvesAndCachesTheRepairContext()
    {
        // Repair resolves its context by diffing the source against the upscaled chapter; that must
        // happen once per identity, not on every manifest/page RPC.
        Directory.CreateDirectory(Path.GetDirectoryName(_upscaledPath)!);
        CreateSourceCbz(_upscaledPath);
        _metadata
            .AnalyzePageDifferencesAsync(Arg.Any<string?>(), Arg.Any<string?>())
            .Returns(new PageDifferenceResult(new[] { "001" }, Array.Empty<string>()));

        var client = new RemoteUpscalingServiceClient(_channel);
        for (int i = 0; i < 3; i++)
        {
            RemotePageManifestResponse manifest = await client.GetPageManifestAsync(
                new RemotePageManifestRequest
                {
                    TaskId = _repairTaskId,
                    EngineIdentity = UpscalerEngineIdentity,
                },
                deadline: DateTime.UtcNow.AddSeconds(30),
                cancellationToken: TestContext.Current.CancellationToken
            );

            Assert.False(manifest.Complete);
            Assert.Single(manifest.Pages);
            Assert.Equal("001.jpg", manifest.Pages[0].SourceName);
            Assert.Equal("001.webp", manifest.Pages[0].OutputName);
        }

        await _metadata
            .Received(1)
            .AnalyzePageDifferencesAsync(Arg.Any<string?>(), Arg.Any<string?>());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task GetPageManifest_RepairPath_ClassifiesACorruptArchiveAsDataLoss()
    {
        // The repair context resolves by diffing the source against the upscaled chapter; a malformed
        // archive must be terminal (DataLoss) rather than a restart the worker retries to the cap.
        Directory.CreateDirectory(Path.GetDirectoryName(_upscaledPath)!);
        CreateSourceCbz(_upscaledPath);
        _metadata
            .AnalyzePageDifferencesAsync(Arg.Any<string?>(), Arg.Any<string?>())
            .Returns(
                new PageDifferenceResult(Array.Empty<string>(), Array.Empty<string>())
                {
                    Corrupt = true,
                }
            );

        var client = new RemoteUpscalingServiceClient(_channel);
        RpcException ex = await Assert.ThrowsAsync<RpcException>(async () =>
            await client.GetPageManifestAsync(
                new RemotePageManifestRequest
                {
                    TaskId = _repairTaskId,
                    EngineIdentity = UpscalerEngineIdentity,
                },
                deadline: DateTime.UtcNow.AddSeconds(30),
                cancellationToken: TestContext.Current.CancellationToken
            )
        );

        Assert.Equal(StatusCode.DataLoss, ex.StatusCode);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task PrepareRepairTaskForRemote_WithACorruptArchive_FailsTheTask()
    {
        // In RemoteOnly the repair is prepared server-side before delegation, so a corrupt source must
        // fail here rather than be completed as "no longer needs repair".
        Directory.CreateDirectory(Path.GetDirectoryName(_upscaledPath)!);
        CreateSourceCbz(_upscaledPath);
        _metadata
            .AnalyzePageDifferencesAsync(Arg.Any<string?>(), Arg.Any<string?>())
            .Returns(
                new PageDifferenceResult(Array.Empty<string>(), Array.Empty<string>())
                {
                    Corrupt = true,
                }
            );

        var processor = _app.Services.GetRequiredService<DistributedUpscaleTaskProcessor>();
        using (IServiceScope scope = _app.Services.CreateScope())
        {
            PersistedTask repairTask = await LoadTaskAsync(_repairTaskId);
            DistributedUpscaleTaskProcessor.RepairPreparationOutcome prepared =
                await processor.PrepareRepairTaskForRemote(
                    (RepairUpscaleTask)repairTask.Data,
                    repairTask,
                    scope.ServiceProvider,
                    TestContext.Current.CancellationToken
                );

            Assert.Equal(
                DistributedUpscaleTaskProcessor.RepairPreparationOutcome.Terminal,
                prepared
            );
        }

        await using ApplicationDbContext context = await _database.CreateContextAsync(
            TestContext.Current.CancellationToken
        );
        PersistedTask task = await context.PersistedTasks.FirstAsync(
            t => t.Id == _repairTaskId,
            TestContext.Current.CancellationToken
        );
        Assert.Equal(PersistedTaskStatus.Failed, task.Status);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RepairsAMissingPageOverRealGrpcAndMergesIt()
    {
        // The upscaled chapter is missing "001"; the source still has it.
        Directory.CreateDirectory(Path.GetDirectoryName(_upscaledPath)!);
        using (ZipArchive zip = ZipFile.Open(_upscaledPath, ZipArchiveMode.Create))
        {
            WriteEntry(zip, "002.webp", new byte[] { 6, 5, 4 });
        }

        _metadata
            .AnalyzePageDifferencesAsync(Arg.Any<string?>(), Arg.Any<string?>())
            .Returns(new PageDifferenceResult(new[] { "001" }, Array.Empty<string>()));

        // Prepare the real remote repair state (extracts the archives, builds the missing-pages
        // CBZ); the internal preparation method is invoked directly to avoid driving the whole
        // dispatch loop.
        var processor = _app.Services.GetRequiredService<DistributedUpscaleTaskProcessor>();
        using (IServiceScope scope = _app.Services.CreateScope())
        {
            PersistedTask repairTask = await LoadTaskAsync(_repairTaskId);
            Assert.Equal(
                DistributedUpscaleTaskProcessor.RepairPreparationOutcome.Prepared,
                await processor.PrepareRepairTaskForRemote(
                    (RepairUpscaleTask)repairTask.Data,
                    repairTask,
                    scope.ServiceProvider,
                    CancellationToken.None
                )
            );
        }

        var client = new RemoteUpscalingServiceClient(_channel);
        var sut = CreatePageStreamClient(new FakeWorkerClient());

        await sut.RunAsync(client, _repairTaskId, _profile, TestContext.Current.CancellationToken);

        using ZipArchive result = ZipFile.OpenRead(_upscaledPath);
        Assert.Equal(new byte[] { 3, 2, 1 }, ReadEntry(result, "001.webp"));
        Assert.Equal(new byte[] { 6, 5, 4 }, ReadEntry(result, "002.webp"));

        await using ApplicationDbContext context = await _database.CreateContextAsync(
            TestContext.Current.CancellationToken
        );
        PersistedTask task = await context.PersistedTasks.FirstAsync(
            t => t.Id == _repairTaskId,
            TestContext.Current.CancellationToken
        );
        Assert.Equal(PersistedTaskStatus.Completed, task.Status);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RepairsAMissingPageOverRealGrpcAndMergesPerPageMetadata()
    {
        // The upscaled chapter is missing "001"; the old archive still carries a full marker
        // recording the surviving 002 page (server side, 3x) with its entry names and an
        // encoding snapshot, and the source has both pages.
        Directory.CreateDirectory(Path.GetDirectoryName(_upscaledPath)!);
        IUpscalerJsonHandlingService markerWriter =
            _app.Services.GetRequiredService<IUpscalerJsonHandlingService>();
        await using (
            ZipArchive zip = await ZipFile.OpenAsync(
                _upscaledPath,
                ZipArchiveMode.Create,
                TestContext.Current.CancellationToken
            )
        )
        {
            WriteEntry(zip, "002.webp", new byte[] { 6, 5, 4 });
        }

        await using (
            ZipArchive zip = await ZipFile.OpenAsync(
                _upscaledPath,
                ZipArchiveMode.Update,
                TestContext.Current.CancellationToken
            )
        )
        {
            // The schema-2 writer validates the marker against the archive's image entries, so
            // the marker is written once the archive's pages are in place.
            await markerWriter.WriteUpscalerJsonAsync(
                zip,
                _profile,
                [
                    new SharedPageUpscaleMetadata
                    {
                        PageIndex = 0,
                        Model = UpscaleModel.MangaJaNai2x1200pV1Esrgan70k,
                        UpscalerVersion = "old-v1",
                        ExecutionSide = UpscaleExecutionSide.Server,
                        UpscaledAtUtc = new DateTime(2025, 11, 2, 3, 4, 5, DateTimeKind.Utc),
                        OriginalWidth = 100,
                        OriginalHeight = 200,
                        UpscaledWidth = 400,
                        UpscaledHeight = 800,
                        ScaleFactor = SharedScaleFactor.ThreeX,
                        SourceEntryName = "002.jpg",
                        OutputEntryName = "002.webp",
                        CompressionFormat = SharedCompressionFormat.Webp,
                        Quality = 85,
                        IsGrayscale = false,
                    },
                ],
                TestContext.Current.CancellationToken
            );
        }

        _metadata
            .AnalyzePageDifferencesAsync(Arg.Any<string?>(), Arg.Any<string?>())
            .Returns(new PageDifferenceResult(new[] { "001" }, Array.Empty<string>()));

        // Prepare the real remote repair state (extracts the archives, builds the missing-pages
        // CBZ); the internal preparation method is invoked directly to avoid driving the whole
        // dispatch loop.
        var processor = _app.Services.GetRequiredService<DistributedUpscaleTaskProcessor>();
        using (IServiceScope scope = _app.Services.CreateScope())
        {
            PersistedTask repairTask = await LoadTaskAsync(_repairTaskId);
            Assert.Equal(
                DistributedUpscaleTaskProcessor.RepairPreparationOutcome.Prepared,
                await processor.PrepareRepairTaskForRemote(
                    (RepairUpscaleTask)repairTask.Data,
                    repairTask,
                    scope.ServiceProvider,
                    CancellationToken.None
                )
            );
        }

        var client = new RemoteUpscalingServiceClient(_channel);

        // The real worker negotiates the server's capabilities in the CheckConnection handshake
        // before streaming, and the per-page metadata gate reads the negotiated set, so drive the
        // handshake for real to prove the engine's snapshot rides the wire. Reset the process-wide
        // negotiated state afterwards: the other tests in this class rely on the legacy default
        // (no capability, degraded records).
        RemoteCheckConnectionResponse handshake = await client.CheckConnectionAsync(
            RemoteServerCapabilities.CreateHandshakeRequest(),
            cancellationToken: TestContext.Current.CancellationToken
        );
        Assert.True(handshake.Success);
        RemoteServerCapabilities.Negotiate(handshake.Capabilities);
        try
        {
            // The fake engine describes the run with an encoding snapshot deliberately different from
            // the profile's (Webp/80) and no entry names, so the merge proves both that the engine's
            // snapshot rides the wire and that the manifest's names stamp the record.
            var worker = new FakeWorkerClient
            {
                EngineMetadata = new SharedPageUpscaleMetadata
                {
                    PageIndex = 0,
                    Model = UpscaleModel.MangaJaNai2x1200pV1Esrgan70k,
                    UpscalerVersion = "worker-v1",
                    UpscaledAtUtc = new DateTime(2025, 11, 2, 3, 4, 5, DateTimeKind.Utc),
                    OriginalWidth = 100,
                    OriginalHeight = 200,
                    UpscaledWidth = 400,
                    UpscaledHeight = 800,
                    ScaleFactor = SharedScaleFactor.TwoX,
                    CompressionFormat = SharedCompressionFormat.Png,
                    Quality = 92,
                    IsGrayscale = false,
                },
            };
            var sut = CreatePageStreamClient(worker);

            await sut.RunAsync(
                client,
                _repairTaskId,
                _profile,
                TestContext.Current.CancellationToken
            );

            // The merged archive keeps both pages and carries the merged full marker: the repaired
            // 001 page keeps the worker-side record from the repair work archive, the untouched 002
            // page keeps the old archive's server-side record.
            using ZipArchive result = ZipFile.OpenRead(_upscaledPath);
            Assert.Equal(new byte[] { 3, 2, 1 }, ReadEntry(result, "001.webp"));
            Assert.Equal(new byte[] { 6, 5, 4 }, ReadEntry(result, "002.webp"));

            string markerJson = ReadEntryText(result, "upscaler.json");
            using JsonDocument marker = JsonDocument.Parse(markerJson);
            JsonElement markerRoot = marker.RootElement;
            Assert.Equal(2, markerRoot.GetProperty("schemaVersion").GetInt32());
            JsonElement markerPages = markerRoot.GetProperty("pages");
            Assert.Equal(2, markerPages.GetArrayLength());

            JsonElement page0 = markerPages[0];
            Assert.Equal("001", page0.GetProperty("fileName").GetString());
            JsonElement config0 = page0.GetProperty("upscalerConfig");
            Assert.Equal("worker", config0.GetProperty("executionSide").GetString());
            Assert.Equal(
                (int)UpscaleModel.MangaJaNai2x1200pV1Esrgan70k,
                config0.GetProperty("model").GetInt32()
            );
            Assert.False(config0.TryGetProperty("scalingFactor", out _));
            // The source extension (.jpg) differs from the output extension (.webp), so the
            // writer records the normalized source entry explicitly.
            Assert.Equal("001.jpg", page0.GetProperty("rawSourceFileName").GetString());

            // The repaired page's merged record carries the engine's encoding snapshot, which
            // survived the worker proto, the server's sanitize and the repair merge verbatim.
            JsonElement encoding0 = page0.GetProperty("encoding");
            Assert.Equal(
                (int)SharedCompressionFormat.Png,
                encoding0.GetProperty("compressionFormat").GetInt32()
            );
            Assert.Equal(92, encoding0.GetProperty("quality").GetInt32());

            // The untouched old page keeps the old record's side, scale, model and encoding.
            JsonElement page1 = markerPages[1];
            Assert.Equal("002", page1.GetProperty("fileName").GetString());
            JsonElement config1 = page1.GetProperty("upscalerConfig");
            Assert.Equal("server", config1.GetProperty("executionSide").GetString());
            Assert.Equal(
                (int)SharedScaleFactor.ThreeX,
                config1.GetProperty("scalingFactor").GetInt32()
            );
            Assert.Equal(
                (int)UpscaleModel.MangaJaNai2x1200pV1Esrgan70k,
                config1.GetProperty("model").GetInt32()
            );
            Assert.Equal("002.jpg", page1.GetProperty("rawSourceFileName").GetString());
            JsonElement encoding1 = page1.GetProperty("encoding");
            Assert.Equal(
                (int)SharedCompressionFormat.Webp,
                encoding1.GetProperty("compressionFormat").GetInt32()
            );
            Assert.Equal(85, encoding1.GetProperty("quality").GetInt32());

            // The chapter's rows come from the merged set and are synced against the published bytes.
            await using ApplicationDbContext context = await _database.CreateContextAsync(
                TestContext.Current.CancellationToken
            );
            List<ChapterPageUpscale> rows = await context
                .ChapterPageUpscales.AsNoTracking()
                .Where(p => p.ChapterId == _chapterId)
                .OrderBy(p => p.PageIndex)
                .ToListAsync(TestContext.Current.CancellationToken);
            Assert.Equal(new[] { 0, 1 }, rows.Select(r => r.PageIndex).ToArray());
            Assert.Equal(UpscaleExecutionSide.Worker, rows[0].ExecutionSide);
            Assert.Equal(UpscaleExecutionSide.Server, rows[1].ExecutionSide);
            Assert.Equal(SharedScaleFactor.ThreeX, rows[1].ScaleFactor);
            Assert.Equal(UpscaleModel.MangaJaNai2x1200pV1Esrgan70k, rows[1].Model);

            ChapterUpscaleSyncState syncState = await context
                .ChapterUpscaleSyncStates.AsNoTracking()
                .SingleAsync(s => s.ChapterId == _chapterId, TestContext.Current.CancellationToken);
            Assert.Equal(ChapterUpscaleSyncStatus.Synced, syncState.Status);
            Assert.Equal(new FileInfo(_upscaledPath).Length, syncState.ArchiveLength);

            PersistedTask task = await context.PersistedTasks.FirstAsync(
                t => t.Id == _repairTaskId,
                TestContext.Current.CancellationToken
            );
            Assert.Equal(PersistedTaskStatus.Completed, task.Status);
        }
        finally
        {
            RemoteServerCapabilities.Reset();
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RepairsMixedWidthMissingPages_FinalizesWorkArchiveAndMarkersInNaturalOrder()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        // The source has pages 2, 5 and 10; the old upscaled chapter only has 5 with a complete v2
        // marker. The repair's missing-page list is ordinal ["10", "2"], so the manifest descriptor
        // order is ordinal too, while the repair work archive and marker must be natural ["2", "10"].
        Directory.CreateDirectory(Path.GetDirectoryName(_sourcePath)!);
        if (File.Exists(_sourcePath))
        {
            File.Delete(_sourcePath);
        }

        using (ZipArchive source = ZipFile.Open(_sourcePath, ZipArchiveMode.Create))
        {
            WriteEntry(source, "2.jpg", new byte[] { 2, 0, 1 });
            WriteEntry(source, "5.jpg", new byte[] { 5, 0, 5 });
            WriteEntry(source, "10.jpg", new byte[] { 10, 0, 1 });
        }

        Directory.CreateDirectory(Path.GetDirectoryName(_upscaledPath)!);
        if (File.Exists(_upscaledPath))
        {
            File.Delete(_upscaledPath);
        }

        using (ZipArchive old = ZipFile.Open(_upscaledPath, ZipArchiveMode.Create))
        {
            WriteEntry(old, "5.webp", new byte[] { 5, 5, 5 });
        }

        IUpscalerJsonHandlingService markerService =
            _app.Services.GetRequiredService<IUpscalerJsonHandlingService>();
        await using (
            ZipArchive oldMarkerArchive = await ZipFile.OpenAsync(
                _upscaledPath,
                ZipArchiveMode.Update,
                ct
            )
        )
        {
            await markerService.WriteUpscalerJsonAsync(
                oldMarkerArchive,
                _profile,
                [
                    new SharedPageUpscaleMetadata
                    {
                        PageIndex = 0,
                        Model = UpscaleModel.MangaJaNai2x1200pV1Esrgan70k,
                        UpscalerVersion = "old-v1",
                        ExecutionSide = UpscaleExecutionSide.Server,
                        UpscaledAtUtc = new DateTime(2025, 11, 2, 3, 4, 5, DateTimeKind.Utc),
                        OriginalWidth = 100,
                        OriginalHeight = 200,
                        UpscaledWidth = 400,
                        UpscaledHeight = 800,
                        ScaleFactor = SharedScaleFactor.ThreeX,
                        SourceEntryName = "5.jpg",
                        OutputEntryName = "5.webp",
                        CompressionFormat = SharedCompressionFormat.Webp,
                        Quality = 85,
                        IsGrayscale = false,
                    },
                ],
                ct
            );
        }

        _metadata
            .AnalyzePageDifferencesAsync(Arg.Any<string?>(), Arg.Any<string?>())
            .Returns(new PageDifferenceResult(new[] { "10", "2" }, Array.Empty<string>()));

        var processor = _app.Services.GetRequiredService<DistributedUpscaleTaskProcessor>();
        using (IServiceScope scope = _app.Services.CreateScope())
        {
            PersistedTask repairTask = await LoadTaskAsync(_repairTaskId);
            Assert.Equal(
                DistributedUpscaleTaskProcessor.RepairPreparationOutcome.Prepared,
                await processor.PrepareRepairTaskForRemote(
                    (RepairUpscaleTask)repairTask.Data,
                    repairTask,
                    scope.ServiceProvider,
                    CancellationToken.None
                )
            );
        }

        string? workArchivePath = processor
            .GetRemoteRepairState(_repairTaskId)
            ?.UpscaledMissingPagesCbzPath;
        Assert.NotNull(workArchivePath);

        // Capture the repair work archive bytes as the finalize commits it, before completion cleans
        // the work path up, so its entry order and marker can be asserted without a production hook.
        byte[]? capturedRepairWorkArchive = null;
        _fileSystem.OnMove = (source, destination, _) =>
        {
            if (string.Equals(destination, workArchivePath, StringComparison.Ordinal))
            {
                capturedRepairWorkArchive = File.ReadAllBytes(source);
            }

            return null;
        };

        var client = new RemoteUpscalingServiceClient(_channel);
        RemoteCheckConnectionResponse handshake = await client.CheckConnectionAsync(
            RemoteServerCapabilities.CreateHandshakeRequest(),
            cancellationToken: ct
        );
        Assert.True(handshake.Success);
        RemoteServerCapabilities.Negotiate(handshake.Capabilities);
        try
        {
            // Descriptor 0 is "10" and descriptor 1 is "2" (ordinal manifest order). Each page's
            // worker metadata is distinct, so swapped pairing or missing reindexing is visible in
            // the work marker and the merged chapter marker.
            var worker = new FakeWorkerClient
            {
                MetadataByIndex = index =>
                    index switch
                    {
                        0 => CompleteWorkerMetadata(
                            0,
                            "ten-v1",
                            SharedScaleFactor.FourX,
                            SharedCompressionFormat.Png,
                            77
                        ),
                        1 => CompleteWorkerMetadata(
                            1,
                            "two-v1",
                            SharedScaleFactor.ThreeX,
                            SharedCompressionFormat.Jpg,
                            66
                        ),
                        _ => null,
                    },
            };
            var sut = CreatePageStreamClient(worker);
            await sut.RunAsync(client, _repairTaskId, _profile, ct);
        }
        finally
        {
            RemoteServerCapabilities.Reset();
        }

        Assert.NotNull(capturedRepairWorkArchive);
        string snapshotPath = Path.Combine(_root, "captured-repair-work.cbz");
        await File.WriteAllBytesAsync(snapshotPath, capturedRepairWorkArchive!, ct);

        // (a) The repair work archive's entries are written in natural order (2 before 10), with
        // each page's own reversed source bytes.
        using (ZipArchive work = ZipFile.OpenRead(snapshotPath))
        {
            Assert.Equal(
                new[] { "2.webp", "10.webp" },
                work.Entries.Where(e => e.FullName != "upscaler.json")
                    .Select(e => e.FullName)
                    .ToArray()
            );
            Assert.Equal(new byte[] { 1, 0, 2 }, ReadEntry(work, "2.webp"));
            Assert.Equal(new byte[] { 1, 0, 10 }, ReadEntry(work, "10.webp"));
        }

        // (b) The work upscaler.json is a strict v2 marker in natural page order, with each
        // descriptor's metadata paired to the right page (not swapped between descriptors 0 and 1).
        UpscalerMarkerReadResult workMarker = await markerService.ReadUpscalerMarkerAsync(
            snapshotPath,
            ct
        );
        Assert.Equal(UpscalerMarkerReadStatus.Found, workMarker.Status);
        Assert.Equal(2, workMarker.Document!.SchemaVersion);
        IReadOnlyList<SharedPageUpscaleMetadata> workPages =
            UpscalerMarkerMetadataMapping.FromMarkerDocument(
                workMarker.Document,
                ["2.webp", "10.webp"]
            );
        Assert.Equal([0, 1], workPages.Select(p => p.PageIndex).ToArray());
        Assert.Equal(["2.webp", "10.webp"], workPages.Select(p => p.OutputEntryName).ToArray());
        Assert.Equal(["2.jpg", "10.jpg"], workPages.Select(p => p.SourceEntryName).ToArray());
        Assert.Equal(["two-v1", "ten-v1"], workPages.Select(p => p.UpscalerVersion).ToArray());
        Assert.Equal(
            [SharedScaleFactor.ThreeX, SharedScaleFactor.FourX],
            workPages.Select(p => p.ScaleFactor).ToArray()
        );
        Assert.Equal(
            [SharedCompressionFormat.Jpg, SharedCompressionFormat.Png],
            workPages.Select(p => p.CompressionFormat).ToArray()
        );
        Assert.Equal([66, 77], workPages.Select(p => p.Quality).ToArray());

        // (c) The merged chapter archive has the surviving 5 between the repaired pages in natural
        // order, its marker stays complete v2, and the repaired metadata lands on the right entries.
        using ZipArchive final = ZipFile.OpenRead(_upscaledPath);
        List<string> finalEntries = ArchivePageEnumerator
            .SelectOrderedImageEntries(final)
            .Select(e => e.FullName)
            .ToList();
        Assert.Equal(["2.webp", "5.webp", "10.webp"], finalEntries);
        Assert.Equal(new byte[] { 1, 0, 2 }, ReadEntry(final, "2.webp"));
        Assert.Equal(new byte[] { 5, 5, 5 }, ReadEntry(final, "5.webp"));
        Assert.Equal(new byte[] { 1, 0, 10 }, ReadEntry(final, "10.webp"));

        UpscalerMarkerReadResult finalMarker = await markerService.ReadUpscalerMarkerAsync(
            _upscaledPath,
            ct
        );
        Assert.Equal(UpscalerMarkerReadStatus.Found, finalMarker.Status);
        Assert.Equal(2, finalMarker.Document!.SchemaVersion);
        IReadOnlyList<SharedPageUpscaleMetadata> finalPages =
            UpscalerMarkerMetadataMapping.FromMarkerDocument(finalMarker.Document, finalEntries);
        Assert.Equal([0, 1, 2], finalPages.Select(p => p.PageIndex).ToArray());
        Assert.Equal(
            ["2.webp", "5.webp", "10.webp"],
            finalPages.Select(p => p.OutputEntryName).ToArray()
        );
        Assert.Equal(
            ["2.jpg", "5.jpg", "10.jpg"],
            finalPages.Select(p => p.SourceEntryName).ToArray()
        );
        Assert.Equal(
            ["two-v1", "old-v1", "ten-v1"],
            finalPages.Select(p => p.UpscalerVersion).ToArray()
        );
        Assert.Equal(
            [SharedScaleFactor.ThreeX, SharedScaleFactor.ThreeX, SharedScaleFactor.FourX],
            finalPages.Select(p => p.ScaleFactor).ToArray()
        );
        Assert.Equal(
            [
                SharedCompressionFormat.Jpg,
                SharedCompressionFormat.Webp,
                SharedCompressionFormat.Png,
            ],
            finalPages.Select(p => p.CompressionFormat).ToArray()
        );
        Assert.Equal([66, 85, 77], finalPages.Select(p => p.Quality).ToArray());
    }

    private static SharedPageUpscaleMetadata CompleteWorkerMetadata(
        int pageIndex,
        string upscalerVersion,
        SharedScaleFactor scaleFactor,
        SharedCompressionFormat compressionFormat,
        int quality
    ) =>
        new()
        {
            PageIndex = pageIndex,
            Model = UpscaleModel.MangaJaNai2x1200pV1Esrgan70k,
            UpscalerVersion = upscalerVersion,
            ExecutionSide = UpscaleExecutionSide.Worker,
            UpscaledAtUtc = new DateTime(2025, 11, 2, 3, 4, 5, DateTimeKind.Utc),
            OriginalWidth = 100,
            OriginalHeight = 200,
            UpscaledWidth = 400,
            UpscaledHeight = 800,
            ScaleFactor = scaleFactor,
            CompressionFormat = compressionFormat,
            Quality = quality,
            IsGrayscale = false,
        };

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RepairFinalizeWithoutPreparedStateRestartsNonTerminally()
    {
        // The upscaled chapter is missing "001"; the source still has it.
        Directory.CreateDirectory(Path.GetDirectoryName(_upscaledPath)!);
        using (ZipArchive zip = ZipFile.Open(_upscaledPath, ZipArchiveMode.Create))
        {
            WriteEntry(zip, "002.webp", new byte[] { 6, 5, 4 });
        }

        _metadata
            .AnalyzePageDifferencesAsync(Arg.Any<string?>(), Arg.Any<string?>())
            .Returns(new PageDifferenceResult(new[] { "001" }, Array.Empty<string>()));

        // Deliberately do NOT prepare the remote repair state: a finalize that lands on a replica
        // without it (or after a requeue cleaned it) must restart the chapter, not fail it terminally.
        var client = new RemoteUpscalingServiceClient(_channel);
        var sut = CreatePageStreamClient(new FakeWorkerClient());

        await Assert.ThrowsAsync<RemotePageStreamRestartException>(() =>
            sut.RunAsync(client, _repairTaskId, _profile, TestContext.Current.CancellationToken)
        );

        await using ApplicationDbContext context = await _database.CreateContextAsync(
            TestContext.Current.CancellationToken
        );
        PersistedTask task = await context.PersistedTasks.FirstAsync(
            t => t.Id == _repairTaskId,
            TestContext.Current.CancellationToken
        );
        Assert.NotEqual(PersistedTaskStatus.Completed, task.Status);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RepairsANestedMissingPageOverRealGrpcAndMergesIt()
    {
        // Nested archive: the upscaled chapter has ch1/001.webp but is missing ch1/002.webp.
        string nestedNotUpscaledDir = Path.Combine(_root, "nested_not_upscaled");
        string nestedUpscaledDir = Path.Combine(_root, "nested_upscaled");
        Directory.CreateDirectory(nestedNotUpscaledDir);
        Directory.CreateDirectory(nestedUpscaledDir);

        string nestedSource = Path.Combine(nestedNotUpscaledDir, "Series", "Chapter 2.cbz");
        string nestedUpscaled = Path.Combine(nestedUpscaledDir, "Series", "Chapter 2.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(nestedSource)!);
        Directory.CreateDirectory(Path.GetDirectoryName(nestedUpscaled)!);
        using (ZipArchive zip = ZipFile.Open(nestedSource, ZipArchiveMode.Create))
        {
            WriteEntry(zip, "ch1/001.jpg", new byte[] { 1, 2, 3 });
            WriteEntry(zip, "ch1/002.jpg", new byte[] { 4, 5, 6 });
        }
        using (ZipArchive zip = ZipFile.Open(nestedUpscaled, ZipArchiveMode.Create))
        {
            WriteEntry(zip, "ch1/001.webp", new byte[] { 9, 9, 9 });
        }

        int nestedTaskId = await SeedNestedRepairAsync(nestedNotUpscaledDir, nestedUpscaledDir);

        _metadata
            .AnalyzePageDifferencesAsync(Arg.Any<string?>(), Arg.Any<string?>())
            .Returns(new PageDifferenceResult(new[] { "002" }, Array.Empty<string>()));

        var processor = _app.Services.GetRequiredService<DistributedUpscaleTaskProcessor>();
        using (IServiceScope scope = _app.Services.CreateScope())
        {
            PersistedTask repairTask = await LoadTaskAsync(nestedTaskId);
            Assert.Equal(
                DistributedUpscaleTaskProcessor.RepairPreparationOutcome.Prepared,
                await processor.PrepareRepairTaskForRemote(
                    (RepairUpscaleTask)repairTask.Data,
                    repairTask,
                    scope.ServiceProvider,
                    CancellationToken.None
                )
            );
        }

        var client = new RemoteUpscalingServiceClient(_channel);
        var sut = CreatePageStreamClient(new FakeWorkerClient());

        await sut.RunAsync(client, nestedTaskId, _profile, TestContext.Current.CancellationToken);

        // The repaired page is merged as a top-level entry (the merge copies by file name); before
        // the flatten fix it was written as ch1/002.webp, missed by the non-recursive merge, and the
        // repair silently no-opped.
        using ZipArchive result = ZipFile.OpenRead(nestedUpscaled);
        Assert.Equal(new byte[] { 6, 5, 4 }, ReadEntry(result, "002.webp"));
        Assert.NotNull(result.GetEntry("ch1/001.webp"));
    }

    private async Task<int> SeedNestedRepairAsync(string notUpscaledDir, string upscaledDir)
    {
        await using ApplicationDbContext context = await _database.CreateContextAsync();

        var library = new Library
        {
            Name = "Nested Library",
            NotUpscaledLibraryPath = notUpscaledDir,
            UpscaledLibraryPath = upscaledDir,
        };
        var manga = new Manga { PrimaryTitle = "Nested Series", Library = library };
        var chapter = new Chapter
        {
            Manga = manga,
            FileName = "Chapter 2.cbz",
            RelativePath = Path.Combine("Series", "Chapter 2.cbz"),
        };
        context.AddRange(library, manga, chapter);
        await context.SaveChangesAsync();

        var task = new PersistedTask
        {
            Data = new RepairUpscaleTask
            {
                ChapterId = chapter.Id,
                UpscalerProfileId = _profile.Id,
            },
            Status = PersistedTaskStatus.Pending,
        };
        context.PersistedTasks.Add(task);
        await context.SaveChangesAsync();
        return task.Id;
    }

    private async Task<PersistedTask> LoadTaskAsync(int taskId)
    {
        await using ApplicationDbContext context = await _database.CreateContextAsync();
        return await context.PersistedTasks.FirstAsync(t => t.Id == taskId);
    }

    private async Task CommitRenameDbAndOriginalAsync(
        CancellationToken ct,
        string newRelative,
        string newSeries
    )
    {
        await using ApplicationDbContext renameDb = await _database.CreateContextAsync(ct);
        Chapter chapter = await renameDb
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .FirstAsync(c => c.Id == _chapterId, ct);
        string notUpscaledRoot = chapter.Manga.Library!.NotUpscaledLibraryPath;
        string oldSource = Path.Combine(notUpscaledRoot, chapter.RelativePath);
        string newSource = Path.Combine(notUpscaledRoot, newRelative);
        if (File.Exists(oldSource))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(newSource)!);
            File.Move(oldSource, newSource);
        }

        chapter.RelativePath = newRelative;
        chapter.Manga.PrimaryTitle = newSeries;
        await renameDb.SaveChangesAsync(ct);
    }

    private async Task CommitRenameDbAndOriginalAndAdoptedTargetAsync(
        CancellationToken ct,
        string newRelative,
        string newSeries,
        string newDestination,
        byte[] adoptedPage1,
        byte[] adoptedPage2
    )
    {
        Directory.CreateDirectory(Path.GetDirectoryName(newDestination)!);
        using (ZipArchive zip = ZipFile.Open(newDestination, ZipArchiveMode.Create))
        {
            WriteEntry(zip, "001.webp", adoptedPage1);
            WriteEntry(zip, "002.webp", adoptedPage2);
            WriteEntry(
                zip,
                "ComicInfo.xml",
                "<ComicInfo><Title>Chapter 1</Title><Series>Old Series</Series><Number>1</Number></ComicInfo>"u8.ToArray()
            );
        }

        await CommitRenameDbAndOriginalAsync(ct, newRelative, newSeries);
    }

    private async Task SeedAsync(string notUpscaledDir, string upscaledDir)
    {
        await using ApplicationDbContext context = await _database.CreateContextAsync();

        var library = new Library
        {
            Name = "Library",
            NotUpscaledLibraryPath = notUpscaledDir,
            UpscaledLibraryPath = upscaledDir,
        };
        var manga = new Manga { PrimaryTitle = "Series", Library = library };
        var chapter = new Chapter
        {
            Manga = manga,
            FileName = "Chapter 1.cbz",
            RelativePath = Path.Combine("Series", "Chapter 1.cbz"),
        };
        context.AddRange(library, _profile, manga, chapter);
        await context.SaveChangesAsync();

        var task = new PersistedTask
        {
            Data = new UpscaleTask { ChapterId = chapter.Id, UpscalerProfileId = _profile.Id },
            Status = PersistedTaskStatus.Pending,
        };
        context.PersistedTasks.Add(task);
        await context.SaveChangesAsync();

        var detectTask = new PersistedTask
        {
            Data = new DetectSplitCandidatesTask { ChapterId = chapter.Id, DetectorVersion = 1 },
            Status = PersistedTaskStatus.Pending,
        };
        context.PersistedTasks.Add(detectTask);
        await context.SaveChangesAsync();

        var repairTask = new PersistedTask
        {
            Data = new RepairUpscaleTask
            {
                ChapterId = chapter.Id,
                UpscalerProfileId = _profile.Id,
            },
            Status = PersistedTaskStatus.Pending,
        };
        context.PersistedTasks.Add(repairTask);
        await context.SaveChangesAsync();

        _chapterId = chapter.Id;
        _taskId = task.Id;
        _detectTaskId = detectTask.Id;
        _repairTaskId = repairTask.Id;
    }

    private static void CreateSourceCbz(string path)
    {
        using ZipArchive zip = ZipFile.Open(path, ZipArchiveMode.Create);
        WriteEntry(zip, "001.jpg", new byte[] { 1, 2, 3 });
        WriteEntry(zip, "002.jpg", new byte[] { 4, 5, 6 });
        WriteEntry(zip, "ComicInfo.xml", "<ComicInfo/>"u8.ToArray());
    }

    /// <summary>
    /// Rewrites the source archive with the first image entry renamed to a same-length non-image name
    /// and the same data, so the file size is identical and only the entry name differs.
    /// </summary>
    private static void RewriteSourceWithoutFirstPage(string path)
    {
        // ZipFile.Open(..., Create) refuses an existing file.
        File.Delete(path);
        using ZipArchive zip = ZipFile.Open(path, ZipArchiveMode.Create);
        WriteEntry(zip, "001.jp2", new byte[] { 1, 2, 3 });
        WriteEntry(zip, "002.jpg", new byte[] { 4, 5, 6 });
        WriteEntry(zip, "ComicInfo.xml", "<ComicInfo/>"u8.ToArray());
    }

    private static byte[] ValidWebpPage(byte variant) =>
        StructuralImageFixtures.Valid(".webp", variant);

    private static void WriteEntry(ZipArchive zip, string name, byte[] data)
    {
        ZipArchiveEntry entry = zip.CreateEntry(name);
        using Stream stream = entry.Open();
        stream.Write(data);
    }

    private static byte[] ReadEntry(ZipArchive zip, string name)
    {
        using Stream stream = zip.GetEntry(name)!.Open();
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    private static string ReadEntryText(ZipArchive zip, string name) =>
        Encoding.UTF8.GetString(ReadEntry(zip, name));

    private static async Task<RemoteUploadPageResponse> UploadPageAsync(
        RemoteUpscalingServiceClient client,
        int taskId,
        int pageIndex,
        byte[] payload,
        string taskIdentity,
        string engineIdentity,
        CancellationToken cancellationToken,
        string attemptId = ""
    )
    {
        using var call = client.UploadPage(cancellationToken: cancellationToken);
        await call.RequestStream.WriteAsync(
            new RemoteUploadPageChunk
            {
                TaskId = taskId,
                PageIndex = pageIndex,
                ChunkNumber = 0,
                Chunk = ByteString.CopyFrom(payload),
                ContentIdentity = taskIdentity,
                EngineIdentity = engineIdentity,
                AttemptId = attemptId,
            },
            cancellationToken
        );
        await call.RequestStream.WriteAsync(
            new RemoteUploadPageChunk
            {
                TaskId = taskId,
                PageIndex = pageIndex,
                ChunkNumber = 1,
                Chunk = ByteString.Empty,
                IsLast = true,
                ContentIdentity = taskIdentity,
                EngineIdentity = engineIdentity,
                AttemptId = attemptId,
            },
            cancellationToken
        );
        await call.RequestStream.CompleteAsync();
        return await call.ResponseAsync;
    }

    /// <summary>
    /// Real filesystem with an optional per-move failure injection for storage-failure tests.
    /// </summary>
    private sealed class MutableFileSystem : IFileSystem
    {
        private readonly GenericFileSystem _inner = new();

        public Func<string, string, bool, Exception?>? OnMove { get; set; }

        public Func<string, Exception?>? OnCreateDirectory { get; set; }

        public void ApplyPermissions(string path) => _inner.ApplyPermissions(path);

        public void CreateDirectory(string path)
        {
            Exception? exception = OnCreateDirectory?.Invoke(path);
            if (exception is not null)
            {
                throw exception;
            }

            _inner.CreateDirectory(path);
        }

        public void Move(string sourceFileName, string destFileName) =>
            Move(sourceFileName, destFileName, overwrite: false);

        public void Move(string sourceFileName, string destFileName, bool overwrite)
        {
            Exception? exception = OnMove?.Invoke(sourceFileName, destFileName, overwrite);
            if (exception is not null)
            {
                throw exception;
            }

            _inner.Move(sourceFileName, destFileName, overwrite);
        }

        public bool FileExists(string path) => _inner.FileExists(path);
    }

    /// <summary>
    /// Delegates to the real PageStreamSpool and exposes a deterministic post-commit hook so a test
    /// can mutate the chapter (e.g. commit a rename) between page-context resolution and assembly.
    /// </summary>
    private sealed class HookedPageSpoolStore(IPageSpoolStore inner) : IPageSpoolStore
    {
        public Action<int>? OnPageCommitted { get; set; }

        public PageStreamSession GetOrCreateSession(
            int taskId,
            string identity,
            string engineIdentity,
            int pageCount
        ) => inner.GetOrCreateSession(taskId, identity, engineIdentity, pageCount);

        public Task<PageStreamSession> GetOrCreateSessionAsync(
            int taskId,
            string identity,
            string engineIdentity,
            IReadOnlyList<SpoolPageDescriptor> pages,
            string sourcePath,
            string? destinationIdentity,
            CancellationToken cancellationToken = default
        ) =>
            inner.GetOrCreateSessionAsync(
                taskId,
                identity,
                engineIdentity,
                pages,
                sourcePath,
                destinationIdentity,
                cancellationToken
            );

        public PageStreamSession? TryGetSession(int taskId) => inner.TryGetSession(taskId);

        public IReadOnlyCollection<int> GetCompletedPages(PageStreamSession session) =>
            inner.GetCompletedPages(session);

        public long GetTotalBytes(PageStreamSession session) => inner.GetTotalBytes(session);

        public long EffectiveMaxTaskBytes => inner.EffectiveMaxTaskBytes;

        public FileStream BeginPageWrite(
            PageStreamSession session,
            int pageIndex,
            out string tempPath
        ) => inner.BeginPageWrite(session, pageIndex, out tempPath);

        public CommitPageResult TryCommitPage(
            PageStreamSession session,
            string expectedIdentity,
            string expectedEngineIdentity,
            int pageIndex,
            string tempPath,
            long size = 0,
            SharedPageUpscaleMetadata? pageMetadata = null
        )
        {
            CommitPageResult result = inner.TryCommitPage(
                session,
                expectedIdentity,
                expectedEngineIdentity,
                pageIndex,
                tempPath,
                size,
                pageMetadata
            );
            if (result == CommitPageResult.Committed)
            {
                OnPageCommitted?.Invoke(pageIndex);
            }

            return result;
        }

        public IReadOnlyDictionary<int, SharedPageUpscaleMetadata> GetPageMetadata(
            PageStreamSession session
        ) => inner.GetPageMetadata(session);

        public ReserveInFlightResult TryReserveInFlight(
            PageStreamSession session,
            int pageIndex,
            long bytes,
            out long generation
        ) => inner.TryReserveInFlight(session, pageIndex, bytes, out generation);

        public void ReleaseInFlight(PageStreamSession session, long generation, long bytes) =>
            inner.ReleaseInFlight(session, generation, bytes);

        public bool IsComplete(PageStreamSession session) => inner.IsComplete(session);

        public bool TryBeginAssembly(PageStreamSession session, string expectedIdentity) =>
            inner.TryBeginAssembly(session, expectedIdentity);

        public bool IsFinalized(PageStreamSession session) => inner.IsFinalized(session);

        public void EndAssembly(PageStreamSession session) => inner.EndAssembly(session);

        public void ForgetMissingPages(PageStreamSession session) =>
            inner.ForgetMissingPages(session);

        public void Assemble(
            PageStreamSession session,
            string expectedIdentity,
            string sourcePath,
            IReadOnlyList<SpoolPageDescriptor> pages,
            string destinationPath
        ) => inner.Assemble(session, expectedIdentity, sourcePath, pages, destinationPath);

        public void AssemblePagesOnly(
            PageStreamSession session,
            string expectedIdentity,
            IReadOnlyList<SpoolPageDescriptor> pages,
            string destinationPath
        ) => inner.AssemblePagesOnly(session, expectedIdentity, pages, destinationPath);

        public string? Detach(PageStreamSession session) => inner.Detach(session);

        public bool SealSession(PageStreamSession session, PageSpoolState state) =>
            inner.SealSession(session, state);

        public void DeleteDirectory(string directory) => inner.DeleteDirectory(directory);
    }

    /// <summary>
    /// Fake local worker: "upscales" each page by reversing its bytes. Optionally throws after N
    /// pages to simulate a worker/connection drop.
    /// </summary>
    private sealed class FakeWorkerClient : IMangaJaNaiWorkerClient
    {
        public int? DropAfterPages { get; init; }
        public int ProcessedPages { get; private set; }

        /// <summary>
        ///     The per-page metadata the fake engine reports for every page (null when the engine
        ///     does not describe the run). Tests use it to prove the engine's own snapshot —
        ///     encoding format/quality among them — rides the wire into the server's spool and
        ///     the merged marker; the entry names and side are stamped by the real client from
        ///     the manifest regardless.
        /// </summary>
        public SharedPageUpscaleMetadata? EngineMetadata { get; init; }

        /// <summary>
        ///     Optional per-page metadata override keyed by the page's manifest index (index 0 is
        ///     the first manifest descriptor, which for repair is not necessarily natural order).
        ///     Lets a test give each descriptor a distinct metadata snapshot to prove the finalize
        ///     pairs records back to the right descriptor after reindexing.
        /// </summary>
        public Func<int, SharedPageUpscaleMetadata?>? MetadataByIndex { get; init; }

        public async Task<UpscaleJobResult> RunChapterAsync(
            ChapterJobRequest request,
            IAsyncEnumerable<ChapterPage> pages,
            IProgress<UpscaleProgress>? progress,
            Action<UpscaleJobFile> onPageDone,
            CancellationToken cancellationToken,
            TimeSpan? timeout
        )
        {
            var files = new List<UpscaleJobFile>();
            await foreach (ChapterPage page in pages.WithCancellation(cancellationToken))
            {
                byte[] source = await File.ReadAllBytesAsync(page.Path, cancellationToken);
                string outputPath = Path.Combine(
                    request.OutputFolder,
                    $"{Path.GetFileNameWithoutExtension(page.Name)}.webp"
                );
                await File.WriteAllBytesAsync(
                    outputPath,
                    source.Reverse().ToArray(),
                    cancellationToken
                );

                var file = new UpscaleJobFile(
                    page.Name,
                    outputPath,
                    UpscaleJobStatus.Success,
                    MetadataByIndex?.Invoke(page.Index) ?? EngineMetadata
                );
                files.Add(file);
                onPageDone(file);
                ProcessedPages++;

                if (DropAfterPages is int dropAt && ProcessedPages >= dropAt)
                {
                    throw new IOException("simulated drop");
                }
            }

            return new UpscaleJobResult(request.Id, "ok", files, 0);
        }

        public Task<UpscaleJobResult> RunJobAsync(
            UpscaleJobRequest request,
            IProgress<UpscaleProgress>? progress,
            CancellationToken cancellationToken,
            TimeSpan? timeout
        ) => throw new NotSupportedException();

        public Task<bool> ReleaseGpuCacheAsync(CancellationToken cancellationToken) =>
            Task.FromResult(true);
    }

    /// <summary>Authenticates every request as the API-key scheme.</summary>
    private sealed class TestApiKeyHandler : AuthenticationHandler<AuthenticationSchemeOptions>
    {
        public TestApiKeyHandler(
            IOptionsMonitor<AuthenticationSchemeOptions> options,
            ILoggerFactory logger,
            UrlEncoder encoder
        )
            : base(options, logger, encoder) { }

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var principal = new ClaimsPrincipal(new ClaimsIdentity("Test"));
            return Task.FromResult(
                AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name))
            );
        }
    }
}
