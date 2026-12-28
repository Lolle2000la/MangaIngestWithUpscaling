using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.ChapterManagement;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.BackgroundTaskQueue;

/// <summary>
///     Coverage for the resurrection guard behind <see cref="TaskQueue.RetryAsync" /> and
///     <see cref="TaskQueue.ReplayPendingOrFailed" />: a lock-service refusal leaves the row
///     untouched (no memory, no signal, no event) instead of faulting the queue, a container
///     without a lock service always allows the resurrection, and a
///     <see cref="DeleteMangaTask" /> retry is the one resurrection an active deletion marker
///     never refuses — the marker is the deletion state the task resumes through.
/// </summary>
public class TaskQueueResurrectionGuardTests : IAsyncDisposable
{
    private readonly TestDatabase _database;

    public TaskQueueResurrectionGuardTests()
    {
        _database = TestDatabaseFactory.Create();
        using (ApplicationDbContext schema = _database.CreateContext()) { }
    }

    public async ValueTask DisposeAsync() => await _database.DisposeAsync();

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RetryAsync_WhenLockServiceRefuses_LeavesFailedRowUntouched_NoMemoryNoSignalNoEvent()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using ServiceProvider provider = BuildProvider(services =>
            services.AddSingleton<ITaskLockService>(ThrowingLockService())
        );
        TaskQueue queue = CreateQueue(provider);
        PersistedTask failed = await SeedFailedTaskAsync(new LoggingTask { Message = "seed" }, ct);
        List<PersistedTask> notified = [];
        queue.TaskEnqueuedOrChanged += task =>
        {
            notified.Add(task);
            return Task.CompletedTask;
        };

        Exception? exception = await Record.ExceptionAsync(() => queue.RetryAsync(failed));

        // The refusal is logged and swallowed: the queue must not fault, and nothing may be
        // mirrored — the row stays Failed in the database and out of every in-memory view.
        Assert.Null(exception);
        Assert.Equal(PersistedTaskStatus.Failed, failed.Status);
        Assert.Equal(PersistedTaskStatus.Failed, await GetStatusAsync(failed.Id, ct));
        Assert.Empty(queue.GetStandardSnapshot());
        Assert.False(queue.StandardReader.TryRead(out _));
        Assert.Empty(notified);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ReplayPendingOrFailed_WhenLockServiceRefuses_SkipsTheTask()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using ServiceProvider provider = BuildProvider(services =>
            services.AddSingleton<ITaskLockService>(ThrowingLockService())
        );
        TaskQueue queue = CreateQueue(provider);
        // RetryFor 1 with RetryCount 0: the row is replay-eligible, so only the guard can keep it
        // out.
        PersistedTask failed = await SeedFailedTaskAsync(new LoggingTask { Message = "seed" }, ct);
        List<PersistedTask> notified = [];
        queue.TaskEnqueuedOrChanged += task =>
        {
            notified.Add(task);
            return Task.CompletedTask;
        };

        Exception? exception = await Record.ExceptionAsync(() => queue.ReplayPendingOrFailed(ct));

        Assert.Null(exception);
        Assert.Equal(PersistedTaskStatus.Failed, failed.Status);
        Assert.Equal(PersistedTaskStatus.Failed, await GetStatusAsync(failed.Id, ct));
        Assert.Empty(queue.GetStandardSnapshot());
        Assert.False(queue.StandardReader.TryRead(out _));
        Assert.Empty(notified);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RetryAsync_WithoutLockServiceRegistered_StillResurrectsTheTask()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using ServiceProvider provider = BuildProvider();
        TaskQueue queue = CreateQueue(provider);
        PersistedTask failed = await SeedFailedTaskAsync(new LoggingTask { Message = "seed" }, ct);
        List<PersistedTask> notified = [];
        queue.TaskEnqueuedOrChanged += task =>
        {
            notified.Add(task);
            return Task.CompletedTask;
        };

        await queue.RetryAsync(failed);

        // A bare container (no lock service registered) always allows the resurrection.
        Assert.Equal(PersistedTaskStatus.Pending, failed.Status);
        Assert.Equal(PersistedTaskStatus.Pending, await GetStatusAsync(failed.Id, ct));
        Assert.Contains(queue.GetStandardSnapshot(), t => t.Id == failed.Id);
        Assert.True(queue.StandardReader.TryRead(out _));
        PersistedTask raised = Assert.Single(notified);
        Assert.Equal(failed.Id, raised.Id);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RetryAsync_DeleteMangaTask_WithActiveMarkerOnItsManga_IsAllowed()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using ServiceProvider provider = BuildProvider(RegisterRealLockService);
        TaskQueue queue = CreateQueue(provider);

        // A failed deletion whose interrupted attempt left its own marker behind: the retry
        // recovers through the marker, so the guard must not refuse it.
        int taskId = await SeedDeleteTaskWithMarkerAsync(provider, 7, ct);
        PersistedTask failed = await LoadDetachedAsync(taskId, ct);

        await queue.RetryAsync(failed);

        Assert.Equal(PersistedTaskStatus.Pending, failed.Status);
        Assert.Equal(PersistedTaskStatus.Pending, await GetStatusAsync(taskId, ct));
        Assert.Contains(queue.GetStandardSnapshot(), t => t.Id == taskId);
        Assert.True(queue.StandardReader.TryRead(out _));
        // Re-offered to the queue: the processor loop pulls it from the standard set.
        Assert.NotNull(queue.DequeueStandard());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RetryAsync_RenameMangaTask_WithActiveMarkerOnItsManga_IsRefused()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using ServiceProvider provider = BuildProvider(RegisterRealLockService);
        TaskQueue queue = CreateQueue(provider);

        // Every other structural task is still refused by the marker: the rename must not race
        // the deletion for the same manga.
        int taskId = await SeedRenameTaskWithMarkerAsync(provider, 7, ct);
        PersistedTask failed = await LoadDetachedAsync(taskId, ct);

        await queue.RetryAsync(failed);

        Assert.Equal(PersistedTaskStatus.Failed, failed.Status);
        Assert.Equal(PersistedTaskStatus.Failed, await GetStatusAsync(taskId, ct));
        Assert.Empty(queue.GetStandardSnapshot());
        Assert.False(queue.StandardReader.TryRead(out _));
    }

    private static ITaskLockService ThrowingLockService()
    {
        ITaskLockService lockService = Substitute.For<ITaskLockService>();
        lockService
            .EnsureCanEnqueueAsync(Arg.Any<BaseTask>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException(new InvalidOperationException("guard refused")));
        return lockService;
    }

    private void RegisterRealLockService(IServiceCollection services) =>
        services.AddSingleton<ITaskLockService>(serviceProvider => new TaskLockService(
            serviceProvider.GetRequiredService<IDbContextFactory<ApplicationDbContext>>(),
            NullLogger<TaskLockService>.Instance,
            serviceProvider.GetRequiredService<IDeletionMarkerQuery>()
        ));

    private ServiceProvider BuildProvider(Action<IServiceCollection>? registerLockService = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<ApplicationDbContext>(options => _database.Configure(options));
        // The real TaskLockService takes the factory; a registered substitute replaces it.
        services.AddSingleton<IDbContextFactory<ApplicationDbContext>>(
            new TestDbContextFactory(_database)
        );

        // The deletion markers live in this process only: one singleton serves both the queue's
        // mark/unmark side and the lock service's read side.
        DeletionMarkerService deletionMarkers = new();
        services.AddSingleton<IDeletionMarkerManager>(deletionMarkers);
        services.AddSingleton<IDeletionMarkerQuery>(deletionMarkers);

        var cleanup = Substitute.For<IQueueCleanup>();
        cleanup.CleanupAsync().Returns(Task.FromResult<IReadOnlyList<int>>(Array.Empty<int>()));
        services.AddScoped<IQueueCleanup>(_ => cleanup);

        registerLockService?.Invoke(services);

        return services.BuildServiceProvider();
    }

    private TaskQueue CreateQueue(ServiceProvider provider) =>
        new(
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<ILogger<TaskQueue>>()
        );

    private async Task<int> SeedDeleteTaskWithMarkerAsync(
        ServiceProvider provider,
        int mangaId,
        CancellationToken ct
    )
    {
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        PersistedTask row = new()
        {
            Data = new DeleteMangaTask(
                mangaId,
                deleteOriginalFiles: true,
                deleteUpscaledFiles: true
            ),
            Status = PersistedTaskStatus.Failed,
            RetryCount = 0,
            Order = 1,
        };
        db.PersistedTasks.Add(row);
        await db.SaveChangesAsync(ct);

        // The persisted row is the source of the manga marker: mark it keyed by the saved task
        // id, exactly like the startup seed re-derives markers from active rows.
        provider
            .GetRequiredService<IDeletionMarkerManager>()
            .MarkMangaForDeletion(row.Id, mangaId, libraryId: 1);
        return row.Id;
    }

    private async Task<int> SeedRenameTaskWithMarkerAsync(
        ServiceProvider provider,
        int mangaId,
        CancellationToken ct
    )
    {
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        PersistedTask row = new()
        {
            Data = new RenameMangaTask(mangaId, "New Title", false, "op-7"),
            Status = PersistedTaskStatus.Failed,
            RetryCount = 0,
            Order = 1,
        };
        db.PersistedTasks.Add(row);
        await db.SaveChangesAsync(ct);

        // A deletion of this manga is in flight (marked under its own task id): the rename row
        // itself declares no marker.
        provider
            .GetRequiredService<IDeletionMarkerManager>()
            .MarkMangaForDeletion(
                // Any positive task id owns the marker; the rename row must not own it.
                1000,
                mangaId,
                libraryId: 1
            );
        return row.Id;
    }

    private async Task<PersistedTask> SeedFailedTaskAsync(BaseTask data, CancellationToken ct)
    {
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        PersistedTask row = new()
        {
            Data = data,
            Status = PersistedTaskStatus.Failed,
            RetryCount = 0,
            Order = 1,
        };
        db.PersistedTasks.Add(row);
        await db.SaveChangesAsync(ct);
        return Detach(row);
    }

    private async Task<PersistedTask> LoadDetachedAsync(int id, CancellationToken ct)
    {
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        PersistedTask row = await db.PersistedTasks.AsNoTracking().FirstAsync(t => t.Id == id, ct);
        return Detach(row);
    }

    private async Task<PersistedTaskStatus> GetStatusAsync(int id, CancellationToken ct)
    {
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        PersistedTask? row = await db
            .PersistedTasks.AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == id, ct);
        Assert.NotNull(row);
        return row!.Status;
    }

    private static PersistedTask Detach(PersistedTask row) =>
        new()
        {
            Id = row.Id,
            Data = row.Data,
            Status = row.Status,
            RetryCount = row.RetryCount,
            Order = row.Order,
            CreatedAt = row.CreatedAt,
        };
}
