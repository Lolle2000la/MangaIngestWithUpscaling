using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks.WorkflowSteps;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace MangaIngestWithUpscaling.Services.BackgroundTaskQueue.TaskDescribers;

/// <summary>Describer for internal workflow DAG step payloads.</summary>
[RegisterScoped(typeof(WorkflowStepTaskDescriber))]
public sealed class WorkflowStepTaskDescriber(
    IStringLocalizer<TaskStrings> localizer,
    IDbContextFactory<ApplicationDbContext> dbFactory,
    ChapterTitleCache? titleCache = null
) : ITaskDescriber<Tasks.BaseTask>
{
    public async Task<string> GetTitleAsync(Tasks.BaseTask task)
    {
        (int ChapterId, string FriendlyEntryName, string TitleKey, string FallbackKey)? info =
            task switch
            {
                PrepareRepairTask p => (
                    p.ChapterId,
                    p.FriendlyEntryName,
                    "Title_PrepareRepairTask",
                    "Title_PrepareRepairTask_Chapter"
                ),
                UpscalePagesTask u => (
                    u.ChapterId,
                    u.FriendlyEntryName,
                    "Title_UpscalePagesTask",
                    "Title_UpscalePagesTask_Chapter"
                ),
                CommitRepairTask c => (
                    c.ChapterId,
                    c.FriendlyEntryName,
                    "Title_CommitRepairTask",
                    "Title_CommitRepairTask_Chapter"
                ),
                FinalizeUpscaleTask f => (
                    f.ChapterId,
                    f.FriendlyEntryName,
                    "Title_FinalizeUpscaleTask",
                    "Title_FinalizeUpscaleTask_Chapter"
                ),
                _ => null,
            };

        if (info is not { } step)
        {
            return task.GetType().Name;
        }

        string? targetLabel = await ResolveChapterLabelAsync(step.ChapterId);
        if (!string.IsNullOrWhiteSpace(targetLabel))
        {
            return localizer[step.TitleKey, targetLabel].Value;
        }

        if (!string.IsNullOrWhiteSpace(step.FriendlyEntryName))
        {
            return localizer[step.TitleKey, step.FriendlyEntryName].Value;
        }

        return localizer[step.FallbackKey, step.ChapterId].Value;
    }

    private async Task<string?> ResolveChapterLabelAsync(int chapterId)
    {
        ChapterTitleEntry? chapter;
        if (titleCache is not null)
        {
            chapter = await titleCache.GetOrLoadAsync(chapterId, dbFactory);
        }
        else
        {
            await using var db = await dbFactory.CreateDbContextAsync();
            var row = await db
                .Chapters.AsNoTracking()
                .Where(c => c.Id == chapterId)
                .Select(c => new { c.FileName, MangaTitle = c.Manga.PrimaryTitle })
                .FirstOrDefaultAsync();
            chapter = row is null ? null : new ChapterTitleEntry(row.FileName, row.MangaTitle);
        }

        if (chapter is null)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(chapter.MangaTitle))
        {
            return chapter.FileName;
        }

        return localizer["Title_ChapterOfManga", chapter.FileName, chapter.MangaTitle].Value;
    }
}
