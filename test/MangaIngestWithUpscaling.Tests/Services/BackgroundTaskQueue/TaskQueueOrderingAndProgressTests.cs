using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks.WorkflowSteps;
using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace MangaIngestWithUpscaling.Tests.Services.BackgroundTaskQueue;

/// <summary>
///     Regression tests for the shared queue ordering (<see cref="TaskQueueOrdering" />) and for
///     live progress surviving into the job snapshots the /tasks page renders.
/// </summary>
public class TaskQueueOrderingAndProgressTests
{
    /// <summary>Gates the progress-publishing handler so the test controls when it finishes.</summary>
    private sealed class ProgressSignal
    {
        public TaskCompletionSource Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>
    ///     Mirrors a real local handler: publishes progress on the live payload, then blocks
    ///     until the test releases it, so the heartbeat window spans observable progress.
    /// </summary>
    private sealed class ProgressPublishingHandler(ProgressSignal signal)
        : ITaskHandler<LoggingTask>
    {
        public async Task<TaskOutcome> ExecuteAsync(
            LoggingTask payload,
            TaskExecutionScope context,
            CancellationToken cancellationToken
        )
        {
            payload.Progress.Total = 10;
            payload.Progress.Current = 4;
            payload.Progress.Phase = "LocalWork";
            signal.Started.TrySetResult();
            await signal.Release.Task.WaitAsync(cancellationToken);
            return TaskOutcome.Completed();
        }
    }

    private static async Task<(
        ServiceProvider Provider,
        UnifiedTaskScheduler Scheduler,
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
        return (provider, scheduler, b => bytes = b);
    }

    private static PersistedTask Step(
        int id,
        int order,
        int priority,
        SpoolRole spoolRole = SpoolRole.None,
        string? groupKey = null,
        int sortOrder = 0
    ) =>
        new()
        {
            Id = id,
            Order = order,
            Priority = priority,
            SpoolRole = spoolRole,
            GroupKey = groupKey,
            SortOrder = sortOrder,
            Status = PersistedTaskStatus.Pending,
            TaskType = nameof(LoggingTask),
            Data = new LoggingTask { Message = $"step-{id}" },
        };

    private static TaskJob Job(int id, string origin, params PersistedTask[] steps) =>
        new()
        {
            Id = id,
            Kind = "Upscale",
            Origin = origin,
            Status = TaskJobStatus.Pending,
            Tasks = steps.ToList(),
        };

    [Fact]
    public async Task ClaimAndHeartbeat_JobSnapshotStepSharesLiveProgress()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        var (provider, scheduler, _) = await BuildHarnessAsync(database, ct);
        await using ServiceProvider _ = provider;
        using UnifiedTaskScheduler sched = scheduler;

        sched.RegisterWorker(
            new WorkerRegistration
            {
                WorkerId = "local-io-test",
                GroupId = "io-test",
                Kind = WorkerKind.Local,
                Capabilities = new HashSet<string> { TaskCapabilities.LocalIo },
            }
        );

        TaskJob job = await sched.EnqueueJobAsync(
            "Upscale",
            "Test",
            [new NewTaskSpec(new LoggingTask { Message = "progress" })],
            cancellationToken: ct
        );

        ClaimedTaskLease? lease = await sched.TryClaimForWorkerAsync("local-io-test", ct);
        Assert.NotNull(lease);
        Assert.True(
            sched.Heartbeat(lease.Task.Id, total: 10, current: 4, phase: "Working"),
            "heartbeat on the claimed lease must be accepted"
        );

        // Before the fix the job snapshot deserialized a fresh BaseTask, so the step carried
        // Total=0/no phase and was a different instance than the executing lease's Data.
        TaskJob snapshot = Assert.Single(sched.GetActiveJobsSnapshot(), j => j.Id == job.Id);
        PersistedTask step = Assert.Single(snapshot.Tasks, t => t.Id == lease.Task.Id);
        Assert.Same(lease.Task.Data, step.Data);
        Assert.Equal(10, step.Data.Progress.Total);
        Assert.Equal(4, step.Data.Progress.Current);
        Assert.Equal("Working", step.Data.Progress.Phase);

        // A second heartbeat without a total must be visible through the same snapshot: only
        // true if the snapshot aliases the live Data instance rather than copying values.
        Assert.True(sched.Heartbeat(lease.Task.Id, current: 7));
        snapshot = Assert.Single(sched.GetActiveJobsSnapshot(), j => j.Id == job.Id);
        step = Assert.Single(snapshot.Tasks, t => t.Id == lease.Task.Id);
        Assert.Equal(7, step.Data.Progress.Current);

        Assert.Contains(sched.GetActiveTasksSnapshot(), t =>
            t.Id == lease.Task.Id && ReferenceEquals(t.Data, lease.Task.Data)
        );
    }

    [Fact]
    public async Task LocalWorkerHost_ProgressChangesAreHeartbeatedIntoJobSnapshot()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        await using (await database.CreateContextAsync(ct)) { }

        var services = new ServiceCollection();
        services.AddDbContext<ApplicationDbContext>(options => database.Configure(options));
        ProgressSignal signal = new();
        services.AddSingleton(signal);
        ServiceProvider provider = services.BuildServiceProvider();
        await using ServiceProvider _ = provider;

        TaskHandlerRegistry handlers = new();
        handlers.Register<LoggingTask, ProgressPublishingHandler>();
        UnifiedTaskScheduler scheduler = new(
            provider.GetRequiredService<IServiceScopeFactory>(),
            new TaskDefinitionCatalog(),
            handlers,
            new SpoolAdmissionController(() => 0, () => 1000),
            NullLogger<UnifiedTaskScheduler>.Instance
        );
        // RemoteOnly so the host registers IO workers only; the LoggingTask is LocalIo anyway.
        LocalWorkerHost host = new(
            scheduler,
            provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new UpscalerConfig { RemoteOnly = true }),
            NullLogger<LocalWorkerHost>.Instance
        );

        TaskCompletionSource<string?> progressObserved = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        TaskCompletionSource completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        scheduler.TaskChanged += t =>
        {
            if (
                t.Data is LoggingTask
                && t.Data.Progress.Total == 10
                && t.Data.Progress.Current == 4
            )
            {
                progressObserved.TrySetResult(t.Data.Progress.Phase);
            }

            if (t.Status == PersistedTaskStatus.Completed && t.Data is LoggingTask)
            {
                completed.TrySetResult();
            }

            return Task.CompletedTask;
        };

        await host.StartAsync(ct);
        try
        {
            TaskJob job = await scheduler.EnqueueJobAsync(
                "Upscale",
                "Test",
                [new NewTaskSpec(new LoggingTask { Message = "local-progress" })],
                cancellationToken: ct
            );

            // Only LocalWorkerHost's own throttled heartbeat loop calls Heartbeat for local
            // leases, so this notification proves the in-memory progress reached TaskChanged.
            string? phase = await progressObserved.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.Equal("LocalWork", phase);

            TaskJob snapshot = Assert.Single(scheduler.GetActiveJobsSnapshot(), j =>
                j.Id == job.Id
            );
            PersistedTask step = Assert.Single(snapshot.Tasks);
            Assert.Equal(PersistedTaskStatus.Processing, step.Status);
            Assert.Equal(10, step.Data.Progress.Total);
            Assert.Equal(4, step.Data.Progress.Current);
            Assert.Equal("LocalWork", step.Data.Progress.Phase);
        }
        finally
        {
            // Release before stopping so the in-flight lease completes instead of being
            // cancelled by shutdown, and cleanup runs even when an assertion above failed.
            signal.Release.TrySetResult();
            await completed.Task.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
            await host.StopAsync(CancellationToken.None);
            host.Dispose();
            scheduler.Dispose();
        }
    }

    [Fact]
    public async Task PromoteSibling_PreservesProcessingStepLiveProgress()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        var (provider, scheduler, _) = await BuildHarnessAsync(database, ct);
        await using ServiceProvider _ = provider;
        using UnifiedTaskScheduler sched = scheduler;

        sched.RegisterWorker(
            new WorkerRegistration
            {
                WorkerId = "local-io-test",
                GroupId = "io-test",
                Kind = WorkerKind.Local,
                Capabilities = new HashSet<string> { TaskCapabilities.LocalIo },
            }
        );

        TaskJob job = await sched.EnqueueJobAsync(
            "Upscale",
            "Test",
            [
                new NewTaskSpec(new LoggingTask { Message = "p" }),
                new NewTaskSpec(new LoggingTask { Message = "q" }),
            ],
            cancellationToken: ct
        );

        ClaimedTaskLease? lease = await sched.TryClaimForWorkerAsync("local-io-test", ct);
        Assert.NotNull(lease);
        Assert.True(
            sched.Heartbeat(lease.Task.Id, total: 10, current: 4, phase: "Working"),
            "heartbeat on the claimed lease must be accepted"
        );

        PersistedTask sibling = job.Tasks.Single(t => t.Id != lease.Task.Id);
        await sched.MoveToFrontAsync(sibling, ct);

        // The ordering refresh merges only Priority/Order/NotBeforeUtc into the job snapshot;
        // the Processing step must keep its live status and grafted Data with real progress.
        TaskJob snapshot = Assert.Single(sched.GetActiveJobsSnapshot(), j => j.Id == job.Id);
        PersistedTask processingStep = Assert.Single(snapshot.Tasks, t => t.Id == lease.Task.Id);
        Assert.Equal(PersistedTaskStatus.Processing, processingStep.Status);
        Assert.Same(lease.Task.Data, processingStep.Data);
        Assert.Equal(10, processingStep.Data.Progress.Total);
        Assert.Equal(4, processingStep.Data.Progress.Current);
        Assert.Equal("Working", processingStep.Data.Progress.Phase);

        PersistedTask promotedStep = Assert.Single(snapshot.Tasks, t => t.Id == sibling.Id);
        Assert.Equal(UnifiedTaskScheduler.PriorityRunNow, promotedStep.Priority);
        Assert.True(promotedStep.Order < processingStep.Order);
    }

    [Fact]
    public void TaskQueueOrdering_GetJobKeyUsesFirstPendingStepKey_NotSynthesizedMaxPriorityMinOrder()
    {
        // Job A: a normal first step (Id 1, Order 1, Priority 0) and a promoted second step
        // (Id 2, Order 5, Priority 100). Job B: a promoted first step (Id 3, Order 3, Priority
        // 100) and a normal second step. The old UI synthesized max-priority/min-order across
        // steps, putting A first; the job key must instead be A2's real key so B sorts before A.
        TaskJob jobA = Job(
            1,
            "Watcher",
            Step(1, order: 1, priority: 0),
            Step(2, order: 5, priority: TaskQueueOrdering.PriorityRunNow)
        );
        TaskJob jobB = Job(
            2,
            "Watcher",
            Step(3, order: 3, priority: TaskQueueOrdering.PriorityRunNow),
            Step(4, order: 4, priority: 0)
        );

        TaskQueueOrderKey keyA = TaskQueueOrdering.GetJobKey(jobA, boostConsumers: false);
        TaskQueueOrderKey keyB = TaskQueueOrdering.GetJobKey(jobB, boostConsumers: false);

        Assert.Equal(TaskQueueOrdering.PriorityRunNow, keyA.EffectivePriority);
        Assert.Equal(5, keyA.Order);
        Assert.Equal(2, keyA.TaskId);
        Assert.True(
            TaskQueueOrdering.Compare(keyB, keyA) < 0,
            "job B (promoted step at Order 3) must sort before job A (promoted step at Order 5)"
        );
    }

    [Fact]
    public void TaskQueueOrdering_GetJobKey_JobWithoutPendingStep_FallsBackAfterNormalPending()
    {
        TaskJob empty = Job(3, "Watcher");
        TaskJob allDone = Job(
            4,
            "Watcher",
            new PersistedTask
            {
                Id = 9,
                Order = 1,
                Status = PersistedTaskStatus.Processing,
                TaskType = nameof(LoggingTask),
                Data = new LoggingTask { Message = "running" },
            }
        );

        TaskQueueOrderKey emptyKey = TaskQueueOrdering.GetJobKey(empty, boostConsumers: false);
        TaskQueueOrderKey doneKey = TaskQueueOrdering.GetJobKey(allDone, boostConsumers: false);
        TaskQueueOrderKey normalKey = TaskQueueOrdering.GetJobKey(
            Job(5, "Watcher", Step(10, order: 1, priority: 0)),
            boostConsumers: false
        );

        Assert.Equal(int.MinValue, emptyKey.EffectivePriority);
        Assert.False(emptyKey.IsManualOrigin);
        Assert.Equal(int.MaxValue, emptyKey.Order);
        Assert.Equal(4, doneKey.TaskId);
        Assert.True(TaskQueueOrdering.Compare(normalKey, emptyKey) < 0);
        Assert.True(TaskQueueOrdering.Compare(normalKey, doneKey) < 0);

        // The fallback must sort strictly last: even a maintenance-priority manual-origin
        // pending task outranks a job without any pending step.
        TaskQueueOrderKey maintenanceManualKey = TaskQueueOrdering.GetJobKey(
            Job(6, "Manual", Step(11, order: 1, priority: TaskQueueOrdering.PriorityMaintenance)),
            boostConsumers: false
        );
        Assert.True(TaskQueueOrdering.Compare(maintenanceManualKey, emptyKey) < 0);
        Assert.True(TaskQueueOrdering.Compare(maintenanceManualKey, doneKey) < 0);
    }

    [Fact]
    public void CloneJobSnapshot_SkipsDataGraftForNonProcessingSteps()
    {
        // _trackedTasks holds shallow clones whose Status is not refreshed when lease.Task.Status
        // is mutated in place, so a live row can still read Processing after the step moved on;
        // the graft must require Processing on both sides.
        LoggingTask snapshotPayload1 = new() { Message = "snapshot" };
        LoggingTask snapshotPayload2 = new() { Message = "snapshot" };
        LoggingTask snapshotPayload3 = new() { Message = "snapshot" };
        TaskJob job = Job(
            1,
            "Watcher",
            new PersistedTask
            {
                Id = 101,
                Status = PersistedTaskStatus.Pending,
                TaskType = nameof(LoggingTask),
                Data = snapshotPayload1,
            },
            new PersistedTask
            {
                Id = 102,
                Status = PersistedTaskStatus.Processing,
                TaskType = nameof(LoggingTask),
                Data = snapshotPayload2,
            },
            new PersistedTask
            {
                Id = 103,
                Status = PersistedTaskStatus.Processing,
                TaskType = nameof(LoggingTask),
                Data = snapshotPayload3,
            }
        );

        LoggingTask livePayload1 = new() { Message = "live" };
        LoggingTask livePayload2 = new() { Message = "live" };
        LoggingTask livePayload3 = new() { Message = "live" };
        Dictionary<int, PersistedTask> live = new()
        {
            [101] = new PersistedTask
            {
                Id = 101,
                Status = PersistedTaskStatus.Processing,
                TaskType = nameof(LoggingTask),
                Data = livePayload1,
            },
            [102] = new PersistedTask
            {
                Id = 102,
                Status = PersistedTaskStatus.Processing,
                TaskType = nameof(LoggingTask),
                Data = livePayload2,
            },
            [103] = new PersistedTask
            {
                Id = 103,
                Status = PersistedTaskStatus.Pending,
                TaskType = nameof(LoggingTask),
                Data = livePayload3,
            },
        };

        TaskJob clone = UnifiedTaskScheduler.CloneJobSnapshot(job, live);

        PersistedTask clonedPending = Assert.Single(clone.Tasks, t => t.Id == 101);
        PersistedTask clonedProcessing = Assert.Single(clone.Tasks, t => t.Id == 102);
        PersistedTask clonedStaleProcessing = Assert.Single(clone.Tasks, t => t.Id == 103);
        Assert.NotSame(livePayload1, clonedPending.Data);
        Assert.Same(snapshotPayload1, clonedPending.Data);
        Assert.Same(livePayload2, clonedProcessing.Data);

        // Snapshot side Processing but live side already moved on: the live instance is not
        // Processing, so grafting must be skipped and the snapshot payload kept.
        Assert.Same(snapshotPayload3, clonedStaleProcessing.Data);
        Assert.NotSame(livePayload3, clonedStaleProcessing.Data);
    }

    [Fact]
    public void TaskQueueOrdering_Compare_PriorityThenManualOriginThenOrderThenId()
    {
        TaskQueueOrderKey lowPrio = new(TaskQueueOrdering.PriorityNormal, false, null, 0, 1, 1);
        TaskQueueOrderKey highPrio = new(TaskQueueOrdering.PriorityRunNow, false, null, 0, 99, 99);
        Assert.True(TaskQueueOrdering.Compare(highPrio, lowPrio) < 0);
        Assert.True(TaskQueueOrdering.Compare(lowPrio, highPrio) > 0);

        // Equal priority: manual origin sorts before watcher origin regardless of Order/Id.
        TaskQueueOrderKey manual = new(TaskQueueOrdering.PriorityNormal, true, null, 0, 99, 99);
        TaskQueueOrderKey watcher = new(TaskQueueOrdering.PriorityNormal, false, null, 0, 1, 1);
        Assert.True(TaskQueueOrdering.Compare(manual, watcher) < 0);
        Assert.True(TaskQueueOrdering.Compare(watcher, manual) > 0);

        // Order then Id tie-break at equal priority and origin class.
        TaskQueueOrderKey early = new(TaskQueueOrdering.PriorityNormal, false, null, 0, 1, 7);
        TaskQueueOrderKey late = new(TaskQueueOrdering.PriorityNormal, false, null, 0, 2, 0);
        TaskQueueOrderKey sameOrderLowerId = new(
            TaskQueueOrdering.PriorityNormal,
            false,
            null,
            0,
            1,
            3
        );
        Assert.True(TaskQueueOrdering.Compare(early, late) < 0);
        Assert.True(TaskQueueOrdering.Compare(late, early) > 0);
        Assert.True(TaskQueueOrdering.Compare(sameOrderLowerId, early) < 0);
    }

    [Fact]
    public void TaskQueueOrdering_Compare_GroupKeySortOrderOnlyAppliesWithinSameGroup()
    {
        // Same group: SortOrder decides before Order.
        TaskQueueOrderKey groupLateSort = new(
            TaskQueueOrdering.PriorityNormal,
            false,
            "manga:1",
            5,
            1,
            1
        );
        TaskQueueOrderKey groupEarlySort = new(
            TaskQueueOrdering.PriorityNormal,
            false,
            "manga:1",
            1,
            9,
            9
        );
        Assert.True(TaskQueueOrdering.Compare(groupEarlySort, groupLateSort) < 0);

        // Different groups: the GroupKey ordinal decides regardless of Order/SortOrder — the old
        // fall-through to Order let a high-Order key sort first and broke total-order transitivity.
        TaskQueueOrderKey otherGroupLateOrder = new(
            TaskQueueOrdering.PriorityNormal,
            false,
            "manga:42",
            9,
            99,
            0
        );
        TaskQueueOrderKey otherGroupEarlyOrder = new(
            TaskQueueOrdering.PriorityNormal,
            false,
            "manga:7",
            0,
            1,
            0
        );
        Assert.True(TaskQueueOrdering.Compare(otherGroupLateOrder, otherGroupEarlyOrder) < 0);
        Assert.True(TaskQueueOrdering.Compare(otherGroupEarlyOrder, otherGroupLateOrder) > 0);

        // Null/empty group keys sort before any non-empty group, and null equals empty.
        TaskQueueOrderKey noGroup = new(TaskQueueOrdering.PriorityNormal, false, null, 9, 0, 0);
        TaskQueueOrderKey emptyGroup = new(TaskQueueOrdering.PriorityNormal, false, "", 0, 0, 0);
        Assert.Equal(0, TaskQueueOrdering.Compare(noGroup, emptyGroup));
        Assert.True(TaskQueueOrdering.Compare(noGroup, otherGroupEarlyOrder) < 0);
        Assert.True(TaskQueueOrdering.Compare(otherGroupEarlyOrder, noGroup) > 0);

        // Empty group keys never use SortOrder: Order decides between them.
        TaskQueueOrderKey noGroupLowSort = new(
            TaskQueueOrdering.PriorityNormal,
            false,
            null,
            0,
            1,
            0
        );
        TaskQueueOrderKey noGroupHighSort = new(
            TaskQueueOrdering.PriorityNormal,
            false,
            null,
            9,
            2,
            0
        );
        Assert.True(TaskQueueOrdering.Compare(noGroupLowSort, noGroupHighSort) < 0);

        // Transitivity across groups with in-group SortOrder inversions: A and B share group
        // "manga:1" (B wins on SortOrder despite a higher Order), C is in "manga:2". No cycle:
        // B < A < C and B < C.
        TaskQueueOrderKey keyA = new(TaskQueueOrdering.PriorityNormal, false, "manga:1", 5, 1, 1);
        TaskQueueOrderKey keyB = new(TaskQueueOrdering.PriorityNormal, false, "manga:1", 1, 9, 2);
        TaskQueueOrderKey keyC = new(TaskQueueOrdering.PriorityNormal, false, "manga:2", 0, 2, 3);
        Assert.True(TaskQueueOrdering.Compare(keyB, keyA) < 0);
        Assert.True(TaskQueueOrdering.Compare(keyA, keyC) < 0);
        Assert.True(TaskQueueOrdering.Compare(keyB, keyC) < 0);
    }

    [Theory]
    [InlineData(SpoolRole.Consumer, true, TaskQueueOrdering.PriorityNormal + 50)]
    [InlineData(SpoolRole.Consumer, false, TaskQueueOrdering.PriorityNormal)]
    [InlineData(SpoolRole.Producer, true, TaskQueueOrdering.PriorityNormal)]
    [InlineData(SpoolRole.None, true, TaskQueueOrdering.PriorityNormal)]
    public void TaskQueueOrdering_GetTaskKey_ConsumerBoostAppliesOnlyToConsumersWhenBoosted(
        SpoolRole spoolRole,
        bool boostConsumers,
        int expectedPriority
    )
    {
        PersistedTask task = Step(1, order: 1, priority: 0, spoolRole: spoolRole);

        TaskQueueOrderKey key = TaskQueueOrdering.GetTaskKey(task, "Watcher", boostConsumers);

        Assert.Equal(expectedPriority, key.EffectivePriority);
    }

    [Fact]
    public void TaskQueueOrdering_GetTaskKey_BoostedConsumerSortsBeforeSameOrderProducer()
    {
        PersistedTask producer = Step(1, order: 1, priority: 0, spoolRole: SpoolRole.Producer);
        PersistedTask consumer = Step(2, order: 2, priority: 0, spoolRole: SpoolRole.Consumer);

        TaskQueueOrderKey producerKey = TaskQueueOrdering.GetTaskKey(
            producer,
            "Watcher",
            boostConsumers: true
        );
        TaskQueueOrderKey consumerKey = TaskQueueOrdering.GetTaskKey(
            consumer,
            "Watcher",
            boostConsumers: true
        );

        Assert.Equal(TaskQueueOrdering.SpoolDrainPriorityBoost, consumerKey.EffectivePriority);
        Assert.True(TaskQueueOrdering.Compare(consumerKey, producerKey) < 0);
    }

    [Theory]
    [InlineData(700, nameof(UpscalePagesTask))] // below 0.75: Normal pressure, no boost
    [InlineData(800, nameof(FinalizeUpscaleTask))] // >= 0.75: LowWater, consumers boosted
    [InlineData(950, nameof(FinalizeUpscaleTask))] // >= 0.90: HighWater, consumers boosted
    public async Task SpoolPressure_ConsumerBoost_DeterminesClaimOrder(int bytes, string expected)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        // Fresh scheduler per case: the pressure level has hysteresis, so the level must start
        // from Normal for the ratio below to be evaluated against it.
        var (provider, scheduler, setBytes) = await BuildHarnessAsync(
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

        setBytes(bytes);

        ClaimedTaskLease? first = await sched.TryClaimForWorkerAsync("w1", ct);
        Assert.NotNull(first);
        Assert.Equal(expected, first.Task.TaskType);
    }

    [Fact]
    public async Task MoveToFrontAsync_RefreshesOwningJobSnapshotOrderAndPriority()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        var (provider, scheduler, _) = await BuildHarnessAsync(database, ct);
        await using ServiceProvider _ = provider;
        using UnifiedTaskScheduler sched = scheduler;

        TaskJob jobA = await sched.EnqueueJobAsync(
            "Upscale",
            "Watcher",
            [new NewTaskSpec(new LoggingTask { Message = "a" })],
            cancellationToken: ct
        );
        TaskJob jobB = await sched.EnqueueJobAsync(
            "Upscale",
            "Watcher",
            [new NewTaskSpec(new LoggingTask { Message = "b" })],
            cancellationToken: ct
        );
        PersistedTask stepB = jobB.Tasks.Single();

        await sched.MoveToFrontAsync(stepB, ct);

        // The job snapshot the /tasks page renders must carry the promoted values, not the
        // pre-promotion Order/Priority the job was first snapshotted with.
        TaskJob jobBSnapshot = Assert.Single(sched.GetActiveJobsSnapshot(), j => j.Id == jobB.Id);
        PersistedTask stepBSnapshot = Assert.Single(jobBSnapshot.Tasks);
        Assert.Equal(UnifiedTaskScheduler.PriorityRunNow, stepBSnapshot.Priority);
        Assert.True(stepBSnapshot.Order < stepB.Order);

        PersistedTask taskBSnapshot = Assert.Single(sched.GetActiveTasksSnapshot(), t =>
            t.Id == stepB.Id
        );
        Assert.Equal(UnifiedTaskScheduler.PriorityRunNow, taskBSnapshot.Priority);
        Assert.True(taskBSnapshot.Order < stepB.Order);
    }

    [Fact]
    public async Task PromoteTasksAsync_RefreshesOwningJobSnapshotPriorities()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        var (provider, scheduler, _) = await BuildHarnessAsync(database, ct);
        await using ServiceProvider _ = provider;
        using UnifiedTaskScheduler sched = scheduler;

        TaskJob jobA = await sched.EnqueueJobAsync(
            "Upscale",
            "Watcher",
            [new NewTaskSpec(new LoggingTask { Message = "a" })],
            cancellationToken: ct
        );
        TaskJob jobB = await sched.EnqueueJobAsync(
            "Upscale",
            "Watcher",
            [new NewTaskSpec(new LoggingTask { Message = "b" })],
            cancellationToken: ct
        );

        int promoted = await sched.PromoteTasksAsync(
            [jobA.Tasks.Single().Id, jobB.Tasks.Single().Id],
            ct
        );
        Assert.Equal(2, promoted);

        foreach (TaskJob job in new[] { jobA, jobB })
        {
            TaskJob snapshot = Assert.Single(sched.GetActiveJobsSnapshot(), j => j.Id == job.Id);
            PersistedTask step = Assert.Single(snapshot.Tasks);
            Assert.Equal(UnifiedTaskScheduler.PriorityRunNow, step.Priority);
        }
    }

    [Fact]
    public async Task ReorderPendingUpscaleJobsForMangaAsync_RefreshesOwningJobSnapshots()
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

        // Enqueue ch10 first so its steps hold the lower Order slots; the natural reorder must
        // hand those slots to Chapter 2.
        TaskJob job10 = await sched.EnqueueUpscaleJobAsync(
            ch10.Id,
            profile.Id,
            origin: "Ingest",
            cancellationToken: ct
        );
        TaskJob job2 = await sched.EnqueueUpscaleJobAsync(
            ch2.Id,
            profile.Id,
            origin: "Ingest",
            cancellationToken: ct
        );

        int changed = await sched.ReorderPendingUpscaleJobsForMangaAsync(manga.Id, ct);
        Assert.True(changed > 0);

        // The job snapshots the /tasks page renders must carry the reordered Orders, not the
        // pre-reorder ones the jobs were first snapshotted with.
        TaskJob snapshot10 = Assert.Single(sched.GetActiveJobsSnapshot(), j => j.Id == job10.Id);
        TaskJob snapshot2 = Assert.Single(sched.GetActiveJobsSnapshot(), j => j.Id == job2.Id);
        Assert.True(
            snapshot2.Tasks.Min(t => t.Order) < snapshot10.Tasks.Min(t => t.Order),
            "the naturally-first chapter's job must hold the lower Order slots after reorder"
        );

        // Both snapshots' step orders must match the committed DB rows exactly.
        await using ApplicationDbContext verify = await database.CreateContextAsync(ct);
        List<PersistedTask> rows = await verify
            .PersistedTasks.AsNoTracking()
            .Where(t => t.JobId == job10.Id || t.JobId == job2.Id)
            .ToListAsync(ct);
        Assert.Equal(4, rows.Count);
        foreach (PersistedTask row in rows)
        {
            TaskJob snapshot = row.JobId == job10.Id ? snapshot10 : snapshot2;
            PersistedTask step = Assert.Single(snapshot.Tasks, t => t.Id == row.Id);
            Assert.Equal(row.Order, step.Order);
        }
    }

    [Fact]
    public async Task ApplyProgress_UpdatesJobSnapshotStepProgress()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        var (provider, scheduler, _) = await BuildHarnessAsync(database, ct);
        await using ServiceProvider _ = provider;
        using UnifiedTaskScheduler sched = scheduler;

        sched.RegisterWorker(
            new WorkerRegistration
            {
                WorkerId = "remote-progress",
                GroupId = "remote-progress",
                Kind = WorkerKind.Remote,
                Capabilities = new HashSet<string> { TaskCapabilities.MlUpscale },
            }
        );

        TaskJob job = await sched.EnqueueJobAsync(
            "Upscale",
            "Test",
            [new NewTaskSpec(new UpscalePagesTask(1, 1))],
            cancellationToken: ct
        );

        IServiceScopeFactory scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();
        TaskQueue queue = new(scopeFactory, NullLogger<TaskQueue>.Instance, sched);
        TaskPersistenceService persistence = new(scopeFactory);
        DistributedUpscaleTaskProcessor processor = new(
            queue,
            scopeFactory,
            Options.Create(new UpscalerConfig()),
            NullLogger<DistributedUpscaleTaskProcessor>.Instance,
            persistence,
            sched
        );

        // Claim through the processor's public worker path so the task lands in its runningTasks
        // dictionary the way a real remote worker's poll does — no reflection into privates.
        PersistedTask? claimed = await processor.GetTaskForWorkerAsync("remote-progress", ct);
        Assert.NotNull(claimed);

        processor.ApplyProgress(
            claimed.Id,
            total: 10,
            current: 4,
            statusMessage: null,
            phase: "RemoteWork"
        );

        // The remote worker's progress must land on the same Data instance the job snapshot
        // grafts, so the /tasks page sees live progress instead of Total=0.
        TaskJob snapshot = Assert.Single(sched.GetActiveJobsSnapshot(), j => j.Id == job.Id);
        PersistedTask step = Assert.Single(snapshot.Tasks, t => t.Id == claimed.Id);
        Assert.Same(claimed.Data, step.Data);
        Assert.Equal(10, step.Data.Progress.Total);
        Assert.Equal(4, step.Data.Progress.Current);
        Assert.Equal("RemoteWork", step.Data.Progress.Phase);
    }
}
