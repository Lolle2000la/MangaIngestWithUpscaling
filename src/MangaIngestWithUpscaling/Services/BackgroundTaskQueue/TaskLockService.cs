using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using Microsoft.EntityFrameworkCore;

namespace MangaIngestWithUpscaling.Services.BackgroundTaskQueue;

/// <summary>
///     Coordinates the keyed resource locks between background tasks: which manga is being mutated
///     right now, and may this task (or this enqueue) proceed without stepping on another task's
///     resources? Answers come from the database rows, not the in-memory queue snapshots, because a
///     task that is already being processed has been dequeued and would be invisible there.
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
    ///     database and checked against an in-flight deletion task or deletion marker covering the
    ///     chapter or its manga. Throws <see cref="InvalidOperationException" /> when the enqueue
    ///     must be refused.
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

    /// <summary>
    ///     Whether an active deletion marker covers <paramref name="mangaId" />: a manga deletion
    ///     for it was requested and has not been verified complete yet.
    /// </summary>
    Task<bool> HasActiveDeletionForMangaAsync(
        int mangaId,
        CancellationToken cancellationToken = default
    );
}

/// <inheritdoc cref="ITaskLockService" />
public class TaskLockService(
    IDbContextFactory<ApplicationDbContext> dbContextFactory,
    ILogger<TaskLockService> logger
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
                    if (await HasActiveDeletionForMangaAsync(mangaId, cancellationToken))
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

    /// <inheritdoc />
    public async Task<bool> HasActiveDeletionForMangaAsync(
        int mangaId,
        CancellationToken cancellationToken = default
    )
    {
        if (mangaId <= 0)
        {
            return false;
        }

        await using ApplicationDbContext dbContext = dbContextFactory.CreateDbContext();
        return await dbContext
            .DeletionMarkers.AsNoTracking()
            .AnyAsync(marker => marker.MangaId == mangaId, cancellationToken);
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
    ///     only carries the chapter id; a chapter that no longer exists contributes no manga (the
    ///     marker check below still covers it, since markers deliberately outlive their rows).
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

        // An active manga deletion owns the chapter's future. The coarse status load mirrors
        // EnsureCanExecuteMangaMutationAsync: the retryable-Failed filter needs the parsed
        // payload (RetryFor lives in the JSON), so filter in memory after the status load.
        List<PersistedTask> candidates = await dbContext
            .PersistedTasks.AsNoTracking()
            .Where(t =>
                t.Status == PersistedTaskStatus.Pending
                || t.Status == PersistedTaskStatus.Processing
                || t.Status == PersistedTaskStatus.Failed
            )
            .ToListAsync(cancellationToken);

        bool lockedByDeleteTask = false;
        if (mangaId is int resolvedMangaId)
        {
            lockedByDeleteTask = candidates.Any(t =>
                TaskLockingPolicy.IsLocking(t)
                && TaskLockingPolicy.IsMangaMutationTask(t.Data)
                && t.Data is DeleteMangaTask
                && TaskLockingPolicy.LocksResource(t, TaskResourceKey.Manga(resolvedMangaId))
            );
        }

        if (lockedByDeleteTask)
        {
            throw new InvalidOperationException(
                $"Cannot enqueue {taskData.GetType().Name} for chapter {chapterId}: manga "
                    + $"{mangaId} is being deleted by an active deletion task and must complete "
                    + "first."
            );
        }

        // The marker may reference the chapter directly (chapter-scoped deletion) or only its
        // manga (manga-scoped deletion, or a chapter marker whose MangaId column is stale); the
        // marker deliberately has no foreign keys, so query both columns.
        int markerMangaId = mangaId ?? 0;
        bool markerCoversChapter = await dbContext
            .DeletionMarkers.AsNoTracking()
            .AnyAsync(
                marker =>
                    marker.ChapterId == chapterId
                    || (markerMangaId > 0 && marker.MangaId == markerMangaId),
                cancellationToken
            );

        if (!markerCoversChapter)
        {
            // A manga-scoped marker carries no chapter id of its own, and with the chapter row
            // already gone its manga cannot be resolved either — yet its snapshot may still list
            // the chapter. Check the serialized snapshots so the deletion covers the chapter
            // instead of being enqueued against rows/files that are being removed.
            markerCoversChapter = await MarkerSnapshotCoversChapterAsync(
                dbContext,
                chapterId,
                cancellationToken
            );
        }

        if (markerCoversChapter)
        {
            throw new InvalidOperationException(
                $"Cannot enqueue {taskData.GetType().Name} for chapter {chapterId}: a deletion "
                    + "covering this chapter or its manga is already in progress and must "
                    + "complete first."
            );
        }
    }

    /// <summary>
    ///     Whether any active deletion marker's serialized snapshot covers <paramref name="chapterId" />.
    ///     The marker table is small and bounded by the deletion recovery, so it is loaded once
    ///     and each snapshot is deserialized defensively: a malformed snapshot cannot confirm
    ///     coverage and is skipped (the column-based check still applies).
    /// </summary>
    private static async Task<bool> MarkerSnapshotCoversChapterAsync(
        ApplicationDbContext dbContext,
        int chapterId,
        CancellationToken cancellationToken
    )
    {
        List<DeletionMarker> markers = await dbContext
            .DeletionMarkers.AsNoTracking()
            .ToListAsync(cancellationToken);

        foreach (DeletionMarker marker in markers)
        {
            if (string.IsNullOrWhiteSpace(marker.RelativePathsJson))
            {
                continue;
            }

            try
            {
                List<DeletionMarkerChapterSnapshot>? snapshot =
                    System.Text.Json.JsonSerializer.Deserialize<
                        List<DeletionMarkerChapterSnapshot>
                    >(marker.RelativePathsJson);

                if (snapshot is not null && snapshot.Any(entry => entry.ChapterId == chapterId))
                {
                    return true;
                }
            }
            catch (System.Text.Json.JsonException)
            {
                // A malformed snapshot says nothing about coverage; keep checking the others.
            }
        }

        return false;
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
