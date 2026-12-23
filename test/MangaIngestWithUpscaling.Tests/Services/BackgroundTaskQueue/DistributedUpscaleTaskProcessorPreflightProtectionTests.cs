using System.Data.Common;
using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.Integrations;
using MangaIngestWithUpscaling.Services.MetadataHandling;
using MangaIngestWithUpscaling.Services.RepairServices;
using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Testing;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.BackgroundTaskQueue;

/// <summary>
///     Regression tests for the library-gated, bounded-retry preflight protection index in the
///     distributed upscale handoff path. A completed library-wide mutation can overlap the slow
///     original-index load; without holding the library mutation gate and retrying a stamp advance
///     the freshly loaded snapshot is already stale and valid tasks are refused.
/// </summary>
public class DistributedUpscaleTaskProcessorPreflightProtectionTests : IAsyncDisposable
{
    private const string ValidUpscalerJson =
        "{\"name\":\"MangaJaNai 2x\",\"upscalerMethod\":0,\"scalingFactor\":2,\"compressionFormat\":1,\"quality\":90}";

    private readonly TestDatabase _database;
    private readonly string _tempRoot;
    private readonly string _notRoot;
    private readonly string _upscaledRoot;

    public DistributedUpscaleTaskProcessorPreflightProtectionTests()
    {
        _database = TestDatabaseFactory.Create();
        _tempRoot = Directory.CreateTempSubdirectory("dist-preflight-").FullName;
        _notRoot = Path.Combine(_tempRoot, "not-upscaled");
        _upscaledRoot = Path.Combine(_tempRoot, "upscaled");
        Directory.CreateDirectory(_notRoot);
        Directory.CreateDirectory(_upscaledRoot);
        using (ApplicationDbContext schema = _database.CreateContext()) { }
    }

    public async ValueTask DisposeAsync()
    {
        await _database.DisposeAsync();
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task GetTask_WhenCompletedMutationAdvancesDuringPreflightIndexLoad_RetriesUnderHeldGateAndHandsOffUpscaleTask()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (int chapterId, int profileId, string relativePath) = await SeedSingleChapterAsync(ct);
        string originalPath = Path.Combine(_notRoot, relativePath);
        byte[] originalBytes = await File.ReadAllBytesAsync(originalPath, ct);
        string upscaledPath = Path.Combine(_upscaledRoot, relativePath);
        string?[] roots = [_notRoot, _upscaledRoot];
        int bumps = 0;
        var interceptor = new IndexLoadMutationInterceptor(loadNumber =>
        {
            if (loadNumber == 1)
            {
                Interlocked.Increment(ref bumps);
                LibraryArchiveMutationGate.MarkLibraryMutated(roots);
            }
        });
        await using ServiceProvider provider = BuildProvider(interceptor, null);
        (TaskQueue taskQueue, DistributedUpscaleTaskProcessor processor) = CreateProcessor(
            provider
        );
        int taskId = await EnqueueUpscaleTaskAsync(taskQueue, chapterId, profileId, ct);
        await taskQueue.EnqueueAsync(new DetectSplitCandidatesTask(999_999, 1));

        var serviceCts = new CancellationTokenSource();
        await processor.StartAsync(serviceCts.Token);
        try
        {
            PersistedTask? handedOff = await processor
                .GetTask(ct)
                .WaitAsync(TimeSpan.FromSeconds(30), ct);

            Assert.NotNull(handedOff);
            Assert.IsType<UpscaleTask>(handedOff!.Data);
            UpscaleTask handedData = Assert.IsType<UpscaleTask>(handedOff.Data);
            Assert.Equal(chapterId, handedData.ChapterId);
            Assert.Equal(1, bumps);
            Assert.Equal(2, interceptor.LoadCount);
            Assert.NotEqual(PersistedTaskStatus.Failed, await GetStatusAsync(taskId, ct));

            PersistedTask? sentinel = await processor
                .GetTask(ct)
                .WaitAsync(TimeSpan.FromSeconds(30), ct);
            Assert.NotNull(sentinel);
            Assert.IsType<DetectSplitCandidatesTask>(sentinel!.Data);
        }
        finally
        {
            await serviceCts.CancelAsync();
            await processor.StopAsync(CancellationToken.None);
        }

        Assert.Equal(originalBytes, await File.ReadAllBytesAsync(originalPath, ct));
        Assert.False(File.Exists(upscaledPath));
        Assert.False(await IsChapterUpscaledAsync(chapterId, ct));
        Assert.False(LibraryArchiveMutationGate.IsTracked(_notRoot));
        Assert.False(LibraryArchiveMutationGate.IsTracked(_upscaledRoot));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task GetTask_DuringPreflightIndexLoad_HoldsLibraryMutationGateAgainstCompetingGatedMutation()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (int chapterId, int profileId, _) = await SeedSingleChapterAsync(ct);
        string?[] roots = [_notRoot, _upscaledRoot];
        bool competingBatchBlocked = false;
        var interceptor = new IndexLoadMutationInterceptor(loadNumber =>
        {
            LibraryMutationBatch? competing = LibraryArchiveMutationGate.TryAcquireBatch(roots);
            if (loadNumber == 1)
            {
                competingBatchBlocked = competing is null;
            }

            competing?.Dispose();
        });
        await using ServiceProvider provider = BuildProvider(interceptor, null);
        (TaskQueue taskQueue, DistributedUpscaleTaskProcessor processor) = CreateProcessor(
            provider
        );
        await EnqueueUpscaleTaskAsync(taskQueue, chapterId, profileId, ct);

        var serviceCts = new CancellationTokenSource();
        await processor.StartAsync(serviceCts.Token);
        try
        {
            PersistedTask? handedOff = await processor
                .GetTask(ct)
                .WaitAsync(TimeSpan.FromSeconds(30), ct);

            Assert.NotNull(handedOff);
            Assert.IsType<UpscaleTask>(handedOff!.Data);
        }
        finally
        {
            await serviceCts.CancelAsync();
            await processor.StopAsync(CancellationToken.None);
        }

        Assert.True(
            competingBatchBlocked,
            "the preflight index load must run while holding the library mutation gate so a concurrent gated mutation cannot acquire it"
        );
        Assert.Equal(1, interceptor.LoadCount);
        Assert.False(LibraryArchiveMutationGate.IsTracked(_notRoot));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task GetTask_WhenEveryPreflightIndexLoadAdvancesMutation_FailsClosedAfterBoundedAttempts()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (int chapterId, int profileId, string relativePath) = await SeedSingleChapterAsync(ct);
        string originalPath = Path.Combine(_notRoot, relativePath);
        byte[] originalBytes = await File.ReadAllBytesAsync(originalPath, ct);
        string upscaledPath = Path.Combine(_upscaledRoot, relativePath);
        string?[] roots = [_notRoot, _upscaledRoot];
        int bumps = 0;
        var interceptor = new IndexLoadMutationInterceptor(loadNumber =>
        {
            Interlocked.Increment(ref bumps);
            LibraryArchiveMutationGate.MarkLibraryMutated(roots);
        });
        await using ServiceProvider provider = BuildProvider(interceptor, null);
        (TaskQueue taskQueue, DistributedUpscaleTaskProcessor processor) = CreateProcessor(
            provider
        );
        int taskId = await EnqueueUpscaleTaskAsync(taskQueue, chapterId, profileId, ct);
        await taskQueue.EnqueueAsync(new DetectSplitCandidatesTask(999_998, 1));

        var serviceCts = new CancellationTokenSource();
        await processor.StartAsync(serviceCts.Token);
        try
        {
            PersistedTask? handedOff = await processor
                .GetTask(ct)
                .WaitAsync(TimeSpan.FromSeconds(30), ct);

            Assert.NotNull(handedOff);
            Assert.IsType<DetectSplitCandidatesTask>(handedOff!.Data);
        }
        finally
        {
            await serviceCts.CancelAsync();
            await processor.StopAsync(CancellationToken.None);
        }

        Assert.Equal(OriginalArchiveProtectionPreflight.MaxLoadAttempts, interceptor.LoadCount);
        Assert.Equal(OriginalArchiveProtectionPreflight.MaxLoadAttempts, bumps);
        Assert.Equal(PersistedTaskStatus.Failed, await GetStatusAsync(taskId, ct));
        Assert.Equal(originalBytes, await File.ReadAllBytesAsync(originalPath, ct));
        Assert.False(File.Exists(upscaledPath));
        Assert.False(await IsChapterUpscaledAsync(chapterId, ct));
        Assert.Empty(Directory.GetFiles(_tempRoot, ".miwu-*.tmp", SearchOption.AllDirectories));
        Assert.False(LibraryArchiveMutationGate.IsTracked(_notRoot));
        Assert.False(LibraryArchiveMutationGate.IsTracked(_upscaledRoot));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task GetTask_ConsecutiveUpscaleTasksAfterCompletedMutations_AllHandOffWithoutStaleRefusal()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string[] relativePaths = ["Series/Ch1.cbz", "Series/Ch2.cbz", "Series/Ch3.cbz"];
        (int[] chapterIds, int profileId) = await SeedChaptersAsync(relativePaths, ct);
        string?[] roots = [_notRoot, _upscaledRoot];
        int bumps = 0;
        int armBump = 0;
        var interceptor = new IndexLoadMutationInterceptor(loadNumber =>
        {
            if (Interlocked.Exchange(ref armBump, 0) == 1)
            {
                Interlocked.Increment(ref bumps);
                LibraryArchiveMutationGate.MarkLibraryMutated(roots);
            }
        });
        await using ServiceProvider provider = BuildProvider(interceptor, null);
        (TaskQueue taskQueue, DistributedUpscaleTaskProcessor processor) = CreateProcessor(
            provider
        );
        foreach (int chapterId in chapterIds)
        {
            await EnqueueUpscaleTaskAsync(taskQueue, chapterId, profileId, ct);
        }

        await taskQueue.EnqueueAsync(new DetectSplitCandidatesTask(999_991, 1));

        var serviceCts = new CancellationTokenSource();
        await processor.StartAsync(serviceCts.Token);
        try
        {
            foreach (int chapterId in chapterIds)
            {
                Volatile.Write(ref armBump, 1);
                PersistedTask? handedOff = await processor
                    .GetTask(ct)
                    .WaitAsync(TimeSpan.FromSeconds(30), ct);

                Assert.NotNull(handedOff);
                UpscaleTask handedData = Assert.IsType<UpscaleTask>(handedOff!.Data);
                Assert.Equal(chapterId, handedData.ChapterId);
            }

            PersistedTask? sentinel = await processor
                .GetTask(ct)
                .WaitAsync(TimeSpan.FromSeconds(30), ct);
            Assert.NotNull(sentinel);
            Assert.IsType<DetectSplitCandidatesTask>(sentinel!.Data);
        }
        finally
        {
            await serviceCts.CancelAsync();
            await processor.StopAsync(CancellationToken.None);
        }

        Assert.Equal(relativePaths.Length, bumps);
        Assert.Equal(relativePaths.Length * 2, interceptor.LoadCount);
        foreach ((int chapterId, string relativePath) in chapterIds.Zip(relativePaths))
        {
            Assert.False(await IsChapterUpscaledAsync(chapterId, ct));
            Assert.False(File.Exists(Path.Combine(_upscaledRoot, relativePath)));
            Assert.Equal(
                Encoding.UTF8.GetBytes($"original:{relativePath}"),
                await File.ReadAllBytesAsync(Path.Combine(_notRoot, relativePath), ct)
            );
        }

        Assert.False(LibraryArchiveMutationGate.IsTracked(_notRoot));
        Assert.False(LibraryArchiveMutationGate.IsTracked(_upscaledRoot));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task GetTask_WhenExistingTargetIsVerifiedAndMutationsAdvanceAtLoadAndPagesEqual_AdoptsWithoutStaleRefusalOrNestedGateDeadlock()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (int chapterId, int profileId, string relativePath) = await SeedSingleChapterAsync(ct);
        string originalPath = Path.Combine(_notRoot, relativePath);
        string targetPath = Path.Combine(_upscaledRoot, relativePath);
        string comicInfo = ComicInfoXml("Series", "Ch1", "1");
        CreateValidCbz(originalPath, comicInfo);
        CreateValidCbz(targetPath, comicInfo, ValidUpscalerJson);
        byte[] originalBytes = await File.ReadAllBytesAsync(originalPath, ct);
        string?[] roots = [_notRoot, _upscaledRoot];
        int bumps = 0;
        var interceptor = new IndexLoadMutationInterceptor(loadNumber =>
        {
            if (loadNumber == 1)
            {
                Interlocked.Increment(ref bumps);
                LibraryArchiveMutationGate.MarkLibraryMutated(roots);
            }
        });
        IMetadataHandlingService realMetadata = new MetadataHandlingService(
            Substitute.For<ILogger<MetadataHandlingService>>(),
            new GenericFileSystem()
        );
        IMetadataHandlingService metadata = Substitute.For<IMetadataHandlingService>();
        metadata
            .PagesEqualAsync(Arg.Any<string?>(), Arg.Any<string?>())
            .Returns(callInfo =>
            {
                Interlocked.Increment(ref bumps);
                LibraryArchiveMutationGate.MarkLibraryMutated(roots);
                return realMetadata.PagesEqualAsync(
                    callInfo.ArgAt<string?>(0),
                    callInfo.ArgAt<string?>(1)
                );
            });
        metadata
            .ReadComicInfoAsync(Arg.Any<string>())
            .Returns(callInfo => realMetadata.ReadComicInfoAsync(callInfo.ArgAt<string>(0)));
        await using ServiceProvider provider = BuildProvider(interceptor, metadata);
        (TaskQueue taskQueue, DistributedUpscaleTaskProcessor processor) = CreateProcessor(
            provider
        );
        int taskId = await EnqueueUpscaleTaskAsync(taskQueue, chapterId, profileId, ct);
        await taskQueue.EnqueueAsync(new DetectSplitCandidatesTask(999_997, 1));

        var serviceCts = new CancellationTokenSource();
        await processor.StartAsync(serviceCts.Token);
        try
        {
            PersistedTask? completedHandoff = await processor
                .GetTask(ct)
                .WaitAsync(TimeSpan.FromSeconds(30), ct);

            Assert.NotNull(completedHandoff);
            Assert.IsType<DetectSplitCandidatesTask>(completedHandoff!.Data);
        }
        finally
        {
            await serviceCts.CancelAsync();
            await processor.StopAsync(CancellationToken.None);
        }

        Assert.Equal(2, bumps);
        // First load is invalidated by the index-load mutation and retried under the gate; the
        // metadata callback then advances the version again, so the existing-target verification
        // session reloads the stale pre-flight snapshot fresh under its own short gate hold.
        Assert.Equal(3, interceptor.LoadCount);
        Assert.Equal(PersistedTaskStatus.Completed, await GetStatusAsync(taskId, ct));
        Assert.True(await IsChapterUpscaledAsync(chapterId, ct));
        Assert.Equal(originalBytes, await File.ReadAllBytesAsync(originalPath, ct));
        Assert.True(File.Exists(targetPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(_notRoot));
        Assert.False(LibraryArchiveMutationGate.IsTracked(_upscaledRoot));
    }

    private ServiceProvider BuildProvider(
        IInterceptor interceptor,
        IMetadataHandlingService? metadata
    )
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<ApplicationDbContext>(options =>
        {
            _database.Configure(options);
            options.AddInterceptors(interceptor);
        });
        var cleanup = Substitute.For<IQueueCleanup>();
        cleanup.CleanupAsync().Returns(Task.FromResult<IReadOnlyList<int>>(Array.Empty<int>()));
        services.AddScoped<IQueueCleanup>(_ => cleanup);
        services.AddSingleton<IOptions<UpscalerConfig>>(
            Options.Create(new UpscalerConfig { RemoteOnly = true })
        );
        IMetadataHandlingService effectiveMetadata = metadata
            ?? Substitute.For<IMetadataHandlingService>();
        services.AddScoped(_ => effectiveMetadata);
        services.AddScoped<IRepairService>(_ => Substitute.For<IRepairService>());
        services.AddScoped(_ => Substitute.For<IMangaMetadataChanger>());
        services.AddScoped(_ => Substitute.For<IChapterChangedNotifier>());
        services.AddScoped(_ => Substitute.For<ITaskQueue>());
        services.AddScoped<IFileSystem>(_ => new GenericFileSystem());
        return services.BuildServiceProvider();
    }

    private (TaskQueue TaskQueue, DistributedUpscaleTaskProcessor Processor) CreateProcessor(
        ServiceProvider provider
    )
    {
        var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();
        var persistence = new TaskPersistenceService(scopeFactory);
        var taskQueue = new TaskQueue(
            scopeFactory,
            provider.GetRequiredService<ILogger<TaskQueue>>()
        );
        var processor = new DistributedUpscaleTaskProcessor(
            taskQueue,
            scopeFactory,
            provider.GetRequiredService<IOptions<UpscalerConfig>>(),
            provider.GetRequiredService<ILogger<DistributedUpscaleTaskProcessor>>(),
            persistence
        );
        return (taskQueue, processor);
    }

    private async Task<(int ChapterId, int ProfileId, string RelativePath)> SeedSingleChapterAsync(
        CancellationToken cancellationToken
    )
    {
        const string relativePath = "Series/Ch1.cbz";
        (int[] chapterIds, int profileId) = await SeedChaptersAsync(
            [relativePath],
            cancellationToken
        );
        return (chapterIds[0], profileId, relativePath);
    }

    private async Task<(int[] ChapterIds, int ProfileId)> SeedChaptersAsync(
        string[] relativePaths,
        CancellationToken cancellationToken
    )
    {
        await using ApplicationDbContext seed = await _database.CreateContextAsync(
            cancellationToken
        );
        var profile = new UpscalerProfile
        {
            Name = "Distribution Profile",
            ScalingFactor = ScaleFactor.TwoX,
            CompressionFormat = CompressionFormat.Png,
            Quality = 90,
        };
        var library = new Library
        {
            Name = "Distribution Library",
            NotUpscaledLibraryPath = _notRoot,
            UpscaledLibraryPath = _upscaledRoot,
        };
        var manga = new Manga
        {
            PrimaryTitle = "Series",
            Library = library,
            UpscalerProfilePreference = profile,
        };
        var chapters = new List<Chapter>();
        foreach (string relativePath in relativePaths)
        {
            var chapter = new Chapter
            {
                Manga = manga,
                FileName = Path.GetFileName(relativePath),
                RelativePath = relativePath,
                UpscalerProfile = profile,
                IsUpscaled = false,
            };
            manga.Chapters.Add(chapter);
            chapters.Add(chapter);
            string sourcePath = Path.Combine(_notRoot, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
            await File.WriteAllBytesAsync(
                sourcePath,
                Encoding.UTF8.GetBytes($"original:{relativePath}"),
                cancellationToken
            );
        }

        library.MangaSeries.Add(manga);
        seed.Libraries.Add(library);
        seed.UpscalerProfiles.Add(profile);
        await seed.SaveChangesAsync(cancellationToken);
        return (chapters.Select(c => c.Id).ToArray(), profile.Id);
    }

    private async Task<int> EnqueueUpscaleTaskAsync(
        TaskQueue taskQueue,
        int chapterId,
        int profileId,
        CancellationToken cancellationToken
    )
    {
        var task = new UpscaleTask { ChapterId = chapterId, UpscalerProfileId = profileId };
        await taskQueue.EnqueueAsync(task);
        return taskQueue
            .GetUpscaleSnapshot()
            .Single(t => t.Data is UpscaleTask u && u.ChapterId == chapterId)
            .Id;
    }

    private async Task<PersistedTaskStatus?> GetStatusAsync(int id, CancellationToken ct)
    {
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        PersistedTask? task = await db
            .PersistedTasks.AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == id, ct);
        return task?.Status;
    }

    private async Task<bool> IsChapterUpscaledAsync(int chapterId, CancellationToken ct)
    {
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        return await db
            .Chapters.AsNoTracking()
            .Where(c => c.Id == chapterId)
            .Select(c => c.IsUpscaled)
            .FirstAsync(ct);
    }

    private static string ComicInfoXml(string series, string title, string number)
    {
        var root = new XElement("ComicInfo");
        root.Add(new XElement("Series", series));
        root.Add(new XElement("Title", title));
        root.Add(new XElement("Number", number));
        return new XDocument(root).ToString(SaveOptions.DisableFormatting);
    }

    private static void CreateValidCbz(
        string path,
        string comicInfoXml,
        string? upscalerJson = null
    )
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using FileStream stream = File.Create(path);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);

        void WriteEntry(string name, byte[] content)
        {
            ZipArchiveEntry entry = archive.CreateEntry(name);
            using Stream entryStream = entry.Open();
            entryStream.Write(content);
        }

        WriteEntry("001.png", StructuralImageFixtures.Valid(".png"));
        WriteEntry("ComicInfo.xml", Encoding.UTF8.GetBytes(comicInfoXml));
        if (upscalerJson is not null)
        {
            WriteEntry("upscaler.json", Encoding.UTF8.GetBytes(upscalerJson));
        }
    }

    private sealed class IndexLoadMutationInterceptor(Action<int> onIndexLoad)
        : DbCommandInterceptor
    {
        private int _loadCount;

        public int LoadCount => Volatile.Read(ref _loadCount);

        public override ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            DbDataReader result,
            CancellationToken cancellationToken = default
        )
        {
            OnQuery(command);
            return ValueTask.FromResult(result);
        }

        public override DbDataReader ReaderExecuted(
            DbCommand command,
            CommandExecutedEventData eventData,
            DbDataReader result
        )
        {
            OnQuery(command);
            return result;
        }

        private void OnQuery(DbCommand command)
        {
            if (!IsIndexChapterQuery(command))
            {
                return;
            }

            int loadNumber = Interlocked.Increment(ref _loadCount);
            onIndexLoad(loadNumber);
        }

        private static bool IsIndexChapterQuery(DbCommand command)
        {
            string text = command.CommandText;
            return text.AsSpan()
                    .TrimStart()
                    .StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)
                && text.Contains("FROM \"Chapters\"", StringComparison.OrdinalIgnoreCase)
                && text.Contains("JOIN \"MangaSeries\"", StringComparison.OrdinalIgnoreCase)
                && text.Contains("\"LibraryId\"", StringComparison.OrdinalIgnoreCase)
                && text.Contains("\"RelativePath\"", StringComparison.OrdinalIgnoreCase)
                && !text.Contains("\"IsUpscaled\"", StringComparison.OrdinalIgnoreCase)
                && !text.Contains("\"UpscalerProfileId\"", StringComparison.OrdinalIgnoreCase);
        }
    }
}
