using MangaIngestWithUpscaling.Services.ImageFiltering;

namespace MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;

/// <summary>
/// Background task to upgrade existing filtered images to perceptual hashes computed from a
/// verified original page. The task is global: it scans the filters of every library, not only
/// the library from whose page it was enqueued. Filters without a verified original source are
/// left unchanged; the lossy thumbnail is never hashed.
/// </summary>
public class UpdatePerceptualHashesTask : BaseTask
{
    public override async Task ProcessAsync(
        IServiceProvider serviceProvider,
        CancellationToken cancellationToken
    )
    {
        using var scope = serviceProvider.CreateScope();
        var migrationService =
            scope.ServiceProvider.GetRequiredService<PerceptualHashMigrationService>();
        await migrationService.UpdateExistingFilteredImagesAsync(
            cancellationToken,
            (processed, total) =>
            {
                Progress.Total = total;
                Progress.Current = processed;
            }
        );
    }
}
