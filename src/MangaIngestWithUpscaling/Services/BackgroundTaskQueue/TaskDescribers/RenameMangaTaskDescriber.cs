using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;

namespace MangaIngestWithUpscaling.Services.BackgroundTaskQueue.TaskDescribers;

[RegisterScoped(typeof(RenameMangaTaskDescriber))]
public class RenameMangaTaskDescriber(
    IStringLocalizer<TaskStrings> localizer,
    IDbContextFactory<ApplicationDbContext> dbFactory
) : ITaskDescriber<BaseTask>
{
    public async Task<string> GetTitleAsync(BaseTask task)
    {
        if (task is RenameMangaTask t)
        {
            using var db = await dbFactory.CreateDbContextAsync();
            var manga = await db.MangaSeries.FindAsync(t.MangaId);
            return localizer[
                "Title_RenameMangaTask",
                manga?.PrimaryTitle ?? "Unknown Manga",
                t.TargetTitle
            ].Value;
        }
        return string.Empty;
    }
}
