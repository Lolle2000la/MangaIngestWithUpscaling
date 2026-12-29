using System.Data.Common;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Shared.Services.QuietHours;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.BackgroundTaskQueue;

public class WorkerSettingsAndPauseTests
{
    private static async Task<(
        ServiceProvider Provider,
        UnifiedTaskScheduler Scheduler,
        WorkerSettingsService Settings
    )> BuildHarnessAsync(
        TestDatabase database,
        CancellationToken cancellationToken,
        IQuietHoursGate? quietHours = null
    )
    {
        await using (await database.CreateContextAsync(cancellationToken)) { }

        var services = new ServiceCollection();
        services.AddDbContext<ApplicationDbContext>(options => database.Configure(options));
        ServiceProvider provider = services.BuildServiceProvider();

        IServiceScopeFactory scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();
        var settings = new WorkerSettingsService(
            scopeFactory,
            NullLogger<WorkerSettingsService>.Instance,
            quietHours
        );
        await settings.EnsureLoadedAsync(cancellationToken);

        var admission = new SpoolAdmissionController(() => 0L, () => long.MaxValue);
        var catalog = new TaskDefinitionCatalog();
        var handlers = new TaskHandlerRegistry();
        var scheduler = new UnifiedTaskScheduler(
            scopeFactory,
            catalog,
            handlers,
            admission,
            NullLogger<UnifiedTaskScheduler>.Instance,
            quietHours: quietHours
        );
        scheduler.SetWorkerSettingsService(settings);

        return (provider, scheduler, settings);
    }

    private static WorkerRegistration MakeRemoteWorker(
        string workerId,
        params string[] capabilities
    ) =>
        new()
        {
            WorkerId = workerId,
            GroupId = $"group-{workerId}",
            Kind = WorkerKind.Remote,
            DisplayName = workerId,
            Capabilities = new HashSet<string>(capabilities, StringComparer.Ordinal),
            GroupCapacity = 1,
            ObeysQuietHours = true,
            EngineIdentity = "engine-v1",
        };

    private static WorkerRegistration MakeLocalWorker(
        string workerId = "server-local",
        params string[] capabilities
    ) =>
        new()
        {
            WorkerId = workerId,
            GroupId = "local",
            Kind = WorkerKind.Local,
            DisplayName = "Server Local",
            Capabilities = new HashSet<string>(capabilities, StringComparer.Ordinal),
            GroupCapacity = 2,
            ObeysQuietHours = false,
            EngineIdentity = null,
        };

    private static PersistedTask MakeTask(
        string taskType = "UpscaleTask",
        string capability = TaskCapabilities.MlUpscale,
        TaskLocality locality = TaskLocality.RemoteAllowed,
        string jobOrigin = "Watcher",
        int priority = 0,
        int order = 0,
        PersistedTaskStatus status = PersistedTaskStatus.Pending
    )
    {
        var job = new TaskJob
        {
            Kind = taskType,
            Origin = jobOrigin,
            Status =
                status == PersistedTaskStatus.Processing
                    ? TaskJobStatus.Processing
                    : TaskJobStatus.Pending,
        };
        return new PersistedTask
        {
            Job = job,
            TaskType = taskType,
            Data = new LoggingTask { Message = taskType },
            Status = status,
            Locality = locality,
            Priority = priority,
            Order = order,
            RequiredCapabilities = [capability],
        };
    }

    [Fact]
    public async Task WorkerSettingsService_PersistsAllMutationsToDatabase()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase db = TestDatabaseFactory.Create();
        await using (await db.CreateContextAsync(ct)) { }

        var services = new ServiceCollection();
        services.AddDbContext<ApplicationDbContext>(options => db.Configure(options));
        await using ServiceProvider provider = services.BuildServiceProvider();

        var service = new WorkerSettingsService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<WorkerSettingsService>.Instance
        );
        await service.EnsureLoadedAsync(ct);

        await service.SetWorkerPausedAsync("worker-a", true, ct);
        await service.SetGlobalMlPausedAsync(true, ct);
        await service.SetGlobalManualBypassAsync(true, ct);
        await service.SaveWorkerSettingsAsync(
            new WorkerSettings
            {
                WorkerId = "worker-b",
                DisplayName = "Worker B",
                IsEphemeral = true,
                TileSize = 512,
                DisabledCapabilitiesJson = """["ml.upscale"]""",
            },
            ct
        );

        await using (ApplicationDbContext verify = await db.CreateContextAsync(ct))
        {
            GlobalSchedulerSettings global = await verify.GlobalSchedulerSettings.SingleAsync(
                g => g.Id == 1,
                ct
            );
            Assert.True(global.PauseAllMlWorkers);
            Assert.True(global.ManualJobsBypassQuietHours);

            WorkerSettings workerA = await verify.WorkerSettings.SingleAsync(
                w => w.WorkerId == "worker-a",
                ct
            );
            Assert.True(workerA.IsPaused);

            WorkerSettings workerB = await verify.WorkerSettings.SingleAsync(
                w => w.WorkerId == "worker-b",
                ct
            );
            Assert.Equal("Worker B", workerB.DisplayName);
            Assert.True(workerB.IsEphemeral);
            Assert.Equal(512, workerB.TileSize);
        }

        await service.RemoveWorkerAsync("worker-a", ct);

        await using (ApplicationDbContext verifyAfter = await db.CreateContextAsync(ct))
        {
            Assert.False(
                await verifyAfter.WorkerSettings.AnyAsync(w => w.WorkerId == "worker-a", ct)
            );
            Assert.True(
                await verifyAfter.WorkerSettings.AnyAsync(w => w.WorkerId == "worker-b", ct)
            );
        }
    }

    [Fact]
    public async Task HandleWorkerRemovedAsync_DeletesEphemeralRow_AndKeepsPersistentRow()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase db = TestDatabaseFactory.Create();
        await using (await db.CreateContextAsync(ct)) { }

        var services = new ServiceCollection();
        services.AddDbContext<ApplicationDbContext>(options => db.Configure(options));
        await using ServiceProvider provider = services.BuildServiceProvider();

        var service = new WorkerSettingsService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<WorkerSettingsService>.Instance
        );
        await service.EnsureLoadedAsync(ct);

        await service.RecordWorkerHeartbeatAsync("vast-1", "Vast 1", isEphemeral: true, ct);
        await service.RecordWorkerHeartbeatAsync("home-1", "Home 1", isEphemeral: false, ct);

        await service.HandleWorkerRemovedAsync("vast-1", isEphemeral: true, ct);
        await service.HandleWorkerRemovedAsync("home-1", isEphemeral: false, ct);

        await using ApplicationDbContext verify = await db.CreateContextAsync(ct);
        Assert.False(await verify.WorkerSettings.AnyAsync(w => w.WorkerId == "vast-1", ct));
        Assert.True(await verify.WorkerSettings.AnyAsync(w => w.WorkerId == "home-1", ct));
    }

    [Fact]
    public async Task Scheduler_GlobalMlPausedAndPerWorkerPause_BlockMlTasks_AllowServerLocal()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase db = TestDatabaseFactory.Create();
        (ServiceProvider provider, UnifiedTaskScheduler scheduler, WorkerSettingsService settings) =
            await BuildHarnessAsync(db, ct);
        await using ServiceProvider _ = provider;
        using UnifiedTaskScheduler __ = scheduler;

        scheduler.RegisterWorker(MakeRemoteWorker("remote-1", TaskCapabilities.MlUpscale));
        scheduler.RegisterWorker(MakeLocalWorker("server-local", TaskCapabilities.LocalIo));

        PersistedTask mlTask = MakeTask(
            "Upscale",
            TaskCapabilities.MlUpscale,
            TaskLocality.RemoteAllowed,
            order: 1
        );
        PersistedTask ioTask = MakeTask(
            "LocalIo",
            TaskCapabilities.LocalIo,
            TaskLocality.LocalOnly,
            order: 2
        );
        await using (ApplicationDbContext ctx = await db.CreateContextAsync(ct))
        {
            ctx.PersistedTasks.AddRange(mlTask, ioTask);
            await ctx.SaveChangesAsync(ct);
        }

        // Global ML pause blocks remote ML worker immediately while allowing server-local io.local task.
        await settings.SetGlobalMlPausedAsync(true, ct);
        Assert.Null(await scheduler.TryClaimForWorkerAsync("remote-1", ct));

        ClaimedTaskLease? localLease = await scheduler.TryClaimForWorkerAsync("server-local", ct);
        Assert.NotNull(localLease);
        Assert.Equal(ioTask.Id, localLease.Task.Id);

        // Clearing global pause and setting per-worker pause still blocks remote-1.
        await settings.SetGlobalMlPausedAsync(false, ct);
        await settings.SetWorkerPausedAsync("remote-1", true, ct);
        Assert.Null(await scheduler.TryClaimForWorkerAsync("remote-1", ct));

        // Unpausing remote-1 allows it to claim the ML task.
        await settings.SetWorkerPausedAsync("remote-1", false, ct);
        ClaimedTaskLease? mlLease = await scheduler.TryClaimForWorkerAsync("remote-1", ct);
        Assert.NotNull(mlLease);
        Assert.Equal(mlTask.Id, mlLease.Task.Id);
    }

    [Fact]
    public async Task Scheduler_DisabledCapabilities_PreventClaimingMatchingTask()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase db = TestDatabaseFactory.Create();
        (ServiceProvider provider, UnifiedTaskScheduler scheduler, WorkerSettingsService settings) =
            await BuildHarnessAsync(db, ct);
        await using ServiceProvider _ = provider;
        using UnifiedTaskScheduler __ = scheduler;

        scheduler.RegisterWorker(MakeRemoteWorker("remote-1", TaskCapabilities.MlUpscale));

        PersistedTask task = MakeTask("Upscale", TaskCapabilities.MlUpscale);
        await using (ApplicationDbContext ctx = await db.CreateContextAsync(ct))
        {
            ctx.PersistedTasks.Add(task);
            await ctx.SaveChangesAsync(ct);
        }

        await settings.SaveWorkerSettingsAsync(
            new WorkerSettings
            {
                WorkerId = "remote-1",
                DisplayName = "remote-1",
                DisabledCapabilitiesJson = $$"""["{{TaskCapabilities.MlUpscale}}"]""",
            },
            ct
        );

        Assert.Null(await scheduler.TryClaimForWorkerAsync("remote-1", ct));
    }

    [Fact]
    public async Task Scheduler_ManualOriginJob_IsClaimedAheadOfWatcherJob()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase db = TestDatabaseFactory.Create();
        (ServiceProvider provider, UnifiedTaskScheduler scheduler, WorkerSettingsService _) =
            await BuildHarnessAsync(db, ct);
        await using ServiceProvider _ = provider;
        using UnifiedTaskScheduler __ = scheduler;

        scheduler.RegisterWorker(MakeRemoteWorker("remote-1", TaskCapabilities.MlUpscale));

        PersistedTask watcherTask = MakeTask(
            "WatcherJob",
            TaskCapabilities.MlUpscale,
            jobOrigin: "Watcher",
            priority: 0,
            order: 1
        );
        PersistedTask manualTask = MakeTask(
            "ManualJob",
            TaskCapabilities.MlUpscale,
            jobOrigin: "Manual",
            priority: 0,
            order: 2
        );

        await using (ApplicationDbContext ctx = await db.CreateContextAsync(ct))
        {
            ctx.PersistedTasks.AddRange(watcherTask, manualTask);
            await ctx.SaveChangesAsync(ct);
        }

        ClaimedTaskLease? lease = await scheduler.TryClaimForWorkerAsync("remote-1", ct);
        Assert.NotNull(lease);
        Assert.Equal(manualTask.Id, lease.Task.Id);
    }

    [Fact]
    public async Task Scheduler_ManualJobsBypassQuietHours_AllowsManualAndBlocksWatcher()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var quietGate = Substitute.For<IQuietHoursGate>();
        quietGate.Current.Returns(
            new QuietHoursState(
                IsQuiet: true,
                TimeUntilResume: TimeSpan.FromHours(2),
                ResumeAtLocal: new TimeOnly(6, 0)
            )
        );

        await using TestDatabase db = TestDatabaseFactory.Create();
        (ServiceProvider provider, UnifiedTaskScheduler scheduler, WorkerSettingsService settings) =
            await BuildHarnessAsync(db, ct, quietGate);
        await using ServiceProvider _ = provider;
        using UnifiedTaskScheduler __ = scheduler;

        scheduler.RegisterWorker(MakeRemoteWorker("remote-1", TaskCapabilities.MlUpscale));

        PersistedTask watcherTask = MakeTask(
            "WatcherJob",
            TaskCapabilities.MlUpscale,
            jobOrigin: "Watcher",
            order: 1
        );
        PersistedTask manualTask = MakeTask(
            "ManualJob",
            TaskCapabilities.MlUpscale,
            jobOrigin: "Manual",
            order: 2
        );
        await using (ApplicationDbContext ctx = await db.CreateContextAsync(ct))
        {
            ctx.PersistedTasks.AddRange(watcherTask, manualTask);
            await ctx.SaveChangesAsync(ct);
        }

        await settings.SetGlobalManualBypassAsync(true, ct);

        ClaimedTaskLease? firstLease = await scheduler.TryClaimForWorkerAsync("remote-1", ct);
        Assert.NotNull(firstLease);
        Assert.Equal(manualTask.Id, firstLease.Task.Id);

        // Watcher task remains blocked during quiet hours.
        Assert.Null(await scheduler.TryClaimForWorkerAsync("remote-1", ct));
    }

    [Theory]
    [InlineData("LibrariesUI")]
    [InlineData("ChapterListUI")]
    [InlineData("MangasUI")]
    public async Task Scheduler_UiOriginJobs_AreTreatedAsManualForPriorityAndQuietHoursBypass(
        string uiOrigin
    )
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var quietGate = Substitute.For<IQuietHoursGate>();
        quietGate.Current.Returns(
            new QuietHoursState(
                IsQuiet: true,
                TimeUntilResume: TimeSpan.FromHours(2),
                ResumeAtLocal: new TimeOnly(6, 0)
            )
        );

        await using TestDatabase db = TestDatabaseFactory.Create();
        (ServiceProvider provider, UnifiedTaskScheduler scheduler, WorkerSettingsService settings) =
            await BuildHarnessAsync(db, ct, quietGate);
        await using ServiceProvider _ = provider;
        using UnifiedTaskScheduler __ = scheduler;

        scheduler.RegisterWorker(MakeRemoteWorker("remote-1", TaskCapabilities.MlUpscale));

        PersistedTask watcherTask = MakeTask(
            "WatcherJob",
            TaskCapabilities.MlUpscale,
            jobOrigin: "Watcher",
            order: 1
        );
        PersistedTask uiTask = MakeTask(
            "UiJob",
            TaskCapabilities.MlUpscale,
            jobOrigin: uiOrigin,
            order: 2
        );
        await using (ApplicationDbContext ctx = await db.CreateContextAsync(ct))
        {
            ctx.PersistedTasks.AddRange(watcherTask, uiTask);
            await ctx.SaveChangesAsync(ct);
        }

        await settings.SetGlobalManualBypassAsync(true, ct);

        ClaimedTaskLease? firstLease = await scheduler.TryClaimForWorkerAsync("remote-1", ct);
        Assert.NotNull(firstLease);
        Assert.Equal(uiTask.Id, firstLease.Task.Id);
        Assert.Null(await scheduler.TryClaimForWorkerAsync("remote-1", ct));
    }

    [Fact]
    public async Task ReleaseTaskForPauseAsync_ResetsToPendingWithoutIncrementingRetryCount()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase db = TestDatabaseFactory.Create();
        (ServiceProvider provider, UnifiedTaskScheduler scheduler, WorkerSettingsService _) =
            await BuildHarnessAsync(db, ct);
        await using ServiceProvider _ = provider;
        using UnifiedTaskScheduler __ = scheduler;

        PersistedTask task = MakeTask(
            "Upscale",
            TaskCapabilities.MlUpscale,
            status: PersistedTaskStatus.Processing
        );
        task.AssignedWorkerId = "remote-1";
        task.LeaseExpiresAtUtc = DateTime.UtcNow.AddMinutes(5);
        task.RetryCount = 2;

        await using (ApplicationDbContext ctx = await db.CreateContextAsync(ct))
        {
            ctx.PersistedTasks.Add(task);
            await ctx.SaveChangesAsync(ct);
        }

        bool released = await scheduler.ReleaseTaskForPauseAsync(task.Id, "Paused by user", ct);
        Assert.True(released);

        await using ApplicationDbContext verify = await db.CreateContextAsync(ct);
        PersistedTask reloaded = await verify.PersistedTasks.SingleAsync(t => t.Id == task.Id, ct);
        Assert.Equal(PersistedTaskStatus.Pending, reloaded.Status);
        Assert.Null(reloaded.AssignedWorkerId);
        Assert.Null(reloaded.LeaseExpiresAtUtc);
        Assert.Equal(2, reloaded.RetryCount);
    }

    [Fact]
    public async Task ReleaseTaskForPauseAsync_StaleWorkerId_IsRejectedWithoutReleasingTask()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase db = TestDatabaseFactory.Create();
        (ServiceProvider provider, UnifiedTaskScheduler scheduler, WorkerSettingsService _) =
            await BuildHarnessAsync(db, ct);
        await using ServiceProvider _ = provider;
        using UnifiedTaskScheduler __ = scheduler;

        PersistedTask task = MakeTask(
            "Upscale",
            TaskCapabilities.MlUpscale,
            status: PersistedTaskStatus.Processing
        );
        task.AssignedWorkerId = "worker-owner";
        task.LeaseExpiresAtUtc = DateTime.UtcNow.AddMinutes(5);
        task.RetryCount = 1;

        await using (ApplicationDbContext ctx = await db.CreateContextAsync(ct))
        {
            ctx.PersistedTasks.Add(task);
            await ctx.SaveChangesAsync(ct);
        }

        bool released = await scheduler.ReleaseTaskForPauseAsync(
            task.Id,
            "Paused by stale worker",
            ct,
            expectedWorkerId: "worker-stale"
        );
        Assert.False(released);

        await using ApplicationDbContext verify = await db.CreateContextAsync(ct);
        PersistedTask reloaded = await verify.PersistedTasks.SingleAsync(t => t.Id == task.Id, ct);
        Assert.Equal(PersistedTaskStatus.Processing, reloaded.Status);
        Assert.Equal("worker-owner", reloaded.AssignedWorkerId);
        Assert.Equal(1, reloaded.RetryCount);
    }

    [Fact]
    public async Task ReleaseWorkerSlot_FreesGroupSlotForNextClaimWhileKeepingTaskLease()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase db = TestDatabaseFactory.Create();
        (ServiceProvider provider, UnifiedTaskScheduler scheduler, WorkerSettingsService _) =
            await BuildHarnessAsync(db, ct);
        await using ServiceProvider _ = provider;
        using UnifiedTaskScheduler __ = scheduler;

        scheduler.RegisterWorker(MakeRemoteWorker("remote-1", TaskCapabilities.MlUpscale));

        PersistedTask first = MakeTask("Upscale1", TaskCapabilities.MlUpscale, order: 1);
        PersistedTask second = MakeTask("Upscale2", TaskCapabilities.MlUpscale, order: 2);
        await using (ApplicationDbContext ctx = await db.CreateContextAsync(ct))
        {
            ctx.PersistedTasks.AddRange(first, second);
            await ctx.SaveChangesAsync(ct);
        }

        ClaimedTaskLease? firstLease = await scheduler.TryClaimForWorkerAsync("remote-1", ct);
        Assert.NotNull(firstLease);
        Assert.Equal(first.Id, firstLease.Task.Id);

        // Single-slot worker cannot claim the second task while holding the first slot.
        Assert.Null(await scheduler.TryClaimForWorkerAsync("remote-1", ct));

        // Releasing only the execution slot allows claiming the next task while task 1 stays leased.
        scheduler.ReleaseWorkerSlot(first.Id);
        Assert.Equal("remote-1", scheduler.GetAssignedWorkerId(first.Id));

        ClaimedTaskLease? secondLease = await scheduler.TryClaimForWorkerAsync("remote-1", ct);
        Assert.NotNull(secondLease);
        Assert.Equal(second.Id, secondLease.Task.Id);
        Assert.Equal("remote-1", scheduler.GetAssignedWorkerId(first.Id));
    }

    [Fact]
    public async Task SingleGpuWorker_WithPrefetchCapacity1_AllowsOneActiveAndOnePrefetchAndPromotesOnRelease()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase db = TestDatabaseFactory.Create();
        (ServiceProvider provider, UnifiedTaskScheduler scheduler, WorkerSettingsService _) =
            await BuildHarnessAsync(db, ct);
        await using ServiceProvider _ = provider;
        using UnifiedTaskScheduler __ = scheduler;

        scheduler.RegisterWorker(
            new WorkerRegistration
            {
                WorkerId = "remote-prefetch",
                GroupId = "remote:remote-prefetch",
                Kind = WorkerKind.Remote,
                Capabilities = new HashSet<string>(StringComparer.Ordinal)
                {
                    TaskCapabilities.MlUpscale,
                },
                GroupCapacity = 1,
                MaxHeavyInGroup = 1,
                ReservedLightSlotsInGroup = 0,
                PrefetchCapacity = 1,
            }
        );

        PersistedTask t1 = MakeTask("Upscale1", TaskCapabilities.MlUpscale, order: 1);
        PersistedTask t2 = MakeTask("Upscale2", TaskCapabilities.MlUpscale, order: 2);
        PersistedTask t3 = MakeTask("Upscale3", TaskCapabilities.MlUpscale, order: 3);
        await using (ApplicationDbContext ctx = await db.CreateContextAsync(ct))
        {
            ctx.PersistedTasks.AddRange(t1, t2, t3);
            await ctx.SaveChangesAsync(ct);
        }

        ClaimedTaskLease? lease1 = await scheduler.TryClaimForWorkerAsync("remote-prefetch", ct);
        Assert.NotNull(lease1);
        Assert.Equal(t1.Id, lease1.Task.Id);
        Assert.False(lease1.IsPrefetch);

        ClaimedTaskLease? lease2 = await scheduler.TryClaimForWorkerAsync("remote-prefetch", ct);
        Assert.NotNull(lease2);
        Assert.Equal(t2.Id, lease2.Task.Id);
        Assert.True(lease2.IsPrefetch);

        // Third lease must be refused (1 active + 1 prefetch = full).
        Assert.Null(await scheduler.TryClaimForWorkerAsync("remote-prefetch", ct));

        WorkerStatusSnapshot fullSnap = Assert.Single(scheduler.GetWorkersSnapshot(), w =>
            w.WorkerId == "remote-prefetch"
        );
        Assert.Equal(1, fullSnap.GroupCapacity);
        Assert.Equal(1, fullSnap.GroupUsedSlots);
        Assert.Equal(1, fullSnap.PrefetchCapacity);
        Assert.Equal(1, fullSnap.PrefetchUsedSlots);
        Assert.Equal(2, fullSnap.ActiveTasks);

        // Releasing the active lease promotes the prefetched lease into the active slot.
        scheduler.ReleaseWorkerSlot(t1.Id);
        Assert.False(lease2.IsPrefetch);

        WorkerStatusSnapshot promotedSnap = Assert.Single(scheduler.GetWorkersSnapshot(), w =>
            w.WorkerId == "remote-prefetch"
        );
        Assert.Equal(1, promotedSnap.GroupCapacity);
        Assert.Equal(1, promotedSnap.GroupUsedSlots);
        Assert.Equal(1, promotedSnap.PrefetchCapacity);
        Assert.Equal(0, promotedSnap.PrefetchUsedSlots);

        // Now the worker can prefetch the 3rd task.
        ClaimedTaskLease? lease3 = await scheduler.TryClaimForWorkerAsync("remote-prefetch", ct);
        Assert.NotNull(lease3);
        Assert.Equal(t3.Id, lease3.Task.Id);
        Assert.True(lease3.IsPrefetch);
    }

    [Fact]
    public async Task SingleGpuWorker_WithPrefetchCapacity0_RefusesSecondLease()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase db = TestDatabaseFactory.Create();
        (ServiceProvider provider, UnifiedTaskScheduler scheduler, WorkerSettingsService _) =
            await BuildHarnessAsync(db, ct);
        await using ServiceProvider _ = provider;
        using UnifiedTaskScheduler __ = scheduler;

        scheduler.RegisterWorker(
            MakeRemoteWorker("remote-no-prefetch", TaskCapabilities.MlUpscale)
        );

        PersistedTask t1 = MakeTask("Upscale1", TaskCapabilities.MlUpscale, order: 1);
        PersistedTask t2 = MakeTask("Upscale2", TaskCapabilities.MlUpscale, order: 2);
        await using (ApplicationDbContext ctx = await db.CreateContextAsync(ct))
        {
            ctx.PersistedTasks.AddRange(t1, t2);
            await ctx.SaveChangesAsync(ct);
        }

        ClaimedTaskLease? lease1 = await scheduler.TryClaimForWorkerAsync("remote-no-prefetch", ct);
        Assert.NotNull(lease1);
        Assert.False(lease1.IsPrefetch);
        Assert.Null(await scheduler.TryClaimForWorkerAsync("remote-no-prefetch", ct));

        WorkerStatusSnapshot snap = Assert.Single(scheduler.GetWorkersSnapshot(), w =>
            w.WorkerId == "remote-no-prefetch"
        );
        Assert.Equal(1, snap.GroupCapacity);
        Assert.Equal(1, snap.GroupUsedSlots);
        Assert.Equal(0, snap.PrefetchCapacity);
        Assert.Equal(0, snap.PrefetchUsedSlots);
    }

    [Fact]
    public async Task SharedGroup_IdleWorkerCannotPrefetch_ActiveWorkerPrefetchesAndPromotesCleanly()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase db = TestDatabaseFactory.Create();
        (ServiceProvider provider, UnifiedTaskScheduler scheduler, WorkerSettingsService _) =
            await BuildHarnessAsync(db, ct);
        await using ServiceProvider _ = provider;
        using UnifiedTaskScheduler __ = scheduler;

        static WorkerRegistration MakeSharedWorker(string id) =>
            new()
            {
                WorkerId = id,
                GroupId = "shared-gpu",
                Kind = WorkerKind.Remote,
                Capabilities = new HashSet<string>(StringComparer.Ordinal)
                {
                    TaskCapabilities.MlUpscale,
                },
                GroupCapacity = 1,
                MaxHeavyInGroup = 1,
                ReservedLightSlotsInGroup = 0,
                PrefetchCapacity = 1,
            };

        scheduler.RegisterWorker(MakeSharedWorker("worker-a"));
        scheduler.RegisterWorker(MakeSharedWorker("worker-b"));

        PersistedTask t1 = MakeTask("Upscale1", TaskCapabilities.MlUpscale, order: 1);
        PersistedTask t2 = MakeTask("Upscale2", TaskCapabilities.MlUpscale, order: 2);
        await using (ApplicationDbContext ctx = await db.CreateContextAsync(ct))
        {
            ctx.PersistedTasks.AddRange(t1, t2);
            await ctx.SaveChangesAsync(ct);
        }

        ClaimedTaskLease? lease1 = await scheduler.TryClaimForWorkerAsync("worker-a", ct);
        Assert.NotNull(lease1);
        Assert.False(scheduler.IsTaskPrefetch(t1.Id));

        // Idle worker B sharing the group must not be allowed to claim a prefetch lease.
        Assert.Null(await scheduler.TryClaimForWorkerAsync("worker-b", ct));

        // Active worker A may claim task 2 as its prefetch lease.
        ClaimedTaskLease? lease2 = await scheduler.TryClaimForWorkerAsync("worker-a", ct);
        Assert.NotNull(lease2);
        Assert.Equal(t2.Id, lease2.Task.Id);
        Assert.True(scheduler.IsTaskPrefetch(t2.Id));

        // Releasing worker A's active task promotes A's prefetch lease cleanly.
        scheduler.ReleaseWorkerSlot(t1.Id);
        Assert.False(lease2.IsPrefetch);
        Assert.False(scheduler.IsTaskPrefetch(t2.Id));

        WorkerStatusSnapshot snapA = Assert.Single(scheduler.GetWorkersSnapshot(), w =>
            w.WorkerId == "worker-a"
        );
        Assert.Equal(1, snapA.GroupCapacity);
        Assert.Equal(1, snapA.GroupUsedSlots);
        Assert.Equal(0, snapA.PrefetchUsedSlots);
    }

    [Fact]
    public async Task TryClaimForWorkerAsync_ExceptionAfterDbClaim_RevertsRowAndReleasesGroupAllocation()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase db = TestDatabaseFactory.Create();
        await using (await db.CreateContextAsync(ct)) { }

        var interceptor = new ThrowOnceOnJobUpdateInterceptor();
        var services = new ServiceCollection();
        services.AddDbContext<ApplicationDbContext>(options =>
        {
            db.Configure(options);
            options.AddInterceptors(interceptor);
        });
        await using ServiceProvider provider = services.BuildServiceProvider();
        IServiceScopeFactory scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();

        using var scheduler = new UnifiedTaskScheduler(
            scopeFactory,
            new TaskDefinitionCatalog(),
            new TaskHandlerRegistry(),
            new SpoolAdmissionController(() => 0L, () => long.MaxValue),
            NullLogger<UnifiedTaskScheduler>.Instance
        );
        scheduler.RegisterWorker(MakeRemoteWorker("remote-exc", TaskCapabilities.MlUpscale));

        PersistedTask task = MakeTask("UpscaleExc", TaskCapabilities.MlUpscale, order: 1);
        await using (ApplicationDbContext ctx = await db.CreateContextAsync(ct))
        {
            ctx.PersistedTasks.Add(task);
            await ctx.SaveChangesAsync(ct);
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            scheduler.TryClaimForWorkerAsync("remote-exc", ct)
        );

        // Allocation, locks, and claimed DB row must all be rolled back cleanly.
        WorkerStatusSnapshot afterFailure = Assert.Single(scheduler.GetWorkersSnapshot(), w =>
            w.WorkerId == "remote-exc"
        );
        Assert.Equal(0, afterFailure.GroupUsedSlots);
        Assert.Equal(0, afterFailure.PrefetchUsedSlots);
        Assert.False(scheduler.IsTaskRunning(task.Id));

        await using (ApplicationDbContext ctx = await db.CreateContextAsync(ct))
        {
            PersistedTask reloaded = await ctx
                .PersistedTasks.AsNoTracking()
                .SingleAsync(t => t.Id == task.Id, ct);
            Assert.Equal(PersistedTaskStatus.Pending, reloaded.Status);
            Assert.Null(reloaded.AssignedWorkerId);
        }

        // Subsequent claim must succeed without leaking the slot or lock.
        ClaimedTaskLease? retryLease = await scheduler.TryClaimForWorkerAsync("remote-exc", ct);
        Assert.NotNull(retryLease);
        Assert.Equal(task.Id, retryLease.Task.Id);
    }

    private sealed class ThrowOnceOnJobUpdateInterceptor : DbCommandInterceptor
    {
        private int _thrown;

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            if (
                command.CommandText.Contains("UPDATE", StringComparison.OrdinalIgnoreCase)
                && command.CommandText.Contains("TaskJobs", StringComparison.OrdinalIgnoreCase)
                && Interlocked.Exchange(ref _thrown, 1) == 0
            )
            {
                throw new InvalidOperationException("Simulated MarkJobProcessing failure");
            }

            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    [Fact]
    public async Task FailAsync_TerminalUpstream_CancelsDependentPendingStepAndFailsJob()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase db = TestDatabaseFactory.Create();
        (ServiceProvider provider, UnifiedTaskScheduler scheduler, WorkerSettingsService _) =
            await BuildHarnessAsync(db, ct);
        await using ServiceProvider _ = provider;
        using UnifiedTaskScheduler __ = scheduler;

        int jobId;
        int upstreamId;
        int downstreamId;
        await using (ApplicationDbContext ctx = await db.CreateContextAsync(ct))
        {
            var job = new TaskJob
            {
                Kind = "Upscale",
                Origin = "Manual",
                Status = TaskJobStatus.Processing,
                CreatedAt = DateTime.UtcNow,
            };
            ctx.TaskJobs.Add(job);
            await ctx.SaveChangesAsync(ct);
            jobId = job.Id;

            var upstream = new PersistedTask
            {
                JobId = jobId,
                TaskType = "UpscalePagesTask",
                RequiredCapabilities = [TaskCapabilities.MlUpscale],
                Status = PersistedTaskStatus.Processing,
                RetryCount = 3,
                Data = new LoggingTask { Message = "upstream", RetryFor = 3 },
                CreatedAt = DateTime.UtcNow,
            };
            var downstream = new PersistedTask
            {
                JobId = jobId,
                TaskType = "FinalizeUpscaleTask",
                RequiredCapabilities = [TaskCapabilities.LocalIo],
                Status = PersistedTaskStatus.Pending,
                Data = new LoggingTask { Message = "downstream", RetryFor = 1 },
                CreatedAt = DateTime.UtcNow,
            };
            ctx.PersistedTasks.AddRange(upstream, downstream);
            await ctx.SaveChangesAsync(ct);
            upstreamId = upstream.Id;
            downstreamId = downstream.Id;

            ctx.PersistedTaskDependencies.Add(
                new PersistedTaskDependency
                {
                    TaskId = downstreamId,
                    DependsOnTaskId = upstreamId,
                    Condition = TaskDependencyCondition.OnCompleted,
                }
            );
            await ctx.SaveChangesAsync(ct);
        }

        await scheduler.FailAsync(upstreamId, "Profile missing", cancellationToken: ct);

        await using ApplicationDbContext verify = await db.CreateContextAsync(ct);
        PersistedTask upRow = await verify.PersistedTasks.SingleAsync(t => t.Id == upstreamId, ct);
        PersistedTask downRow = await verify.PersistedTasks.SingleAsync(
            t => t.Id == downstreamId,
            ct
        );
        TaskJob jobRow = await verify.TaskJobs.SingleAsync(j => j.Id == jobId, ct);

        Assert.Equal(PersistedTaskStatus.Failed, upRow.Status);
        Assert.Equal(PersistedTaskStatus.Canceled, downRow.Status);
        Assert.Equal(TaskJobStatus.Failed, jobRow.Status);
        Assert.Equal("Profile missing", jobRow.ErrorSummary);
    }

    [Fact]
    public async Task TryCancelPendingAsync_WithDownstreamDependent_CancelsBothAndUnpinsJob()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase db = TestDatabaseFactory.Create();
        (ServiceProvider provider, UnifiedTaskScheduler scheduler, WorkerSettingsService _) =
            await BuildHarnessAsync(db, ct);
        await using ServiceProvider _ = provider;
        using UnifiedTaskScheduler __ = scheduler;

        int jobId;
        int upstreamId;
        int downstreamId;
        await using (ApplicationDbContext ctx = await db.CreateContextAsync(ct))
        {
            var job = new TaskJob
            {
                Kind = "Upscale",
                Origin = "Manual",
                Status = TaskJobStatus.Pending,
                StagingKey = "job-cancel-dag",
                CreatedAt = DateTime.UtcNow,
            };
            ctx.TaskJobs.Add(job);
            await ctx.SaveChangesAsync(ct);
            jobId = job.Id;

            var upstream = new PersistedTask
            {
                JobId = jobId,
                TaskType = "UpscalePagesTask",
                RequiredCapabilities = [TaskCapabilities.MlUpscale],
                Status = PersistedTaskStatus.Pending,
                Data = new LoggingTask { Message = "upstream", RetryFor = 1 },
                CreatedAt = DateTime.UtcNow,
            };
            var downstream = new PersistedTask
            {
                JobId = jobId,
                TaskType = "FinalizeUpscaleTask",
                RequiredCapabilities = [TaskCapabilities.LocalIo],
                Status = PersistedTaskStatus.Pending,
                Data = new LoggingTask { Message = "downstream", RetryFor = 1 },
                CreatedAt = DateTime.UtcNow,
            };
            ctx.PersistedTasks.AddRange(upstream, downstream);
            await ctx.SaveChangesAsync(ct);
            upstreamId = upstream.Id;
            downstreamId = downstream.Id;

            ctx.PersistedTaskDependencies.Add(
                new PersistedTaskDependency
                {
                    TaskId = downstreamId,
                    DependsOnTaskId = upstreamId,
                    Condition = TaskDependencyCondition.OnCompleted,
                }
            );
            await ctx.SaveChangesAsync(ct);
        }

        scheduler.SpoolAdmission.Pin("job-cancel-dag");

        PendingCancelOutcome outcome = await scheduler.TryCancelPendingAsync(upstreamId, ct);
        Assert.Equal(PendingCancelOutcome.Removed, outcome);

        await using ApplicationDbContext verify = await db.CreateContextAsync(ct);
        PersistedTask upRow = await verify.PersistedTasks.SingleAsync(t => t.Id == upstreamId, ct);
        PersistedTask downRow = await verify.PersistedTasks.SingleAsync(
            t => t.Id == downstreamId,
            ct
        );
        TaskJob jobRow = await verify.TaskJobs.SingleAsync(j => j.Id == jobId, ct);

        Assert.Equal(PersistedTaskStatus.Canceled, upRow.Status);
        Assert.Equal(PersistedTaskStatus.Canceled, downRow.Status);
        Assert.Equal(TaskJobStatus.Canceled, jobRow.Status);
        Assert.False(scheduler.SpoolAdmission.IsTaskKeyPinned("job-cancel-dag"));
    }

    [Fact]
    public async Task ReconcileStartupAsync_OrphanedPendingAfterFailedUpstream_CleansUpAndUnpins()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase db = TestDatabaseFactory.Create();
        (ServiceProvider provider, UnifiedTaskScheduler scheduler, WorkerSettingsService _) =
            await BuildHarnessAsync(db, ct);
        await using ServiceProvider _ = provider;
        using UnifiedTaskScheduler __ = scheduler;

        int jobId;
        int downstreamId;
        await using (ApplicationDbContext ctx = await db.CreateContextAsync(ct))
        {
            var job = new TaskJob
            {
                Kind = "Upscale",
                Origin = "Manual",
                Status = TaskJobStatus.Pending,
                StagingKey = "job-orphan-startup",
                CreatedAt = DateTime.UtcNow,
            };
            ctx.TaskJobs.Add(job);
            await ctx.SaveChangesAsync(ct);
            jobId = job.Id;

            var upstream = new PersistedTask
            {
                JobId = jobId,
                TaskType = "UpscalePagesTask",
                RequiredCapabilities = [TaskCapabilities.MlUpscale],
                Status = PersistedTaskStatus.Failed,
                ErrorSummary = "Old failure",
                Data = new LoggingTask { Message = "upstream", RetryFor = 1 },
                CreatedAt = DateTime.UtcNow,
            };
            var downstream = new PersistedTask
            {
                JobId = jobId,
                TaskType = "FinalizeUpscaleTask",
                RequiredCapabilities = [TaskCapabilities.LocalIo],
                Status = PersistedTaskStatus.Pending,
                Data = new LoggingTask { Message = "downstream", RetryFor = 1 },
                CreatedAt = DateTime.UtcNow,
            };
            ctx.PersistedTasks.AddRange(upstream, downstream);
            await ctx.SaveChangesAsync(ct);
            downstreamId = downstream.Id;

            ctx.PersistedTaskDependencies.Add(
                new PersistedTaskDependency
                {
                    TaskId = downstreamId,
                    DependsOnTaskId = upstream.Id,
                    Condition = TaskDependencyCondition.OnCompleted,
                }
            );
            await ctx.SaveChangesAsync(ct);
        }

        await scheduler.ReconcileStartupAsync(ct);

        await using ApplicationDbContext verify = await db.CreateContextAsync(ct);
        PersistedTask downRow = await verify.PersistedTasks.SingleAsync(
            t => t.Id == downstreamId,
            ct
        );
        TaskJob jobRow = await verify.TaskJobs.SingleAsync(j => j.Id == jobId, ct);

        Assert.Equal(PersistedTaskStatus.Canceled, downRow.Status);
        Assert.Equal(TaskJobStatus.Failed, jobRow.Status);
        Assert.Equal("Old failure", jobRow.ErrorSummary);
        Assert.False(scheduler.SpoolAdmission.IsTaskKeyPinned("job-orphan-startup"));
    }

    [Fact]
    public async Task DisplayName_CustomNameSurvivesHeartbeat_AndAppliesToOnlineSnapshot()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase db = TestDatabaseFactory.Create();
        (ServiceProvider provider, UnifiedTaskScheduler scheduler, WorkerSettingsService settings) =
            await BuildHarnessAsync(db, ct);
        await using ServiceProvider _ = provider;
        using UnifiedTaskScheduler __ = scheduler;

        scheduler.RegisterWorker(
            new WorkerRegistration
            {
                WorkerId = "homepc-gpu",
                GroupId = "homepc-gpu",
                Kind = WorkerKind.Remote,
                DisplayName = "5d06a01323e9",
                Capabilities = new HashSet<string> { TaskCapabilities.MlUpscale },
            }
        );

        await settings.RecordWorkerHeartbeatAsync("homepc-gpu", "5d06a01323e9", false, ct);
        await settings.SaveWorkerSettingsAsync(
            new WorkerSettings { WorkerId = "homepc-gpu", DisplayName = "Home PC GPU" },
            ct
        );

        // Subsequent heartbeat with the container hostname must not overwrite the custom name.
        await settings.RecordWorkerHeartbeatAsync("homepc-gpu", "5d06a01323e9", false, ct);

        Assert.Equal("Home PC GPU", settings.TryGetWorkerSettings("homepc-gpu")?.DisplayName);
        WorkerStatusSnapshot snapshot = Assert.Single(scheduler.GetWorkersSnapshot(), w =>
            w.WorkerId == "homepc-gpu"
        );
        Assert.Equal("Home PC GPU", snapshot.DisplayName);
    }
}
