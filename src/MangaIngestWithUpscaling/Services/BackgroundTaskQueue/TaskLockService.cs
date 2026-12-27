using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.ChapterManagement;
using Microsoft.EntityFrameworkCore;

namespace MangaIngestWithUpscaling.Services.BackgroundTaskQueue;

/// <summary>
///     Coordinates the keyed resource locks between background tasks: which manga is being mutated
///     right now, and may this task (or this enqueue) proceed without stepping on another task's
///     resources? Answers come from the database rows, not the in-memory queue snapshots, because a
///     task that is already being processed has been dequeued and would be invisible there.
///     <para>
///         Deletion markers are read from the singleton O(1) <see cref="IDeletionMarkerQuery" />,
///         never from a database marker table or query on the hot path. Single-process assumption:
///         the markers live in this process only and are not coordinated across replicas.
///     </para>
/// </summary>
public interface ITaskLockService
{
    /// <summary>
    ///     Validates enqueuing <paramref name="taskData" />: no other locking task may already
    ///     hold one of its manga resources, and no active deletion marker may cover one of them.
    ///     A <see cref="DeleteMangaTask" /> is the exception to the marker rule: the marker for
    ///     its manga is the deletion state it resumes through (a retry recovers an interrupted
    ///     attempt), so an active marker never refuses its enqueue.
    ///     Chapter-scoped tasks declare no manga key; their parent manga is resolved from the
    ///     database and checked against an active deletion marker covering the chapter or its
    ///     manga. Throws <see cref="InvalidOperationException" /> when the enqueue must be
    ///     refused.
    /// </summary>
    Task EnsureCanEnqueueAsync(BaseTask taskData, CancellationToken cancellationToken = default);

    /// <summary>
    ///     Validates that a manga mutation may execute now: no other locking task may hold one of
    ///     <paramref name="mangaIds" />. The task identified by <paramref name="excludeTaskId" />
    ///     — and the task currently executing on this async flow (see
    ///     <see cref="TaskExecutionContext" />) — never lock themselves out, so a retried task can
    ///     re-check its own resources. Throws <see cref="InvalidOperationException" /> on conflict.
    /// </summary>
    Task EnsureCanExecuteMangaMutationAsync(
        IEnumerable<int> mangaIds,
        int? excludeTaskId = null,
        CancellationToken cancellationToken = default
    );
}

/// <inheritdoc cref="ITaskLockService" />
public class TaskLockService(
    IDbContextFactory<ApplicationDbContext> dbContextFactory,
    ILogger<TaskLockService> logger,
    IDeletionMarkerQuery? deletionMarkers = null
) : ITaskLockService
{
    /// <inheritdoc />
    public async Task EnsureCanEnqueueAsync(
        BaseTask taskData,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(taskData);

        List<int> mangaIds = MangaIdsOf(taskData);
        if (mangaIds.Count > 0)
        {
            await EnsureCanExecuteMangaMutationAsync(mangaIds, null, cancellationToken);

            // A DeleteMangaTask is exempt from the marker rule: an active marker for its manga is
            // the deletion state the task itself resumes through (a retry recovers an interrupted
            // attempt through it), so refusing the marker would brick the recovery. Every other
            // structural task is still refused by an active marker covering one of its manga.
            if (taskData is not DeleteMangaTask)
            {
                foreach (int mangaId in mangaIds)
                {
                    if (deletionMarkers?.IsMangaMarkedForDeletion(mangaId) == true)
                    {
                        throw new InvalidOperationException(
                            $"Cannot enqueue {taskData.GetType().Name} for manga {mangaId}: a deletion "
                                + "for this manga is already in progress and must complete first."
                        );
                    }
                }
            }
        }

        // Chapter-scoped tasks declare no manga key, so the checks above see nothing to arbitrate.
        // Their fate still depends on the parent manga: an in-flight deletion of it (or of the
        // chapter itself) must refuse the enqueue, or the task would run against rows/files that
        // are being removed.
        await EnsureChapterScopeNotBeingDeletedAsync(taskData, cancellationToken);
    }

    /// <inheritdoc />
    public async Task EnsureCanExecuteMangaMutationAsync(
        IEnumerable<int> mangaIds,
        int? excludeTaskId = null,
        CancellationToken cancellationToken = default
    )
    {
        HashSet<int> wanted = mangaIds.Where(id => id > 0).ToHashSet();
        if (wanted.Count == 0)
        {
            return;
        }

        int? currentTaskId = TaskExecutionContext.CurrentTaskId;

        await using ApplicationDbContext dbContext = dbContextFactory.CreateDbContext();

        // The task table is small and bounded by queue cleanup; the retryable-Failed filter needs
        // each row's parsed payload (RetryFor lives in the JSON), so filter in memory after a
        // coarse status load.
        List<PersistedTask> candidates = await dbContext
            .PersistedTasks.AsNoTracking()
            .Where(t =>
                t.Status == PersistedTaskStatus.Pending
                || t.Status == PersistedTaskStatus.Processing
                || t.Status == PersistedTaskStatus.Failed
            )
            .ToListAsync(cancellationToken);

        List<PersistedTask> conflicts = candidates
            .Where(t =>
                t.Id != excludeTaskId
                && t.Id != currentTaskId
                && TaskLockingPolicy.IsLocking(t)
                && TaskLockingPolicy
                    .EffectiveResourceKeys(t)
                    .Any(key => key.Kind == TaskResourceKind.Manga && wanted.Contains(key.Id))
            )
            .ToList();

        if (conflicts.Count == 0)
        {
            return;
        }

        string detail = string.Join(
            "; ",
            conflicts.Select(t =>
                $"task {t.Id} ({t.Data?.GetType().Name ?? "unknown"}) is {t.Status} on manga "
                + string.Join(
                    "/",
                    TaskLockingPolicy
                        .EffectiveResourceKeys(t)
                        .Where(key => key.Kind == TaskResourceKind.Manga)
                        .Select(key => key.Id)
                )
            )
        );

        logger.LogDebug("Manga mutation refused; conflicting locking tasks: {Detail}", detail);

        throw new InvalidOperationException(
            $"Another background task is already mutating manga "
                + string.Join("/", wanted)
                + $": {detail}."
        );
    }

    private static List<int> MangaIdsOf(BaseTask taskData)
    {
        try
        {
            return taskData
                .GetResourceKeys()
                .Where(key => key.Kind == TaskResourceKind.Manga && key.Id > 0)
                .Select(key => key.Id)
                .Distinct()
                .ToList();
        }
        catch (Exception)
        {
            // An unreadable payload declares nothing; the task then fails visibly when it runs,
            // exactly like a bare BaseTask row.
            return [];
        }
    }

    /// <summary>
    ///     Guards a chapter-scoped enqueue against an in-flight deletion of its chapter or its
    ///     parent manga. The parent manga is resolved fresh from the database because the payload
    ///     only carries the chapter id; a chapter that no longer exists still contributes its id
    ///     to the marker check, since markers deliberately outlive their rows. The marker lookups
    ///     are the singleton O(1) <see cref="IDeletionMarkerQuery" /> — no database marker table
    ///     is consulted here.
    /// </summary>
    private async Task EnsureChapterScopeNotBeingDeletedAsync(
        BaseTask taskData,
        CancellationToken cancellationToken
    )
    {
        int chapterId = ChapterIdOf(taskData);
        if (chapterId <= 0)
        {
            return;
        }

        await using ApplicationDbContext dbContext = dbContextFactory.CreateDbContext();

        int? mangaId = await dbContext
            .Chapters.AsNoTracking()
            .Where(c => c.Id == chapterId)
            .Select(c => (int?)c.MangaId)
            .FirstOrDefaultAsync(cancellationToken);

        if (deletionMarkers is null)
        {
            return;
        }

        // An active marker on the parent manga (manga-scoped deletion) or on the chapter itself
        // (chapter-scoped deletion) refuses the enqueue: the task would run against rows/files
        // that are being removed.
        bool marked =
            (
                mangaId is int resolvedMangaId
                && deletionMarkers.IsMangaMarkedForDeletion(resolvedMangaId)
            ) || deletionMarkers.IsChapterMarkedForDeletion(chapterId);

        if (marked)
        {
            throw new InvalidOperationException(
                $"Cannot enqueue {taskData.GetType().Name} for chapter {chapterId}: a deletion "
                    + "covering this chapter or its manga is already in progress and must "
                    + "complete first."
            );
        }
    }

    /// <summary>
    ///     The chapter a payload is scoped to, from its <see cref="IChapterTask" /> identity or a
    ///     declared chapter resource key; 0 when the task is not chapter-scoped.
    /// </summary>
    private static int ChapterIdOf(BaseTask taskData)
    {
        try
        {
            if (taskData is IChapterTask chapterTask && chapterTask.ChapterId > 0)
            {
                return chapterTask.ChapterId;
            }

            foreach (TaskResourceKey key in taskData.GetResourceKeys())
            {
                if (key.Kind == TaskResourceKind.Chapter && key.Id > 0)
                {
                    return key.Id;
                }
            }
        }
        catch (Exception)
        {
            // An unreadable payload declares no chapter; the task then fails visibly when it runs,
            // exactly like a bare BaseTask row.
        }

        return 0;
    }
}
