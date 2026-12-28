using AutoRegisterInject;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.LibraryIntegrity;
using Microsoft.EntityFrameworkCore;

namespace MangaIngestWithUpscaling.Services.Background;

public class PeriodicIntegrityChecker : BackgroundService
{
    private readonly IServiceScopeFactory _serviceScopeFactory;

    public PeriodicIntegrityChecker(IServiceScopeFactory serviceScopeFactory) =>
        _serviceScopeFactory = serviceScopeFactory;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(3));

        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            using var scope = _serviceScopeFactory.CreateScope();
            var logger = scope.ServiceProvider.GetRequiredService<
                ILogger<PeriodicIntegrityChecker>
            >();

            var scheduler = scope.ServiceProvider.GetService<UnifiedTaskScheduler>();
            try
            {
                if (scheduler is not null)
                {
                    var dbContext =
                        scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                    List<Library> libraries = await dbContext
                        .Libraries.AsNoTracking()
                        .ToListAsync(stoppingToken);
                    foreach (Library library in libraries)
                    {
                        await scheduler.TryEnqueueDedupAsync(
                            new LibraryIntegrityCheckTask(library),
                            origin: "Periodic",
                            priorityOverride: UnifiedTaskScheduler.PriorityMaintenance,
                            cancellationToken: stoppingToken
                        );
                    }
                }
                else
                {
                    // Ensure the library integrity. This will at this point primarily check for missing files.
                    var libraryIntegrityChecker =
                        scope.ServiceProvider.GetRequiredService<ILibraryIntegrityChecker>();
                    await libraryIntegrityChecker.CheckIntegrity(stoppingToken);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error checking library integrity");
            }
        }
    }
}
