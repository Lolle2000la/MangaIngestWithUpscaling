using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.ChapterManagement;
using MangaIngestWithUpscaling.Services.MangaManagement;
using MangaIngestWithUpscaling.Services.MetadataHandling;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.BackgroundTaskQueue;

/// <summary>
///     The enqueue/execution contract of the three whole-manga mutation tasks (rename, delete,
///     merge): their cancel flags, retry budgets and resource keys are what the queue, the lock
///     service and the coordinator reason about, so they are pinned here together with the
///     delegation each <c>ProcessAsync</c> performs. A flag or key that drifts from these tests
///     changes cancellation or locking semantics for in-flight operations.
/// </summary>
public class MangaMutationTaskContractTests : IAsyncDisposable
{
    private readonly TestDatabase _database;

    public MangaMutationTaskContractTests()
    {
        _database = TestDatabaseFactory.Create();
        using (ApplicationDbContext schema = _database.CreateContext()) { }
    }

    public async ValueTask DisposeAsync() => await _database.DisposeAsync();

    [Fact]
    [Trait("Category", "Unit")]
    public void DeleteMangaTask_PendingRemovableRunningNonCancellable_BoundedRetries()
    {
        var task = new DeleteMangaTask(7, deleteOriginalFiles: true, deleteUpscaledFiles: false);

        Assert.Equal(7, task.MangaId);
        Assert.True(task.DeleteOriginalFiles);
        Assert.False(task.DeleteUpscaledFiles);
        // A queued deletion has not touched any files yet, so it stays removable until execution
        // begins. A cancel mid-running-deletion would orphan the marker and half-removed files:
        // the task runs to completion and bounded retries recover an interrupted attempt through
        // the marker.
        Assert.True(task.CanCancelPending);
        Assert.False(task.CanCancelRunning);
        Assert.Equal(5, task.RetryFor);
        Assert.Equal(new[] { TaskResourceKey.Manga(7) }, task.GetResourceKeys());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void RenameMangaTask_IsRetryableAndCarriesTheOperationIdentity()
    {
        var task = new RenameMangaTask(7, "New Title", addOldTitleToOtherTitles: true, "op-42");

        Assert.Equal(7, task.MangaId);
        Assert.Equal("New Title", task.TargetTitle);
        Assert.True(task.AddOldTitleToOtherTitles);
        // The journaled service deduplicates on the operation id: a retry replays the same
        // journal instead of starting a second rename.
        Assert.Equal("op-42", task.OperationId);
        Assert.Equal(2, task.RetryFor);
        Assert.True(task.CanCancelPending);
        Assert.True(task.CanCancelRunning);
        Assert.Equal(new[] { TaskResourceKey.Manga(7) }, task.GetResourceKeys());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void MergeMangaTask_LocksEveryParticipantExactlyOnceAndIsNotCancellableMidRun()
    {
        var task = new MergeMangaTask(
            new Manga { Id = 5 },
            [new Manga { Id = 5 }, new Manga { Id = 6 }, new Manga { Id = 6 }, new Manga { Id = 7 }]
        );

        Assert.Equal(5, task.IntoMangaId);
        Assert.Equal(new[] { 5, 6, 6, 7 }, task.ToMerge);
        // A merge mutates the filesystem and the database in steps that cannot be undone halfway;
        // like the delete task it runs to completion once started, but a pending merge may still
        // be removed from the queue.
        Assert.False(task.CanCancelRunning);
        Assert.True(task.CanCancelPending);
        Assert.Equal(0, task.RetryFor);
        // Every touched manga is locked exactly once, the destination included: a concurrent
        // rename or delete of any participant is refused while the merge holds the lock.
        IReadOnlyCollection<TaskResourceKey> keys = task.GetResourceKeys();
        Assert.Equal(3, keys.Count);
        Assert.Contains(TaskResourceKey.Manga(5), keys);
        Assert.Contains(TaskResourceKey.Manga(6), keys);
        Assert.Contains(TaskResourceKey.Manga(7), keys);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void TaskLockingPolicy_ClassifiesWholeMangaMutations()
    {
        Assert.True(
            TaskLockingPolicy.IsMangaMutationTask(new RenameMangaTask(1, "New", false, "op-1"))
        );
        Assert.True(TaskLockingPolicy.IsMangaMutationTask(new DeleteMangaTask(1, true, true)));
        Assert.True(
            TaskLockingPolicy.IsMangaMutationTask(
                new MergeMangaTask(new Manga { Id = 1 }, [new Manga { Id = 2 }])
            )
        );
        // Chapter-scoped tasks are coordinated by the library mutation gate and the chapter
        // conflict guard instead, so they are not manga mutations.
        Assert.False(TaskLockingPolicy.IsMangaMutationTask(new UpscaleTask { ChapterId = 1 }));
    }

    [Theory]
    [InlineData(PersistedTaskStatus.Pending, true)]
    [InlineData(PersistedTaskStatus.Processing, true)]
    [InlineData(PersistedTaskStatus.Completed, false)]
    [InlineData(PersistedTaskStatus.Canceled, false)]
    [Trait("Category", "Unit")]
    public void TaskLockingPolicy_LockingFollowsTheRowStatus(
        PersistedTaskStatus status,
        bool expected
    )
    {
        var task = new PersistedTask { Data = new DeleteMangaTask(7, true, true), Status = status };
        Assert.Equal(expected, TaskLockingPolicy.IsLocking(task));
    }

    [Theory]
    [InlineData(4, true)] // RetryCount 4 < RetryFor 5: the row will run again, it still locks
    [InlineData(5, false)] // budget exhausted: the lock is released
    [Trait("Category", "Unit")]
    public void TaskLockingPolicy_FailedRowLocksOnlyWhileRetryBudgetRemains(
        int retryCount,
        bool expected
    )
    {
        var task = new PersistedTask
        {
            Data = new DeleteMangaTask(7, true, true),
            Status = PersistedTaskStatus.Failed,
            RetryCount = retryCount,
        };
        Assert.Equal(expected, TaskLockingPolicy.IsLocking(task));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void TaskLockingPolicy_PendingCancelRuleLivesInThePayload()
    {
        // A queued deletion is removable: nothing has run yet.
        Assert.True(
            TaskLockingPolicy.CanCancelPending(
                new PersistedTask { Data = new DeleteMangaTask(7, true, true) }
            )
        );
        Assert.True(
            TaskLockingPolicy.CanCancelPending(
                new PersistedTask { Data = new RenameMangaTask(7, "New", false, "op-1") }
            )
        );
        Assert.True(
            TaskLockingPolicy.CanCancelPending(
                new PersistedTask
                {
                    Data = new MergeMangaTask(new Manga { Id = 1 }, [new Manga { Id = 2 }]),
                }
            )
        );
        // A payload that explicitly refuses pending cancellation keeps its row.
        Assert.False(
            TaskLockingPolicy.CanCancelPending(
                new PersistedTask
                {
                    Data = new LoggingTask { Message = "x", CanCancelPending = false },
                }
            )
        );
        // A payload that cannot be read must not brick removal.
        Assert.True(
            TaskLockingPolicy.CanCancelPending(new PersistedTask { Data = new BaseTask() })
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task PersistedPayload_RoundTrip_CarriesTheCancelRulesAndResourceKeys()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using (ApplicationDbContext db = await _database.CreateContextAsync(ct))
        {
            db.PersistedTasks.AddRange(
                new PersistedTask
                {
                    Data = new DeleteMangaTask(7, true, false),
                    Status = PersistedTaskStatus.Pending,
                    Order = 1,
                },
                new PersistedTask
                {
                    Data = new RenameMangaTask(8, "New Title", true, "op-8"),
                    Status = PersistedTaskStatus.Pending,
                    Order = 2,
                },
                new PersistedTask
                {
                    Data = new MergeMangaTask(new Manga { Id = 9 }, [new Manga { Id = 10 }]),
                    Status = PersistedTaskStatus.Pending,
                    Order = 3,
                }
            );
            await db.SaveChangesAsync(ct);
        }

        await using (ApplicationDbContext db = await _database.CreateContextAsync(ct))
        {
            List<PersistedTask> tasks = await db
                .PersistedTasks.AsNoTracking()
                .OrderBy(t => t.Order)
                .ToListAsync(ct);
            Assert.Equal(3, tasks.Count);

            DeleteMangaTask delete = Assert.IsType<DeleteMangaTask>(tasks[0].Data);
            Assert.Equal(7, delete.MangaId);
            Assert.True(delete.DeleteOriginalFiles);
            Assert.False(delete.DeleteUpscaledFiles);
            // The rule travels with the payload: a queued deletion stays removable until
            // execution begins, while the running deletion is never cancellable.
            Assert.True(delete.CanCancelPending);
            Assert.False(delete.CanCancelRunning);
            Assert.Equal(5, delete.RetryFor);

            RenameMangaTask rename = Assert.IsType<RenameMangaTask>(tasks[1].Data);
            Assert.Equal(8, rename.MangaId);
            Assert.Equal("New Title", rename.TargetTitle);
            Assert.True(rename.AddOldTitleToOtherTitles);
            Assert.Equal("op-8", rename.OperationId);
            Assert.Equal(2, rename.RetryFor);

            MergeMangaTask merge = Assert.IsType<MergeMangaTask>(tasks[2].Data);
            Assert.Equal(9, merge.IntoMangaId);
            Assert.Equal(new[] { 10 }, merge.ToMerge);
            Assert.False(merge.CanCancelRunning);
            Assert.True(merge.CanCancelPending);

            // Effective locking keys match the payload declarations for the manga-scoped tasks.
            Assert.Equal(
                new[] { TaskResourceKey.Manga(7) },
                TaskLockingPolicy.EffectiveResourceKeys(tasks[0])
            );
            Assert.Equal(
                new[] { TaskResourceKey.Manga(8) },
                TaskLockingPolicy.EffectiveResourceKeys(tasks[1])
            );
            Assert.Equal(
                new[] { TaskResourceKey.Manga(9), TaskResourceKey.Manga(10) },
                TaskLockingPolicy.EffectiveResourceKeys(tasks[2])
            );
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task DeleteMangaTask_ProcessAsync_SurfacesTheDeletionFailuresAsOneError()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var chapterDeletion = Substitute.For<IChapterDeletion>();
        chapterDeletion
            .DeleteMangaAsync(
                Arg.Any<Manga>(),
                Arg.Any<bool>(),
                Arg.Any<bool>(),
                Arg.Any<MangaDeletionRecoverySnapshot?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(
                new MangaDeletionResult(
                    7,
                    RowRemoved: false,
                    [
                        new ChapterDeletionResult(11, RowRemoved: false, [], "file refused"),
                        new ChapterDeletionResult(
                            12,
                            RowRemoved: true,
                            [
                                new ChapterFileDeletionResult(
                                    ChapterDeletionFileKind.Normal,
                                    "/library/Test Manga/chapter2.cbz",
                                    ChapterFileDeletionStatus.PreservedRefused,
                                    null
                                ),
                            ],
                            null
                        ),
                    ],
                    "rows remained"
                )
            );

        await using ServiceProvider provider = BuildProvider(
            (typeof(IChapterDeletion), chapterDeletion)
        );
        var task = new DeleteMangaTask(7, true, true);

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () =>
                task.ProcessAsync(provider, ct)
        );

        Assert.Contains("Deletion of manga 7 failed", exception.Message, StringComparison.Ordinal);
        Assert.Contains("rows remained", exception.Message, StringComparison.Ordinal);
        Assert.Contains("chapter 11: file refused", exception.Message, StringComparison.Ordinal);
        // The second chapter row was removed but a file was preserved: reported as an incomplete
        // deletion, not as an error line.
        Assert.Contains(
            "chapter 12: deletion did not complete",
            exception.Message,
            StringComparison.Ordinal
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task DeleteMangaTask_ProcessAsync_RunsToCompletionEvenOnACancelledOuterToken()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var chapterDeletion = Substitute.For<IChapterDeletion>();
        chapterDeletion
            .DeleteMangaAsync(
                Arg.Any<Manga>(),
                Arg.Any<bool>(),
                Arg.Any<bool>(),
                Arg.Any<MangaDeletionRecoverySnapshot?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(new MangaDeletionResult(7, RowRemoved: true, [], null));

        await using ServiceProvider provider = BuildProvider(
            (typeof(IChapterDeletion), chapterDeletion)
        );
        var task = new DeleteMangaTask(7, true, true);

        // The deletion is non-cancellable end to end: an outer token must not sever it halfway
        // through the marker-protected file removal.
        using CancellationTokenSource cancelled = new();
        cancelled.Cancel();

        await task.ProcessAsync(provider, cancelled.Token);

        // No manga row exists in this test, so no recovery snapshot was captured: the deletion
        // runs with a null snapshot and the non-cancellable token.
        await chapterDeletion
            .Received(1)
            .DeleteMangaAsync(
                Arg.Is<Manga>(m => m.Id == 7),
                true,
                true,
                Arg.Is<MangaDeletionRecoverySnapshot?>(s => s == null),
                CancellationToken.None
            );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task DeleteMangaTask_ProcessAsync_WhenLockGuardRefuses_ThrowsWithoutDeleting()
    {
        // Another task may have claimed the manga while this deletion waited or was retried: the
        // execution-time lock guard runs before any deletion work, and its refusal must propagate
        // (bounded retries then surface the failure) without touching the manga.
        CancellationToken ct = TestContext.Current.CancellationToken;
        var chapterDeletion = Substitute.For<IChapterDeletion>();
        var taskLockService = Substitute.For<ITaskLockService>();
        taskLockService
            .EnsureCanExecuteMangaMutationAsync(
                Arg.Any<IEnumerable<int>>(),
                Arg.Any<int?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(_ => Task.FromException(new InvalidOperationException("guard refused")));

        await using ServiceProvider provider = BuildProvider(
            (typeof(IChapterDeletion), chapterDeletion),
            (typeof(ITaskLockService), taskLockService)
        );
        var task = new DeleteMangaTask(7, true, true);

        InvalidOperationException refusal = await Assert.ThrowsAsync<InvalidOperationException>(
            () =>
                task.ProcessAsync(provider, ct)
        );
        Assert.Contains("guard refused", refusal.Message, StringComparison.Ordinal);

        // The guard ran first, with the task's manga, no exclusion (the running task's own id is
        // excluded inside the service via the ambient task context, not at this call site) and a
        // non-cancellable token: like the deletion, the guard is not cancellable end to end.
        await taskLockService
            .Received(1)
            .EnsureCanExecuteMangaMutationAsync(
                Arg.Is<IEnumerable<int>>(ids => SameIntIds(ids, 7)),
                null,
                CancellationToken.None
            );
        await chapterDeletion
            .DidNotReceive()
            .DeleteMangaAsync(
                Arg.Any<Manga>(),
                Arg.Any<bool>(),
                Arg.Any<bool>(),
                Arg.Any<MangaDeletionRecoverySnapshot?>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task DeleteMangaTask_ProcessAsync_WithInertLockGuard_ChecksTheGuardThenDeletes()
    {
        // The default inert lock service lets the guard pass, so the deletion proceeds with the
        // task's own flags and a non-cancellable token (the cancelled-outer-token variant is
        // pinned by DeleteMangaTask_ProcessAsync_RunsToCompletionEvenOnACancelledOuterToken).
        CancellationToken ct = TestContext.Current.CancellationToken;
        var chapterDeletion = Substitute.For<IChapterDeletion>();
        chapterDeletion
            .DeleteMangaAsync(
                Arg.Any<Manga>(),
                Arg.Any<bool>(),
                Arg.Any<bool>(),
                Arg.Any<MangaDeletionRecoverySnapshot?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(new MangaDeletionResult(7, RowRemoved: true, [], null));
        var taskLockService = Substitute.For<ITaskLockService>();

        await using ServiceProvider provider = BuildProvider(
            (typeof(IChapterDeletion), chapterDeletion),
            (typeof(ITaskLockService), taskLockService)
        );
        var task = new DeleteMangaTask(7, true, false);

        await task.ProcessAsync(provider, ct);

        await taskLockService
            .Received(1)
            .EnsureCanExecuteMangaMutationAsync(
                Arg.Is<IEnumerable<int>>(ids => SameIntIds(ids, 7)),
                null,
                CancellationToken.None
            );
        await chapterDeletion
            .Received(1)
            .DeleteMangaAsync(
                Arg.Is<Manga>(m => m.Id == 7),
                true,
                false,
                Arg.Is<MangaDeletionRecoverySnapshot?>(s => s == null),
                CancellationToken.None
            );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RenameMangaTask_ProcessAsync_DelegatesToTheJournaledRenameService()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var renameService = Substitute.For<IMangaRenameService>();
        await using ServiceProvider provider = BuildProvider(
            (typeof(IMangaRenameService), renameService)
        );
        var task = new RenameMangaTask(7, "New Title", true, "op-7");

        await task.ProcessAsync(provider, ct);

        await renameService
            .Received(1)
            .ExecuteAsync(
                7,
                "New Title",
                true,
                "op-7",
                Arg.Is<ProgressInfo>(p => ReferenceEquals(p, task.Progress)),
                ct
            );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MergeMangaTask_ProcessAsync_MergesTheLoadedParticipants()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using (ApplicationDbContext db = await _database.CreateContextAsync(ct))
        {
            var library = new Library { Name = "Library" };
            var into = new Manga { PrimaryTitle = "Into", Library = library };
            var first = new Manga { PrimaryTitle = "First", Library = library };
            var second = new Manga { PrimaryTitle = "Second", Library = library };
            library.MangaSeries.AddRange(into, first, second);
            db.Libraries.Add(library);
            await db.SaveChangesAsync(ct);

            MergeMangaTask task = new(into, [first, second]);
            var merger = Substitute.For<IMangaMerger>();
            var taskLockService = Substitute.For<ITaskLockService>();
            await using ServiceProvider provider = BuildProvider(
                (typeof(IMangaMerger), merger),
                (typeof(ITaskLockService), taskLockService)
            );

            await task.ProcessAsync(provider, ct);

            await merger
                .Received(1)
                .MergeAsync(
                    Arg.Is<Manga>(m => m.Id == into.Id),
                    Arg.Is<IEnumerable<Manga>>(mangas => SameIds(mangas, first.Id, second.Id)),
                    ct
                );
            // The execution-time lock check must cover the target and every participant, and
            // must not exclude anything: the running task's own id is excluded inside the
            // service via the ambient task context, not by this call site.
            await taskLockService
                .Received(1)
                .EnsureCanExecuteMangaMutationAsync(
                    Arg.Is<IEnumerable<int>>(ids => SameIntIds(ids, into.Id, first.Id, second.Id)),
                    null,
                    ct
                );
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MergeMangaTask_ProcessAsync_WhenTargetMissing_RefusesInsteadOfMerging()
    {
        // Fail closed: a merge whose target row is gone must fail the task visibly (RetryFor is
        // 0, so the queue surfaces the failure) instead of completing without merging anything.
        CancellationToken ct = TestContext.Current.CancellationToken;
        var merger = Substitute.For<IMangaMerger>();
        await using ServiceProvider provider = BuildProvider((typeof(IMangaMerger), merger));
        var task = new MergeMangaTask(new Manga { Id = 999 }, [new Manga { Id = 1000 }]);

        InvalidOperationException refusal = await Assert.ThrowsAsync<InvalidOperationException>(
            () =>
                task.ProcessAsync(provider, ct)
        );
        Assert.Contains("999", refusal.Message, StringComparison.Ordinal);

        await merger
            .DidNotReceive()
            .MergeAsync(
                Arg.Any<Manga>(),
                Arg.Any<IEnumerable<Manga>>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MergeMangaTask_ProcessAsync_WhenNoParticipantsDeclared_RefusesInsteadOfMerging()
    {
        // An empty participant list used to complete the task without merging anything; the
        // payload is now validated before any database work happens.
        CancellationToken ct = TestContext.Current.CancellationToken;
        var merger = Substitute.For<IMangaMerger>();
        await using ServiceProvider provider = BuildProvider((typeof(IMangaMerger), merger));
        var task = new MergeMangaTask(new Manga { Id = 1 }, []);

        InvalidOperationException refusal = await Assert.ThrowsAsync<InvalidOperationException>(
            () =>
                task.ProcessAsync(provider, ct)
        );
        Assert.Contains("no participants", refusal.Message, StringComparison.Ordinal);

        await merger
            .DidNotReceive()
            .MergeAsync(
                Arg.Any<Manga>(),
                Arg.Any<IEnumerable<Manga>>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MergeMangaTask_ProcessAsync_WhenParticipantRowsAreMissing_RefusesInsteadOfMerging()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using (ApplicationDbContext db = await _database.CreateContextAsync(ct))
        {
            var library = new Library { Name = "Library" };
            var into = new Manga { PrimaryTitle = "Into", Library = library };
            library.MangaSeries.Add(into);
            db.Libraries.Add(library);
            await db.SaveChangesAsync(ct);
        }

        var merger = Substitute.For<IMangaMerger>();
        await using ServiceProvider provider = BuildProvider((typeof(IMangaMerger), merger));
        var task = new MergeMangaTask(
            new Manga { Id = 1 },
            [new Manga { Id = 998 }, new Manga { Id = 999 }]
        );

        InvalidOperationException refusal = await Assert.ThrowsAsync<InvalidOperationException>(
            () =>
                task.ProcessAsync(provider, ct)
        );
        Assert.Contains("998", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("999", refusal.Message, StringComparison.Ordinal);

        await merger
            .DidNotReceive()
            .MergeAsync(
                Arg.Any<Manga>(),
                Arg.Any<IEnumerable<Manga>>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MergeMangaTask_ProcessAsync_WhenSomeParticipantsAreMissing_RefusesInsteadOfMerging()
    {
        // The old behavior merged the participants that were still found and silently dropped
        // the missing ones; a partial merge is a data-loss outcome, so the task must refuse.
        CancellationToken ct = TestContext.Current.CancellationToken;
        int foundId;
        await using (ApplicationDbContext db = await _database.CreateContextAsync(ct))
        {
            var library = new Library { Name = "Library" };
            var into = new Manga { PrimaryTitle = "Into", Library = library };
            var found = new Manga { PrimaryTitle = "Found", Library = library };
            library.MangaSeries.AddRange(into, found);
            db.Libraries.Add(library);
            await db.SaveChangesAsync(ct);
            foundId = found.Id;
        }

        var merger = Substitute.For<IMangaMerger>();
        await using ServiceProvider provider = BuildProvider((typeof(IMangaMerger), merger));
        var task = new MergeMangaTask(
            new Manga { Id = 1 },
            [new Manga { Id = foundId }, new Manga { Id = 997 }]
        );

        InvalidOperationException refusal = await Assert.ThrowsAsync<InvalidOperationException>(
            () =>
                task.ProcessAsync(provider, ct)
        );
        Assert.Contains("997", refusal.Message, StringComparison.Ordinal);

        await merger
            .DidNotReceive()
            .MergeAsync(
                Arg.Any<Manga>(),
                Arg.Any<IEnumerable<Manga>>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MergeMangaTask_ProcessAsync_WhenTargetIsAlsoAParticipant_RefusesInsteadOfMerging()
    {
        // Merging a manga into itself has no meaningful outcome and would corrupt the merge
        // plan; the task must refuse before touching the database.
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using (ApplicationDbContext db = await _database.CreateContextAsync(ct))
        {
            var library = new Library { Name = "Library" };
            var into = new Manga { PrimaryTitle = "Into", Library = library };
            var first = new Manga { PrimaryTitle = "First", Library = library };
            library.MangaSeries.AddRange(into, first);
            db.Libraries.Add(library);
            await db.SaveChangesAsync(ct);

            MergeMangaTask task = new(into, [first, into]);
            var merger = Substitute.For<IMangaMerger>();
            await using ServiceProvider provider = BuildProvider((typeof(IMangaMerger), merger));

            InvalidOperationException refusal = await Assert.ThrowsAsync<InvalidOperationException>(
                () =>
                    task.ProcessAsync(provider, ct)
            );
            Assert.Contains("itself", refusal.Message, StringComparison.Ordinal);

            await merger
                .DidNotReceive()
                .MergeAsync(
                    Arg.Any<Manga>(),
                    Arg.Any<IEnumerable<Manga>>(),
                    Arg.Any<CancellationToken>()
                );
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MergeMangaTask_ProcessAsync_WhenDeletionMarkerCoversAParticipant_RefusesInsteadOfMerging()
    {
        // An active deletion marker means a deletion is in progress for one of the participants:
        // the merge must not race it for the same rows and files.
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using (ApplicationDbContext db = await _database.CreateContextAsync(ct))
        {
            var library = new Library { Name = "Library" };
            var into = new Manga { PrimaryTitle = "Into", Library = library };
            var first = new Manga { PrimaryTitle = "First", Library = library };
            library.MangaSeries.AddRange(into, first);
            db.Libraries.Add(library);
            await db.SaveChangesAsync(ct);
            MergeMangaTask task = new(into, [first]);
            var merger = Substitute.For<IMangaMerger>();
            await using ServiceProvider provider = BuildProvider((typeof(IMangaMerger), merger));

            // The marker references the saved participant id (the persisted Delete row that owns
            // it is what marks the manga in the singleton service).
            provider
                .GetRequiredService<IDeletionMarkerManager>()
                .MarkMangaForDeletion(1, first.Id, library.Id);

            InvalidOperationException refusal = await Assert.ThrowsAsync<InvalidOperationException>(
                () =>
                    task.ProcessAsync(provider, ct)
            );
            Assert.Contains("deletion is in progress", refusal.Message, StringComparison.Ordinal);

            await merger
                .DidNotReceive()
                .MergeAsync(
                    Arg.Any<Manga>(),
                    Arg.Any<IEnumerable<Manga>>(),
                    Arg.Any<CancellationToken>()
                );
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MergeMangaTask_ProcessAsync_WhenDeletionMarkerCoversAParticipantChapter_RefusesInsteadOfMerging()
    {
        // A chapter-scoped deletion marker must also refuse the merge: the merge moves and
        // renames chapter files, which races the chapter deletion for the same paths.
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using (ApplicationDbContext db = await _database.CreateContextAsync(ct))
        {
            var library = new Library { Name = "Library" };
            var into = new Manga { PrimaryTitle = "Into", Library = library };
            var first = new Manga { PrimaryTitle = "First", Library = library };
            library.MangaSeries.AddRange(into, first);
            db.Libraries.Add(library);
            await db.SaveChangesAsync(ct);
            var chapter = new Chapter
            {
                FileName = "0001.cbz",
                RelativePath = Path.Combine("First", "0001.cbz"),
                Manga = first,
                MangaId = first.Id,
            };
            db.Chapters.Add(chapter);
            await db.SaveChangesAsync(ct);

            MergeMangaTask task = new(into, [first]);
            var merger = Substitute.For<IMangaMerger>();
            await using ServiceProvider provider = BuildProvider((typeof(IMangaMerger), merger));

            // An inline chapter deletion scope over the saved participant chapter. The scope's
            // manga id is a non-participant (999) so only the chapter check can trigger: the
            // scope would otherwise also mark its parent manga.
            using IDisposable chapterScope = provider
                .GetRequiredService<IDeletionMarkerManager>()
                .BeginChapterDeletion(999, chapter.Id, library.Id);

            InvalidOperationException refusal = await Assert.ThrowsAsync<InvalidOperationException>(
                () =>
                    task.ProcessAsync(provider, ct)
            );
            Assert.Contains("deletion is in progress", refusal.Message, StringComparison.Ordinal);

            await merger
                .DidNotReceive()
                .MergeAsync(
                    Arg.Any<Manga>(),
                    Arg.Any<IEnumerable<Manga>>(),
                    Arg.Any<CancellationToken>()
                );
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MergeMangaTask_ProcessAsync_WhenAnotherTaskLocksAParticipant_RefusesInsteadOfMerging()
    {
        // The execution-time lock check must refuse the merge while another locking task owns
        // one of the participants, and must not merge anything in the meantime.
        CancellationToken ct = TestContext.Current.CancellationToken;
        int intoId;
        int firstId;
        await using (ApplicationDbContext db = await _database.CreateContextAsync(ct))
        {
            var library = new Library { Name = "Library" };
            var into = new Manga { PrimaryTitle = "Into", Library = library };
            var first = new Manga { PrimaryTitle = "First", Library = library };
            library.MangaSeries.AddRange(into, first);
            db.Libraries.Add(library);
            await db.SaveChangesAsync(ct);
            // The conflicting task locks the saved participant id.
            db.PersistedTasks.Add(
                new PersistedTask
                {
                    Data = new RenameMangaTask(first.Id, "New Title", false, "op-conflict"),
                    Status = PersistedTaskStatus.Pending,
                }
            );
            await db.SaveChangesAsync(ct);
            intoId = into.Id;
            firstId = first.Id;
        }

        var merger = Substitute.For<IMangaMerger>();
        var collection = new ServiceCollection();
        collection.AddLogging();
        collection.AddDbContext<ApplicationDbContext>(options => _database.Configure(options));
        collection.AddSingleton<IDbContextFactory<ApplicationDbContext>>(
            new TestDbContextFactory(_database)
        );
        collection.AddSingleton<IMangaMerger>(merger);
        // The merge task resolves the marker query and the lock service at execution time.
        DeletionMarkerService deletionMarkers = new();
        collection.AddSingleton<IDeletionMarkerManager>(deletionMarkers);
        collection.AddSingleton<IDeletionMarkerQuery>(deletionMarkers);
        collection.AddSingleton<ITaskLockService>(serviceProvider => new TaskLockService(
            serviceProvider.GetRequiredService<IDbContextFactory<ApplicationDbContext>>(),
            NullLogger<TaskLockService>.Instance,
            deletionMarkers
        ));
        await using ServiceProvider provider = collection.BuildServiceProvider();
        var task = new MergeMangaTask(new Manga { Id = intoId }, [new Manga { Id = firstId }]);

        InvalidOperationException refusal = await Assert.ThrowsAsync<InvalidOperationException>(
            () =>
                task.ProcessAsync(provider, ct)
        );
        Assert.Contains("Another background task", refusal.Message, StringComparison.Ordinal);

        await merger
            .DidNotReceive()
            .MergeAsync(
                Arg.Any<Manga>(),
                Arg.Any<IEnumerable<Manga>>(),
                Arg.Any<CancellationToken>()
            );
    }

    private static bool SameIds(IEnumerable<Manga> mangas, params int[] ids) =>
        mangas.Select(m => m.Id).OrderBy(id => id).SequenceEqual(ids.OrderBy(id => id));

    private static bool SameIntIds(IEnumerable<int> ids, params int[] expected) =>
        ids.OrderBy(id => id).SequenceEqual(expected.OrderBy(id => id));

    private ServiceProvider BuildProvider(params (Type ServiceType, object Instance)[] services)
    {
        var collection = new ServiceCollection();
        collection.AddLogging();
        collection.AddDbContext<ApplicationDbContext>(options => _database.Configure(options));
        // The merge task revalidates its payload against a fresh context (see MergeMangaTask),
        // so it resolves IDbContextFactory just like the production root container does.
        collection.AddSingleton<IDbContextFactory<ApplicationDbContext>>(
            new TestDbContextFactory(_database)
        );
        // Default inert lock service: the delete and merge tasks resolve it at execution time.
        // A test that needs to observe or enforce locking passes its own instance, which is
        // registered after this one and therefore wins.
        collection.AddSingleton<ITaskLockService>(Substitute.For<ITaskLockService>());
        collection.AddTestUnifiedTaskScheduler();
        // Default in-memory deletion markers: the merge task resolves IDeletionMarkerQuery with
        // GetRequiredService at execution time, so every provider carries the singleton (both
        // interfaces forward the same instance, like the production root container).
        DeletionMarkerService deletionMarkers = new();
        collection.AddSingleton<IDeletionMarkerManager>(deletionMarkers);
        collection.AddSingleton<IDeletionMarkerQuery>(deletionMarkers);
        foreach ((Type serviceType, object instance) in services)
        {
            collection.AddSingleton(serviceType, instance);
        }

        return collection.BuildServiceProvider();
    }
}
