using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks.WorkflowSteps;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace MangaIngestWithUpscaling.Services.BackgroundTaskQueue.TaskDescribers;

/// <summary>Describer for internal workflow DAG step payloads.</summary>
[RegisterScoped(typeof(WorkflowStepTaskDescriber))]
public sealed class WorkflowStepTaskDescriber(
    IStringLocalizer<TaskStrings> localizer,
    IDbContextFactory<ApplicationDbContext> dbFactory
) : ITaskDescriber<Tasks.BaseTask>
{
    public void CollectLookupKeys(Tasks.BaseTask task, TaskTitleLookupKeys keys)
    {
        if (TryExtractStepInfo(task) is { } step)
        {
            keys.ChapterIds.Add(step.ChapterId);
        }
    }

    public string? TryFormatTitle(Tasks.BaseTask task, TaskTitleLookupData data)
    {
        if (TryExtractStepInfo(task) is not { } step)
        {
            return task.GetType().Name;
        }

        if (!data.HasChapter(step.ChapterId))
        {
            return null;
        }

        return FormatStepTitle(step, data);
    }

    public async Task<string> GetTitleAsync(Tasks.BaseTask task)
    {
        if (TryExtractStepInfo(task) is not { } step)
        {
            return task.GetType().Name;
        }

        var keys = new TaskTitleLookupKeys();
        keys.ChapterIds.Add(step.ChapterId);
        TaskTitleLookupData data = await TaskTitleBatchLoader.LoadKeysAsync(dbFactory, keys);
        return FormatStepTitle(step, data);
    }

    private string FormatStepTitle(StepInfo step, TaskTitleLookupData data)
    {
        if (
            data.TryGetChapter(step.ChapterId, out ChapterTitleInfo? chapter) && chapter is not null
        )
        {
            string targetLabel = string.IsNullOrWhiteSpace(chapter.MangaTitle)
                ? chapter.FileName
                : localizer["Title_ChapterOfManga", chapter.FileName, chapter.MangaTitle].Value;
            return localizer[step.TitleKey, targetLabel].Value;
        }

        if (!string.IsNullOrWhiteSpace(step.FriendlyEntryName))
        {
            return localizer[step.TitleKey, step.FriendlyEntryName].Value;
        }

        return localizer[step.FallbackKey, step.ChapterId].Value;
    }

    private static StepInfo? TryExtractStepInfo(Tasks.BaseTask task) =>
        task switch
        {
            PrepareRepairTask p => new StepInfo(
                p.ChapterId,
                p.FriendlyEntryName,
                "Title_PrepareRepairTask",
                "Title_PrepareRepairTask_Chapter"
            ),
            UpscalePagesTask u => new StepInfo(
                u.ChapterId,
                u.FriendlyEntryName,
                "Title_UpscalePagesTask",
                "Title_UpscalePagesTask_Chapter"
            ),
            CommitRepairTask c => new StepInfo(
                c.ChapterId,
                c.FriendlyEntryName,
                "Title_CommitRepairTask",
                "Title_CommitRepairTask_Chapter"
            ),
            FinalizeUpscaleTask f => new StepInfo(
                f.ChapterId,
                f.FriendlyEntryName,
                "Title_FinalizeUpscaleTask",
                "Title_FinalizeUpscaleTask_Chapter"
            ),
            _ => null,
        };

    private readonly record struct StepInfo(
        int ChapterId,
        string FriendlyEntryName,
        string TitleKey,
        string FallbackKey
    );
}
