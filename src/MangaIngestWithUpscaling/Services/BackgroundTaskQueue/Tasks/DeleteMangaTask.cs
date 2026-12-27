using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.ChapterManagement;
using Microsoft.Extensions.DependencyInjection;

namespace MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;

/// <summary>
///     Deletes a whole manga and its chapters through <see cref="IChapterDeletion" />. The
///     deletion is deliberately not cancellable: a marker and partially removed files must not be
///     orphaned by a cancel, so both cancel flags are off and the deletion runs to completion
///     (bounded retries recover an interrupted attempt through the marker).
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

    public override int RetryFor { get; set; } = 5;

    public override bool CanCancelPending { get; set; } = false;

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

        IChapterDeletion chapterDeletion = services.GetRequiredService<IChapterDeletion>();

        // CancellationToken.None on purpose: the deletion is non-cancellable end to end (see the
        // cancel-flag overrides), and an outer token must not sever it halfway through the
        // marker-protected file removal.
        MangaDeletionResult result = await chapterDeletion.DeleteMangaAsync(
            new Manga { Id = MangaId },
            DeleteOriginalFiles,
            DeleteUpscaledFiles,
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
}
