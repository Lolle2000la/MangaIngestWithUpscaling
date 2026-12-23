using MangaIngestWithUpscaling.RemoteWorker.Background;
using MangaIngestWithUpscaling.RemoteWorker.Services;
using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Services.Inference;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using NSubstitute;

namespace MangaIngestWithUpscaling.RemoteWorker.Tests.Services;

public class ServiceRegistrationTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public void RegisterRemoteWorkerServices_ShouldRegisterHostedServices()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddLogging();

        // Act
        services.RegisterRemoteWorkerServices();

        // Assert
        var hostedServiceDescriptors = services
            .Where(s => s.ServiceType == typeof(IHostedService))
            .ToList();

        Assert.NotEmpty(hostedServiceDescriptors);

        // Should have at least one hosted service registered as singleton
        Assert.Contains(hostedServiceDescriptors, d => d.Lifetime == ServiceLifetime.Singleton);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void RegisterRemoteWorkerServices_ShouldCallRegisterSharedServices()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddLogging();

        // Act
        services.RegisterRemoteWorkerServices();

        // Assert
        // Verify that shared services were registered by checking for a known shared service
        List<ServiceDescriptor> descriptors = services
            .Where(s =>
                s.ServiceType.Namespace?.StartsWith("MangaIngestWithUpscaling.Shared") == true
            )
            .ToList();

        // Should have registered several services from the Shared assembly
        Assert.NotEmpty(descriptors);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void RegisterRemoteWorkerServices_ShouldNotThrow()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddLogging();

        // Act & Assert
        var exception = Record.Exception(() => services.RegisterRemoteWorkerServices());
        Assert.Null(exception);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void RegisterRemoteWorkerServices_ShouldRegisterServices()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddLogging();

        // Act
        services.RegisterRemoteWorkerServices();

        // Assert
        // Should have registered services
        Assert.NotEmpty(services);

        // Should include services from both RemoteWorker and Shared assemblies
        var serviceTypes = services.Select(s => s.ServiceType).ToList();
        Assert.Contains(serviceTypes, t => t == typeof(IHostedService));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void RegisterRemoteWorkerServices_ShouldInjectTheSessionFactoryIntoPageStreamClient()
    {
        // PageStreamClient's optional IOnnxSessionFactory must still be resolved by DI when the
        // worker registers it: production gets the real factory (resolved backend/precision).
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOptions();
        services.Configure<UpscalerConfig>(_ => { });
        services.RegisterRemoteWorkerServices();

        var factory = Substitute.For<IOnnxSessionFactory>();
        services.RemoveAll<IOnnxSessionFactory>();
        services.AddSingleton(factory);

        using ServiceProvider provider = services.BuildServiceProvider();

        var client = provider.GetRequiredService<PageStreamClient>();

        Assert.Same(factory, client.SessionFactory);
        Assert.NotNull(provider.GetRequiredService<IOnnxSessionFactory>());
    }
}
