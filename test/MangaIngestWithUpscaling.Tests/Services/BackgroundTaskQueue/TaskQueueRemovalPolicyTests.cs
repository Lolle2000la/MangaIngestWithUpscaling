using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.BackgroundTaskQueue;

/// <summary>
///     Coverage for the removal policy of <see cref="ITaskQueue.RemoveTaskAsync" /> and
///     <see cref="ITaskQueue.RemoveTasksAsync" />: a Processing task must be cancelled first and a
///     Pending task whose type refuses pending cancellation must not be deleted out from under its
///     future run, while cancellable pending and terminal rows are removable.
/// </summary>
public class TaskQueueRemovalPolicyTests : IAsyncDisposable
{
    private readonly string _dbFile;
    private readonly ServiceProvider _provider;
    private readonly TaskQueue _taskQueue;

    public TaskQueueRemovalPolicyTests()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        _dbFile = Path.Combine(
            Path.GetTempPath(),
            $"taskqueue-removal-policy-{Guid.NewGuid():N}.db"
        );
        services.AddDbContext<ApplicationDbContext>(options =>
            options.UseSqlite($"Data Source={_dbFile}")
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
    public async Task RemoveTaskAsync_Processing_ThrowsAndKeepsRowAndMemory()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        PersistedTask task = await EnqueueLastAsync(new LoggingTask { Message = "x" }, ct);
        await SetStatusAsync(task.Id, PersistedTaskStatus.Processing, ct);

        List<int> removedIds = [];
        _taskQueue.TaskRemoved += t =>
        {
            removedIds.Add(t.Id);
            return Task.CompletedTask;
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() => _taskQueue.RemoveTaskAsync(task));

        PersistedTask? row = await FindTaskAsync(task.Id, ct);
        Assert.NotNull(row);
        Assert.Equal(PersistedTaskStatus.Processing, row!.Status);
        Assert.Contains(_taskQueue.GetStandardSnapshot(), t => t.Id == task.Id);
        Assert.Empty(removedIds);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RemoveTaskAsync_PendingNonCancellable_ThrowsAndKeepsRowAndMemory()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        // A task type that refuses pending cancellation cannot be removed while it is still
        // waiting: removing it would take its future run out from under the queue.
        PersistedTask task = await EnqueueLastAsync(
            new LoggingTask { Message = "x", CanCancelPending = false },
            ct
        );

        await Assert.ThrowsAsync<InvalidOperationException>(() => _taskQueue.RemoveTaskAsync(task));

        PersistedTask? row = await FindTaskAsync(task.Id, ct);
        Assert.NotNull(row);
        Assert.Equal(PersistedTaskStatus.Pending, row!.Status);
        Assert.Contains(_taskQueue.GetStandardSnapshot(), t => t.Id == task.Id);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RemoveTaskAsync_PendingDeleteMangaTask_RemovesRowMemoryAndAnnounces()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        // A queued deletion has not touched any files yet, so it stays removable until execution
        // begins (the running deletion is the non-cancellable phase).
        PersistedTask task = await EnqueueLastAsync(
            new DeleteMangaTask(mangaId: 1, deleteOriginalFiles: true, deleteUpscaledFiles: true),
            ct
        );

        List<int> removedIds = [];
        _taskQueue.TaskRemoved += t =>
        {
            removedIds.Add(t.Id);
            return Task.CompletedTask;
        };

        await _taskQueue.RemoveTaskAsync(task);

        Assert.Null(await FindTaskAsync(task.Id, ct));
        Assert.Empty(_taskQueue.GetStandardSnapshot());
        Assert.Equal([task.Id], removedIds);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RemoveTaskAsync_PendingCancellable_RemovesRowMemoryAndAnnounces()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        PersistedTask task = await EnqueueLastAsync(new LoggingTask { Message = "x" }, ct);

        List<int> removedIds = [];
        _taskQueue.TaskRemoved += t =>
        {
            removedIds.Add(t.Id);
            return Task.CompletedTask;
        };

        await _taskQueue.RemoveTaskAsync(task);

        Assert.Null(await FindTaskAsync(task.Id, ct));
        Assert.Empty(_taskQueue.GetStandardSnapshot());
        Assert.Equal([task.Id], removedIds);
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData(PersistedTaskStatus.Completed)]
    [InlineData(PersistedTaskStatus.Canceled)]
    public async Task RemoveTaskAsync_Terminal_Removes(PersistedTaskStatus status)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        PersistedTask task = await EnqueueLastAsync(new LoggingTask { Message = "x" }, ct);
        await SetStatusAsync(task.Id, status, ct);

        await _taskQueue.RemoveTaskAsync(task);

        Assert.Null(await FindTaskAsync(task.Id, ct));
        Assert.Empty(_taskQueue.GetStandardSnapshot());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RemoveTaskAsync_FailedRetryBudgetExhausted_Removes()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        // DeleteMangaTask's budget is 5: RetryCount 5 means the row will never run again, so it
        // no longer holds its resources and may be removed.
        PersistedTask task = await EnqueueLastAsync(
            new DeleteMangaTask(mangaId: 1, deleteOriginalFiles: true, deleteUpscaledFiles: true),
            ct
        );
        await SetStatusAsync(task.Id, PersistedTaskStatus.Failed, ct);
        await SetRetryCountAsync(task.Id, 5, ct);

        await _taskQueue.RemoveTaskAsync(task);

        Assert.Null(await FindTaskAsync(task.Id, ct));
        Assert.Empty(_taskQueue.GetStandardSnapshot());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RemoveTaskAsync_FailedRetryable_ThrowsAndKeepsRowAndMemory()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        // A Failed row with retry budget left will run again, so it still holds its resources:
        // removal must be refused and the row (and its in-memory copy) must stay.
        PersistedTask task = await EnqueueLastAsync(
            new DeleteMangaTask(mangaId: 1, deleteOriginalFiles: true, deleteUpscaledFiles: true),
            ct
        );
        await SetStatusAsync(task.Id, PersistedTaskStatus.Failed, ct);
        await SetRetryCountAsync(task.Id, 0, ct);

        List<int> removedIds = [];
        _taskQueue.TaskRemoved += t =>
        {
            removedIds.Add(t.Id);
            return Task.CompletedTask;
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() => _taskQueue.RemoveTaskAsync(task));

        PersistedTask? row = await FindTaskAsync(task.Id, ct);
        Assert.NotNull(row);
        Assert.Equal(PersistedTaskStatus.Failed, row!.Status);
        Assert.Equal(0, row.RetryCount);
        Assert.Contains(_taskQueue.GetStandardSnapshot(), t => t.Id == task.Id);
        Assert.Empty(removedIds);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RemoveTaskAsync_MissingRow_IsSuccessAndStillAnnounces()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        List<int> removedIds = [];
        _taskQueue.TaskRemoved += t =>
        {
            removedIds.Add(t.Id);
            return Task.CompletedTask;
        };

        // A missing row is success: the desired end state (gone) already holds. The removal event
        // still fires so subscribers reconcile an id-only removal notification.
        await _taskQueue.RemoveTaskAsync(new PersistedTask { Id = 9999 });

        Assert.Null(await FindTaskAsync(9999, ct));
        Assert.Equal([9999], removedIds);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RemoveTasksAsync_MixedBatch_OnlyRemovesAllowedRows_KeepsBlockedVisible()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        PersistedTask processing = await EnqueueLastAsync(new LoggingTask { Message = "a" }, ct);
        PersistedTask nonCancellable = await EnqueueLastAsync(
            new LoggingTask { Message = "b", CanCancelPending = false },
            ct
        );
        PersistedTask pendingCancellable = await EnqueueLastAsync(
            new UpscaleTask { ChapterId = 44, UpscalerProfileId = 1 },
            ct
        );
        PersistedTask completed = await EnqueueLastAsync(new LoggingTask { Message = "d" }, ct);

        await SetStatusAsync(processing.Id, PersistedTaskStatus.Processing, ct);
        await SetStatusAsync(completed.Id, PersistedTaskStatus.Completed, ct);

        List<int> removedIds = [];
        _taskQueue.TaskRemoved += t =>
        {
            removedIds.Add(t.Id);
            return Task.CompletedTask;
        };

        await _taskQueue.RemoveTasksAsync([
            processing,
            nonCancellable,
            pendingCancellable,
            completed,
        ]);

        // Blocked rows keep their database rows and their in-memory copies.
        Assert.NotNull(await FindTaskAsync(processing.Id, ct));
        Assert.NotNull(await FindTaskAsync(nonCancellable.Id, ct));
        Assert.Contains(_taskQueue.GetStandardSnapshot(), t => t.Id == processing.Id);
        Assert.Contains(_taskQueue.GetStandardSnapshot(), t => t.Id == nonCancellable.Id);

        // Allowed rows are gone from database and memory.
        Assert.Null(await FindTaskAsync(pendingCancellable.Id, ct));
        Assert.Null(await FindTaskAsync(completed.Id, ct));
        Assert.DoesNotContain(_taskQueue.GetUpscaleSnapshot(), t => t.Id == pendingCancellable.Id);
        Assert.DoesNotContain(_taskQueue.GetStandardSnapshot(), t => t.Id == completed.Id);

        Assert.Equal(2, removedIds.Distinct().Count());
        Assert.Contains(removedIds, id => id == pendingCancellable.Id);
        Assert.Contains(removedIds, id => id == completed.Id);
    }

    private async Task<PersistedTask> EnqueueLastAsync(BaseTask data, CancellationToken ct)
    {
        await _taskQueue.EnqueueAsync(data);
        using var scope = _provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        return await db.PersistedTasks.AsNoTracking().OrderByDescending(t => t.Id).FirstAsync(ct);
    }

    private async Task SetStatusAsync(int id, PersistedTaskStatus status, CancellationToken ct)
    {
        using var scope = _provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await db
            .PersistedTasks.Where(t => t.Id == id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(t => t.Status, status), ct);
    }

    private async Task SetRetryCountAsync(int id, int retryCount, CancellationToken ct)
    {
        using var scope = _provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await db
            .PersistedTasks.Where(t => t.Id == id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(t => t.RetryCount, retryCount), ct);
    }

    private async Task<PersistedTask?> FindTaskAsync(int id, CancellationToken ct)
    {
        using var scope = _provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        return await db.PersistedTasks.AsNoTracking().FirstOrDefaultAsync(t => t.Id == id, ct);
    }
}
