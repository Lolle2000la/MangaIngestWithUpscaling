using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling;
using MangaIngestWithUpscaling.Services.RepairServices;
using MangaIngestWithUpscaling.Services.Upscaling;

namespace MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks.WorkflowSteps;

/// <summary>
///     DAG Step for ML page upscaling (<c>ml.upscale</c>, <c>RemoteAllowed</c>). Writes its stage
///     descriptor into job staging so <see cref="FinalizeUpscaleTask" /> or
///     <see cref="CommitRepairTask" /> runs independently on <c>server-local</c> without holding
///     the GPU slot.
/// </summary>
public sealed class UpscalePagesTask : BaseTask, IChapterTask
{
    public UpscalePagesTask() { }

    public UpscalePagesTask(
        int chapterId,
        int upscalerProfileId,
        bool isRepair = false,
        bool updateIfProfileNew = false,
        string friendlyEntryName = ""
    )
    {
        ChapterId = chapterId;
        UpscalerProfileId = upscalerProfileId;
        IsRepair = isRepair;
        UpdateIfProfileNew = updateIfProfileNew;
        FriendlyEntryName = friendlyEntryName;
    }

    public int ChapterId { get; set; }
    public int UpscalerProfileId { get; set; }
    public bool IsRepair { get; set; }
    public bool UpdateIfProfileNew { get; set; }
    public string FriendlyEntryName { get; set; } = string.Empty;
    public override int RetryFor { get; set; } = 3;

    public override IReadOnlyCollection<TaskResourceKey> GetResourceKeys() =>
        ChapterId > 0 ? [TaskResourceKey.Chapter(ChapterId)] : [];
}

public sealed class UpscalePagesHandler(
    ILocalChapterUpscaleExecutor upscaleExecutor,
    ILocalChapterRepairExecutor repairExecutor,
    JobStagingStore stagingStore
) : ITaskHandler<UpscalePagesTask>
{
    public async Task<TaskOutcome> ExecuteAsync(
        UpscalePagesTask payload,
        TaskExecutionScope context,
        CancellationToken cancellationToken
    )
    {
        if (payload.IsRepair)
        {
            if (!string.IsNullOrWhiteSpace(context.StagingKey))
            {
                DurableRepairManifest? manifest = await stagingStore
                    .TryReadRepairManifestAsync(context.StagingKey, cancellationToken)
                    .ConfigureAwait(false);
                if (manifest is null)
                {
                    return TaskOutcome.Skipped(
                        "No durable repair manifest found for repair upscale step."
                    );
                }

                await repairExecutor
                    .ExecuteMissingPagesToStageAsync(manifest, payload.Progress, cancellationToken)
                    .ConfigureAwait(false);
                return TaskOutcome.Completed();
            }

            await repairExecutor
                .ExecuteAsync(
                    new LocalChapterRepairRequest(
                        payload.ChapterId,
                        payload.UpscalerProfileId,
                        payload.FriendlyEntryName
                    ),
                    payload.Progress,
                    cancellationToken
                )
                .ConfigureAwait(false);
            return TaskOutcome.Completed();
        }

        var request = new LocalChapterUpscaleRequest(
            payload.ChapterId,
            payload.UpscalerProfileId,
            payload.UpdateIfProfileNew,
            payload.FriendlyEntryName
        );

        if (!string.IsNullOrWhiteSpace(context.StagingKey))
        {
            DurableUpscaleStage? stage = await upscaleExecutor
                .ExecuteInferenceToStageAsync(request, payload.Progress, cancellationToken)
                .ConfigureAwait(false);
            await stagingStore
                .WriteUpscaleStageAsync(
                    context.StagingKey,
                    stage
                        ?? new DurableUpscaleStage(
                            ChapterId: payload.ChapterId,
                            UpscalerProfileId: payload.UpscalerProfileId,
                            UpdateIfProfileNew: payload.UpdateIfProfileNew,
                            StagedArchivePath: null,
                            SourceFingerprint: null,
                            EngineIdentity: null,
                            CreatedAtUtc: DateTime.UtcNow
                        ),
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
        else
        {
            await upscaleExecutor
                .ExecuteAsync(request, payload.Progress, cancellationToken)
                .ConfigureAwait(false);
        }

        return TaskOutcome.Completed();
    }
}
