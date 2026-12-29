using System.Data.Common;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;

namespace MangaIngestWithUpscaling.Tests.Helpers;

/// <summary>
///     Verifies the generation-split fast path (P0 + P1 + P2): non-original mutations do not
///     invalidate <see cref="OriginalArchiveIndex" /> snapshots, <see cref="OriginalArchiveIndexCache" />
///     serves O(1) isolated clones with zero DB queries on cache hits while reloading after
///     original-path mutations or root-set changes, and preflight/publish with
///     <see cref="LibraryMutationScope.NonOriginalOnly" /> avoids reloading the index.
/// </summary>
public sealed class OriginalArchiveIndexCacheAndScopeTests : IDisposable
{
    private readonly string _tempRoot = Directory
        .CreateTempSubdirectory("original-archive-index-cache-tests-")
        .FullName;

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    private sealed class QueryCountingInterceptor : DbCommandInterceptor
    {
        private int _readerCount;

        public int ReaderCount => Volatile.Read(ref _readerCount);

        public void Reset() => Interlocked.Exchange(ref _readerCount, 0);

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            Interlocked.Increment(ref _readerCount);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private (string NotRoot, string UpRoot) CreateRoots(string name)
    {
        string notRoot = Path.Combine(_tempRoot, $"{name}-not");
        string upRoot = Path.Combine(_tempRoot, $"{name}-up");
        Directory.CreateDirectory(notRoot);
        Directory.CreateDirectory(upRoot);
        return (notRoot, upRoot);
    }

    private static (ApplicationDbContext Context, QueryCountingInterceptor Counter) CreateDb()
    {
        var counter = new QueryCountingInterceptor();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite("Data Source=:memory:")
            .AddInterceptors(counter)
            .Options;
        var context = new ApplicationDbContext(options);
        context.Database.OpenConnection();
        context.Database.EnsureCreated();
        return (context, counter);
    }

    private static async Task<(Library Library, Chapter Chapter)> SeedAsync(
        ApplicationDbContext db,
        string notRoot,
        string upRoot
    )
    {
        var library = new Library
        {
            Name = "FastPathLib",
            NotUpscaledLibraryPath = notRoot,
            UpscaledLibraryPath = upRoot,
        };
        var manga = new Manga { PrimaryTitle = "Series A", Library = library };
        var chapter = new Chapter
        {
            Manga = manga,
            FileName = "Ch001.cbz",
            RelativePath = Path.Combine("Series A", "Ch001.cbz"),
        };
        db.Libraries.Add(library);
        db.MangaSeries.Add(manga);
        db.Chapters.Add(chapter);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        string originalPath = Path.Combine(notRoot, chapter.RelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
        await File.WriteAllBytesAsync(
            originalPath,
            [0x50, 0x4B, 0x05, 0x06],
            TestContext.Current.CancellationToken
        );
        return (library, chapter);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void OriginalArchiveIndex_NonOriginalOnlyBatchStaysValid_OriginalAndMixedInvalidate()
    {
        (string notRoot, string upRoot) = CreateRoots("index-scope");
        OriginalArchiveIndex snapshot = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(1, Path.Combine(notRoot, "Series", "Ch1.cbz"))],
            libraryRoots: [notRoot, upRoot]
        );

        using (
            LibraryMutationBatch nonOriginal = LibraryArchiveMutationGate.AcquireBatch([
                notRoot,
                upRoot,
            ])
        )
        {
            nonOriginal.MarkNonOriginalMutationStarting();
        }

        Assert.Null(snapshot.GetMutationStaleReason());
        Assert.False(snapshot.IsStale);

        // Mixed batch (NonOriginalOnly + OriginalArchivePaths) must still invalidate the index.
        using (
            LibraryMutationBatch mixed = LibraryArchiveMutationGate.AcquireBatch([notRoot, upRoot])
        )
        {
            mixed.MarkNonOriginalMutationStarting();
            mixed.MarkMutationStarting();
        }

        Assert.Equal(
            LibraryMutationStamp.StaleLibraryMutationReason,
            snapshot.GetMutationStaleReason()
        );
        Assert.True(snapshot.IsStale);

        // Default MarkMutationStarting also invalidates a fresh snapshot.
        OriginalArchiveIndex fresh = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(1, Path.Combine(notRoot, "Series", "Ch1.cbz"))],
            libraryRoots: [notRoot, upRoot]
        );
        using (
            LibraryMutationBatch original = LibraryArchiveMutationGate.AcquireBatch([
                notRoot,
                upRoot,
            ])
        )
        {
            original.MarkMutationStarting();
        }

        Assert.Equal(
            LibraryMutationStamp.StaleLibraryMutationReason,
            fresh.GetMutationStaleReason()
        );
        Assert.True(fresh.IsStale);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Cache_ReusesCloneWithZeroDbQueries_AndReloadsOnOriginalMutationOrRootChange()
    {
        (string notRoot, string upRoot) = CreateRoots("cache");
        (string _, string otherUpRoot) = CreateRoots("cache-other");
        (ApplicationDbContext db, QueryCountingInterceptor counter) = CreateDb();
        await using (db)
        {
            (Library library, _) = await SeedAsync(db, notRoot, upRoot);
            var cache = new OriginalArchiveIndexCache();

            counter.Reset();
            OriginalArchiveIndex first = await cache.GetOrLoadAsync(
                db,
                library,
                TestContext.Current.CancellationToken
            );
            int initialQueries = counter.ReaderCount;
            Assert.True(initialQueries > 0);
            Assert.True(first.IsComplete);

            // Second call is a cache hit: zero DB queries, isolated O(1) sharing copy.
            counter.Reset();
            OriginalArchiveIndex second = await cache.GetOrLoadAsync(
                db,
                library,
                TestContext.Current.CancellationToken
            );
            Assert.Equal(0, counter.ReaderCount);
            Assert.NotSame(first, second);
            Assert.True(second.SharesIndexStorageWith(first));

            // Invalidating a handed-out clone must not poison the cached entry.
            second.Invalidate();
            counter.Reset();
            OriginalArchiveIndex third = await cache.GetOrLoadAsync(
                db,
                library,
                TestContext.Current.CancellationToken
            );
            Assert.Equal(0, counter.ReaderCount);
            Assert.False(third.IsStale);
            Assert.True(third.SharesIndexStorageWith(first));

            // A NonOriginalOnly mutation keeps the cached snapshot valid (zero DB queries).
            using (
                LibraryMutationBatch nonOriginal = LibraryArchiveMutationGate.AcquireBatch([
                    notRoot,
                    upRoot,
                ])
            )
            {
                nonOriginal.MarkNonOriginalMutationStarting();
            }

            counter.Reset();
            OriginalArchiveIndex afterNonOriginal = await cache.GetOrLoadAsync(
                db,
                library,
                TestContext.Current.CancellationToken
            );
            Assert.Equal(0, counter.ReaderCount);
            Assert.True(afterNonOriginal.SharesIndexStorageWith(first));

            // An OriginalArchivePaths mutation invalidates the cache and triggers a fresh DB load.
            using (
                LibraryMutationBatch original = LibraryArchiveMutationGate.AcquireBatch([
                    notRoot,
                    upRoot,
                ])
            )
            {
                original.MarkMutationStarting();
            }

            counter.Reset();
            OriginalArchiveIndex afterOriginal = await cache.GetOrLoadAsync(
                db,
                library,
                TestContext.Current.CancellationToken
            );
            Assert.True(counter.ReaderCount > 0);
            Assert.False(afterOriginal.SharesIndexStorageWith(first));

            // A root-set change immediately misses and reloads.
            var editedLibrary = new Library
            {
                Id = library.Id,
                Name = library.Name,
                NotUpscaledLibraryPath = notRoot,
                UpscaledLibraryPath = otherUpRoot,
            };
            counter.Reset();
            OriginalArchiveIndex afterRootChange = await cache.GetOrLoadAsync(
                db,
                editedLibrary,
                TestContext.Current.CancellationToken
            );
            Assert.True(counter.ReaderCount > 0);
            Assert.False(afterRootChange.SharesIndexStorageWith(afterOriginal));
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task PreflightAndNonOriginalPublish_KeepCachedIndexWithoutReloading()
    {
        (string notRoot, string upRoot) = CreateRoots("preflight-publish");
        (ApplicationDbContext db, QueryCountingInterceptor counter) = CreateDb();
        await using (db)
        {
            (Library library, Chapter chapter) = await SeedAsync(db, notRoot, upRoot);
            var cache = new OriginalArchiveIndexCache();

            // Warm the cache through preflight.
            OriginalArchivePreflightEvaluation<ArchiveDecision> firstEval =
                await OriginalArchiveProtectionPreflight.EvaluateAsync(
                    db,
                    token =>
                        OriginalArchiveProtectionPreflight.ReloadChapterGraphAsync(
                            db,
                            chapter,
                            token
                        ),
                    NullLogger.Instance,
                    (index, _, _) =>
                        Task.FromResult(
                            index.Evaluate(
                                Path.Combine(upRoot, chapter.RelativePath),
                                chapter.Id,
                                operationTargetsOwnOriginal: false,
                                NullLogger.Instance
                            )
                        ),
                    TestContext.Current.CancellationToken,
                    indexCache: cache
                );
            Assert.True(firstEval.Succeeded);
            Assert.Equal(ArchiveMutationDecision.Proceed, firstEval.Value.Action);
            OriginalArchiveIndex firstIndex = firstEval.Index!;

            // Simulate staging + publishing an upscaled-only output with NonOriginalOnly scope.
            string destination = Path.Combine(upRoot, chapter.RelativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            string stagedPath = Path.Combine(
                Path.GetDirectoryName(destination)!,
                ".upscaled_test.tmp"
            );
            await File.WriteAllBytesAsync(
                stagedPath,
                [0x50, 0x4B, 0x05, 0x06],
                TestContext.Current.CancellationToken
            );

            UpscaledFileReconciliationResult publishResult =
                await ArchiveMutationBoundary.PublishStagedArchiveAsync(
                    new ArchivePublishRequest(
                        stagedPath,
                        destination,
                        upRoot,
                        firstIndex,
                        chapter.Id,
                        (_, _) =>
                            Task.FromResult(ArchivePublishTargetDecision.PreserveAndStage("test")),
                        MutationScope: LibraryMutationScope.NonOriginalOnly
                    ),
                    new GenericFileSystem(),
                    NullLogger.Instance,
                    TestContext.Current.CancellationToken
                );
            Assert.True(publishResult.IsSatisfied);
            Assert.Null(firstIndex.GetMutationStaleReason());

            // Simulate another worker's NonOriginalOnly mark batch.
            using (
                LibraryMutationBatch markBatch = LibraryArchiveMutationGate.AcquireBatch([
                    notRoot,
                    upRoot,
                ])
            )
            {
                markBatch.MarkNonOriginalMutationStarting();
            }

            // A subsequent preflight still hits the cache (same storage token) with zero DB queries
            // inside the cache lookup.
            OriginalArchiveIndex? cachedAfterPublish = cache.TryGetCurrent(library);
            Assert.NotNull(cachedAfterPublish);
            Assert.True(cachedAfterPublish!.SharesIndexStorageWith(firstIndex));

            counter.Reset();
            OriginalArchiveIndex reused = await cache.GetOrLoadAsync(
                db,
                library,
                TestContext.Current.CancellationToken
            );
            Assert.Equal(0, counter.ReaderCount);
            Assert.True(reused.SharesIndexStorageWith(firstIndex));
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ResolveUpscaledMutationScope_NestedRawRootUnderUpscaledRoot_StaysOriginalArchivePaths()
    {
        string upscaledRoot = Path.Combine(_tempRoot, "nested-upscaled");
        string nestedRawRoot = Path.Combine(upscaledRoot, "raw");
        string siblingRawRoot = Path.Combine(_tempRoot, "sibling-raw");
        Directory.CreateDirectory(nestedRawRoot);
        Directory.CreateDirectory(siblingRawRoot);

        string targetInsideRaw = Path.Combine(nestedRawRoot, "Series A", "Ch001.cbz");
        string targetOutsideRaw = Path.Combine(upscaledRoot, "Series A", "Ch001.cbz");

        Assert.Equal(
            LibraryMutationScope.OriginalArchivePaths,
            LibraryMutationValidation.ResolveUpscaledMutationScope(
                targetInsideRaw,
                upscaledRoot,
                nestedRawRoot
            )
        );
        Assert.Equal(
            LibraryMutationScope.NonOriginalOnly,
            LibraryMutationValidation.ResolveUpscaledMutationScope(
                targetOutsideRaw,
                upscaledRoot,
                nestedRawRoot
            )
        );
        Assert.Equal(
            LibraryMutationScope.NonOriginalOnly,
            LibraryMutationValidation.ResolveUpscaledMutationScope(
                targetOutsideRaw,
                upscaledRoot,
                siblingRawRoot
            )
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task WorkspaceSettleAsync_OriginalPathOnlyCompositeStamp_FailsClosedAndDropsSlot()
    {
        (string notRoot, string upRoot) = CreateRoots("workspace-orig-only");
        OriginalArchiveIndex first = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(1, Path.Combine(notRoot, "Series A", "Ch001.cbz"))],
            libraryRoots: [notRoot, upRoot]
        );

        using (
            LibraryMutationBatch nonOriginal = LibraryArchiveMutationGate.AcquireBatch([
                notRoot,
                upRoot,
            ])
        )
        {
            nonOriginal.MarkNonOriginalMutationStarting();
        }

        OriginalArchiveIndex second = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(2, Path.Combine(notRoot, "Series A", "Ch002.cbz"))],
            libraryRoots: [notRoot, upRoot]
        );
        OriginalArchiveIndex composite = OriginalArchiveIndex.Combine(first, second);
        Assert.True(composite.IsComplete, composite.FailureReason);
        Assert.Empty(composite.MutationStamp.Generations);
        Assert.True(composite.MutationStamp.IsOriginalPathsCurrent);

        var workspace = new LibraryIndexWorkspace();
        workspace.Seed("lib", LibraryRootSet.Create([notRoot, upRoot]), composite);

        bool settled = await workspace.SettleAsync(
            "lib",
            expectedPublishedRoots: null,
            applyDelta: null,
            heldBatch: null,
            cancellationToken: TestContext.Current.CancellationToken
        );

        Assert.False(settled);
        Assert.False(workspace.HasSlot("lib"));
        Assert.True(composite.IsStale);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Cache_ConcurrentColdMissesCoalesceToSingleDbLoad()
    {
        (string notRoot, string upRoot) = CreateRoots("cache-coalesce");
        string dbPath = Path.Combine(_tempRoot, "coalesce.sqlite");
        var counter1 = new QueryCountingInterceptor();
        var counter2 = new QueryCountingInterceptor();

        DbContextOptions<ApplicationDbContext> options1 =
            new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseSqlite($"Data Source={dbPath}")
                .AddInterceptors(counter1)
                .Options;
        DbContextOptions<ApplicationDbContext> options2 =
            new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseSqlite($"Data Source={dbPath}")
                .AddInterceptors(counter2)
                .Options;

        await using var db1 = new ApplicationDbContext(options1);
        await using var db2 = new ApplicationDbContext(options2);
        await db1.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);
        (Library library, _) = await SeedAsync(db1, notRoot, upRoot);

        var cache = new OriginalArchiveIndexCache();
        var firstEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var releaseFirst = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        OriginalArchiveIndex.SetAfterMutationStampCapturedHookForTests(db1, () =>
        {
            firstEntered.TrySetResult();
            releaseFirst.Task.GetAwaiter().GetResult();
        });

        try
        {
            counter1.Reset();
            counter2.Reset();
            Task<OriginalArchiveIndex> task1 = Task.Run(
                () => cache.GetOrLoadAsync(db1, library, TestContext.Current.CancellationToken),
                TestContext.Current.CancellationToken
            );
            await firstEntered.Task.WaitAsync(
                TimeSpan.FromSeconds(5),
                TestContext.Current.CancellationToken
            );

            Task<OriginalArchiveIndex> task2 = Task.Run(
                () => cache.GetOrLoadAsync(db2, library, TestContext.Current.CancellationToken),
                TestContext.Current.CancellationToken
            );
            await Task.Delay(50, TestContext.Current.CancellationToken);
            releaseFirst.TrySetResult();

            OriginalArchiveIndex first = await task1;
            OriginalArchiveIndex second = await task2;

            Assert.True(counter1.ReaderCount > 0);
            Assert.Equal(0, counter2.ReaderCount);
            Assert.True(first.SharesIndexStorageWith(second));
            Assert.NotSame(first, second);
        }
        finally
        {
            releaseFirst.TrySetResult();
            OriginalArchiveIndex.SetAfterMutationStampCapturedHookForTests(db1, null);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Cache_InvalidateDuringInFlightLoad_DoesNotCacheAndReturnsStaleSnapshot()
    {
        (string notRoot, string upRoot) = CreateRoots("cache-invalidate-inflight");
        (ApplicationDbContext db, QueryCountingInterceptor counter) = CreateDb();
        await using (db)
        {
            (Library library, _) = await SeedAsync(db, notRoot, upRoot);
            var cache = new OriginalArchiveIndexCache();

            OriginalArchiveIndex.SetAfterMutationStampCapturedHookForTests(db, () =>
                cache.Invalidate(library.Id)
            );
            try
            {
                counter.Reset();
                OriginalArchiveIndex result = await cache.GetOrLoadAsync(
                    db,
                    library,
                    TestContext.Current.CancellationToken
                );

                Assert.True(counter.ReaderCount > 0);
                Assert.True(result.IsStale);
                Assert.Null(cache.TryGetCurrent(library));
            }
            finally
            {
                OriginalArchiveIndex.SetAfterMutationStampCapturedHookForTests(db, null);
            }
        }
    }
}
