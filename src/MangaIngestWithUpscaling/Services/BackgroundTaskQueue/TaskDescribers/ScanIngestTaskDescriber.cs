using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace MangaIngestWithUpscaling.Services.BackgroundTaskQueue.TaskDescribers;

[RegisterScoped(typeof(ScanIngestTaskDescriber))]
public class ScanIngestTaskDescriber(
    IStringLocalizer<TaskStrings> localizer,
    IDbContextFactory<ApplicationDbContext> dbFactory
) : ITaskDescriber<BaseTask>
{
    public void CollectLookupKeys(BaseTask task, TaskTitleLookupKeys keys)
    {
        if (task is ScanIngestTask t && string.IsNullOrEmpty(t.LibraryName))
        {
            keys.LibraryIds.Add(t.LibraryId);
        }
    }

    public string? TryFormatTitle(BaseTask task, TaskTitleLookupData data)
    {
        if (task is not ScanIngestTask t)
        {
            return string.Empty;
        }

        if (!string.IsNullOrEmpty(t.LibraryName))
        {
            return localizer["Title_ScanIngestTask", t.LibraryName].Value;
        }

        if (!data.HasLibrary(t.LibraryId))
        {
            return null;
        }

        string name =
            data.TryGetLibraryName(t.LibraryId, out string? libraryName) && libraryName is not null
                ? libraryName
                : localizer["Unknown_Library"].Value;
        return localizer["Title_ScanIngestTask", name].Value;
    }

    public async Task<string> GetTitleAsync(BaseTask task)
    {
        if (task is not ScanIngestTask t)
        {
            return string.Empty;
        }

        if (!string.IsNullOrEmpty(t.LibraryName))
        {
            return localizer["Title_ScanIngestTask", t.LibraryName].Value;
        }

        var keys = new TaskTitleLookupKeys();
        keys.LibraryIds.Add(t.LibraryId);
        TaskTitleLookupData data = await TaskTitleBatchLoader.LoadKeysAsync(dbFactory, keys);
        string name =
            data.TryGetLibraryName(t.LibraryId, out string? libraryName) && libraryName is not null
                ? libraryName
                : localizer["Unknown_Library"].Value;
        return localizer["Title_ScanIngestTask", name].Value;
    }

    public Task<string> GetProgressStatusAsync(BaseTask task, ProgressInfo progress)
    {
        if (progress.IsIndeterminate)
        {
            return Task.FromResult(
                localizer["Progress_ScanIngestTask_Indeterminate", progress.Current].Value
            );
        }
        return Task.FromResult(
            localizer["Progress_ScanIngestTask", progress.Current, progress.Total].Value
        );
    }
}
