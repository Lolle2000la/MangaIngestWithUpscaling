namespace MangaIngestWithUpscaling.Services.BackgroundTaskQueue;

/// <summary>
///     Ambient identity of the task whose <c>ProcessAsync</c> is currently executing on this
///     async flow. The lock service uses it to exclude "the task itself" when a retried task
///     re-checks its own resources, so a task never locks itself out.
/// </summary>
public static class TaskExecutionContext
{
    private static readonly AsyncLocal<int?> CurrentTaskIdHolder = new();

    /// <summary>The id of the task being processed on this flow, or <c>null</c> outside one.</summary>
    public static int? CurrentTaskId => CurrentTaskIdHolder.Value;

    /// <summary>
    ///     Runs <paramref name="taskId" /> as the current task for the duration of the returned
    ///     scope. The previous value is restored on disposal, so nested or sequential processing
    ///     on the same flow cannot leak an id.
    /// </summary>
    public static IDisposable Begin(int taskId)
    {
        int? previous = CurrentTaskIdHolder.Value;
        CurrentTaskIdHolder.Value = taskId;
        return new Scope(previous);
    }

    private sealed class Scope(int? previousTaskId) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            CurrentTaskIdHolder.Value = previousTaskId;
        }
    }
}
