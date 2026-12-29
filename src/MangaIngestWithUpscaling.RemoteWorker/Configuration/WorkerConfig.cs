namespace MangaIngestWithUpscaling.RemoteWorker.Configuration;

public class WorkerConfig
{
    public static string SectionName => "WorkerConfig";

    public string ApiKey { get; set; } = null!;
    public string ApiUrl { get; set; } = null!;

    /// <summary>Optional stable worker identifier (defaults to <see cref="Environment.MachineName" />).</summary>
    public string? WorkerId { get; set; }

    /// <summary>When true, marks this worker as temporary (e.g. rented GPU) so the server disposes its row when removed.</summary>
    public bool IsEphemeral { get; set; }

    public string ResolveWorkerId() =>
        string.IsNullOrWhiteSpace(WorkerId) ? Environment.MachineName : WorkerId.Trim();
}
