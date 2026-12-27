using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;

namespace MangaIngestWithUpscaling.Services.BackgroundTaskQueue.TaskDescribers;

[RegisterScoped(typeof(DeleteMangaTaskDescriber))]
public class DeleteMangaTaskDescriber(
    IStringLocalizer<TaskStrings> localizer,
    IDbContextFactory<ApplicationDbContext> dbFactory
) : ITaskDescriber<BaseTask>
{
    public async Task<string> GetTitleAsync(BaseTask task)
    {
        if (task is DeleteMangaTask t)
        {
            using var db = await dbFactory.CreateDbContextAsync();
            var manga = await db.MangaSeries.FindAsync(t.MangaId);
            return localizer["Title_DeleteMangaTask", manga?.PrimaryTitle ?? "Unknown Manga"].Value;
        }
        return string.Empty;
    }
}
