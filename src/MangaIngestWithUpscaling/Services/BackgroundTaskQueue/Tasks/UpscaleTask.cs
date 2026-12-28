using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling;
using MangaIngestWithUpscaling.Services.Upscaling;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;

namespace MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;

public class UpscaleTask : BaseTask, IChapterTask
{
    public UpscaleTask() { }

    public UpscaleTask(Chapter chapter)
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

    public UpscaleTask(Chapter chapter, UpscalerProfile profile)
    {
        ChapterId = chapter.Id;
        UpscalerProfileId = profile.Id;
    }

    public int UpscalerProfileId { get; set; }
    public int ChapterId { get; set; }

    public string FriendlyEntryName { get; set; } = string.Empty;

    public bool UpdateIfProfileNew { get; set; } = false;

    public override int RetryFor { get; set; } = 3;

    public override Task ProcessAsync(
        IServiceProvider services,
        CancellationToken cancellationToken
    ) =>
        new LocalChapterUpscaleExecutor(services).ExecuteAsync(
            new LocalChapterUpscaleRequest(
                ChapterId,
                UpscalerProfileId,
                UpdateIfProfileNew,
                FriendlyEntryName
            ),
            Progress,
            cancellationToken
        );

    /// <summary>
    /// Preprocesses the chapter for upscaling without performing the business checks
    /// (already-upscaled / split state). Used by the prefetch pipeline to get a head start
    /// while another chapter is being upscaled. Returns <c>null</c> when the chapter or
    /// profile can no longer be resolved.
    /// </summary>
    public Task<IPreprocessedInput?> PreprocessForPrefetchAsync(
        IServiceProvider services,
        CancellationToken cancellationToken
    ) =>
        new LocalChapterUpscaleExecutor(services).PreprocessForPrefetchAsync(
            new LocalChapterUpscaleRequest(
                ChapterId,
                UpscalerProfileId,
                UpdateIfProfileNew,
                FriendlyEntryName
            ),
            cancellationToken
        );
}
