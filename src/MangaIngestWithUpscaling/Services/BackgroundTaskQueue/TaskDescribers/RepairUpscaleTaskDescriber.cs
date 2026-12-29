using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace MangaIngestWithUpscaling.Services.BackgroundTaskQueue.TaskDescribers;

[RegisterScoped(typeof(RepairUpscaleTaskDescriber))]
public class RepairUpscaleTaskDescriber(
    IStringLocalizer<TaskStrings> localizer,
    IDbContextFactory<ApplicationDbContext> dbFactory
) : ITaskDescriber<BaseTask>
{
    public void CollectLookupKeys(BaseTask task, TaskTitleLookupKeys keys)
    {
        if (task is RepairUpscaleTask t)
        {
            keys.ChapterIds.Add(t.ChapterId);
            keys.UpscalerProfileIds.Add(t.UpscalerProfileId);
        }
    }

    public string? TryFormatTitle(BaseTask task, TaskTitleLookupData data)
    {
        if (task is not RepairUpscaleTask t)
        {
            return string.Empty;
        }

        if (!data.HasChapter(t.ChapterId) || !data.HasUpscalerProfile(t.UpscalerProfileId))
        {
            return null;
        }

        return FormatTitle(t, data);
    }

    public async Task<string> GetTitleAsync(BaseTask task)
    {
        if (task is not RepairUpscaleTask t)
        {
            return string.Empty;
        }

        var keys = new TaskTitleLookupKeys();
        CollectLookupKeys(t, keys);
        TaskTitleLookupData data = await TaskTitleBatchLoader.LoadKeysAsync(dbFactory, keys);
        return FormatTitle(t, data);
    }

    private string FormatTitle(RepairUpscaleTask t, TaskTitleLookupData data)
    {
        if (!data.TryGetChapter(t.ChapterId, out ChapterTitleInfo? chapter) || chapter is null)
        {
            return localizer["Title_RepairUpscaleTask_Unknown", t.ChapterId].Value;
        }

        string profileName =
            data.TryGetUpscalerProfileName(t.UpscalerProfileId, out string? name)
            && name is not null
                ? name
                : localizer["Unknown_Profile"].Value;

        return localizer[
            "Title_RepairUpscaleTask",
            chapter.FileName,
            chapter.MangaTitle ?? string.Empty,
            profileName
        ].Value;
    }

    public Task<string> GetProgressStatusAsync(BaseTask task, ProgressInfo progress)
    {
        if (progress.IsIndeterminate)
        {
            return Task.FromResult(
                localizer["Progress_RepairUpscaleTask_Indeterminate", progress.Current].Value
            );
        }
        return Task.FromResult(
            localizer["Progress_RepairUpscaleTask", progress.Current, progress.Total].Value
        );
    }
}
