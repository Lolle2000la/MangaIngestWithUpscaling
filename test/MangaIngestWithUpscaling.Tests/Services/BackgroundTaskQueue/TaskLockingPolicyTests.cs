using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;

namespace MangaIngestWithUpscaling.Tests.Services.BackgroundTaskQueue;

/// <summary>
///     Direct coverage of the single rule source every gate asks: which rows hold a resource
///     lock, which task types mutate a manga, and which may be cancelled pending or running.
/// </summary>
public class TaskLockingPolicyTests
{
    [Theory]
    [Trait("Category", "Unit")]
    [InlineData(PersistedTaskStatus.Pending)]
    [InlineData(PersistedTaskStatus.Processing)]
    public void IsLocking_QueuedOrRunning_Locks(PersistedTaskStatus status)
    {
        PersistedTask task = Row(new RenameMangaTask(1, "t", false, "op"), status);

        Assert.True(TaskLockingPolicy.IsLocking(task));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void IsLocking_Failed_RetryableKeepsLock_BudgetExhaustedReleases()
    {
        // RenameMangaTask.RetryFor is 2.
        PersistedTask retryable = new()
        {
            Id = 1,
            Data = new RenameMangaTask(1, "t", false, "op"),
            Status = PersistedTaskStatus.Failed,
            RetryCount = 1,
            Order = 1,
        };
        PersistedTask exhausted = new()
        {
            Id = 1,
            Data = new RenameMangaTask(1, "t", false, "op"),
            Status = PersistedTaskStatus.Failed,
            RetryCount = 2,
            Order = 1,
        };

        Assert.True(TaskLockingPolicy.IsLocking(retryable));
        Assert.False(TaskLockingPolicy.IsLocking(exhausted));
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData(PersistedTaskStatus.Completed)]
    [InlineData(PersistedTaskStatus.Canceled)]
    public void IsLocking_Terminal_DoesNotLock(PersistedTaskStatus status)
    {
        PersistedTask task = Row(new RenameMangaTask(1, "t", false, "op"), status);

        Assert.False(TaskLockingPolicy.IsLocking(task));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void IsMangaMutationTask_OnlyRenameDeleteMerge_LocksManga()
    {
        Assert.True(
            TaskLockingPolicy.IsMangaMutationTask(new RenameMangaTask(1, "t", false, "op"))
        );
        Assert.True(TaskLockingPolicy.IsMangaMutationTask(new DeleteMangaTask(1, true, true)));
        Assert.True(
            TaskLockingPolicy.IsMangaMutationTask(
                new MergeMangaTask(new Manga { Id = 1 }, [new Manga { Id = 2 }])
            )
        );

        Assert.False(TaskLockingPolicy.IsMangaMutationTask(new UpscaleTask { ChapterId = 1 }));
        Assert.False(TaskLockingPolicy.IsMangaMutationTask(new RepairUpscaleTask()));
        Assert.False(TaskLockingPolicy.IsMangaMutationTask(new LoggingTask { Message = "x" }));
        Assert.False(TaskLockingPolicy.IsMangaMutationTask(new BaseTask()));
        Assert.False(TaskLockingPolicy.IsMangaMutationTask(null));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void CanCancelPending_DeleteMangaTaskAccepts_FalsePayloadRefuses()
    {
        // A queued deletion has not touched any files yet, so it stays removable until execution
        // begins; only a payload that explicitly refuses pending cancellation is kept.
        Assert.True(
            TaskLockingPolicy.CanCancelPending(
                Row(new DeleteMangaTask(1, true, true), PersistedTaskStatus.Pending)
            )
        );
        Assert.False(
            TaskLockingPolicy.CanCancelPending(
                Row(
                    new LoggingTask { Message = "x", CanCancelPending = false },
                    PersistedTaskStatus.Pending
                )
            )
        );
        Assert.True(
            TaskLockingPolicy.CanCancelPending(
                Row(new RenameMangaTask(1, "t", false, "op"), PersistedTaskStatus.Pending)
            )
        );
        Assert.True(
            TaskLockingPolicy.CanCancelPending(
                Row(
                    new MergeMangaTask(new Manga { Id = 1 }, [new Manga { Id = 2 }]),
                    PersistedTaskStatus.Pending
                )
            )
        );
        Assert.True(
            TaskLockingPolicy.CanCancelPending(
                Row(new UpscaleTask { ChapterId = 1 }, PersistedTaskStatus.Pending)
            )
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void CanCancelRunning_TypeFlagAndLiveGateBothDecide()
    {
        // Task type flags: delete and merge refuse; rename and upscale accept.
        Assert.False(
            TaskLockingPolicy.CanCancelRunning(
                Row(new DeleteMangaTask(1, true, true), PersistedTaskStatus.Processing)
            )
        );
        Assert.False(
            TaskLockingPolicy.CanCancelRunning(
                Row(
                    new MergeMangaTask(new Manga { Id = 1 }, [new Manga { Id = 2 }]),
                    PersistedTaskStatus.Processing
                )
            )
        );
        Assert.True(
            TaskLockingPolicy.CanCancelRunning(
                Row(new UpscaleTask { ChapterId = 1 }, PersistedTaskStatus.Processing)
            )
        );

        // Live runtime gate: a finalizing task refuses even when the type allows it.
        PersistedTask finalizing = Row(
            new UpscaleTask { ChapterId = 1 },
            PersistedTaskStatus.Processing
        );
        Assert.True(finalizing.Data.Progress.TryEnterNonCancellablePhase());
        Assert.False(TaskLockingPolicy.CanCancelRunning(finalizing));

        // A closed gate (ResetRuntimeState with the type's rule) also refuses.
        PersistedTask closedGate = Row(
            new UpscaleTask { ChapterId = 1 },
            PersistedTaskStatus.Processing
        );
        closedGate.Data.Progress.ResetRuntimeState(canCancelRunning: false);
        Assert.False(TaskLockingPolicy.CanCancelRunning(closedGate));

        // A row without a payload has no gate to consult and counts as cancellable.
        Assert.True(TaskLockingPolicy.CanCancelRunning(new PersistedTask { Id = 1 }));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void EffectiveResourceKeys_ChapterTasksFallBackToChapterKey_MangaTasksDeclareManga()
    {
        PersistedTask upscale = Row(new UpscaleTask { ChapterId = 5 }, PersistedTaskStatus.Pending);
        PersistedTask rename = Row(
            new RenameMangaTask(7, "t", false, "op"),
            PersistedTaskStatus.Pending
        );
        PersistedTask merge = Row(
            new MergeMangaTask(new Manga { Id = 1 }, [new Manga { Id = 2 }, new Manga { Id = 3 }]),
            PersistedTaskStatus.Pending
        );
        PersistedTask logging = Row(new LoggingTask { Message = "x" }, PersistedTaskStatus.Pending);

        Assert.Equal(
            [TaskResourceKey.Chapter(5)],
            TaskLockingPolicy.EffectiveResourceKeys(upscale)
        );
        Assert.Equal([TaskResourceKey.Manga(7)], TaskLockingPolicy.EffectiveResourceKeys(rename));
        Assert.Equal(
            [TaskResourceKey.Manga(1), TaskResourceKey.Manga(2), TaskResourceKey.Manga(3)],
            TaskLockingPolicy.EffectiveResourceKeys(merge)
        );
        Assert.Empty(TaskLockingPolicy.EffectiveResourceKeys(logging));
        Assert.Empty(TaskLockingPolicy.EffectiveResourceKeys(new PersistedTask { Id = 1 }));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void LocksResource_MatchesDeclaredKeysOnly()
    {
        PersistedTask rename = Row(
            new RenameMangaTask(7, "t", false, "op"),
            PersistedTaskStatus.Pending
        );

        Assert.True(TaskLockingPolicy.LocksResource(rename, TaskResourceKey.Manga(7)));
        Assert.False(TaskLockingPolicy.LocksResource(rename, TaskResourceKey.Manga(8)));
        Assert.False(TaskLockingPolicy.LocksResource(rename, TaskResourceKey.Chapter(7)));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void CanRemove_PendingOnlyWhenTypeAllows_CanceledCompletedAlways_NeverProcessing()
    {
        // A pending row is removable exactly when its task type allows pending cancellation:
        // a queued DeleteMangaTask qualifies, a payload that refuses pending cancellation does not.
        Assert.True(
            TaskLockingPolicy.CanRemove(
                Row(new LoggingTask { Message = "x" }, PersistedTaskStatus.Pending)
            )
        );
        Assert.True(
            TaskLockingPolicy.CanRemove(
                Row(new DeleteMangaTask(1, true, true), PersistedTaskStatus.Pending)
            )
        );
        Assert.False(
            TaskLockingPolicy.CanRemove(
                Row(
                    new LoggingTask { Message = "x", CanCancelPending = false },
                    PersistedTaskStatus.Pending
                )
            )
        );

        // Terminal Completed/Canceled rows are always removable, regardless of the type.
        Assert.True(
            TaskLockingPolicy.CanRemove(
                Row(new DeleteMangaTask(1, true, true), PersistedTaskStatus.Completed)
            )
        );
        Assert.True(
            TaskLockingPolicy.CanRemove(
                Row(new RenameMangaTask(1, "t", false, "op"), PersistedTaskStatus.Canceled)
            )
        );

        // A Processing row is never removable: cancel it first, then remove it once terminal.
        Assert.False(
            TaskLockingPolicy.CanRemove(
                Row(new LoggingTask { Message = "x" }, PersistedTaskStatus.Processing)
            )
        );
        Assert.False(
            TaskLockingPolicy.CanRemove(
                Row(new DeleteMangaTask(1, true, true), PersistedTaskStatus.Processing)
            )
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void CanRemove_Failed_OnlyOnceRetryBudgetIsExhausted()
    {
        // DeleteMangaTask.RetryFor is 5.
        PersistedTask retryable = Row(
            new DeleteMangaTask(1, true, true),
            PersistedTaskStatus.Failed,
            retryCount: 0
        );
        PersistedTask exhausted = Row(
            new DeleteMangaTask(1, true, true),
            PersistedTaskStatus.Failed,
            retryCount: 5
        );

        // A retryable Failed row will run again and still holds its resources.
        Assert.False(TaskLockingPolicy.CanRemove(retryable));
        Assert.True(TaskLockingPolicy.CanRemove(exhausted));
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData(PersistedTaskStatus.Pending)]
    [InlineData(PersistedTaskStatus.Processing)]
    [InlineData(PersistedTaskStatus.Failed)]
    public void IsDeletionMarkerActive_DeleteTaskActiveStatus_Marked(PersistedTaskStatus status)
    {
        // A failed or partially-run deletion stays marked until its row is removed or completed
        // cleanly, so the retry count is irrelevant.
        Assert.True(
            TaskLockingPolicy.IsDeletionMarkerActive(
                Row(new DeleteMangaTask(1, true, true), status)
            )
        );
        Assert.True(
            TaskLockingPolicy.IsDeletionMarkerActive(
                Row(new DeleteMangaTask(1, true, true), status, retryCount: 5)
            )
        );
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData(PersistedTaskStatus.Completed)]
    [InlineData(PersistedTaskStatus.Canceled)]
    public void IsDeletionMarkerActive_DeleteTaskTerminal_NotMarked(PersistedTaskStatus status)
    {
        Assert.False(
            TaskLockingPolicy.IsDeletionMarkerActive(
                Row(new DeleteMangaTask(1, true, true), status)
            )
        );
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData(PersistedTaskStatus.Pending)]
    [InlineData(PersistedTaskStatus.Processing)]
    [InlineData(PersistedTaskStatus.Failed)]
    [InlineData(PersistedTaskStatus.Completed)]
    [InlineData(PersistedTaskStatus.Canceled)]
    public void IsDeletionMarkerActive_NonDeleteTask_NeverMarked(PersistedTaskStatus status)
    {
        Assert.False(
            TaskLockingPolicy.IsDeletionMarkerActive(
                Row(new RenameMangaTask(1, "t", false, "op"), status)
            )
        );
        Assert.False(
            TaskLockingPolicy.IsDeletionMarkerActive(
                Row(new MergeMangaTask(new Manga { Id = 1 }, [new Manga { Id = 2 }]), status)
            )
        );
        Assert.False(
            TaskLockingPolicy.IsDeletionMarkerActive(Row(new LoggingTask { Message = "x" }, status))
        );
    }

    private static PersistedTask Row(BaseTask data, PersistedTaskStatus status) =>
        new()
        {
            Id = 1,
            Data = data,
            Status = status,
            Order = 1,
        };

    private static PersistedTask Row(BaseTask data, PersistedTaskStatus status, int retryCount) =>
        new()
        {
            Id = 1,
            Data = data,
            Status = status,
            RetryCount = retryCount,
            Order = 1,
        };
}
