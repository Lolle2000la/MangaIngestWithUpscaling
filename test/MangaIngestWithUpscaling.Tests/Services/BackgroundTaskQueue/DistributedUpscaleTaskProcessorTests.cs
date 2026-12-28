using System.Reflection;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.RepairServices;
using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.BackgroundTaskQueue;

public class DistributedUpscaleTaskProcessorTests : IDisposable
{
    private readonly ApplicationDbContext _dbContext;
    private readonly ITaskPersistenceService _mockPersistence;
    private readonly IOptions<UpscalerConfig> _mockOptions;
    private readonly ServiceProvider _serviceProvider;
    private readonly IServiceScope _scope;
    private readonly TaskQueue _taskQueue;
    private readonly DistributedUpscaleTaskProcessor _processor;

    public DistributedUpscaleTaskProcessorTests()
    {
        var services = new ServiceCollection();
        var dbName = $"TestDb_DistributedProcessor_{Guid.NewGuid()}";
        services.AddDbContext<ApplicationDbContext>(options => options.UseInMemoryDatabase(dbName));

        _mockPersistence = Substitute.For<ITaskPersistenceService>();
        _mockPersistence.ClaimTaskAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(true);
        _mockPersistence
            .CancelTaskAsync(Arg.Any<int>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(1);

        _mockOptions = Substitute.For<IOptions<UpscalerConfig>>();
        _mockOptions.Value.Returns(new UpscalerConfig { RemoteOnly = true });

        var mockLogger = Substitute.For<ILogger<DistributedUpscaleTaskProcessor>>();
        services.AddSingleton(mockLogger);
        services.AddSingleton(_mockPersistence);

        var serviceProvider = services.BuildServiceProvider();
        _serviceProvider = serviceProvider;
        _scope = serviceProvider.CreateScope();
        _dbContext = _scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var queueLogger = Substitute.For<ILogger<TaskQueue>>();
        var scheduler = new UnifiedTaskScheduler(
            serviceProvider.GetRequiredService<IServiceScopeFactory>(),
            new TaskDefinitionCatalog(),
            new TaskHandlerRegistry(),
            new SpoolAdmissionController(() => 0, () => 0),
            Substitute.For<ILogger<UnifiedTaskScheduler>>()
        );

        _taskQueue = new TaskQueue(
            serviceProvider.GetRequiredService<IServiceScopeFactory>(),
            queueLogger,
            scheduler
        );

        _processor = new DistributedUpscaleTaskProcessor(
            _taskQueue,
            serviceProvider.GetRequiredService<IServiceScopeFactory>(),
            _mockOptions,
            mockLogger,
            _mockPersistence,
            scheduler
        );
    }

    public void Dispose()
    {
        _scope.Dispose();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CancelCurrent_WhenTaskTypeRefusesCancellation_DoesNotPersistOrSeverTracking()
    {
        // DeleteMangaTask refuses running cancellation: the guard must not persist a cancel and
        // must not drop tracking, or the remote worker would keep writing an unmanaged task.
        var task = new PersistedTask
        {
            Id = 9103,
            Data = new DeleteMangaTask(
                mangaId: 3,
                deleteOriginalFiles: true,
                deleteUpscaledFiles: true
            ),
            Status = PersistedTaskStatus.Processing,
        };

        Dictionary<int, PersistedTask> runningTasks = GetPrivateField<
            Dictionary<int, PersistedTask>
        >(_processor, "runningTasks");
        runningTasks[task.Id] = task;

        bool cancelled = await _processor.CancelCurrent(task);

        Assert.False(cancelled);
        await _mockPersistence
            .DidNotReceive()
            .CancelTaskAsync(Arg.Any<int>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
        Assert.True(_processor.IsRunningRemotely(task.Id));
        Assert.False(task.Data.Progress.CancellationRequested);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CancelCurrent_WhenTaskIsFinalizing_DoesNotPersistOrSeverTracking()
    {
        // A task in its non-cancellable phase runs to completion regardless of the request.
        var task = new PersistedTask
        {
            Id = 9104,
            Data = new DetectSplitCandidatesTask(1, 1),
            Status = PersistedTaskStatus.Processing,
        };
        Assert.True(task.Data.Progress.TryEnterNonCancellablePhase());

        Dictionary<int, PersistedTask> runningTasks = GetPrivateField<
            Dictionary<int, PersistedTask>
        >(_processor, "runningTasks");
        runningTasks[task.Id] = task;

        bool cancelled = await _processor.CancelCurrent(task);

        Assert.False(cancelled);
        await _mockPersistence
            .DidNotReceive()
            .CancelTaskAsync(Arg.Any<int>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
        Assert.True(_processor.IsRunningRemotely(task.Id));
        Assert.True(task.Data.Progress.IsFinalizing);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CancelCurrent_WhenTaskRemovedWhileCancelInFlight_StillEmitsCanceledStatus()
    {
        // Regression guard: TaskCompleted can drop the task from runningTasks while the guarded
        // cancel is in flight. The cancel is still the write that took effect, so the UI must be
        // told about Canceled instead of being left stuck on Processing forever.
        var task = new PersistedTask
        {
            Id = 9101,
            Data = new DetectSplitCandidatesTask(1, 1),
            Status = PersistedTaskStatus.Processing,
        };

        Dictionary<int, PersistedTask> runningTasks = GetPrivateField<
            Dictionary<int, PersistedTask>
        >(_processor, "runningTasks");
        runningTasks[task.Id] = task;

        _mockPersistence
            .CancelTaskAsync(task.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                // Simulate the concurrent TaskCompleted removing the task after the guarded cancel
                // committed but before CancelCurrent re-acquires _lock.
                runningTasks.Remove(task.Id);
                return 1;
            });

        var emitted = new List<PersistedTaskStatus>();
        _processor.StatusChanged += emittedTask =>
        {
            lock (emitted)
            {
                emitted.Add(emittedTask.Status);
            }

            return Task.CompletedTask;
        };

        await _processor.CancelCurrent(task);

        Assert.Equal(new[] { PersistedTaskStatus.Canceled }, emitted);
        Assert.False(_processor.IsRunningRemotely(task.Id));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CancelCurrent_WhenCancelAffectsNoRowAndTaskRemovedConcurrently_EmitsNothing()
    {
        // The guarded cancel lost the race to a terminal state, so even though the task is no
        // longer tracked, CancelCurrent must not raise a contradictory Canceled status.
        var task = new PersistedTask
        {
            Id = 9102,
            Data = new DetectSplitCandidatesTask(1, 1),
            Status = PersistedTaskStatus.Processing,
        };

        Dictionary<int, PersistedTask> runningTasks = GetPrivateField<
            Dictionary<int, PersistedTask>
        >(_processor, "runningTasks");
        runningTasks[task.Id] = task;

        _mockPersistence
            .CancelTaskAsync(task.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                runningTasks.Remove(task.Id);
                return 0;
            });

        var emitted = new List<PersistedTaskStatus>();
        _processor.StatusChanged += emittedTask =>
        {
            lock (emitted)
            {
                emitted.Add(emittedTask.Status);
            }

            return Task.CompletedTask;
        };

        await _processor.CancelCurrent(task);

        Assert.Empty(emitted);
        Assert.False(_processor.IsRunningRemotely(task.Id));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RemoveTaskAsync_WhenRemoteTaskIsProcessing_RefusesAndKeepsTracking()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        // A claimed remote task's row is Processing: the removal policy must refuse the removal
        // (cancel it first) — it must not delete the row out from under the running task, sever
        // its tracking, or cancel it through the back door.
        PersistedTask task = new()
        {
            Data = new DetectSplitCandidatesTask(1, 1),
            Status = PersistedTaskStatus.Processing,
            Order = 1,
        };
        _dbContext.PersistedTasks.Add(task);
        await _dbContext.SaveChangesAsync(ct);

        Dictionary<int, PersistedTask> runningTasks = GetPrivateField<
            Dictionary<int, PersistedTask>
        >(_processor, "runningTasks");
        runningTasks[task.Id] = task;

        await Assert.ThrowsAsync<InvalidOperationException>(() => _taskQueue.RemoveTaskAsync(task));

        PersistedTask? row = await _dbContext
            .PersistedTasks.AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == task.Id, ct);
        Assert.NotNull(row);
        Assert.Equal(PersistedTaskStatus.Processing, row!.Status);
        Assert.True(_processor.IsRunningRemotely(task.Id));
        await _mockPersistence
            .DidNotReceive()
            .CancelTaskAsync(Arg.Any<int>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CancelCurrent_WhenCancelPersistenceThrows_AbortsGateRequestAndKeepsTracking()
    {
        // The gate accepted the cancel request but the persistence threw: the request must be
        // cleared so the UI is not stuck on "Cancelling" and a second cancel can be requested,
        // while tracking stays so the remote worker is still managed.
        var task = new PersistedTask
        {
            Id = 9201,
            Data = new DetectSplitCandidatesTask(1, 1),
            Status = PersistedTaskStatus.Processing,
        };

        Dictionary<int, PersistedTask> runningTasks = GetPrivateField<
            Dictionary<int, PersistedTask>
        >(_processor, "runningTasks");
        runningTasks[task.Id] = task;

        _mockPersistence
            .CancelTaskAsync(task.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(
                (Func<NSubstitute.Core.CallInfo, int>)(
                    _ => throw new InvalidOperationException("database unavailable")
                )
            );

        var emitted = new List<PersistedTaskStatus>();
        _processor.StatusChanged += emittedTask =>
        {
            lock (emitted)
            {
                emitted.Add(emittedTask.Status);
            }

            return Task.CompletedTask;
        };

        bool cancelled = await _processor.CancelCurrent(task);

        Assert.False(cancelled);
        Assert.False(task.Data.Progress.CancellationRequested);
        Assert.True(_processor.IsRunningRemotely(task.Id));
        Assert.Empty(emitted);
        await _mockPersistence
            .Received(1)
            .CancelTaskAsync(task.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CancelCurrent_WhenCancelAffectsNoRow_AbortsGateRequestWithoutStatus()
    {
        // The guarded cancel matched no row (the task reached a terminal state concurrently):
        // no Canceled status may be raised, tracking ends with the terminal state, and the gate's
        // cancel request must be cleared so a stale "Cancelling" cannot survive.
        var task = new PersistedTask
        {
            Id = 9202,
            Data = new DetectSplitCandidatesTask(1, 1),
            Status = PersistedTaskStatus.Processing,
        };

        Dictionary<int, PersistedTask> runningTasks = GetPrivateField<
            Dictionary<int, PersistedTask>
        >(_processor, "runningTasks");
        runningTasks[task.Id] = task;

        _mockPersistence
            .CancelTaskAsync(task.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(0);

        var emitted = new List<PersistedTaskStatus>();
        _processor.StatusChanged += emittedTask =>
        {
            lock (emitted)
            {
                emitted.Add(emittedTask.Status);
            }

            return Task.CompletedTask;
        };

        bool cancelled = await _processor.CancelCurrent(task);

        Assert.False(cancelled);
        Assert.False(task.Data.Progress.CancellationRequested);
        Assert.Empty(emitted);
        // The terminal state won, so the task leaves tracking without a Canceled write.
        Assert.False(_processor.IsRunningRemotely(task.Id));
        Assert.Equal(PersistedTaskStatus.Processing, task.Status);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ReapDeadTasks_WhenOneRequeueFails_LeavesItRecoverableAndRequeuesTheRest()
    {
        // Regression guard: the reaper removed every dead task from runningTasks before requeueing,
        // so a single per-task failure dropped the rest and stranded them until restart.
        var failing = new PersistedTask
        {
            Id = 9001,
            Data = new DetectSplitCandidatesTask(1, 1) { RetryFor = 3 },
            Status = PersistedTaskStatus.Processing,
            LastKeepAlive = DateTime.UtcNow.AddMinutes(-5),
        };
        var healthy = new PersistedTask
        {
            Id = 9002,
            Data = new DetectSplitCandidatesTask(2, 1) { RetryFor = 3 },
            Status = PersistedTaskStatus.Processing,
            LastKeepAlive = DateTime.UtcNow.AddMinutes(-5),
        };

        _dbContext.PersistedTasks.AddRange(failing, healthy);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        Dictionary<int, PersistedTask> runningTasks = GetPrivateField<
            Dictionary<int, PersistedTask>
        >(_processor, "runningTasks");
        runningTasks[failing.Id] = failing;
        runningTasks[healthy.Id] = healthy;

        int failingAttempts = 0;
        _mockPersistence
            .RequeueStrandedTaskAsync(failing.Id, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                // Fail the first tick only; the next tick must retry and succeed.
                if (Interlocked.Increment(ref failingAttempts) == 1)
                {
                    throw new InvalidOperationException("requeue failed");
                }

                return 1;
            });
        _mockPersistence
            .RequeueStrandedTaskAsync(healthy.Id, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(1));

        await _processor.ReapDeadTasksAsync(TestContext.Current.CancellationToken);

        // The failed task stays tracked for the next tick and was not requeued.
        Assert.True(runningTasks.ContainsKey(failing.Id));
        Assert.Equal(PersistedTaskStatus.Processing, failing.Status);
        Assert.Equal(0, failing.RetryCount);

        // The healthy task was requeued and is no longer tracked; infrastructure recovery never
        // consumes the retry budget.
        Assert.False(runningTasks.ContainsKey(healthy.Id));
        Assert.Contains(_taskQueue.GetUpscaleSnapshot(), t => t.Id == healthy.Id);
        Assert.Equal(PersistedTaskStatus.Pending, healthy.Status);
        Assert.Equal(0, healthy.RetryCount);

        // A later reaper tick retries the task that failed and requeues it.
        await _processor.ReapDeadTasksAsync(TestContext.Current.CancellationToken);

        Assert.False(runningTasks.ContainsKey(failing.Id));
        Assert.Contains(_taskQueue.GetUpscaleSnapshot(), t => t.Id == failing.Id);
        Assert.Equal(PersistedTaskStatus.Pending, failing.Status);
        Assert.Equal(0, failing.RetryCount);
        Assert.Equal(2, failingAttempts);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ReapDeadTasks_DoesNotIncrementRetryKeepsPendingAndRequeues()
    {
        // A dead worker is an infrastructure event, not a task failure: it must be put back in the
        // queue without consuming the task's RetryFor budget.
        var dead = new PersistedTask
        {
            Id = 9103,
            Data = new DetectSplitCandidatesTask(1, 1) { RetryFor = 3 },
            Status = PersistedTaskStatus.Processing,
            LastKeepAlive = DateTime.UtcNow.AddMinutes(-5),
        };

        _dbContext.PersistedTasks.Add(dead);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        Dictionary<int, PersistedTask> runningTasks = GetPrivateField<
            Dictionary<int, PersistedTask>
        >(_processor, "runningTasks");
        runningTasks[dead.Id] = dead;

        _mockPersistence
            .RequeueStrandedTaskAsync(dead.Id, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(1));

        await _processor.ReapDeadTasksAsync(TestContext.Current.CancellationToken);

        Assert.False(runningTasks.ContainsKey(dead.Id));
        Assert.Equal(PersistedTaskStatus.Pending, dead.Status);
        Assert.Equal(0, dead.RetryCount);
        Assert.Contains(_taskQueue.GetUpscaleSnapshot(), t => t.Id == dead.Id);
        await _mockPersistence
            .Received(1)
            .RequeueStrandedTaskAsync(dead.Id, Arg.Any<CancellationToken>());
        await _mockPersistence
            .DidNotReceive()
            .FailTaskAsync(Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ReapDeadTasks_RepeatedlyRequeuesWithoutTerminalFailure()
    {
        // Repeated reaps of the same task are all infrastructure events. Even with the smallest
        // possible RetryFor budget they must keep returning the task to Pending instead of ever
        // becoming terminal because of the dead worker.
        var dead = new PersistedTask
        {
            Id = 9104,
            Data = new DetectSplitCandidatesTask(1, 1) { RetryFor = 1 },
            Status = PersistedTaskStatus.Processing,
            LastKeepAlive = DateTime.UtcNow.AddMinutes(-5),
        };

        Dictionary<int, PersistedTask> runningTasks = GetPrivateField<
            Dictionary<int, PersistedTask>
        >(_processor, "runningTasks");

        void SimulateAnotherWorkerDeath()
        {
            dead.Status = PersistedTaskStatus.Processing;
            dead.LastKeepAlive = DateTime.UtcNow.AddMinutes(-5);
            runningTasks[dead.Id] = dead;
        }

        _mockPersistence
            .RequeueStrandedTaskAsync(dead.Id, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(1));

        for (int i = 0; i < 5; i++)
        {
            SimulateAnotherWorkerDeath();
            await _processor.ReapDeadTasksAsync(TestContext.Current.CancellationToken);

            Assert.Equal(PersistedTaskStatus.Pending, dead.Status);
            Assert.Equal(0, dead.RetryCount);
            Assert.False(runningTasks.ContainsKey(dead.Id));
        }

        await _mockPersistence
            .Received(5)
            .RequeueStrandedTaskAsync(dead.Id, Arg.Any<CancellationToken>());
        await _mockPersistence
            .DidNotReceive()
            .FailTaskAsync(Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ReapDeadTasks_DoesNotConsumeUpscaleTaskRetryBudget()
    {
        // UpscaleTask defaults to RetryFor = 3, but that budget only applies to genuine task
        // failures; a transient remote death must never exhaust it.
        var dead = new PersistedTask
        {
            Id = 9105,
            Data = new UpscaleTask { ChapterId = 1, UpscalerProfileId = 1 },
            Status = PersistedTaskStatus.Processing,
            LastKeepAlive = DateTime.UtcNow.AddMinutes(-5),
        };

        Dictionary<int, PersistedTask> runningTasks = GetPrivateField<
            Dictionary<int, PersistedTask>
        >(_processor, "runningTasks");

        void SimulateAnotherWorkerDeath()
        {
            dead.Status = PersistedTaskStatus.Processing;
            dead.LastKeepAlive = DateTime.UtcNow.AddMinutes(-5);
            runningTasks[dead.Id] = dead;
        }

        _mockPersistence
            .RequeueStrandedTaskAsync(dead.Id, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(1));

        for (int i = 0; i < 5; i++)
        {
            SimulateAnotherWorkerDeath();
            await _processor.ReapDeadTasksAsync(TestContext.Current.CancellationToken);

            Assert.Equal(PersistedTaskStatus.Pending, dead.Status);
            Assert.Equal(0, dead.RetryCount);
            Assert.False(runningTasks.ContainsKey(dead.Id));
        }

        await _mockPersistence
            .DidNotReceive()
            .FailTaskAsync(Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    private static T GetPrivateField<T>(object target, string name)
    {
        return (T)
            target
                .GetType()
                .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(target)!;
    }

    private sealed class BlockingRepairContext(
        ManualResetEventSlim started,
        ManualResetEventSlim release
    ) : RepairContext
    {
        protected override void DeleteWorkDirectory()
        {
            started.Set();
            release.Wait(TimeSpan.FromSeconds(30));
        }
    }

    private sealed class SignalingRepairContext(ManualResetEventSlim disposed) : RepairContext
    {
        protected override void DeleteWorkDirectory() => disposed.Set();
    }
}
