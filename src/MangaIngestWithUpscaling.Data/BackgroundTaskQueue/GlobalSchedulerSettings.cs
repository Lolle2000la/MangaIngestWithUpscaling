using MangaIngestWithUpscaling.Shared.Data.Abstractions;

namespace MangaIngestWithUpscaling.Data.BackgroundTaskQueue;

/// <summary>
/// Singleton row (<c>Id = 1</c>) holding global scheduler switches.
/// </summary>
public class GlobalSchedulerSettings : IHasModifiedAt
{
    public int Id { get; set; } = 1;
    public bool PauseAllMlWorkers { get; set; }
    public bool ManualJobsBypassQuietHours { get; set; }
    public DateTime ModifiedAt { get; set; } = DateTime.UtcNow;
}
