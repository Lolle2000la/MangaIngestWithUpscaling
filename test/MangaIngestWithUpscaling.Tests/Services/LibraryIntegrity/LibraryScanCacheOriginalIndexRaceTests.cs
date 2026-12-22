using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.LibraryIntegrity;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace MangaIngestWithUpscaling.Tests.Services.LibraryIntegrity;

public class LibraryScanCacheOriginalIndexRaceTests : IAsyncDisposable
{
    private readonly TestDatabase _database = TestDatabaseFactory.Create();
    private readonly string _temp = Directory
        .CreateTempSubdirectory("scan-cache-original-race-")
        .FullName;

    public async ValueTask DisposeAsync()
    {
        await _database.DisposeAsync();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task PreloadedCachedSourcePath_MutationAfterGraphAcquisition_NeverReturnsOldTitlesAsCurrent()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (string notRoot, string upscaledRoot, int mangaId) = await SeedLibraryAsync(
            ct,
            "Old Title"
        );
        string oldCanonical = Path.Combine(notRoot, "Old Title", "Ch1.cbz");
        string newCanonical = Path.Combine(notRoot, "New Title", "Ch1.cbz");

        await using ApplicationDbContext ctx = await _database.CreateContextAsync(ct);
        Library library = await ctx.Libraries.SingleAsync(ct);
        await using var scanCache = new LibraryScanCache(new IntegrityCounters());

        OriginalArchiveIndex initial = await LibraryScanCache.GetOriginalArchiveIndexAsync(
            ctx,
            library,
            ct,
            scanCache
        );
        Assert.True(initial.IsComplete);
        Assert.Contains(initial.Entries, entry => entry.Path == oldCanonical);
        Assert.DoesNotContain(initial.Entries, entry => entry.Path == newCanonical);

        // Force the next call through the loader while leaving the cached library graph in place.
        scanCache.OriginalIndexes[library.Id].Invalidate();

        int hookCalls = 0;
        scanCache.AfterGraphAcquiredBeforeIndexBuild = async () =>
        {
            if (Interlocked.Increment(ref hookCalls) != 1)
            {
                return;
            }

            await using ApplicationDbContext writer = await _database.CreateContextAsync(ct);
            Manga manga = await writer.MangaSeries.SingleAsync(m => m.Id == mangaId, ct);
            manga.PrimaryTitle = "New Title";
            await writer.SaveChangesAsync(ct);
            LibraryMutationCoordinator.Publish(LibraryRootSet.Create([notRoot, upscaledRoot]));
        };

        OriginalArchiveIndex result = await LibraryScanCache.GetOriginalArchiveIndexAsync(
            ctx,
            library,
            ct,
            scanCache
        );

        Assert.Equal(1, hookCalls);
        Assert.True(result.IsComplete);
        Assert.False(result.IsStale);
        Assert.Null(result.MutationStamp.GetCurrentRefusal(out _));
        Assert.Contains(result.Entries, entry => entry.Path == newCanonical);

        // The cache publishes the refreshed index, and subsequent loads serve the same current
        // new-title index instead of old titles as fresh.
        OriginalArchiveIndex subsequent = await LibraryScanCache.GetOriginalArchiveIndexAsync(
            ctx,
            library,
            ct,
            scanCache
        );
        Assert.Same(result, subsequent);
        Assert.Contains(subsequent.Entries, entry => entry.Path == newCanonical);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DirectLoaderPath_MutationDuringLoad_RetriesAndReturnsCurrentNewTitles()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (string notRoot, string upscaledRoot, int mangaId) = await SeedLibraryAsync(
            ct,
            "Old Title"
        );
        string newCanonical = Path.Combine(notRoot, "New Title", "Ch1.cbz");

        await using ApplicationDbContext ctx = await _database.CreateContextAsync(ct);
        Library library = await ctx.Libraries.SingleAsync(ct);
        await using var scanCache = new LibraryScanCache(new IntegrityCounters());

        // Populate the cached graph, then advance the version so the source cache is stale and the
        // loader takes the direct (no preloaded graph) path.
        await scanCache.GetLibraryGraphAsync(ctx, library, ct);
        LibraryMutationCoordinator.Publish(LibraryRootSet.Create([notRoot, upscaledRoot]));

        int mutations = 0;
        OriginalArchiveIndex.SetAfterMutationStampCapturedHookForTests(ctx, () =>
        {
            if (Interlocked.Exchange(ref mutations, 1) != 0)
            {
                return;
            }

            using ApplicationDbContext writer = _database.CreateContext();
            Manga manga = writer.MangaSeries.Single(m => m.Id == mangaId);
            manga.PrimaryTitle = "New Title";
            writer.SaveChanges();
            LibraryMutationCoordinator.Publish(LibraryRootSet.Create([notRoot, upscaledRoot]));
        });
        try
        {
            OriginalArchiveIndex result = await LibraryScanCache.GetOriginalArchiveIndexAsync(
                ctx,
                library,
                ct,
                scanCache
            );

            Assert.Equal(1, mutations);
            Assert.True(result.IsComplete);
            Assert.False(result.IsStale);
            Assert.Null(result.MutationStamp.GetCurrentRefusal(out _));
            Assert.Contains(result.Entries, entry => entry.Path == newCanonical);
            Assert.Same(
                result,
                await LibraryScanCache.GetOriginalArchiveIndexAsync(ctx, library, ct, scanCache)
            );
        }
        finally
        {
            OriginalArchiveIndex.SetAfterMutationStampCapturedHookForTests(ctx, null);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task EpochView_MutationAfterGraphAcquisition_ReturnsCurrentNewTitleIndex()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (string notRoot, string upscaledRoot, int mangaId) = await SeedLibraryAsync(
            ct,
            "Old Title"
        );
        string newCanonical = Path.Combine(notRoot, "New Title", "Ch1.cbz");

        await using ApplicationDbContext ctx = await _database.CreateContextAsync(ct);
        Library library = await ctx.Libraries.SingleAsync(ct);
        await using var scanCache = new LibraryScanCache(new IntegrityCounters());

        int hookCalls = 0;
        scanCache.AfterGraphAcquiredBeforeIndexBuild = async () =>
        {
            if (Interlocked.Increment(ref hookCalls) != 1)
            {
                return;
            }

            await using ApplicationDbContext writer = await _database.CreateContextAsync(ct);
            Manga manga = await writer.MangaSeries.SingleAsync(m => m.Id == mangaId, ct);
            manga.PrimaryTitle = "New Title";
            await writer.SaveChangesAsync(ct);
            LibraryMutationCoordinator.Publish(LibraryRootSet.Create([notRoot, upscaledRoot]));
        };

        LibraryMutationBatch batch = await LibraryArchiveMutationGate.AcquireBatchAsync(
            [notRoot, upscaledRoot],
            ct
        );
        try
        {
            (OriginalArchiveIndex? epochIndex, LibraryScanCache.LibraryMutationCommitEpoch? epoch) =
                await scanCache.AcquireEpochUnderHeldBatchAsync(
                    ctx,
                    library,
                    new IntegrityCounters(),
                    ct
                );

            Assert.NotNull(epochIndex);
            Assert.NotNull(epoch);
            Assert.Equal(1, hookCalls);
            Assert.True(epochIndex!.IsComplete);
            Assert.False(epochIndex.IsStale);
            Assert.Null(epochIndex.MutationStamp.GetCurrentRefusal(out _));
            Assert.Contains(epochIndex.Entries, entry => entry.Path == newCanonical);
        }
        finally
        {
            batch.Dispose();
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CachedOriginalArchiveIndex_MutationVersionAdvanceDuringLoad_RetriesWithSourceRefresh()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string root = Path.Combine(_temp, "cached-retry");
        Directory.CreateDirectory(root);
        string[] roots = [root];
        var cached = new CachedOriginalArchiveIndex();
        int loads = 0;
        bool secondSawRefresh = false;

        OriginalArchiveIndex result = await cached.GetAsync(
            (_, refresh) =>
            {
                int call = Interlocked.Increment(ref loads);
                if (call == 1)
                {
                    Assert.False(refresh);
                    OriginalArchiveIndex oldIndex = OriginalArchiveIndex.FromEntries(
                        [new OriginalArchiveEntry(1, Path.Combine(root, "Old", "Ch1.cbz"))],
                        libraryRoots: roots
                    );
                    LibraryArchiveMutationGate.MarkLibraryMutated(roots);
                    return Task.FromResult(oldIndex);
                }

                secondSawRefresh = refresh;
                return Task.FromResult(
                    OriginalArchiveIndex.FromEntries(
                        [new OriginalArchiveEntry(1, Path.Combine(root, "New", "Ch1.cbz"))],
                        libraryRoots: roots
                    )
                );
            },
            ct
        );

        Assert.Equal(2, loads);
        Assert.True(secondSawRefresh);
        Assert.False(result.IsStale);
        Assert.Null(result.MutationStamp.GetCurrentRefusal(out _));
        Assert.Contains(result.Entries, entry =>
            entry.Path == Path.Combine(root, "New", "Ch1.cbz")
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CachedOriginalArchiveIndex_ContinuousMutationAdvance_FailsClosedAfterBoundedAttempts()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string root = Path.Combine(_temp, "cached-bounded");
        Directory.CreateDirectory(root);
        string[] roots = [root];
        var cached = new CachedOriginalArchiveIndex();
        int loads = 0;

        OriginalArchiveIndex result = await cached.GetAsync(
            (_, _) =>
            {
                int call = Interlocked.Increment(ref loads);
                OriginalArchiveIndex index = OriginalArchiveIndex.FromEntries(
                    [new OriginalArchiveEntry(call, Path.Combine(root, $"Ch{call}.cbz"))],
                    libraryRoots: roots
                );
                LibraryArchiveMutationGate.MarkLibraryMutated(roots);
                return Task.FromResult(index);
            },
            ct
        );

        Assert.Equal(3, loads);
        Assert.True(result.IsStale);
    }

    private async Task<(string NotRoot, string UpscaledRoot, int MangaId)> SeedLibraryAsync(
        CancellationToken ct,
        string title
    )
    {
        string notRoot = Path.Combine(_temp, $"not-{Guid.NewGuid():N}");
        string upscaledRoot = Path.Combine(_temp, $"up-{Guid.NewGuid():N}");
        Directory.CreateDirectory(notRoot);
        Directory.CreateDirectory(upscaledRoot);
        string sourceDir = Path.Combine(notRoot, "Old Title");
        Directory.CreateDirectory(sourceDir);
        await File.WriteAllTextAsync(Path.Combine(sourceDir, "Ch1.cbz"), "bytes", ct);

        await using ApplicationDbContext seed = await _database.CreateContextAsync(ct);
        var library = new Library
        {
            Name = "Race Library",
            NotUpscaledLibraryPath = notRoot,
            UpscaledLibraryPath = upscaledRoot,
        };
        var manga = new Manga { PrimaryTitle = title, Library = library };
        var chapter = new Chapter
        {
            FileName = "Ch1.cbz",
            RelativePath = Path.Combine("Old Title", "Ch1.cbz"),
            Manga = manga,
            IsUpscaled = false,
        };
        manga.Chapters.Add(chapter);
        library.MangaSeries.Add(manga);
        seed.Libraries.Add(library);
        await seed.SaveChangesAsync(ct);
        return (notRoot, upscaledRoot, manga.Id);
    }
}
