using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using Microsoft.Extensions.Localization;

namespace MangaIngestWithUpscaling.Services.BackgroundTaskQueue.TaskDescribers;

[RegisterScoped(typeof(GrayscaleRoutingRecheckTaskDescriber))]
public class GrayscaleRoutingRecheckTaskDescriber(IStringLocalizer<TaskStrings> localizer)
    : ITaskDescriber<BaseTask>
{
    public Task<string> GetTitleAsync(BaseTask task)
    {
        if (task is GrayscaleRoutingRecheckTask t)
        {
            return Task.FromResult(
                localizer["Title_GrayscaleRoutingRecheckTask", t.LibraryName ?? ""].Value
            );
        }
        return Task.FromResult(string.Empty);
    }

    public Task<string> GetProgressStatusAsync(BaseTask task, ProgressInfo progress)
    {
        if (progress.IsIndeterminate)
        {
            return Task.FromResult(
                localizer[
                    "Progress_GrayscaleRoutingRecheckTask_Indeterminate",
                    progress.Current
                ].Value
            );
        }
        return Task.FromResult(
            localizer[
                "Progress_GrayscaleRoutingRecheckTask",
                progress.Current,
                progress.Total
            ].Value
        );
    }
}
