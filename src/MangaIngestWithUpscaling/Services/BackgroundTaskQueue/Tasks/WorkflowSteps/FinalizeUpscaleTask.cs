using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling;
using MangaIngestWithUpscaling.Services.Upscaling;

namespace MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks.WorkflowSteps;

/// <summary>
///     DAG Step 2 of an upscale workflow (<c>io.local</c>, <c>LocalOnly</c>,
///     <c>SpoolRole.Consumer</c>): verifies staged output, completes post-publish cleanup, and
///     releases job staging so the GPU worker is free as soon as inference finishes.
/// </summary>
public sealed class FinalizeUpscaleTask : BaseTask, IChapterTask
{
    public FinalizeUpscaleTask() { }

    public FinalizeUpscaleTask(int chapterId, int upscalerProfileId, string friendlyEntryName = "")
    {
        ChapterId = chapterId;
        UpscalerProfileId = upscalerProfileId;
        FriendlyEntryName = friendlyEntryName;
    }

    public int ChapterId { get; set; }
    public int UpscalerProfileId { get; set; }
    public string FriendlyEntryName { get; set; } = string.Empty;
    public override int RetryFor { get; set; } = 1;

    public override IReadOnlyCollection<TaskResourceKey> GetResourceKeys() =>
        ChapterId > 0 ? [TaskResourceKey.Chapter(ChapterId)] : [];
}

public sealed class FinalizeUpscaleHandler(
    ILocalChapterUpscaleExecutor upscaleExecutor,
    JobStagingStore stagingStore
) : ITaskHandler<FinalizeUpscaleTask>
{
    public async Task<TaskOutcome> ExecuteAsync(
        FinalizeUpscaleTask payload,
        TaskExecutionScope context,
        CancellationToken cancellationToken
    )
    {
        if (string.IsNullOrWhiteSpace(context.StagingKey))
        {
            return TaskOutcome.Skipped("No staging key attached to finalize step.");
        }

        DurableUpscaleStage? stage = await stagingStore
            .TryReadUpscaleStageAsync(context.StagingKey, cancellationToken)
            .ConfigureAwait(false);
        if (stage is not null && !string.IsNullOrWhiteSpace(stage.StagedArchivePath))
        {
            await upscaleExecutor
                .PublishStagedOutputAsync(stage, cancellationToken)
                .ConfigureAwait(false);
        }

        stagingStore.DeleteStaging(context.StagingKey);
        return TaskOutcome.Completed();
    }
}
