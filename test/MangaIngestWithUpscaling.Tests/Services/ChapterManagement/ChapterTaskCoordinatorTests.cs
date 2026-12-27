using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.ChapterManagement;
using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Services.QuietHours;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.ChapterManagement;

/// <summary>
///     The coordinator's contract before a chapter's files are deleted: Pending chapter-scoped
///     tasks are removed through the queue's race-safe conditional cancel, Processing ones get a
///     cancellation request on the processor(s) that may own them, and every failure is skipped so
///     a stuck queue entry can never wedge the deletion. The publish-time deletion-marker guard is
///     the safety net for anything that survives.
/// </summary>
public class ChapterTaskCoordinatorTests : IAsyncDisposable
{
    private readonly TestDatabase _database;
    private readonly ServiceProvider _provider;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly TaskQueue _queue;
    private readonly UpscaleTaskProcessor _upscaleProcessor;
    private readonly DistributedUpscaleTaskProcessor _distributedProcessor;
    private readonly StandardTaskProcessor _standardProcessor;

    public ChapterTaskCoordinatorTests()
    {
        _database = TestDatabaseFactory.Create();
        using (ApplicationDbContext schema = _database.CreateContext()) { }

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<ApplicationDbContext>(options => _database.Configure(options));
        _provider = services.BuildServiceProvider();
        _scopeFactory = _provider.GetRequiredService<IServiceScopeFactory>();
        _queue = new TaskQueue(_scopeFactory, NullLogger<TaskQueue>.Instance);

        // Substitutes only to observe which processor was asked: CancelCurrent is a no-op unless
        // that processor is running the task, which is the whole failure mode (same pattern as
        // the merge cancellation tests).
        _upscaleProcessor = Substitute.For<UpscaleTaskProcessor>(
            _queue,
            _scopeFactory,
            Options.Create(new UpscalerConfig()),
            NullLogger<UpscaleTaskProcessor>.Instance,
            Substitute.For<ITaskPersistenceService>(),
            new PreprocessedInputCache(),
            Substitute.For<IQuietHoursGate>()
        );
        _standardProcessor = Substitute.For<StandardTaskProcessor>(
            _queue,
            _scopeFactory,
            NullLogger<StandardTaskProcessor>.Instance,
            Substitute.For<ITaskPersistenceService>()
        );
        _distributedProcessor = Substitute.For<DistributedUpscaleTaskProcessor>(
            _queue,
            _scopeFactory,
            Options.Create(new UpscalerConfig()),
            NullLogger<DistributedUpscaleTaskProcessor>.Instance,
            Substitute.For<ITaskPersistenceService>()
        );
    }

    public async ValueTask DisposeAsync()
    {
        _provider.Dispose();
        await _database.DisposeAsync();
    }

    private ChapterTaskCoordinator CreateCoordinator(ITaskQueue? taskQueue = null) =>
        new(
            new TestDbContextFactory(_database),
            taskQueue ?? _queue,
            _upscaleProcessor,
            _distributedProcessor,
            _standardProcessor,
            NullLogger<ChapterTaskCoordinator>.Instance
        );

    private async Task<PersistedTask> SeedTaskAsync(
        BaseTask data,
        PersistedTaskStatus status,
        int order,
        CancellationToken cancellationToken
    )
    {
        await using ApplicationDbContext db = await _database.CreateContextAsync(cancellationToken);
        var task = new PersistedTask
        {
            Data = data,
            Status = status,
            Order = order,
        };
        db.PersistedTasks.Add(task);
        await db.SaveChangesAsync(cancellationToken);
        return task;
    }

    private async Task<List<PersistedTask>> LoadTasksAsync(CancellationToken cancellationToken)
    {
        await using ApplicationDbContext db = await _database.CreateContextAsync(cancellationToken);
        return await db
            .PersistedTasks.AsNoTracking()
            .OrderBy(t => t.Id)
            .ToListAsync(cancellationToken);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CancelChapterTasks_WhenNoChapterIds_AppearsToBeANoOp()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        ITaskQueue queue = Substitute.For<ITaskQueue>();

        await CreateCoordinator(queue).CancelChapterTasksAsync([], ct);

        await queue.DidNotReceive().TryCancelPendingAsync(Arg.Any<int>());
        _upscaleProcessor.DidNotReceive().CancelCurrent(Arg.Any<PersistedTask>());
        _standardProcessor.DidNotReceive().CancelCurrent(Arg.Any<PersistedTask>());
        await _distributedProcessor.DidNotReceive().CancelCurrent(Arg.Any<PersistedTask>());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CancelChapterTasks_PendingTasks_AreRemovedThroughTheQueueRegardlessOfOutcome()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        PersistedTask upscale = await SeedTaskAsync(
            new UpscaleTask { ChapterId = 1, UpscalerProfileId = 1 },
            PersistedTaskStatus.Pending,
            1,
            ct
        );
        PersistedTask apply = await SeedTaskAsync(
            new ApplySplitsTask(1, 1),
            PersistedTaskStatus.Pending,
            2,
            ct
        );
        PersistedTask rename = await SeedTaskAsync(
            new RenameUpscaledChaptersSeriesTask(2, "/tmp/Chapter 2.cbz", "New"),
            PersistedTaskStatus.Pending,
            3,
            ct
        );

        ITaskQueue queue = Substitute.For<ITaskQueue>();
        queue.TryCancelPendingAsync(upscale.Id).Returns(PendingCancelOutcome.Removed);
        queue.TryCancelPendingAsync(apply.Id).Returns(PendingCancelOutcome.NotPending);
        queue.TryCancelPendingAsync(rename.Id).Returns(PendingCancelOutcome.NotCancellable);

        // Every outcome is tolerated: the deletion proceeds and the publish-time guard protects
        // the library, so the coordinator must not throw for any of them.
        await CreateCoordinator(queue).CancelChapterTasksAsync([1, 2], ct);

        await queue.Received(1).TryCancelPendingAsync(upscale.Id);
        await queue.Received(1).TryCancelPendingAsync(apply.Id);
        await queue.Received(1).TryCancelPendingAsync(rename.Id);
        // Pending tasks never reach a processor's running-task cancellation.
        _upscaleProcessor.DidNotReceive().CancelCurrent(Arg.Any<PersistedTask>());
        _standardProcessor.DidNotReceive().CancelCurrent(Arg.Any<PersistedTask>());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CancelChapterTasks_RealQueue_RemovesOnlyTheTargetChapterRows()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        PersistedTask target = await SeedTaskAsync(
            new UpscaleTask { ChapterId = 1, UpscalerProfileId = 1 },
            PersistedTaskStatus.Pending,
            1,
            ct
        );
        PersistedTask otherChapter = await SeedTaskAsync(
            new ApplySplitsTask(2, 1),
            PersistedTaskStatus.Pending,
            2,
            ct
        );
        // Not chapter-scoped: the type filter must leave it alone even though it is pending.
        PersistedTask renameManga = await SeedTaskAsync(
            new RenameMangaTask(1, "New Title", false, "op-1"),
            PersistedTaskStatus.Pending,
            3,
            ct
        );

        await CreateCoordinator().CancelChapterTasksAsync([1], ct);

        List<PersistedTask> remaining = await LoadTasksAsync(ct);
        Assert.DoesNotContain(remaining, t => t.Id == target.Id);
        Assert.Contains(remaining, t => t.Id == otherChapter.Id);
        Assert.Contains(remaining, t => t.Id == renameManga.Id);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CancelChapterTasks_ProcessingUpscaleTask_IsCancelledOnBothUpscaleProcessors()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        PersistedTask task = await SeedTaskAsync(
            new UpscaleTask { ChapterId = 1, UpscalerProfileId = 1 },
            PersistedTaskStatus.Processing,
            1,
            ct
        );

        await CreateCoordinator().CancelChapterTasksAsync([1], ct);

        // RemoteOnly owns genuine upscales in the distributed processor, so the upscale family is
        // asked on both; the standard processor must never be asked for it.
        _upscaleProcessor.Received().CancelCurrent(Arg.Is<PersistedTask>(t => t.Id == task.Id));
        await _distributedProcessor
            .Received()
            .CancelCurrent(Arg.Is<PersistedTask>(t => t.Id == task.Id));
        _standardProcessor.DidNotReceive().CancelCurrent(Arg.Any<PersistedTask>());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CancelChapterTasks_ProcessingApplySplitsTask_IsCancelledOnTheStandardProcessorOnly()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        PersistedTask task = await SeedTaskAsync(
            new ApplySplitsTask(1, 1),
            PersistedTaskStatus.Processing,
            1,
            ct
        );

        await CreateCoordinator().CancelChapterTasksAsync([1], ct);

        // Regression guard: the apply runs on the standard processor even though it is
        // chapter-scoped; the upscale-family processors must not be asked for it.
        _standardProcessor.Received().CancelCurrent(Arg.Is<PersistedTask>(t => t.Id == task.Id));
        _upscaleProcessor.DidNotReceive().CancelCurrent(Arg.Any<PersistedTask>());
        await _distributedProcessor.DidNotReceive().CancelCurrent(Arg.Any<PersistedTask>());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CancelChapterTasks_StuckProcessor_ContinuesWithTheRemainingTasks()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        PersistedTask stuck = await SeedTaskAsync(
            new UpscaleTask { ChapterId = 1, UpscalerProfileId = 1 },
            PersistedTaskStatus.Processing,
            1,
            ct
        );
        PersistedTask healthy = await SeedTaskAsync(
            new ApplySplitsTask(2, 1),
            PersistedTaskStatus.Processing,
            2,
            ct
        );
        _upscaleProcessor
            .When(p => p.CancelCurrent(Arg.Is<PersistedTask>(t => t.Id == stuck.Id)))
            .Do(_ => throw new InvalidOperationException("processor is wedged"));

        // A stuck queue entry cannot wedge a deletion: the failure is logged and skipped.
        await CreateCoordinator().CancelChapterTasksAsync([1, 2], ct);

        _standardProcessor.Received().CancelCurrent(Arg.Is<PersistedTask>(t => t.Id == healthy.Id));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CancelChapterTasks_TerminalStatesAndOtherChapters_AreIgnored()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        PersistedTask completed = await SeedTaskAsync(
            new UpscaleTask { ChapterId = 1, UpscalerProfileId = 1 },
            PersistedTaskStatus.Completed,
            1,
            ct
        );
        PersistedTask cancelled = await SeedTaskAsync(
            new UpscaleTask { ChapterId = 1, UpscalerProfileId = 1 },
            PersistedTaskStatus.Canceled,
            2,
            ct
        );
        PersistedTask otherChapter = await SeedTaskAsync(
            new UpscaleTask { ChapterId = 2, UpscalerProfileId = 1 },
            PersistedTaskStatus.Pending,
            3,
            ct
        );

        ITaskQueue queue = Substitute.For<ITaskQueue>();
        await CreateCoordinator(queue).CancelChapterTasksAsync([1], ct);

        await queue.DidNotReceive().TryCancelPendingAsync(Arg.Any<int>());
        _upscaleProcessor.DidNotReceive().CancelCurrent(Arg.Any<PersistedTask>());
        List<PersistedTask> remaining = await LoadTasksAsync(ct);
        Assert.Contains(remaining, t => t.Id == completed.Id);
        Assert.Contains(remaining, t => t.Id == cancelled.Id);
        Assert.Contains(remaining, t => t.Id == otherChapter.Id);
    }
}
