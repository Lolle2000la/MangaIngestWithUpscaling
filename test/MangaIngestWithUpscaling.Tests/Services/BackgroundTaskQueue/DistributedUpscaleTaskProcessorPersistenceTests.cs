using System.Reflection;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.Integrations;
using MangaIngestWithUpscaling.Services.MetadataHandling;
using MangaIngestWithUpscaling.Services.RepairServices;
using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.BackgroundTaskQueue;

/// <summary>
///     Persistence regression tests for the distributed processor. SQLite is used instead of the
///     in-memory provider because the chapter/skip branches include <c>Library</c>, whose complex
///     type the in-memory provider cannot shape.
/// </summary>
public class DistributedUpscaleTaskProcessorPersistenceTests : IAsyncDisposable
{
    private readonly TestDatabase _database;
    private readonly ServiceProvider _provider;
    private readonly TaskQueue _taskQueue;
    private readonly DistributedUpscaleTaskProcessor _processor;
    private readonly IMetadataHandlingService _metadata;
    private readonly IRepairService _repairService;
    private readonly IMangaMetadataChanger _metadataChanger;
    private readonly IChapterChangedNotifier _chapterChangedNotifier;
    private readonly ITaskQueue _integrityTaskQueue;

    public DistributedUpscaleTaskProcessorPersistenceTests()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        _database = TestDatabaseFactory.Create();
        using (ApplicationDbContext schema = _database.CreateContext()) { }
        services.AddDbContext<ApplicationDbContext>(options => _database.Configure(options));

        services.AddSingleton<IOptions<UpscalerConfig>>(
            Options.Create(new UpscalerConfig { RemoteOnly = true })
        );
        // HandleRepairTaskCompletion resolves these before it can fail on a missing chapter.
        _repairService = Substitute.For<IRepairService>();
        services.AddScoped(_ => _repairService);
        _metadata = Substitute.For<IMetadataHandlingService>();
        services.AddScoped(_ => _metadata);
        _metadataChanger = Substitute.For<IMangaMetadataChanger>();
        services.AddScoped(_ => _metadataChanger);
        _chapterChangedNotifier = Substitute.For<IChapterChangedNotifier>();
        services.AddScoped(_ => _chapterChangedNotifier);
        _integrityTaskQueue = Substitute.For<ITaskQueue>();
        services.AddScoped(_ => _integrityTaskQueue);

        _provider = services.BuildServiceProvider();
        using (var scope = _provider.CreateScope())
        {
            scope
                .ServiceProvider.GetRequiredService<ApplicationDbContext>()
                .Database.EnsureCreated();
        }

        var scopeFactory = _provider.GetRequiredService<IServiceScopeFactory>();
        var persistence = new TaskPersistenceService(scopeFactory);
        var scheduler = new UnifiedTaskScheduler(
            scopeFactory,
            new TaskDefinitionCatalog(),
            new TaskHandlerRegistry(),
            new SpoolAdmissionController(() => 0, () => 0),
            _provider.GetRequiredService<ILogger<UnifiedTaskScheduler>>()
        );
        _taskQueue = new TaskQueue(
            scopeFactory,
            _provider.GetRequiredService<ILogger<TaskQueue>>(),
            scheduler
        );
        _processor = new DistributedUpscaleTaskProcessor(
            _taskQueue,
            scopeFactory,
            _provider.GetRequiredService<IOptions<UpscalerConfig>>(),
            _provider.GetRequiredService<ILogger<DistributedUpscaleTaskProcessor>>(),
            persistence,
            scheduler
        );
    }

    public async ValueTask DisposeAsync()
    {
        await _provider.DisposeAsync();
        await _database.DisposeAsync();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ClaimTaskAsync_SecondClaimOfPendingRow_ReturnsFalseAndLeavesProcessing()
    {
        // Regression guard: the claim was a non-atomic read-check-write. A second claim of an
        // already-claimed row must fail and must not change the row.
        int taskId = await SeedTaskAsync(PersistedTaskStatus.Pending);
        var persistence = new TaskPersistenceService(
            _provider.GetRequiredService<IServiceScopeFactory>()
        );

        bool first = await persistence.ClaimTaskAsync(
            taskId,
            TestContext.Current.CancellationToken
        );
        bool second = await persistence.ClaimTaskAsync(
            taskId,
            TestContext.Current.CancellationToken
        );

        Assert.True(first);
        Assert.False(second);
        Assert.Equal(PersistedTaskStatus.Processing, await GetStatusAsync(taskId));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ClaimTaskAsync_ConcurrentClaimsOfSamePendingRow_OnlyOneSucceeds()
    {
        // The claim is a single guarded UPDATE, so two claimers racing on the same Pending row must
        // not both succeed and run the task twice.
        int taskId = await SeedTaskAsync(PersistedTaskStatus.Pending);
        var persistence = new TaskPersistenceService(
            _provider.GetRequiredService<IServiceScopeFactory>()
        );

        using var barrier = new Barrier(2);
        Task<bool> first = Task.Run(
            async () =>
            {
                barrier.SignalAndWait();
                return await persistence.ClaimTaskAsync(
                    taskId,
                    TestContext.Current.CancellationToken
                );
            },
            TestContext.Current.CancellationToken
        );
        Task<bool> second = Task.Run(
            async () =>
            {
                barrier.SignalAndWait();
                return await persistence.ClaimTaskAsync(
                    taskId,
                    TestContext.Current.CancellationToken
                );
            },
            TestContext.Current.CancellationToken
        );

        bool[] results = await Task.WhenAll(first, second);

        Assert.Equal(1, results.Count(r => r));
        Assert.Equal(PersistedTaskStatus.Processing, await GetStatusAsync(taskId));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ReapDeadTasks_WhenRowBecameTerminal_DoesNotResurrectIt()
    {
        // Regression guard: the reaper used the unguarded RetryAsync, so a row that completed or was
        // canceled while the task was dead could be flipped back to Pending and re-run.
        int taskId = await SeedTaskAsync(PersistedTaskStatus.Completed);
        var deadTask = new PersistedTask
        {
            Id = taskId,
            Data = new DetectSplitCandidatesTask(1, 1),
            Status = PersistedTaskStatus.Processing,
            LastKeepAlive = DateTime.UtcNow.AddMinutes(-5),
        };
        Dictionary<int, PersistedTask> runningTasks = GetPrivateField<
            Dictionary<int, PersistedTask>
        >(_processor, "runningTasks");
        runningTasks[taskId] = deadTask;

        await _processor.ReapDeadTasksAsync(TestContext.Current.CancellationToken);

        Assert.Equal(PersistedTaskStatus.Completed, await GetStatusAsync(taskId));
        Assert.DoesNotContain(_taskQueue.GetUpscaleSnapshot(), t => t.Id == taskId);
        Assert.False(runningTasks.ContainsKey(taskId));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CancelCurrent_WhenRowAlreadyTerminal_DoesNotEmitContradictoryCanceledStatus()
    {
        // Regression guard: CancelCurrent marked the in-memory task Canceled and raised
        // StatusChanged even when the guarded cancel affected no row because the row was already
        // terminal, telling the UI a status the database never had.
        int taskId = await SeedTaskAsync(PersistedTaskStatus.Completed);
        var workTask = new PersistedTask
        {
            Id = taskId,
            Data = new DetectSplitCandidatesTask(1, 1),
            Status = PersistedTaskStatus.Processing,
        };
        Dictionary<int, PersistedTask> runningTasks = GetPrivateField<
            Dictionary<int, PersistedTask>
        >(_processor, "runningTasks");
        runningTasks[taskId] = workTask;

        var emitted = new List<PersistedTaskStatus>();
        _processor.StatusChanged += task =>
        {
            lock (emitted)
            {
                emitted.Add(task.Status);
            }

            return Task.CompletedTask;
        };

        await _processor.CancelCurrent(workTask);

        Assert.Equal(PersistedTaskStatus.Processing, workTask.Status);
        lock (emitted)
        {
            Assert.DoesNotContain(PersistedTaskStatus.Canceled, emitted);
        }
        Assert.Equal(PersistedTaskStatus.Completed, await GetStatusAsync(taskId));
        Assert.False(_processor.IsRunningRemotely(taskId));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnqueueIntegrityRecoveryAsync_WhenNoPendingCheck_EnqueuesOnePendingCheck()
    {
        Library library = await SeedLibraryAsync();

        await _processor.EnqueueIntegrityRecoveryAsync(library);

        await using ApplicationDbContext verify = await _database.CreateContextAsync(
            TestContext.Current.CancellationToken
        );
        List<PersistedTask> checks = (
            await verify
                .PersistedTasks.AsNoTracking()
                .ToListAsync(TestContext.Current.CancellationToken)
        )
            .Where(t => t.Data is LibraryIntegrityCheckTask check && check.LibraryId == library.Id)
            .ToList();
        PersistedTask enqueued = Assert.Single(checks);
        Assert.Equal(PersistedTaskStatus.Pending, enqueued.Status);
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData(PersistedTaskStatus.Pending, false)]
    [InlineData(PersistedTaskStatus.Processing, true)]
    public async Task EnqueueIntegrityRecoveryAsync_SkipsPendingDuplicateButSchedulesFollowUpBehindProcessing(
        PersistedTaskStatus existingStatus,
        bool shouldEnqueueFollowUp
    )
    {
        Library library = await SeedLibraryAsync();
        int existingTaskId;
        await using (
            ApplicationDbContext seed = await _database.CreateContextAsync(
                TestContext.Current.CancellationToken
            )
        )
        {
            var existing = new PersistedTask
            {
                Data = new LibraryIntegrityCheckTask(library),
                Status = existingStatus,
                Order = 1,
                DedupKey = $"integrity:lib:{library.Id}",
            };
            seed.PersistedTasks.Add(existing);
            await seed.SaveChangesAsync(TestContext.Current.CancellationToken);
            existingTaskId = existing.Id;
        }

        Exception? exception = await Record.ExceptionAsync(() =>
            _processor.EnqueueIntegrityRecoveryAsync(library)
        );

        Assert.Null(exception);
        await using ApplicationDbContext verify = await _database.CreateContextAsync(
            TestContext.Current.CancellationToken
        );
        List<PersistedTask> checks = (
            await verify
                .PersistedTasks.AsNoTracking()
                .ToListAsync(TestContext.Current.CancellationToken)
        )
            .Where(t => t.Data is LibraryIntegrityCheckTask check && check.LibraryId == library.Id)
            .ToList();
        PersistedTask existingPreserved = Assert.Single(checks, t => t.Id == existingTaskId);
        Assert.Equal(existingStatus, existingPreserved.Status);
        if (shouldEnqueueFollowUp)
        {
            PersistedTask followUp = Assert.Single(checks, t => t.Id != existingTaskId);
            Assert.Equal(PersistedTaskStatus.Pending, followUp.Status);
        }
        else
        {
            Assert.Single(checks);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnqueueIntegrityRecoveryAsync_WhenScopeProviderFails_DoesNotThrow()
    {
        Library library = await SeedLibraryAsync();
        var throwingScopeFactory = Substitute.For<IServiceScopeFactory>();
        var badScope = Substitute.For<IServiceScope>();
        badScope.ServiceProvider.Returns<IServiceProvider>(_ =>
            throw new InvalidOperationException("scope unavailable")
        );
        throwingScopeFactory.CreateScope().Returns(badScope);
        var processor = new DistributedUpscaleTaskProcessor(
            _taskQueue,
            throwingScopeFactory,
            _provider.GetRequiredService<IOptions<UpscalerConfig>>(),
            _provider.GetRequiredService<ILogger<DistributedUpscaleTaskProcessor>>(),
            new TaskPersistenceService(throwingScopeFactory),
            TestSchedulerFactory.Create(throwingScopeFactory)
        );

        Exception? exception = await Record.ExceptionAsync(() =>
            processor.EnqueueIntegrityRecoveryAsync(library)
        );

        Assert.Null(exception);
    }

    private async Task<Library> SeedLibraryAsync()
    {
        var library = new Library
        {
            Name = "Library",
            NotUpscaledLibraryPath = Path.Combine(
                Path.GetTempPath(),
                "processor-test-not-upscaled"
            ),
            UpscaledLibraryPath = Path.Combine(Path.GetTempPath(), "processor-test-upscaled"),
        };
        await using ApplicationDbContext seed = await _database.CreateContextAsync(
            TestContext.Current.CancellationToken
        );
        seed.Libraries.Add(library);
        await seed.SaveChangesAsync(TestContext.Current.CancellationToken);
        return library;
    }

    private async Task<PersistedTaskStatus?> GetStatusAsync(int id)
    {
        using var scope = _provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        PersistedTask? task = await db
            .PersistedTasks.AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == id, TestContext.Current.CancellationToken);
        return task?.Status;
    }

    private async Task<int> GetRetryCountAsync(int id)
    {
        using var scope = _provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        PersistedTask? task = await db
            .PersistedTasks.AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == id, TestContext.Current.CancellationToken);
        return task?.RetryCount ?? -1;
    }

    private async Task<int> SeedTaskAsync(PersistedTaskStatus status, int retryCount = 0)
    {
        using IServiceScope scope = _provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var task = new PersistedTask
        {
            Data = new DetectSplitCandidatesTask(1, 1),
            Status = status,
            RetryCount = retryCount,
            Order = 1,
        };
        db.PersistedTasks.Add(task);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        return task.Id;
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RequeueClaimedTask_WhenServiceIsStopping_DoesNotConsumeRetryBudgetOrFail()
    {
        // Service shutdown is not a task failure: it must not consume the retry budget and must not
        // turn the task into a terminal failure.
        int taskId = await SeedRepairTaskAsync(retryFor: 1, retryCount: 0);
        var stoppingToken = new CancellationToken(canceled: true);
        typeof(DistributedUpscaleTaskProcessor)
            .GetField("serviceStoppingToken", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(_processor, stoppingToken);

        PersistedTask persistedTask;
        using (IServiceScope scope = _provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            persistedTask = await db
                .PersistedTasks.AsNoTracking()
                .FirstAsync(t => t.Id == taskId, TestContext.Current.CancellationToken);
        }

        MethodInfo method = typeof(DistributedUpscaleTaskProcessor).GetMethod(
            "RequeueClaimedTaskAsync",
            BindingFlags.Instance | BindingFlags.NonPublic
        )!;
        await (Task)method.Invoke(_processor, new object[] { persistedTask, stoppingToken })!;

        Assert.NotEqual(PersistedTaskStatus.Failed, await GetStatusAsync(taskId));
        Assert.Equal(0, await GetRetryCountAsync(taskId));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RequeueClaimedTask_WhenRowIsTerminal_ReturnsSuccessWithoutResurrectingIt()
    {
        // A row that reached a terminal state while its claim was being handed off must be dropped,
        // not flipped back to Pending: the recovery reports success because there is nothing left
        // to recover.
        int taskId = await SeedRepairTaskAsync(retryFor: 1, retryCount: 0);
        using (IServiceScope scope = _provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            PersistedTask row = await db.PersistedTasks.FirstAsync(
                t => t.Id == taskId,
                TestContext.Current.CancellationToken
            );
            row.Status = PersistedTaskStatus.Canceled;
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        PersistedTask persistedTask = await GetDetachedTaskAsync(taskId);

        bool recovered = await InvokeRequeueClaimedTaskAsync(persistedTask);

        Assert.True(recovered);
        Assert.Equal(PersistedTaskStatus.Canceled, await GetStatusAsync(taskId));
        Assert.Equal(0, await GetRetryCountAsync(taskId));
        Assert.DoesNotContain(_taskQueue.GetUpscaleSnapshot(), t => t.Id == taskId);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RequeueClaimedTask_WhenRowWasRemoved_ReturnsSuccessWithoutResurrectingIt()
    {
        // A concurrently removed row must be dropped, not recreated by the requeue path.
        int taskId = await SeedRepairTaskAsync(retryFor: 1, retryCount: 0);
        PersistedTask persistedTask = await GetDetachedTaskAsync(taskId);
        using (IServiceScope scope = _provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            PersistedTask row = await db.PersistedTasks.FirstAsync(
                t => t.Id == taskId,
                TestContext.Current.CancellationToken
            );
            db.PersistedTasks.Remove(row);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        bool recovered = await InvokeRequeueClaimedTaskAsync(persistedTask);

        Assert.True(recovered);
        Assert.Null(await GetStatusAsync(taskId));
        Assert.Equal(-1, await GetRetryCountAsync(taskId));
        Assert.DoesNotContain(_taskQueue.GetUpscaleSnapshot(), t => t.Id == taskId);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RequeueStrandedTaskAsync_OnTerminalRow_ReturnsZeroAndLeavesRetryCountUntouched()
    {
        // Terminal rows are the source of truth: the recovery must refuse them and must never touch
        // the RetryFor budget.
        int taskId = await SeedTaskAsync(PersistedTaskStatus.Canceled, retryCount: 2);
        var persistence = new TaskPersistenceService(
            _provider.GetRequiredService<IServiceScopeFactory>()
        );

        int affected = await persistence.RequeueStrandedTaskAsync(
            taskId,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(0, affected);
        Assert.Equal(PersistedTaskStatus.Canceled, await GetStatusAsync(taskId));
        Assert.Equal(2, await GetRetryCountAsync(taskId));
    }

    private async Task<bool> InvokeRequeueClaimedTaskAsync(PersistedTask persistedTask)
    {
        MethodInfo method = typeof(DistributedUpscaleTaskProcessor).GetMethod(
            "RequeueClaimedTaskAsync",
            BindingFlags.Instance | BindingFlags.NonPublic
        )!;
        var invocation = method.Invoke(
            _processor,
            new object[] { persistedTask, TestContext.Current.CancellationToken }
        )!;
        return await (Task<bool>)invocation;
    }

    private async Task<PersistedTask> GetDetachedTaskAsync(int taskId)
    {
        using IServiceScope scope = _provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        return await db
            .PersistedTasks.AsNoTracking()
            .FirstAsync(t => t.Id == taskId, TestContext.Current.CancellationToken);
    }

    private async Task<int> SeedRepairTaskAsync(int? retryFor = null, int retryCount = 0)
    {
        using IServiceScope scope = _provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var data = new RepairUpscaleTask { ChapterId = 999_999, UpscalerProfileId = 999_999 };
        if (retryFor.HasValue)
        {
            data.RetryFor = retryFor.Value;
        }

        var task = new PersistedTask
        {
            Data = data,
            Status = PersistedTaskStatus.Processing,
            RetryCount = retryCount,
            Order = 1,
        };
        db.PersistedTasks.Add(task);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        return task.Id;
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task FailTaskAsync_AfterCancel_DoesNotOverwriteTerminalStateOrInflateRetries()
    {
        int taskId = await SeedTaskAsync(PersistedTaskStatus.Canceled);
        var persistence = new TaskPersistenceService(
            _provider.GetRequiredService<IServiceScopeFactory>()
        );

        await persistence.FailTaskAsync(taskId, TestContext.Current.CancellationToken);

        Assert.Equal(PersistedTaskStatus.Canceled, await GetStatusAsync(taskId));
        Assert.Equal(0, await GetRetryCountAsync(taskId));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task FailTaskAsync_CalledTwice_IncrementsRetryCountOnce()
    {
        int taskId = await SeedTaskAsync(PersistedTaskStatus.Processing);
        var persistence = new TaskPersistenceService(
            _provider.GetRequiredService<IServiceScopeFactory>()
        );

        await persistence.FailTaskAsync(taskId, TestContext.Current.CancellationToken);
        await persistence.FailTaskAsync(taskId, TestContext.Current.CancellationToken);

        Assert.Equal(PersistedTaskStatus.Failed, await GetStatusAsync(taskId));
        Assert.Equal(1, await GetRetryCountAsync(taskId));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CompleteTaskAsync_AfterFailure_DoesNotOverwriteTerminalState()
    {
        int taskId = await SeedTaskAsync(PersistedTaskStatus.Failed, retryCount: 1);
        var persistence = new TaskPersistenceService(
            _provider.GetRequiredService<IServiceScopeFactory>()
        );

        await persistence.CompleteTaskAsync(taskId, TestContext.Current.CancellationToken);

        Assert.Equal(PersistedTaskStatus.Failed, await GetStatusAsync(taskId));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TaskCompleted_WhenRowAlreadyCanceled_DoesNotEmitContradictoryTerminalStatus()
    {
        // Regression guard: TaskCompleted mutated the in-memory task and raised a terminal
        // StatusChanged even when the guarded CompleteTaskAsync changed no row.
        int taskId;
        using (IServiceScope scope = _provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var task = new PersistedTask
            {
                Data = new DetectSplitCandidatesTask(1, 1),
                Status = PersistedTaskStatus.Canceled,
                Order = 1,
            };
            db.PersistedTasks.Add(task);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
            taskId = task.Id;
        }

        var emitted = new List<PersistedTaskStatus>();
        _processor.StatusChanged += task =>
        {
            lock (emitted)
            {
                emitted.Add(task.Status);
            }

            return Task.CompletedTask;
        };

        await _processor.TaskCompleted(taskId);

        lock (emitted)
        {
            Assert.DoesNotContain(emitted, status =>
                status == PersistedTaskStatus.Completed || status == PersistedTaskStatus.Failed
            );
        }

        Assert.Equal(PersistedTaskStatus.Canceled, await GetStatusAsync(taskId));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TaskCompleted_WhenRepairCompletionFailsButRowAlreadyCanceled_DoesNotEmitContradictoryStatus()
    {
        // Covers the PersistFailedAsync guard: a failed repair completion on an already-terminal
        // row must not overwrite the in-memory/UI state.
        int taskId;
        using (IServiceScope scope = _provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var task = new PersistedTask
            {
                Data = new RepairUpscaleTask { ChapterId = 999_999, UpscalerProfileId = 999_999 },
                Status = PersistedTaskStatus.Canceled,
                Order = 1,
            };
            db.PersistedTasks.Add(task);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
            taskId = task.Id;
        }

        var emitted = new List<PersistedTaskStatus>();
        _processor.StatusChanged += task =>
        {
            lock (emitted)
            {
                emitted.Add(task.Status);
            }

            return Task.CompletedTask;
        };

        await _processor.TaskCompleted(taskId);

        lock (emitted)
        {
            Assert.DoesNotContain(emitted, status =>
                status == PersistedTaskStatus.Completed || status == PersistedTaskStatus.Failed
            );
        }

        Assert.Equal(PersistedTaskStatus.Canceled, await GetStatusAsync(taskId));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ReapDeadTasks_WhenTaskAwaitsHandoff_DoesNotRequeueIt()
    {
        // Regression guard: a claimed task is tracked in runningTasks before handoff, but its
        // LastKeepAlive is not refreshed while remote repair preparation runs (there is no worker and
        // no heartbeat yet). A stale timestamp must not let the reaper requeue (and duplicate
        // dispatch) a task that is still being prepared.
        int taskId = await SeedTaskAsync(PersistedTaskStatus.Processing);
        var awaiting = new PersistedTask
        {
            Id = taskId,
            Data = new DetectSplitCandidatesTask(1, 1),
            Status = PersistedTaskStatus.Processing,
            LastKeepAlive = DateTime.UtcNow.AddMinutes(-5),
        };
        Dictionary<int, PersistedTask> runningTasks = GetPrivateField<
            Dictionary<int, PersistedTask>
        >(_processor, "runningTasks");
        HashSet<int> awaitingHandoff = GetPrivateField<HashSet<int>>(_processor, "awaitingHandoff");
        runningTasks[taskId] = awaiting;
        awaitingHandoff.Add(taskId);

        await _processor.ReapDeadTasksAsync(TestContext.Current.CancellationToken);

        Assert.Equal(PersistedTaskStatus.Processing, await GetStatusAsync(taskId));
        Assert.True(runningTasks.ContainsKey(taskId));
        Assert.Contains(taskId, awaitingHandoff);
        Assert.Contains(_taskQueue.GetUpscaleSnapshot(), t =>
            t.Id == taskId && t.Status == PersistedTaskStatus.Processing
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ReapDeadTasks_WhenTaskWasHandedOff_RequeuesIt()
    {
        // A task the worker actually owns (no longer awaiting handoff) whose keep-alive went stale is
        // still recovered by the reaper.
        int taskId = await SeedTaskAsync(PersistedTaskStatus.Processing);
        var deadTask = new PersistedTask
        {
            Id = taskId,
            Data = new DetectSplitCandidatesTask(1, 1),
            Status = PersistedTaskStatus.Processing,
            LastKeepAlive = DateTime.UtcNow.AddMinutes(-5),
        };
        Dictionary<int, PersistedTask> runningTasks = GetPrivateField<
            Dictionary<int, PersistedTask>
        >(_processor, "runningTasks");
        runningTasks[taskId] = deadTask;

        await _processor.ReapDeadTasksAsync(TestContext.Current.CancellationToken);

        Assert.Equal(PersistedTaskStatus.Pending, await GetStatusAsync(taskId));
        Assert.Contains(_taskQueue.GetUpscaleSnapshot(), t => t.Id == taskId);
        Assert.False(runningTasks.ContainsKey(taskId));
    }

    private static T GetPrivateField<T>(object target, string name)
    {
        return (T)
            target
                .GetType()
                .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(target)!;
    }
}
