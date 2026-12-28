using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling;
using MangaIngestWithUpscaling.Services.ChapterManagement;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;

/// <summary>
///     Deletes a whole manga and its chapters through <see cref="IChapterDeletion" />. A queued
///     (Pending) deletion is still removable/cancellable: nothing has been deleted yet, and
///     removing the row clears its in-memory deletion marker. Once Processing, the deletion is
///     non-cancellable — a partially removed file set must not be orphaned by a cancel — so the
///     running deletion completes (bounded retries recover an interrupted attempt; the deletion
///     marker is derived from the persisted rows and survives restarts).
/// </summary>
public class DeleteMangaTask : BaseTask
{
#pragma warning disable CS8618 // Non-nullable field must contain a non-null value when exiting constructor. Consider adding the 'required' modifier or declaring as nullable.
    [Obsolete("Is your name JsonSerializer? No, I didn't think so.", true)]
    public DeleteMangaTask() { }
#pragma warning restore CS8618 // Non-nullable field must contain a non-null value when exiting constructor. Consider adding the 'required' modifier or declaring as nullable.

    public DeleteMangaTask(int mangaId, bool deleteOriginalFiles, bool deleteUpscaledFiles)
    {
        MangaId = mangaId;
        DeleteOriginalFiles = deleteOriginalFiles;
        DeleteUpscaledFiles = deleteUpscaledFiles;
    }

    public int MangaId { get; set; }

    public bool DeleteOriginalFiles { get; set; }

    public bool DeleteUpscaledFiles { get; set; }

    /// <summary>
    ///     The manga's file identity captured for recovery after the rows are gone. Captured at
    ///     enqueue time by the queue (and re-captured before the deletion runs); serializes with
    ///     the task payload so a crash mid-deletion can still finish from the captured paths.
    /// </summary>
    public MangaDeletionRecoverySnapshot? RecoverySnapshot { get; set; }

    public override int RetryFor { get; set; } = 5;

    public override bool CanCancelPending { get; set; } = true;

    public override bool CanCancelRunning { get; set; } = false;

    public override IReadOnlyCollection<TaskResourceKey> GetResourceKeys() =>
        [TaskResourceKey.Manga(MangaId)];

    public override async Task ProcessAsync(
        IServiceProvider services,
        CancellationToken cancellationToken
    )
    {
        // Resource-lock guard: another task may have claimed this manga while the deletion waited
        // or was retried, so re-check before deleting. The running task is excluded through the
        // ambient TaskExecutionContext (the processor sets it before ProcessAsync), so its own
        // row never locks itself out. Resolved with GetService because tests construct a bare
        // provider without the lock service. CancellationToken.None on purpose: like the
        // deletion itself, the guard is not cancellable end to end. The marker check is
        // deliberately absent — this task's own deletion marker (from an interrupted attempt)
        // must not refuse the retry that recovers through it.
        ITaskLockService? taskLockService = services.GetService<ITaskLockService>();
        if (taskLockService is not null)
        {
            await taskLockService.EnsureCanExecuteMangaMutationAsync(
                [MangaId],
                cancellationToken: CancellationToken.None
            );
        }

        // Cooperatively preempt any cancellable tasks overlapping this manga and hold an exclusive
        // scheduler lease for the non-cancellable deletion. CancellationToken.None preserves the
        // non-cancellable contract end to end.
        UnifiedTaskScheduler? taskScheduler = services.GetService<UnifiedTaskScheduler>();
        using IDisposable? schedulerLease = taskScheduler is not null
            ? await taskScheduler.AcquireExclusiveOrPreemptAsync(
                [TaskLockRequest.Manga(MangaId, TaskLockMode.Exclusive)],
                $"Deleting manga {MangaId}",
                cancellationToken: CancellationToken.None
            )
            : null;

        // Optional collaborators: bare test containers may not register them.
        IDbContextFactory<ApplicationDbContext>? dbContextFactory = services.GetService<
            IDbContextFactory<ApplicationDbContext>
        >();
        ITaskPersistenceService? taskPersistence = services.GetService<ITaskPersistenceService>();
        IDeletionMarkerManager? markerManager = services.GetService<IDeletionMarkerManager>();

        // Re-capture the manga's file identity right before deleting, and persist it into the
        // task payload so a crash mid-deletion can still recover from the captured paths. A
        // persistence failure propagates: the deletion must not start without a durable
        // recovery identity (fail closed). The marker is (re-)established here as well, keyed
        // by the task id, so an interrupted deletion stays marked across retries and restarts.
        if (dbContextFactory is not null)
        {
            await using ApplicationDbContext dbContext =
                await dbContextFactory.CreateDbContextAsync(CancellationToken.None);

            var manga = await dbContext
                .MangaSeries.AsNoTracking()
                .Where(m => m.Id == MangaId)
                .Select(m => new
                {
                    m.LibraryId,
                    Chapters = m
                        .Chapters.OrderBy(c => c.Id)
                        .Select(c => new
                        {
                            c.Id,
                            c.RelativePath,
                            c.FileName,
                            c.IsUpscaled,
                        })
                        .ToList(),
                })
                .FirstOrDefaultAsync(CancellationToken.None);

            if (manga is not null)
            {
                MangaDeletionRecoverySnapshot snapshot = new(
                    manga.LibraryId,
                    manga
                        .Chapters.Select(c => new MangaDeletionRecoveryChapter(
                            c.Id,
                            c.RelativePath,
                            c.FileName,
                            c.IsUpscaled
                        ))
                        .ToList()
                );

                bool changed = !SnapshotsEqual(RecoverySnapshot, snapshot);

                if (TaskExecutionContext.CurrentTaskId is int taskId)
                {
                    if (changed)
                    {
                        // Fail closed before the marker update and any file work: the deletion
                        // must not start without a durable recovery identity. Without a
                        // persistence service, or when the guarded write affects no row (the
                        // task row is no longer active), the fresh snapshot could not be
                        // persisted and the deletion refuses to run.
                        if (taskPersistence is null)
                        {
                            throw new InvalidOperationException(
                                $"Deletion of manga {MangaId} cannot start: the recovery snapshot "
                                    + "could not be persisted because no task persistence service is "
                                    + "available."
                            );
                        }

                        // Persist a payload copy, not this instance: adopting the fresh snapshot
                        // before the guarded write succeeds would leave this in-memory task —
                        // shared with the queue's shallow clone and reused by a retry — carrying
                        // a fresh-but-unpersisted snapshot, so the next attempt would compute
                        // changed == false, skip persistence and delete files under an identity
                        // the database row never received.
                        DeleteMangaTask payloadCopy = new(
                            MangaId,
                            DeleteOriginalFiles,
                            DeleteUpscaledFiles
                        )
                        {
                            RetryFor = RetryFor,
                            CanCancelPending = CanCancelPending,
                            CanCancelRunning = CanCancelRunning,
                            RecoverySnapshot = snapshot,
                        };

                        int affected = await taskPersistence.UpdateTaskDataAsync(
                            taskId,
                            payloadCopy,
                            CancellationToken.None
                        );
                        if (affected == 0)
                        {
                            throw new InvalidOperationException(
                                $"Deletion of manga {MangaId} cannot start: the recovery snapshot "
                                    + $"could not be persisted because task {taskId} is no longer "
                                    + "active."
                            );
                        }
                    }

                    // The guarded write succeeded (or no write was needed): adopt the fresh
                    // snapshot in memory only now.
                    RecoverySnapshot = snapshot;

                    markerManager?.MarkMangaForDeletion(
                        taskId,
                        MangaId,
                        snapshot.LibraryId,
                        snapshot.Chapters.Select(c => c.ChapterId).ToArray()
                    );
                }
                else
                {
                    // Direct call without an ambient task id (e.g. a test): nothing to persist
                    // against, so the recaptured snapshot is adopted in memory as before.
                    RecoverySnapshot = snapshot;
                }
            }
            else if (TaskExecutionContext.CurrentTaskId is int missingMangaTaskId)
            {
                // The manga row is already gone: keep the marker (and any snapshot captured by
                // an earlier attempt) so recovery still knows the deletion is in flight.
                markerManager?.MarkMangaForDeletion(
                    missingMangaTaskId,
                    MangaId,
                    RecoverySnapshot?.LibraryId,
                    RecoverySnapshot?.Chapters.Select(c => c.ChapterId).ToArray()
                );
            }
        }

        IChapterDeletion chapterDeletion = services.GetRequiredService<IChapterDeletion>();

        // CancellationToken.None on purpose: the running deletion is non-cancellable end to end
        // (see the cancel-flag overrides), and an outer token must not sever it halfway through
        // the marker-protected file removal.
        MangaDeletionResult result = await chapterDeletion.DeleteMangaAsync(
            new Manga { Id = MangaId },
            DeleteOriginalFiles,
            DeleteUpscaledFiles,
            RecoverySnapshot,
            CancellationToken.None
        );

        if (!result.Succeeded)
        {
            List<string> problems = [];
            if (result.Error is not null)
            {
                problems.Add(result.Error);
            }

            foreach (ChapterDeletionResult chapter in result.Chapters)
            {
                if (chapter.Error is not null)
                {
                    problems.Add($"chapter {chapter.ChapterId}: {chapter.Error}");
                }
                else if (!chapter.Succeeded)
                {
                    problems.Add($"chapter {chapter.ChapterId}: deletion did not complete");
                }
            }

            string summary =
                problems.Count > 0 ? string.Join("; ", problems) : "the deletion did not complete";

            throw new InvalidOperationException($"Deletion of manga {MangaId} failed: {summary}");
        }
    }

    /// <summary>
    ///     Whether two recovery snapshots describe the same library and the same ordered chapter
    ///     identities (record value equality on every field).
    /// </summary>
    private static bool SnapshotsEqual(
        MangaDeletionRecoverySnapshot? existing,
        MangaDeletionRecoverySnapshot fresh
    ) =>
        existing is not null
        && existing.LibraryId == fresh.LibraryId
        && existing.Chapters.SequenceEqual(fresh.Chapters);
}
