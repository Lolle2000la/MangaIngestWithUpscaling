using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.Upscaling;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.BackgroundTaskQueue.Tasks;

/// <summary>
/// Covers <see cref="GrayscaleRoutingRecheckTask.ProcessAsync" />: the library load by id, the
/// localized failure when the library vanished, the single recheck-service call with a progress
/// reporter, and the deliberate propagation of service errors to the task retry machinery.
/// </summary>
public class GrayscaleRoutingRecheckTaskTests : IAsyncDisposable
{
    private readonly TestDatabase _database;

    public GrayscaleRoutingRecheckTaskTests()
    {
        _database = TestDatabaseFactory.Create();
    }

    public async ValueTask DisposeAsync() => await _database.DisposeAsync();

    private ServiceProvider BuildProvider(IGrayscaleRoutingRecheckService recheckService)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<ApplicationDbContext>(options => _database.Configure(options));
        services.AddSingleton(recheckService);
        services.AddSingleton<IStringLocalizer<GrayscaleRoutingRecheckTask>, TestLocalizer>();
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
    public async Task ProcessAsync_WithExistingLibrary_CallsRecheckOnceWithLibraryAndProgress()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int libraryId = await SeedLibraryAsync("Recheck Library", ct);

        Library? capturedLibrary = null;
        IProgress<GrayscaleRoutingRecheckProgress>? capturedProgress = null;
        var recheckService = Substitute.For<IGrayscaleRoutingRecheckService>();
        recheckService
            .RecheckLibraryAsync(
                Arg.Any<Library>(),
                Arg.Any<IProgress<GrayscaleRoutingRecheckProgress>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(callInfo =>
            {
                capturedLibrary = callInfo.Arg<Library>();
                capturedProgress = callInfo.Arg<IProgress<GrayscaleRoutingRecheckProgress>>();
                return Task.CompletedTask;
            });

        await using ServiceProvider provider = BuildProvider(recheckService);
        GrayscaleRoutingRecheckTask task = new(
            new Library { Id = libraryId, Name = "Recheck Library" }
        );
        await task.ProcessAsync(provider, ct);

        // The task carries the library identity and the service received exactly that library plus
        // a non-null progress reporter for the queue's progress display.
        Assert.Equal(libraryId, task.LibraryId);
        Assert.Equal("Recheck Library", task.LibraryName);
        Assert.NotNull(capturedLibrary);
        Assert.Equal(libraryId, capturedLibrary.Id);
        Assert.NotNull(capturedProgress);
        await recheckService
            .Received(1)
            .RecheckLibraryAsync(
                Arg.Is<Library>(l => l.Id == libraryId),
                Arg.Any<IProgress<GrayscaleRoutingRecheckProgress>>(),
                ct
            );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ProcessAsync_WhenLibraryMissing_ThrowsLocalizedError()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        // No library is seeded, but the schema must exist so the task's query runs against an
        // empty table instead of failing on a missing database.
        await using (ApplicationDbContext schema = await _database.CreateContextAsync(ct)) { }

        var recheckService = Substitute.For<IGrayscaleRoutingRecheckService>();
        await using ServiceProvider provider = BuildProvider(recheckService);

        GrayscaleRoutingRecheckTask task = new() { LibraryId = 987654, LibraryName = "Gone" };
        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () =>
                task.ProcessAsync(provider, ct)
        );

        Assert.Contains("Error_LibraryNotFound", exception.Message);
        Assert.Contains("987654", exception.Message);
        await recheckService
            .DidNotReceive()
            .RecheckLibraryAsync(
                Arg.Any<Library>(),
                Arg.Any<IProgress<GrayscaleRoutingRecheckProgress>?>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ProcessAsync_WhenServiceThrows_PropagatesForTaskRetry()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int libraryId = await SeedLibraryAsync("Failing Library", ct);

        var recheckService = Substitute.For<IGrayscaleRoutingRecheckService>();
        recheckService
            .RecheckLibraryAsync(
                Arg.Any<Library>(),
                Arg.Any<IProgress<GrayscaleRoutingRecheckProgress>?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(_ =>
                Task.FromException(new InvalidOperationException("database unavailable"))
            );

        await using ServiceProvider provider = BuildProvider(recheckService);
        GrayscaleRoutingRecheckTask task = new GrayscaleRoutingRecheckTask(
            new Library { Id = libraryId, Name = "Failing Library" }
        );

        // The task must not swallow service failures: the queue's retry budget owns them.
        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () =>
                task.ProcessAsync(provider, ct)
        );
        Assert.Equal("database unavailable", exception.Message);
        Assert.Equal(1, task.RetryFor);
    }

    /// <summary>
    /// Deterministic stand-in for the resx-backed localizer: returns the key (with its formatted
    /// arguments appended) so tests can pin the key/value the task localized.
    /// </summary>
    private sealed class TestLocalizer : IStringLocalizer<GrayscaleRoutingRecheckTask>
    {
        public LocalizedString this[string name] => new(name, name);

        public LocalizedString this[string name, params object[] arguments] =>
            new(name, $"{name}: {string.Join(", ", arguments)}");

        public IEnumerable<LocalizedString> GetAllStrings(bool includeParentCultures) => [];
    }
}
