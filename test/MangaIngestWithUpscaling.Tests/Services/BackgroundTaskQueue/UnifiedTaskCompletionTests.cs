using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks.WorkflowSteps;
using MangaIngestWithUpscaling.Services.Integrations;
using MangaIngestWithUpscaling.Services.MetadataHandling;
using MangaIngestWithUpscaling.Services.RepairServices;
using MangaIngestWithUpscaling.Services.Upscaling;
using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Data.Analysis;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Services.Upscaling.Spool;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.BackgroundTaskQueue;

public class UnifiedTaskCompletionTests
{
    private static async Task<(
        ServiceProvider Provider,
        UnifiedTaskScheduler Scheduler,
        SpoolAdmissionController Spool
    )> BuildHarnessAsync(
        TestDatabase database,
        CancellationToken cancellationToken,
        long spoolBytes = 0,
        long spoolLimit = 1000
    )
    {
        await using (await database.CreateContextAsync(cancellationToken)) { }

        var services = new ServiceCollection();
        services.AddDbContext<ApplicationDbContext>(options => database.Configure(options));
        services.AddDbContextFactory<ApplicationDbContext>(options => database.Configure(options));
        ServiceProvider provider = services.BuildServiceProvider();

        long currentBytes = spoolBytes;
        var admission = new SpoolAdmissionController(() => currentBytes, () => spoolLimit);
        var catalog = new TaskDefinitionCatalog();
        var handlers = new TaskHandlerRegistry();
        var scheduler = new UnifiedTaskScheduler(
            provider.GetRequiredService<IServiceScopeFactory>(),
            catalog,
            handlers,
            admission,
            NullLogger<UnifiedTaskScheduler>.Instance
        );
        return (provider, scheduler, admission);
    }

    private static (
        PageSpoolStore SpoolStore,
        JobStagingStore StagingStore,
        string RootDir
    ) CreateStagingStore()
    {
        string rootDir = Path.Combine(Path.GetTempPath(), $"staging-test-{Guid.NewGuid():N}");
        string spoolDir = Path.Combine(rootDir, "spool");
        var config = Options.Create(new UpscalerConfig { SpoolDirectory = spoolDir });
        var spoolStore = new PageSpoolStore(config, NullLogger<PageSpoolStore>.Instance);
        var stagingStore = new JobStagingStore(spoolStore, NullLogger<JobStagingStore>.Instance);
        return (spoolStore, stagingStore, rootDir);
    }

    [Fact]
    public async Task UnregisterStaleWorkers_RemovesIdleRemote_KeepsBusyRemoteAndLocal()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        var (provider, scheduler, _) = await BuildHarnessAsync(database, ct);
        await using ServiceProvider _ = provider;
        using UnifiedTaskScheduler sched = scheduler;

        sched.RegisterWorker(
            new WorkerRegistration
            {
                WorkerId = "local-1",
                GroupId = "server-local",
                Kind = WorkerKind.Local,
                Capabilities = new HashSet<string> { TaskCapabilities.LocalIo },
            }
        );
        sched.RegisterWorker(
            new WorkerRegistration
            {
                WorkerId = "remote-busy",
                GroupId = "remote:busy",
                Kind = WorkerKind.Remote,
                Capabilities = new HashSet<string> { TaskCapabilities.MlUpscale },
            }
        );
        sched.RegisterWorker(
            new WorkerRegistration
            {
                WorkerId = "remote-idle",
                GroupId = "remote:idle",
                Kind = WorkerKind.Remote,
                Capabilities = new HashSet<string> { TaskCapabilities.MlUpscale },
            }
        );

        await sched.EnqueueUpscaleJobAsync(
            chapterId: 1,
            upscalerProfileId: 1,
            updateIfProfileNew: false,
            friendlyEntryName: "Ch 1",
            cancellationToken: ct
        );
        ClaimedTaskLease? lease = await sched.TryClaimForWorkerAsync("remote-busy", ct);
        Assert.NotNull(lease);

        await Task.Delay(15, ct);

        int removed = sched.UnregisterStaleWorkers(TimeSpan.Zero);
        Assert.Equal(1, removed);

        IReadOnlyList<WorkerStatusSnapshot> remaining = sched.GetWorkersSnapshot();
        Assert.Contains(remaining, w => w.WorkerId == "local-1");
        Assert.Contains(remaining, w => w.WorkerId == "remote-busy");
        Assert.DoesNotContain(remaining, w => w.WorkerId == "remote-idle");
    }

    [Fact]
    public void DeleteOrphanedStagingDirectories_DeletesOldOrphans_KeepsActiveAndRecent()
    {
        var (_, stagingStore, rootDir) = CreateStagingStore();
        try
        {
            string rawKey = "active-raw-key";
            string keyToSanitize = "active/unsafe:key";
            string sanitizedKey = PageSpoolStore.GetSanitizedTaskKey(keyToSanitize);

            string rawDir = Path.Combine(stagingStore.StagingRoot, rawKey);
            string sanitizedDir = Path.Combine(stagingStore.StagingRoot, sanitizedKey);
            string recentOrphanDir = Path.Combine(stagingStore.StagingRoot, "recent-orphan");
            string oldOrphanDir = Path.Combine(stagingStore.StagingRoot, "old-orphan");

            Directory.CreateDirectory(rawDir);
            Directory.CreateDirectory(sanitizedDir);
            Directory.CreateDirectory(recentOrphanDir);
            Directory.CreateDirectory(oldOrphanDir);

            DateTime oldTime = DateTime.UtcNow.AddHours(-2);
            Directory.SetLastWriteTimeUtc(rawDir, oldTime);
            Directory.SetLastWriteTimeUtc(sanitizedDir, oldTime);
            Directory.SetLastWriteTimeUtc(oldOrphanDir, oldTime);

            var activeKeys = new HashSet<string>(StringComparer.Ordinal) { rawKey, keyToSanitize };

            int deleted = stagingStore.DeleteOrphanedStagingDirectories(
                activeKeys,
                TimeSpan.FromHours(1)
            );

            Assert.Equal(1, deleted);
            Assert.True(Directory.Exists(rawDir));
            Assert.True(Directory.Exists(sanitizedDir));
            Assert.True(Directory.Exists(recentOrphanDir));
            Assert.False(Directory.Exists(oldOrphanDir));
        }
        finally
        {
            if (Directory.Exists(rootDir))
            {
                Directory.Delete(rootDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task JobCleanupService_RefreshPinnedKeysAsync_PinsActiveAndSweepsOldOrphans()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        await using (await database.CreateContextAsync(ct)) { }

        var services = new ServiceCollection();
        services.AddDbContext<ApplicationDbContext>(options => database.Configure(options));
        await using ServiceProvider provider = services.BuildServiceProvider();

        var (_, stagingStore, rootDir) = CreateStagingStore();
        try
        {
            const string activeKey = "job-active-key";
            const string orphanKey = "job-orphan-key";

            await using (ApplicationDbContext seed = await database.CreateContextAsync(ct))
            {
                seed.TaskJobs.Add(
                    new TaskJob
                    {
                        Kind = "Repair",
                        Status = TaskJobStatus.Processing,
                        Origin = "Manual",
                        StagingKey = activeKey,
                        CreatedAt = DateTime.UtcNow,
                    }
                );
                await seed.SaveChangesAsync(ct);
            }

            string activeDir = stagingStore.GetStagingDirectory(activeKey);
            string orphanDir = stagingStore.GetStagingDirectory(orphanKey);
            Directory.CreateDirectory(activeDir);
            Directory.CreateDirectory(orphanDir);

            DateTime oldTime = DateTime.UtcNow.AddHours(-2);
            Directory.SetLastWriteTimeUtc(activeDir, oldTime);
            Directory.SetLastWriteTimeUtc(orphanDir, oldTime);

            var admission = new SpoolAdmissionController(() => 0, () => 1000);
            var cleanup = new JobCleanupService(
                provider.GetRequiredService<IServiceScopeFactory>(),
                admission,
                NullLogger<JobCleanupService>.Instance,
                stagingStore
            );

            await cleanup.RefreshPinnedKeysAsync(ct);

            Assert.True(admission.IsTaskKeyPinned(activeKey));
            Assert.False(admission.IsTaskKeyPinned(orphanKey));
            Assert.True(Directory.Exists(activeDir));
            Assert.False(Directory.Exists(orphanDir));
        }
        finally
        {
            if (Directory.Exists(rootDir))
            {
                Directory.Delete(rootDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task InProcessPageWorkTransport_UploadDetectionAsync_RejectsWhenNoActiveSession()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var spool = Substitute.For<IPageSpoolStore>();
        spool.TryGetSession(Arg.Any<int>()).Returns((PageStreamSession?)null);

        var transport = new InProcessPageWorkTransport(spool);
        PageUploadOutcome outcome = await transport.UploadDetectionAsync(
            taskId: 99,
            pageIndex: 0,
            taskIdentity: "id-1",
            engineIdentity: "eng-1",
            attemptId: "att-1",
            result: new SplitDetectionResult(),
            cancellationToken: ct
        );

        Assert.False(outcome.Success);
        Assert.False(outcome.Terminal);
    }

    [Fact]
    public async Task CommitRepairHandler_LoadsAndPassesUpscalerProfileToMergeRepairResults()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        await using (await database.CreateContextAsync(ct)) { }

        var services = new ServiceCollection();
        services.AddDbContextFactory<ApplicationDbContext>(options => database.Configure(options));
        await using ServiceProvider provider = services.BuildServiceProvider();

        var (_, stagingStore, rootDir) = CreateStagingStore();
        try
        {
            int chapterId;
            int profileId;
            string upscaledCbzPath = Path.Combine(rootDir, "missing-upscaled.cbz");
            Directory.CreateDirectory(rootDir);
            await File.WriteAllBytesAsync(upscaledCbzPath, [1, 2, 3], ct);

            await using (ApplicationDbContext seed = await database.CreateContextAsync(ct))
            {
                var profile = new UpscalerProfile
                {
                    Name = "RepairProfile",
                    ScalingFactor = ScaleFactor.TwoX,
                    CompressionFormat = CompressionFormat.Png,
                    Quality = 90,
                };
                var lib = new Library
                {
                    Name = "L1",
                    NotUpscaledLibraryPath = Path.Combine(rootDir, "orig"),
                    UpscaledLibraryPath = Path.Combine(rootDir, "up"),
                };
                var manga = new Manga { PrimaryTitle = "M1", Library = lib };
                var chapter = new Chapter
                {
                    FileName = "001.cbz",
                    RelativePath = "M1/001.cbz",
                    Manga = manga,
                };
                seed.AddRange(profile, lib, manga, chapter);
                await seed.SaveChangesAsync(ct);
                chapterId = chapter.Id;
                profileId = profile.Id;
            }

            const string stagingKey = "repair-profile-test";
            await stagingStore.WriteRepairManifestAsync(
                stagingKey,
                new DurableRepairManifest(
                    ChapterId: chapterId,
                    UpscalerProfileId: profileId,
                    OriginalPath: Path.Combine(rootDir, "orig", "M1", "001.cbz"),
                    UpscaledPath: Path.Combine(rootDir, "up", "M1", "001.cbz"),
                    MissingPages: ["001.jpg"],
                    ExtraPages: [],
                    WorkDirectory: Path.Combine(rootDir, "work"),
                    UpscaledDirectory: Path.Combine(rootDir, "upwork"),
                    UpscaledMissingCbz: upscaledCbzPath,
                    SourceFingerprint: "sfp",
                    CreatedAtUtc: DateTime.UtcNow
                ),
                ct
            );

            var repairService = Substitute.For<IRepairService>();
            var metadataChanger = Substitute.For<IMangaMetadataChanger>();
            var notifier = Substitute.For<IChapterChangedNotifier>();

            var handler = new CommitRepairHandler(
                provider.GetRequiredService<IDbContextFactory<ApplicationDbContext>>(),
                stagingStore,
                repairService,
                metadataChanger,
                notifier,
                NullLogger<CommitRepairHandler>.Instance
            );

            var scope = new TaskExecutionScope(
                taskId: 1,
                jobId: 1,
                stagingKey: stagingKey,
                onCancellableChanged: _ => { }
            );

            TaskOutcome outcome = await handler.ExecuteAsync(
                new CommitRepairTask(chapterId, profileId),
                scope,
                ct
            );

            Assert.IsType<TaskOutcome.CompletedOutcome>(outcome);
            repairService
                .Received(1)
                .MergeRepairResults(
                    Arg.Any<RepairContext>(),
                    Arg.Any<string>(),
                    Arg.Any<ILogger>(),
                    Arg.Any<OriginalArchiveIndex?>(),
                    chapterId,
                    Arg.Any<IReadOnlyCollection<string?>?>(),
                    Arg.Any<Func<OriginalArchiveIndex?>?>(),
                    Arg.Is<UpscalerProfile?>(p => p != null && p.Id == profileId)
                );
        }
        finally
        {
            if (Directory.Exists(rootDir))
            {
                Directory.Delete(rootDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task CommitRepairHandler_PassesNullProfile_WhenProfileDoesNotExist()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        await using (await database.CreateContextAsync(ct)) { }

        var services = new ServiceCollection();
        services.AddDbContextFactory<ApplicationDbContext>(options => database.Configure(options));
        await using ServiceProvider provider = services.BuildServiceProvider();

        var (_, stagingStore, rootDir) = CreateStagingStore();
        try
        {
            int chapterId;
            string upscaledCbzPath = Path.Combine(rootDir, "missing-upscaled-null.cbz");
            Directory.CreateDirectory(rootDir);
            await File.WriteAllBytesAsync(upscaledCbzPath, [1, 2, 3], ct);

            await using (ApplicationDbContext seed = await database.CreateContextAsync(ct))
            {
                var lib = new Library
                {
                    Name = "L1",
                    NotUpscaledLibraryPath = Path.Combine(rootDir, "orig"),
                    UpscaledLibraryPath = Path.Combine(rootDir, "up"),
                };
                var manga = new Manga { PrimaryTitle = "M1", Library = lib };
                var chapter = new Chapter
                {
                    FileName = "001.cbz",
                    RelativePath = "M1/001.cbz",
                    Manga = manga,
                };
                seed.AddRange(lib, manga, chapter);
                await seed.SaveChangesAsync(ct);
                chapterId = chapter.Id;
            }

            const string stagingKey = "repair-null-profile-test";
            const int missingProfileId = 99999;
            await stagingStore.WriteRepairManifestAsync(
                stagingKey,
                new DurableRepairManifest(
                    ChapterId: chapterId,
                    UpscalerProfileId: missingProfileId,
                    OriginalPath: Path.Combine(rootDir, "orig", "M1", "001.cbz"),
                    UpscaledPath: Path.Combine(rootDir, "up", "M1", "001.cbz"),
                    MissingPages: ["001.jpg"],
                    ExtraPages: [],
                    WorkDirectory: Path.Combine(rootDir, "work"),
                    UpscaledDirectory: Path.Combine(rootDir, "upwork"),
                    UpscaledMissingCbz: upscaledCbzPath,
                    SourceFingerprint: "sfp",
                    CreatedAtUtc: DateTime.UtcNow
                ),
                ct
            );

            var repairService = Substitute.For<IRepairService>();
            var metadataChanger = Substitute.For<IMangaMetadataChanger>();
            var notifier = Substitute.For<IChapterChangedNotifier>();

            var handler = new CommitRepairHandler(
                provider.GetRequiredService<IDbContextFactory<ApplicationDbContext>>(),
                stagingStore,
                repairService,
                metadataChanger,
                notifier,
                NullLogger<CommitRepairHandler>.Instance
            );

            var scope = new TaskExecutionScope(
                taskId: 2,
                jobId: 2,
                stagingKey: stagingKey,
                onCancellableChanged: _ => { }
            );

            TaskOutcome outcome = await handler.ExecuteAsync(
                new CommitRepairTask(chapterId, missingProfileId),
                scope,
                ct
            );

            Assert.IsType<TaskOutcome.CompletedOutcome>(outcome);
            repairService
                .Received(1)
                .MergeRepairResults(
                    Arg.Any<RepairContext>(),
                    Arg.Any<string>(),
                    Arg.Any<ILogger>(),
                    Arg.Any<OriginalArchiveIndex?>(),
                    chapterId,
                    Arg.Any<IReadOnlyCollection<string?>?>(),
                    Arg.Any<Func<OriginalArchiveIndex?>?>(),
                    Arg.Is<UpscalerProfile?>(p => p == null)
                );
        }
        finally
        {
            if (Directory.Exists(rootDir))
            {
                Directory.Delete(rootDir, recursive: true);
            }
        }
    }
}
