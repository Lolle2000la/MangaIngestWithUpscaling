using System.Collections.Concurrent;
using System.Data.Common;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.ImageFiltering;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.BackgroundTaskQueue.Tasks;

/// <summary>
/// Thread-safety regression tests for <see cref="ApplyImageFiltersTask" />: fresh originals loaders
/// run on worker threads and must either use a factory-created per-call context or serialize on the
/// task's scoped context, and worker cancellation must propagate instead of being swallowed as a
/// chapter error.
/// </summary>
public class ApplyImageFiltersTaskParallelTests : IAsyncDisposable
{
    private readonly TestDatabase _database;
    private readonly string _tempRoot;

    public ApplyImageFiltersTaskParallelTests()
    {
        _database = TestDatabaseFactory.Create();
        _tempRoot = Directory.CreateTempSubdirectory("apply-filters-parallel-").FullName;
    }

    public async ValueTask DisposeAsync()
    {
        await _database.DisposeAsync();
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WithFactory_LoadsConcurrentOriginalsOnFreshFactoryContexts()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        SeededLibrary seeded = await SeedLibraryAsync("factory", chapterCount: 2);
        var factory = new CountingDbContextFactory(_database);
        var results = new ConcurrentBag<OriginalArchiveIndex>();
        IImageFilterService filterService = CreateConcurrentLoaderFilterService(results);
        await using ServiceProvider provider = BuildProvider(
            filterService,
            dbContextFactory: factory
        );

        var task = new ApplyImageFiltersTask
        {
            LibraryId = seeded.LibraryId,
            LibraryName = "factory",
        };
        await task.ProcessAsync(provider, ct).WaitAsync(TimeSpan.FromSeconds(30), ct);

        // +1 for the read-only projected ChapterPages perceptual-hash load before the parallel loop.
        Assert.Equal(1 + 2 * ConcurrentLoaderCallsPerChapter, factory.CreatedCount);
        Assert.Equal(2 * ConcurrentLoaderCallsPerChapter, results.Count);
        Assert.All(results, index => Assert.True(index.IsComplete));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WithoutFactory_SerializesScopedContextLoaderCalls()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        SeededLibrary seeded = await SeedLibraryAsync("fallback", chapterCount: 2);
        var results = new ConcurrentBag<OriginalArchiveIndex>();
        IImageFilterService filterService = CreateConcurrentLoaderFilterService(results);
        var interceptor = new ConcurrencyObservingInterceptor();
        await using ServiceProvider provider = BuildProvider(
            filterService,
            commandInterceptor: interceptor
        );

        var task = new ApplyImageFiltersTask
        {
            LibraryId = seeded.LibraryId,
            LibraryName = "fallback",
        };
        await task.ProcessAsync(provider, ct).WaitAsync(TimeSpan.FromSeconds(30), ct);

        // Four parallel loader calls per chapter would overlap on the scoped context without the
        // per-task gate. The gate keeps the maximum observed concurrency at one.
        Assert.Equal(1, interceptor.MaxConcurrentReaders);
        Assert.Equal(2 * ConcurrentLoaderCallsPerChapter, results.Count);
        Assert.All(results, index => Assert.True(index.IsComplete));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenFilterServiceCancelsToken_PropagatesCancellation()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        SeededLibrary seeded = await SeedLibraryAsync("cancel", chapterCount: 1);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var filterService = Substitute.For<IImageFilterService>();
        filterService
            .ApplyFiltersToChapterAsync(
                Arg.Any<string>(),
                Arg.Any<string?>(),
                Arg.Any<IEnumerable<FilteredImage>>(),
                Arg.Any<ImageFilterLibraryMutationScope>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(_ =>
            {
                cts.Cancel();
                return Task.FromException<ImageFilterResult>(
                    new OperationCanceledException(cts.Token)
                );
            });
        var logger = new CapturingLogger<ApplyImageFiltersTask>();
        await using ServiceProvider provider = BuildProvider(filterService, taskLogger: logger);

        var task = new ApplyImageFiltersTask
        {
            LibraryId = seeded.LibraryId,
            LibraryName = "cancel",
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            task.ProcessAsync(provider, cts.Token)
        );
        Assert.DoesNotContain(logger.Entries, entry =>
            entry.Level == LogLevel.Error
            && entry.Message.Contains("Error processing chapter", StringComparison.Ordinal)
        );
    }

    private const int ConcurrentLoaderCallsPerChapter = 4;

    private static IImageFilterService CreateConcurrentLoaderFilterService(
        ConcurrentBag<OriginalArchiveIndex> results
    )
    {
        var filterService = Substitute.For<IImageFilterService>();
        filterService
            .ApplyFiltersToChapterAsync(
                Arg.Any<string>(),
                Arg.Any<string?>(),
                Arg.Any<IEnumerable<FilteredImage>>(),
                Arg.Any<ImageFilterLibraryMutationScope>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ci =>
                LoadConcurrentlyAsync(
                    ci.Arg<ImageFilterLibraryMutationScope>(),
                    ci.Arg<CancellationToken>(),
                    results
                )
            );
        return filterService;
    }

    private static async Task<ImageFilterResult> LoadConcurrentlyAsync(
        ImageFilterLibraryMutationScope scope,
        CancellationToken cancellationToken,
        ConcurrentBag<OriginalArchiveIndex> results
    )
    {
        FreshOriginalArchiveIndexLoader loader = scope.FreshOriginalsLoader
            ?? throw new InvalidOperationException("the scope has no fresh originals loader");
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<OriginalArchiveIndex>[] tasks = Enumerable
            .Range(0, ConcurrentLoaderCallsPerChapter)
            .Select(_ =>
                Task.Run(
                    async () =>
                    {
                        await start.Task.WaitAsync(cancellationToken);
                        return await loader(cancellationToken);
                    },
                    cancellationToken
                )
            )
            .ToArray();
        start.SetResult();
        OriginalArchiveIndex[] indexes = await Task.WhenAll(tasks);
        foreach (OriginalArchiveIndex index in indexes)
        {
            results.Add(index);
        }

        return new ImageFilterResult();
    }

    private ServiceProvider BuildProvider(
        IImageFilterService imageFilterService,
        IDbContextFactory<ApplicationDbContext>? dbContextFactory = null,
        DbCommandInterceptor? commandInterceptor = null,
        ILogger<ApplyImageFiltersTask>? taskLogger = null
    )
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<ApplicationDbContext>(options =>
        {
            _database.Configure(options);
            if (commandInterceptor is not null)
            {
                options.AddInterceptors(commandInterceptor);
            }
        });
        if (dbContextFactory is not null)
        {
            services.AddSingleton(dbContextFactory);
        }

        services.AddSingleton(imageFilterService);
        if (taskLogger is not null)
        {
            services.AddSingleton(taskLogger);
        }

        return services.BuildServiceProvider();
    }

    private async Task<SeededLibrary> SeedLibraryAsync(string name, int chapterCount)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string libraryRoot = Path.Combine(_tempRoot, name, "library");
        Directory.CreateDirectory(libraryRoot);
        await using ApplicationDbContext db = _database.CreateContext();
        var library = new Library { Name = name, NotUpscaledLibraryPath = libraryRoot };
        var filter = new FilteredImage
        {
            Library = library,
            OriginalFileName = "blocked.jpg",
            ContentHash = "blocked-hash",
            PerceptualHash = 0xCAFEUL,
        };
        library.FilteredImages.Add(filter);
        var manga = new Manga { PrimaryTitle = $"{name} Series", Library = library };
        library.MangaSeries.Add(manga);
        db.Libraries.Add(library);
        await db.SaveChangesAsync(ct);

        for (int i = 1; i <= chapterCount; i++)
        {
            string relativePath = Path.Combine("Series", $"Chapter {i}.cbz");
            string fullPath = Path.Combine(libraryRoot, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            await File.WriteAllBytesAsync(fullPath, [0x01, 0x02, 0x03], ct);
            var chapter = new Chapter
            {
                FileName = $"Chapter {i}.cbz",
                RelativePath = relativePath,
                Manga = manga,
                MangaId = manga.Id,
            };
            db.Chapters.Add(chapter);
            await db.SaveChangesAsync(ct);
            db.ChapterPages.Add(
                new MangaIngestWithUpscaling.Data.LibraryManagement.ChapterPage
                {
                    ChapterId = chapter.Id,
                    PageIndex = 0,
                    EntryName = "blocked.jpg",
                    ContentHash = filter.ContentHash,
                    PerceptualHash = filter.PerceptualHash,
                }
            );
        }

        await db.SaveChangesAsync(ct);
        return new SeededLibrary(library.Id);
    }

    private sealed record SeededLibrary(int LibraryId);

    private sealed class CountingDbContextFactory(TestDatabase database)
        : IDbContextFactory<ApplicationDbContext>
    {
        private int _created;

        public int CreatedCount => Volatile.Read(ref _created);

        public ApplicationDbContext CreateDbContext()
        {
            Interlocked.Increment(ref _created);
            return new ApplicationDbContext(database.CreateOptions());
        }

        public Task<ApplicationDbContext> CreateDbContextAsync(
            CancellationToken cancellationToken = default
        ) => Task.FromResult(CreateDbContext());
    }

    private sealed class ConcurrencyObservingInterceptor : DbCommandInterceptor
    {
        private int _active;
        private int _max;

        public int MaxConcurrentReaders => Volatile.Read(ref _max);

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            DbDataReader result,
            CancellationToken cancellationToken = default
        )
        {
            int active = Interlocked.Increment(ref _active);
            UpdateMax(active);
            try
            {
                await Task.Delay(25, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                Interlocked.Decrement(ref _active);
            }

            return result;
        }

        private void UpdateMax(int active)
        {
            int current = Volatile.Read(ref _max);
            while (active > current)
            {
                int previous = Interlocked.CompareExchange(ref _max, active, current);
                if (previous == current)
                {
                    return;
                }

                current = previous;
            }
        }
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        private readonly object _sync = new();
        private readonly List<(LogLevel Level, string Message)> _entries = [];

        public IReadOnlyList<(LogLevel Level, string Message)> Entries
        {
            get
            {
                lock (_sync)
                {
                    return _entries.ToList();
                }
            }
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            lock (_sync)
            {
                _entries.Add((logLevel, formatter(state, exception)));
            }
        }
    }
}
