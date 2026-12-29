using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;

namespace MangaIngestWithUpscaling.Services.BackgroundTaskQueue.TaskDescribers;

public interface ITaskDescriber<in T>
    where T : BaseTask
{
    public Task<string> GetTitleAsync(T task);

    public Task<string> GetProgressStatusAsync(T task, ProgressInfo progress) =>
        Task.FromResult(string.Empty);

    /// <summary>
    /// Appends any database entity IDs needed to format <paramref name="task" /> so a caller can
    /// load metadata for many tasks in one batched query.
    /// </summary>
    public void CollectLookupKeys(T task, TaskTitleLookupKeys keys) { }

    /// <summary>
    /// Formats <paramref name="task" /> synchronously from pre-loaded <paramref name="data" />.
    /// Returns <c>null</c> when the describer does not support batched lookup or when a required
    /// key was not loaded in <paramref name="data" />.
    /// </summary>
    public string? TryFormatTitle(T task, TaskTitleLookupData data) => null;
}
