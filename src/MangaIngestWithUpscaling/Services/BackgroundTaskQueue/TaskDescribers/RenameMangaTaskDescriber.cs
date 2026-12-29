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
            string? originalTitle = t.OriginalTitle;
            if (string.IsNullOrWhiteSpace(originalTitle))
            {
                using var db = await dbFactory.CreateDbContextAsync();
                var manga = await db.MangaSeries.FindAsync(t.MangaId);
                originalTitle = manga?.PrimaryTitle;
            }

            if (
                string.IsNullOrWhiteSpace(originalTitle)
                || string.Equals(originalTitle, t.TargetTitle, StringComparison.Ordinal)
            )
            {
                return localizer["Title_RenameMangaTask_To", t.TargetTitle].Value;
            }

            return localizer["Title_RenameMangaTask", originalTitle, t.TargetTitle].Value;
        }
        return string.Empty;
    }
}
