using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks.WorkflowSteps;
using Microsoft.Extensions.Localization;

namespace MangaIngestWithUpscaling.Services.BackgroundTaskQueue.TaskDescribers;

/// <summary>Describer for internal workflow DAG step payloads.</summary>
[RegisterScoped(typeof(WorkflowStepTaskDescriber))]
public sealed class WorkflowStepTaskDescriber(IStringLocalizer<TaskStrings> localizer)
    : ITaskDescriber<Tasks.BaseTask>
{
    public Task<string> GetTitleAsync(Tasks.BaseTask task) =>
        Task.FromResult(
            task switch
            {
                PrepareRepairTask p when !string.IsNullOrWhiteSpace(p.FriendlyEntryName) =>
                    localizer["Title_PrepareRepairTask", p.FriendlyEntryName].Value,
                PrepareRepairTask p => localizer[
                    "Title_PrepareRepairTask_Chapter",
                    p.ChapterId
                ].Value,
                UpscalePagesTask u when !string.IsNullOrWhiteSpace(u.FriendlyEntryName) =>
                    localizer["Title_UpscalePagesTask", u.FriendlyEntryName].Value,
                UpscalePagesTask u => localizer[
                    "Title_UpscalePagesTask_Chapter",
                    u.ChapterId
                ].Value,
                CommitRepairTask c when !string.IsNullOrWhiteSpace(c.FriendlyEntryName) =>
                    localizer["Title_CommitRepairTask", c.FriendlyEntryName].Value,
                CommitRepairTask c => localizer[
                    "Title_CommitRepairTask_Chapter",
                    c.ChapterId
                ].Value,
                FinalizeUpscaleTask f when !string.IsNullOrWhiteSpace(f.FriendlyEntryName) =>
                    localizer["Title_FinalizeUpscaleTask", f.FriendlyEntryName].Value,
                FinalizeUpscaleTask f => localizer[
                    "Title_FinalizeUpscaleTask_Chapter",
                    f.ChapterId
                ].Value,
                _ => task.GetType().Name,
            }
        );
}
