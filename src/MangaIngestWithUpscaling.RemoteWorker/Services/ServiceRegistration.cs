using MangaIngestWithUpscaling.RemoteWorker.Background;
using MangaIngestWithUpscaling.Shared.Services;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace MangaIngestWithUpscaling.RemoteWorker.Services;

public static class ServiceRegistration
{
    public static void RegisterRemoteWorkerServices(this IServiceCollection services)
    {
        services.AddLocalization();
        services.RegisterSharedServices();
        services.AutoRegister();

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<IIdleCallbackRunner, IdleCallbackRunner>();
        services.AddSingleton<IdleShutdownCoordinator>();
        services.AddSingleton<RemoteTaskProcessor>();
        services.AddHostedService(sp => sp.GetRequiredService<RemoteTaskProcessor>());
        services.AddSingleton<PageStreamClient>();
        services.AddSingleton<WorkerRuntimeSettingsState>();
        services.AddSingleton<IEngineIdentityProvider, EngineIdentityProvider>();
        services.AddTransient<ITaskClaimSource, GrpcTaskClaimSource>();
    }
}
