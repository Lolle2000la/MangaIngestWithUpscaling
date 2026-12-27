using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.Background;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.ChapterManagement;
using MangaIngestWithUpscaling.Services.ChapterMerging;
using MangaIngestWithUpscaling.Services.Integrations;
using MangaIngestWithUpscaling.Services.LibraryFiltering;
using MangaIngestWithUpscaling.Services.MetadataHandling;
using MangaIngestWithUpscaling.Services.RepairServices;
using MangaIngestWithUpscaling.Services.Upscaling;
using MangaIngestWithUpscaling.Shared.Services;
using MangaIngestWithUpscaling.Shared.Services.Upscaling.Spool;

namespace MangaIngestWithUpscaling.Services;

public static class ServiceRegistration
{
    public static void RegisterAppServices(this IServiceCollection services)
    {
        services.RegisterSharedServices();
        services.AutoRegister();
        services.AddScoped<CircuitDbContextGate>();

        // AutoRegisterInject only registers directly implemented interfaces, so the class is
        // registered as IChapterPartMergerGuarded while callers inject the base IChapterPartMerger.
        // Forward to the guarded registration so both resolve to the same scoped instance instead
        // of constructing a second ChapterPartMerger.
        services.AddScoped<IChapterPartMerger>(sp =>
            sp.GetRequiredService<IChapterPartMergerGuarded>()
        );

        services.RegisterIntegrations();

        // Resource-lock coordination for background tasks (enqueue/execute conflict checks and
        // active-deletion lookups). Singleton on purpose: the locks describe process-wide queue
        // state, and TaskQueue resolves it from its own scopes.
        services.AddSingleton<ITaskLockService, TaskLockService>();

        // Startup recovery must complete before the queue and processors start replaying tasks:
        // rename-journal recovery reconciles stranded rename tasks against the journals, and
        // deletion-marker recovery finishes deletions whose rows are already gone. Both are
        // registered before the TaskQueue/processor hosted services so they run first.
        services.AddHostedService<MangaRenameStartupRecoveryHostedService>();
        services.AddHostedService<DeletionMarkerStartupRecoveryHostedService>();

        services.AddSingleton<TaskQueue>();
        services.AddSingleton<ITaskQueue>(sp => sp.GetRequiredService<TaskQueue>());
        services.AddHostedService(sp => sp.GetRequiredService<TaskQueue>());
        services.AddSingleton<StandardTaskProcessor>();
        services.AddHostedService(sp => sp.GetRequiredService<StandardTaskProcessor>());
        services.AddSingleton<UpscaleTaskProcessor>();
        services.AddHostedService(sp => sp.GetRequiredService<UpscaleTaskProcessor>());
        services.AddSingleton<DistributedUpscaleTaskProcessor>();
        services.AddHostedService(sp => sp.GetRequiredService<DistributedUpscaleTaskProcessor>());
        services.AddSingleton<PageSpoolStore>();
        services.AddSingleton<PageStreamSpool>();
        services.AddSingleton<IPageSpoolStore>(sp => sp.GetRequiredService<PageStreamSpool>());
        services.AddSingleton<PageContextCache>();
        services.AddHostedService<PageSpoolSweepService>();
        services.AddSingleton<PeriodicIngestWatcher>();
        services.AddHostedService(sp => sp.GetRequiredService<PeriodicIngestWatcher>());
        services.AddSingleton<LibraryIngestWatcher>();
        services.AddHostedService(sp => sp.GetRequiredService<LibraryIngestWatcher>());
        services.AddSingleton<PeriodicIntegrityChecker>();
        services.AddHostedService(sp => sp.GetRequiredService<PeriodicIntegrityChecker>());
        services.AddSingleton<PeriodicTaskReplayer>();
        services.AddHostedService(sp => sp.GetRequiredService<PeriodicTaskReplayer>());
        services.AddSingleton<TaskRegistry>();
        services.AddHostedService(sp => sp.GetRequiredService<TaskRegistry>());
        services.AddScoped<
            IChapterMergeJournalStartupRecovery,
            ChapterMergeJournalStartupRecovery
        >();
        services.AddHostedService<ChapterMergeJournalStartupRecoveryHostedService>();
        services.AddSingleton<IPreprocessedInputCache, PreprocessedInputCache>();
        services.AddScoped<ILibraryRenamingService, LibraryRenamingService>();
        services.AddScoped<IRepairService, RepairService>();
    }
}
