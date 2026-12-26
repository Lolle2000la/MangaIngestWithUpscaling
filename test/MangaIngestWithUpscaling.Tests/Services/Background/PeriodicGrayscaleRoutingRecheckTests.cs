using MangaIngestWithUpscaling.Configuration;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.Background;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.Upscaling;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.Background;

/// <summary>
/// Covers <see cref="PeriodicGrayscaleRoutingRecheck.RunOnceAsync" />: the config gate, the
/// unchecked-chapter probe per library, the deduped single-task enqueue through
/// <see cref="GrayscaleRoutingRecheckScheduler" />, and the per-library failure isolation.
/// </summary>
public class PeriodicGrayscaleRoutingRecheckTests : IAsyncDisposable
{
    private readonly TestDatabase _database;

    public PeriodicGrayscaleRoutingRecheckTests()
    {
        _database = TestDatabaseFactory.Create();
    }

    public async ValueTask DisposeAsync() => await _database.DisposeAsync();

    private ServiceProvider BuildProvider(
        IGrayscaleRoutingRecheckService recheckService,
        ITaskQueue taskQueue,
        bool recheckEnabled
    )
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<ApplicationDbContext>(options => _database.Configure(options));
        services.AddScoped<IGrayscaleRoutingRecheckService>(_ => recheckService);
        services.AddSingleton<ITaskQueue>(taskQueue);
        services.AddSingleton(
            Options.Create(new IntegrityCheckerConfig { RecheckGrayscaleRouting = recheckEnabled })
        );
        services.AddSingleton<ILogger<PeriodicGrayscaleRoutingRecheck>>(
            NullLogger<PeriodicGrayscaleRoutingRecheck>.Instance
        );
        return services.BuildServiceProvider();
    }

    private async Task<int> SeedLibraryAsync(string name, CancellationToken cancellationToken)
    {
        await using ApplicationDbContext db = await _database.CreateContextAsync(cancellationToken);
        Library library = new()
        {
            Name = name,
            NotUpscaledLibraryPath = "/test/not-upscaled",
            UpscaledLibraryPath = "/test/upscaled",
        };
        db.Libraries.Add(library);
        await db.SaveChangesAsync(cancellationToken);
        return library.Id;
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Interval_IsSixHours()
    {
        Assert.Equal(TimeSpan.FromHours(6), PeriodicGrayscaleRoutingRecheck.Interval);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ConfigDefault_EnablesPeriodicRecheck()
    {
        Assert.True(new IntegrityCheckerConfig().RecheckGrayscaleRouting);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunOnceAsync_WhenDisabled_DoesNotProbeOrEnqueue()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await SeedLibraryAsync("Disabled", ct);

        var recheckService = Substitute.For<IGrayscaleRoutingRecheckService>();
        var taskQueue = Substitute.For<ITaskQueue>();
        await using ServiceProvider provider = BuildProvider(recheckService, taskQueue, false);
        PeriodicGrayscaleRoutingRecheck sut = new(
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<IOptions<IntegrityCheckerConfig>>()
        );

        await sut.RunOnceAsync(ct);

        await recheckService
            .DidNotReceive()
            .HasUncheckedChaptersAsync(Arg.Any<int>(), Arg.Any<CancellationToken>());
        await taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<GrayscaleRoutingRecheckTask>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunOnceAsync_WhenUncheckedChaptersExist_EnqueuesOneDedupedTask()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int libraryId = await SeedLibraryAsync("Unchecked", ct);

        var recheckService = Substitute.For<IGrayscaleRoutingRecheckService>();
        recheckService
            .HasUncheckedChaptersAsync(libraryId, Arg.Any<CancellationToken>())
            .Returns(true);
        var taskQueue = Substitute.For<ITaskQueue>();
        await using ServiceProvider provider = BuildProvider(recheckService, taskQueue, true);
        PeriodicGrayscaleRoutingRecheck sut = new(
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<IOptions<IntegrityCheckerConfig>>()
        );

        try
        {
            await sut.RunOnceAsync(ct);

            await taskQueue
                .Received(1)
                .EnqueueAsync(
                    Arg.Is<GrayscaleRoutingRecheckTask>(t =>
                        t.LibraryId == libraryId && t.LibraryName == "Unchecked"
                    )
                );
        }
        finally
        {
            GrayscaleRoutingRecheckScheduler.ForgetLibrary(libraryId);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunOnceAsync_WhenNoUncheckedChapters_DoesNotEnqueue()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int libraryId = await SeedLibraryAsync("Checked", ct);

        var recheckService = Substitute.For<IGrayscaleRoutingRecheckService>();
        var taskQueue = Substitute.For<ITaskQueue>();
        await using ServiceProvider provider = BuildProvider(recheckService, taskQueue, true);
        PeriodicGrayscaleRoutingRecheck sut = new(
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<IOptions<IntegrityCheckerConfig>>()
        );

        await sut.RunOnceAsync(ct);

        await recheckService.Received(1).HasUncheckedChaptersAsync(libraryId, ct);
        await taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<GrayscaleRoutingRecheckTask>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunOnceAsync_WhenRecheckAlreadyPending_Deduplicates()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int libraryId = await SeedLibraryAsync("Pending", ct);

        // A pending recheck row for the same library: the scheduler's persisted deduplication must
        // keep the sweep from stacking a second task even though chapters are still unchecked.
        await using (ApplicationDbContext db = await _database.CreateContextAsync(ct))
        {
            db.PersistedTasks.Add(
                new PersistedTask
                {
                    Data = new GrayscaleRoutingRecheckTask(
                        new Library { Id = libraryId, Name = "Pending" }
                    ),
                    Status = PersistedTaskStatus.Pending,
                    Order = 1,
                }
            );
            await db.SaveChangesAsync(ct);
        }

        var recheckService = Substitute.For<IGrayscaleRoutingRecheckService>();
        recheckService
            .HasUncheckedChaptersAsync(libraryId, Arg.Any<CancellationToken>())
            .Returns(true);
        var taskQueue = Substitute.For<ITaskQueue>();
        await using ServiceProvider provider = BuildProvider(recheckService, taskQueue, true);
        PeriodicGrayscaleRoutingRecheck sut = new(
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<IOptions<IntegrityCheckerConfig>>()
        );

        await sut.RunOnceAsync(ct);

        await taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<GrayscaleRoutingRecheckTask>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunOnceAsync_WithMultipleLibraries_OnlyEnqueuesForUncheckedOne()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int uncheckedId = await SeedLibraryAsync("Unchecked A", ct);
        int checkedId = await SeedLibraryAsync("Checked B", ct);

        var recheckService = Substitute.For<IGrayscaleRoutingRecheckService>();
        recheckService
            .HasUncheckedChaptersAsync(uncheckedId, Arg.Any<CancellationToken>())
            .Returns(true);
        var taskQueue = Substitute.For<ITaskQueue>();
        await using ServiceProvider provider = BuildProvider(recheckService, taskQueue, true);
        PeriodicGrayscaleRoutingRecheck sut = new(
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<IOptions<IntegrityCheckerConfig>>()
        );

        try
        {
            await sut.RunOnceAsync(ct);

            await taskQueue
                .Received(1)
                .EnqueueAsync(Arg.Is<GrayscaleRoutingRecheckTask>(t => t.LibraryId == uncheckedId));
            await taskQueue
                .DidNotReceive()
                .EnqueueAsync(Arg.Is<GrayscaleRoutingRecheckTask>(t => t.LibraryId == checkedId));
        }
        finally
        {
            GrayscaleRoutingRecheckScheduler.ForgetLibrary(uncheckedId);
            GrayscaleRoutingRecheckScheduler.ForgetLibrary(checkedId);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunOnceAsync_WhenOneLibraryFails_OtherLibrariesStillEnqueued()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int failingId = await SeedLibraryAsync("Failing A", ct);
        int healthyId = await SeedLibraryAsync("Healthy B", ct);

        var recheckService = Substitute.For<IGrayscaleRoutingRecheckService>();
        recheckService
            .HasUncheckedChaptersAsync(failingId, Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<bool>(new InvalidOperationException("probe failed")));
        recheckService
            .HasUncheckedChaptersAsync(healthyId, Arg.Any<CancellationToken>())
            .Returns(true);
        var taskQueue = Substitute.For<ITaskQueue>();
        await using ServiceProvider provider = BuildProvider(recheckService, taskQueue, true);
        PeriodicGrayscaleRoutingRecheck sut = new(
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<IOptions<IntegrityCheckerConfig>>()
        );

        try
        {
            // One bad library must not starve the others: the failure is swallowed per library and
            // the sweep continues.
            await sut.RunOnceAsync(ct);

            await taskQueue
                .Received(1)
                .EnqueueAsync(Arg.Is<GrayscaleRoutingRecheckTask>(t => t.LibraryId == healthyId));
        }
        finally
        {
            GrayscaleRoutingRecheckScheduler.ForgetLibrary(failingId);
            GrayscaleRoutingRecheckScheduler.ForgetLibrary(healthyId);
        }
    }
}
