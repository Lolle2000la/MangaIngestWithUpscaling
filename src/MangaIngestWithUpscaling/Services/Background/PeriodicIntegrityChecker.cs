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
    private readonly UnifiedTaskScheduler _taskScheduler;

    public PeriodicIntegrityChecker(
        IServiceScopeFactory serviceScopeFactory,
        UnifiedTaskScheduler taskScheduler
    )
    {
        _serviceScopeFactory = serviceScopeFactory;
        _taskScheduler = taskScheduler;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(3));

        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            using var scope = _serviceScopeFactory.CreateScope();
            var logger = scope.ServiceProvider.GetRequiredService<
                ILogger<PeriodicIntegrityChecker>
            >();

            try
            {
                var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                List<Library> libraries = await dbContext
                    .Libraries.AsNoTracking()
                    .ToListAsync(stoppingToken);
                foreach (Library library in libraries)
                {
                    await _taskScheduler.TryEnqueueDedupAsync(
                        new LibraryIntegrityCheckTask(library),
                        origin: "Periodic",
                        priorityOverride: UnifiedTaskScheduler.PriorityMaintenance,
                        cancellationToken: stoppingToken
                    );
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
