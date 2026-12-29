using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Data.Abstractions;

namespace MangaIngestWithUpscaling.Data.BackgroundTaskQueue;

/// <summary>
/// Persisted per-worker scheduling and runtime configuration overrides managed from the server UI.
/// </summary>
public class WorkerSettings : IHasCreatedAt, IHasModifiedAt
{
    public int Id { get; set; }
    public string WorkerId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public bool IsEphemeral { get; set; }
    public bool IsPaused { get; set; }
    public bool ManualJobsBypassQuietHours { get; set; }
    public string? QuietHoursJson { get; set; }
    public string? DisabledCapabilitiesJson { get; set; }
    public int? PageLookahead { get; set; }
    public bool? PageGrouping { get; set; }
    public int? TileSize { get; set; }
    public double? VramUtilizationFraction { get; set; }
    public bool? UseFp16 { get; set; }
    public int? MaxCachedSessions { get; set; }
    public AvifEncoder? AvifEncoder { get; set; }
    public AvifGpuChroma? AvifGpuChroma { get; set; }
    public DateTime? LastSeenUtc { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime ModifiedAt { get; set; } = DateTime.UtcNow;
}
