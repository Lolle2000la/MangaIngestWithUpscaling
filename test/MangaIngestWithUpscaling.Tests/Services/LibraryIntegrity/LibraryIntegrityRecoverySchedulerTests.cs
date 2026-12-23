using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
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
    private readonly TestDatabaseHelper.TestDbContext _testDb;
    private readonly ITaskQueue _taskQueue = Substitute.For<ITaskQueue>();
    private readonly ILogger _logger = Substitute.For<ILogger>();

    public LibraryIntegrityRecoverySchedulerTests()
    {
        _testDb = TestDatabaseHelper.CreateDatabase();
    }

    public async ValueTask DisposeAsync() => await _testDb.DisposeAsync();

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryEnqueueAsync_WhenNoCheckExists_EnqueuesOnceAndReturnsTrue()
    {
        var library = new Library { Id = 42, Name = "Library" };

        bool enqueued = await LibraryIntegrityRecoveryScheduler.TryEnqueueAsync(
            _testDb.Context,
            _taskQueue,
            library,
            _logger,
            TestContext.Current.CancellationToken
        );

        Assert.True(enqueued);
        await _taskQueue
            .Received(1)
            .EnqueueAsync(Arg.Is<LibraryIntegrityCheckTask>(t => t.LibraryId == 42));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryEnqueueAsync_WhenCheckAlreadyPending_SkipsWithoutEnqueueing()
    {
        var library = new Library { Id = 42, Name = "Library" };
        _testDb.Context.PersistedTasks.Add(
            new PersistedTask
            {
                Data = new LibraryIntegrityCheckTask(library),
                Status = PersistedTaskStatus.Pending,
                Order = 1,
            }
        );
        await _testDb.Context.SaveChangesAsync(TestContext.Current.CancellationToken);

        bool enqueued = await LibraryIntegrityRecoveryScheduler.TryEnqueueAsync(
            _testDb.Context,
            _taskQueue,
            library,
            _logger,
            TestContext.Current.CancellationToken
        );

        Assert.False(enqueued);
        await _taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<LibraryIntegrityCheckTask>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryEnqueueAsync_WhenCheckIsProcessing_EnqueuesPendingFollowUp()
    {
        var library = new Library { Id = 42, Name = "Library" };
        _testDb.Context.PersistedTasks.Add(
            new PersistedTask
            {
                Data = new LibraryIntegrityCheckTask(library),
                Status = PersistedTaskStatus.Processing,
                Order = 1,
            }
        );
        await _testDb.Context.SaveChangesAsync(TestContext.Current.CancellationToken);

        bool enqueued = await LibraryIntegrityRecoveryScheduler.TryEnqueueAsync(
            _testDb.Context,
            _taskQueue,
            library,
            _logger,
            TestContext.Current.CancellationToken
        );

        Assert.True(enqueued);
        await _taskQueue
            .Received(1)
            .EnqueueAsync(Arg.Is<LibraryIntegrityCheckTask>(t => t.LibraryId == 42));
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData(PersistedTaskStatus.Completed)]
    [InlineData(PersistedTaskStatus.Failed)]
    [InlineData(PersistedTaskStatus.Canceled)]
    public async Task TryEnqueueAsync_WhenOnlyTerminalCheckExists_EnqueuesAgain(
        PersistedTaskStatus existingStatus
    )
    {
        var library = new Library { Id = 42, Name = "Library" };
        _testDb.Context.PersistedTasks.Add(
            new PersistedTask
            {
                Data = new LibraryIntegrityCheckTask(library),
                Status = existingStatus,
                Order = 1,
            }
        );
        await _testDb.Context.SaveChangesAsync(TestContext.Current.CancellationToken);

        bool enqueued = await LibraryIntegrityRecoveryScheduler.TryEnqueueAsync(
            _testDb.Context,
            _taskQueue,
            library,
            _logger,
            TestContext.Current.CancellationToken
        );

        Assert.True(enqueued);
        await _taskQueue
            .Received(1)
            .EnqueueAsync(Arg.Is<LibraryIntegrityCheckTask>(t => t.LibraryId == 42));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryEnqueueAsync_WhenPendingCheckBelongsToDifferentLibrary_Enqueues()
    {
        var library = new Library { Id = 42, Name = "Library" };
        _testDb.Context.PersistedTasks.Add(
            new PersistedTask
            {
                Data = new LibraryIntegrityCheckTask { LibraryId = 99, LibraryName = "Other" },
                Status = PersistedTaskStatus.Pending,
                Order = 1,
            }
        );
        await _testDb.Context.SaveChangesAsync(TestContext.Current.CancellationToken);

        bool enqueued = await LibraryIntegrityRecoveryScheduler.TryEnqueueAsync(
            _testDb.Context,
            _taskQueue,
            library,
            _logger,
            TestContext.Current.CancellationToken
        );

        Assert.True(enqueued);
        await _taskQueue
            .Received(1)
            .EnqueueAsync(Arg.Is<LibraryIntegrityCheckTask>(t => t.LibraryId == 42));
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
                "scheduler-test-not-upscaled"
            ),
            UpscaledLibraryPath = Path.Combine(Path.GetTempPath(), "scheduler-test-upscaled"),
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
            .EnqueueAsync(Arg.Any<LibraryIntegrityCheckTask>())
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

                await realQueue.EnqueueAsync(callInfo.Arg<LibraryIntegrityCheckTask>());
            });

        bool[] results = await Task.WhenAll(
            LibraryIntegrityRecoveryScheduler.TryEnqueueAsync(
                context1,
                queue,
                library,
                _logger,
                ct
            ),
            LibraryIntegrityRecoveryScheduler.TryEnqueueAsync(context2, queue, library, _logger, ct)
        );

        Assert.Equal(1, results.Count(r => r));
        Assert.Equal(1, results.Count(r => !r));

        await using ApplicationDbContext verify = await database.CreateContextAsync(ct);
        List<PersistedTask> allTasks = await verify.PersistedTasks.AsNoTracking().ToListAsync(ct);
        List<PersistedTask> checks = allTasks
            .Where(t => t.Data is LibraryIntegrityCheckTask check && check.LibraryId == library.Id)
            .ToList();
        PersistedTask enqueued = Assert.Single(checks);
        Assert.Equal(PersistedTaskStatus.Pending, enqueued.Status);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryEnqueueAsync_WhenEnqueueIgnoresCancellationAndBlocks_SecondCallerJoinsAndDeduplicatesAfterAbandonedInsert()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var library = new Library { Id = 4343, Name = "Library" };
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
            .EnqueueAsync(Arg.Any<LibraryIntegrityCheckTask>())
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
                        Data = new LibraryIntegrityCheckTask(library),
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
            Task<bool> firstCall = LibraryIntegrityRecoveryScheduler.TryEnqueueAsync(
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
            Task<bool> secondCall = LibraryIntegrityRecoveryScheduler.TryEnqueueAsync(
                _testDb.Context,
                queue,
                library,
                _logger,
                ct
            );
            await Task.Delay(TimeSpan.FromMilliseconds(150), ct);
            Assert.False(secondCall.IsCompleted);
            Assert.Equal(1, Volatile.Read(ref enqueueCalls));

            // Complete the abandoned enqueue (it inserts its persisted check): the joined caller
            // observes that check and skips enqueueing, leaving exactly one pending row.
            releaseFirstEnqueue.TrySetResult(true);
            await abandonedEnqueueCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.False(await secondCall.WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal(1, Volatile.Read(ref enqueueCalls));

            await using ApplicationDbContext verify = _testDb.CreateContext();
            List<PersistedTask> allTasks = await verify
                .PersistedTasks.AsNoTracking()
                .ToListAsync(ct);
            List<PersistedTask> checks = allTasks
                .Where(task =>
                    task.Data is LibraryIntegrityCheckTask check && check.LibraryId == library.Id
                )
                .ToList();
            Assert.Single(checks);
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

            LibraryIntegrityRecoveryScheduler.ForgetLibrary(library.Id);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryEnqueueAsync_WhenAbandonedEnqueueFaultsWithoutInserting_JoinedCallerRetriesAndRecovers()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var library = new Library { Id = 4344, Name = "Library" };
        var releaseFirstEnqueue = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var firstEnqueueEntered = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        int enqueueCalls = 0;
        var queue = Substitute.For<ITaskQueue>();
        queue
            .EnqueueAsync(Arg.Any<LibraryIntegrityCheckTask>())
            .Returns(async _ =>
            {
                int call = Interlocked.Increment(ref enqueueCalls);
                if (call == 1)
                {
                    firstEnqueueEntered.TrySetResult(true);
                    await releaseFirstEnqueue.Task;
                    return;
                }

                // The fresh enqueue succeeds and persists its pending check.
                await using ApplicationDbContext addContext = _testDb.CreateContext();
                addContext.PersistedTasks.Add(
                    new PersistedTask
                    {
                        Data = new LibraryIntegrityCheckTask(library),
                        Status = PersistedTaskStatus.Pending,
                        Order = 1,
                    }
                );
                await addContext.SaveChangesAsync(CancellationToken.None);
            });
        using var cts = new CancellationTokenSource();
        try
        {
            Task<bool> firstCall = LibraryIntegrityRecoveryScheduler.TryEnqueueAsync(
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

            Task<bool> secondCall = LibraryIntegrityRecoveryScheduler.TryEnqueueAsync(
                _testDb.Context,
                queue,
                library,
                _logger,
                ct
            );
            await Task.Delay(TimeSpan.FromMilliseconds(100), ct);
            Assert.False(secondCall.IsCompleted);

            // The abandoned enqueue faults without inserting a row; the joined caller must observe
            // the failure and enqueue its own recovery instead of silently dropping the request.
            releaseFirstEnqueue.TrySetException(
                new InvalidOperationException("abandoned enqueue failed")
            );
            Assert.True(await secondCall.WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal(2, Volatile.Read(ref enqueueCalls));

            await using ApplicationDbContext verify = _testDb.CreateContext();
            List<PersistedTask> allTasks = await verify
                .PersistedTasks.AsNoTracking()
                .ToListAsync(ct);
            List<PersistedTask> checks = allTasks
                .Where(task =>
                    task.Data is LibraryIntegrityCheckTask check && check.LibraryId == library.Id
                )
                .ToList();
            Assert.Single(checks);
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
            LibraryIntegrityRecoveryScheduler.ForgetLibrary(library.Id);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryEnqueueAsync_WhenAbandonedEnqueueNeverCompletes_TimesOutEvictsAndRecovers()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var library = new Library { Id = 4345, Name = "Library" };
        var releaseFirstEnqueue = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var firstEnqueueEntered = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        int enqueueCalls = 0;
        var queue = Substitute.For<ITaskQueue>();
        queue
            .EnqueueAsync(Arg.Any<LibraryIntegrityCheckTask>())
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
                        Data = new LibraryIntegrityCheckTask(library),
                        Status = PersistedTaskStatus.Pending,
                        Order = 1,
                    }
                );
                await addContext.SaveChangesAsync(CancellationToken.None);
            });
        using var cts = new CancellationTokenSource();
        try
        {
            Task<bool> firstCall = LibraryIntegrityRecoveryScheduler.TryEnqueueAsync(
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
            // and after its bounded wait it evicts the stale entry and enqueues its own recovery.
            bool secondEnqueued = await LibraryIntegrityRecoveryScheduler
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
            List<PersistedTask> checks = allTasks
                .Where(task =>
                    task.Data is LibraryIntegrityCheckTask check && check.LibraryId == library.Id
                )
                .ToList();
            Assert.Single(checks);
        }
        finally
        {
            releaseFirstEnqueue.TrySetException(new InvalidOperationException("cleanup"));
            LibraryIntegrityRecoveryScheduler.ForgetLibrary(library.Id);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ForgetLibrary_WhenAbandonedEnqueueIsStuck_ClearsInFlightAndAllowsImmediateRecovery()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var library = new Library { Id = 4346, Name = "Library" };
        var releaseFirstEnqueue = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var firstEnqueueEntered = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        int enqueueCalls = 0;
        var queue = Substitute.For<ITaskQueue>();
        queue
            .EnqueueAsync(Arg.Any<LibraryIntegrityCheckTask>())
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
                        Data = new LibraryIntegrityCheckTask(library),
                        Status = PersistedTaskStatus.Pending,
                        Order = 1,
                    }
                );
                await addContext.SaveChangesAsync(CancellationToken.None);
            });
        using var cts = new CancellationTokenSource();
        try
        {
            Task<bool> firstCall = LibraryIntegrityRecoveryScheduler.TryEnqueueAsync(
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

            Assert.True(LibraryIntegrityRecoveryScheduler.ForgetLibrary(library.Id));

            // Without clearing the abandoned in-flight entry, this caller would wait for the
            // default timeout before recovering; ForgetLibrary must let it enqueue immediately.
            bool secondEnqueued = await LibraryIntegrityRecoveryScheduler
                .TryEnqueueAsync(_testDb.Context, queue, library, _logger, ct)
                .WaitAsync(TimeSpan.FromSeconds(1), ct);
            Assert.True(secondEnqueued);
            Assert.Equal(2, Volatile.Read(ref enqueueCalls));
        }
        finally
        {
            releaseFirstEnqueue.TrySetException(new InvalidOperationException("cleanup"));
            LibraryIntegrityRecoveryScheduler.ForgetLibrary(library.Id);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryEnqueueAsync_WhenLibraryIsNull_ReturnsFalseWithoutEnqueueing()
    {
        bool enqueued = await LibraryIntegrityRecoveryScheduler.TryEnqueueAsync(
            _testDb.Context,
            _taskQueue,
            null,
            _logger,
            TestContext.Current.CancellationToken
        );

        Assert.False(enqueued);
        await _taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<LibraryIntegrityCheckTask>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryEnqueueAsync_WhenTaskQueueIsNull_ReturnsFalseWithoutThrowing()
    {
        var library = new Library { Id = 42, Name = "Library" };

        bool enqueued = await LibraryIntegrityRecoveryScheduler.TryEnqueueAsync(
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
        var library = new Library { Id = 42, Name = "Library" };
        using var cts = new CancellationTokenSource();
        _taskQueue
            .EnqueueAsync(Arg.Any<LibraryIntegrityCheckTask>())
            .Returns(_ =>
            {
                cts.Cancel();
                return Task.FromCanceled(cts.Token);
            });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            LibraryIntegrityRecoveryScheduler.TryEnqueueAsync(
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
        var library = new Library { Id = 42, Name = "Library" };
        _taskQueue
            .EnqueueAsync(Arg.Any<LibraryIntegrityCheckTask>())
            .Returns(Task.FromException(new InvalidOperationException("queue unavailable")));

        bool enqueued = await LibraryIntegrityRecoveryScheduler.TryEnqueueAsync(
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
