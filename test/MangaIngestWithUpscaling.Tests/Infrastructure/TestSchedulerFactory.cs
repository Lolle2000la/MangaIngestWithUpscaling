using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks.WorkflowSteps;
using MangaIngestWithUpscaling.Services.ChapterManagement;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Infrastructure;

/// <summary>
///     Shared factory for constructing a real or substituted <see cref="UnifiedTaskScheduler" />
///     in unit and integration tests without repeating catalog/handler/spool wiring.
/// </summary>
internal static class TestSchedulerFactory
{
    public static UnifiedTaskScheduler Create(IServiceScopeFactory scopeFactory)
    {
        var admission = new SpoolAdmissionController(() => 0L, () => long.MaxValue);
        var catalog = new TaskDefinitionCatalog();
        var handlers = new TaskHandlerRegistry();
        return new UnifiedTaskScheduler(
            scopeFactory,
            catalog,
            handlers,
            admission,
            NullLogger<UnifiedTaskScheduler>.Instance
        );
    }

    public static UnifiedTaskScheduler Create(IServiceProvider provider)
    {
        var admission = new SpoolAdmissionController(() => 0L, () => long.MaxValue);
        var catalog = new TaskDefinitionCatalog();
        var handlers = new TaskHandlerRegistry();
        return new UnifiedTaskScheduler(
            provider.GetRequiredService<IServiceScopeFactory>(),
            catalog,
            handlers,
            admission,
            NullLogger<UnifiedTaskScheduler>.Instance,
            provider.GetService<ITaskLockService>(),
            provider.GetService<IDeletionMarkerManager>()
        );
    }

    public static UnifiedTaskScheduler CreateSubstitute()
    {
        var admission = new SpoolAdmissionController(() => 0L, () => long.MaxValue);
        var catalog = new TaskDefinitionCatalog();
        var handlers = new TaskHandlerRegistry();
        return Substitute.For<UnifiedTaskScheduler>(
            Substitute.For<IServiceScopeFactory>(),
            catalog,
            handlers,
            admission,
            NullLogger<UnifiedTaskScheduler>.Instance,
            null,
            null,
            null
        );
    }

    public static IServiceCollection AddTestUnifiedTaskScheduler(this IServiceCollection services)
    {
        services.AddSingleton<TaskDefinitionCatalog>();
        services.AddSingleton<TaskHandlerRegistry>();
        services.AddSingleton(_ => new SpoolAdmissionController(() => 0L, () => long.MaxValue));
        services.AddSingleton<UnifiedTaskScheduler>();
        return services;
    }
}
