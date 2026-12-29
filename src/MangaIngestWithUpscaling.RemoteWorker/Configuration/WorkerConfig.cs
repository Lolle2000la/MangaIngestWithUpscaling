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

    /// <summary>
    ///     Seconds of true idle before running idle callbacks (if configured) and stopping the worker.
    ///     <see langword="null"/> or <c>&lt;= 0</c> disables idle shutdown.
    /// </summary>
    public int? IdleShutdownSeconds { get; set; }

    /// <summary>Optional HTTP webhook URL invoked on idle shutdown (supports <c>$VAR</c> / <c>${VAR}</c> expansion).</summary>
    public string? IdleCallbackUrl { get; set; }

    /// <summary>HTTP method used for <see cref="IdleCallbackUrl"/> (default <c>DELETE</c>).</summary>
    public string? IdleCallbackMethod { get; set; } = "DELETE";

    /// <summary>Optional HTTP headers sent with <see cref="IdleCallbackUrl"/> (values support env var expansion).</summary>
    public Dictionary<string, string>? IdleCallbackHeaders { get; set; }

    /// <summary>Optional request body sent with <see cref="IdleCallbackUrl"/> (supports env var expansion).</summary>
    public string? IdleCallbackBody { get; set; }

    /// <summary>Optional shell command executed on idle shutdown via <c>/bin/sh -c</c> (or <c>cmd.exe /c</c> on Windows).</summary>
    public string? IdleCallbackCommand { get; set; }

    /// <summary>When true, the idle shutdown timer only arms after at least one task has been claimed.</summary>
    public bool RequireTaskBeforeIdleShutdown { get; set; }

    /// <summary>
    ///     When true, pauses/resets the idle shutdown timer while the worker is paused by quiet hours.
    ///     Defaults to <see langword="false"/> so rented GPU instances do not stay billed during quiet windows.
    /// </summary>
    public bool PauseIdleTimerDuringQuietHours { get; set; }

    /// <summary>
    ///     When true, pauses/resets the idle shutdown timer while the worker is paused from the server UI.
    ///     Defaults to <see langword="false"/> so rented GPU instances do not stay billed if left paused.
    /// </summary>
    public bool PauseIdleTimerWhenServerPaused { get; set; }

    /// <summary>
    ///     When true, pauses/resets the idle shutdown timer on transient server unavailability or fetch errors.
    ///     Defaults to <see langword="false"/> so rented GPU instances terminate instead of idling on outages.
    /// </summary>
    public bool PauseIdleTimerOnUnavailable { get; set; }

    /// <summary>Per-attempt timeout in seconds for idle callbacks.</summary>
    public int IdleCallbackTimeoutSeconds { get; set; } = 30;

    /// <summary>Maximum number of attempts for each idle callback (HTTP and shell command).</summary>
    public int IdleCallbackRetries { get; set; } = 3;

    public string ResolveWorkerId() =>
        string.IsNullOrWhiteSpace(WorkerId) ? Environment.MachineName : WorkerId.Trim();
}
