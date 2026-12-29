using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace MangaIngestWithUpscaling.Services.BackgroundTaskQueue.TaskDescribers;

[RegisterScoped(typeof(ApplySplitsTaskDescriber))]
public class ApplySplitsTaskDescriber(
    IStringLocalizer<TaskStrings> localizer,
    IDbContextFactory<ApplicationDbContext> dbFactory
) : ITaskDescriber<BaseTask>
{
    public void CollectLookupKeys(BaseTask task, TaskTitleLookupKeys keys)
    {
        if (task is ApplySplitsTask t)
        {
            keys.ChapterIds.Add(t.ChapterId);
        }
    }

    public string? TryFormatTitle(BaseTask task, TaskTitleLookupData data)
    {
        if (task is not ApplySplitsTask t)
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
        if (task is not ApplySplitsTask t)
        {
            return string.Empty;
        }

        var keys = new TaskTitleLookupKeys();
        keys.ChapterIds.Add(t.ChapterId);
        TaskTitleLookupData data = await TaskTitleBatchLoader.LoadKeysAsync(dbFactory, keys);
        return FormatTitle(t, data);
    }

    private string FormatTitle(ApplySplitsTask t, TaskTitleLookupData data)
    {
        if (
            data.TryGetChapter(t.ChapterId, out ChapterTitleInfo? chapter)
            && chapter is not null
            && !string.IsNullOrWhiteSpace(chapter.MangaTitle)
        )
        {
            return localizer[
                "Title_ApplySplitsTask_Resolved",
                chapter.FileName,
                chapter.MangaTitle
            ].Value;
        }

        return !string.IsNullOrEmpty(t.FriendlyEntryName)
            ? t.FriendlyEntryName
            : localizer["Title_ApplySplitsTask", t.ChapterId].Value;
    }

    public Task<string> GetProgressStatusAsync(BaseTask task, ProgressInfo progress)
    {
        if (progress.IsIndeterminate)
        {
            return Task.FromResult(
                localizer["Progress_ApplySplitsTask_Indeterminate", progress.Current].Value
            );
        }
        return Task.FromResult(
            localizer["Progress_ApplySplitsTask", progress.Current, progress.Total].Value
        );
    }
}
