namespace MangaIngestWithUpscaling.Services.Upscaling;

/// <summary>
/// Periodically removes stale page-spool sessions and cached page contexts. Doing this on a timer
/// keeps the per-RPC handlers from paying for a filesystem sweep on every manifest.
/// </summary>
public sealed class PageSpoolSweepService(
    PageStreamSpool spool,
    PageContextCache cache,
    ILogger<PageSpoolSweepService> logger
) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromHours(1);
    private static readonly TimeSpan Retention = TimeSpan.FromHours(24);

    private readonly TaskCompletionSource _startupSweepCompleted = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );

    /// <summary>
    ///     Completes once the startup sweep has finished, so tests can await the sweep's
    ///     completion deterministically instead of polling for its effect.
    /// </summary>
    internal Task StartupSweepCompleted => _startupSweepCompleted.Task;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Yield before sweeping so the sweep is not part of startup: the first await is what the host
        // waits on while starting, and a large spool tree must not delay the application coming up. The
        // sweep then runs on the continuation, well before the timer's first tick an hour later.
        await Task.Yield();

        // Sweep once at startup so attempts left by a previous process are interrupted and stale
        // ones reclaimed promptly, not an hour later. The completion signal is set even if the
        // sweep throws unexpectedly, so a waiter can never hang on it.
        try
        {
            Sweep();
        }
        finally
        {
            _startupSweepCompleted.TrySetResult();
        }

        try
        {
            using var timer = new PeriodicTimer(Interval);
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                Sweep();
            }
        }
        catch (OperationCanceledException)
        { /* shutting down */
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);

        // Graceful shutdown: mark every open attempt Interrupted and release its locks so the next
        // process can adopt the committed pages. No spool directory is deleted — the attempt stays
        // on disk for the next startup's sweep (stale TTL) or a soft-limit LRU eviction, and a
        // chapter that resumes within the retention window still finds its pages.
        try
        {
            spool.ShutdownGracefully();
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Failed to interrupt page spool attempts on shutdown.");
        }
    }

    private void Sweep()
    {
        try
        {
            spool.SweepStale(Retention);
            cache.Sweep(Retention);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Page spool sweep failed.");
        }
    }
}
