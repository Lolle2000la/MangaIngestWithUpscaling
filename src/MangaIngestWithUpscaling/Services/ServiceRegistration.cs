using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.Background;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks.WorkflowSteps;
using MangaIngestWithUpscaling.Services.ChapterManagement;
using MangaIngestWithUpscaling.Services.ChapterMerging;
using MangaIngestWithUpscaling.Services.Integrations;
using MangaIngestWithUpscaling.Services.LibraryFiltering;
using MangaIngestWithUpscaling.Services.MetadataHandling;
using MangaIngestWithUpscaling.Services.RepairServices;
using MangaIngestWithUpscaling.Services.Upscaling;
using MangaIngestWithUpscaling.Shared.Services;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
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

        // In-memory deletion markers: one singleton instance registered under both its read and
        // write interfaces. Manga markers are derived from active persisted DeleteMangaTask rows
        // and seeded in Program right after the startup migrations; they live in this process
        // only (single-process assumption), so no DB marker table or query is involved.
        services.AddSingleton<DeletionMarkerService>();
        services.AddSingleton<IDeletionMarkerManager>(sp =>
            sp.GetRequiredService<DeletionMarkerService>()
        );
        services.AddSingleton<IDeletionMarkerQuery>(sp =>
            sp.GetRequiredService<DeletionMarkerService>()
        );
        services.AddSingleton<IDeletionMarkerSeeder, DeletionMarkerSeeder>();

        // Resource-lock coordination for background tasks (enqueue/execute conflict checks and
        // active-deletion lookups). Singleton on purpose: the locks describe process-wide queue
        // state, and TaskQueue resolves it from its own scopes.
        services.AddSingleton<ITaskLockService, TaskLockService>();

        // Startup recovery must complete before the queue and processors start replaying tasks:
        // the rename-journal recovery reconciles stranded rename tasks against the journals. It
        // is registered before the TaskQueue/processor hosted services so it runs first.
        // Deletion markers are not recovered here: they are seeded in Program right after the
        // migrations, derived from the persisted active DeleteMangaTask rows.
        services.AddHostedService<MangaRenameStartupRecoveryHostedService>();

        services.AddSingleton<PageSpoolStore>();
        services.AddSingleton<PageStreamSpool>();
        services.AddSingleton<IPageSpoolStore>(sp => sp.GetRequiredService<PageStreamSpool>());
        services.AddSingleton<PageContextCache>();
        services.AddHostedService<PageSpoolSweepService>();

        // Unified task scheduler: capability/locality routing, normalized live entity locks,
        // weighted processor groups with reserved drain headroom, DAG dependencies, and
        // job-pinned spool admission control.
        services.AddSingleton<TaskDefinitionCatalog>();
        services.AddSingleton<JobStagingStore>();
        services.AddSingleton<IPageWorkTransport, InProcessPageWorkTransport>();
        services.AddSingleton(_ =>
        {
            var registry = new TaskHandlerRegistry();
            registry.Register<PrepareRepairTask, PrepareRepairHandler>();
            registry.Register<UpscalePagesTask, UpscalePagesHandler>();
            registry.Register<CommitRepairTask, CommitRepairHandler>();
            registry.Register<FinalizeUpscaleTask, FinalizeUpscaleHandler>();
            registry.Register<DetectSplitCandidatesTask, DetectSplitCandidatesHandler>();
            return registry;
        });
        services.AddSingleton(sp =>
        {
            PageStreamSpool spool = sp.GetRequiredService<PageStreamSpool>();
            var admission = new SpoolAdmissionController(
                () => spool.ApproxTotalBytes,
                () => spool.SoftLimitBytes
            );
            spool.SetPinnedKeyPredicate(admission.IsTaskKeyPinned);
            return admission;
        });
        services.AddSingleton<WorkerSettingsService>();
        services.AddSingleton<UnifiedTaskScheduler>();
        services.AddHostedService<LocalWorkerHost>();
        services.AddHostedService<JobCleanupService>();

        services.AddSingleton<TaskQueue>();
        services.AddSingleton<ITaskQueue>(sp => sp.GetRequiredService<TaskQueue>());
        services.AddSingleton<DistributedUpscaleTaskProcessor>();
        services.AddHostedService(sp => sp.GetRequiredService<DistributedUpscaleTaskProcessor>());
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
        services.AddScoped<IUpscaleModelFileLookup, UpscaleModelFileLookupService>();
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
        services.AddSingleton<IOriginalArchiveIndexCache, OriginalArchiveIndexCache>();
        services.AddSingleton<IPreprocessedInputCache, PreprocessedInputCache>();
        services.AddScoped<ILibraryRenamingService, LibraryRenamingService>();
        services.AddScoped<IRepairService, RepairService>();
        services.AddScoped<ILocalChapterUpscaleExecutor, LocalChapterUpscaleExecutor>();
        services.AddScoped<ILocalChapterRepairExecutor, LocalChapterRepairExecutor>();
    }
}
