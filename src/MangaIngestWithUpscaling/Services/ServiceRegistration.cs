using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.Background;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.ChapterMerging;
using MangaIngestWithUpscaling.Services.Integrations;
using MangaIngestWithUpscaling.Services.LibraryFiltering;
using MangaIngestWithUpscaling.Services.RepairServices;
using MangaIngestWithUpscaling.Services.Upscaling;
using MangaIngestWithUpscaling.Services.Upscaling.LegacyColorRepair;
using MangaIngestWithUpscaling.Shared.Services;
using MangaIngestWithUpscaling.Shared.Services.Upscaling.LegacyColorRepair;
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
        // Per-page upscale metadata: the concrete class is registered directly because the marker
        // sync service shares its internal persistence helper with it; later slices inject the
        // interfaces.
        services.AddScoped<ChapterUpscaleMetadataService>();
        services.AddScoped<IChapterUpscaleMetadataService>(sp =>
            sp.GetRequiredService<ChapterUpscaleMetadataService>()
        );
        services.AddScoped<IChapterUpscaleSyncService, ChapterUpscaleSyncService>();
        services.AddScoped<
            IChapterUpscaleMetadataBackfillService,
            ChapterUpscaleMetadataBackfillService
        >();
        services
            .AddOptions<ChapterUpscaleBackfillOptions>()
            .Validate(
                o => o.BatchSize > 0,
                $"{ChapterUpscaleBackfillOptions.Position}:BatchSize must be positive."
            )
            .ValidateOnStart();
        services.AddHostedService<ChapterUpscaleMetadataBackfillHostedService>();
        services.AddSingleton<IPreprocessedInputCache, PreprocessedInputCache>();
        services.AddScoped<ILibraryRenamingService, LibraryRenamingService>();
        services.AddScoped<IRepairService, RepairService>();
        services.AddScoped<LegacyColorRepairStateService>();
        services.AddScoped<ILegacyColorRepairStateService>(sp =>
            sp.GetRequiredService<LegacyColorRepairStateService>()
        );
        services.AddScoped<ILegacyColorRepairScheduler, LegacyColorRepairScheduler>();
        services.AddScoped<ILegacyColorRoutingRepairService, LegacyColorRoutingRepairService>();
        services.AddScoped<LegacyColorRepairAnalyzer>();
    }
}
