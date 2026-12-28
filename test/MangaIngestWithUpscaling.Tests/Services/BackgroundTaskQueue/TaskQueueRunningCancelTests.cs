using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace MangaIngestWithUpscaling.Tests.Services.BackgroundTaskQueue;

/// <summary>
///     Coverage for <see cref="ITaskQueue.TryCancelRunningAsync" />: the running cancel
///     revalidates the fresh row (only a Processing row is a candidate), lets the task-type
///     policy short-circuit before any lease is consulted, and never persists anything itself.
/// </summary>
public class TaskQueueRunningCancelTests : IAsyncDisposable
{
    private readonly List<QueueHarness> _harnesses = [];
    private readonly QueueHarness _harness;

    public TaskQueueRunningCancelTests()
    {
        _harness = CreateHarness();
    }

    public async ValueTask DisposeAsync()
    {
        foreach (QueueHarness harness in _harnesses)
        {
            harness.Scheduler.Dispose();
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
        PersistedTask? row = await FindRowAsync(id, _harness);
        Assert.NotNull(row);
        Assert.Equal(PersistedTaskStatus.Pending, row!.Status);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryCancelRunningAsync_ProcessingDeleteMangaTask_RefusesByPolicy()
    {
        int id = await SeedRowAsync(
            new DeleteMangaTask(7, deleteOriginalFiles: true, deleteUpscaledFiles: true),
            PersistedTaskStatus.Processing,
            _harness
        );

        RunningCancelOutcome outcome = await _harness.Queue.TryCancelRunningAsync(id);

        Assert.Equal(RunningCancelOutcome.NotCancellable, outcome);
        Assert.Equal(PersistedTaskStatus.Processing, (await FindRowAsync(id, _harness))!.Status);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryCancelRunningAsync_ProcessingMergeMangaTask_RefusesByPolicy()
    {
        int id = await SeedRowAsync(
            new MergeMangaTask(new Manga { Id = 1 }, [new Manga { Id = 2 }]),
            PersistedTaskStatus.Processing,
            _harness
        );

        RunningCancelOutcome outcome = await _harness.Queue.TryCancelRunningAsync(id);

        Assert.Equal(RunningCancelOutcome.NotCancellable, outcome);
        Assert.Equal(PersistedTaskStatus.Processing, (await FindRowAsync(id, _harness))!.Status);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryCancelRunningAsync_ProcessingRenameMangaTask_WithoutActiveLease_ReturnsNotRunning()
    {
        int id = await SeedRowAsync(
            new RenameMangaTask(7, "New Title", false, "op-7"),
            PersistedTaskStatus.Processing,
            _harness
        );

        RunningCancelOutcome outcome = await _harness.Queue.TryCancelRunningAsync(id);

        Assert.Equal(RunningCancelOutcome.NotCancellable, outcome);
        Assert.Equal(PersistedTaskStatus.Processing, (await FindRowAsync(id, _harness))!.Status);
    }

    private QueueHarness CreateHarness()
    {
        string dbFile = Path.Combine(
            Path.GetTempPath(),
            $"task-queue-running-cancel-{Guid.NewGuid():N}.db"
        );
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<ApplicationDbContext>(options =>
            options.UseSqlite($"Data Source={dbFile}")
        );

        ServiceProvider provider = services.BuildServiceProvider();
        using (IServiceScope scope = provider.CreateScope())
        {
            scope
                .ServiceProvider.GetRequiredService<ApplicationDbContext>()
                .Database.EnsureCreated();
        }

        IServiceScopeFactory scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();
        var scheduler = TestSchedulerFactory.Create(scopeFactory);
        TaskQueue queue = new(
            scopeFactory,
            provider.GetRequiredService<ILogger<TaskQueue>>(),
            scheduler
        );

        var harness = new QueueHarness(provider, queue, scheduler, dbFile);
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
        UnifiedTaskScheduler scheduler,
        string dbFile
    )
    {
        public ServiceProvider Provider { get; } = provider;
        public TaskQueue Queue { get; } = queue;
        public UnifiedTaskScheduler Scheduler { get; } = scheduler;
        public string DbFile { get; } = dbFile;
    }
}
