using MangaIngestWithUpscaling.Configuration;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.Upscaling;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace MangaIngestWithUpscaling.Services.Background;

/// <summary>
/// Periodically schedules library-wide grayscale-routing rechecks for libraries that have upscaled
/// chapters without a current stamp: every <see cref="Interval" /> (the first tick lands one
/// interval after startup, like <see cref="PeriodicIntegrityChecker" />), it only enqueues the
/// deduped <see cref="Services.BackgroundTaskQueue.Tasks.GrayscaleRoutingRecheckTask" /> through
/// <see cref="GrayscaleRoutingRecheckScheduler" /> and never does the scan itself.
/// </summary>
/// <remarks>
/// <c>IntegrityChecker:RecheckGrayscaleRouting</c> set to false disables only this periodic
/// scheduling; the manual library action in the UI remains available either way.
/// </remarks>
public class PeriodicGrayscaleRoutingRecheck(
    IServiceScopeFactory serviceScopeFactory,
    IOptions<IntegrityCheckerConfig> options
) : BackgroundService
{
    /// <summary>How often the recheck sweep runs. Internal so tests can pin it.</summary>
    internal static readonly TimeSpan Interval = TimeSpan.FromHours(6);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);

        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await RunOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                // Shutdown: let the host stop this service cleanly.
                throw;
            }
            catch (Exception ex)
            {
                // A failed sweep must never stop the host; log it and let the next tick retry.
                using var scope = serviceScopeFactory.CreateScope();
                ILogger<PeriodicGrayscaleRoutingRecheck> logger =
                    scope.ServiceProvider.GetRequiredService<
                        ILogger<PeriodicGrayscaleRoutingRecheck>
                    >();
                logger.LogError(
                    ex,
                    "Error during the periodic grayscale routing recheck; the next tick will retry."
                );
            }
        }
    }

    /// <summary>
    /// One sweep: for every library with unchecked upscaled chapters, enqueue the deduped recheck
    /// task. A library whose probe or enqueue fails is logged and skipped so one bad library cannot
    /// starve the others; cancellation while stopping propagates.
    /// </summary>
    internal async Task RunOnceAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.RecheckGrayscaleRouting)
        {
            return;
        }

        using var scope = serviceScopeFactory.CreateScope();
        ApplicationDbContext dbContext =
            scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        IGrayscaleRoutingRecheckService recheckService =
            scope.ServiceProvider.GetRequiredService<IGrayscaleRoutingRecheckService>();
        // The queue may legitimately be absent (a host without the task queue registered); the
        // scheduler logs and skips instead of throwing.
        ITaskQueue? taskQueue = scope.ServiceProvider.GetService<ITaskQueue>();
        ILogger<PeriodicGrayscaleRoutingRecheck> logger = scope.ServiceProvider.GetRequiredService<
            ILogger<PeriodicGrayscaleRoutingRecheck>
        >();

        List<Library> libraries = await dbContext
            .Libraries.AsNoTracking()
            .OrderBy(l => l.Id)
            .ToListAsync(stoppingToken);

        foreach (Library library in libraries)
        {
            try
            {
                if (!await recheckService.HasUncheckedChaptersAsync(library.Id, stoppingToken))
                {
                    continue;
                }

                await GrayscaleRoutingRecheckScheduler.TryEnqueueAsync(
                    dbContext,
                    taskQueue,
                    library,
                    logger,
                    stoppingToken
                );
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogError(
                    ex,
                    "Grayscale routing recheck failed for library {LibraryId}; continuing with the next library.",
                    library.Id
                );
            }
        }
    }
}
