using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace MangaIngestWithUpscaling.Services.BackgroundTaskQueue.TaskDescribers;

[RegisterScoped(typeof(RenameMangaTaskDescriber))]
public class RenameMangaTaskDescriber(
    IStringLocalizer<TaskStrings> localizer,
    IDbContextFactory<ApplicationDbContext> dbFactory
) : ITaskDescriber<BaseTask>
{
    public void CollectLookupKeys(BaseTask task, TaskTitleLookupKeys keys)
    {
        if (task is RenameMangaTask t && string.IsNullOrWhiteSpace(t.OriginalTitle))
        {
            keys.MangaIds.Add(t.MangaId);
        }
    }

    public string? TryFormatTitle(BaseTask task, TaskTitleLookupData data)
    {
        if (task is not RenameMangaTask t)
        {
            return string.Empty;
        }

        if (string.IsNullOrWhiteSpace(t.OriginalTitle) && !data.HasManga(t.MangaId))
        {
            return null;
        }

        string? originalTitle = !string.IsNullOrWhiteSpace(t.OriginalTitle)
            ? t.OriginalTitle
            : (data.TryGetMangaTitle(t.MangaId, out string? title) ? title : null);
        return FormatTitle(originalTitle, t.TargetTitle);
    }

    public async Task<string> GetTitleAsync(BaseTask task)
    {
        if (task is not RenameMangaTask t)
        {
            return string.Empty;
        }

        string? originalTitle = t.OriginalTitle;
        if (string.IsNullOrWhiteSpace(originalTitle))
        {
            var keys = new TaskTitleLookupKeys();
            keys.MangaIds.Add(t.MangaId);
            TaskTitleLookupData data = await TaskTitleBatchLoader.LoadKeysAsync(dbFactory, keys);
            data.TryGetMangaTitle(t.MangaId, out originalTitle);
        }

        return FormatTitle(originalTitle, t.TargetTitle);
    }

    private string FormatTitle(string? originalTitle, string targetTitle)
    {
        if (
            string.IsNullOrWhiteSpace(originalTitle)
            || string.Equals(originalTitle, targetTitle, StringComparison.Ordinal)
        )
        {
            return localizer["Title_RenameMangaTask_To", targetTitle].Value;
        }

        return localizer["Title_RenameMangaTask", originalTitle, targetTitle].Value;
    }
}
