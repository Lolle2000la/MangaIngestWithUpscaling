using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using Microsoft.EntityFrameworkCore;

namespace MangaIngestWithUpscaling.Services.ChapterManagement;

/// <summary>
///     Seeds the in-memory deletion markers from the persisted task rows at startup.
/// </summary>
public interface IDeletionMarkerSeeder
{
    /// <summary>
    ///     Loads every active (Pending, Processing or Failed) <c>DeleteMangaTask</c> row and
    ///     re-marks its manga, replacing the task markers seeded earlier. Idempotent.
    /// </summary>
    Task SeedAsync(CancellationToken cancellationToken = default);
}

/// <summary>
///     Seeds the singleton <see cref="IDeletionMarkerManager" /> from the persisted active
///     DeleteMangaTask rows at startup, before scanners, tasks and requests act on the markers: a
///     restarted server must keep blocking publishes for deletions the queue has not finished.
///     Single-process assumption: the markers are re-derived from this database's rows and live in
///     this process only.
/// </summary>
public sealed class DeletionMarkerSeeder(
    IDbContextFactory<ApplicationDbContext> dbContextFactory,
    IDeletionMarkerManager deletionMarkers,
    ILogger<DeletionMarkerSeeder> logger
) : IDeletionMarkerSeeder
{
    /// <inheritdoc />
    public async Task SeedAsync(CancellationToken cancellationToken = default)
    {
        List<PersistedTask> persistedTasks;
        await using (
            ApplicationDbContext db = await dbContextFactory
                .CreateDbContextAsync(cancellationToken)
                .ConfigureAwait(false)
        )
        {
            persistedTasks = await db
                .PersistedTasks.AsNoTracking()
                .Where(t =>
                    t.Status == PersistedTaskStatus.Pending
                    || t.Status == PersistedTaskStatus.Processing
                    || t.Status == PersistedTaskStatus.Failed
                )
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
        }

        List<MangaDeletionTaskMarkerSeed> active = [];
        foreach (PersistedTask task in persistedTasks)
        {
            if (task.Data is DeleteMangaTask deleteTask)
            {
                active.Add(
                    new MangaDeletionTaskMarkerSeed(
                        task.Id,
                        deleteTask.MangaId,
                        deleteTask.RecoverySnapshot?.LibraryId,
                        deleteTask.RecoverySnapshot?.Chapters.Select(c => c.ChapterId).ToArray()
                    )
                );
            }
        }

        deletionMarkers.SeedMangaDeletionTasks(active);
        logger.LogInformation(
            "Seeded {MarkerCount} manga deletion markers from {TaskCount} persisted task rows (Pending, Processing, Failed).",
            active.Count,
            persistedTasks.Count
        );
    }
}
