using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.BackgroundTaskQueue;

/// <summary>
///     Race coverage for the conditional removal deletes of <see cref="TaskQueue" />: the delete
///     is a single <c>DELETE ... WHERE Id = ? AND Status = ...</c>, so a concurrent remover or
///     claim between the policy read and the delete affects zero rows instead of deleting a row
///     the policy rejected. The races are injected deterministically by an interceptor that runs
///     on the same connection immediately before the conditional delete executes.
/// </summary>
public class TaskQueueRemovalConcurrencyTests : IAsyncDisposable
{
    private readonly RaceBeforeDeleteInterceptor _interceptor = new();
    private readonly string _dbFile;
    private readonly ServiceProvider _provider;
    private readonly TaskQueue _taskQueue;

    public TaskQueueRemovalConcurrencyTests()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        _dbFile = Path.Combine(Path.GetTempPath(), $"taskqueue-concurrency-{Guid.NewGuid():N}.db");
        services.AddDbContext<ApplicationDbContext>(options =>
            options.UseSqlite($"Data Source={_dbFile}").AddInterceptors(_interceptor)
        );

        var cleanup = Substitute.For<IQueueCleanup>();
        cleanup.CleanupAsync().Returns(Task.FromResult<IReadOnlyList<int>>(Array.Empty<int>()));
        services.AddScoped<IQueueCleanup>(_ => cleanup);

        _provider = services.BuildServiceProvider();
        using (var scope = _provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.Database.EnsureCreated();
        }

        _taskQueue = new TaskQueue(
            _provider.GetRequiredService<IServiceScopeFactory>(),
            _provider.GetRequiredService<ILogger<TaskQueue>>()
        );
    }

    public async ValueTask DisposeAsync()
    {
        await _provider.DisposeAsync();
        SqliteConnection.ClearAllPools();
        try
        {
            File.Delete(_dbFile);
        }
        catch (IOException)
        {
            // Best-effort cleanup of the temp database.
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RemoveTaskAsync_WhenRowDeletedBeforeConditionalDelete_DoesNotThrowAndRowStaysGone()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int id = await SeedTaskAsync();

        // Simulate a concurrent remover (another call or QueueCleanup) deleting the row after the
        // policy read but before the conditional delete runs: the delete affects zero rows, the
        // row is gone, so the removal must succeed and still announce.
        _interceptor.Enabled = true;
        _interceptor.Mode = RaceMode.Delete;
        _interceptor.IdsToRace.Add(id);
        List<int> removedIds = [];
        _taskQueue.TaskRemoved += t =>
        {
            removedIds.Add(t.Id);
            return Task.CompletedTask;
        };

        Exception? exception;
        try
        {
            exception = await Record.ExceptionAsync(() =>
                _taskQueue.RemoveTaskAsync(new PersistedTask { Id = id })
            );
        }
        finally
        {
            _interceptor.Enabled = false;
            _interceptor.Mode = RaceMode.None;
            _interceptor.IdsToRace.Clear();
        }

        Assert.Null(exception);
        Assert.Null(await FindTaskAsync(id, ct));
        Assert.Equal([id], removedIds);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RemoveTasksAsync_WhenRowsDeletedBeforeConditionalDelete_DoesNotThrowAndRowsStayGone()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int first = await SeedTaskAsync();
        int second = await SeedTaskAsync();

        using var scope = _provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        List<PersistedTask> tasks = await db
            .PersistedTasks.AsNoTracking()
            .Where(t => t.Id == first || t.Id == second)
            .ToListAsync(ct);

        _interceptor.Enabled = true;
        _interceptor.Mode = RaceMode.Delete;
        _interceptor.IdsToRace.Add(first);
        _interceptor.IdsToRace.Add(second);
        Exception? exception;
        try
        {
            exception = await Record.ExceptionAsync(() => _taskQueue.RemoveTasksAsync(tasks));
        }
        finally
        {
            _interceptor.Enabled = false;
            _interceptor.Mode = RaceMode.None;
            _interceptor.IdsToRace.Clear();
        }

        Assert.Null(exception);
        Assert.Null(await FindTaskAsync(first, ct));
        Assert.Null(await FindTaskAsync(second, ct));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RemoveTasksAsync_WhenOnlySubsetRaced_RemovesRemainingRowsAndClearsMemory()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        // A concurrent remover that only takes one row of a batch must not keep the remaining
        // rows in the database while memory drops them all.
        await _taskQueue.EnqueueAsync(new LoggingTask { Message = "a" });
        await _taskQueue.EnqueueAsync(new LoggingTask { Message = "b" });
        await _taskQueue.EnqueueAsync(new LoggingTask { Message = "c" });
        List<PersistedTask> tasks = _taskQueue.GetStandardSnapshot().ToList();
        Assert.Equal(3, tasks.Count);

        int racedId = tasks[1].Id;
        var removedIds = new ConcurrentBag<int>();
        _taskQueue.TaskRemoved += task =>
        {
            removedIds.Add(task.Id);
            return Task.CompletedTask;
        };

        _interceptor.Enabled = true;
        _interceptor.Mode = RaceMode.Delete;
        _interceptor.IdsToRace.Add(racedId);
        Exception? exception;
        try
        {
            exception = await Record.ExceptionAsync(() => _taskQueue.RemoveTasksAsync(tasks));
        }
        finally
        {
            _interceptor.Enabled = false;
            _interceptor.Mode = RaceMode.None;
            _interceptor.IdsToRace.Clear();
        }

        // The raced row was already gone; the other two must still be deleted.
        Assert.Null(exception);
        foreach (PersistedTask task in tasks)
        {
            Assert.Null(await FindTaskAsync(task.Id, ct));
        }

        Assert.Empty(_taskQueue.GetStandardSnapshot());
        Assert.Equal(3, removedIds.Distinct().Count());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RemoveTaskAsync_ConcurrentCalls_DoNotThrowAndRowIsGone()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int id = await SeedTaskAsync();

        var errors = new ConcurrentBag<Exception>();
        using var barrier = new Barrier(2);

        async Task RemoveAsync()
        {
            barrier.SignalAndWait();
            try
            {
                await _taskQueue.RemoveTaskAsync(new PersistedTask { Id = id });
            }
            catch (Exception ex)
            {
                errors.Add(ex);
            }
        }

        await Task.WhenAll(Task.Run(RemoveAsync, ct), Task.Run(RemoveAsync, ct))
            .WaitAsync(TimeSpan.FromSeconds(30), ct);

        Assert.Empty(errors);
        Assert.Null(await FindTaskAsync(id, ct));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RemoveTaskAsync_WhenRowClaimedBeforeConditionalDelete_ThrowsAndKeepsRowAndMemory()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        // The claim race the conditional delete exists for: a concurrent claim to Processing
        // between the policy read and the delete must not delete the claimed row.
        PersistedTask task = await EnqueueLastAsync(new LoggingTask { Message = "x" }, ct);

        _interceptor.Enabled = true;
        _interceptor.Mode = RaceMode.Claim;
        _interceptor.IdsToRace.Add(task.Id);
        List<int> removedIds = [];
        _taskQueue.TaskRemoved += t =>
        {
            removedIds.Add(t.Id);
            return Task.CompletedTask;
        };

        Exception? exception = await Record.ExceptionAsync(() => _taskQueue.RemoveTaskAsync(task));
        _interceptor.Enabled = false;
        _interceptor.Mode = RaceMode.None;
        _interceptor.IdsToRace.Clear();

        // The row survived the delete in its new state: the removal must refuse rather than
        // delete it, keep the in-memory copy and not announce a removal.
        Assert.NotNull(exception);
        Assert.IsType<InvalidOperationException>(exception);
        PersistedTask? row = await FindTaskAsync(task.Id, ct);
        Assert.NotNull(row);
        Assert.Equal(PersistedTaskStatus.Processing, row!.Status);
        Assert.Contains(_taskQueue.GetStandardSnapshot(), t => t.Id == task.Id);
        Assert.Empty(removedIds);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RemoveTasksAsync_WhenRowClaimedBeforeConditionalDelete_LeavesClaimedTaskInMemory()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await _taskQueue.EnqueueAsync(new LoggingTask { Message = "a" });
        await _taskQueue.EnqueueAsync(new LoggingTask { Message = "b" });
        List<PersistedTask> tasks = _taskQueue.GetStandardSnapshot().ToList();
        Assert.Equal(2, tasks.Count);

        int claimedId = tasks[1].Id;
        var removedIds = new ConcurrentBag<int>();
        _taskQueue.TaskRemoved += task =>
        {
            removedIds.Add(task.Id);
            return Task.CompletedTask;
        };

        _interceptor.Enabled = true;
        _interceptor.Mode = RaceMode.Claim;
        _interceptor.IdsToRace.Add(claimedId);
        Exception? exception;
        try
        {
            exception = await Record.ExceptionAsync(() => _taskQueue.RemoveTasksAsync(tasks));
        }
        finally
        {
            _interceptor.Enabled = false;
            _interceptor.Mode = RaceMode.None;
            _interceptor.IdsToRace.Clear();
        }

        Assert.Null(exception);
        // The claimed row changed state after the removal check: it stays in the database and in
        // memory, and only the uncontested row is announced as removed.
        PersistedTask? claimedRow = await FindTaskAsync(claimedId, ct);
        Assert.NotNull(claimedRow);
        Assert.Equal(PersistedTaskStatus.Processing, claimedRow!.Status);
        Assert.Contains(_taskQueue.GetStandardSnapshot(), t => t.Id == claimedId);
        Assert.DoesNotContain(_taskQueue.GetStandardSnapshot(), t => t.Id != claimedId);
        Assert.Equal([tasks[0].Id], removedIds);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RemoveTasksAsync_WhenDeletesKeepThrowing_LeavesTasksInMemory()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        // Regression guard: when a delete keeps failing, the batch removal must not clear memory
        // or announce removals, so the surviving rows cannot reappear (or vanish from the UI) on
        // restart.
        await _taskQueue.EnqueueAsync(new LoggingTask { Message = "a" });
        await _taskQueue.EnqueueAsync(new LoggingTask { Message = "b" });
        List<PersistedTask> tasks = _taskQueue.GetStandardSnapshot().ToList();
        Assert.Equal(2, tasks.Count);

        var removedIds = new ConcurrentBag<int>();
        _taskQueue.TaskRemoved += task =>
        {
            removedIds.Add(task.Id);
            return Task.CompletedTask;
        };

        _interceptor.Enabled = true;
        _interceptor.ThrowOnDelete = true;
        Exception? exception;
        try
        {
            exception = await Record.ExceptionAsync(() => _taskQueue.RemoveTasksAsync(tasks));
        }
        finally
        {
            _interceptor.Enabled = false;
            _interceptor.ThrowOnDelete = false;
        }

        Assert.Null(exception);
        // Every delete failed, so no row is confirmed gone: the tasks must stay in memory and must
        // not be announced as removed.
        Assert.Equal(2, _taskQueue.GetStandardSnapshot().Count);
        Assert.Empty(removedIds);
        foreach (PersistedTask task in tasks)
        {
            Assert.NotNull(await FindTaskAsync(task.Id, ct));
        }
    }

    private async Task<int> SeedTaskAsync()
    {
        using var scope = _provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        int order = await db.PersistedTasks.CountAsync(TestContext.Current.CancellationToken) + 1;
        var task = new PersistedTask
        {
            Data = new LoggingTask { Message = "seed" },
            Status = PersistedTaskStatus.Pending,
            Order = order,
        };
        db.PersistedTasks.Add(task);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        return task.Id;
    }

    private async Task<PersistedTask> EnqueueLastAsync(BaseTask data, CancellationToken ct)
    {
        await _taskQueue.EnqueueAsync(data);
        using var scope = _provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        return await db.PersistedTasks.AsNoTracking().OrderByDescending(t => t.Id).FirstAsync(ct);
    }

    private async Task<PersistedTask?> FindTaskAsync(int id, CancellationToken ct)
    {
        using var scope = _provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        return await db.PersistedTasks.AsNoTracking().FirstOrDefaultAsync(t => t.Id == id, ct);
    }

    private enum RaceMode
    {
        None,

        /// <summary>Delete the raced rows on the same connection before the conditional delete.</summary>
        Delete,

        /// <summary>Claim the raced rows (Pending → Processing) before the conditional delete.</summary>
        Claim,
    }

    /// <summary>
    ///     Races the rows the queue's conditional removal delete is about to run, on the same
    ///     connection immediately before the delete executes: deleting them makes the conditional
    ///     delete affect zero rows with the row already gone, claiming them (Pending →
    ///     Processing) makes it affect zero rows with the row surviving, and throwing makes the
    ///     delete itself fail. Targeting a subset reproduces a race that only takes part of a
    ///     batch.
    /// </summary>
    private sealed class RaceBeforeDeleteInterceptor : DbCommandInterceptor
    {
        public bool Enabled { get; set; }

        public RaceMode Mode { get; set; } = RaceMode.None;

        /// <summary>
        ///     When non-empty, only these ids are raced; otherwise every id the intercepted delete
        ///     command targets is raced.
        /// </summary>
        public HashSet<int> IdsToRace { get; } = new();

        /// <summary>
        ///     When set, every intercepted conditional delete throws without running, simulating a
        ///     delete that can never make progress.
        /// </summary>
        public bool ThrowOnDelete { get; set; }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            bool isRemovalDelete =
                command.CommandText.Contains("DELETE", StringComparison.OrdinalIgnoreCase)
                && command.CommandText.Contains("PersistedTasks", StringComparison.Ordinal);

            if (Enabled && isRemovalDelete)
            {
                if (ThrowOnDelete)
                {
                    throw new InvalidOperationException("Simulated delete failure.");
                }

                List<int> ids = IdsToRace.Count > 0 ? IdsToRace.ToList() : TargetedIds(command);

                if (command.Connection is { } connection && ids.Count > 0)
                {
                    if (connection.State != ConnectionState.Open)
                    {
                        await connection.OpenAsync(cancellationToken);
                    }

                    foreach (int id in ids)
                    {
                        await using DbCommand race = connection.CreateCommand();
                        race.CommandText =
                            Mode == RaceMode.Claim
                                ? "UPDATE PersistedTasks SET Status = 1 WHERE Id = $id"
                                : "DELETE FROM PersistedTasks WHERE Id = $id";
                        DbParameter parameter = race.CreateParameter();
                        parameter.ParameterName = "$id";
                        parameter.Value = id;
                        race.Parameters.Add(parameter);
                        await race.ExecuteNonQueryAsync(cancellationToken);
                    }
                }
            }

            return await base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }

        /// <summary>
        ///     The row ids the conditional delete command targets: EF names the id parameter
        ///     <c>@id</c> (a retry-exhausted Failed row adds <c>@retryCount</c>, which is not an
        ///     id).
        /// </summary>
        private static List<int> TargetedIds(DbCommand command)
        {
            List<int> ids = [];
            foreach (DbParameter parameter in command.Parameters)
            {
                string name = parameter.ParameterName.TrimStart('@', '$');
                if (
                    name.Equals("id", StringComparison.OrdinalIgnoreCase)
                    && parameter.Value is int id
                )
                {
                    ids.Add(id);
                }
            }

            return ids;
        }
    }
}
