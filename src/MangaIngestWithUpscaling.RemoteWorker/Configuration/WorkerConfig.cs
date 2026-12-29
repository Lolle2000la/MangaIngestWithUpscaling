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

    /// <summary>Maximum number of concurrent <c>UploadPage</c> streams (clamped by <c>PageStreamClient</c> to <c>[1, UploadBacklogLimit]</c>).</summary>
    public int ConcurrentUploads { get; set; } = 3;

    /// <summary>Optional fixed gRPC streaming chunk size in bytes. When <see langword="null"/> or <c>&lt;= 0</c>, uses adaptive <c>128 KiB–1 MiB</c> sizing starting at <c>256 KiB</c>.</summary>
    public int? ChunkSizeBytes { get; set; }

    /// <summary>When true, allows <c>FetchLoop</c> to claim chapter N+1 while chapter N is still running.</summary>
    public bool EnableCrossChapterPrefetch { get; set; } = true;

    /// <summary>
    ///     When true, sends <c>x-async-finalize: 1</c> on <c>UploadPage</c> so the server runs
    ///     final chapter assembly in the background and frees the worker immediately.
    /// </summary>
    public bool EnableAsyncFinalization { get; set; } = true;

    public string ResolveWorkerId() =>
        string.IsNullOrWhiteSpace(WorkerId) ? Environment.MachineName : WorkerId.Trim();
}
