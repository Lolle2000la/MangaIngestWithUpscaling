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
    public async Task<string> GetTitleAsync(BaseTask task)
    {
        if (task is not ApplySplitsTask t)
        {
            return string.Empty;
        }

        await using var db = await dbFactory.CreateDbContextAsync();
        var chapter = await db
            .Chapters.AsNoTracking()
            .Where(c => c.Id == t.ChapterId)
            .Select(c => new { c.FileName, MangaTitle = c.Manga.PrimaryTitle })
            .FirstOrDefaultAsync();

        if (chapter is not null && !string.IsNullOrWhiteSpace(chapter.MangaTitle))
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
