using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace MangaIngestWithUpscaling.Services.BackgroundTaskQueue.TaskDescribers;

[RegisterScoped(typeof(DetectSplitCandidatesTaskDescriber))]
public class DetectSplitCandidatesTaskDescriber(
    IStringLocalizer<TaskStrings> localizer,
    IDbContextFactory<ApplicationDbContext> dbFactory
) : ITaskDescriber<BaseTask>
{
    public void CollectLookupKeys(BaseTask task, TaskTitleLookupKeys keys)
    {
        if (task is DetectSplitCandidatesTask t)
        {
            keys.ChapterIds.Add(t.ChapterId);
        }
    }

    public string? TryFormatTitle(BaseTask task, TaskTitleLookupData data)
    {
        if (task is not DetectSplitCandidatesTask t)
        {
            return string.Empty;
        }

        if (!data.HasChapter(t.ChapterId))
        {
            return null;
        }

        return FormatTitle(t, data);
    }

    public async Task<string> GetTitleAsync(BaseTask task)
    {
        if (task is not DetectSplitCandidatesTask t)
        {
            return string.Empty;
        }

        var keys = new TaskTitleLookupKeys();
        keys.ChapterIds.Add(t.ChapterId);
        TaskTitleLookupData data = await TaskTitleBatchLoader.LoadKeysAsync(dbFactory, keys);
        return FormatTitle(t, data);
    }

    private string FormatTitle(DetectSplitCandidatesTask t, TaskTitleLookupData data)
    {
        if (
            data.TryGetChapter(t.ChapterId, out ChapterTitleInfo? chapter)
            && chapter is not null
            && !string.IsNullOrWhiteSpace(chapter.MangaTitle)
        )
        {
            return localizer[
                "Title_DetectSplitCandidatesTask_Resolved",
                chapter.FileName,
                chapter.MangaTitle
            ].Value;
        }

        return !string.IsNullOrEmpty(t.FriendlyEntryName)
            ? t.FriendlyEntryName
            : localizer["Title_DetectSplitCandidatesTask", t.ChapterId].Value;
    }

    public Task<string> GetProgressStatusAsync(BaseTask task, ProgressInfo progress)
    {
        if (progress.IsIndeterminate)
        {
            return Task.FromResult(
                localizer[
                    "Progress_DetectSplitCandidatesTask_Indeterminate",
                    progress.Current
                ].Value
            );
        }
        return Task.FromResult(
            localizer["Progress_DetectSplitCandidatesTask", progress.Current, progress.Total].Value
        );
    }
}
