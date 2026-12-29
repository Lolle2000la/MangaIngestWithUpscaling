using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling.Spool;

namespace MangaIngestWithUpscaling.Services.Upscaling;

/// <summary>
/// Periodically removes stale page-spool sessions and cached page contexts. Doing this on a timer
/// keeps the per-RPC handlers from paying for a filesystem sweep on every manifest. Also triggers
/// an earlier sweep when admission hits high-water so idle/published attempts cannot deadlock
/// producers below the 100% soft limit.
/// </summary>
public sealed class PageSpoolSweepService(
    PageStreamSpool spool,
    PageContextCache cache,
    ILogger<PageSpoolSweepService> logger,
    SpoolAdmissionController? spoolAdmission = null
) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromHours(1);
    private static readonly TimeSpan PressureCheckInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan HighWaterSweepCooldown = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Retention = TimeSpan.FromHours(24);
    private static readonly TimeSpan TerminalRetention = TimeSpan.FromMinutes(15);

    private readonly TaskCompletionSource _startupSweepCompleted = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );
    private DateTimeOffset _lastSweepUtc = DateTimeOffset.MinValue;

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
            using var timer = new PeriodicTimer(
                spoolAdmission is null ? Interval : PressureCheckInterval
            );
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                DateTimeOffset now = DateTimeOffset.UtcNow;
                TimeSpan elapsed = now - _lastSweepUtc;
                bool highWaterDue =
                    spoolAdmission is not null
                    && elapsed >= HighWaterSweepCooldown
                    && spoolAdmission.GetPressureLevel() == SpoolPressureLevel.HighWater;

                if (elapsed >= Interval || highWaterDue)
                {
                    Sweep();
                }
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
        _lastSweepUtc = DateTimeOffset.UtcNow;
        try
        {
            long softLimit = spool.SoftLimitBytes;
            long? evictAbove = null;
            long? evictTo = null;
            if (spoolAdmission is not null && softLimit > 0)
            {
                // Evict once the spool reaches admission high-water and drop strictly below
                // low-water hysteresis so paused producers actually resume.
                evictAbove = Math.Max(0, (long)(softLimit * spoolAdmission.HighWaterRatio) - 1);
                evictTo = (long)(softLimit * Math.Max(0.1, spoolAdmission.LowWaterRatio - 0.05));
            }

            PageSpoolSweepResult result = spool.SweepStale(
                Retention,
                evictAbove,
                evictTo,
                TerminalRetention
            );
            if (result.DeletedCount > 0)
            {
                logger.LogInformation(
                    "Page spool sweep reclaimed {Count} attempt(s) ({DeletedBytes} bytes); {RemainingBytes} bytes remaining.",
                    result.DeletedCount,
                    result.DeletedBytes,
                    result.RemainingBytes
                );
            }

            cache.Sweep(Retention);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Page spool sweep failed.");
        }
    }
}
