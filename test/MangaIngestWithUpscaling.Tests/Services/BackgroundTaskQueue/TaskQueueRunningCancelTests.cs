using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Services.QuietHours;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.BackgroundTaskQueue;

/// <summary>
///     Coverage for <see cref="ITaskQueue.TryCancelRunningAsync" />: the running cancel
///     revalidates the fresh row (only a Processing row is a candidate), lets the task-type
///     policy short-circuit before any processor is consulted, then dispatches to the first
///     processor whose <c>CancelCurrent</c> accepts the row — and never persists anything
///     itself, so the row keeps its Processing status for the owning processor to finalize.
/// </summary>
public class TaskQueueRunningCancelTests : IAsyncDisposable
{
    private readonly List<QueueHarness> _harnesses = [];
    private readonly QueueHarness _harness;

    public TaskQueueRunningCancelTests()
    {
        _harness = CreateHarness(withProcessors: true);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (QueueHarness harness in _harnesses)
        {
            await harness.Provider.DisposeAsync();
        }

        SqliteConnection.ClearAllPools();
        foreach (QueueHarness harness in _harnesses)
        {
            try
            {
                File.Delete(harness.DbFile);
            }
            catch (IOException)
            {
                // Best-effort cleanup of the temp databases.
            }
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryCancelRunningAsync_MissingRow_ReturnsNotFound()
    {
        RunningCancelOutcome outcome = await _harness.Queue.TryCancelRunningAsync(9999);

        Assert.Equal(RunningCancelOutcome.NotFound, outcome);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryCancelRunningAsync_PendingRow_ReturnsNotProcessingAndTouchesNothing()
    {
        int id = await SeedRowAsync(
            new RenameMangaTask(7, "New Title", false, "op-7"),
            PersistedTaskStatus.Pending,
            _harness
        );

        RunningCancelOutcome outcome = await _harness.Queue.TryCancelRunningAsync(id);

        Assert.Equal(RunningCancelOutcome.NotProcessing, outcome);
        _harness.Standard!.DidNotReceive().CancelCurrent(Arg.Any<PersistedTask>());
        PersistedTask? row = await FindRowAsync(id, _harness);
        Assert.NotNull(row);
        Assert.Equal(PersistedTaskStatus.Pending, row!.Status);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryCancelRunningAsync_ProcessingDeleteMangaTask_RefusesBeforeConsultingProcessors()
    {
        int id = await SeedRowAsync(
            new DeleteMangaTask(7, deleteOriginalFiles: true, deleteUpscaledFiles: true),
            PersistedTaskStatus.Processing,
            _harness
        );
        // Every processor would accept the cancel: the task-type policy must short-circuit
        // before any of them is asked.
        _harness.Standard!.CancelCurrent(Arg.Any<PersistedTask>()).Returns(true);
        _harness.Upscale!.CancelCurrent(Arg.Any<PersistedTask>()).Returns(true);
        _harness.Distributed!.CancelCurrent(Arg.Any<PersistedTask>()).Returns(true);

        RunningCancelOutcome outcome = await _harness.Queue.TryCancelRunningAsync(id);

        Assert.Equal(RunningCancelOutcome.NotCancellable, outcome);
        _harness.Standard!.DidNotReceive().CancelCurrent(Arg.Any<PersistedTask>());
        _harness.Upscale!.DidNotReceive().CancelCurrent(Arg.Any<PersistedTask>());
        await _harness.Distributed!.DidNotReceive().CancelCurrent(Arg.Any<PersistedTask>());
        Assert.Equal(PersistedTaskStatus.Processing, (await FindRowAsync(id, _harness))!.Status);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryCancelRunningAsync_ProcessingMergeMangaTask_RefusesBeforeConsultingProcessors()
    {
        int id = await SeedRowAsync(
            new MergeMangaTask(new Manga { Id = 1 }, [new Manga { Id = 2 }]),
            PersistedTaskStatus.Processing,
            _harness
        );
        _harness.Standard!.CancelCurrent(Arg.Any<PersistedTask>()).Returns(true);
        _harness.Upscale!.CancelCurrent(Arg.Any<PersistedTask>()).Returns(true);
        _harness.Distributed!.CancelCurrent(Arg.Any<PersistedTask>()).Returns(true);

        RunningCancelOutcome outcome = await _harness.Queue.TryCancelRunningAsync(id);

        Assert.Equal(RunningCancelOutcome.NotCancellable, outcome);
        _harness.Standard!.DidNotReceive().CancelCurrent(Arg.Any<PersistedTask>());
        _harness.Upscale!.DidNotReceive().CancelCurrent(Arg.Any<PersistedTask>());
        await _harness.Distributed!.DidNotReceive().CancelCurrent(Arg.Any<PersistedTask>());
        Assert.Equal(PersistedTaskStatus.Processing, (await FindRowAsync(id, _harness))!.Status);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryCancelRunningAsync_ProcessingRenameMangaTask_WithoutProcessors_IsNotCancellable()
    {
        QueueHarness bare = CreateHarness(withProcessors: false);
        int id = await SeedRowAsync(
            new RenameMangaTask(7, "New Title", false, "op-7"),
            PersistedTaskStatus.Processing,
            bare
        );

        RunningCancelOutcome outcome = await bare.Queue.TryCancelRunningAsync(id);

        Assert.Equal(RunningCancelOutcome.NotCancellable, outcome);
        Assert.Equal(PersistedTaskStatus.Processing, (await FindRowAsync(id, bare))!.Status);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryCancelRunningAsync_ProcessingRenameMangaTask_WhenEveryProcessorRefuses_IsNotCancellable()
    {
        int id = await SeedRowAsync(
            new RenameMangaTask(7, "New Title", false, "op-7"),
            PersistedTaskStatus.Processing,
            _harness
        );
        // No processor runs this task (or refuses the cancel): the fallback chain is
        // exhausted without an acceptance.
        _harness.Standard!.CancelCurrent(Arg.Any<PersistedTask>()).Returns(false);
        _harness.Upscale!.CancelCurrent(Arg.Any<PersistedTask>()).Returns(false);
        _harness.Distributed!.CancelCurrent(Arg.Any<PersistedTask>()).Returns(false);

        RunningCancelOutcome outcome = await _harness.Queue.TryCancelRunningAsync(id);

        Assert.Equal(RunningCancelOutcome.NotCancellable, outcome);
        _harness.Standard!.Received(1).CancelCurrent(Arg.Any<PersistedTask>());
        _harness.Upscale!.Received(1).CancelCurrent(Arg.Any<PersistedTask>());
        await _harness.Distributed!.Received(1).CancelCurrent(Arg.Any<PersistedTask>());
        Assert.Equal(PersistedTaskStatus.Processing, (await FindRowAsync(id, _harness))!.Status);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryCancelRunningAsync_ProcessingRenameMangaTask_WhenStandardAccepts_RequestsCancelAndStopsAtFirstProcessor()
    {
        int id = await SeedRowAsync(
            new RenameMangaTask(7, "New Title", false, "op-7"),
            PersistedTaskStatus.Processing,
            _harness
        );
        _harness.Standard!.CancelCurrent(Arg.Any<PersistedTask>()).Returns(true);
        // The later processors would also accept, but the first acceptance must win.
        _harness.Upscale!.CancelCurrent(Arg.Any<PersistedTask>()).Returns(true);
        _harness.Distributed!.CancelCurrent(Arg.Any<PersistedTask>()).Returns(true);

        RunningCancelOutcome outcome = await _harness.Queue.TryCancelRunningAsync(id);

        Assert.Equal(RunningCancelOutcome.Requested, outcome);
        _harness.Standard!.Received(1).CancelCurrent(Arg.Is<PersistedTask>(row => row.Id == id));
        _harness.Upscale!.DidNotReceive().CancelCurrent(Arg.Any<PersistedTask>());
        await _harness.Distributed!.DidNotReceive().CancelCurrent(Arg.Any<PersistedTask>());

        // The queue method persists nothing itself: the row is still Processing for the
        // owning processor to finalize.
        PersistedTask? row = await FindRowAsync(id, _harness);
        Assert.NotNull(row);
        Assert.Equal(PersistedTaskStatus.Processing, row!.Status);
        Assert.Equal(0, row.RetryCount);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryCancelRunningAsync_ProcessingUpscaleTask_WhenStandardRefusesAndUpscaleAccepts_RequestsCancel()
    {
        int id = await SeedRowAsync(
            new UpscaleTask { ChapterId = 42, UpscalerProfileId = 1 },
            PersistedTaskStatus.Processing,
            _harness
        );
        _harness.Standard!.CancelCurrent(Arg.Any<PersistedTask>()).Returns(false);
        _harness.Upscale!.CancelCurrent(Arg.Any<PersistedTask>()).Returns(true);
        _harness.Distributed!.CancelCurrent(Arg.Any<PersistedTask>()).Returns(true);

        RunningCancelOutcome outcome = await _harness.Queue.TryCancelRunningAsync(id);

        Assert.Equal(RunningCancelOutcome.Requested, outcome);
        _harness.Upscale!.Received(1).CancelCurrent(Arg.Is<PersistedTask>(row => row.Id == id));
        await _harness.Distributed!.DidNotReceive().CancelCurrent(Arg.Any<PersistedTask>());
        Assert.Equal(PersistedTaskStatus.Processing, (await FindRowAsync(id, _harness))!.Status);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryCancelRunningAsync_ProcessingUpscaleTask_WhenDistributedAccepts_RequestsCancel()
    {
        int id = await SeedRowAsync(
            new UpscaleTask { ChapterId = 42, UpscalerProfileId = 1 },
            PersistedTaskStatus.Processing,
            _harness
        );
        _harness.Standard!.CancelCurrent(Arg.Any<PersistedTask>()).Returns(false);
        _harness.Upscale!.CancelCurrent(Arg.Any<PersistedTask>()).Returns(false);
        _harness.Distributed!.CancelCurrent(Arg.Any<PersistedTask>()).Returns(true);

        RunningCancelOutcome outcome = await _harness.Queue.TryCancelRunningAsync(id);

        Assert.Equal(RunningCancelOutcome.Requested, outcome);
        await _harness
            .Distributed!.Received(1)
            .CancelCurrent(Arg.Is<PersistedTask>(row => row.Id == id));
        Assert.Equal(PersistedTaskStatus.Processing, (await FindRowAsync(id, _harness))!.Status);
    }

    private QueueHarness CreateHarness(bool withProcessors)
    {
        ServiceCollection services = new();
        services.AddLogging();
        string dbFile = Path.Combine(
            Path.GetTempPath(),
            $"taskqueue-running-cancel-{Guid.NewGuid():N}.db"
        );
        services.AddDbContext<ApplicationDbContext>(options =>
            options.UseSqlite($"Data Source={dbFile}")
        );

        StandardTaskProcessor? standard = null;
        UpscaleTaskProcessor? upscale = null;
        DistributedUpscaleTaskProcessor? distributed = null;
        if (withProcessors)
        {
            // The substitutes never run their real loops: CancelCurrent is stubbed per test,
            // so the constructor collaborators only need to satisfy the constructors.
            TaskQueue inertQueue = new(
                Substitute.For<IServiceScopeFactory>(),
                NullLogger<TaskQueue>.Instance
            );
            standard = Substitute.For<StandardTaskProcessor>(
                inertQueue,
                Substitute.For<IServiceScopeFactory>(),
                NullLogger<StandardTaskProcessor>.Instance,
                Substitute.For<ITaskPersistenceService>()
            );
            upscale = Substitute.For<UpscaleTaskProcessor>(
                inertQueue,
                Substitute.For<IServiceScopeFactory>(),
                Options.Create(new UpscalerConfig()),
                NullLogger<UpscaleTaskProcessor>.Instance,
                Substitute.For<ITaskPersistenceService>(),
                new PreprocessedInputCache(),
                Substitute.For<IQuietHoursGate>()
            );
            distributed = Substitute.For<DistributedUpscaleTaskProcessor>(
                inertQueue,
                Substitute.For<IServiceScopeFactory>(),
                Options.Create(new UpscalerConfig()),
                NullLogger<DistributedUpscaleTaskProcessor>.Instance,
                Substitute.For<ITaskPersistenceService>()
            );
            services.AddSingleton(standard);
            services.AddSingleton(upscale);
            services.AddSingleton(distributed);
        }

        ServiceProvider provider = services.BuildServiceProvider();
        TaskQueue queue = new(
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<ILogger<TaskQueue>>()
        );
        using (IServiceScope scope = provider.CreateScope())
        {
            ApplicationDbContext db =
                scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.Database.EnsureCreated();
        }

        QueueHarness harness = new(provider, queue, dbFile, standard, upscale, distributed);
        _harnesses.Add(harness);
        return harness;
    }

    private static async Task<int> SeedRowAsync(
        BaseTask data,
        PersistedTaskStatus status,
        QueueHarness harness
    )
    {
        using IServiceScope scope = harness.Provider.CreateScope();
        ApplicationDbContext db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        PersistedTask row = new()
        {
            Data = data,
            Status = status,
            Order = 1,
        };
        db.PersistedTasks.Add(row);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        return row.Id;
    }

    private static async Task<PersistedTask?> FindRowAsync(int id, QueueHarness harness)
    {
        using IServiceScope scope = harness.Provider.CreateScope();
        ApplicationDbContext db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        return await db
            .PersistedTasks.AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == id, TestContext.Current.CancellationToken);
    }

    private sealed class QueueHarness(
        ServiceProvider provider,
        TaskQueue queue,
        string dbFile,
        StandardTaskProcessor? standard,
        UpscaleTaskProcessor? upscale,
        DistributedUpscaleTaskProcessor? distributed
    )
    {
        public ServiceProvider Provider { get; } = provider;
        public TaskQueue Queue { get; } = queue;
        public string DbFile { get; } = dbFile;
        public StandardTaskProcessor? Standard { get; } = standard;
        public UpscaleTaskProcessor? Upscale { get; } = upscale;
        public DistributedUpscaleTaskProcessor? Distributed { get; } = distributed;
    }
}
