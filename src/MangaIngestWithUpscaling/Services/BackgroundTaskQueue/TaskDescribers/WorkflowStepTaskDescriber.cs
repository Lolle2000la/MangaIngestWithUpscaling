using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks.WorkflowSteps;

namespace MangaIngestWithUpscaling.Services.BackgroundTaskQueue.TaskDescribers;

/// <summary>Describer for internal workflow DAG step payloads.</summary>
[RegisterScoped(typeof(WorkflowStepTaskDescriber))]
public sealed class WorkflowStepTaskDescriber : ITaskDescriber<Tasks.BaseTask>
{
    public Task<string> GetTitleAsync(Tasks.BaseTask task) =>
        Task.FromResult(
            task switch
            {
                PrepareRepairTask p when !string.IsNullOrWhiteSpace(p.FriendlyEntryName) =>
                    $"Prepare repair: {p.FriendlyEntryName}",
                PrepareRepairTask p => $"Prepare repair (chapter {p.ChapterId})",
                UpscalePagesTask u when !string.IsNullOrWhiteSpace(u.FriendlyEntryName) =>
                    $"Upscale pages: {u.FriendlyEntryName}",
                UpscalePagesTask u => $"Upscale pages (chapter {u.ChapterId})",
                CommitRepairTask c when !string.IsNullOrWhiteSpace(c.FriendlyEntryName) =>
                    $"Commit repair: {c.FriendlyEntryName}",
                CommitRepairTask c => $"Commit repair (chapter {c.ChapterId})",
                FinalizeUpscaleTask f when !string.IsNullOrWhiteSpace(f.FriendlyEntryName) =>
                    $"Finalize upscale: {f.FriendlyEntryName}",
                FinalizeUpscaleTask f => $"Finalize upscale (chapter {f.ChapterId})",
                _ => task.GetType().Name,
            }
        );
}
