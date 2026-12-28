using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks.WorkflowSteps;
using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Services.Upscaling.Spool;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace MangaIngestWithUpscaling.Tests.Services.BackgroundTaskQueue;

public class UnifiedTaskWorkflowTests
{
    private static async Task<(
        ServiceProvider Provider,
        UnifiedTaskScheduler Scheduler,
        SpoolAdmissionController Admission,
        Action<long> SetSpoolBytes
    )> BuildHarnessAsync(TestDatabase database, CancellationToken ct, long spoolLimit = 1000)
    {
        await using (await database.CreateContextAsync(ct)) { }

        var services = new ServiceCollection();
        services.AddDbContext<ApplicationDbContext>(options => database.Configure(options));
        ServiceProvider provider = services.BuildServiceProvider();

        long bytes = 0;
        var admission = new SpoolAdmissionController(() => bytes, () => spoolLimit);
        var catalog = new TaskDefinitionCatalog();
        var handlers = new TaskHandlerRegistry();
        var scheduler = new UnifiedTaskScheduler(
            provider.GetRequiredService<IServiceScopeFactory>(),
            catalog,
            handlers,
            admission,
            NullLogger<UnifiedTaskScheduler>.Instance
        );
        return (provider, scheduler, admission, b => bytes = b);
    }

    [Fact]
    public async Task JobStagingStore_WritesAndReloadsManifestsAcrossInstances()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string root = Path.Combine(Path.GetTempPath(), $"job-stage-{Guid.NewGuid():N}");
        try
        {
            var config = Options.Create(new UpscalerConfig { SpoolDirectory = root });
            var store1 = new JobStagingStore(
                new PageSpoolStore(config, NullLogger<PageSpoolStore>.Instance),
                NullLogger<JobStagingStore>.Instance
            );
            var manifest = new DurableRepairManifest(
                ChapterId: 7,
                UpscalerProfileId: 3,
                OriginalPath: "/orig/001.cbz",
                UpscaledPath: "/up/001.cbz",
                MissingPages: ["001.jpg", "002.jpg"],
                ExtraPages: ["old.jpg"],
                WorkDirectory: "/work/7",
                UpscaledDirectory: "/work/7/up",
                UpscaledMissingCbz: "/work/7/missing.cbz",
                SourceFingerprint: "123:456",
                CreatedAtUtc: DateTime.UtcNow
            );
            await store1.WriteRepairManifestAsync("job-7", manifest, ct);

            // Simulate a server restart with a brand-new store instance.
            var store2 = new JobStagingStore(
                new PageSpoolStore(config, NullLogger<PageSpoolStore>.Instance),
                NullLogger<JobStagingStore>.Instance
            );
            DurableRepairManifest? reloaded = await store2.TryReadRepairManifestAsync("job-7", ct);
            Assert.NotNull(reloaded);
            Assert.Equal(7, reloaded.ChapterId);
            Assert.Equal(["001.jpg", "002.jpg"], reloaded.MissingPages);
            Assert.Equal("123:456", reloaded.SourceFingerprint);

            store2.DeleteStaging("job-7");
            Assert.Null(await store2.TryReadRepairManifestAsync("job-7", ct));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task EnqueueUpscaleAndRepairJobs_CreatePinnedMultiStepDags()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        var (provider, scheduler, admission, _) = await BuildHarnessAsync(database, ct);
        await using ServiceProvider _ = provider;
        using UnifiedTaskScheduler sched = scheduler;

        TaskJob upscaleJob = await sched.EnqueueUpscaleJobAsync(
            chapterId: 10,
            upscalerProfileId: 2,
            cancellationToken: ct
        );
        TaskJob repairJob = await sched.EnqueueRepairJobAsync(
            chapterId: 11,
            upscalerProfileId: 2,
            cancellationToken: ct
        );

        Assert.NotNull(upscaleJob.StagingKey);
        Assert.NotNull(repairJob.StagingKey);
        Assert.True(admission.IsTaskKeyPinned(upscaleJob.StagingKey!));
        Assert.True(admission.IsTaskKeyPinned(repairJob.StagingKey!));

        await using ApplicationDbContext db = await database.CreateContextAsync(ct);
        List<PersistedTask> upscaleSteps = await db
            .PersistedTasks.Include(t => t.Dependencies)
            .Where(t => t.JobId == upscaleJob.Id)
            .OrderBy(t => t.Order)
            .ToListAsync(ct);
        Assert.Equal(2, upscaleSteps.Count);
        Assert.Equal(nameof(UpscalePagesTask), upscaleSteps[0].TaskType);
        Assert.Equal(TaskLocality.RemoteAllowed, upscaleSteps[0].Locality);
        Assert.Equal(nameof(FinalizeUpscaleTask), upscaleSteps[1].TaskType);
        Assert.Equal(SpoolRole.Consumer, upscaleSteps[1].SpoolRole);
        Assert.Single(upscaleSteps[1].Dependencies);

        List<PersistedTask> repairSteps = await db
            .PersistedTasks.Include(t => t.Dependencies)
            .Where(t => t.JobId == repairJob.Id)
            .OrderBy(t => t.Order)
            .ToListAsync(ct);
        Assert.Equal(3, repairSteps.Count);
        Assert.Equal(
            [nameof(PrepareRepairTask), nameof(UpscalePagesTask), nameof(CommitRepairTask)],
            repairSteps.Select(s => s.TaskType).ToArray()
        );
        Assert.Equal(TaskLocality.LocalOnly, repairSteps[0].Locality);
        Assert.Equal(TaskLocality.RemoteAllowed, repairSteps[1].Locality);
        Assert.Equal(TaskLocality.LocalOnly, repairSteps[2].Locality);
        Assert.Equal(SpoolRole.Consumer, repairSteps[2].SpoolRole);
    }

    [Fact]
    public async Task SpoolHighWater_PausesNewProducer_AndBoostsConsumer()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        var (provider, scheduler, _, setBytes) = await BuildHarnessAsync(
            database,
            ct,
            spoolLimit: 1000
        );
        await using ServiceProvider _ = provider;
        using UnifiedTaskScheduler sched = scheduler;

        sched.RegisterWorker(
            new WorkerRegistration
            {
                WorkerId = "w1",
                GroupId = "g1",
                Kind = WorkerKind.Local,
                Capabilities = new HashSet<string>
                {
                    TaskCapabilities.LocalIo,
                    TaskCapabilities.MlUpscale,
                },
                GroupCapacity = 2,
            }
        );

        await sched.EnqueueAsync(new UpscalePagesTask(1, 1), cancellationToken: ct);
        await sched.EnqueueAsync(new FinalizeUpscaleTask(2, 1), cancellationToken: ct);

        setBytes(950); // High-water!

        // Consumer must dispatch immediately even though the producer was enqueued first.
        ClaimedTaskLease? first = await sched.TryClaimForWorkerAsync("w1", ct);
        Assert.NotNull(first);
        Assert.Equal(nameof(FinalizeUpscaleTask), first.Task.TaskType);

        // New producer must stay paused at high-water.
        Assert.Null(await sched.TryClaimForWorkerAsync("w1", ct));

        // Dropping below low-water (75%) resumes producer dispatch.
        setBytes(500);
        ClaimedTaskLease? second = await sched.TryClaimForWorkerAsync("w1", ct);
        Assert.NotNull(second);
        Assert.Equal(nameof(UpscalePagesTask), second.Task.TaskType);
    }

    [Fact]
    public async Task EngineIdentityAffinity_PrefersMatchingWorkerWithinWindow()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        var (provider, scheduler, _, _) = await BuildHarnessAsync(database, ct);
        await using ServiceProvider _ = provider;
        using UnifiedTaskScheduler sched = scheduler;

        sched.RegisterWorker(
            new WorkerRegistration
            {
                WorkerId = "gpu-a",
                GroupId = "ga",
                Kind = WorkerKind.Remote,
                Capabilities = new HashSet<string> { TaskCapabilities.MlUpscale },
                EngineIdentity = "engine-A",
            }
        );
        sched.RegisterWorker(
            new WorkerRegistration
            {
                WorkerId = "gpu-b",
                GroupId = "gb",
                Kind = WorkerKind.Remote,
                Capabilities = new HashSet<string> { TaskCapabilities.MlUpscale },
                EngineIdentity = "engine-B",
            }
        );

        await sched.EnqueueJobAsync(
            "Upscale",
            "Test",
            [new NewTaskSpec(new UpscalePagesTask(1, 1), PreferredEngineIdentity: "engine-A")],
            cancellationToken: ct
        );

        await using (ApplicationDbContext db = await database.CreateContextAsync(ct))
        {
            PersistedTask row = await db.PersistedTasks.SingleAsync(ct);
            row.LastHeartbeatUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
        }

        // Non-matching worker defers during affinity window while gpu-a is connected.
        Assert.Null(await sched.TryClaimForWorkerAsync("gpu-b", ct));
        ClaimedTaskLease? matched = await sched.TryClaimForWorkerAsync("gpu-a", ct);
        Assert.NotNull(matched);
        Assert.Equal("gpu-a", matched.Worker.WorkerId);
    }

    [Fact]
    public async Task Reaper_RequeuesExpiredRemoteLease_WithoutConsumingRetryCount()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        var (provider, scheduler, _, _) = await BuildHarnessAsync(database, ct);
        await using ServiceProvider _ = provider;
        using UnifiedTaskScheduler sched = scheduler;

        sched.RegisterWorker(
            new WorkerRegistration
            {
                WorkerId = "remote-dead",
                GroupId = "r1",
                Kind = WorkerKind.Remote,
                Capabilities = new HashSet<string> { TaskCapabilities.MlUpscale },
                EngineIdentity = "eng-dead",
                LeaseDuration = TimeSpan.FromMilliseconds(10),
            }
        );

        PersistedTask task = await sched.EnqueueAsync(
            new UpscalePagesTask(9, 1),
            cancellationToken: ct
        );
        ClaimedTaskLease? lease = await sched.TryClaimForWorkerAsync("remote-dead", ct);
        Assert.NotNull(lease);
        lease.LastHeartbeatUtc = DateTime.UtcNow.AddMinutes(-5);

        await sched.ReapExpiredLeasesAsync(ct);

        await using ApplicationDbContext db = await database.CreateContextAsync(ct);
        PersistedTask row = await db.PersistedTasks.SingleAsync(t => t.Id == task.Id, ct);
        Assert.Equal(PersistedTaskStatus.Pending, row.Status);
        Assert.Equal(0, row.RetryCount);
        Assert.Equal("eng-dead", row.PreferredEngineIdentity);
    }

    [Fact]
    public async Task AcquireExclusiveOrPreemptAsync_CancelsAndWaitsForRelease()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        var (provider, scheduler, _, _) = await BuildHarnessAsync(database, ct);
        await using ServiceProvider _ = provider;
        using UnifiedTaskScheduler sched = scheduler;

        sched.RegisterWorker(
            new WorkerRegistration
            {
                WorkerId = "w1",
                GroupId = "g1",
                Kind = WorkerKind.Local,
                Capabilities = new HashSet<string> { TaskCapabilities.LocalIo },
            }
        );

        await sched.EnqueueAsync(new ApplySplitsTask(77, 1), cancellationToken: ct);
        ClaimedTaskLease? lease = await sched.TryClaimForWorkerAsync("w1", ct);
        Assert.NotNull(lease);

        Task<IDisposable?> preemptTask = sched.AcquireExclusiveOrPreemptAsync(
            [TaskLockRequest.Chapter(77)],
            "merge",
            waitTimeout: TimeSpan.FromSeconds(5),
            cancellationToken: ct
        );

        // Wait until preemption actually signaled the active lease token.
        using var checkCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        await Task.Run(
            async () =>
            {
                while (!lease.CancellationToken.IsCancellationRequested)
                {
                    await Task.Delay(5, checkCts.Token);
                }
            },
            checkCts.Token
        );

        Assert.Equal(TaskCancellationReason.Preempted, lease.CancellationReason);
        await sched.CancelFinishedAsync(lease.Task.Id, requeue: true, ct);

        using IDisposable? acquired = await preemptTask;
        Assert.NotNull(acquired);
    }

    [Fact]
    public async Task TaskRegistry_QueryTerminalJobsAsync_HasNo100ItemCap()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        await using (ApplicationDbContext db = await database.CreateContextAsync(ct))
        {
            for (int i = 0; i < 125; i++)
            {
                db.TaskJobs.Add(
                    new TaskJob
                    {
                        Kind = i % 5 == 0 ? "RepairUpscale" : "Upscale",
                        Status = i % 10 == 0 ? TaskJobStatus.Failed : TaskJobStatus.Completed,
                        Origin = "Test",
                        CreatedAt = DateTime.UtcNow.AddMinutes(-i),
                        FinishedAt = DateTime.UtcNow.AddMinutes(-i),
                        ErrorSummary = i % 10 == 0 ? $"err-{i}" : null,
                    }
                );
            }

            await db.SaveChangesAsync(ct);
        }

        var services = new ServiceCollection();
        services.AddDbContext<ApplicationDbContext>(options => database.Configure(options));
        await using ServiceProvider provider = services.BuildServiceProvider();
        var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();

        var queue = new TaskQueue(scopeFactory, NullLogger<TaskQueue>.Instance);
        var persistence = new TaskPersistenceService(scopeFactory);
        var std = new StandardTaskProcessor(
            queue,
            scopeFactory,
            NullLogger<StandardTaskProcessor>.Instance,
            persistence
        );
        var up = new UpscaleTaskProcessor(
            queue,
            scopeFactory,
            Options.Create(new UpscalerConfig()),
            NullLogger<UpscaleTaskProcessor>.Instance,
            persistence,
            new PreprocessedInputCache(),
            NSubstitute.Substitute.For<MangaIngestWithUpscaling.Shared.Services.QuietHours.IQuietHoursGate>()
        );
        var dist = new DistributedUpscaleTaskProcessor(
            queue,
            scopeFactory,
            Options.Create(new UpscalerConfig()),
            NullLogger<DistributedUpscaleTaskProcessor>.Instance,
            persistence
        );
        using var registry = new TaskRegistry(scopeFactory, queue, std, up, dist);

        var (page1, totalAll) = await registry.QueryTerminalJobsAsync(0, 50, null, ct);
        Assert.Equal(125, totalAll);
        Assert.Equal(50, page1.Count);

        var (failedPage, totalFailed) = await registry.QueryTerminalJobsAsync(
            0,
            50,
            TaskJobStatus.Failed,
            ct
        );
        Assert.Equal(13, totalFailed);
        Assert.Equal(13, failedPage.Count);
        Assert.All(failedPage, j => Assert.Equal(TaskJobStatus.Failed, j.Status));
    }

    [Fact]
    public async Task TaskHandlerRegistry_InvokesDiHandler_AndExpandsDag()
    {
        var services = new ServiceCollection();
        services.AddSingleton(
            new JobStagingStore(
                new PageSpoolStore(
                    Options.Create(new UpscalerConfig()),
                    NullLogger<PageSpoolStore>.Instance
                ),
                NullLogger<JobStagingStore>.Instance
            )
        );
        await using ServiceProvider provider = services.BuildServiceProvider();

        var handlers = new TaskHandlerRegistry();
        handlers.Register<FinalizeUpscaleTask, FinalizeUpscaleHandler>();

        Assert.True(handlers.HasDedicatedHandler(typeof(FinalizeUpscaleTask)));
        TaskOutcome outcome = await handlers.ExecuteAsync(
            new FinalizeUpscaleTask(1, 1),
            new TaskExecutionScope(taskId: 1, jobId: 1, stagingKey: null),
            provider,
            TestContext.Current.CancellationToken
        );
        Assert.IsType<TaskOutcome.SkippedOutcome>(outcome);
    }
}
