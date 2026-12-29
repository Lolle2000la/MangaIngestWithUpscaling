using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace MangaIngestWithUpscaling.Services.BackgroundTaskQueue.TaskDescribers;

[RegisterScoped(typeof(MergeMangaTaskDescriber))]
public class MergeMangaTaskDescriber(
    IStringLocalizer<TaskStrings> localizer,
    IDbContextFactory<ApplicationDbContext> dbFactory
) : ITaskDescriber<BaseTask>
{
    public void CollectLookupKeys(BaseTask task, TaskTitleLookupKeys keys)
    {
        if (task is MergeMangaTask t)
        {
            keys.MangaIds.Add(t.IntoMangaId);
        }
    }

    public string? TryFormatTitle(BaseTask task, TaskTitleLookupData data)
    {
        if (task is not MergeMangaTask t)
        {
            return string.Empty;
        }

        if (!data.HasManga(t.IntoMangaId))
        {
            return null;
        }

        string title =
            data.TryGetMangaTitle(t.IntoMangaId, out string? mangaTitle) && mangaTitle is not null
                ? mangaTitle
                : localizer["Unknown_Manga"].Value;
        return localizer["Title_MergeMangaTask", t.ToMerge?.Count ?? 0, title].Value;
    }

    public async Task<string> GetTitleAsync(BaseTask task)
    {
        if (task is not MergeMangaTask t)
        {
            return string.Empty;
        }

        var keys = new TaskTitleLookupKeys();
        keys.MangaIds.Add(t.IntoMangaId);
        TaskTitleLookupData data = await TaskTitleBatchLoader.LoadKeysAsync(dbFactory, keys);
        string title =
            data.TryGetMangaTitle(t.IntoMangaId, out string? mangaTitle) && mangaTitle is not null
                ? mangaTitle
                : localizer["Unknown_Manga"].Value;
        return localizer["Title_MergeMangaTask", t.ToMerge?.Count ?? 0, title].Value;
    }

    public Task<string> GetProgressStatusAsync(BaseTask task, ProgressInfo progress)
    {
        if (progress.IsIndeterminate)
        {
            return Task.FromResult(
                localizer["Progress_MergeMangaTask_Indeterminate", progress.Current].Value
            );
        }
        return Task.FromResult(
            localizer["Progress_MergeMangaTask", progress.Current, progress.Total].Value
        );
    }
}
