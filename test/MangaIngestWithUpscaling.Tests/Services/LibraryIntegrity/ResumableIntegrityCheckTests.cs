using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text.Json;
using MangaIngestWithUpscaling.Configuration;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.Analysis;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.ChapterManagement;
using MangaIngestWithUpscaling.Services.ChapterRecognition;
using MangaIngestWithUpscaling.Services.LibraryIntegrity;
using MangaIngestWithUpscaling.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Services.CbzConversion;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using TestContext = Xunit.TestContext;

namespace MangaIngestWithUpscaling.Tests.Services.LibraryIntegrity;

public class ResumableIntegrityCheckTests : IAsyncDisposable
{
    private readonly TestDatabase _db;
    private readonly IDbContextFactory<ApplicationDbContext> _factory;
    private readonly List<string> _tempDirs = [];

    public ResumableIntegrityCheckTests()
    {
        _db = TestDatabaseFactory.Create();
        _factory = new TestDbContextFactory(_db);
    }

    public async ValueTask DisposeAsync()
    {
        await _db.DisposeAsync();
        foreach (string dir in _tempDirs)
        {
            try
            {
                if (Directory.Exists(dir))
                {
                    Directory.Delete(dir, recursive: true);
                }
            }
            catch
            {
                // Best-effort temp cleanup.
            }
        }
    }

    [Fact]
    public void ContiguousTracker_OutOfOrderCompletion_AdvancesStrictlyContiguously()
    {
        var tracker = new ContiguousChapterCheckpointTracker([10, 20, 30, 40, 50]);

        Assert.Null(tracker.LowWaterMarkChapterId);
        Assert.False(tracker.IsComplete);

        Assert.Null(tracker.MarkCompleted(30));
        Assert.Null(tracker.MarkCompleted(20));
        Assert.Null(tracker.MarkCompleted(50));

        // Completing 10 closes the gap across 10, 20, 30, stopping before unfinished 40.
        Assert.Equal(30, tracker.MarkCompleted(10));
        Assert.False(tracker.IsComplete);

        // Duplicate and unknown IDs are safe no-ops.
        Assert.Equal(30, tracker.MarkCompleted(10));
        Assert.Equal(30, tracker.MarkCompleted(999));

        // Completing 40 closes the gap across 40 and 50.
        Assert.Equal(50, tracker.MarkCompleted(40));
        Assert.True(tracker.IsComplete);
    }

    [Fact]
    public void ContiguousTracker_EmptyAndInitialLowWaterMark_Preserved()
    {
        var empty = new ContiguousChapterCheckpointTracker([]);
        Assert.Null(empty.LowWaterMarkChapterId);
        Assert.True(empty.IsComplete);

        var resumed = new ContiguousChapterCheckpointTracker([15, 25], 10);
        Assert.Equal(10, resumed.LowWaterMarkChapterId);
        Assert.False(resumed.IsComplete);

        Assert.Equal(10, resumed.MarkCompleted(25));
        Assert.Equal(25, resumed.MarkCompleted(15));
        Assert.True(resumed.IsComplete);
    }

    [Fact]
    public void ContiguousTracker_NonAscendingInput_Throws()
    {
        Assert.Throws<ArgumentException>(() => new ContiguousChapterCheckpointTracker([10, 10]));
        Assert.Throws<ArgumentException>(() => new ContiguousChapterCheckpointTracker([20, 10]));
    }

    [Fact]
    public async Task ContiguousTracker_ConcurrentOutOfOrderCompletions_FinishesAtMaxId()
    {
        int[] ids = Enumerable.Range(1, 200).Select(i => i * 3).ToArray();
        var tracker = new ContiguousChapterCheckpointTracker(ids);

        await Parallel.ForEachAsync(ids.Reverse(), TestContext.Current.CancellationToken, (id, _) =>
        {
            tracker.MarkCompleted(id);
            return ValueTask.CompletedTask;
        });

        Assert.Equal(ids[^1], tracker.LowWaterMarkChapterId);
        Assert.True(tracker.IsComplete);
    }

    [Fact]
    public void LibraryIntegrityCheckTask_Serialization_RoundTripsCheckpointFields()
    {
        var original = new LibraryIntegrityCheckTask
        {
            LibraryId = 7,
            LibraryName = "Main",
            LastCompletedChapterId = 42,
            ChaptersPhaseCompleted = true,
        };

        string json = JsonSerializer.Serialize<BaseTask>(original, TaskJsonOptionsProvider.Options);
        var roundTripped = JsonSerializer.Deserialize<BaseTask>(
            json,
            TaskJsonOptionsProvider.Options
        );

        var typed = Assert.IsType<LibraryIntegrityCheckTask>(roundTripped);
        Assert.Equal(7, typed.LibraryId);
        Assert.Equal("Main", typed.LibraryName);
        Assert.Equal(42, typed.LastCompletedChapterId);
        Assert.True(typed.ChaptersPhaseCompleted);

        // Older persisted payloads without checkpoint fields default cleanly.
        string legacyJson =
            """{"$type":"LibraryIntegrityCheckTask","LibraryName":"Old","LibraryId":3}""";
        var legacy = Assert.IsType<LibraryIntegrityCheckTask>(
            JsonSerializer.Deserialize<BaseTask>(legacyJson, TaskJsonOptionsProvider.Options)
        );
        Assert.Null(legacy.LastCompletedChapterId);
        Assert.False(legacy.ChaptersPhaseCompleted);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_FreshRun_StartsFromZeroAndCheckpointsCompletion()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, List<int> chapterIds) = await SeedLibraryWithChaptersAsync(4, ct);

        await using ApplicationDbContext ctx = _db.CreateContext();
        LibraryIntegrityChecker checker = CreateChecker(ctx);

        var progressReports = new ConcurrentQueue<IntegrityProgress>();
        var checkpoints = new List<IntegrityCheckCheckpoint>();
        var visitedChapters = new ConcurrentBag<int>();

        using (
            TaskExecutionContext.Begin(
                new TaskExecutionScope(taskId: 1, tryAcquireLease: (scopes, _) =>
                {
                    foreach (TaskLockRequest req in scopes)
                    {
                        if (req.ScopeKind == TaskLockScopeKind.Chapter)
                        {
                            visitedChapters.Add(req.ScopeId);
                        }
                    }

                    return Task.FromResult<IDisposable?>(NoOpDisposable.Instance);
                })
            )
        )
        {
            await checker.CheckIntegrity(
                library,
                new SynchronousProgress<IntegrityProgress>(progressReports.Enqueue),
                checkpoint: null,
                onCheckpoint: (cp, _) =>
                {
                    lock (checkpoints)
                    {
                        checkpoints.Add(cp);
                    }

                    return Task.FromResult(true);
                },
                ct
            );
        }

        Assert.Equal(chapterIds, visitedChapters.OrderBy(id => id).ToList());
        IntegrityProgress firstReport = Assert.Single(progressReports.Take(1));
        Assert.Equal(chapterIds.Count, firstReport.Total);
        Assert.Equal(0, firstReport.Current);

        IntegrityCheckCheckpoint last = Assert.Single(checkpoints);
        Assert.Equal(chapterIds[^1], last.LastCompletedChapterId);
        Assert.True(last.ChaptersPhaseCompleted);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_ResumeFromLowWaterMark_SkipsCompletedAndSeedsProgress()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, List<int> chapterIds) = await SeedLibraryWithChaptersAsync(5, ct);
        int resumeAfterId = chapterIds[2]; // First 3 chapters completed, 2 remain.

        await using ApplicationDbContext ctx = _db.CreateContext();
        LibraryIntegrityChecker checker = CreateChecker(ctx);

        var progressReports = new ConcurrentQueue<IntegrityProgress>();
        var checkpoints = new List<IntegrityCheckCheckpoint>();
        var visitedChapters = new ConcurrentBag<int>();

        using (
            TaskExecutionContext.Begin(
                new TaskExecutionScope(taskId: 1, tryAcquireLease: (scopes, _) =>
                {
                    foreach (TaskLockRequest req in scopes)
                    {
                        if (req.ScopeKind == TaskLockScopeKind.Chapter)
                        {
                            visitedChapters.Add(req.ScopeId);
                        }
                    }

                    return Task.FromResult<IDisposable?>(NoOpDisposable.Instance);
                })
            )
        )
        {
            await checker.CheckIntegrity(
                library,
                new SynchronousProgress<IntegrityProgress>(progressReports.Enqueue),
                checkpoint: new IntegrityCheckCheckpoint(
                    LastCompletedChapterId: resumeAfterId,
                    ChaptersPhaseCompleted: false
                ),
                onCheckpoint: (cp, _) =>
                {
                    lock (checkpoints)
                    {
                        checkpoints.Add(cp);
                    }

                    return Task.FromResult(true);
                },
                ct
            );
        }

        Assert.Equal(chapterIds.Skip(3).ToList(), visitedChapters.OrderBy(id => id).ToList());
        IntegrityProgress firstReport = Assert.Single(progressReports.Take(1));
        Assert.Equal(5, firstReport.Total);
        Assert.Equal(3, firstReport.Current);

        IntegrityCheckCheckpoint last = checkpoints.Last();
        Assert.Equal(chapterIds[^1], last.LastCompletedChapterId);
        Assert.True(last.ChaptersPhaseCompleted);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_ChaptersPhaseCompleted_SkipsEntireChapterLoop()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, List<int> chapterIds) = await SeedLibraryWithChaptersAsync(3, ct);

        await using ApplicationDbContext ctx = _db.CreateContext();
        LibraryIntegrityChecker checker = CreateChecker(ctx);

        var visitedChapters = new ConcurrentBag<int>();
        var progressReports = new ConcurrentQueue<IntegrityProgress>();
        bool checkpointCalled = false;

        using (
            TaskExecutionContext.Begin(
                new TaskExecutionScope(taskId: 1, tryAcquireLease: (scopes, _) =>
                {
                    foreach (TaskLockRequest req in scopes)
                    {
                        if (req.ScopeKind == TaskLockScopeKind.Chapter)
                        {
                            visitedChapters.Add(req.ScopeId);
                        }
                    }

                    return Task.FromResult<IDisposable?>(NoOpDisposable.Instance);
                })
            )
        )
        {
            await checker.CheckIntegrity(
                library,
                new SynchronousProgress<IntegrityProgress>(progressReports.Enqueue),
                checkpoint: new IntegrityCheckCheckpoint(
                    LastCompletedChapterId: chapterIds[^1],
                    ChaptersPhaseCompleted: true
                ),
                onCheckpoint: (_, _) =>
                {
                    checkpointCalled = true;
                    return Task.FromResult(true);
                },
                ct
            );
        }

        Assert.Empty(visitedChapters);
        Assert.False(checkpointCalled);
        IntegrityProgress firstReport = Assert.Single(progressReports.Take(1));
        Assert.Equal(3, firstReport.Total);
        Assert.Equal(3, firstReport.Current);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_PeriodicCheckpoint_FiresDuringChapterLoopAndIsMonotonic()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, List<int> chapterIds) = await SeedLibraryWithChaptersAsync(55, ct);

        await using ApplicationDbContext ctx = _db.CreateContext();
        LibraryIntegrityChecker checker = CreateChecker(ctx);

        var checkpoints = new List<IntegrityCheckCheckpoint>();
        await checker.CheckIntegrity(
            library,
            new SynchronousProgress<IntegrityProgress>(_ => { }),
            checkpoint: null,
            onCheckpoint: (cp, _) =>
            {
                lock (checkpoints)
                {
                    checkpoints.Add(cp);
                }

                return Task.FromResult(true);
            },
            ct
        );

        Assert.Contains(checkpoints, cp =>
            !cp.ChaptersPhaseCompleted && cp.LastCompletedChapterId.HasValue
        );

        int? previousChapterId = null;
        foreach (IntegrityCheckCheckpoint cp in checkpoints)
        {
            if (cp.LastCompletedChapterId.HasValue)
            {
                Assert.True(
                    !previousChapterId.HasValue
                        || cp.LastCompletedChapterId.Value >= previousChapterId.Value,
                    $"Checkpoint regressed from {previousChapterId} to {cp.LastCompletedChapterId}."
                );
                previousChapterId = cp.LastCompletedChapterId;
            }
        }

        Assert.Equal(chapterIds[^1], checkpoints[^1].LastCompletedChapterId);
        Assert.True(checkpoints[^1].ChaptersPhaseCompleted);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_CheckpointPersistenceFailure_RetriesOnExitFlush()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, List<int> chapterIds) = await SeedLibraryWithChaptersAsync(30, ct);

        await using ApplicationDbContext ctx = _db.CreateContext();
        LibraryIntegrityChecker checker = CreateChecker(ctx);

        var attempts = new List<(IntegrityCheckCheckpoint Checkpoint, bool Persisted)>();
        bool failNext = true;

        await checker.CheckIntegrity(
            library,
            new SynchronousProgress<IntegrityProgress>(_ => { }),
            checkpoint: null,
            onCheckpoint: (cp, _) =>
            {
                bool succeed = !failNext;
                failNext = false;
                lock (attempts)
                {
                    attempts.Add((cp, succeed));
                }

                return Task.FromResult(succeed);
            },
            ct
        );

        // First periodic save returned false; exit flush retried and durably persisted completion.
        Assert.True(attempts.Count >= 2);
        Assert.False(attempts[0].Persisted);
        Assert.False(attempts[0].Checkpoint.ChaptersPhaseCompleted);
        Assert.True(attempts[^1].Persisted);
        Assert.Equal(chapterIds[^1], attempts[^1].Checkpoint.LastCompletedChapterId);
        Assert.True(attempts[^1].Checkpoint.ChaptersPhaseCompleted);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_PermanentlyBusyChapter_DoesNotMarkChaptersPhaseCompleted()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, List<int> chapterIds) = await SeedLibraryWithChaptersAsync(4, ct);
        int permanentlyBusyId = chapterIds[1];

        await using ApplicationDbContext ctx = _db.CreateContext();
        LibraryIntegrityChecker checker = CreateChecker(ctx);

        var checkpoints = new List<IntegrityCheckCheckpoint>();
        using (
            TaskExecutionContext.Begin(
                new TaskExecutionScope(taskId: 1, tryAcquireLease: (scopes, _) =>
                {
                    foreach (TaskLockRequest req in scopes)
                    {
                        if (
                            req.ScopeKind == TaskLockScopeKind.Chapter
                            && req.ScopeId == permanentlyBusyId
                        )
                        {
                            return Task.FromResult<IDisposable?>(null);
                        }
                    }

                    return Task.FromResult<IDisposable?>(NoOpDisposable.Instance);
                })
            )
        )
        {
            await checker.CheckIntegrity(
                library,
                new SynchronousProgress<IntegrityProgress>(_ => { }),
                checkpoint: null,
                onCheckpoint: (cp, _) =>
                {
                    lock (checkpoints)
                    {
                        checkpoints.Add(cp);
                    }

                    return Task.FromResult(true);
                },
                ct
            );
        }

        IntegrityCheckCheckpoint finalCheckpoint = Assert.Single(checkpoints);
        Assert.Equal(chapterIds[0], finalCheckpoint.LastCompletedChapterId);
        Assert.False(finalCheckpoint.ChaptersPhaseCompleted);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_EmptyLibraryAndDeletedBeforeResume_MarksPhaseCompleted()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library emptyLibrary, _) = await SeedLibraryWithChaptersAsync(0, ct);

        await using ApplicationDbContext ctx = _db.CreateContext();
        LibraryIntegrityChecker checker = CreateChecker(ctx);

        var freshCheckpoints = new List<IntegrityCheckCheckpoint>();
        await checker.CheckIntegrity(
            emptyLibrary,
            new SynchronousProgress<IntegrityProgress>(_ => { }),
            checkpoint: null,
            onCheckpoint: (cp, _) =>
            {
                freshCheckpoints.Add(cp);
                return Task.FromResult(true);
            },
            ct
        );
        IntegrityCheckCheckpoint emptyFinal = Assert.Single(freshCheckpoints);
        Assert.Null(emptyFinal.LastCompletedChapterId);
        Assert.True(emptyFinal.ChaptersPhaseCompleted);

        var resumedCheckpoints = new List<IntegrityCheckCheckpoint>();
        await checker.CheckIntegrity(
            emptyLibrary,
            new SynchronousProgress<IntegrityProgress>(_ => { }),
            checkpoint: new IntegrityCheckCheckpoint(
                LastCompletedChapterId: 999,
                ChaptersPhaseCompleted: false
            ),
            onCheckpoint: (cp, _) =>
            {
                resumedCheckpoints.Add(cp);
                return Task.FromResult(true);
            },
            ct
        );
        IntegrityCheckCheckpoint resumedFinal = Assert.Single(resumedCheckpoints);
        Assert.Equal(999, resumedFinal.LastCompletedChapterId);
        Assert.True(resumedFinal.ChaptersPhaseCompleted);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_CancellationMidRun_FlushesNonNullLowWaterMarkWithNoneToken()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, List<int> chapterIds) = await SeedLibraryWithChaptersAsync(8, ct);

        await using ApplicationDbContext ctx = _db.CreateContext();
        // Run sequentially so chapter[0] deterministically finishes before chapter[>=1] triggers
        // cancellation on a loaded runner.
        LibraryIntegrityChecker checker = CreateChecker(ctx, maxParallelism: 1);

        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var checkpoints =
            new List<(IntegrityCheckCheckpoint Checkpoint, bool TokenCanBeCanceled)>();
        int firstChapterId = chapterIds[0];
        int firstChapterDisposed = 0;
        int canceledOnChapterId = 0;

        using (
            TaskExecutionContext.Begin(
                new TaskExecutionScope(taskId: 1, tryAcquireLease: (scopes, _) =>
                {
                    foreach (TaskLockRequest req in scopes)
                    {
                        if (req.ScopeKind != TaskLockScopeKind.Chapter)
                        {
                            continue;
                        }

                        if (req.ScopeId == firstChapterId)
                        {
                            return Task.FromResult<IDisposable?>(
                                new CallbackDisposable(() =>
                                    Interlocked.Exchange(ref firstChapterDisposed, 1)
                                )
                            );
                        }

                        // Cancel only after chapter[0] has already finished (lease disposed) and
                        // while chapter[>=1] is being leased so the low-water mark must be non-null.
                        if (
                            Volatile.Read(ref firstChapterDisposed) == 1
                            && req.ScopeId > firstChapterId
                            && Interlocked.CompareExchange(ref canceledOnChapterId, req.ScopeId, 0)
                                == 0
                        )
                        {
                            runCts.Cancel();
                            return Task.FromCanceled<IDisposable?>(runCts.Token);
                        }
                    }

                    return Task.FromResult<IDisposable?>(NoOpDisposable.Instance);
                })
            )
        )
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                checker.CheckIntegrity(
                    library,
                    new SynchronousProgress<IntegrityProgress>(_ => { }),
                    checkpoint: null,
                    onCheckpoint: (cp, persistCt) =>
                    {
                        lock (checkpoints)
                        {
                            checkpoints.Add((cp, persistCt.CanBeCanceled));
                        }

                        return Task.FromResult(true);
                    },
                    runCts.Token
                )
            );
        }

        Assert.True(canceledOnChapterId > 0);
        Assert.NotEmpty(checkpoints);
        (IntegrityCheckCheckpoint finalCheckpoint, bool finalCanBeCanceled) = checkpoints[^1];
        Assert.False(finalCanBeCanceled);
        Assert.False(finalCheckpoint.ChaptersPhaseCompleted);
        Assert.NotNull(finalCheckpoint.LastCompletedChapterId);
        Assert.True(finalCheckpoint.LastCompletedChapterId >= firstChapterId);
        Assert.True(finalCheckpoint.LastCompletedChapterId < canceledOnChapterId);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_ChaptersPhaseCompleted_OrphanScanThrows_DoesNotCallCheckpoint()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, List<int> chapterIds) = await SeedLibraryWithChaptersAsync(2, ct);

        await using ApplicationDbContext ctx = _db.CreateContext();
        LibraryIntegrityChecker checker = CreateChecker(ctx);
        bool checkpointCalled = false;

        // Pass an already-canceled token so orphan scan aborts after entering the resumed phase.
        using var canceledCts = new CancellationTokenSource();
        await canceledCts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            checker.CheckIntegrity(
                library,
                new SynchronousProgress<IntegrityProgress>(_ => { }),
                checkpoint: new IntegrityCheckCheckpoint(
                    LastCompletedChapterId: chapterIds[^1],
                    ChaptersPhaseCompleted: true
                ),
                onCheckpoint: (_, _) =>
                {
                    checkpointCalled = true;
                    return Task.FromResult(true);
                },
                canceledCts.Token
            )
        );

        Assert.False(checkpointCalled);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task LibraryIntegrityCheckTask_PersistenceReturnsZeroRows_ReturnsFalseAndDoesNotAdvance()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, List<int> chapterIds) = await SeedLibraryWithChaptersAsync(2, ct);

        // Insert a task row that is already terminal (Completed) so guarded UpdateTaskDataAsync returns 0.
        int taskId;
        await using (ApplicationDbContext seedCtx = _db.CreateContext())
        {
            var row = new PersistedTask
            {
                TaskType = nameof(LibraryIntegrityCheckTask),
                Data = new LibraryIntegrityCheckTask(library)
                {
                    LastCompletedChapterId = chapterIds[0],
                    ChaptersPhaseCompleted = false,
                },
                Status = PersistedTaskStatus.Completed,
            };
            seedCtx.PersistedTasks.Add(row);
            await seedCtx.SaveChangesAsync(ct);
            taskId = row.Id;
        }

        var persistence = new TaskPersistenceService(new DbContextScopeFactory(_factory));
        bool? callbackResult = null;

        var fakeChecker = Substitute.For<ILibraryIntegrityChecker>();
        fakeChecker
            .CheckIntegrity(
                Arg.Any<Library>(),
                Arg.Any<IProgress<IntegrityProgress>>(),
                Arg.Any<IntegrityCheckCheckpoint?>(),
                Arg.Any<Func<IntegrityCheckCheckpoint, CancellationToken, Task<bool>>?>(),
                Arg.Any<CancellationToken?>()
            )
            .Returns(
                async Task<bool> (ci) =>
                {
                    var onCheckpoint = ci.ArgAt<Func<
                        IntegrityCheckCheckpoint,
                        CancellationToken,
                        Task<bool>
                    >?>(3);
                    Assert.NotNull(onCheckpoint);
                    callbackResult = await onCheckpoint(
                        new IntegrityCheckCheckpoint(chapterIds[1], ChaptersPhaseCompleted: true),
                        CancellationToken.None
                    );
                    return false;
                }
            );

        var services = new ServiceCollection();
        services.AddScoped(_ => _factory.CreateDbContext());
        services.AddSingleton(fakeChecker);
        services.AddSingleton<ITaskPersistenceService>(persistence);
        services.AddSingleton(Substitute.For<IStringLocalizer<LibraryIntegrityCheckTask>>());
        services.AddLogging();
        await using ServiceProvider provider = services.BuildServiceProvider();

        var task = new LibraryIntegrityCheckTask(library)
        {
            LastCompletedChapterId = chapterIds[0],
            ChaptersPhaseCompleted = false,
        };

        using (TaskExecutionContext.Begin(taskId))
        {
            await task.ProcessAsync(provider, ct);
        }

        Assert.False(callbackResult);
        Assert.Equal(chapterIds[0], task.LastCompletedChapterId);
        Assert.False(task.ChaptersPhaseCompleted);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task LibraryIntegrityCheckTask_PersistsCheckpointDataOnlyWithoutOverwritingStatusOrLease()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, List<int> chapterIds) = await SeedLibraryWithChaptersAsync(3, ct);

        DateTime heartbeat = new(2026, 12, 29, 10, 0, 0, DateTimeKind.Utc);
        DateTime leaseExpiry = heartbeat.AddMinutes(5);
        int taskId;
        await using (ApplicationDbContext seedCtx = _db.CreateContext())
        {
            var row = new PersistedTask
            {
                TaskType = nameof(LibraryIntegrityCheckTask),
                Data = new LibraryIntegrityCheckTask(library)
                {
                    LastCompletedChapterId = chapterIds[0],
                    ChaptersPhaseCompleted = false,
                },
                Status = PersistedTaskStatus.Processing,
                AssignedWorkerId = "local-worker-1",
                Attempt = 2,
                LastHeartbeatUtc = heartbeat,
                LeaseExpiresAtUtc = leaseExpiry,
            };
            seedCtx.PersistedTasks.Add(row);
            await seedCtx.SaveChangesAsync(ct);
            taskId = row.Id;
        }

        var scopeFactory = new DbContextScopeFactory(_factory);
        var persistence = new TaskPersistenceService(scopeFactory);
        IntegrityCheckCheckpoint? capturedInitialCheckpoint = null;

        var fakeChecker = Substitute.For<ILibraryIntegrityChecker>();
        fakeChecker
            .CheckIntegrity(
                Arg.Any<Library>(),
                Arg.Any<IProgress<IntegrityProgress>>(),
                Arg.Any<IntegrityCheckCheckpoint?>(),
                Arg.Any<Func<IntegrityCheckCheckpoint, CancellationToken, Task<bool>>?>(),
                Arg.Any<CancellationToken?>()
            )
            .Returns(
                async Task<bool> (ci) =>
                {
                    capturedInitialCheckpoint = ci.ArgAt<IntegrityCheckCheckpoint?>(2);
                    var onCheckpoint = ci.ArgAt<Func<
                        IntegrityCheckCheckpoint,
                        CancellationToken,
                        Task<bool>
                    >?>(3);
                    Assert.NotNull(onCheckpoint);
                    Assert.True(
                        await onCheckpoint(
                            new IntegrityCheckCheckpoint(
                                chapterIds[1],
                                ChaptersPhaseCompleted: false
                            ),
                            CancellationToken.None
                        )
                    );
                    throw new OperationCanceledException("simulated shutdown");
                }
            );

        var services = new ServiceCollection();
        services.AddScoped(_ => _factory.CreateDbContext());
        services.AddSingleton(fakeChecker);
        services.AddSingleton<ITaskPersistenceService>(persistence);
        services.AddSingleton(Substitute.For<IStringLocalizer<LibraryIntegrityCheckTask>>());
        services.AddLogging();
        await using ServiceProvider provider = services.BuildServiceProvider();

        var task = new LibraryIntegrityCheckTask(library)
        {
            LastCompletedChapterId = chapterIds[0],
            ChaptersPhaseCompleted = false,
        };

        using (TaskExecutionContext.Begin(taskId))
        {
            await Assert.ThrowsAsync<OperationCanceledException>(() =>
                task.ProcessAsync(provider, ct)
            );
        }

        Assert.Equal(new IntegrityCheckCheckpoint(chapterIds[0], false), capturedInitialCheckpoint);
        Assert.Equal(chapterIds[1], task.LastCompletedChapterId);
        Assert.False(task.ChaptersPhaseCompleted);

        await using ApplicationDbContext verifyCtx = _db.CreateContext();
        PersistedTask persisted = await verifyCtx
            .PersistedTasks.AsNoTracking()
            .SingleAsync(t => t.Id == taskId, ct);

        var persistedData = Assert.IsType<LibraryIntegrityCheckTask>(persisted.Data);
        Assert.Equal(chapterIds[1], persistedData.LastCompletedChapterId);
        Assert.False(persistedData.ChaptersPhaseCompleted);
        Assert.Equal(PersistedTaskStatus.Processing, persisted.Status);
        Assert.Equal("local-worker-1", persisted.AssignedWorkerId);
        Assert.Equal(2, persisted.Attempt);
        Assert.Equal(heartbeat, persisted.LastHeartbeatUtc);
        Assert.Equal(leaseExpiry, persisted.LeaseExpiresAtUtc);
    }

    private async Task<(Library Library, List<int> ChapterIds)> SeedLibraryWithChaptersAsync(
        int chapterCount,
        CancellationToken ct
    )
    {
        string temp = Directory.CreateTempSubdirectory("resumable-ic-").FullName;
        _tempDirs.Add(temp);

        string origRoot = Path.Combine(temp, "orig");
        string upRoot = Path.Combine(temp, "up");
        string seriesDir = Path.Combine(origRoot, "Series");
        Directory.CreateDirectory(seriesDir);
        Directory.CreateDirectory(upRoot);

        var library = new Library
        {
            Name = "TestLib",
            NotUpscaledLibraryPath = origRoot,
            UpscaledLibraryPath = upRoot,
        };
        var manga = new Manga { PrimaryTitle = "Series", Library = library };
        library.MangaSeries.Add(manga);

        for (int i = 1; i <= chapterCount; i++)
        {
            string fileName = $"ch{i:D3}.cbz";
            string rel = $"Series/{fileName}";
            CreateValidCbz(Path.Combine(origRoot, rel));
            manga.Chapters.Add(
                new Chapter
                {
                    FileName = fileName,
                    RelativePath = rel,
                    Manga = manga,
                    IsUpscaled = false,
                }
            );
        }

        await using ApplicationDbContext ctx = _db.CreateContext();
        ctx.Libraries.Add(library);
        await ctx.SaveChangesAsync(ct);

        List<int> chapterIds = manga.Chapters.Select(c => c.Id).OrderBy(id => id).ToList();
        return (library, chapterIds);
    }

    private static void CreateValidCbz(string path)
    {
        using var fs = File.Create(path);
        using var archive = new ZipArchive(fs, ZipArchiveMode.Create);
        ZipArchiveEntry entry = archive.CreateEntry("001.png");
        using Stream entryStream = entry.Open();
        // Minimal PNG header bytes.
        entryStream.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
    }

    private LibraryIntegrityChecker CreateChecker(ApplicationDbContext ctx, int maxParallelism = 2)
    {
        var metadata = Substitute.For<IMetadataHandlingService>();
        metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("Series", "Chapter", null)));

        var cbzConverter = Substitute.For<ICbzConverter>();
        cbzConverter.FixImageExtensionsInCbz(Arg.Any<string>()).Returns(false);

        return new LibraryIntegrityChecker(
            ctx,
            _factory,
            metadata,
            Substitute.For<IChapterInIngestRecognitionService>(),
            new ChapterProcessingService(
                ctx,
                Substitute.For<IUpscalerJsonHandlingService>(),
                Substitute.For<IFileSystem>(),
                Substitute.For<IStringLocalizer<ChapterProcessingService>>(),
                NullLogger<ChapterProcessingService>.Instance
            ),
            Substitute.For<ITaskQueue>(),
            cbzConverter,
            NullLogger<LibraryIntegrityChecker>.Instance,
            Options.Create(new IntegrityCheckerConfig { MaxParallelism = maxParallelism }),
            Substitute.For<ISplitProcessingCoordinator>(),
            new SplitProcessingStateManager(
                _factory,
                NullLogger<SplitProcessingStateManager>.Instance
            ),
            Substitute.For<IStringLocalizer<LibraryIntegrityChecker>>(),
            TestSchedulerFactory.Create(new DbContextScopeFactory(_factory))
        );
    }

    private sealed class SynchronousProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }

    private sealed class NoOpDisposable : IDisposable
    {
        public static readonly NoOpDisposable Instance = new();

        public void Dispose() { }
    }

    private sealed class CallbackDisposable(Action onDispose) : IDisposable
    {
        public void Dispose() => onDispose();
    }

    private sealed class DbContextScopeFactory(IDbContextFactory<ApplicationDbContext> dbFactory)
        : IServiceScopeFactory
    {
        public IServiceScope CreateScope()
        {
            var services = new ServiceCollection();
            services.AddScoped(_ => dbFactory.CreateDbContext());
            return services.BuildServiceProvider().CreateScope();
        }
    }
}
