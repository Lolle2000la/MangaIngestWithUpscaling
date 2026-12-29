using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling;
using MangaIngestWithUpscaling.Services.Integrations;
using MangaIngestWithUpscaling.Services.MetadataHandling;
using MangaIngestWithUpscaling.Services.RepairServices;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using Microsoft.EntityFrameworkCore;

namespace MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks.WorkflowSteps;

/// <summary>
///     DAG Step 3 of a repair workflow (<c>io.local</c>, <c>LocalOnly</c>, <c>SpoolRole.Consumer</c>):
///     reads the durable <see cref="DurableRepairManifest" /> written by
///     <see cref="PrepareRepairTask" />, commits any staged repair archive under
///     <c>LibraryArchiveMutationGate</c>, applies metadata, notifies integrations, and cleans up
///     the job staging directory.
/// </summary>
public sealed class CommitRepairTask : BaseTask, IChapterTask
{
    public CommitRepairTask() { }

    public CommitRepairTask(int chapterId, int upscalerProfileId, string friendlyEntryName = "")
    {
        ChapterId = chapterId;
        UpscalerProfileId = upscalerProfileId;
        FriendlyEntryName = friendlyEntryName;
    }

    public int ChapterId { get; set; }
    public int UpscalerProfileId { get; set; }
    public string FriendlyEntryName { get; set; } = string.Empty;
    public override int RetryFor { get; set; } = 2;

    public override IReadOnlyCollection<TaskResourceKey> GetResourceKeys() =>
        ChapterId > 0 ? [TaskResourceKey.Chapter(ChapterId)] : [];
}

public sealed class CommitRepairHandler(
    IDbContextFactory<ApplicationDbContext> dbContextFactory,
    JobStagingStore stagingStore,
    IRepairService repairService,
    IMangaMetadataChanger metadataChanger,
    IChapterChangedNotifier chapterChangedNotifier,
    ILogger<CommitRepairHandler> logger
) : ITaskHandler<CommitRepairTask>
{
    public async Task<TaskOutcome> ExecuteAsync(
        CommitRepairTask payload,
        TaskExecutionScope context,
        CancellationToken cancellationToken
    )
    {
        if (string.IsNullOrWhiteSpace(context.StagingKey))
        {
            return TaskOutcome.Skipped("No staging key attached to repair commit step.");
        }

        DurableRepairManifest? manifest = await stagingStore
            .TryReadRepairManifestAsync(context.StagingKey, cancellationToken)
            .ConfigureAwait(false);
        if (manifest is null)
        {
            return TaskOutcome.Skipped("No durable repair manifest found to commit.");
        }

        bool cleanupStaging = false;
        try
        {
            if (
                string.IsNullOrEmpty(manifest.UpscaledMissingCbz)
                || !File.Exists(manifest.UpscaledMissingCbz)
            )
            {
                // Upstream local handler may have already merged directly into the upscaled CBZ.
                cleanupStaging = true;
                return TaskOutcome.Completed();
            }

            await using ApplicationDbContext dbContext = await dbContextFactory
                .CreateDbContextAsync(cancellationToken)
                .ConfigureAwait(false);
            Chapter? chapter = await dbContext
                .Chapters.Include(c => c.Manga)
                    .ThenInclude(m => m.Library)
                .FirstOrDefaultAsync(c => c.Id == manifest.ChapterId, cancellationToken)
                .ConfigureAwait(false);
            if (
                chapter?.Manga?.Library is null
                || string.IsNullOrWhiteSpace(chapter.UpscaledFullPath)
            )
            {
                cleanupStaging = true;
                return TaskOutcome.Skipped("Chapter no longer exists.");
            }

            Library library = chapter.Manga.Library;
            var repairContext = new RepairContext
            {
                WorkDirectory = manifest.WorkDirectory,
                UpscaledDirectory = manifest.UpscaledDirectory,
                UpscaledMissingCbz = manifest.UpscaledMissingCbz,
                HasMissingPages = manifest.MissingPages.Count > 0,
            };

            try
            {
                OriginalArchiveIndex index = await OriginalArchiveIndex
                    .LoadForLibraryAsync(dbContext, library, cancellationToken)
                    .ConfigureAwait(false);
                UpscalerProfile? upscalerProfile = await dbContext
                    .UpscalerProfiles.FirstOrDefaultAsync(
                        p => p.Id == manifest.UpscalerProfileId,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
                repairService.MergeRepairResults(
                    repairContext,
                    chapter.UpscaledFullPath,
                    logger,
                    index,
                    chapter.Id,
                    [library.NotUpscaledLibraryPath, library.UpscaledLibraryPath],
                    () =>
                        OriginalArchiveIndex
                            .LoadForLibraryAsync(dbContext, library, CancellationToken.None)
                            .GetAwaiter()
                            .GetResult(),
                    upscalerProfile: upscalerProfile
                );

                await metadataChanger
                    .ApplyMangaTitleToUpscaledAsync(
                        chapter,
                        chapter.Manga.PrimaryTitle,
                        chapter.UpscaledFullPath
                    )
                    .ConfigureAwait(false);
                _ = chapterChangedNotifier.Notify(chapter, true);
                cleanupStaging = true;
                return TaskOutcome.Completed();
            }
            finally
            {
                // Preserve manifest.WorkDirectory and staged missing pages on transient failure so
                // CommitRepairTask retries can complete without re-running GPU inference.
                if (cleanupStaging)
                {
                    repairContext.Dispose();
                }
            }
        }
        finally
        {
            if (cleanupStaging)
            {
                stagingStore.DeleteStaging(context.StagingKey);
            }
        }
    }
}
