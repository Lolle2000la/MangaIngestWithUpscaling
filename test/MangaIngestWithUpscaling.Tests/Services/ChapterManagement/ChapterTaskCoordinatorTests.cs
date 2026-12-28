using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.ChapterManagement;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace MangaIngestWithUpscaling.Tests.Services.ChapterManagement;

/// <summary>
///     The coordinator's contract before a chapter's files are deleted: Pending chapter-scoped
///     tasks are removed through the scheduler's race-safe conditional cancel, Processing ones get
///     a cancellation request through the scheduler, and every failure is skipped so a stuck
///     queue entry can never wedge the deletion. The publish-time deletion-marker guard is the
///     safety net for anything that survives.
/// </summary>
public class ChapterTaskCoordinatorTests : IAsyncDisposable
{
    private readonly TestDatabase _database;
    private readonly ServiceProvider _provider;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly UnifiedTaskScheduler _scheduler;

    public ChapterTaskCoordinatorTests()
    {
        _database = TestDatabaseFactory.Create();
        using (ApplicationDbContext schema = _database.CreateContext()) { }

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<ApplicationDbContext>(options => _database.Configure(options));
        _provider = services.BuildServiceProvider();
        _scopeFactory = _provider.GetRequiredService<IServiceScopeFactory>();

        _scheduler = TestSchedulerFactory.Create(_scopeFactory);
    }

    public async ValueTask DisposeAsync()
    {
        _scheduler.Dispose();
        _provider.Dispose();
        await _database.DisposeAsync();
    }

    private ChapterTaskCoordinator CreateCoordinator() =>
        new(
            new TestDbContextFactory(_database),
            _scheduler,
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
        PersistedTask target = await SeedTaskAsync(
            new UpscaleTask { ChapterId = 1, UpscalerProfileId = 1 },
            PersistedTaskStatus.Pending,
            1,
            ct
        );

        await CreateCoordinator().CancelChapterTasksAsync([], ct);

        List<PersistedTask> remaining = await LoadTasksAsync(ct);
        Assert.Contains(remaining, t => t.Id == target.Id);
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

        await CreateCoordinator().CancelChapterTasksAsync([1], ct);

        List<PersistedTask> remaining = await LoadTasksAsync(ct);
        Assert.Contains(remaining, t => t.Id == completed.Id);
        Assert.Contains(remaining, t => t.Id == cancelled.Id);
        Assert.Contains(remaining, t => t.Id == otherChapter.Id);
    }
}
