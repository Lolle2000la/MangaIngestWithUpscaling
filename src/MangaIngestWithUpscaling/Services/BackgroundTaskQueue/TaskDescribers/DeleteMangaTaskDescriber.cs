using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace MangaIngestWithUpscaling.Services.BackgroundTaskQueue.TaskDescribers;

[RegisterScoped(typeof(DeleteMangaTaskDescriber))]
public class DeleteMangaTaskDescriber(
    IStringLocalizer<TaskStrings> localizer,
    IDbContextFactory<ApplicationDbContext> dbFactory
) : ITaskDescriber<BaseTask>
{
    public void CollectLookupKeys(BaseTask task, TaskTitleLookupKeys keys)
    {
        if (task is DeleteMangaTask t)
        {
            keys.MangaIds.Add(t.MangaId);
        }
    }

    public string? TryFormatTitle(BaseTask task, TaskTitleLookupData data)
    {
        if (task is not DeleteMangaTask t)
        {
            return string.Empty;
        }

        if (!data.HasManga(t.MangaId))
        {
            return null;
        }

        string title =
            data.TryGetMangaTitle(t.MangaId, out string? mangaTitle) && mangaTitle is not null
                ? mangaTitle
                : localizer["Unknown_Manga"].Value;
        return localizer["Title_DeleteMangaTask", title].Value;
    }

    public async Task<string> GetTitleAsync(BaseTask task)
    {
        if (task is not DeleteMangaTask t)
        {
            return string.Empty;
        }

        var keys = new TaskTitleLookupKeys();
        keys.MangaIds.Add(t.MangaId);
        TaskTitleLookupData data = await TaskTitleBatchLoader.LoadKeysAsync(dbFactory, keys);
        string title =
            data.TryGetMangaTitle(t.MangaId, out string? mangaTitle) && mangaTitle is not null
                ? mangaTitle
                : localizer["Unknown_Manga"].Value;
        return localizer["Title_DeleteMangaTask", title].Value;
    }
}
