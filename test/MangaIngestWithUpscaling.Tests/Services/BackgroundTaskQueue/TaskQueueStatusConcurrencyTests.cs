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
///     Exercises the compare-and-set semantics of <see cref="TaskQueue.RetryAsync" />,
///     <see cref="TaskQueue.ReorderTaskAsync" /> and
///     <see cref="TaskQueue.ReplayPendingOrFailed" /> on SQLite. A row that disappears or changes
///     concurrently must not make these methods throw, resurrect a terminal task, or leave a ghost
///     entry in the in-memory queues.
/// </summary>
public class TaskQueueStatusConcurrencyTests : IAsyncDisposable
{
    private readonly DeleteRowBeforeUpdateInterceptor _deleteBeforeUpdate = new();
    private readonly string _dbFile;
    private readonly ServiceProvider _provider;
    private readonly TaskQueue _taskQueue;

    public TaskQueueStatusConcurrencyTests()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        _dbFile = Path.Combine(Path.GetTempPath(), $"taskqueue-status-{Guid.NewGuid():N}.db");
        services.AddDbContext<ApplicationDbContext>(options =>
            options.UseSqlite($"Data Source={_dbFile}").AddInterceptors(_deleteBeforeUpdate)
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
    public async Task RetryAsync_WhenFailedRowExists_ResetsToPendingSignalsAndNotifies()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int id = await SeedTaskAsync(PersistedTaskStatus.Failed, ct);
        var detached = await LoadDetachedAsync(id, ct);
        var notified = new List<PersistedTask>();
        _taskQueue.TaskEnqueuedOrChanged += task =>
        {
            notified.Add(task);
            return Task.CompletedTask;
        };

        await _taskQueue.RetryAsync(detached);

        Assert.Equal(PersistedTaskStatus.Pending, await GetStatusAsync(id, ct));
        Assert.Equal(PersistedTaskStatus.Pending, detached.Status);
        Assert.Contains(_taskQueue.GetStandardSnapshot(), t => t.Id == id);
        Assert.True(_taskQueue.StandardReader.TryRead(out _));
        PersistedTask raised = Assert.Single(notified);
        Assert.Equal(id, raised.Id);
        Assert.Equal(PersistedTaskStatus.Pending, raised.Status);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RetryAsync_WhenRowDeletedConcurrently_DoesNotThrowSignalOrMutateTask()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int id = await SeedTaskAsync(PersistedTaskStatus.Failed, ct);
        var detached = await LoadDetachedAsync(id, ct);
        await DeleteRowAsync(id, ct);

        var notified = new List<PersistedTask>();
        _taskQueue.TaskEnqueuedOrChanged += task =>
        {
            notified.Add(task);
            return Task.CompletedTask;
        };

        Exception? exception = await Record.ExceptionAsync(() => _taskQueue.RetryAsync(detached));

        Assert.Null(exception);
        Assert.Equal(PersistedTaskStatus.Failed, detached.Status);
        Assert.Empty(notified);
        Assert.Empty(_taskQueue.GetStandardSnapshot());
        Assert.False(_taskQueue.StandardReader.TryRead(out _));
        Assert.False(_taskQueue.UpscaleReader.TryRead(out _));
        Assert.Null(await FindTaskAsync(id, ct));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RetryAsync_WhenRowIsCompleted_DoesNotResurrectIt()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int id = await SeedTaskAsync(PersistedTaskStatus.Completed, ct);
        // Simulate a stale UI object that still believes the task is Failed.
        var stale = new PersistedTask
        {
            Id = id,
            Order = 1,
            Status = PersistedTaskStatus.Failed,
            Data = new LoggingTask { Message = "completed", RetryFor = 1 },
        };

        var notified = new List<PersistedTask>();
        _taskQueue.TaskEnqueuedOrChanged += task =>
        {
            notified.Add(task);
            return Task.CompletedTask;
        };

        Exception? exception = await Record.ExceptionAsync(() => _taskQueue.RetryAsync(stale));

        Assert.Null(exception);
        Assert.Equal(PersistedTaskStatus.Completed, await GetStatusAsync(id, ct));
        Assert.Equal(PersistedTaskStatus.Failed, stale.Status);
        Assert.Empty(notified);
        Assert.Empty(_taskQueue.GetStandardSnapshot());
        Assert.False(_taskQueue.StandardReader.TryRead(out _));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RetryAsync_WhenRowIsCanceled_ResetsToPendingSignalsAndNotifies()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int id = await SeedTaskAsync(PersistedTaskStatus.Canceled, ct);
        PersistedTask detached = await LoadDetachedAsync(id, ct);
        var notified = new List<PersistedTask>();
        _taskQueue.TaskEnqueuedOrChanged += task =>
        {
            notified.Add(task);
            return Task.CompletedTask;
        };

        await _taskQueue.RetryAsync(detached);

        Assert.Equal(PersistedTaskStatus.Pending, await GetStatusAsync(id, ct));
        Assert.Equal(PersistedTaskStatus.Pending, detached.Status);
        Assert.Contains(_taskQueue.GetStandardSnapshot(), t => t.Id == id);
        Assert.True(_taskQueue.StandardReader.TryRead(out _));
        PersistedTask raised = Assert.Single(notified);
        Assert.Equal(id, raised.Id);
        Assert.Equal(PersistedTaskStatus.Pending, raised.Status);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ReorderTaskAsync_WhenRowExists_UpdatesDatabaseMemoryAndNotifies()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await _taskQueue.EnqueueAsync(new LoggingTask { Message = "reorder" });
        PersistedTask task = Assert.Single(_taskQueue.GetStandardSnapshot());
        var notified = new List<PersistedTask>();
        _taskQueue.TaskEnqueuedOrChanged += changed =>
        {
            notified.Add(changed);
            return Task.CompletedTask;
        };

        await _taskQueue.ReorderTaskAsync(task, -5);

        Assert.Equal(-5, (await FindTaskAsync(task.Id, ct))!.Order);
        PersistedTask snapshot = Assert.Single(_taskQueue.GetStandardSnapshot());
        Assert.Equal(-5, snapshot.Order);
        PersistedTask raised = Assert.Single(notified);
        Assert.Equal(task.Id, raised.Id);
        Assert.Equal(-5, raised.Order);
        Assert.Equal(-5, _taskQueue.DequeueStandard()!.Order);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ReorderTaskAsync_WhenRowDeletedConcurrently_DoesNotThrowOrLeaveGhostEntry()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await _taskQueue.EnqueueAsync(new LoggingTask { Message = "ghost" });
        PersistedTask task = Assert.Single(_taskQueue.GetStandardSnapshot());
        int originalOrder = task.Order;
        await DeleteRowAsync(task.Id, ct);

        var notified = new List<PersistedTask>();
        _taskQueue.TaskEnqueuedOrChanged += changed =>
        {
            notified.Add(changed);
            return Task.CompletedTask;
        };

        Exception? exception = await Record.ExceptionAsync(() =>
            _taskQueue.ReorderTaskAsync(task, 0)
        );

        Assert.Null(exception);
        Assert.Equal(originalOrder, task.Order);
        PersistedTask snapshot = Assert.Single(_taskQueue.GetStandardSnapshot());
        Assert.Equal(task.Id, snapshot.Id);
        Assert.Equal(originalOrder, snapshot.Order);
        Assert.Empty(notified);
        Assert.Null(await FindTaskAsync(task.Id, ct));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ReplayPendingOrFailed_WithFailedTask_ResetsPendingSignalsAndNotifies()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int id = await SeedTaskAsync(PersistedTaskStatus.Failed, ct);
        var notified = new List<PersistedTask>();
        _taskQueue.TaskEnqueuedOrChanged += task =>
        {
            notified.Add(task);
            return Task.CompletedTask;
        };

        await _taskQueue.ReplayPendingOrFailed(ct);

        Assert.Equal(PersistedTaskStatus.Pending, await GetStatusAsync(id, ct));
        Assert.Contains(_taskQueue.GetStandardSnapshot(), t => t.Id == id);
        Assert.True(_taskQueue.StandardReader.TryRead(out _));
        PersistedTask raised = Assert.Single(notified);
        Assert.Equal(id, raised.Id);
        Assert.Equal(PersistedTaskStatus.Pending, raised.Status);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ReplayPendingOrFailed_WithMixedPendingAndFailed_EnqueuesBothAndNotifiesFailed()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int failedId = await SeedTaskAsync(PersistedTaskStatus.Failed, ct, order: 1);
        int pendingId = await SeedTaskAsync(PersistedTaskStatus.Pending, ct, order: 2);
        var notified = new List<PersistedTask>();
        _taskQueue.TaskEnqueuedOrChanged += task =>
        {
            notified.Add(task);
            return Task.CompletedTask;
        };

        await _taskQueue.ReplayPendingOrFailed(ct);

        Assert.Equal(PersistedTaskStatus.Pending, await GetStatusAsync(failedId, ct));
        Assert.Equal(PersistedTaskStatus.Pending, await GetStatusAsync(pendingId, ct));
        Assert.Equal(2, _taskQueue.GetStandardSnapshot().Count);
        Assert.True(_taskQueue.StandardReader.TryRead(out _));
        Assert.True(_taskQueue.StandardReader.TryRead(out _));
        Assert.False(_taskQueue.StandardReader.TryRead(out _));
        PersistedTask raised = Assert.Single(notified);
        Assert.Equal(failedId, raised.Id);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ReplayPendingOrFailed_WhenFailedRowDeletedBeforeReplay_DoesNotThrowOrEnqueue()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int id = await SeedTaskAsync(PersistedTaskStatus.Failed, ct);
        await DeleteRowAsync(id, ct);
        var notified = new List<PersistedTask>();
        _taskQueue.TaskEnqueuedOrChanged += task =>
        {
            notified.Add(task);
            return Task.CompletedTask;
        };

        Exception? exception = await Record.ExceptionAsync(() =>
            _taskQueue.ReplayPendingOrFailed(ct)
        );

        Assert.Null(exception);
        Assert.Empty(notified);
        Assert.Empty(_taskQueue.GetStandardSnapshot());
        Assert.False(_taskQueue.StandardReader.TryRead(out _));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ReplayPendingOrFailed_WhenFailedRowBecomesTerminalBeforeReplay_DoesNotResurrectIt()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int id = await SeedTaskAsync(PersistedTaskStatus.Failed, ct);
        using (var scope = _provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            PersistedTask row = await db.PersistedTasks.FirstAsync(t => t.Id == id, ct);
            row.Status = PersistedTaskStatus.Completed;
            await db.SaveChangesAsync(ct);
        }

        var notified = new List<PersistedTask>();
        _taskQueue.TaskEnqueuedOrChanged += task =>
        {
            notified.Add(task);
            return Task.CompletedTask;
        };

        await _taskQueue.ReplayPendingOrFailed(ct);

        Assert.Equal(PersistedTaskStatus.Completed, await GetStatusAsync(id, ct));
        Assert.Empty(notified);
        Assert.Empty(_taskQueue.GetStandardSnapshot());
        Assert.False(_taskQueue.StandardReader.TryRead(out _));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ReplayPendingOrFailed_WhenFailedRowDeletedBetweenLoadAndUpdate_SkipsOnlyThatTask()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int racedId = await SeedTaskAsync(PersistedTaskStatus.Failed, ct, order: 1);
        int survivingId = await SeedTaskAsync(PersistedTaskStatus.Failed, ct, order: 2);
        var notified = new List<PersistedTask>();
        _taskQueue.TaskEnqueuedOrChanged += task =>
        {
            notified.Add(task);
            return Task.CompletedTask;
        };

        // Delete the first row just before its conditional UPDATE runs, reproducing a concurrent
        // delete between the candidate SELECT and the ExecuteUpdate.
        _deleteBeforeUpdate.TaskIdToDelete = racedId;
        Exception? exception;
        try
        {
            exception = await Record.ExceptionAsync(() => _taskQueue.ReplayPendingOrFailed(ct));
        }
        finally
        {
            _deleteBeforeUpdate.TaskIdToDelete = null;
        }

        Assert.Null(exception);
        Assert.Null(await FindTaskAsync(racedId, ct));
        Assert.Equal(PersistedTaskStatus.Pending, await GetStatusAsync(survivingId, ct));
        PersistedTask snapshot = Assert.Single(_taskQueue.GetStandardSnapshot());
        Assert.Equal(survivingId, snapshot.Id);
        Assert.True(_taskQueue.StandardReader.TryRead(out _));
        Assert.False(_taskQueue.StandardReader.TryRead(out _));
        PersistedTask raised = Assert.Single(notified);
        Assert.Equal(survivingId, raised.Id);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ReplayPendingOrFailed_WhenUpdateFailsMidLoop_KeepsFirstTransitionEnqueuedAndSignaled()
    {
        await AssertMidLoopFailureKeepsFirstTransitionAsync(
            new InvalidOperationException("simulated update failure")
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ReplayPendingOrFailed_WhenCanceledMidLoop_KeepsFirstTransitionEnqueuedAndSignaled()
    {
        await AssertMidLoopFailureKeepsFirstTransitionAsync(
            new OperationCanceledException("simulated cancellation")
        );
    }

    private async Task AssertMidLoopFailureKeepsFirstTransitionAsync(Exception failure)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int firstId = await SeedTaskAsync(PersistedTaskStatus.Failed, ct, order: 1);
        int secondId = await SeedTaskAsync(PersistedTaskStatus.Failed, ct, order: 2);
        var notified = new List<PersistedTask>();
        _taskQueue.TaskEnqueuedOrChanged += task =>
        {
            notified.Add(task);
            return Task.CompletedTask;
        };

        _deleteBeforeUpdate.UpdatesToPassBeforeFailure = 1;
        _deleteBeforeUpdate.FailureException = failure;
        Exception? thrown;
        try
        {
            thrown = await Record.ExceptionAsync(() => _taskQueue.ReplayPendingOrFailed(ct));
        }
        finally
        {
            _deleteBeforeUpdate.ResetFailure();
        }

        Assert.Same(failure, thrown);

        // The first CAS already succeeded and was mirrored/signaled/notified before the failure.
        Assert.Equal(PersistedTaskStatus.Pending, await GetStatusAsync(firstId, ct));
        PersistedTask snapshot = Assert.Single(_taskQueue.GetStandardSnapshot());
        Assert.Equal(firstId, snapshot.Id);
        Assert.True(_taskQueue.StandardReader.TryRead(out _));
        Assert.False(_taskQueue.StandardReader.TryRead(out _));
        PersistedTask raised = Assert.Single(notified);
        Assert.Equal(firstId, raised.Id);
        Assert.Equal(PersistedTaskStatus.Pending, raised.Status);

        // The second update failed before transitioning; it stays Failed and is not enqueued.
        Assert.Equal(PersistedTaskStatus.Failed, await GetStatusAsync(secondId, ct));
        Assert.DoesNotContain(_taskQueue.GetStandardSnapshot(), t => t.Id == secondId);
    }

    private async Task<int> SeedTaskAsync(
        PersistedTaskStatus status,
        CancellationToken cancellationToken,
        int order = 1
    )
    {
        using var scope = _provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var task = new PersistedTask
        {
            Data = new LoggingTask { Message = "seed", RetryFor = 1 },
            Status = status,
            Order = order,
            RetryCount = 0,
        };
        db.PersistedTasks.Add(task);
        await db.SaveChangesAsync(cancellationToken);
        return task.Id;
    }

    private async Task<PersistedTask> LoadDetachedAsync(int id, CancellationToken cancellationToken)
    {
        using var scope = _provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        return await db
            .PersistedTasks.AsNoTracking()
            .FirstAsync(t => t.Id == id, cancellationToken);
    }

    private async Task<PersistedTask?> FindTaskAsync(int id, CancellationToken cancellationToken)
    {
        using var scope = _provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        return await db
            .PersistedTasks.AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == id, cancellationToken);
    }

    private async Task<PersistedTaskStatus> GetStatusAsync(
        int id,
        CancellationToken cancellationToken
    )
    {
        PersistedTask? task = await FindTaskAsync(id, cancellationToken);
        Assert.NotNull(task);
        return task.Status;
    }

    private async Task DeleteRowAsync(int id, CancellationToken cancellationToken)
    {
        using var scope = _provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await db.PersistedTasks.Where(t => t.Id == id).ExecuteDeleteAsync(cancellationToken);
    }

    /// <summary>
    ///     Deletes a configured row on the same connection immediately before an
    ///     <c>UPDATE PersistedTasks</c> statement runs, making the conditional update affect zero
    ///     rows without relying on timing.
    /// </summary>
    private sealed class DeleteRowBeforeUpdateInterceptor : DbCommandInterceptor
    {
        private int _updateCount;

        public int? TaskIdToDelete { get; set; }

        /// <summary>
        ///     When non-negative, this many <c>UPDATE PersistedTasks</c> statements pass and the next
        ///     one throws <see cref="FailureException" />.
        /// </summary>
        public int UpdatesToPassBeforeFailure { get; set; } = -1;

        public Exception? FailureException { get; set; }

        public void ResetFailure()
        {
            UpdatesToPassBeforeFailure = -1;
            FailureException = null;
            _updateCount = 0;
        }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            bool isUpdate =
                command.CommandText.Contains("UPDATE", StringComparison.OrdinalIgnoreCase)
                && command.CommandText.Contains("PersistedTasks", StringComparison.Ordinal);

            if (isUpdate && UpdatesToPassBeforeFailure >= 0)
            {
                if (_updateCount >= UpdatesToPassBeforeFailure)
                {
                    throw FailureException
                        ?? new InvalidOperationException("Simulated update failure.");
                }

                _updateCount++;
            }

            int? id = TaskIdToDelete;
            if (isUpdate && id.HasValue)
            {
                TaskIdToDelete = null;
                if (command.Connection is { } connection)
                {
                    if (connection.State != ConnectionState.Open)
                    {
                        await connection.OpenAsync(cancellationToken);
                    }

                    await using DbCommand delete = connection.CreateCommand();
                    delete.CommandText = "DELETE FROM PersistedTasks WHERE Id = $id";
                    DbParameter parameter = delete.CreateParameter();
                    parameter.ParameterName = "$id";
                    parameter.Value = id.Value;
                    delete.Parameters.Add(parameter);
                    await delete.ExecuteNonQueryAsync(cancellationToken);
                }
            }

            return await base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
