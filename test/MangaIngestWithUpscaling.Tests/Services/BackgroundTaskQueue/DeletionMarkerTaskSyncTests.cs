using System.Data.Common;
using System.Reflection;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.ChapterManagement;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.BackgroundTaskQueue;

/// <summary>
///     Coverage for the lifecycle sync between the persisted task rows and the singleton
///     in-memory deletion markers: enqueueing a <see cref="DeleteMangaTask" /> marks its manga
///     (and persists the recovery snapshot the marker is scoped from), non-delete payloads never
///     mark, pending cancellation/removal/retry/replay keep the marker ownership consistent
///     (task-id keyed, so two concurrent deletions of one manga cannot clear each other), and the
///     processor's success/failure/cancel/requeue branches clear or keep the marker exactly once.
///     The queue tests run against a real SQLite database file; the processor tests substitute
///     the persistence service and exercise the shared base flow directly.
/// </summary>
public class DeletionMarkerTaskSyncTests : IAsyncDisposable
{
    private readonly List<string> _dbFiles = [];
    private readonly List<ServiceProvider> _markerProviders = [];
    private readonly List<ServiceProvider> _processAsyncProviders = [];
    private readonly DeletionMarkerService _markers = new();
    private readonly ServiceProvider _provider;
    private readonly TaskQueue _taskQueue;

    public DeletionMarkerTaskSyncTests()
    {
        (_provider, _taskQueue) = BuildQueue(new ServiceCollection(), out string dbFile);
        _dbFiles.Add(dbFile);
        EnsureCreated(_provider);
    }

    public async ValueTask DisposeAsync()
    {
        await _provider.DisposeAsync();
        foreach (ServiceProvider provider in _markerProviders)
        {
            await provider.DisposeAsync();
        }

        foreach (ServiceProvider provider in _processAsyncProviders)
        {
            await provider.DisposeAsync();
        }

        SqliteConnection.ClearAllPools();
        foreach (string dbFile in _dbFiles)
        {
            try
            {
                File.Delete(dbFile);
            }
            catch (IOException)
            {
                // Best-effort cleanup of the temp databases.
            }
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task EnqueueAsync_DeleteMangaTask_MarksMangaAndPersistsRecoverySnapshot()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (int libraryId, int mangaId, int chapterId) = await SeedMangaAsync(ct);

        PersistedTask task = await EnqueueLastAsync(
            _provider,
            _taskQueue,
            new DeleteMangaTask(mangaId, deleteOriginalFiles: true, deleteUpscaledFiles: true),
            ct
        );

        // The marker is live right after the enqueue, scoped to the manga, its library and the
        // captured chapter.
        Assert.True(_markers.IsMangaMarkedForDeletion(mangaId));
        Assert.True(_markers.HasActiveDeletionMarkerInLibrary(libraryId));
        Assert.True(_markers.IsChapterMarkedForDeletion(chapterId));

        // The recovery snapshot captured at enqueue time is persisted with the row.
        PersistedTask? row = await FindTaskAsync(_provider, task.Id, ct);
        Assert.NotNull(row);
        DeleteMangaTask data = Assert.IsType<DeleteMangaTask>(row!.Data);
        MangaDeletionRecoverySnapshot snapshot = Assert.IsType<MangaDeletionRecoverySnapshot>(
            data.RecoverySnapshot
        );
        Assert.Equal(libraryId, snapshot.LibraryId);
        MangaDeletionRecoveryChapter chapter = Assert.Single(snapshot.Chapters);
        Assert.Equal(chapterId, chapter.ChapterId);
        Assert.Equal("chapter1.cbz", chapter.FileName);
        Assert.False(chapter.IsUpscaled);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task EnqueueAsync_NonDeleteTask_DoesNotMark()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        PersistedTask task = await EnqueueLastAsync(
            _provider,
            _taskQueue,
            new RenameMangaTask(10, "Renamed", false, "op-1"),
            ct
        );

        Assert.NotNull(await FindTaskAsync(_provider, task.Id, ct));
        Assert.False(_markers.HasAnyActiveMarker);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TryCancelPendingAsync_PendingDelete_RemovesRowAndClearsMarker()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        PersistedTask task = await EnqueueLastAsync(
            _provider,
            _taskQueue,
            new DeleteMangaTask(10, deleteOriginalFiles: true, deleteUpscaledFiles: true),
            ct
        );
        Assert.True(_markers.IsMangaMarkedForDeletion(10));

        PendingCancelOutcome outcome = await _taskQueue.TryCancelPendingAsync(task.Id);

        Assert.Equal(PendingCancelOutcome.Removed, outcome);
        Assert.Null(await FindTaskAsync(_provider, task.Id, ct));
        Assert.DoesNotContain(_taskQueue.GetStandardSnapshot(), t => t.Id == task.Id);
        Assert.False(_markers.IsMangaMarkedForDeletion(10));
        Assert.False(_markers.HasAnyActiveMarker);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TryCancelPendingAsync_TwoDeletesOfOneManga_CancelOneKeepsMarker()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        // Two concurrent deletion tasks for the same manga: the markers are keyed by task id, so
        // cancelling one deletion must not unmark the manga the other still owns.
        PersistedTask first = await EnqueueLastAsync(
            _provider,
            _taskQueue,
            new DeleteMangaTask(10, deleteOriginalFiles: true, deleteUpscaledFiles: true),
            ct
        );
        PersistedTask second = await EnqueueLastAsync(
            _provider,
            _taskQueue,
            new DeleteMangaTask(10, deleteOriginalFiles: true, deleteUpscaledFiles: true),
            ct
        );
        Assert.NotEqual(first.Id, second.Id);
        Assert.True(_markers.IsMangaMarkedForDeletion(10));

        PendingCancelOutcome outcome = await _taskQueue.TryCancelPendingAsync(first.Id);

        Assert.Equal(PendingCancelOutcome.Removed, outcome);
        Assert.Null(await FindTaskAsync(_provider, first.Id, ct));
        Assert.NotNull(await FindTaskAsync(_provider, second.Id, ct));
        Assert.True(_markers.IsMangaMarkedForDeletion(10));

        outcome = await _taskQueue.TryCancelPendingAsync(second.Id);

        Assert.Equal(PendingCancelOutcome.Removed, outcome);
        Assert.False(_markers.HasAnyActiveMarker);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TryCancelPendingAsync_ClaimWinsTheRace_MarkerStaysActive()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        // A second queue whose contexts carry the interceptor, so the race is observable.
        ClaimBeforeDeleteInterceptor interceptor = new(taskId: 0);
        await using ServiceProvider racingProvider = BuildQueue(
            new ServiceCollection(),
            out string racingDbFile,
            interceptor
        ).Provider;
        _dbFiles.Add(racingDbFile);
        EnsureCreated(racingProvider);

        TaskQueue racingQueue = new(
            racingProvider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<TaskQueue>.Instance
        );
        PersistedTask seeded = await EnqueueLastAsync(
            racingProvider,
            racingQueue,
            new DeleteMangaTask(2, deleteOriginalFiles: true, deleteUpscaledFiles: true),
            ct
        );
        interceptor.TaskId = seeded.Id;
        interceptor.Enabled = true;

        // Deterministic interleaving: the cancel reads the row as Pending, then the concurrent
        // claim commits before the conditional DELETE runs. The DELETE must affect no row.
        PendingCancelOutcome outcome = await racingQueue.TryCancelPendingAsync(seeded.Id);

        Assert.Equal(PendingCancelOutcome.NotPending, outcome);
        PersistedTask? row = await FindTaskAsync(racingProvider, seeded.Id, ct);
        Assert.NotNull(row);
        Assert.Equal(PersistedTaskStatus.Processing, row!.Status);
        // The winner of the race owns the row — and its marker: a lost cancel must not unmark.
        Assert.True(_markers.IsMangaMarkedForDeletion(2));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RemoveTaskAsync_DeleteMangaTask_ClearsMarker()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        PersistedTask task = await EnqueueLastAsync(
            _provider,
            _taskQueue,
            new DeleteMangaTask(10, deleteOriginalFiles: true, deleteUpscaledFiles: true),
            ct
        );
        Assert.True(_markers.IsMangaMarkedForDeletion(10));

        await _taskQueue.RemoveTaskAsync(task);

        Assert.Null(await FindTaskAsync(_provider, task.Id, ct));
        Assert.False(_markers.IsMangaMarkedForDeletion(10));
        Assert.False(_markers.HasAnyActiveMarker);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RemoveTasksAsync_DeleteMangaTasks_ClearsEveryMarker()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        PersistedTask first = await EnqueueLastAsync(
            _provider,
            _taskQueue,
            new DeleteMangaTask(10, deleteOriginalFiles: true, deleteUpscaledFiles: true),
            ct
        );
        PersistedTask second = await EnqueueLastAsync(
            _provider,
            _taskQueue,
            new DeleteMangaTask(11, deleteOriginalFiles: true, deleteUpscaledFiles: true),
            ct
        );
        Assert.True(_markers.IsMangaMarkedForDeletion(10));
        Assert.True(_markers.IsMangaMarkedForDeletion(11));

        await _taskQueue.RemoveTasksAsync([first, second]);

        Assert.Null(await FindTaskAsync(_provider, first.Id, ct));
        Assert.Null(await FindTaskAsync(_provider, second.Id, ct));
        Assert.False(_markers.HasAnyActiveMarker);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RetryAsync_FailedDeleteRow_ResurrectsAndReMarks()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        PersistedTask task = await EnqueueLastAsync(
            _provider,
            _taskQueue,
            new DeleteMangaTask(10, deleteOriginalFiles: true, deleteUpscaledFiles: true),
            ct
        );
        await SetStatusAsync(_provider, task.Id, PersistedTaskStatus.Failed, ct);
        // Simulate a marker lost while the row stayed Failed (e.g. a restart whose startup seed
        // has not run yet): the retry must re-establish it before the row is offered again.
        _markers.UnmarkMangaForDeletion(task.Id);
        Assert.False(_markers.HasAnyActiveMarker);

        await _taskQueue.RetryAsync(task);

        PersistedTask? row = await FindTaskAsync(_provider, task.Id, ct);
        Assert.NotNull(row);
        Assert.Equal(PersistedTaskStatus.Pending, row!.Status);
        Assert.True(_markers.IsMangaMarkedForDeletion(10));
        Assert.Contains(_taskQueue.GetStandardSnapshot(), t => t.Id == task.Id);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ReplayPendingOrFailed_MarksActiveRowsAndSkipsCompleted()
    {
        // Rows seeded straight into the database: the restart scenario where the persisted rows
        // exist but the in-memory queue (and the markers) are empty.
        CancellationToken ct = TestContext.Current.CancellationToken;
        int pendingId;
        int failedId;
        int completedId;
        using (IServiceScope scope = _provider.CreateScope())
        {
            ApplicationDbContext db =
                scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            PersistedTask pendingRow = new()
            {
                Data = new DeleteMangaTask(
                    10,
                    deleteOriginalFiles: true,
                    deleteUpscaledFiles: true
                ),
                Status = PersistedTaskStatus.Pending,
                Order = 1,
            };
            PersistedTask failedRow = new()
            {
                Data = new DeleteMangaTask(11, deleteOriginalFiles: true, deleteUpscaledFiles: true)
                {
                    RecoverySnapshot = new MangaDeletionRecoverySnapshot(
                        4,
                        [new MangaDeletionRecoveryChapter(110, "Sync Manga/a.cbz", "a.cbz", false)]
                    ),
                },
                Status = PersistedTaskStatus.Failed,
                RetryCount = 1,
                Order = 2,
            };
            PersistedTask completedRow = new()
            {
                Data = new DeleteMangaTask(
                    12,
                    deleteOriginalFiles: true,
                    deleteUpscaledFiles: true
                ),
                Status = PersistedTaskStatus.Completed,
                Order = 3,
            };
            db.PersistedTasks.AddRange(pendingRow, failedRow, completedRow);
            await db.SaveChangesAsync(ct);
            pendingId = pendingRow.Id;
            failedId = failedRow.Id;
            completedId = completedRow.Id;
        }

        Assert.False(_markers.HasAnyActiveMarker);

        await _taskQueue.ReplayPendingOrFailed(ct);

        // The Pending row and the retryable Failed row are marked again; the completed row is
        // not a replay candidate.
        Assert.True(_markers.IsMangaMarkedForDeletion(10));
        Assert.True(_markers.IsMangaMarkedForDeletion(11));
        Assert.True(_markers.IsChapterMarkedForDeletion(110));
        Assert.False(_markers.IsMangaMarkedForDeletion(12));

        // The replayed rows are back in the in-memory queue; the completed row is not, and the
        // Failed row transitioned to Pending in the database.
        IReadOnlyList<PersistedTask> snapshot = _taskQueue.GetStandardSnapshot();
        Assert.Contains(snapshot, t => t.Id == pendingId);
        Assert.Contains(snapshot, t => t.Id == failedId);
        Assert.DoesNotContain(snapshot, t => t.Id == completedId);
        PersistedTask? failedRowAfter = await FindTaskAsync(_provider, failedId, ct);
        Assert.Equal(PersistedTaskStatus.Pending, failedRowAfter!.Status);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ProcessTaskAsync_DeleteMangaSuccess_MarksBeforeWorkAndClearsAfterCompletion()
    {
        (MarkerSyncProcessor processor, ITaskPersistenceService persistence) = CreateProcessor();
        ProbeDeleteMangaTask data = new(mangaId: 4242, _markers);
        PersistedTask task = new()
        {
            Id = 77,
            Data = data,
            Status = PersistedTaskStatus.Pending,
            Order = 1,
        };

        await processor.ProcessTaskForTest(task, CancellationToken.None);

        await persistence.Received(1).CompleteTaskAsync(77, Arg.Any<CancellationToken>());
        // The marker is active before the deletion work starts ...
        Assert.Equal(true, data.MarkerActiveAtStart);
        // ... and cleared once the deletion completed cleanly.
        Assert.False(_markers.IsMangaMarkedForDeletion(4242));
        Assert.False(_markers.HasAnyActiveMarker);
        Assert.Equal(PersistedTaskStatus.Completed, task.Status);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ProcessTaskAsync_DeleteMangaFailure_KeepsMarkerActive()
    {
        (MarkerSyncProcessor processor, ITaskPersistenceService persistence) = CreateProcessor();
        ProbeDeleteMangaTask data = new(mangaId: 4242, _markers);
        data.Behavior = ProbeBehavior.Throw;
        PersistedTask task = new()
        {
            Id = 77,
            Data = data,
            Status = PersistedTaskStatus.Pending,
            Order = 1,
        };

        await processor.ProcessTaskForTest(task, CancellationToken.None);

        await persistence.Received(1).FailTaskAsync(77, Arg.Any<CancellationToken>());
        Assert.Equal(true, data.MarkerActiveAtStart);
        // A failed deletion deliberately keeps its marker: the row is retryable and a
        // partially-run deletion must stay marked until it completes cleanly.
        Assert.True(_markers.IsMangaMarkedForDeletion(4242));
        Assert.Equal(PersistedTaskStatus.Failed, task.Status);
        Assert.Equal(1, task.RetryCount);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ProcessTaskAsync_DeleteMangaCanceledWithoutRequeue_ClearsMarker()
    {
        (MarkerSyncProcessor processor, ITaskPersistenceService persistence) = CreateProcessor();
        ProbeDeleteMangaTask data = new(mangaId: 4242, _markers);
        data.Behavior = ProbeBehavior.Cancel;
        PersistedTask task = new()
        {
            Id = 77,
            Data = data,
            Status = PersistedTaskStatus.Pending,
            Order = 1,
        };

        // serviceStoppingToken was never wired by a host run: the default token is not
        // cancelled, so the cancel is a plain Canceled outcome (no requeue).
        await processor.ProcessTaskForTest(task, CancellationToken.None);

        await persistence.Received(1).CancelTaskAsync(77, false, Arg.Any<CancellationToken>());
        Assert.Equal(true, data.MarkerActiveAtStart);
        Assert.False(_markers.IsMangaMarkedForDeletion(4242));
        Assert.Equal(PersistedTaskStatus.Canceled, task.Status);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ProcessTaskAsync_DeleteMangaRequeuedOnShutdown_KeepsMarkerActive()
    {
        (MarkerSyncProcessor processor, ITaskPersistenceService persistence) = CreateProcessor();
        ProbeDeleteMangaTask data = new(mangaId: 4242, _markers);
        data.Behavior = ProbeBehavior.Cancel;
        PersistedTask task = new()
        {
            Id = 77,
            Data = data,
            Status = PersistedTaskStatus.Pending,
            Order = 1,
        };

        // Shutdown is not a task failure: the cancelled run is requeued as Pending and the
        // deletion stays marked for the next attempt.
        typeof(BackgroundTaskProcessorBase)
            .GetField("serviceStoppingToken", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(processor, new CancellationToken(canceled: true));

        await processor.ProcessTaskForTest(task, CancellationToken.None);

        await persistence.Received(1).CancelTaskAsync(77, true, Arg.Any<CancellationToken>());
        Assert.Equal(true, data.MarkerActiveAtStart);
        Assert.True(_markers.IsMangaMarkedForDeletion(4242));
        Assert.Equal(PersistedTaskStatus.Pending, task.Status);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ProcessTaskAsync_NonDeletePayload_NeverTouchesTheMarkers()
    {
        (MarkerSyncProcessor processor, ITaskPersistenceService persistence) = CreateProcessor();
        PersistedTask task = new()
        {
            Id = 78,
            Data = new ProbeLoggingTask { Message = "x" },
            Status = PersistedTaskStatus.Pending,
            Order = 1,
        };

        await processor.ProcessTaskForTest(task, CancellationToken.None);

        await persistence.Received(1).CompleteTaskAsync(78, Arg.Any<CancellationToken>());
        Assert.False(_markers.HasAnyActiveMarker);
        Assert.Equal(PersistedTaskStatus.Completed, task.Status);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeleteMangaTask_ProcessAsync_WhenSnapshotChanged_PersistsTheSnapshotAndMarksBeforeDeleting()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        SnapshotCapture capture = new();
        ServiceProvider provider = BuildProcessAsyncProvider(
            withPersistence: true,
            capture,
            out _,
            out IChapterDeletion chapterDeletion
        );
        EnsureCreated(provider);
        (int libraryId, int mangaId, int chapterId) = await SeedMangaAndChapterAsync(provider, ct);
        int rowId = await SeedDeleteRowAsync(provider, mangaId, PersistedTaskStatus.Pending, ct);

        // The task starts without a snapshot, so the recapture differs and the guarded write
        // must run before any marker or file work. The retry/cancel metadata is deliberately set
        // away from the DeleteMangaTask defaults (5/true/false) so the payload-copy assertions
        // below can tell "copied from this task" apart from "left at the constructor default".
        DeleteMangaTask task = new(mangaId, deleteOriginalFiles: true, deleteUpscaledFiles: true)
        {
            RetryFor = 9,
            CanCancelPending = false,
            CanCancelRunning = true,
        };
        using (TaskExecutionContext.Begin(rowId))
        {
            await task.ProcessAsync(provider, ct);
        }

        // The fresh snapshot was persisted into the row (real persistence service).
        PersistedTask? row = await FindTaskAsync(provider, rowId, ct);
        DeleteMangaTask persisted = Assert.IsType<DeleteMangaTask>(row!.Data);
        MangaDeletionRecoverySnapshot snapshot = Assert.IsType<MangaDeletionRecoverySnapshot>(
            persisted.RecoverySnapshot
        );
        Assert.Equal(libraryId, snapshot.LibraryId);
        MangaDeletionRecoveryChapter persistedChapter = Assert.Single(snapshot.Chapters);
        Assert.Equal(chapterId, persistedChapter.ChapterId);

        // The guarded write persists a payload copy, not the live instance: the copy must carry
        // the task's non-snapshot fields through the database round-trip.
        Assert.Equal(task.DeleteOriginalFiles, persisted.DeleteOriginalFiles);
        Assert.Equal(task.DeleteUpscaledFiles, persisted.DeleteUpscaledFiles);
        Assert.Equal(task.RetryFor, persisted.RetryFor);
        Assert.Equal(task.CanCancelPending, persisted.CanCancelPending);
        Assert.Equal(task.CanCancelRunning, persisted.CanCancelRunning);

        // The marker was (re-)established before the deletion work started ...
        Assert.True(_markers.IsMangaMarkedForDeletion(mangaId));
        // ... and the deletion received the captured snapshot.
        Assert.NotNull(capture.Last);
        Assert.Equal(libraryId, capture.Last.LibraryId);
        await chapterDeletion
            .Received(1)
            .DeleteMangaAsync(
                Arg.Is<Manga>(m => m.Id == mangaId),
                true,
                true,
                Arg.Is<MangaDeletionRecoverySnapshot>(s => s.LibraryId == libraryId),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeleteMangaTask_ProcessAsync_WhenTaskRowIsNoLongerActive_RefusesToDeleteAndEstablishesNoMarker()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        SnapshotCapture capture = new();
        ServiceProvider provider = BuildProcessAsyncProvider(
            withPersistence: true,
            capture,
            out _,
            out IChapterDeletion chapterDeletion
        );
        EnsureCreated(provider);
        (_, int mangaId, _) = await SeedMangaAndChapterAsync(provider, ct);
        // The row went terminal (e.g. completed or canceled concurrently) before the guarded
        // snapshot write: the conditional update affects no row.
        int rowId = await SeedDeleteRowAsync(provider, mangaId, PersistedTaskStatus.Completed, ct);

        DeleteMangaTask task = new(mangaId, deleteOriginalFiles: true, deleteUpscaledFiles: true);
        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(
            async () =>
            {
                using (TaskExecutionContext.Begin(rowId))
                {
                    await task.ProcessAsync(provider, ct);
                }
            }
        );

        Assert.Contains("cannot start", error.Message, StringComparison.Ordinal);
        Assert.Contains("no longer active", error.Message, StringComparison.Ordinal);
        // Fail closed BEFORE the marker update and the deletion: neither ran.
        await chapterDeletion
            .DidNotReceive()
            .DeleteMangaAsync(
                Arg.Any<Manga>(),
                Arg.Any<bool>(),
                Arg.Any<bool>(),
                Arg.Any<MangaDeletionRecoverySnapshot>(),
                Arg.Any<CancellationToken>()
            );
        Assert.False(_markers.HasAnyActiveMarker);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeleteMangaTask_ProcessAsync_WithoutPersistenceService_RefusesToDeleteAndEstablishesNoMarker()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        SnapshotCapture capture = new();
        ServiceProvider provider = BuildProcessAsyncProvider(
            withPersistence: false,
            capture,
            out _,
            out IChapterDeletion chapterDeletion
        );
        EnsureCreated(provider);
        (_, int mangaId, _) = await SeedMangaAndChapterAsync(provider, ct);
        int rowId = await SeedDeleteRowAsync(provider, mangaId, PersistedTaskStatus.Pending, ct);

        DeleteMangaTask task = new(mangaId, deleteOriginalFiles: true, deleteUpscaledFiles: true);
        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(
            async () =>
            {
                using (TaskExecutionContext.Begin(rowId))
                {
                    await task.ProcessAsync(provider, ct);
                }
            }
        );

        Assert.Contains("cannot start", error.Message, StringComparison.Ordinal);
        Assert.Contains("no task persistence service", error.Message, StringComparison.Ordinal);
        await chapterDeletion
            .DidNotReceive()
            .DeleteMangaAsync(
                Arg.Any<Manga>(),
                Arg.Any<bool>(),
                Arg.Any<bool>(),
                Arg.Any<MangaDeletionRecoverySnapshot>(),
                Arg.Any<CancellationToken>()
            );
        Assert.False(_markers.HasAnyActiveMarker);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeleteMangaTask_ProcessAsync_WhenSnapshotUnchanged_MarksAndDeletesWithoutPersisting()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        SnapshotCapture capture = new();
        ServiceProvider provider = BuildProcessAsyncProvider(
            withPersistence: true,
            capture,
            out _,
            out IChapterDeletion chapterDeletion
        );
        EnsureCreated(provider);
        (int libraryId, int mangaId, int chapterId) = await SeedMangaAndChapterAsync(provider, ct);
        int rowId = await SeedDeleteRowAsync(provider, mangaId, PersistedTaskStatus.Pending, ct);

        // Pre-set the snapshot to exactly what the recapture produces: unchanged.
        DeleteMangaTask task = new(mangaId, deleteOriginalFiles: true, deleteUpscaledFiles: true)
        {
            RecoverySnapshot = new MangaDeletionRecoverySnapshot(
                libraryId,
                [
                    new MangaDeletionRecoveryChapter(
                        chapterId,
                        Path.Combine("process-async-manga", "chapter1.cbz"),
                        "chapter1.cbz",
                        false
                    ),
                ]
            ),
        };
        using (TaskExecutionContext.Begin(rowId))
        {
            await task.ProcessAsync(provider, ct);
        }

        // No write was needed: the row still carries the seeded payload (without a snapshot).
        PersistedTask? row = await FindTaskAsync(provider, rowId, ct);
        DeleteMangaTask persisted = Assert.IsType<DeleteMangaTask>(row!.Data);
        Assert.Null(persisted.RecoverySnapshot);
        // The marker is still (re-)established and the deletion proceeds with the snapshot.
        Assert.True(_markers.IsMangaMarkedForDeletion(mangaId));
        Assert.NotNull(capture.Last);
        Assert.Equal(libraryId, capture.Last.LibraryId);
        await chapterDeletion
            .Received(1)
            .DeleteMangaAsync(
                Arg.Is<Manga>(m => m.Id == mangaId),
                true,
                true,
                Arg.Is<MangaDeletionRecoverySnapshot>(s => s.LibraryId == libraryId),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeleteMangaTask_ProcessAsync_WithoutAnAmbientTaskId_DoesNotPersistOrMark()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        SnapshotCapture capture = new();
        ServiceProvider provider = BuildProcessAsyncProvider(
            withPersistence: true,
            capture,
            out _,
            out IChapterDeletion chapterDeletion
        );
        EnsureCreated(provider);
        (_, int mangaId, _) = await SeedMangaAndChapterAsync(provider, ct);
        int rowId = await SeedDeleteRowAsync(provider, mangaId, PersistedTaskStatus.Pending, ct);

        // A direct ProcessAsync outside any task run: no ambient task id, so no persistence and
        // no marker — the deletion still runs with the in-memory recaptured snapshot.
        DeleteMangaTask task = new(mangaId, deleteOriginalFiles: true, deleteUpscaledFiles: true);
        await task.ProcessAsync(provider, ct);

        PersistedTask? row = await FindTaskAsync(provider, rowId, ct);
        DeleteMangaTask persisted = Assert.IsType<DeleteMangaTask>(row!.Data);
        Assert.Null(persisted.RecoverySnapshot);
        Assert.False(_markers.HasAnyActiveMarker);
        Assert.NotNull(capture.Last);
        await chapterDeletion
            .Received(1)
            .DeleteMangaAsync(
                Arg.Is<Manga>(m => m.Id == mangaId),
                true,
                true,
                Arg.Is<MangaDeletionRecoverySnapshot>(s => s.LibraryId > 0),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeleteMangaTask_ProcessAsync_WhenSnapshotPersistenceFails_KeepsTheStaleSnapshotAndPersistsOnRetry()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        SnapshotCapture capture = new();
        List<MangaDeletionRecoverySnapshot?> persistedSnapshots = [];
        List<DeleteMangaTask?> persistedPayloads = [];
        int persistenceCalls = 0;
        ITaskPersistenceService persistence = Substitute.For<ITaskPersistenceService>();
        persistence
            .UpdateTaskDataAsync(
                Arg.Any<int>(),
                Arg.Do<BaseTask>(data =>
                {
                    DeleteMangaTask? payload = data as DeleteMangaTask;
                    persistedPayloads.Add(payload);
                    persistedSnapshots.Add(payload?.RecoverySnapshot);
                }),
                Arg.Any<CancellationToken>()
            )
            .Returns(_ =>
            {
                persistenceCalls++;
                if (persistenceCalls == 1)
                {
                    // The guarded write fails (e.g. the database is unreachable): the deletion
                    // must refuse and leave the in-memory task untouched.
                    throw new InvalidOperationException("guarded write failed");
                }

                return Task.FromResult(1);
            });

        ServiceProvider provider = BuildProcessAsyncProvider(
            withPersistence: true,
            capture,
            out _,
            out IChapterDeletion chapterDeletion,
            persistence
        );
        EnsureCreated(provider);
        (int libraryId, int mangaId, int chapterId) = await SeedMangaAndChapterAsync(provider, ct);
        int rowId = await SeedDeleteRowAsync(provider, mangaId, PersistedTaskStatus.Pending, ct);

        // The task carries a stale snapshot: the recapture differs, so the guarded persistence
        // must run before any marker or file work.
        MangaDeletionRecoverySnapshot staleSnapshot = new(
            libraryId,
            [
                new MangaDeletionRecoveryChapter(
                    chapterId,
                    Path.Combine("process-async-manga", "old-chapter1.cbz"),
                    "old-chapter1.cbz",
                    false
                ),
            ]
        );
        DeleteMangaTask task = new(mangaId, deleteOriginalFiles: true, deleteUpscaledFiles: true)
        {
            // Away from the DeleteMangaTask defaults (5/true/false) so the payload-copy
            // assertions can tell "copied from this task" apart from a constructor default.
            RetryFor = 9,
            CanCancelPending = false,
            CanCancelRunning = true,
            RecoverySnapshot = staleSnapshot,
        };

        // First attempt: the guarded write throws, so the deletion refuses ...
        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(
            async () =>
            {
                using (TaskExecutionContext.Begin(rowId))
                {
                    await task.ProcessAsync(provider, ct);
                }
            }
        );

        Assert.Equal("guarded write failed", error.Message);
        // ... and the in-memory task must NOT have adopted the fresh-but-unpersisted snapshot:
        // it stays stale so the next attempt still sees changed == true and persists again.
        Assert.Same(staleSnapshot, task.RecoverySnapshot);
        await chapterDeletion
            .DidNotReceive()
            .DeleteMangaAsync(
                Arg.Any<Manga>(),
                Arg.Any<bool>(),
                Arg.Any<bool>(),
                Arg.Any<MangaDeletionRecoverySnapshot?>(),
                Arg.Any<CancellationToken>()
            );
        Assert.False(_markers.HasAnyActiveMarker);

        // Second attempt on the SAME task object: persistence now succeeds, so the guarded
        // write must run a second time with the fresh snapshot (the skipped-persist bug would
        // skip it because the first attempt mutated the snapshot in memory) and the deletion
        // proceeds with it.
        using (TaskExecutionContext.Begin(rowId))
        {
            await task.ProcessAsync(provider, ct);
        }

        Assert.Equal(2, persistenceCalls);
        Assert.Equal(2, persistedSnapshots.Count);
        foreach (MangaDeletionRecoverySnapshot? persisted in persistedSnapshots)
        {
            Assert.NotNull(persisted);
            Assert.Equal(libraryId, persisted.LibraryId);
            MangaDeletionRecoveryChapter persistedChapter = Assert.Single(persisted.Chapters);
            Assert.Equal(chapterId, persistedChapter.ChapterId);
            Assert.Equal(
                Path.Combine("process-async-manga", "chapter1.cbz"),
                persistedChapter.RelativePath
            );
        }

        // Each guarded write persisted a payload copy carrying the task's non-snapshot fields.
        Assert.Equal(2, persistedPayloads.Count);
        foreach (DeleteMangaTask? payload in persistedPayloads)
        {
            Assert.NotNull(payload);
            Assert.Equal(task.DeleteOriginalFiles, payload.DeleteOriginalFiles);
            Assert.Equal(task.DeleteUpscaledFiles, payload.DeleteUpscaledFiles);
            Assert.Equal(task.RetryFor, payload.RetryFor);
            Assert.Equal(task.CanCancelPending, payload.CanCancelPending);
            Assert.Equal(task.CanCancelRunning, payload.CanCancelRunning);
        }

        // The in-memory task adopted the fresh snapshot only after the successful write ...
        Assert.NotNull(task.RecoverySnapshot);
        Assert.NotSame(staleSnapshot, task.RecoverySnapshot);
        Assert.Equal(libraryId, task.RecoverySnapshot.LibraryId);
        MangaDeletionRecoveryChapter freshChapter = Assert.Single(task.RecoverySnapshot.Chapters);
        Assert.Equal(chapterId, freshChapter.ChapterId);
        Assert.Equal(
            Path.Combine("process-async-manga", "chapter1.cbz"),
            freshChapter.RelativePath
        );
        // ... the deletion ran exactly once, with the fresh snapshot, and the marker is live.
        Assert.NotNull(capture.Last);
        Assert.Same(task.RecoverySnapshot, capture.Last);
        await chapterDeletion
            .Received(1)
            .DeleteMangaAsync(
                Arg.Is<Manga>(m => m.Id == mangaId),
                true,
                true,
                Arg.Is<MangaDeletionRecoverySnapshot>(s => s.LibraryId == libraryId),
                Arg.Any<CancellationToken>()
            );
        Assert.True(_markers.IsMangaMarkedForDeletion(mangaId));
    }

    private ServiceProvider BuildProcessAsyncProvider(
        bool withPersistence,
        SnapshotCapture capture,
        out string dbFile,
        out IChapterDeletion chapterDeletion,
        ITaskPersistenceService? persistenceOverride = null
    )
    {
        ServiceCollection services = new();
        services.AddLogging();
        string dataSource = Path.Combine(
            Path.GetTempPath(),
            $"deletion-marker-process-async-{Guid.NewGuid():N}.db"
        );
        _dbFiles.Add(dataSource);
        services.AddDbContext<ApplicationDbContext>(options =>
            options.UseSqlite($"Data Source={dataSource}")
        );

        // AddDbContext does not register the factory, and ProcessAsync resolves it to recapture
        // the snapshot: without it the whole snapshot/marker block would silently not run.
        services.AddSingleton<IDbContextFactory<ApplicationDbContext>>(
            new ConnectionStringDbContextFactory($"Data Source={dataSource}")
        );

        // The same singleton serves both marker interfaces, so the marker state the test
        // observes is the state ProcessAsync establishes.
        services.AddSingleton<IDeletionMarkerManager>(_markers);
        services.AddSingleton<IDeletionMarkerQuery>(_markers);

        // Inert lock guard: no other locking task exists in these tests.
        services.AddSingleton(Substitute.For<ITaskLockService>());

        if (persistenceOverride is not null)
        {
            // A substituted persistence service lets a test drive the guarded write's outcome
            // (throw, zero rows, success) without a real database row race.
            services.AddSingleton(persistenceOverride);
        }
        else if (withPersistence)
        {
            // The real service: the guarded write's affected-row count is what the task's
            // fail-closed check reasons about, so it must not be substituted away.
            services.AddSingleton<ITaskPersistenceService>(sp => new TaskPersistenceService(
                sp.GetRequiredService<IServiceScopeFactory>()
            ));
        }

        IChapterDeletion deletion = Substitute.For<IChapterDeletion>();
        deletion
            .DeleteMangaAsync(
                Arg.Any<Manga>(),
                Arg.Any<bool>(),
                Arg.Any<bool>(),
                Arg.Do<MangaDeletionRecoverySnapshot?>(s => capture.Last = s),
                Arg.Any<CancellationToken>()
            )
            .Returns(callInfo =>
                Task.FromResult(
                    new MangaDeletionResult(callInfo.Arg<Manga>().Id, RowRemoved: true, [], null)
                )
            );
        services.AddSingleton(deletion);

        ServiceProvider provider = services.BuildServiceProvider();
        _processAsyncProviders.Add(provider);
        chapterDeletion = deletion;
        dbFile = dataSource;
        return provider;
    }

    /// <summary>
    ///     Records the recovery snapshot the deletion substitute received, so the test can assert
    ///     what ProcessAsync handed to the deletion (and that it handed nothing on the fail-closed
    ///     paths).
    /// </summary>
    private sealed class SnapshotCapture
    {
        public MangaDeletionRecoverySnapshot? Last { get; set; }
    }

    /// <summary>
    ///     Creates short-lived contexts against one SQLite connection string, the way
    ///     <see cref="TestDbContextFactory" /> does for a <see cref="TestDatabase" />.
    /// </summary>
    private sealed class ConnectionStringDbContextFactory(string connectionString)
        : IDbContextFactory<ApplicationDbContext>
    {
        public ApplicationDbContext CreateDbContext() => NewContext();

        public Task<ApplicationDbContext> CreateDbContextAsync(
            CancellationToken cancellationToken = default
        ) => Task.FromResult(NewContext());

        private ApplicationDbContext NewContext()
        {
            DbContextOptions<ApplicationDbContext> options =
                new DbContextOptionsBuilder<ApplicationDbContext>()
                    .UseSqlite(connectionString)
                    .Options;
            return new ApplicationDbContext(options);
        }
    }

    private static async Task<(int LibraryId, int MangaId, int ChapterId)> SeedMangaAndChapterAsync(
        ServiceProvider provider,
        CancellationToken ct
    )
    {
        using IServiceScope scope = provider.CreateScope();
        ApplicationDbContext db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        Library library = new()
        {
            Name = "process-async-manga",
            NotUpscaledLibraryPath = Path.Combine(Path.GetTempPath(), "process-async-not-upscaled"),
            UpscaledLibraryPath = Path.Combine(Path.GetTempPath(), "process-async-upscaled"),
        };
        db.Libraries.Add(library);
        await db.SaveChangesAsync(ct);

        Manga manga = new()
        {
            PrimaryTitle = "Process Async Manga",
            Library = library,
            OtherTitles = [],
            Chapters = [],
        };
        Chapter chapter = new()
        {
            FileName = "chapter1.cbz",
            RelativePath = Path.Combine("process-async-manga", "chapter1.cbz"),
            Manga = manga,
            IsUpscaled = false,
        };
        manga.Chapters.Add(chapter);
        db.MangaSeries.Add(manga);
        db.Chapters.Add(chapter);
        await db.SaveChangesAsync(ct);
        return (library.Id, manga.Id, chapter.Id);
    }

    private static async Task<int> SeedDeleteRowAsync(
        ServiceProvider provider,
        int mangaId,
        PersistedTaskStatus status,
        CancellationToken ct
    )
    {
        using IServiceScope scope = provider.CreateScope();
        ApplicationDbContext db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        PersistedTask row = new()
        {
            Data = new DeleteMangaTask(
                mangaId,
                deleteOriginalFiles: true,
                deleteUpscaledFiles: true
            ),
            Status = status,
            Order = 1,
        };
        db.PersistedTasks.Add(row);
        await db.SaveChangesAsync(ct);
        return row.Id;
    }

    private (ServiceProvider Provider, TaskQueue Queue) BuildQueue(
        ServiceCollection services,
        out string dbFile,
        ClaimBeforeDeleteInterceptor? interceptor = null
    )
    {
        services.AddLogging();
        dbFile = Path.Combine(
            Path.GetTempPath(),
            $"deletion-marker-task-sync-{Guid.NewGuid():N}.db"
        );
        string dataSource = dbFile;
        services.AddDbContext<ApplicationDbContext>(options =>
        {
            options.UseSqlite($"Data Source={dataSource}");
            if (interceptor is not null)
            {
                options.AddInterceptors(interceptor);
            }
        });

        var cleanup = Substitute.For<IQueueCleanup>();
        cleanup.CleanupAsync().Returns(Task.FromResult<IReadOnlyList<int>>(Array.Empty<int>()));
        services.AddScoped<IQueueCleanup>(_ => cleanup);

        // The queue marks/unmarks deletion markers through the singleton service; registering
        // the same instance for both interfaces keeps every provider built here in sync.
        services.AddSingleton<IDeletionMarkerManager>(_markers);
        services.AddSingleton<IDeletionMarkerQuery>(_markers);

        ServiceProvider provider = services.BuildServiceProvider();
        TaskQueue queue = new(
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<ILogger<TaskQueue>>()
        );
        return (provider, queue);
    }

    private static void EnsureCreated(ServiceProvider provider)
    {
        using IServiceScope scope = provider.CreateScope();
        ApplicationDbContext db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        db.Database.EnsureCreated();
    }

    private async Task<(int LibraryId, int MangaId, int ChapterId)> SeedMangaAsync(
        CancellationToken ct
    )
    {
        using IServiceScope scope = _provider.CreateScope();
        ApplicationDbContext db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        Library library = new()
        {
            Name = "sync-library",
            NotUpscaledLibraryPath = Path.Combine(Path.GetTempPath(), "sync-not-upscaled"),
            UpscaledLibraryPath = Path.Combine(Path.GetTempPath(), "sync-upscaled"),
        };
        db.Libraries.Add(library);
        await db.SaveChangesAsync(ct);

        Manga manga = new()
        {
            PrimaryTitle = "Sync Manga",
            Library = library,
            OtherTitles = [],
            Chapters = [],
        };
        Chapter chapter = new()
        {
            FileName = "chapter1.cbz",
            RelativePath = Path.Combine("Sync Manga", "chapter1.cbz"),
            Manga = manga,
            IsUpscaled = false,
        };
        manga.Chapters.Add(chapter);
        db.MangaSeries.Add(manga);
        db.Chapters.Add(chapter);
        await db.SaveChangesAsync(ct);
        return (library.Id, manga.Id, chapter.Id);
    }

    private static async Task<PersistedTask> EnqueueLastAsync(
        ServiceProvider provider,
        TaskQueue queue,
        BaseTask data,
        CancellationToken ct
    )
    {
        await queue.EnqueueAsync(data);
        // The queue just inserted this task; the highest id is the row it wrote.
        using IServiceScope scope = provider.CreateScope();
        ApplicationDbContext db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        return await db.PersistedTasks.AsNoTracking().OrderByDescending(t => t.Id).FirstAsync(ct);
    }

    private static async Task SetStatusAsync(
        ServiceProvider provider,
        int id,
        PersistedTaskStatus status,
        CancellationToken ct
    )
    {
        using IServiceScope scope = provider.CreateScope();
        ApplicationDbContext db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await db
            .PersistedTasks.Where(t => t.Id == id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(t => t.Status, status), ct);
    }

    private static async Task<PersistedTask?> FindTaskAsync(
        ServiceProvider provider,
        int id,
        CancellationToken ct
    )
    {
        using IServiceScope scope = provider.CreateScope();
        ApplicationDbContext db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        return await db.PersistedTasks.AsNoTracking().FirstOrDefaultAsync(t => t.Id == id, ct);
    }

    private (MarkerSyncProcessor Processor, ITaskPersistenceService Persistence) CreateProcessor()
    {
        ITaskPersistenceService persistence = Substitute.For<ITaskPersistenceService>();
        persistence.CompleteTaskAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(1);
        persistence
            .CancelTaskAsync(Arg.Any<int>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(1);
        persistence.FailTaskAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(1);

        // SyncDeletionMarker resolves the marker manager from a fresh scope: a bare provider
        // registering the shared singleton under the write interface is enough.
        ServiceCollection services = new();
        services.AddSingleton<IDeletionMarkerManager>(_markers);
        ServiceProvider provider = services.BuildServiceProvider();
        _markerProviders.Add(provider);

        MarkerSyncProcessor processor = new(
            new TaskQueue(Substitute.For<IServiceScopeFactory>(), NullLogger<TaskQueue>.Instance),
            provider.GetRequiredService<IServiceScopeFactory>(),
            persistence
        );
        return (processor, persistence);
    }

    /// <summary>
    ///     Simulates a concurrent <see cref="TaskPersistenceService.ClaimTaskAsync" /> winning the
    ///     race between the cancel's Pending read and its conditional DELETE: right before the
    ///     DELETE command executes, the row is flipped to Processing on the same connection.
    /// </summary>
    private sealed class ClaimBeforeDeleteInterceptor(int taskId) : DbCommandInterceptor
    {
        public int TaskId { get; set; } = taskId;

        public bool Enabled { get; set; }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            if (
                Enabled
                && command.CommandText is not null
                && command.CommandText.Contains("DELETE FROM", StringComparison.OrdinalIgnoreCase)
                && command.CommandText.Contains(
                    "PersistedTasks",
                    StringComparison.OrdinalIgnoreCase
                )
            )
            {
                // Status is stored as text (HasConversion<string>); the guarded claim only
                // matches a row that is still Pending.
                using DbCommand claim = command.Connection.CreateCommand();
                claim.CommandText =
                    "UPDATE \"PersistedTasks\" SET \"Status\" = 'Processing' WHERE \"Id\" = @taskId AND \"Status\" = 'Pending'";
                DbParameter parameter = claim.CreateParameter();
                parameter.ParameterName = "@taskId";
                parameter.Value = TaskId;
                claim.Parameters.Add(parameter);
                claim.ExecuteNonQuery();
            }

            return new ValueTask<InterceptionResult<int>>(result);
        }
    }

    private enum ProbeBehavior
    {
        Success,
        Throw,
        Cancel,
    }

    /// <summary>
    ///     A <see cref="DeleteMangaTask" /> whose processing outcome is configurable, so the
    ///     processor's success/failure/cancel branches can be exercised without the real deletion
    ///     collaborators. It also records whether the deletion marker was already active when the
    ///     work started (the processor must have marked it before calling ProcessAsync).
    /// </summary>
    private sealed class ProbeDeleteMangaTask(int mangaId, DeletionMarkerService? markers)
        : DeleteMangaTask(mangaId, deleteOriginalFiles: true, deleteUpscaledFiles: true)
    {
        public ProbeBehavior Behavior { get; set; } = ProbeBehavior.Success;

        public bool? MarkerActiveAtStart { get; private set; }

        public override Task ProcessAsync(
            IServiceProvider services,
            CancellationToken cancellationToken
        )
        {
            // MangaId (set by the base constructor) rather than the primary-constructor parameter:
            // capturing that parameter here while also passing it to the base is a CS9107 closure
            // hazard.
            MarkerActiveAtStart = markers?.IsMangaMarkedForDeletion(MangaId);
            return Behavior switch
            {
                ProbeBehavior.Success => Task.CompletedTask,
                ProbeBehavior.Throw => throw new InvalidOperationException("deletion exploded"),
                _ => throw new OperationCanceledException(),
            };
        }
    }

    private sealed class ProbeLoggingTask : LoggingTask
    {
        public override Task ProcessAsync(
            IServiceProvider services,
            CancellationToken cancellationToken
        ) => Task.CompletedTask;
    }

    /// <summary>
    ///     The shared base processor flow with the acquisition step stubbed out, so
    ///     ProcessTaskAsync's marker sync branches can be driven directly.
    /// </summary>
    private sealed class MarkerSyncProcessor(
        TaskQueue taskQueue,
        IServiceScopeFactory scopeFactory,
        ITaskPersistenceService taskPersistenceService
    )
        : BackgroundTaskProcessorBase(
            taskQueue,
            scopeFactory,
            NullLogger<MarkerSyncProcessor>.Instance,
            taskPersistenceService
        )
    {
        public bool AcquireResult { get; set; } = true;

        protected override string ProcessingFailedLogMessage => "test failure {TaskId}";

        protected override Task RunAsync(CancellationToken stoppingToken) => Task.CompletedTask;

        protected override Task<bool> TryAcquireTaskAsync(
            PersistedTask task,
            CancellationToken stoppingToken
        ) => Task.FromResult(AcquireResult);

        public Task ProcessTaskForTest(PersistedTask task, CancellationToken stoppingToken) =>
            ProcessTaskAsync(task, stoppingToken);
    }
}
