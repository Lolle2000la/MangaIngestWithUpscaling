using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;

namespace MangaIngestWithUpscaling.Services.BackgroundTaskQueue.TaskDescribers;

[RegisterScoped(typeof(LegacyColorRoutingRepairTaskDescriber))]
public class LegacyColorRoutingRepairTaskDescriber(
    IStringLocalizer<TaskStrings> localizer,
    IDbContextFactory<ApplicationDbContext> dbFactory
) : ITaskDescriber<BaseTask>
{
    public async Task<string> GetTitleAsync(BaseTask task)
    {
        if (task is not LegacyColorRoutingRepairTask t)
        {
            return string.Empty;
        }

        using var db = await dbFactory.CreateDbContextAsync();
        var chapter = await db
            .Chapters.Include(c => c.Manga)
            .FirstOrDefaultAsync(c => c.Id == t.ChapterId);

        if (chapter == null)
        {
            return localizer["Title_LegacyColorRoutingRepairTask_Unknown", t.ChapterId].Value;
        }

        return localizer[
            "Title_LegacyColorRoutingRepairTask",
            chapter.FileName,
            chapter.Manga.PrimaryTitle
        ].Value;
    }

    public Task<string> GetProgressStatusAsync(BaseTask task, ProgressInfo progress)
    {
        if (progress.IsIndeterminate)
        {
            return Task.FromResult(
                localizer[
                    "Progress_LegacyColorRoutingRepairTask_Indeterminate",
                    progress.Current
                ].Value
            );
        }
        return Task.FromResult(
            localizer[
                "Progress_LegacyColorRoutingRepairTask",
                progress.Current,
                progress.Total
            ].Value
        );
    }
}
