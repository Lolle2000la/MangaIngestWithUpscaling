using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling;
using MangaIngestWithUpscaling.Services.RepairServices;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;

namespace MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;

/// <summary>
/// Task for repairing partially corrupted upscaled chapters by upscaling only missing pages
/// and removing extra pages, then merging them back into the existing CBZ.
/// </summary>
public class RepairUpscaleTask : BaseTask, IChapterTask
{
    public RepairUpscaleTask() { }

    public RepairUpscaleTask(Chapter chapter)
    {
        if (chapter.Manga == null)
        {
            throw new InvalidOperationException(
                $"Chapter {chapter.FileName} has no associated manga."
            );
        }

        if (chapter.Manga.EffectiveUpscalerProfile == null)
        {
            throw new InvalidOperationException(
                $"Chapter {chapter.FileName} of {chapter.Manga?.PrimaryTitle ?? "Unknown"} has no effective upscaler profile set."
            );
        }

        ChapterId = chapter.Id;
        UpscalerProfileId = chapter.Manga.EffectiveUpscalerProfile.Id;
    }

    public RepairUpscaleTask(Chapter chapter, UpscalerProfile profile)
    {
        ChapterId = chapter.Id;
        UpscalerProfileId = profile.Id;
    }

    public int UpscalerProfileId { get; set; }
    public int ChapterId { get; set; }

    public string FriendlyEntryName { get; set; } = string.Empty;

    public override int RetryFor { get; set; } = 3;

    public override Task ProcessAsync(
        IServiceProvider services,
        CancellationToken cancellationToken
    ) =>
        new LocalChapterRepairExecutor(services).ExecuteAsync(
            new LocalChapterRepairRequest(ChapterId, UpscalerProfileId, FriendlyEntryName),
            Progress,
            cancellationToken
        );
}
