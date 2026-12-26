using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.Upscaling;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.Upscaling;

/// <summary>
/// Covers <see cref="GrayscaleRoutingRecheckScheduler" />: the persisted pending-duplicate gate,
/// the processing/terminal status semantics, the null-input guards, and the abandoned-enqueue
/// join/eviction handling, mirroring the integrity recovery scheduler contract.
/// </summary>
public class GrayscaleRoutingRecheckSchedulerTests : IAsyncDisposable
{
    private readonly TestDatabaseHelper.TestDbContext _testDb;
    private readonly ITaskQueue _taskQueue = Substitute.For<ITaskQueue>();
    private readonly ILogger _logger = Substitute.For<ILogger>();

    public GrayscaleRoutingRecheckSchedulerTests()
    {
        _testDb = TestDatabaseHelper.CreateDatabase();
    }

    public async ValueTask DisposeAsync() => await _testDb.DisposeAsync();

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryEnqueueAsync_WhenNoRecheckExists_EnqueuesOnceAndReturnsTrue()
    {
        var library = new Library { Id = 6001, Name = "Library" };

        bool enqueued = await GrayscaleRoutingRecheckScheduler.TryEnqueueAsync(
            _testDb.Context,
            _taskQueue,
            library,
            _logger,
            TestContext.Current.CancellationToken
        );

        Assert.True(enqueued);
        await _taskQueue
            .Received(1)
            .EnqueueAsync(
                Arg.Is<GrayscaleRoutingRecheckTask>(t =>
                    t.LibraryId == 6001 && t.LibraryName == "Library"
                )
            );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryEnqueueAsync_WhenRecheckAlreadyPending_SkipsWithoutEnqueueing()
    {
        var library = new Library { Id = 6002, Name = "Library" };
        _testDb.Context.PersistedTasks.Add(
            new PersistedTask
            {
                Data = new GrayscaleRoutingRecheckTask(library),
                Status = PersistedTaskStatus.Pending,
                Order = 1,
            }
        );
        await _testDb.Context.SaveChangesAsync(TestContext.Current.CancellationToken);

        bool enqueued = await GrayscaleRoutingRecheckScheduler.TryEnqueueAsync(
            _testDb.Context,
            _taskQueue,
            library,
            _logger,
            TestContext.Current.CancellationToken
        );

        Assert.False(enqueued);
        await _taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<GrayscaleRoutingRecheckTask>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryEnqueueAsync_WhenRecheckIsProcessing_EnqueuesPendingFollowUp()
    {
        var library = new Library { Id = 6003, Name = "Library" };
        _testDb.Context.PersistedTasks.Add(
            new PersistedTask
            {
                Data = new GrayscaleRoutingRecheckTask(library),
                Status = PersistedTaskStatus.Processing,
                Order = 1,
            }
        );
        await _testDb.Context.SaveChangesAsync(TestContext.Current.CancellationToken);

        bool enqueued = await GrayscaleRoutingRecheckScheduler.TryEnqueueAsync(
            _testDb.Context,
            _taskQueue,
            library,
            _logger,
            TestContext.Current.CancellationToken
        );

        Assert.True(enqueued);
        await _taskQueue
            .Received(1)
            .EnqueueAsync(Arg.Is<GrayscaleRoutingRecheckTask>(t => t.LibraryId == 6003));
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData(PersistedTaskStatus.Completed)]
    [InlineData(PersistedTaskStatus.Failed)]
    [InlineData(PersistedTaskStatus.Canceled)]
    public async Task TryEnqueueAsync_WhenOnlyTerminalRecheckExists_EnqueuesAgain(
        PersistedTaskStatus existingStatus
    )
    {
        var library = new Library { Id = 6004, Name = "Library" };
        _testDb.Context.PersistedTasks.Add(
            new PersistedTask
            {
                Data = new GrayscaleRoutingRecheckTask(library),
                Status = existingStatus,
                Order = 1,
            }
        );
        await _testDb.Context.SaveChangesAsync(TestContext.Current.CancellationToken);

        bool enqueued = await GrayscaleRoutingRecheckScheduler.TryEnqueueAsync(
            _testDb.Context,
            _taskQueue,
            library,
            _logger,
            TestContext.Current.CancellationToken
        );

        Assert.True(enqueued);
        await _taskQueue
            .Received(1)
            .EnqueueAsync(Arg.Is<GrayscaleRoutingRecheckTask>(t => t.LibraryId == 6004));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryEnqueueAsync_WhenPendingRecheckBelongsToDifferentLibrary_Enqueues()
    {
        var library = new Library { Id = 6005, Name = "Library" };
        _testDb.Context.PersistedTasks.Add(
            new PersistedTask
            {
                Data = new GrayscaleRoutingRecheckTask { LibraryId = 6999, LibraryName = "Other" },
                Status = PersistedTaskStatus.Pending,
                Order = 1,
            }
        );
        await _testDb.Context.SaveChangesAsync(TestContext.Current.CancellationToken);

        bool enqueued = await GrayscaleRoutingRecheckScheduler.TryEnqueueAsync(
            _testDb.Context,
            _taskQueue,
            library,
            _logger,
            TestContext.Current.CancellationToken
        );

        Assert.True(enqueued);
        await _taskQueue
            .Received(1)
            .EnqueueAsync(Arg.Is<GrayscaleRoutingRecheckTask>(t => t.LibraryId == 6005));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryEnqueueAsync_ConcurrentRequestsForSameLibrary_EnqueueOnlyOneTask()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        await using ApplicationDbContext context1 = await database.CreateContextAsync(ct);
        await using ApplicationDbContext context2 = await database.CreateContextAsync(ct);

        var services = new ServiceCollection();
        services.AddDbContext<ApplicationDbContext>(options => database.Configure(options));
        var cleanup = Substitute.For<IQueueCleanup>();
        cleanup.CleanupAsync().Returns(Task.FromResult<IReadOnlyList<int>>(Array.Empty<int>()));
        services.AddScoped<IQueueCleanup>(_ => cleanup);
        await using ServiceProvider provider = services.BuildServiceProvider();
        var realQueue = new TaskQueue(
            provider.GetRequiredService<IServiceScopeFactory>(),
            Substitute.For<ILogger<TaskQueue>>()
        );

        var library = new Library
        {
            Name = "Library",
            NotUpscaledLibraryPath = Path.Combine(
                Path.GetTempPath(),
                "recheck-scheduler-test-not-upscaled"
            ),
            UpscaledLibraryPath = Path.Combine(
                Path.GetTempPath(),
                "recheck-scheduler-test-upscaled"
            ),
        };
        await using (ApplicationDbContext seed = await database.CreateContextAsync(ct))
        {
            seed.Libraries.Add(library);
            await seed.SaveChangesAsync(ct);
        }

        // Hold the first enqueue open until the second caller either reaches EnqueueAsync (the
        // unserialized duplicate race) or a timeout confirms it is waiting on the library gate.
        var secondEnqueueEntered = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        int enqueueEntries = 0;
        var queue = Substitute.For<ITaskQueue>();
        queue
            .EnqueueAsync(Arg.Any<GrayscaleRoutingRecheckTask>())
            .Returns(async callInfo =>
            {
                if (Interlocked.Increment(ref enqueueEntries) >= 2)
                {
                    secondEnqueueEntered.TrySetResult(true);
                }
                else
                {
                    await Task.WhenAny(
                        secondEnqueueEntered.Task,
                        Task.Delay(TimeSpan.FromMilliseconds(250), ct)
                    );
                }

                await realQueue.EnqueueAsync(callInfo.Arg<GrayscaleRoutingRecheckTask>());
            });

        bool[] results = await Task.WhenAll(
            GrayscaleRoutingRecheckScheduler.TryEnqueueAsync(context1, queue, library, _logger, ct),
            GrayscaleRoutingRecheckScheduler.TryEnqueueAsync(context2, queue, library, _logger, ct)
        );

        Assert.Equal(1, results.Count(r => r));
        Assert.Equal(1, results.Count(r => !r));

        await using ApplicationDbContext verify = await database.CreateContextAsync(ct);
        List<PersistedTask> allTasks = await verify.PersistedTasks.AsNoTracking().ToListAsync(ct);
        List<PersistedTask> rechecks = allTasks
            .Where(t =>
                t.Data is GrayscaleRoutingRecheckTask recheck && recheck.LibraryId == library.Id
            )
            .ToList();
        PersistedTask enqueued = Assert.Single(rechecks);
        Assert.Equal(PersistedTaskStatus.Pending, enqueued.Status);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryEnqueueAsync_WhenEnqueueIgnoresCancellationAndBlocks_SecondCallerJoinsAndDeduplicatesAfterAbandonedInsert()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var library = new Library { Id = 6343, Name = "Library" };
        var releaseFirstEnqueue = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var firstEnqueueEntered = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var abandonedEnqueueCompleted = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        int enqueueCalls = 0;
        var queue = Substitute.For<ITaskQueue>();
        queue
            .EnqueueAsync(Arg.Any<GrayscaleRoutingRecheckTask>())
            .Returns(async _ =>
            {
                int call = Interlocked.Increment(ref enqueueCalls);
                if (call != 1)
                {
                    return;
                }

                firstEnqueueEntered.TrySetResult(true);
                await releaseFirstEnqueue.Task;
                await using ApplicationDbContext addContext = _testDb.CreateContext();
                addContext.PersistedTasks.Add(
                    new PersistedTask
                    {
                        Data = new GrayscaleRoutingRecheckTask(library),
                        Status = PersistedTaskStatus.Pending,
                        Order = 1,
                    }
                );
                await addContext.SaveChangesAsync(CancellationToken.None);
                abandonedEnqueueCompleted.TrySetResult(true);
            });
        using var cts = new CancellationTokenSource();
        try
        {
            Task<bool> firstCall = GrayscaleRoutingRecheckScheduler.TryEnqueueAsync(
                _testDb.Context,
                queue,
                library,
                _logger,
                cts.Token
            );
            await firstEnqueueEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                firstCall.WaitAsync(TimeSpan.FromSeconds(5), ct)
            );

            // While the abandoned enqueue is still running, a second caller joins it instead of
            // racing a duplicate persisted row; it must not return early or enter EnqueueAsync.
            Task<bool> secondCall = GrayscaleRoutingRecheckScheduler.TryEnqueueAsync(
                _testDb.Context,
                queue,
                library,
                _logger,
                ct
            );
            await Task.Delay(TimeSpan.FromMilliseconds(150), ct);
            Assert.False(secondCall.IsCompleted);
            Assert.Equal(1, Volatile.Read(ref enqueueCalls));

            // Complete the abandoned enqueue (it inserts its persisted recheck): the joined caller
            // observes that recheck and skips enqueueing, leaving exactly one pending row.
            releaseFirstEnqueue.TrySetResult(true);
            await abandonedEnqueueCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.False(await secondCall.WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal(1, Volatile.Read(ref enqueueCalls));

            await using ApplicationDbContext verify = _testDb.CreateContext();
            List<PersistedTask> allTasks = await verify
                .PersistedTasks.AsNoTracking()
                .ToListAsync(ct);
            List<PersistedTask> rechecks = allTasks
                .Where(task =>
                    task.Data is GrayscaleRoutingRecheckTask recheck
                    && recheck.LibraryId == library.Id
                )
                .ToList();
            Assert.Single(rechecks);
        }
        finally
        {
            releaseFirstEnqueue.TrySetResult(true);
            try
            {
                await abandonedEnqueueCompleted.Task.WaitAsync(
                    TimeSpan.FromSeconds(5),
                    CancellationToken.None
                );
            }
            catch (Exception)
            {
                // Cleanup best effort; the assertions above already checked the abandoned task.
            }

            GrayscaleRoutingRecheckScheduler.ForgetLibrary(library.Id);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryEnqueueAsync_WhenAbandonedEnqueueFaultsWithoutInserting_JoinedCallerRetriesAndRecovers()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var library = new Library { Id = 6344, Name = "Library" };
        var releaseFirstEnqueue = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var firstEnqueueEntered = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        int enqueueCalls = 0;
        var queue = Substitute.For<ITaskQueue>();
        queue
            .EnqueueAsync(Arg.Any<GrayscaleRoutingRecheckTask>())
            .Returns(async _ =>
            {
                int call = Interlocked.Increment(ref enqueueCalls);
                if (call == 1)
                {
                    firstEnqueueEntered.TrySetResult(true);
                    await releaseFirstEnqueue.Task;
                    return;
                }

                // The fresh enqueue succeeds and persists its pending recheck.
                await using ApplicationDbContext addContext = _testDb.CreateContext();
                addContext.PersistedTasks.Add(
                    new PersistedTask
                    {
                        Data = new GrayscaleRoutingRecheckTask(library),
                        Status = PersistedTaskStatus.Pending,
                        Order = 1,
                    }
                );
                await addContext.SaveChangesAsync(CancellationToken.None);
            });
        using var cts = new CancellationTokenSource();
        try
        {
            Task<bool> firstCall = GrayscaleRoutingRecheckScheduler.TryEnqueueAsync(
                _testDb.Context,
                queue,
                library,
                _logger,
                cts.Token
            );
            await firstEnqueueEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                firstCall.WaitAsync(TimeSpan.FromSeconds(5), ct)
            );

            Task<bool> secondCall = GrayscaleRoutingRecheckScheduler.TryEnqueueAsync(
                _testDb.Context,
                queue,
                library,
                _logger,
                ct
            );
            await Task.Delay(TimeSpan.FromMilliseconds(100), ct);
            Assert.False(secondCall.IsCompleted);

            // The abandoned enqueue faults without inserting a row; the joined caller must observe
            // the failure and enqueue its own recheck instead of silently dropping the request.
            releaseFirstEnqueue.TrySetException(
                new InvalidOperationException("abandoned enqueue failed")
            );
            Assert.True(await secondCall.WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal(2, Volatile.Read(ref enqueueCalls));

            await using ApplicationDbContext verify = _testDb.CreateContext();
            List<PersistedTask> allTasks = await verify
                .PersistedTasks.AsNoTracking()
                .ToListAsync(ct);
            List<PersistedTask> rechecks = allTasks
                .Where(task =>
                    task.Data is GrayscaleRoutingRecheckTask recheck
                    && recheck.LibraryId == library.Id
                )
                .ToList();
            Assert.Single(rechecks);
            _logger
                .Received()
                .Log(
                    LogLevel.Warning,
                    Arg.Any<EventId>(),
                    Arg.Any<object>(),
                    Arg.Is<Exception>(e => e.Message == "abandoned enqueue failed"),
                    Arg.Any<Func<object, Exception?, string>>()
                );
        }
        finally
        {
            releaseFirstEnqueue.TrySetException(new InvalidOperationException("cleanup"));
            GrayscaleRoutingRecheckScheduler.ForgetLibrary(library.Id);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryEnqueueAsync_WhenAbandonedEnqueueNeverCompletes_TimesOutEvictsAndRecovers()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var library = new Library { Id = 6345, Name = "Library" };
        var releaseFirstEnqueue = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var firstEnqueueEntered = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        int enqueueCalls = 0;
        var queue = Substitute.For<ITaskQueue>();
        queue
            .EnqueueAsync(Arg.Any<GrayscaleRoutingRecheckTask>())
            .Returns(async _ =>
            {
                int call = Interlocked.Increment(ref enqueueCalls);
                if (call == 1)
                {
                    firstEnqueueEntered.TrySetResult(true);
                    await releaseFirstEnqueue.Task;
                    return;
                }

                await using ApplicationDbContext addContext = _testDb.CreateContext();
                addContext.PersistedTasks.Add(
                    new PersistedTask
                    {
                        Data = new GrayscaleRoutingRecheckTask(library),
                        Status = PersistedTaskStatus.Pending,
                        Order = 1,
                    }
                );
                await addContext.SaveChangesAsync(CancellationToken.None);
            });
        using var cts = new CancellationTokenSource();
        try
        {
            Task<bool> firstCall = GrayscaleRoutingRecheckScheduler.TryEnqueueAsync(
                _testDb.Context,
                queue,
                library,
                _logger,
                cts.Token
            );
            await firstEnqueueEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                firstCall.WaitAsync(TimeSpan.FromSeconds(5), ct)
            );

            // The abandoned enqueue never completes; the next caller must not be blocked forever,
            // and after its bounded wait it evicts the stale entry and enqueues its own recheck.
            bool secondEnqueued = await GrayscaleRoutingRecheckScheduler
                .TryEnqueueAsync(
                    _testDb.Context,
                    queue,
                    library,
                    _logger,
                    ct,
                    inFlightWaitTimeout: TimeSpan.FromMilliseconds(150)
                )
                .WaitAsync(TimeSpan.FromSeconds(5), ct);

            Assert.True(secondEnqueued);
            Assert.Equal(2, Volatile.Read(ref enqueueCalls));
            await using ApplicationDbContext verify = _testDb.CreateContext();
            List<PersistedTask> allTasks = await verify
                .PersistedTasks.AsNoTracking()
                .ToListAsync(ct);
            List<PersistedTask> rechecks = allTasks
                .Where(task =>
                    task.Data is GrayscaleRoutingRecheckTask recheck
                    && recheck.LibraryId == library.Id
                )
                .ToList();
            Assert.Single(rechecks);
        }
        finally
        {
            releaseFirstEnqueue.TrySetException(new InvalidOperationException("cleanup"));
            GrayscaleRoutingRecheckScheduler.ForgetLibrary(library.Id);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ForgetLibrary_WhenAbandonedEnqueueIsStuck_ClearsInFlightAndAllowsImmediateRecovery()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var library = new Library { Id = 6346, Name = "Library" };
        var releaseFirstEnqueue = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var firstEnqueueEntered = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        int enqueueCalls = 0;
        var queue = Substitute.For<ITaskQueue>();
        queue
            .EnqueueAsync(Arg.Any<GrayscaleRoutingRecheckTask>())
            .Returns(async _ =>
            {
                int call = Interlocked.Increment(ref enqueueCalls);
                if (call == 1)
                {
                    firstEnqueueEntered.TrySetResult(true);
                    await releaseFirstEnqueue.Task;
                    return;
                }

                await using ApplicationDbContext addContext = _testDb.CreateContext();
                addContext.PersistedTasks.Add(
                    new PersistedTask
                    {
                        Data = new GrayscaleRoutingRecheckTask(library),
                        Status = PersistedTaskStatus.Pending,
                        Order = 1,
                    }
                );
                await addContext.SaveChangesAsync(CancellationToken.None);
            });
        using var cts = new CancellationTokenSource();
        try
        {
            Task<bool> firstCall = GrayscaleRoutingRecheckScheduler.TryEnqueueAsync(
                _testDb.Context,
                queue,
                library,
                _logger,
                cts.Token
            );
            await firstEnqueueEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                firstCall.WaitAsync(TimeSpan.FromSeconds(5), ct)
            );

            Assert.True(GrayscaleRoutingRecheckScheduler.ForgetLibrary(library.Id));

            // Without clearing the abandoned in-flight entry, this caller would wait for the
            // default timeout before recovering; ForgetLibrary must let it enqueue immediately.
            bool secondEnqueued = await GrayscaleRoutingRecheckScheduler
                .TryEnqueueAsync(_testDb.Context, queue, library, _logger, ct)
                .WaitAsync(TimeSpan.FromSeconds(1), ct);
            Assert.True(secondEnqueued);
            Assert.Equal(2, Volatile.Read(ref enqueueCalls));
        }
        finally
        {
            releaseFirstEnqueue.TrySetException(new InvalidOperationException("cleanup"));
            GrayscaleRoutingRecheckScheduler.ForgetLibrary(library.Id);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ForgetLibrary_WhenNothingTracked_ReturnsFalse()
    {
        Assert.False(GrayscaleRoutingRecheckScheduler.ForgetLibrary(6998));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryEnqueueAsync_WhenLibraryIsNull_ReturnsFalseWithoutEnqueueing()
    {
        bool enqueued = await GrayscaleRoutingRecheckScheduler.TryEnqueueAsync(
            _testDb.Context,
            _taskQueue,
            null,
            _logger,
            TestContext.Current.CancellationToken
        );

        Assert.False(enqueued);
        await _taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<GrayscaleRoutingRecheckTask>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryEnqueueAsync_WhenTaskQueueIsNull_ReturnsFalseWithoutThrowing()
    {
        var library = new Library { Id = 6006, Name = "Library" };

        bool enqueued = await GrayscaleRoutingRecheckScheduler.TryEnqueueAsync(
            _testDb.Context,
            null,
            library,
            _logger,
            TestContext.Current.CancellationToken
        );

        Assert.False(enqueued);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryEnqueueAsync_WhenCancellationRequestedDuringEnqueue_PropagatesOperationCanceledException()
    {
        var library = new Library { Id = 6007, Name = "Library" };
        using var cts = new CancellationTokenSource();
        _taskQueue
            .EnqueueAsync(Arg.Any<GrayscaleRoutingRecheckTask>())
            .Returns(_ =>
            {
                cts.Cancel();
                return Task.FromCanceled(cts.Token);
            });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            GrayscaleRoutingRecheckScheduler.TryEnqueueAsync(
                _testDb.Context,
                _taskQueue,
                library,
                _logger,
                cts.Token
            )
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryEnqueueAsync_WhenEnqueueThrows_LogsWarningAndReturnsFalse()
    {
        var library = new Library { Id = 6008, Name = "Library" };
        _taskQueue
            .EnqueueAsync(Arg.Any<GrayscaleRoutingRecheckTask>())
            .Returns(Task.FromException(new InvalidOperationException("queue unavailable")));

        bool enqueued = await GrayscaleRoutingRecheckScheduler.TryEnqueueAsync(
            _testDb.Context,
            _taskQueue,
            library,
            _logger,
            TestContext.Current.CancellationToken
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
