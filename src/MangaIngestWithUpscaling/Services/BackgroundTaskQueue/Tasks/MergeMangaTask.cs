using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.MangaManagement;
using Microsoft.EntityFrameworkCore;

namespace MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;

public class MergeMangaTask : BaseTask
{
#pragma warning disable CS8618 // Non-nullable field must contain a non-null value when exiting constructor. Consider adding the 'required' modifier or declaring as nullable.
    [Obsolete("Is your name JsonSerializer? No, I didn't think so.", true)]
    public MergeMangaTask() { }
#pragma warning restore CS8618 // Non-nullable field must contain a non-null value when exiting constructor. Consider adding the 'required' modifier or declaring as nullable.
    public MergeMangaTask(Manga into, List<Manga> toMerge)
    {
        IntoMangaId = into.Id;
        ToMerge = toMerge.Select(m => m.Id).ToList();
    }

    public int IntoMangaId { get; set; }

    public List<int> ToMerge { get; set; }

    public override int RetryFor { get; set; } = 0;

    // A merge mutates the filesystem and the database in steps that cannot be undone halfway;
    // like the delete task it runs to completion once started.
    public override bool CanCancelRunning { get; set; } = false;

    // The merge locks every manga it touches, the target included, so a concurrent rename or
    // delete of any of them is refused while the merge holds the lock.
    public override IReadOnlyCollection<TaskResourceKey> GetResourceKeys()
    {
        List<int> ids = [IntoMangaId];
        if (ToMerge is not null)
        {
            ids.AddRange(ToMerge);
        }

        return [.. ids.Distinct().Select(TaskResourceKey.Manga)];
    }

    public override async Task ProcessAsync(
        IServiceProvider services,
        CancellationToken cancellationToken
    )
    {
        IMangaMerger merger = services.GetRequiredService<IMangaMerger>();
        ITaskLockService taskLockService = services.GetRequiredService<ITaskLockService>();
        IDbContextFactory<ApplicationDbContext> dbContextFactory = services.GetRequiredService<
            IDbContextFactory<ApplicationDbContext>
        >();

        // Fail closed on fresh data: a merge mutates rows and files in steps that cannot be
        // undone halfway, so the payload's ids are revalidated against the database right before
        // the merge instead of trusting the queue-time snapshot. RetryFor is 0, so a refusal fails
        // the task visibly and releases its resource locks instead of silently completing.
        List<int> requestedParticipantIds = ToMerge ?? [];
        if (requestedParticipantIds.Count == 0)
        {
            throw new InvalidOperationException(
                $"Merge into manga {IntoMangaId} declares no participants; refusing the merge. No files or database rows were changed."
            );
        }

        await using ApplicationDbContext dbContext = await dbContextFactory.CreateDbContextAsync(
            cancellationToken
        );

        Manga? into = await dbContext
            .MangaSeries.AsNoTracking()
            .FirstOrDefaultAsync(m => m.Id == IntoMangaId, cancellationToken);
        if (into is null)
        {
            throw new InvalidOperationException(
                $"Manga {IntoMangaId} no longer exists; refusing the merge. No files or database rows were changed."
            );
        }

        if (requestedParticipantIds.Contains(IntoMangaId))
        {
            throw new InvalidOperationException(
                $"Manga {IntoMangaId} cannot be merged into itself; refusing the merge. No files or database rows were changed."
            );
        }

        List<Manga> toMerge = await dbContext
            .MangaSeries.AsNoTracking()
            .Where(m => requestedParticipantIds.Contains(m.Id))
            .ToListAsync(cancellationToken);

        List<int> missingParticipantIds = requestedParticipantIds
            .Where(id => !toMerge.Select(m => m.Id).Contains(id))
            .Distinct()
            .ToList();
        if (missingParticipantIds.Count > 0)
        {
            throw new InvalidOperationException(
                $"Manga {string.Join("/", missingParticipantIds)} no longer exists; refusing the merge into manga {IntoMangaId}. No files or database rows were changed."
            );
        }

        // An active deletion marker means a deletion is in progress for one of the participants:
        // the merge must not race it for the same rows and files. The marker may reference a
        // manga directly or a chapter of one of the participants.
        List<int> participantMangaIds = [IntoMangaId, .. requestedParticipantIds.Distinct()];
        List<int> participantChapterIds = await dbContext
            .Chapters.AsNoTracking()
            .Where(c => participantMangaIds.Contains(c.MangaId))
            .Select(c => c.Id)
            .ToListAsync(cancellationToken);
        bool deletionMarkerActive = await dbContext
            .DeletionMarkers.AsNoTracking()
            .AnyAsync(
                marker =>
                    (marker.MangaId != null && participantMangaIds.Contains(marker.MangaId.Value))
                    || (
                        marker.ChapterId != null
                        && participantChapterIds.Contains(marker.ChapterId.Value)
                    ),
                cancellationToken
            );
        if (deletionMarkerActive)
        {
            throw new InvalidOperationException(
                $"A deletion is in progress for manga {IntoMangaId} or one of its merge participants; refusing the merge. No files or database rows were changed."
            );
        }

        // Another locking task may already own one of these mangas. The running task never locks
        // itself out: the lock service excludes the ambient task id (see TaskExecutionContext).
        await taskLockService.EnsureCanExecuteMangaMutationAsync(
            participantMangaIds,
            cancellationToken: cancellationToken
        );

        await merger.MergeAsync(into, toMerge, cancellationToken);
    }
}
