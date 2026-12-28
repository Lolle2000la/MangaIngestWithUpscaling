using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling;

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

public sealed class UpscalePagesHandler(IServiceProvider services, JobStagingStore stagingStore)
    : ITaskHandler<UpscalePagesTask>
{
    public async Task<TaskOutcome> ExecuteAsync(
        UpscalePagesTask payload,
        TaskExecutionScope context,
        CancellationToken cancellationToken
    )
    {
        if (payload.IsRepair)
        {
            var repair = new RepairUpscaleTask
            {
                ChapterId = payload.ChapterId,
                UpscalerProfileId = payload.UpscalerProfileId,
                FriendlyEntryName = payload.FriendlyEntryName,
                RetryFor = payload.RetryFor,
            };
            await repair.ProcessAsync(services, cancellationToken).ConfigureAwait(false);
            return TaskOutcome.Completed();
        }

        var upscale = new UpscaleTask
        {
            ChapterId = payload.ChapterId,
            UpscalerProfileId = payload.UpscalerProfileId,
            UpdateIfProfileNew = payload.UpdateIfProfileNew,
            FriendlyEntryName = payload.FriendlyEntryName,
            RetryFor = payload.RetryFor,
        };
        await upscale.ProcessAsync(services, cancellationToken).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(context.StagingKey))
        {
            await stagingStore
                .WriteUpscaleStageAsync(
                    context.StagingKey,
                    new DurableUpscaleStage(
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

        return TaskOutcome.Completed();
    }
}
