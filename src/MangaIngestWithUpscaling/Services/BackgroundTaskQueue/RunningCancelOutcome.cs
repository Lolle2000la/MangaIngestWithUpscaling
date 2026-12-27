namespace MangaIngestWithUpscaling.Services.BackgroundTaskQueue;

/// <summary>
///     Outcome of requesting cancellation of a task that is currently running.
/// </summary>
public enum RunningCancelOutcome
{
    /// <summary>The running task accepted the cancel request.</summary>
    Requested = 1,

    /// <summary>No row with that id exists.</summary>
    NotFound = 2,

    /// <summary>The row exists but is not Processing.</summary>
    NotProcessing = 3,

    /// <summary>
    ///     The task type, live progress gate, or current processor state refuses running
    ///     cancellation.
    /// </summary>
    NotCancellable = 4,
}
