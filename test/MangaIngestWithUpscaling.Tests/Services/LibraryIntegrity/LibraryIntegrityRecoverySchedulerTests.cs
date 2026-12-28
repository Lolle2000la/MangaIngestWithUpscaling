using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.LibraryIntegrity;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.LibraryIntegrity;

public class LibraryIntegrityRecoverySchedulerTests : IAsyncDisposable
{
    private readonly TestDatabase _database;
    private readonly ServiceProvider _provider;
    private readonly UnifiedTaskScheduler _scheduler;
    private readonly ILogger _logger = Substitute.For<ILogger>();

    public LibraryIntegrityRecoverySchedulerTests()
    {
        _database = TestDatabaseFactory.Create();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<ApplicationDbContext>(options => _database.Configure(options));
        services.AddTestUnifiedTaskScheduler();
        _provider = services.BuildServiceProvider();
        _scheduler = _provider.GetRequiredService<UnifiedTaskScheduler>();
    }

    public async ValueTask DisposeAsync()
    {
        await _provider.DisposeAsync();
        await _database.DisposeAsync();
    }

    private async Task<Library> SeedLibraryAsync(CancellationToken ct, string name = "Library")
    {
        var library = new Library
        {
            Name = name,
            NotUpscaledLibraryPath = Path.Combine(
                Path.GetTempPath(),
                $"scheduler-test-not-upscaled-{Guid.NewGuid():N}"
            ),
            UpscaledLibraryPath = Path.Combine(
                Path.GetTempPath(),
                $"scheduler-test-upscaled-{Guid.NewGuid():N}"
            ),
        };
        await using ApplicationDbContext seed = await _database.CreateContextAsync(ct);
        seed.Libraries.Add(library);
        await seed.SaveChangesAsync(ct);
        return library;
    }

    private async Task<List<PersistedTask>> GetChecksAsync(int libraryId, CancellationToken ct)
    {
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        List<PersistedTask> allTasks = await verify.PersistedTasks.AsNoTracking().ToListAsync(ct);
        return allTasks
            .Where(t => t.Data is LibraryIntegrityCheckTask check && check.LibraryId == libraryId)
            .ToList();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryEnqueueAsync_WhenNoCheckExists_EnqueuesOnceAndReturnsTrue()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = await SeedLibraryAsync(ct);

        bool enqueued = await LibraryIntegrityRecoveryScheduler.TryEnqueueAsync(
            _scheduler,
            library,
            _logger,
            ct
        );

        Assert.True(enqueued);
        PersistedTask task = Assert.Single(await GetChecksAsync(library.Id, ct));
        Assert.Equal(PersistedTaskStatus.Pending, task.Status);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryEnqueueAsync_WhenCheckAlreadyPending_SkipsWithoutEnqueueing()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = await SeedLibraryAsync(ct);

        bool first = await LibraryIntegrityRecoveryScheduler.TryEnqueueAsync(
            _scheduler,
            library,
            _logger,
            ct
        );
        bool second = await LibraryIntegrityRecoveryScheduler.TryEnqueueAsync(
            _scheduler,
            library,
            _logger,
            ct
        );

        Assert.True(first);
        Assert.False(second);
        PersistedTask task = Assert.Single(await GetChecksAsync(library.Id, ct));
        Assert.Equal(PersistedTaskStatus.Pending, task.Status);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryEnqueueAsync_WhenCheckIsProcessing_EnqueuesPendingFollowUp()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = await SeedLibraryAsync(ct);
        await using (ApplicationDbContext seed = await _database.CreateContextAsync(ct))
        {
            var data = new LibraryIntegrityCheckTask(library);
            seed.PersistedTasks.Add(
                new PersistedTask
                {
                    Data = data,
                    Status = PersistedTaskStatus.Processing,
                    Order = 1,
                    DedupKey = $"integrity:lib:{library.Id}",
                }
            );
            await seed.SaveChangesAsync(ct);
        }

        bool enqueued = await LibraryIntegrityRecoveryScheduler.TryEnqueueAsync(
            _scheduler,
            library,
            _logger,
            ct
        );

        Assert.True(enqueued);
        List<PersistedTask> checks = await GetChecksAsync(library.Id, ct);
        Assert.Equal(2, checks.Count);
        Assert.Single(checks, t => t.Status == PersistedTaskStatus.Processing);
        Assert.Single(checks, t => t.Status == PersistedTaskStatus.Pending);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryEnqueueAsync_ConcurrentRequestsForSameLibrary_EnqueueOnlyOneTask()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = await SeedLibraryAsync(ct);

        bool[] results = await Task.WhenAll(
            LibraryIntegrityRecoveryScheduler.TryEnqueueAsync(_scheduler, library, _logger, ct),
            LibraryIntegrityRecoveryScheduler.TryEnqueueAsync(_scheduler, library, _logger, ct)
        );

        Assert.Equal(1, results.Count(r => r));
        Assert.Equal(1, results.Count(r => !r));

        PersistedTask enqueued = Assert.Single(await GetChecksAsync(library.Id, ct));
        Assert.Equal(PersistedTaskStatus.Pending, enqueued.Status);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryEnqueueAsync_WhenLibraryIsNull_ReturnsFalseWithoutEnqueueing()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        bool enqueued = await LibraryIntegrityRecoveryScheduler.TryEnqueueAsync(
            _scheduler,
            null,
            _logger,
            ct
        );

        Assert.False(enqueued);
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.Empty(await verify.PersistedTasks.AsNoTracking().ToListAsync(ct));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryEnqueueAsync_WhenCancellationRequested_PropagatesOperationCanceledException()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = await SeedLibraryAsync(ct);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            LibraryIntegrityRecoveryScheduler.TryEnqueueAsync(
                _scheduler,
                library,
                _logger,
                cts.Token
            )
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryEnqueueAsync_WhenSchedulerThrows_LogsWarningAndReturnsFalse()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var library = new Library { Id = 42, Name = "Library" };
        var failingScopeFactory = Substitute.For<IServiceScopeFactory>();
        failingScopeFactory
            .CreateScope()
            .Returns(_ => throw new InvalidOperationException("scheduler unavailable"));
        UnifiedTaskScheduler failingScheduler = TestSchedulerFactory.Create(failingScopeFactory);

        bool enqueued = await LibraryIntegrityRecoveryScheduler.TryEnqueueAsync(
            failingScheduler,
            library,
            _logger,
            ct
        );

        Assert.False(enqueued);
        _logger
            .Received()
            .Log(
                LogLevel.Warning,
                Arg.Any<EventId>(),
                Arg.Any<object>(),
                Arg.Is<Exception>(e => e is InvalidOperationException),
                Arg.Any<Func<object, Exception?, string>>()
            );
    }
}
