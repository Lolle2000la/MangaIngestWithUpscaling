using System.Data.Common;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.ChapterManagement;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.BackgroundTaskQueue;

/// <summary>
///     Coverage for <see cref="ITaskQueue.TryCancelPendingAsync" />: the conditional cancel must
///     only ever remove a row that is still Pending and whose task type accepts pending
///     cancellation, and a concurrent claim must win (or lose) the race deterministically — the
///     task is never deleted while Processing.
/// </summary>
public class TaskQueuePendingCancelTests : IAsyncDisposable
{
    private readonly List<string> _dbFiles = [];
    private readonly DeletionMarkerService _markers = new();
    private readonly ServiceProvider _provider;
    private readonly TaskQueue _taskQueue;

    public TaskQueuePendingCancelTests()
    {
        (_provider, _taskQueue) = BuildQueue(new ServiceCollection(), out string dbFile);
        _dbFiles.Add(dbFile);
        EnsureCreated(_provider);
    }

    public async ValueTask DisposeAsync()
    {
        await _provider.DisposeAsync();
        SqliteConnection.ClearAllPools();
        foreach (string dbFile in _dbFiles)
        {
            try
            {
                File.Delete(dbFile);
            }
            catch (IOException)
            {
                // Best-effort cleanup of the temp databases.
            }
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryCancelPendingAsync_PendingTask_RemovesRowMemoryAndRaisesEvent()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        PersistedTask task = await EnqueueLastAsync(
            _provider,
            _taskQueue,
            new UpscaleTask { ChapterId = 42, UpscalerProfileId = 1 },
            ct
        );

        List<int> removedIds = [];
        _taskQueue.TaskRemoved += t =>
        {
            removedIds.Add(t.Id);
            return Task.CompletedTask;
        };

        PendingCancelOutcome outcome = await _taskQueue.TryCancelPendingAsync(task.Id);

        Assert.Equal(PendingCancelOutcome.Removed, outcome);
        Assert.Null(await FindTaskAsync(_provider, task.Id, ct));
        Assert.Empty(_taskQueue.GetUpscaleSnapshot());
        Assert.Equal([task.Id], removedIds);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryCancelPendingAsync_ProcessingRow_ReturnsNotPendingAndTouchesNothing()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        PersistedTask task = await EnqueueLastAsync(
            _provider,
            _taskQueue,
            new UpscaleTask { ChapterId = 42, UpscalerProfileId = 1 },
            ct
        );
        await SetStatusAsync(_provider, task.Id, PersistedTaskStatus.Processing, ct);

        List<int> removedIds = [];
        _taskQueue.TaskRemoved += t =>
        {
            removedIds.Add(t.Id);
            return Task.CompletedTask;
        };

        PendingCancelOutcome outcome = await _taskQueue.TryCancelPendingAsync(task.Id);

        Assert.Equal(PendingCancelOutcome.NotPending, outcome);
        PersistedTask? row = await FindTaskAsync(_provider, task.Id, ct);
        Assert.NotNull(row);
        Assert.Equal(PersistedTaskStatus.Processing, row!.Status);
        // The running task keeps its in-memory copy: removal is not announced either.
        Assert.Contains(_taskQueue.GetUpscaleSnapshot(), t => t.Id == task.Id);
        Assert.Empty(removedIds);
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData(PersistedTaskStatus.Completed)]
    [InlineData(PersistedTaskStatus.Canceled)]
    [InlineData(PersistedTaskStatus.Failed)]
    public async Task TryCancelPendingAsync_TerminalRow_ReturnsNotPending(
        PersistedTaskStatus status
    )
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        PersistedTask task = await EnqueueLastAsync(
            _provider,
            _taskQueue,
            new LoggingTask { Message = "x" },
            ct
        );
        await SetStatusAsync(_provider, task.Id, status, ct);

        PendingCancelOutcome outcome = await _taskQueue.TryCancelPendingAsync(task.Id);

        Assert.Equal(PendingCancelOutcome.NotPending, outcome);
        Assert.NotNull(await FindTaskAsync(_provider, task.Id, ct));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryCancelPendingAsync_MissingRow_ReturnsNotFound()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        PendingCancelOutcome outcome = await _taskQueue.TryCancelPendingAsync(9999);

        Assert.Equal(PendingCancelOutcome.NotFound, outcome);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryCancelPendingAsync_DoubleClick_SecondCallFindsNothing()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        PersistedTask task = await EnqueueLastAsync(
            _provider,
            _taskQueue,
            new LoggingTask { Message = "x" },
            ct
        );

        PendingCancelOutcome first = await _taskQueue.TryCancelPendingAsync(task.Id);
        PendingCancelOutcome second = await _taskQueue.TryCancelPendingAsync(task.Id);

        Assert.Equal(PendingCancelOutcome.Removed, first);
        Assert.Equal(PendingCancelOutcome.NotFound, second);
        Assert.Null(await FindTaskAsync(_provider, task.Id, ct));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryCancelPendingAsync_DeleteMangaTaskPending_RemovesRowMemoryAndClearsMarker()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        PersistedTask task = await EnqueueLastAsync(
            _provider,
            _taskQueue,
            new DeleteMangaTask(mangaId: 1, deleteOriginalFiles: true, deleteUpscaledFiles: true),
            ct
        );

        // The enqueue marked the manga for deletion (the queue keys the marker by task id).
        Assert.True(_markers.IsMangaMarkedForDeletion(1));

        PendingCancelOutcome outcome = await _taskQueue.TryCancelPendingAsync(task.Id);

        // A pending deletion has touched no files yet, so cancelling it is allowed and clears
        // the marker the row owned.
        Assert.Equal(PendingCancelOutcome.Removed, outcome);
        Assert.Null(await FindTaskAsync(_provider, task.Id, ct));
        Assert.DoesNotContain(_taskQueue.GetStandardSnapshot(), t => t.Id == task.Id);
        Assert.False(_markers.IsMangaMarkedForDeletion(1));
        Assert.False(_markers.HasAnyActiveMarker);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryCancelPendingAsync_DeleteMangaTaskClaimWinsTheRace_MarkerStaysActive()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        // A second queue whose contexts carry the interceptor, so the race is observable.
        ClaimBeforeDeleteInterceptor interceptor = new(taskId: 0);
        await using ServiceProvider racingProvider = BuildQueue(
            new ServiceCollection(),
            out string racingDbFile,
            interceptor
        ).Provider;
        _dbFiles.Add(racingDbFile);
        EnsureCreated(racingProvider);

        IServiceScopeFactory racingScopeFactory =
            racingProvider.GetRequiredService<IServiceScopeFactory>();
        TaskQueue racingQueue = new(
            racingScopeFactory,
            racingProvider.GetRequiredService<ILogger<TaskQueue>>(),
            CreateScheduler(racingProvider)
        );
        PersistedTask seeded = await EnqueueLastAsync(
            racingProvider,
            racingQueue,
            new DeleteMangaTask(mangaId: 2, deleteOriginalFiles: true, deleteUpscaledFiles: true),
            ct
        );
        interceptor.TaskId = seeded.Id;
        interceptor.Enabled = true;

        // Deterministic interleaving: the cancel reads the row as Pending, then the concurrent
        // claim commits before the conditional DELETE runs. The DELETE must affect no row.
        PendingCancelOutcome outcome = await racingQueue.TryCancelPendingAsync(seeded.Id);

        Assert.Equal(PendingCancelOutcome.NotPending, outcome);
        PersistedTask? row = await FindTaskAsync(racingProvider, seeded.Id, ct);
        Assert.NotNull(row);
        Assert.Equal(PersistedTaskStatus.Processing, row!.Status);
        Assert.Contains(racingQueue.GetStandardSnapshot(), t => t.Id == seeded.Id);
        // The winner of the race owns the row — and its marker: a lost cancel must not unmark.
        Assert.True(_markers.IsMangaMarkedForDeletion(2));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryCancelPendingAsync_ClaimWinsBetweenReadAndDelete_OnlyOneWinner()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        // A second queue whose contexts carry the interceptor, so the race is observable.
        ClaimBeforeDeleteInterceptor interceptor = new(taskId: 0);
        await using ServiceProvider racingProvider = BuildQueue(
            new ServiceCollection(),
            out string racingDbFile,
            interceptor
        ).Provider;
        _dbFiles.Add(racingDbFile);
        EnsureCreated(racingProvider);

        IServiceScopeFactory racingScopeFactory =
            racingProvider.GetRequiredService<IServiceScopeFactory>();
        TaskQueue racingQueue = new(
            racingScopeFactory,
            racingProvider.GetRequiredService<ILogger<TaskQueue>>(),
            CreateScheduler(racingProvider)
        );
        PersistedTask seeded = await EnqueueLastAsync(
            racingProvider,
            racingQueue,
            new UpscaleTask { ChapterId = 43, UpscalerProfileId = 1 },
            ct
        );
        interceptor.TaskId = seeded.Id;
        interceptor.Enabled = true;

        List<int> removedIds = [];
        racingQueue.TaskRemoved += t =>
        {
            removedIds.Add(t.Id);
            return Task.CompletedTask;
        };

        // Deterministic interleaving: the cancel reads the row as Pending, then the concurrent
        // claim commits before the conditional DELETE runs. The DELETE must affect no row.
        PendingCancelOutcome outcome = await racingQueue.TryCancelPendingAsync(seeded.Id);

        Assert.Equal(PendingCancelOutcome.NotPending, outcome);
        PersistedTask? row = await FindTaskAsync(racingProvider, seeded.Id, ct);
        Assert.NotNull(row);
        Assert.Equal(PersistedTaskStatus.Processing, row!.Status);
        Assert.Contains(racingQueue.GetUpscaleSnapshot(), t => t.Id == seeded.Id);
        Assert.Empty(removedIds);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryCancelPendingAsync_CancelWinsThenClaimLoses()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        PersistedTask task = await EnqueueLastAsync(
            _provider,
            _taskQueue,
            new LoggingTask { Message = "x" },
            ct
        );

        PendingCancelOutcome outcome = await _taskQueue.TryCancelPendingAsync(task.Id);
        Assert.Equal(PendingCancelOutcome.Removed, outcome);

        // The claim is a guarded Pending -> Processing update: with the row gone it must lose.
        TaskPersistenceService persistence = new(
            _provider.GetRequiredService<IServiceScopeFactory>()
        );
        Assert.False(await persistence.ClaimTaskAsync(task.Id, ct));
        Assert.Null(await FindTaskAsync(_provider, task.Id, ct));
    }

    private (ServiceProvider Provider, TaskQueue Queue) BuildQueue(
        ServiceCollection services,
        out string dbFile,
        ClaimBeforeDeleteInterceptor? interceptor = null
    )
    {
        services.AddLogging();
        dbFile = Path.Combine(
            Path.GetTempPath(),
            $"taskqueue-pending-cancel-{Guid.NewGuid():N}.db"
        );
        string dataSource = dbFile;
        services.AddDbContext<ApplicationDbContext>(options =>
        {
            options.UseSqlite($"Data Source={dataSource}");
            if (interceptor is not null)
            {
                options.AddInterceptors(interceptor);
            }
        });

        // The queue marks/unmarks deletion markers through the singleton service; registering
        // the same instance for both interfaces keeps every provider built here in sync.
        services.AddSingleton<IDeletionMarkerManager>(_markers);
        services.AddSingleton<IDeletionMarkerQuery>(_markers);

        ServiceProvider provider = services.BuildServiceProvider();
        IServiceScopeFactory scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();
        TaskQueue queue = new(
            scopeFactory,
            provider.GetRequiredService<ILogger<TaskQueue>>(),
            CreateScheduler(provider)
        );
        return (provider, queue);
    }

    private UnifiedTaskScheduler CreateScheduler(IServiceProvider provider) =>
        new(
            provider.GetRequiredService<IServiceScopeFactory>(),
            new TaskDefinitionCatalog(),
            new TaskHandlerRegistry(),
            new SpoolAdmissionController(() => 0L, () => long.MaxValue),
            provider.GetRequiredService<ILogger<UnifiedTaskScheduler>>(),
            deletionMarkers: _markers
        );

    private static void EnsureCreated(ServiceProvider provider)
    {
        using IServiceScope scope = provider.CreateScope();
        ApplicationDbContext db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        db.Database.EnsureCreated();
    }

    private static async Task<PersistedTask> EnqueueLastAsync(
        ServiceProvider provider,
        TaskQueue queue,
        BaseTask data,
        CancellationToken ct
    )
    {
        await queue.EnqueueAsync(data);
        // The queue just inserted this task; the highest id is the row it wrote.
        using IServiceScope scope = provider.CreateScope();
        ApplicationDbContext db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        return await db.PersistedTasks.AsNoTracking().OrderByDescending(t => t.Id).FirstAsync(ct);
    }

    private static async Task SetStatusAsync(
        ServiceProvider provider,
        int id,
        PersistedTaskStatus status,
        CancellationToken ct
    )
    {
        using IServiceScope scope = provider.CreateScope();
        ApplicationDbContext db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await db
            .PersistedTasks.Where(t => t.Id == id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(t => t.Status, status), ct);
    }

    private static async Task<PersistedTask?> FindTaskAsync(
        ServiceProvider provider,
        int id,
        CancellationToken ct
    )
    {
        using IServiceScope scope = provider.CreateScope();
        ApplicationDbContext db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        return await db.PersistedTasks.AsNoTracking().FirstOrDefaultAsync(t => t.Id == id, ct);
    }

    /// <summary>
    ///     Simulates a concurrent <see cref="TaskPersistenceService.ClaimTaskAsync" /> winning the
    ///     race between the cancel's Pending read and its conditional DELETE: right before the
    ///     DELETE command executes, the row is flipped to Processing on the same connection.
    /// </summary>
    private sealed class ClaimBeforeDeleteInterceptor(int taskId) : DbCommandInterceptor
    {
        public int TaskId { get; set; } = taskId;

        public bool Enabled { get; set; }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            if (
                Enabled
                && command.CommandText is not null
                && command.CommandText.Contains("DELETE FROM", StringComparison.OrdinalIgnoreCase)
                && command.CommandText.Contains(
                    "PersistedTasks",
                    StringComparison.OrdinalIgnoreCase
                )
            )
            {
                // Status is stored as text (HasConversion<string>); the guarded claim only
                // matches a row that is still Pending.
                using DbCommand claim = command.Connection.CreateCommand();
                claim.CommandText =
                    "UPDATE \"PersistedTasks\" SET \"Status\" = 'Processing' WHERE \"Id\" = @taskId AND \"Status\" = 'Pending'";
                DbParameter parameter = claim.CreateParameter();
                parameter.ParameterName = "@taskId";
                parameter.Value = TaskId;
                claim.Parameters.Add(parameter);
                claim.ExecuteNonQuery();
            }

            return new ValueTask<InterceptionResult<int>>(result);
        }
    }
}
