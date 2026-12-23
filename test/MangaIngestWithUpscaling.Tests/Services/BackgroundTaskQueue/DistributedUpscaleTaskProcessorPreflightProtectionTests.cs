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
    public async Task GetTask_DuringPreflightIndexLoad_LoadsOutsideExclusiveGate()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (int chapterId, int profileId, _) = await SeedSingleChapterAsync(ct);
        string?[] roots = [_notRoot, _upscaledRoot];
        bool competingBatchAcquired = false;
        var interceptor = new IndexLoadMutationInterceptor(loadNumber =>
        {
            if (loadNumber == 1)
            {
                using LibraryMutationBatch? competing = LibraryArchiveMutationGate.TryAcquireBatch(
                    roots
                );
                competingBatchAcquired = competing is not null;
            }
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
            competingBatchAcquired,
            "the optimistic preflight index load must run outside the exclusive library mutation gate"
        );
        Assert.Equal(1, interceptor.LoadCount);
        Assert.False(LibraryArchiveMutationGate.IsTracked(_notRoot));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task GetTask_WhileExclusiveWriterHoldsGate_QueuesReadLeaseUntilWriterReleases()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (int chapterId, int profileId, _) = await SeedSingleChapterAsync(ct);
        string?[] roots = [_notRoot, _upscaledRoot];
        var interceptor = new IndexLoadMutationInterceptor(_ => { });
        await using ServiceProvider provider = BuildProvider(interceptor, null);
        (TaskQueue taskQueue, DistributedUpscaleTaskProcessor processor) = CreateProcessor(
            provider
        );
        await EnqueueUpscaleTaskAsync(taskQueue, chapterId, profileId, ct);

        using LibraryArchiveMutationLease writer = await LibraryArchiveMutationGate.AcquireAsync(
            roots,
            ct
        );
        var serviceCts = new CancellationTokenSource();
        await processor.StartAsync(serviceCts.Token);
        try
        {
            Task<PersistedTask?> handoffTask = processor.GetTask(ct);
            await LibraryArchiveMutationGate
                .WaitForReferencesAtLeastAsync(_notRoot, 2, ct)
                .WaitAsync(TimeSpan.FromSeconds(30), ct);
            Assert.False(handoffTask.IsCompleted);
            Assert.Equal(1, interceptor.LoadCount);

            writer.Dispose();
            PersistedTask? handedOff = await handoffTask.WaitAsync(TimeSpan.FromSeconds(30), ct);
            Assert.NotNull(handedOff);
            Assert.IsType<UpscaleTask>(handedOff!.Data);
        }
        finally
        {
            await serviceCts.CancelAsync();
            await processor.StopAsync(CancellationToken.None);
        }

        Assert.Equal(1, interceptor.LoadCount);
        Assert.False(LibraryArchiveMutationGate.IsTracked(_notRoot));
        Assert.False(LibraryArchiveMutationGate.IsTracked(_upscaledRoot));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task GetTask_WhenRenameCommitsDuringPreflightIndexLoad_RefreshesChapterRowsAndHandsOff()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (int chapterId, int profileId, string relativePath) = await SeedSingleChapterAsync(ct);
        string oldOriginalPath = Path.Combine(_notRoot, relativePath);
        const string newRelativePath = "Series/Ch1 (renamed).cbz";
        string newOriginalPath = Path.Combine(_notRoot, newRelativePath);
        string?[] roots = [_notRoot, _upscaledRoot];
        int hookCalls = 0;
        var interceptor = new IndexLoadMutationInterceptor(_ => { })
        {
            BeforeIndexLoad = () =>
            {
                if (Interlocked.Increment(ref hookCalls) != 1)
                {
                    return;
                }

                using LibraryMutationBatch batch = LibraryArchiveMutationGate.AcquireBatch(roots);
                batch.MarkMutationStarting();
                File.Move(oldOriginalPath, newOriginalPath);
                using ApplicationDbContext updateDb = _database.CreateContext();
                Chapter chapter = updateDb
                    .Chapters.Include(c => c.Manga)
                    .First(c => c.Id == chapterId);
                chapter.RelativePath = newRelativePath;
                chapter.FileName = Path.GetFileName(newRelativePath);
                chapter.Manga.PrimaryTitle = "Renamed Series";
                updateDb.SaveChanges();
                batch.Dispose();
            },
        };
        await using ServiceProvider provider = BuildProvider(interceptor, null);
        (TaskQueue taskQueue, DistributedUpscaleTaskProcessor processor) = CreateProcessor(
            provider
        );
        int taskId = await EnqueueUpscaleTaskAsync(taskQueue, chapterId, profileId, ct);
        await taskQueue.EnqueueAsync(new DetectSplitCandidatesTask(999_996, 1));

        var serviceCts = new CancellationTokenSource();
        await processor.StartAsync(serviceCts.Token);
        try
        {
            PersistedTask? handedOff = await processor
                .GetTask(ct)
                .WaitAsync(TimeSpan.FromSeconds(30), ct);

            Assert.NotNull(handedOff);
            UpscaleTask handedData = Assert.IsType<UpscaleTask>(handedOff!.Data);
            Assert.Equal(chapterId, handedData.ChapterId);
        }
        finally
        {
            await serviceCts.CancelAsync();
            await processor.StopAsync(CancellationToken.None);
        }

        Assert.Equal(2, hookCalls);
        Assert.Equal(2, interceptor.LoadCount);
        Assert.NotEqual(PersistedTaskStatus.Failed, await GetStatusAsync(taskId, ct));
        Assert.False(File.Exists(oldOriginalPath));
        Assert.True(File.Exists(newOriginalPath));
        Assert.False(File.Exists(Path.Combine(_upscaledRoot, relativePath)));
        Assert.False(File.Exists(Path.Combine(_upscaledRoot, newRelativePath)));
        Assert.False(LibraryArchiveMutationGate.IsTracked(_notRoot));
        Assert.False(LibraryArchiveMutationGate.IsTracked(_upscaledRoot));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task GetTask_WhenChapterMovesToAnotherMangaAndLibraryDuringPreflightIndexLoad_RefreshesGraphAndHandsOff()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (int chapterId, int profileId, string relativePath) = await SeedSingleChapterAsync(ct);
        string oldOriginalPath = Path.Combine(_notRoot, relativePath);
        const string movedRelativePath = "Merged Series/Ch1.cbz";
        string otherNotRoot = Path.Combine(_tempRoot, "other-not-upscaled");
        string otherUpscaledRoot = Path.Combine(_tempRoot, "other-upscaled");
        Directory.CreateDirectory(otherNotRoot);
        Directory.CreateDirectory(otherUpscaledRoot);
        string movedOriginalPath = Path.Combine(otherNotRoot, movedRelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(movedOriginalPath)!);
        string?[] allRoots = [_notRoot, _upscaledRoot, otherNotRoot, otherUpscaledRoot];

        int targetMangaId;
        await using (ApplicationDbContext seed = await _database.CreateContextAsync(ct))
        {
            var movedLibrary = new Library
            {
                Name = "Moved Library",
                NotUpscaledLibraryPath = otherNotRoot,
                UpscaledLibraryPath = otherUpscaledRoot,
            };
            var movedManga = new Manga { PrimaryTitle = "Merged Series", Library = movedLibrary };
            movedLibrary.MangaSeries.Add(movedManga);
            seed.Libraries.Add(movedLibrary);
            await seed.SaveChangesAsync(ct);
            targetMangaId = movedManga.Id;
        }

        int hookCalls = 0;
        var interceptor = new IndexLoadMutationInterceptor(_ => { })
        {
            BeforeIndexLoad = () =>
            {
                if (Interlocked.Increment(ref hookCalls) != 1)
                {
                    return;
                }

                using LibraryMutationBatch batch = LibraryArchiveMutationGate.AcquireBatch(
                    allRoots
                );
                batch.MarkMutationStarting();
                File.Move(oldOriginalPath, movedOriginalPath);
                using ApplicationDbContext update = _database.CreateContext();
                Chapter chapter = update.Chapters.First(c => c.Id == chapterId);
                chapter.MangaId = targetMangaId;
                chapter.RelativePath = movedRelativePath;
                chapter.FileName = Path.GetFileName(movedRelativePath);
                update.SaveChanges();
                batch.Dispose();
            },
        };
        await using ServiceProvider provider = BuildProvider(interceptor, null);
        (TaskQueue taskQueue, DistributedUpscaleTaskProcessor processor) = CreateProcessor(
            provider
        );
        int taskId = await EnqueueUpscaleTaskAsync(taskQueue, chapterId, profileId, ct);
        await taskQueue.EnqueueAsync(new DetectSplitCandidatesTask(999_995, 1));

        var serviceCts = new CancellationTokenSource();
        await processor.StartAsync(serviceCts.Token);
        try
        {
            PersistedTask? handedOff = await processor
                .GetTask(ct)
                .WaitAsync(TimeSpan.FromSeconds(30), ct);

            Assert.NotNull(handedOff);
            UpscaleTask handedData = Assert.IsType<UpscaleTask>(handedOff!.Data);
            Assert.Equal(chapterId, handedData.ChapterId);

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

        Assert.Equal(2, hookCalls);
        Assert.Equal(2, interceptor.LoadCount);
        Assert.NotEqual(PersistedTaskStatus.Failed, await GetStatusAsync(taskId, ct));
        Assert.False(File.Exists(oldOriginalPath));
        Assert.True(File.Exists(movedOriginalPath));
        Assert.False(File.Exists(Path.Combine(_upscaledRoot, relativePath)));
        Assert.False(File.Exists(Path.Combine(otherUpscaledRoot, movedRelativePath)));
        await using (ApplicationDbContext verify = await _database.CreateContextAsync(ct))
        {
            Chapter stored = await verify.Chapters.FirstAsync(c => c.Id == chapterId, ct);
            Assert.Equal(targetMangaId, stored.MangaId);
        }

        Assert.False(LibraryArchiveMutationGate.IsTracked(_notRoot));
        Assert.False(LibraryArchiveMutationGate.IsTracked(_upscaledRoot));
        Assert.False(LibraryArchiveMutationGate.IsTracked(otherNotRoot));
        Assert.False(LibraryArchiveMutationGate.IsTracked(otherUpscaledRoot));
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
        var logger = new CapturingLogger<DistributedUpscaleTaskProcessor>();
        await using ServiceProvider provider = BuildProvider(interceptor, null, logger);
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
        Assert.Contains(logger.Messages, message =>
            message.Contains(LibraryMutationStamp.StaleLibraryMutationReason)
        );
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

    [Fact]
    [Trait("Category", "Integration")]
    public async Task GetTask_WhenChapterRowDeletedBeforeGuardedSkipMark_PreservesTargetEnqueuesRecoveryAndFailsTask()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (int chapterId, int profileId, string relativePath) = await SeedSingleChapterAsync(ct);
        string originalPath = Path.Combine(_notRoot, relativePath);
        string targetPath = Path.Combine(_upscaledRoot, relativePath);
        string comicInfo = ComicInfoXml("Series", "Ch1", "1");
        CreateValidCbz(originalPath, comicInfo);
        CreateValidCbz(targetPath, comicInfo, ValidUpscalerJson);
        byte[] originalBytes = await File.ReadAllBytesAsync(originalPath, ct);
        byte[] targetBytes = await File.ReadAllBytesAsync(targetPath, ct);
        int libraryId;
        await using (ApplicationDbContext context = await _database.CreateContextAsync(ct))
        {
            libraryId = await context
                .Libraries.Where(l =>
                    l.MangaSeries.Any(m => m.Chapters.Any(c => c.Id == chapterId))
                )
                .Select(l => l.Id)
                .FirstAsync(ct);
        }

        IMetadataHandlingService realMetadata = new MetadataHandlingService(
            Substitute.For<ILogger<MetadataHandlingService>>(),
            new GenericFileSystem()
        );
        IMetadataHandlingService metadata = Substitute.For<IMetadataHandlingService>();
        metadata
            .PagesEqualAsync(Arg.Any<string?>(), Arg.Any<string?>())
            .Returns(callInfo =>
                realMetadata.PagesEqualAsync(callInfo.ArgAt<string?>(0), callInfo.ArgAt<string?>(1))
            );
        metadata
            .ReadComicInfoAsync(Arg.Any<string>())
            .Returns(callInfo => realMetadata.ReadComicInfoAsync(callInfo.ArgAt<string>(0)));
        var indexInterceptor = new IndexLoadMutationInterceptor(_ => { });
        var chapterRowInterceptor = new ChapterUpdateInterceptor(async () =>
        {
            await using ApplicationDbContext concurrent = await _database.CreateContextAsync(ct);
            Chapter row = await concurrent.Chapters.SingleAsync(c => c.Id == chapterId, ct);
            concurrent.Chapters.Remove(row);
            await concurrent.SaveChangesAsync(ct);
        });
        chapterRowInterceptor.Arm();
        await using ServiceProvider provider = BuildProvider(
            indexInterceptor,
            metadata,
            chapterRowInterceptor: chapterRowInterceptor
        );
        (TaskQueue taskQueue, DistributedUpscaleTaskProcessor processor) = CreateProcessor(
            provider
        );
        int taskId = await EnqueueUpscaleTaskAsync(taskQueue, chapterId, profileId, ct);
        await taskQueue.EnqueueAsync(new DetectSplitCandidatesTask(999_994, 1));

        var serviceCts = new CancellationTokenSource();
        await processor.StartAsync(serviceCts.Token);
        try
        {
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

        Assert.Equal(1, chapterRowInterceptor.TriggeredCount);
        Assert.Equal(PersistedTaskStatus.Failed, await GetStatusAsync(taskId, ct));
        // The verified existing target and original archive are preserved untouched; the deleted
        // chapter row is not resurrected and the task did not complete as a successful adoption.
        Assert.Equal(originalBytes, await File.ReadAllBytesAsync(originalPath, ct));
        Assert.Equal(targetBytes, await File.ReadAllBytesAsync(targetPath, ct));
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.False(await verify.Chapters.AnyAsync(c => c.Id == chapterId, ct));
        Assert.Contains(await verify.PersistedTasks.AsNoTracking().ToListAsync(ct), t =>
            t.Data is LibraryIntegrityCheckTask check
            && check.LibraryId == libraryId
            && t.Status == PersistedTaskStatus.Pending
        );
        Assert.False(LibraryArchiveMutationGate.IsTracked(_notRoot));
        Assert.False(LibraryArchiveMutationGate.IsTracked(_upscaledRoot));
    }

    private ServiceProvider BuildProvider(
        IInterceptor interceptor,
        IMetadataHandlingService? metadata,
        ILogger<DistributedUpscaleTaskProcessor>? processorLogger = null,
        IInterceptor? chapterRowInterceptor = null
    )
    {
        var services = new ServiceCollection();
        services.AddLogging();
        if (processorLogger is not null)
        {
            services.AddSingleton(processorLogger);
        }
        services.AddDbContext<ApplicationDbContext>(options =>
        {
            _database.Configure(options);
            options.AddInterceptors(interceptor);
            if (chapterRowInterceptor is not null)
            {
                options.AddInterceptors(chapterRowInterceptor);
            }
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

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        private readonly List<string> _messages = [];

        public IReadOnlyList<string> Messages
        {
            get
            {
                lock (_messages)
                {
                    return _messages.ToArray();
                }
            }
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            lock (_messages)
            {
                _messages.Add(formatter(state, exception));
            }
        }
    }

    private sealed class ChapterUpdateInterceptor(Func<Task>? beforeUpdate = null)
        : DbCommandInterceptor
    {
        private int _armed;

        public int TriggeredCount { get; private set; }

        public void Arm() => Volatile.Write(ref _armed, 1);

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
                if (beforeUpdate is not null)
                {
                    await beforeUpdate();
                }
            }

            return result;
        }
    }

    private sealed class IndexLoadMutationInterceptor(Action<int> onIndexLoad)
        : DbCommandInterceptor
    {
        private int _loadCount;

        public int LoadCount => Volatile.Read(ref _loadCount);

        public Action? BeforeIndexLoad { get; set; }

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result
        )
        {
            if (IsIndexChapterQuery(command))
            {
                BeforeIndexLoad?.Invoke();
            }

            return result;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            if (IsIndexChapterQuery(command))
            {
                BeforeIndexLoad?.Invoke();
            }

            return ValueTask.FromResult(result);
        }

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
