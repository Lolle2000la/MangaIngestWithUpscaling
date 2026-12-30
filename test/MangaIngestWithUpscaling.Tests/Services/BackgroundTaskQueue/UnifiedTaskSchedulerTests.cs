using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks.WorkflowSteps;
using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Services.Upscaling.Spool;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace MangaIngestWithUpscaling.Tests.Services.BackgroundTaskQueue;

public class UnifiedTaskSchedulerTests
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
        // Ensure schema is materialized before the scheduler runs queries.
        await using (await database.CreateContextAsync(cancellationToken)) { }

        var services = new ServiceCollection();
        services.AddDbContext<ApplicationDbContext>(options => database.Configure(options));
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

    [Fact]
    public void TaskLockConflictRules_HandlesHierarchyAndSingletons()
    {
        var lib1X = new ResolvedLockTarget(
            TaskLockScopeKind.Library,
            1,
            TaskLockMode.Exclusive,
            1,
            null,
            null
        );
        var lib2X = new ResolvedLockTarget(
            TaskLockScopeKind.Library,
            2,
            TaskLockMode.Exclusive,
            2,
            null,
            null
        );
        var manga1X = new ResolvedLockTarget(
            TaskLockScopeKind.Manga,
            10,
            TaskLockMode.Exclusive,
            1,
            10,
            null
        );
        var ch10X = new ResolvedLockTarget(
            TaskLockScopeKind.Chapter,
            100,
            TaskLockMode.Exclusive,
            1,
            10,
            100
        );
        var ch10S = new ResolvedLockTarget(
            TaskLockScopeKind.Chapter,
            100,
            TaskLockMode.Shared,
            1,
            10,
            100
        );
        var ch10S2 = new ResolvedLockTarget(
            TaskLockScopeKind.Chapter,
            100,
            TaskLockMode.Shared,
            1,
            10,
            100
        );
        var ch11X = new ResolvedLockTarget(
            TaskLockScopeKind.Chapter,
            101,
            TaskLockMode.Exclusive,
            1,
            10,
            101
        );
        var integrity1 = new ResolvedLockTarget(
            TaskLockScopeKind.Integrity,
            1,
            TaskLockMode.Exclusive,
            null,
            null,
            null
        );
        var hashMig = new ResolvedLockTarget(
            TaskLockScopeKind.PerceptualHashMigration,
            0,
            TaskLockMode.Exclusive,
            null,
            null,
            null
        );

        Assert.True(TaskLockConflictRules.Conflicts(lib1X, ch10X));
        Assert.True(TaskLockConflictRules.Conflicts(manga1X, ch10X));
        Assert.True(TaskLockConflictRules.Conflicts(ch10X, ch10S));
        Assert.False(TaskLockConflictRules.Conflicts(ch10S, ch10S2));
        Assert.False(TaskLockConflictRules.Conflicts(ch10X, ch11X));
        Assert.False(TaskLockConflictRules.Conflicts(lib2X, ch10X));
        Assert.False(TaskLockConflictRules.Conflicts(integrity1, ch10X));
        Assert.False(TaskLockConflictRules.Conflicts(integrity1, lib1X));
        Assert.False(TaskLockConflictRules.Conflicts(hashMig, lib1X));
        Assert.True(TaskLockConflictRules.Conflicts(integrity1, integrity1));
    }

    [Fact]
    public void ProcessorGroupState_HeavySerializesAndReservesLightDrainSlot()
    {
        var group = new ProcessorGroupState(
            "server-local",
            capacity: 3,
            maxHeavy: 1,
            reservedLightSlots: 1
        );

        Assert.True(group.TryAcquire(1, TaskSlotPolicy.Heavy, SpoolRole.None));
        Assert.False(group.TryAcquire(2, TaskSlotPolicy.Heavy, SpoolRole.None));
        Assert.True(group.TryAcquire(3, TaskSlotPolicy.Light, SpoolRole.Consumer));
        Assert.True(group.TryAcquire(4, TaskSlotPolicy.Light, SpoolRole.None));
        Assert.False(group.TryAcquire(5, TaskSlotPolicy.Light, SpoolRole.None));

        group.Release(1);
        Assert.False(group.TryAcquire(6, TaskSlotPolicy.ExclusiveGroup, SpoolRole.None));
        group.Release(3);
        group.Release(4);
        Assert.True(group.TryAcquire(7, TaskSlotPolicy.ExclusiveGroup, SpoolRole.None));
        Assert.False(group.TryAcquire(8, TaskSlotPolicy.Light, SpoolRole.Consumer));
    }

    [Fact]
    public void ProcessorGroupState_PrefetchTracksSeparatelyAndPromotesFifoOnRelease()
    {
        var group = new ProcessorGroupState("remote:w1", capacity: 1, maxHeavy: 1);

        Assert.True(group.TryAcquire(1, TaskSlotPolicy.Heavy, SpoolRole.None, "w1"));
        Assert.False(group.TryAcquire(2, TaskSlotPolicy.Heavy, SpoolRole.None, "w1"));
        Assert.True(
            group.TryAcquirePrefetch(
                2,
                "w1",
                prefetchCapacity: 1,
                TaskSlotPolicy.Heavy,
                SpoolRole.None
            )
        );
        Assert.False(
            group.TryAcquirePrefetch(
                3,
                "w1",
                prefetchCapacity: 1,
                TaskSlotPolicy.Heavy,
                SpoolRole.None
            )
        );
        Assert.False(
            group.TryAcquirePrefetch(
                4,
                "w1",
                prefetchCapacity: 2,
                TaskSlotPolicy.ExclusiveGroup,
                SpoolRole.None
            )
        );
        Assert.Equal(1, group.UsedSlots);
        Assert.Equal(1, group.GetPrefetchCountForWorker("w1"));
        Assert.True(group.IsPrefetchAllocation(2));

        // Releasing the active allocation promotes task 2 into the execution slot.
        IReadOnlyList<int> promoted = group.Release(1);
        Assert.Equal([2], promoted);
        Assert.Equal(1, group.UsedSlots);
        Assert.Equal(0, group.GetPrefetchCountForWorker("w1"));
        Assert.False(group.IsPrefetchAllocation(2));

        // Releasing active task 2 promotes task 5 into the execution slot.
        Assert.True(
            group.TryAcquirePrefetch(
                5,
                "w1",
                prefetchCapacity: 1,
                TaskSlotPolicy.Heavy,
                SpoolRole.None
            )
        );
        Assert.Equal([5], group.Release(2));
        Assert.Equal(1, group.UsedSlots);
        Assert.Equal(0, group.GetPrefetchCountForWorker("w1"));
        Assert.False(group.IsPrefetchAllocation(5));
        Assert.False(group.TryAcquire(6, TaskSlotPolicy.ExclusiveGroup, SpoolRole.None));

        Assert.Empty(group.Release(5));
        Assert.Equal(0, group.UsedSlots);
        Assert.True(group.TryAcquire(6, TaskSlotPolicy.ExclusiveGroup, SpoolRole.None));
        Assert.False(
            group.TryAcquirePrefetch(
                7,
                "w1",
                prefetchCapacity: 1,
                TaskSlotPolicy.Heavy,
                SpoolRole.None
            )
        );
    }

    [Fact]
    public void ProcessorGroupState_SharedGroup_RequiresActiveOwnerAndPrefersReleasingWorkerOnPromote()
    {
        var group = new ProcessorGroupState("shared", capacity: 2, maxHeavy: 2);

        // Worker A holds task 1; idle worker B cannot claim a prefetch lease.
        Assert.True(group.TryAcquire(1, TaskSlotPolicy.Heavy, SpoolRole.None, "worker-a"));
        Assert.False(
            group.TryAcquirePrefetch(
                10,
                "worker-b",
                prefetchCapacity: 1,
                TaskSlotPolicy.Heavy,
                SpoolRole.None
            )
        );

        // Worker B acquires task 2; now both A and B can hold prefetch leases.
        Assert.True(group.TryAcquire(2, TaskSlotPolicy.Heavy, SpoolRole.None, "worker-b"));
        Assert.True(
            group.TryAcquirePrefetch(
                20,
                "worker-b",
                prefetchCapacity: 1,
                TaskSlotPolicy.Heavy,
                SpoolRole.None
            )
        );
        Assert.True(
            group.TryAcquirePrefetch(
                11,
                "worker-a",
                prefetchCapacity: 1,
                TaskSlotPolicy.Heavy,
                SpoolRole.None
            )
        );

        // Even though B's prefetch (20) arrived first, releasing A's task 1 promotes A's own (11).
        Assert.Equal([11], group.Release(1));
        Assert.False(group.IsPrefetchAllocation(11));
        Assert.True(group.IsPrefetchAllocation(20));

        // Releasing A's promoted task 11 when A has no more prefetches falls back to B's (20).
        Assert.Equal([20], group.Release(11));
        Assert.False(group.IsPrefetchAllocation(20));
        Assert.Equal(2, group.UsedSlots);
        Assert.Equal(0, group.PrefetchUsedSlots);
    }

    [Fact]
    public void SpoolAdmissionController_HysteresisAndResumedProducer()
    {
        long bytes = 0;
        var admission = new SpoolAdmissionController(
            () => bytes,
            () => 1000,
            lowWaterRatio: 0.75,
            highWaterRatio: 0.90
        );

        Assert.Equal(SpoolPressureLevel.Normal, admission.GetPressureLevel());
        Assert.True(admission.CanDispatchProducer(isResumingExistingAttempt: false));
        Assert.False(admission.ShouldBoostConsumers());

        bytes = 910;
        Assert.Equal(SpoolPressureLevel.HighWater, admission.GetPressureLevel());
        Assert.True(admission.CanDispatchProducer(isResumingExistingAttempt: false));
        Assert.True(admission.CanDispatchProducer(isResumingExistingAttempt: true));
        Assert.True(admission.ShouldBoostConsumers());

        bytes = 800;
        Assert.Equal(SpoolPressureLevel.HighWater, admission.GetPressureLevel());
        Assert.True(admission.CanDispatchProducer(isResumingExistingAttempt: false));

        bytes = 700;
        Assert.Equal(SpoolPressureLevel.Normal, admission.GetPressureLevel());
        Assert.True(admission.CanDispatchProducer(isResumingExistingAttempt: false));
    }

    [Fact]
    public void PageSpoolStore_Sweep_NeverEvictsPinnedJobKey()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string spoolDir = Path.Combine(Path.GetTempPath(), $"spool-pin-test-{Guid.NewGuid():N}");
        try
        {
            var config = Options.Create(
                new UpscalerConfig { SpoolDirectory = spoolDir, SpoolSoftLimitBytes = "100 B" }
            );
            var store = new PageSpoolStore(config, NullLogger<PageSpoolStore>.Instance);
            var admission = new SpoolAdmissionController(() => store.ApproxTotalBytes, () => 100);
            admission.Pin("job-42");
            store.SetPinnedKeyPredicate(admission.IsTaskKeyPinned);

            using (
                PageSpoolAttempt attempt = store.OpenOrAdopt(
                    new PageSpoolOpenRequest(
                        TaskKey: "job-42",
                        TaskId: 42,
                        Identity: "cid",
                        EngineIdentity: "eid",
                        PipelineFingerprint: "fp",
                        SourceFingerprint: "sfp",
                        DestinationIdentity: null,
                        Pages: [new PageSpoolPageDescriptor(0, "001.jpg", "001.webp")],
                        MaxTaskBytes: 1024 * 1024
                    )
                )
            )
            {
                string tmp = attempt.TempPagePath(0);
                File.WriteAllBytes(tmp, new byte[256]);
                store.CommitPage(attempt, 0, tmp, 1024 * 1024);
                attempt.Close(PageSpoolState.Committed);
            }

            // Force sweep with zero retention and over soft limit -> pinned attempt must survive.
            PageSpoolSweepResult resultPinned = store.Sweep(TimeSpan.Zero, ct);
            Assert.Equal(0, resultPinned.DeletedCount);
            Assert.True(resultPinned.ActiveBytes >= 256);

            // Once unpinned, sweep reclaims it cleanly.
            admission.Unpin("job-42");
            PageSpoolSweepResult resultUnpinned = store.Sweep(TimeSpan.Zero, ct);
            Assert.Equal(1, resultUnpinned.DeletedCount);
        }
        finally
        {
            if (Directory.Exists(spoolDir))
            {
                Directory.Delete(spoolDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task Scheduler_DagDependencies_SkippedAndDynamicExpansion()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        var (provider, scheduler, _) = await BuildHarnessAsync(database, ct);
        await using ServiceProvider _ = provider;
        using UnifiedTaskScheduler sched = scheduler;

        sched.RegisterWorker(
            new WorkerRegistration
            {
                WorkerId = "w1",
                GroupId = "g1",
                Kind = WorkerKind.Local,
                Capabilities = new HashSet<string> { TaskCapabilities.LocalIo },
                GroupCapacity = 2,
            }
        );

        TaskJob job = await sched.EnqueueJobAsync(
            "TestDag",
            "Test",
            [
                new NewTaskSpec(new LoggingTask { Message = "step0" }),
                new NewTaskSpec(
                    new LoggingTask { Message = "step1" },
                    DependsOnIndices: [0],
                    DependencyCondition: TaskDependencyCondition.OnCompletedOrSkipped
                ),
            ],
            cancellationToken: ct
        );

        ClaimedTaskLease? lease0 = await sched.TryClaimForWorkerAsync("w1", ct);
        Assert.NotNull(lease0);
        Assert.Equal("step0", ((LoggingTask)lease0.Task.Data).Message);

        Assert.Null(await sched.TryClaimForWorkerAsync("w1", ct));

        await sched.CompleteAsync(
            lease0.Task.Id,
            TaskOutcome.ExpandAndComplete([
                new NewTaskSpec(new LoggingTask { Message = "expanded" }),
            ]),
            ct
        );

        ClaimedTaskLease? lease1 = await sched.TryClaimForWorkerAsync("w1", ct);
        ClaimedTaskLease? lease2 = await sched.TryClaimForWorkerAsync("w1", ct);
        Assert.NotNull(lease1);
        Assert.NotNull(lease2);
        var messages = new[]
        {
            ((LoggingTask)lease1.Task.Data).Message,
            ((LoggingTask)lease2.Task.Data).Message,
        };
        Assert.Contains("step1", messages);
        Assert.Contains("expanded", messages);

        await sched.CompleteAsync(lease1.Task.Id, TaskOutcome.Skipped("no-op"), ct);
        await sched.CompleteAsync(lease2.Task.Id, TaskOutcome.Completed(), ct);

        await using ApplicationDbContext db = await database.CreateContextAsync(ct);
        TaskJob? persistedJob = await db.TaskJobs.FindAsync([job.Id], ct);
        Assert.NotNull(persistedJob);
        Assert.Equal(TaskJobStatus.Completed, persistedJob.Status);
    }

    [Fact]
    public async Task Scheduler_Defer_DoesNotConsumeRetryCount()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        var (provider, scheduler, _) = await BuildHarnessAsync(database, ct);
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

        PersistedTask task = await sched.EnqueueAsync(
            new LoggingTask { Message = "defer-me" },
            cancellationToken: ct
        );
        ClaimedTaskLease? lease = await sched.TryClaimForWorkerAsync("w1", ct);
        Assert.NotNull(lease);

        await sched.CompleteAsync(
            lease.Task.Id,
            TaskOutcome.Defer(TimeSpan.FromMinutes(5), "busy"),
            ct
        );
        Assert.Null(await sched.TryClaimForWorkerAsync("w1", ct));

        await using ApplicationDbContext db = await database.CreateContextAsync(ct);
        PersistedTask row = await db.PersistedTasks.SingleAsync(t => t.Id == task.Id, ct);
        Assert.Equal(PersistedTaskStatus.Pending, row.Status);
        Assert.Equal(0, row.RetryCount);
        Assert.NotNull(row.NotBeforeUtc);
    }

    [Fact]
    public async Task Scheduler_DedupKey_PreventsActiveDuplicate()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        var (provider, scheduler, _) = await BuildHarnessAsync(database, ct);
        await using ServiceProvider _ = provider;
        using UnifiedTaskScheduler sched = scheduler;

        var first = await sched.TryEnqueueDedupAsync(
            new LibraryIntegrityCheckTask { LibraryId = 1, LibraryName = "L1" },
            cancellationToken: ct
        );
        var second = await sched.TryEnqueueDedupAsync(
            new LibraryIntegrityCheckTask { LibraryId = 1, LibraryName = "L1" },
            cancellationToken: ct
        );

        Assert.True(first.Enqueued);
        Assert.False(second.Enqueued);
        Assert.Null(second.Task);
    }

    [Fact]
    public async Task Scheduler_ReparentedChapterLock_UpdatesConflictLive()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        var (provider, scheduler, _) = await BuildHarnessAsync(database, ct);
        await using ServiceProvider _ = provider;
        using UnifiedTaskScheduler sched = scheduler;

        await using ApplicationDbContext seed = await database.CreateContextAsync(ct);
        var lib = new Library
        {
            Name = "L1",
            NotUpscaledLibraryPath = "/tmp/orig",
            UpscaledLibraryPath = "/tmp/up",
        };
        var m1 = new Manga { PrimaryTitle = "M1", Library = lib };
        var m2 = new Manga { PrimaryTitle = "M2", Library = lib };
        var ch = new Chapter
        {
            FileName = "001.cbz",
            RelativePath = "M1/001.cbz",
            Manga = m1,
        };
        seed.AddRange(lib, m1, m2, ch);
        await seed.SaveChangesAsync(ct);

        sched.RegisterWorker(
            new WorkerRegistration
            {
                WorkerId = "w1",
                GroupId = "g1",
                Kind = WorkerKind.Local,
                Capabilities = new HashSet<string> { TaskCapabilities.LocalIo },
                GroupCapacity = 2,
            }
        );

        await sched.EnqueueAsync(
            new RenameMangaTask(m2.Id, "M2 Renamed", false, "op-1"),
            cancellationToken: ct
        );
        await sched.EnqueueAsync(new ApplySplitsTask(ch.Id, 1), cancellationToken: ct);

        // Move chapter from M1 -> M2 BEFORE the chapter task is claimed.
        ch.MangaId = m2.Id;
        await seed.SaveChangesAsync(ct);

        ClaimedTaskLease? firstLease = await sched.TryClaimForWorkerAsync("w1", ct);
        Assert.NotNull(firstLease);

        // Live ancestor resolution now sees ch is inside M2 -> must NOT run concurrently!
        ClaimedTaskLease? secondLease = await sched.TryClaimForWorkerAsync("w1", ct);
        Assert.Null(secondLease);
    }

    [Fact]
    public async Task Scheduler_NonCancellableFlagAndPendingCancel()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        var (provider, scheduler, _) = await BuildHarnessAsync(database, ct);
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

        await sched.EnqueueAsync(new ApplySplitsTask(55, 1), cancellationToken: ct);
        ClaimedTaskLease? lease = await sched.TryClaimForWorkerAsync("w1", ct);
        Assert.NotNull(lease);

        Assert.Equal(
            PendingCancelOutcome.NotPending,
            await sched.TryCancelPendingAsync(lease.Task.Id, ct)
        );

        Assert.True(lease.ExecutionScope.SetCancellable(false));
        Assert.Equal(
            RunningCancelOutcome.NotCancellable,
            await sched.TryCancelRunningAsync(lease.Task.Id, ct)
        );

        await sched.CancelFinishedAsync(lease.Task.Id, requeue: false, ct);
    }

    [Fact]
    public async Task Scheduler_LocalityAndCapabilities_MatchStrictly()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        var (provider, scheduler, _) = await BuildHarnessAsync(database, ct);
        await using ServiceProvider _ = provider;
        using UnifiedTaskScheduler sched = scheduler;

        sched.RegisterWorker(
            new WorkerRegistration
            {
                WorkerId = "remote-1",
                GroupId = "remote:1",
                Kind = WorkerKind.Remote,
                Capabilities = new HashSet<string>
                {
                    TaskCapabilities.LocalIo,
                    TaskCapabilities.MlUpscale,
                },
            }
        );
        sched.RegisterWorker(
            new WorkerRegistration
            {
                WorkerId = "local-1",
                GroupId = "server-local",
                Kind = WorkerKind.Local,
                Capabilities = new HashSet<string> { TaskCapabilities.LocalIo },
            }
        );

        await sched.EnqueueAsync(
            new RenameUpscaledChaptersSeriesTask(1, "/tmp/a.cbz", "New Title"),
            cancellationToken: ct
        );

        // Remote worker must NOT receive LocalOnly work even if it advertises io.local.
        Assert.Null(await sched.TryClaimForWorkerAsync("remote-1", ct));

        // Local worker claims it immediately (no GPU queue reroute hack!).
        ClaimedTaskLease? lease = await sched.TryClaimForWorkerAsync("local-1", ct);
        Assert.NotNull(lease);
        Assert.Equal("local-1", lease.Worker.WorkerId);
    }

    [Fact]
    public async Task ReorderPendingUpscaleJobsForManga_InterleavesNaturallyWithoutDisruptingOtherManga()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        var (provider, scheduler, _) = await BuildHarnessAsync(database, ct);
        await using ServiceProvider _ = provider;
        using UnifiedTaskScheduler sched = scheduler;

        await using ApplicationDbContext seed = await database.CreateContextAsync(ct);
        var lib = new Library
        {
            Name = "L1",
            NotUpscaledLibraryPath = "/tmp/orig",
            UpscaledLibraryPath = "/tmp/up",
        };
        var profile = new UpscalerProfile
        {
            Name = "P1",
            ScalingFactor = ScaleFactor.TwoX,
            CompressionFormat = CompressionFormat.Png,
            Quality = 90,
        };
        var mangaA = new Manga { PrimaryTitle = "Manga A", Library = lib };
        var mangaB = new Manga { PrimaryTitle = "Manga B", Library = lib };
        var ch10 = new Chapter
        {
            FileName = "Chapter 10.cbz",
            RelativePath = "A/10.cbz",
            Manga = mangaA,
        };
        var chB = new Chapter
        {
            FileName = "Chapter 5.cbz",
            RelativePath = "B/5.cbz",
            Manga = mangaB,
        };
        var ch1 = new Chapter
        {
            FileName = "Chapter 1.cbz",
            RelativePath = "A/1.cbz",
            Manga = mangaA,
        };
        var ch2 = new Chapter
        {
            FileName = "Chapter 2.cbz",
            RelativePath = "A/2.cbz",
            Manga = mangaA,
        };
        seed.AddRange(lib, profile, mangaA, mangaB, ch10, chB, ch1, ch2);
        await seed.SaveChangesAsync(ct);

        PersistedTask t10 = await sched.EnqueueAsync(
            new UpscaleTask(ch10, profile),
            origin: "Ingest",
            cancellationToken: ct
        );
        PersistedTask tB = await sched.EnqueueAsync(
            new UpscaleTask(chB, profile),
            origin: "Ingest",
            cancellationToken: ct
        );
        PersistedTask t1 = await sched.EnqueueAsync(
            new UpscaleTask(ch1, profile),
            origin: "Ingest",
            cancellationToken: ct
        );
        PersistedTask t2 = await sched.EnqueueAsync(
            new UpscaleTask(ch2, profile),
            origin: "Ingest",
            cancellationToken: ct
        );

        await using (ApplicationDbContext setSlots = await database.CreateContextAsync(ct))
        {
            (await setSlots.PersistedTasks.SingleAsync(t => t.Id == t10.Id, ct)).Order = 10;
            (await setSlots.PersistedTasks.SingleAsync(t => t.Id == tB.Id, ct)).Order = 11;
            (await setSlots.PersistedTasks.SingleAsync(t => t.Id == t1.Id, ct)).Order = 12;
            (await setSlots.PersistedTasks.SingleAsync(t => t.Id == t2.Id, ct)).Order = 13;
            await setSlots.SaveChangesAsync(ct);
        }

        int changed = await sched.ReorderPendingUpscaleJobsForMangaAsync(mangaA.Id, ct);
        Assert.Equal(3, changed);

        await using ApplicationDbContext verify = await database.CreateContextAsync(ct);
        List<PersistedTask> rows = await verify
            .PersistedTasks.AsNoTracking()
            .OrderBy(t => t.Order)
            .ToListAsync(ct);

        Assert.Equal([t1.Id, tB.Id, t2.Id, t10.Id], rows.Select(r => r.Id).ToArray());
        Assert.Equal([10, 11, 12, 13], rows.Select(r => r.Order).ToArray());
    }

    [Fact]
    public async Task ReorderPendingUpscaleJobsForManga_PreservesMultiStepJobOrder()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        var (provider, scheduler, _) = await BuildHarnessAsync(database, ct);
        await using ServiceProvider _ = provider;
        using UnifiedTaskScheduler sched = scheduler;

        await using ApplicationDbContext seed = await database.CreateContextAsync(ct);
        var lib = new Library
        {
            Name = "L1",
            NotUpscaledLibraryPath = "/tmp/orig",
            UpscaledLibraryPath = "/tmp/up",
        };
        var profile = new UpscalerProfile
        {
            Name = "P1",
            ScalingFactor = ScaleFactor.TwoX,
            CompressionFormat = CompressionFormat.Png,
            Quality = 90,
        };
        var manga = new Manga { PrimaryTitle = "Manga A", Library = lib };
        var ch10 = new Chapter
        {
            FileName = "Chapter 10.cbz",
            RelativePath = "A/10.cbz",
            Manga = manga,
        };
        var ch2 = new Chapter
        {
            FileName = "Chapter 2.cbz",
            RelativePath = "A/2.cbz",
            Manga = manga,
        };
        var ch1 = new Chapter
        {
            FileName = "Chapter 1.cbz",
            RelativePath = "A/1.cbz",
            Manga = manga,
        };
        seed.AddRange(lib, profile, manga, ch10, ch2, ch1);
        await seed.SaveChangesAsync(ct);

        await sched.EnqueueUpscaleJobAsync(
            ch10.Id,
            profile.Id,
            origin: "Ingest",
            cancellationToken: ct
        );
        await sched.EnqueueUpscaleJobAsync(
            ch2.Id,
            profile.Id,
            origin: "Ingest",
            cancellationToken: ct
        );
        await sched.EnqueueUpscaleJobAsync(
            ch1.Id,
            profile.Id,
            origin: "Ingest",
            cancellationToken: ct
        );

        int changed = await sched.ReorderPendingUpscaleJobsForMangaAsync(manga.Id, ct);
        Assert.Equal(4, changed);

        await using ApplicationDbContext verify = await database.CreateContextAsync(ct);
        List<PersistedTask> rows = await verify
            .PersistedTasks.AsNoTracking()
            .OrderBy(t => t.Order)
            .ToListAsync(ct);

        Assert.Equal(
            [
                (ch1.Id, nameof(UpscalePagesTask)),
                (ch1.Id, nameof(FinalizeUpscaleTask)),
                (ch2.Id, nameof(UpscalePagesTask)),
                (ch2.Id, nameof(FinalizeUpscaleTask)),
                (ch10.Id, nameof(UpscalePagesTask)),
                (ch10.Id, nameof(FinalizeUpscaleTask)),
            ],
            rows.Select(r => (((IChapterTask)r.Data).ChapterId, r.TaskType)).ToArray()
        );
    }

    [Fact]
    public async Task PromoteTasksAsync_OrdersChaptersNaturallyAndPreservesNonChapterSlots()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        var (provider, scheduler, _) = await BuildHarnessAsync(database, ct);
        await using ServiceProvider _ = provider;
        using UnifiedTaskScheduler sched = scheduler;

        await using ApplicationDbContext seed = await database.CreateContextAsync(ct);
        var lib = new Library
        {
            Name = "L1",
            NotUpscaledLibraryPath = "/tmp/orig",
            UpscaledLibraryPath = "/tmp/up",
        };
        var profile = new UpscalerProfile
        {
            Name = "P1",
            ScalingFactor = ScaleFactor.TwoX,
            CompressionFormat = CompressionFormat.Png,
            Quality = 90,
        };
        var manga = new Manga { PrimaryTitle = "Manga A", Library = lib };
        var ch10 = new Chapter
        {
            FileName = "Chapter 10.cbz",
            RelativePath = "A/10.cbz",
            Manga = manga,
        };
        var ch2 = new Chapter
        {
            FileName = "Chapter 2.cbz",
            RelativePath = "A/2.cbz",
            Manga = manga,
        };
        var ch1 = new Chapter
        {
            FileName = "Chapter 1.cbz",
            RelativePath = "A/1.cbz",
            Manga = manga,
        };
        seed.AddRange(lib, profile, manga, ch10, ch2, ch1);
        await seed.SaveChangesAsync(ct);

        TaskJob job10 = await sched.EnqueueUpscaleJobAsync(
            ch10.Id,
            profile.Id,
            origin: "Ingest",
            cancellationToken: ct
        );
        PersistedTask nonChapter = await sched.EnqueueAsync(
            new LoggingTask { Message = "keep-slot" },
            origin: "Ingest",
            cancellationToken: ct
        );
        TaskJob job2 = await sched.EnqueueUpscaleJobAsync(
            ch2.Id,
            profile.Id,
            origin: "Ingest",
            cancellationToken: ct
        );
        TaskJob job1 = await sched.EnqueueUpscaleJobAsync(
            ch1.Id,
            profile.Id,
            origin: "Ingest",
            cancellationToken: ct
        );

        int[] promoteIds = job10
            .Tasks.Concat(job2.Tasks)
            .Concat(job1.Tasks)
            .Select(t => t.Id)
            .Append(nonChapter.Id)
            .ToArray();

        int promoted = await sched.PromoteTasksAsync(promoteIds, ct);
        Assert.Equal(7, promoted);

        await using ApplicationDbContext verify = await database.CreateContextAsync(ct);
        List<PersistedTask> rows = await verify
            .PersistedTasks.AsNoTracking()
            .OrderBy(t => t.Order)
            .ToListAsync(ct);

        Assert.All(rows, r => Assert.Equal(UnifiedTaskScheduler.PriorityRunNow, r.Priority));
        Assert.Equal(
            [
                nameof(UpscalePagesTask),
                nameof(FinalizeUpscaleTask),
                nameof(LoggingTask),
                nameof(UpscalePagesTask),
                nameof(FinalizeUpscaleTask),
                nameof(UpscalePagesTask),
                nameof(FinalizeUpscaleTask),
            ],
            rows.Select(r => r.TaskType).ToArray()
        );
        Assert.Equal(
            [ch1.Id, ch1.Id, ch2.Id, ch2.Id, ch10.Id, ch10.Id],
            rows.Where(r => r.Data is IChapterTask)
                .Select(r => ((IChapterTask)r.Data).ChapterId)
                .ToArray()
        );
    }

    [Fact]
    public async Task ReorderPendingUpscaleJobsForManga_DoesNotMixAcrossPriorityBands()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        var (provider, scheduler, _) = await BuildHarnessAsync(database, ct);
        await using ServiceProvider _ = provider;
        using UnifiedTaskScheduler sched = scheduler;

        await using ApplicationDbContext seed = await database.CreateContextAsync(ct);
        var lib = new Library
        {
            Name = "L1",
            NotUpscaledLibraryPath = "/tmp/orig",
            UpscaledLibraryPath = "/tmp/up",
        };
        var profile = new UpscalerProfile
        {
            Name = "P1",
            ScalingFactor = ScaleFactor.TwoX,
            CompressionFormat = CompressionFormat.Png,
            Quality = 90,
        };
        var manga = new Manga { PrimaryTitle = "Manga A", Library = lib };
        var ch10 = new Chapter
        {
            FileName = "Chapter 10.cbz",
            RelativePath = "A/10.cbz",
            Manga = manga,
        };
        var ch2 = new Chapter
        {
            FileName = "Chapter 2.cbz",
            RelativePath = "A/2.cbz",
            Manga = manga,
        };
        var ch1 = new Chapter
        {
            FileName = "Chapter 1.cbz",
            RelativePath = "A/1.cbz",
            Manga = manga,
        };
        seed.AddRange(lib, profile, manga, ch10, ch2, ch1);
        await seed.SaveChangesAsync(ct);

        TaskJob job10 = await sched.EnqueueUpscaleJobAsync(
            ch10.Id,
            profile.Id,
            origin: "Ingest",
            cancellationToken: ct
        );
        await sched.PromoteTasksAsync(job10.Tasks.Select(t => t.Id).ToArray(), ct);

        await sched.EnqueueUpscaleJobAsync(
            ch2.Id,
            profile.Id,
            origin: "Ingest",
            cancellationToken: ct
        );
        await sched.EnqueueUpscaleJobAsync(
            ch1.Id,
            profile.Id,
            origin: "Ingest",
            cancellationToken: ct
        );

        await sched.ReorderPendingUpscaleJobsForMangaAsync(manga.Id, ct);

        await using ApplicationDbContext verify = await database.CreateContextAsync(ct);
        List<PersistedTask> rows = await verify
            .PersistedTasks.AsNoTracking()
            .OrderByDescending(t => t.Priority)
            .ThenBy(t => t.Order)
            .ToListAsync(ct);

        Assert.Equal(
            [
                (ch10.Id, UnifiedTaskScheduler.PriorityRunNow, nameof(UpscalePagesTask)),
                (ch10.Id, UnifiedTaskScheduler.PriorityRunNow, nameof(FinalizeUpscaleTask)),
                (ch1.Id, UnifiedTaskScheduler.PriorityNormal, nameof(UpscalePagesTask)),
                (ch1.Id, UnifiedTaskScheduler.PriorityNormal, nameof(FinalizeUpscaleTask)),
                (ch2.Id, UnifiedTaskScheduler.PriorityNormal, nameof(UpscalePagesTask)),
                (ch2.Id, UnifiedTaskScheduler.PriorityNormal, nameof(FinalizeUpscaleTask)),
            ],
            rows.Select(r => (((IChapterTask)r.Data).ChapterId, r.Priority, r.TaskType)).ToArray()
        );
    }

    [Fact]
    public async Task ReorderPendingUpscaleJobsForManga_SkipsPartiallyPromotedJobs()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        var (provider, scheduler, _) = await BuildHarnessAsync(database, ct);
        await using ServiceProvider _ = provider;
        using UnifiedTaskScheduler sched = scheduler;

        await using ApplicationDbContext seed = await database.CreateContextAsync(ct);
        var lib = new Library
        {
            Name = "L1",
            NotUpscaledLibraryPath = "/tmp/orig",
            UpscaledLibraryPath = "/tmp/up",
        };
        var profile = new UpscalerProfile
        {
            Name = "P1",
            ScalingFactor = ScaleFactor.TwoX,
            CompressionFormat = CompressionFormat.Png,
            Quality = 90,
        };
        var manga = new Manga { PrimaryTitle = "Manga A", Library = lib };
        var ch10 = new Chapter
        {
            FileName = "Chapter 10.cbz",
            RelativePath = "A/10.cbz",
            Manga = manga,
        };
        var ch2 = new Chapter
        {
            FileName = "Chapter 2.cbz",
            RelativePath = "A/2.cbz",
            Manga = manga,
        };
        seed.AddRange(lib, profile, manga, ch10, ch2);
        await seed.SaveChangesAsync(ct);

        TaskJob job10 = await sched.EnqueueUpscaleJobAsync(
            ch10.Id,
            profile.Id,
            origin: "Ingest",
            cancellationToken: ct
        );
        PersistedTask ch10First = job10.Tasks.OrderBy(t => t.Order).First();
        PersistedTask ch10Second = job10.Tasks.OrderBy(t => t.Order).Last();
        await sched.MoveToFrontAsync(ch10First, ct);

        await sched.EnqueueUpscaleJobAsync(
            ch2.Id,
            profile.Id,
            origin: "Ingest",
            cancellationToken: ct
        );

        int changed = await sched.ReorderPendingUpscaleJobsForMangaAsync(manga.Id, ct);
        Assert.Equal(0, changed);

        await using ApplicationDbContext verify = await database.CreateContextAsync(ct);
        PersistedTask reloadedSecond = await verify
            .PersistedTasks.AsNoTracking()
            .SingleAsync(t => t.Id == ch10Second.Id, ct);
        Assert.Equal(ch10Second.Order, reloadedSecond.Order);
    }

    [Fact]
    public async Task RepointPendingUpscalerProfileAsync_UpdatesPendingJobsAndSkipsJobsWithStartedProfileSteps()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        (ServiceProvider provider, UnifiedTaskScheduler sched, _) = await BuildHarnessAsync(
            database,
            ct
        );
        await using ServiceProvider providerDispose = provider;

        const int oldProfileId = 10;
        const int newProfileId = 20;
        const int otherProfileId = 99;

        int pendingUpscaleId;
        int pendingFinalizeId;
        int startedUpscaleId;
        int startedFinalizeId;
        int afterSplitUpscaleId;
        int afterSplitFinalizeId;
        int repairUpscaleId;
        int repairCommitId;
        int otherProfileTaskId;

        await using (ApplicationDbContext seed = await database.CreateContextAsync(ct))
        {
            var pendingJob = new TaskJob { Kind = "Upscale" };
            var pendingUpscale = new PersistedTask
            {
                Job = pendingJob,
                TaskType = nameof(UpscalePagesTask),
                Status = PersistedTaskStatus.Pending,
                Data = new UpscalePagesTask(1, oldProfileId),
            };
            var pendingFinalize = new PersistedTask
            {
                Job = pendingJob,
                TaskType = nameof(FinalizeUpscaleTask),
                Status = PersistedTaskStatus.Pending,
                Data = new FinalizeUpscaleTask(1, oldProfileId),
            };

            var startedJob = new TaskJob { Kind = "Upscale" };
            var startedUpscale = new PersistedTask
            {
                Job = startedJob,
                TaskType = nameof(UpscalePagesTask),
                Status = PersistedTaskStatus.Processing,
                Data = new UpscalePagesTask(2, oldProfileId),
            };
            var startedFinalize = new PersistedTask
            {
                Job = startedJob,
                TaskType = nameof(FinalizeUpscaleTask),
                Status = PersistedTaskStatus.Pending,
                Data = new FinalizeUpscaleTask(2, oldProfileId),
            };

            // Non-profile upstream step (ApplySplits) already completed: upscale hasn't run yet.
            var afterSplitJob = new TaskJob { Kind = "Upscale" };
            var completedSplit = new PersistedTask
            {
                Job = afterSplitJob,
                TaskType = nameof(ApplySplitsTask),
                Status = PersistedTaskStatus.Completed,
                Data = new ApplySplitsTask(),
            };
            var afterSplitUpscale = new PersistedTask
            {
                Job = afterSplitJob,
                TaskType = nameof(UpscalePagesTask),
                Status = PersistedTaskStatus.Pending,
                Data = new UpscalePagesTask(3, oldProfileId),
            };
            var afterSplitFinalize = new PersistedTask
            {
                Job = afterSplitJob,
                TaskType = nameof(FinalizeUpscaleTask),
                Status = PersistedTaskStatus.Pending,
                Data = new FinalizeUpscaleTask(3, oldProfileId),
            };

            // 3-step repair chain where PrepareRepair already completed: CommitRepair must stay on
            // oldProfileId even though its immediate parent (UpscalePages) is still Pending.
            var repairJob = new TaskJob { Kind = "RepairUpscale" };
            var completedPrepare = new PersistedTask
            {
                Job = repairJob,
                TaskType = nameof(PrepareRepairTask),
                Status = PersistedTaskStatus.Completed,
                Data = new PrepareRepairTask(4, oldProfileId),
            };
            var repairUpscale = new PersistedTask
            {
                Job = repairJob,
                TaskType = nameof(UpscalePagesTask),
                Status = PersistedTaskStatus.Pending,
                Data = new UpscalePagesTask(4, oldProfileId, isRepair: true),
            };
            var repairCommit = new PersistedTask
            {
                Job = repairJob,
                TaskType = nameof(CommitRepairTask),
                Status = PersistedTaskStatus.Pending,
                Data = new CommitRepairTask(4, oldProfileId),
            };

            var otherJob = new TaskJob { Kind = "Upscale" };
            var otherProfileTask = new PersistedTask
            {
                Job = otherJob,
                TaskType = nameof(UpscaleTask),
                Status = PersistedTaskStatus.Pending,
                Data = new UpscaleTask { ChapterId = 5, UpscalerProfileId = otherProfileId },
            };

            seed.AddRange(
                pendingUpscale,
                pendingFinalize,
                startedUpscale,
                startedFinalize,
                completedSplit,
                afterSplitUpscale,
                afterSplitFinalize,
                completedPrepare,
                repairUpscale,
                repairCommit,
                otherProfileTask
            );
            await seed.SaveChangesAsync(ct);

            pendingUpscaleId = pendingUpscale.Id;
            pendingFinalizeId = pendingFinalize.Id;
            startedUpscaleId = startedUpscale.Id;
            startedFinalizeId = startedFinalize.Id;
            afterSplitUpscaleId = afterSplitUpscale.Id;
            afterSplitFinalizeId = afterSplitFinalize.Id;
            repairUpscaleId = repairUpscale.Id;
            repairCommitId = repairCommit.Id;
            otherProfileTaskId = otherProfileTask.Id;
        }

        await using (ApplicationDbContext editDb = await database.CreateContextAsync(ct))
        {
            using IDisposable gate = await sched.AcquireClaimGateAsync(ct);
            IReadOnlyList<PersistedTask> updated = await sched.RepointPendingUpscalerProfileAsync(
                editDb,
                oldProfileId,
                newProfileId,
                ct
            );
            await editDb.SaveChangesAsync(ct);
            Assert.Equal(4, updated.Count);
        }

        await using ApplicationDbContext verify = await database.CreateContextAsync(ct);
        Dictionary<int, PersistedTask> rows = await verify
            .PersistedTasks.AsNoTracking()
            .ToDictionaryAsync(t => t.Id, ct);

        Assert.Equal(
            newProfileId,
            ((UpscalePagesTask)rows[pendingUpscaleId].Data).UpscalerProfileId
        );
        Assert.Equal(
            newProfileId,
            ((FinalizeUpscaleTask)rows[pendingFinalizeId].Data).UpscalerProfileId
        );
        Assert.Equal(
            oldProfileId,
            ((UpscalePagesTask)rows[startedUpscaleId].Data).UpscalerProfileId
        );
        Assert.Equal(
            oldProfileId,
            ((FinalizeUpscaleTask)rows[startedFinalizeId].Data).UpscalerProfileId
        );
        Assert.Equal(
            newProfileId,
            ((UpscalePagesTask)rows[afterSplitUpscaleId].Data).UpscalerProfileId
        );
        Assert.Equal(
            newProfileId,
            ((FinalizeUpscaleTask)rows[afterSplitFinalizeId].Data).UpscalerProfileId
        );
        Assert.Equal(
            oldProfileId,
            ((UpscalePagesTask)rows[repairUpscaleId].Data).UpscalerProfileId
        );
        Assert.Equal(oldProfileId, ((CommitRepairTask)rows[repairCommitId].Data).UpscalerProfileId);
        Assert.Equal(
            otherProfileId,
            ((UpscaleTask)rows[otherProfileTaskId].Data).UpscalerProfileId
        );
    }

    [Fact]
    public async Task RemoveTasksAsync_RemovingLastTasksOfJob_DeletesEmptyTaskJob()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        (ServiceProvider provider, UnifiedTaskScheduler sched, _) = await BuildHarnessAsync(
            database,
            ct
        );
        await using ServiceProvider providerDispose = provider;

        TaskJob job = await sched.EnqueueUpscaleJobAsync(
            chapterId: 123,
            upscalerProfileId: 1,
            updateIfProfileNew: false,
            friendlyEntryName: "Ghost Job Regression",
            cancellationToken: ct
        );
        List<PersistedTask> tasks = job.Tasks.ToList();

        // Removing all tasks via the relational ExecuteDeleteAsync path must NOT leave an empty
        // ghost TaskJob behind via EF Core change-tracker relationship fix-up.
        await sched.RemoveTasksAsync(tasks, ct);

        await using ApplicationDbContext verify = await database.CreateContextAsync(ct);
        Assert.False(await verify.PersistedTasks.AnyAsync(t => t.JobId == job.Id, ct));
        Assert.False(await verify.TaskJobs.AnyAsync(j => j.Id == job.Id, ct));
    }

    [Fact]
    public async Task CancelJobAsync_EmptyGhostJob_DeletesJob()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        (ServiceProvider provider, UnifiedTaskScheduler sched, _) = await BuildHarnessAsync(
            database,
            ct
        );
        await using ServiceProvider providerDispose = provider;

        int ghostJobId;
        await using (ApplicationDbContext seed = await database.CreateContextAsync(ct))
        {
            var ghost = new TaskJob
            {
                Kind = "Upscale",
                Status = TaskJobStatus.Pending,
                Origin = "Ingest",
                StagingKey = "job-ghost",
            };
            seed.TaskJobs.Add(ghost);
            await seed.SaveChangesAsync(ct);
            ghostJobId = ghost.Id;
        }

        await sched.CancelJobAsync(ghostJobId, ct);

        await using ApplicationDbContext verify = await database.CreateContextAsync(ct);
        Assert.False(await verify.TaskJobs.AnyAsync(j => j.Id == ghostJobId, ct));
    }

    [Fact]
    public async Task ReconcileStartupAsync_PrunesEmptyGhostJobs()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        (ServiceProvider provider, UnifiedTaskScheduler sched, _) = await BuildHarnessAsync(
            database,
            ct
        );
        await using ServiceProvider providerDispose = provider;

        TaskJob realJob = await sched.EnqueueUpscaleJobAsync(
            chapterId: 456,
            upscalerProfileId: 1,
            updateIfProfileNew: false,
            friendlyEntryName: "Real Job",
            cancellationToken: ct
        );
        int ghostPendingId;
        int ghostCompletedId;
        await using (ApplicationDbContext seed = await database.CreateContextAsync(ct))
        {
            var ghostPending = new TaskJob
            {
                Kind = "Upscale",
                Status = TaskJobStatus.Pending,
                Origin = "Ingest",
                StagingKey = "job-ghost-p",
            };
            var ghostCompleted = new TaskJob
            {
                Kind = "Upscale",
                Status = TaskJobStatus.Completed,
                Origin = "Ingest",
                StagingKey = "job-ghost-c",
            };
            seed.TaskJobs.AddRange(ghostPending, ghostCompleted);
            await seed.SaveChangesAsync(ct);
            ghostPendingId = ghostPending.Id;
            ghostCompletedId = ghostCompleted.Id;
        }

        var notifiedEvictions = new List<int>();
        sched.JobChanged += job =>
        {
            if (job.Status == TaskJobStatus.Canceled)
            {
                notifiedEvictions.Add(job.Id);
            }

            return Task.CompletedTask;
        };

        await sched.ReconcileStartupAsync(ct);

        await using ApplicationDbContext verify = await database.CreateContextAsync(ct);
        Assert.True(await verify.TaskJobs.AnyAsync(j => j.Id == realJob.Id, ct));
        Assert.False(await verify.TaskJobs.AnyAsync(j => j.Id == ghostPendingId, ct));
        Assert.False(await verify.TaskJobs.AnyAsync(j => j.Id == ghostCompletedId, ct));
        Assert.Contains(ghostPendingId, notifiedEvictions);
        Assert.Contains(ghostCompletedId, notifiedEvictions);
    }

    [Fact]
    public async Task CancelJobAsync_MissingJobId_StillNotifiesCanceledToEvictStaleUiCard()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        (ServiceProvider provider, UnifiedTaskScheduler sched, _) = await BuildHarnessAsync(
            database,
            ct
        );
        await using ServiceProvider providerDispose = provider;

        var evictedIds = new List<int>();
        sched.JobChanged += job =>
        {
            if (job.Status == TaskJobStatus.Canceled)
            {
                evictedIds.Add(job.Id);
            }

            return Task.CompletedTask;
        };

        await sched.CancelJobAsync(999999, ct);

        Assert.Contains(999999, evictedIds);
    }

    [Fact]
    public async Task NotifyExternalTaskChangedAsync_TerminalStatuses_EvictFromActiveTasksSnapshot()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        (ServiceProvider provider, UnifiedTaskScheduler sched, _) = await BuildHarnessAsync(
            database,
            ct
        );
        await using ServiceProvider providerDispose = provider;

        var task = new PersistedTask
        {
            Id = 5001,
            TaskType = nameof(LoggingTask),
            Status = PersistedTaskStatus.Pending,
            Data = new LoggingTask { Message = "work" },
        };

        await sched.NotifyExternalTaskChangedAsync(task);
        Assert.Contains(sched.GetActiveTasksSnapshot(), t => t.Id == 5001);

        task.Status = PersistedTaskStatus.Failed;
        await sched.NotifyExternalTaskChangedAsync(task);
        Assert.Contains(sched.GetActiveTasksSnapshot(), t => t.Id == 5001);

        foreach (
            PersistedTaskStatus terminal in new[]
            {
                PersistedTaskStatus.Completed,
                PersistedTaskStatus.Canceled,
                PersistedTaskStatus.Skipped,
            }
        )
        {
            task.Status = PersistedTaskStatus.Pending;
            await sched.NotifyExternalTaskChangedAsync(task);
            Assert.Contains(sched.GetActiveTasksSnapshot(), t => t.Id == 5001);

            task.Status = terminal;
            await sched.NotifyExternalTaskChangedAsync(task);
            Assert.DoesNotContain(sched.GetActiveTasksSnapshot(), t => t.Id == 5001);
        }
    }

    [Fact]
    public async Task EnsureStartupReconciledAsync_ConcurrentCallsAndEnqueue_PreserveLiveTasks()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        (ServiceProvider provider, UnifiedTaskScheduler sched, _) = await BuildHarnessAsync(
            database,
            ct
        );
        await using ServiceProvider providerDispose = provider;

        TaskJob enqueued = null!;
        await Task.WhenAll(
            sched.EnsureStartupReconciledAsync(ct),
            sched.EnsureStartupReconciledAsync(ct),
            Task.Run(
                async () =>
                {
                    enqueued = await sched.EnqueueUpscaleJobAsync(
                        chapterId: 321,
                        upscalerProfileId: 1,
                        updateIfProfileNew: false,
                        friendlyEntryName: "Concurrent Enqueue",
                        cancellationToken: ct
                    );
                },
                ct
            )
        );

        Assert.Contains(sched.GetActiveJobsSnapshot(), j => j.Id == enqueued.Id);
        foreach (PersistedTask step in enqueued.Tasks)
        {
            Assert.Contains(sched.GetActiveTasksSnapshot(), t => t.Id == step.Id);
        }
    }
}
