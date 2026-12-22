using System.Data.Common;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.LibraryIntegrity;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace MangaIngestWithUpscaling.Tests.Services.LibraryIntegrity;

/// <summary>
/// Pins the two coordinated views of one library scan: the scan cache's per-root directory
/// indexes and its <see cref="CachedOriginalArchiveIndex" /> are shared with the mutation
/// commit epoch, so an epoch lifecycle event (poison, reload) must never reset a shared map —
/// it invalidates it, preserving dirty state marked by an unguarded write — and the epoch's
/// original-archive view must derive from the cached baseline instead of building a second
/// full index.
/// </summary>
public class LibraryScanCacheEpochViewTests : IDisposable
{
    private readonly string _temp = Directory
        .CreateTempSubdirectory("scan-cache-epoch-view-")
        .FullName;

    public void Dispose()
    {
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task EpochPoisonAndReload_PreserveSharedRootMapDirtyStateAndBuildCounts()
    {
        // Catches an epoch poison/reload that Reset()s the scan cache's shared per-root index:
        // Reset drops the built data AND clears the dirty flag, so an unguarded write's dirty
        // state would be silently discarded and the next mutation batch could publish over a
        // root map nobody proved current (fail-open). The cache-backed epoch must Invalidate
        // instead, and the lifecycle event must not trigger a rebuild by itself.
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        await using ApplicationDbContext ctx = database.CreateContext();
        string notRoot = Path.Combine(_temp, "orig");
        string upscaledRoot = Path.Combine(_temp, "up");
        Directory.CreateDirectory(notRoot);
        Directory.CreateDirectory(upscaledRoot);
        string filePath = Path.Combine(notRoot, "Series", "Ch1.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
        await File.WriteAllTextAsync(filePath, "bytes", ct);
        var library = new Library
        {
            Name = "Lib",
            NotUpscaledLibraryPath = notRoot,
            UpscaledLibraryPath = upscaledRoot,
        };
        var manga = new Manga { PrimaryTitle = "Series", Library = library };
        var chapter = new Chapter
        {
            FileName = "Ch1.cbz",
            RelativePath = Path.Combine("Series", "Ch1.cbz"),
            Manga = manga,
            IsUpscaled = false,
        };
        manga.Chapters.Add(chapter);
        library.MangaSeries.Add(manga);
        ctx.Libraries.Add(library);
        await ctx.SaveChangesAsync(ct);

        var counters = new IntegrityCounters();
        await using var scanCache = new LibraryScanCache(counters);

        // The scan-phase search builds the shared per-root index exactly once.
        Assert.True(scanCache.SearchRootByFileName(notRoot, "Ch1.cbz").Complete);
        Assert.Equal(1, counters.GetFilenameMapBuildCount(notRoot));
        LibraryDirectoryIndex shared = scanCache.GetOrCreateDirectoryIndex(notRoot);
        Assert.True(shared.ReflectsCurrentState());

        long versionBefore = MutationGateTestSupport.Version([notRoot, upscaledRoot]);
        LibraryMutationBatch firstBatch = await LibraryArchiveMutationGate.AcquireBatchAsync(
            [notRoot, upscaledRoot],
            ct
        );
        LibraryScanCache.LibraryMutationCommitEpoch? epoch;
        try
        {
            (OriginalArchiveIndex? index, epoch) = await scanCache.AcquireEpochUnderHeldBatchAsync(
                ctx,
                library,
                counters,
                ct
            );
            Assert.NotNull(index);
            Assert.NotNull(epoch);

            // The epoch tracks the same shared instance: no second enumeration.
            Assert.True(epoch!.SearchRootFileName(notRoot, "Ch1.cbz").Complete);
            Assert.Equal(1, counters.GetFilenameMapBuildCount(notRoot));

            // An unguarded write invalidates through the SCAN-side path; the shared index
            // goes dirty while the epoch still tracks it.
            scanCache.InvalidateFilenameIndexesForPaths(filePath);
            Assert.False(shared.ReflectsCurrentState());

            // The epoch's publish validation refuses to advance over a dirty shared map.
            firstBatch.MarkMutationStarting();
            Assert.False(epoch!.PublishBatchMutationVersionAndRefreshBaseline(firstBatch));
            Assert.True(epoch.IsPoisoned);
            Assert.False(firstBatch.MutationVersionPublished);

            // Poison must not Reset the shared map: the dirty state survives and the
            // lifecycle event triggered no rebuild of its own.
            Assert.False(shared.ReflectsCurrentState());
            Assert.Equal(1, counters.GetFilenameMapBuildCount(notRoot));
        }
        finally
        {
            await firstBatch.DisposeAsync();
        }

        // The started batch still published its version on dispose, so the next batch's
        // epoch load is a genuine version-triggered reload of the poisoned epoch.
        Assert.True(firstBatch.MutationVersionPublished);
        Assert.True(MutationGateTestSupport.Version([notRoot, upscaledRoot]) > versionBefore);

        LibraryMutationBatch secondBatch = await LibraryArchiveMutationGate.AcquireBatchAsync(
            [notRoot, upscaledRoot],
            ct
        );
        try
        {
            (
                OriginalArchiveIndex? secondIndex,
                LibraryScanCache.LibraryMutationCommitEpoch? secondEpoch
            ) = await scanCache.AcquireEpochUnderHeldBatchAsync(ctx, library, counters, ct);
            Assert.NotNull(secondIndex);
            Assert.NotNull(secondEpoch);
            Assert.Same(epoch, secondEpoch);
            Assert.False(secondEpoch!.IsPoisoned);

            // The reload must not Reset the shared map either: the dirty state and the build
            // counts are untouched until the map is actually rebuilt on access.
            Assert.False(shared.ReflectsCurrentState());
            Assert.Equal(1, counters.GetFilenameMapBuildCount(notRoot));

            // Fail closed: a mutation batch may not publish while the shared map is still
            // dirty and unrebuilt. A Reset-based lifecycle event would have silently cleared
            // the dirty state and let this publish through.
            secondBatch.MarkMutationStarting();
            Assert.False(secondEpoch!.PublishBatchMutationVersionAndRefreshBaseline(secondBatch));
            Assert.True(secondEpoch.IsPoisoned);
        }
        finally
        {
            await secondBatch.DisposeAsync();
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task EpochAndScanCachedOriginalIndexViews_ShareOneIndexBuildPerLibraryScan()
    {
        // Catches a mutation epoch that builds its own full original-archive index instead of
        // deriving from the scan cache's CachedOriginalArchiveIndex, or one that invalidates
        // the cached baseline while loading the same data: either would make the per-library
        // index build count depend on how many views the scan used.
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        OriginalIndexBuildCountInterceptor interceptor = new();
        await using ApplicationDbContext ctx = MutationGateTestSupport.CreateContextWithInterceptor(
            database,
            interceptor
        );
        await ctx.Database.EnsureCreatedAsync(ct);
        string notRoot = Path.Combine(_temp, "orig");
        string upscaledRoot = Path.Combine(_temp, "up");
        Directory.CreateDirectory(notRoot);
        Directory.CreateDirectory(upscaledRoot);
        var library = new Library
        {
            Name = "Lib",
            NotUpscaledLibraryPath = notRoot,
            UpscaledLibraryPath = upscaledRoot,
        };
        var manga = new Manga { PrimaryTitle = "Series", Library = library };
        manga.Chapters.Add(
            new Chapter
            {
                FileName = "Ch1.cbz",
                RelativePath = Path.Combine("Series", "Ch1.cbz"),
                Manga = manga,
                IsUpscaled = false,
            }
        );
        library.MangaSeries.Add(manga);
        ctx.Libraries.Add(library);
        await ctx.SaveChangesAsync(ct);

        var counters = new IntegrityCounters();
        await using var scanCache = new LibraryScanCache(counters);

        // The scan-side view loads the library's original archive index once.
        OriginalArchiveIndex scanView = await LibraryScanCache.GetOriginalArchiveIndexAsync(
            ctx,
            library,
            ct,
            scanCache
        );
        Assert.True(scanView.IsComplete);
        Assert.False(scanView.IsStale);
        Assert.Equal(1, interceptor.OriginalIndexBuildCount);

        // The epoch view derives from the same cached baseline under the held gate.
        LibraryMutationBatch batch = await LibraryArchiveMutationGate.AcquireBatchAsync(
            [notRoot, upscaledRoot],
            ct
        );
        try
        {
            (OriginalArchiveIndex? epochIndex, LibraryScanCache.LibraryMutationCommitEpoch? epoch) =
                await scanCache.AcquireEpochUnderHeldBatchAsync(ctx, library, counters, ct);
            Assert.NotNull(epochIndex);
            Assert.NotNull(epoch);

            // One DB build per library scan backs both views: the epoch loaded no second full
            // index — it re-resolves the cached baseline's entries against the current
            // filesystem with no database re-query — so the per-library build count is unchanged.
            Assert.Equal(1, interceptor.OriginalIndexBuildCount);

            // The epoch's view is derived from the cached baseline, not a second independent
            // library scan: it carries exactly the baseline's chapter entries (re-resolved
            // physical paths do not change the entry identities).
            Assert.Equal(
                scanView.Entries.Select(static entry => entry.Path).Order(StringComparer.Ordinal),
                epochIndex!.Entries.Select(static entry => entry.Path).Order(StringComparer.Ordinal)
            );

            // Loading the epoch's view must not invalidate the cached baseline: the scan-side
            // view stays current and re-reading it reuses the very same instance.
            Assert.False(scanView.IsStale);
            Assert.True(scanView.IsComplete);
            OriginalArchiveIndex scanViewAgain =
                await LibraryScanCache.GetOriginalArchiveIndexAsync(ctx, library, ct, scanCache);
            Assert.Same(scanView, scanViewAgain);
            Assert.Equal(1, interceptor.OriginalIndexBuildCount);

            // The unified epoch load is still exactly one epoch index load.
            Assert.Equal(1L, counters.ReadEpochIndexLoad());
        }
        finally
        {
            await batch.DisposeAsync();
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task EpochReload_AfterTitleChangeAndVersionAdvance_RefreshesGraphTitlesAndOwnership()
    {
        // Catches a version-stale cached index reload that reuses the scan cache's pre-mutation
        // library graph: the rebuilt index would capture the new mutation stamp while carrying
        // stale titles/canonical paths and the candidate-ownership snapshot would stay stale.
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        await using ApplicationDbContext ctx = database.CreateContext();
        string notRoot = Path.Combine(_temp, "orig-titles");
        string upscaledRoot = Path.Combine(_temp, "up-titles");
        Directory.CreateDirectory(notRoot);
        Directory.CreateDirectory(upscaledRoot);
        var library = new Library
        {
            Name = "Lib",
            NotUpscaledLibraryPath = notRoot,
            UpscaledLibraryPath = upscaledRoot,
        };
        var manga = new Manga { PrimaryTitle = "Old Title", Library = library };
        var chapter = new Chapter
        {
            FileName = "Ch1.cbz",
            RelativePath = Path.Combine("Misc", "Ch1.cbz"),
            Manga = manga,
            IsUpscaled = false,
        };
        manga.Chapters.Add(chapter);
        library.MangaSeries.Add(manga);
        ctx.Libraries.Add(library);
        await ctx.SaveChangesAsync(ct);
        string?[] roots = [notRoot, upscaledRoot];

        var counters = new IntegrityCounters();
        await using var scanCache = new LibraryScanCache(counters);

        // Build the cached baseline while the pre-mutation graph/title sources are cached.
        OriginalArchiveIndex baseline = await LibraryScanCache.GetOriginalArchiveIndexAsync(
            ctx,
            library,
            ct,
            scanCache
        );
        Assert.Contains("Old Title", baseline.GetTitlesForManga(manga.Id)!);
        LibraryIntegrityChecker.CandidateOwnershipTitleSnapshot staleOwnership =
            await scanCache.GetCandidateOwnershipTitleSnapshotAsync(ctx, library, counters, ct);
        Assert.Contains("Old Title", staleOwnership.SeriesTitleMangaCounts.Keys);

        // A concurrent writer renames the manga and creates a new series, publishing the graph
        // mutation version under the library gate.
        int newMangaId;
        int newChapterId;
        await using (ApplicationDbContext mutation = await database.CreateContextAsync(ct))
        {
            Library trackedLibrary = await mutation.Libraries.SingleAsync(
                l => l.Id == library.Id,
                ct
            );
            Manga trackedManga = await mutation.MangaSeries.SingleAsync(m => m.Id == manga.Id, ct);
            trackedManga.PrimaryTitle = "New Title";
            var newManga = new Manga { PrimaryTitle = "New Series", Library = trackedLibrary };
            var newChapter = new Chapter
            {
                FileName = "Ch2.cbz",
                RelativePath = Path.Combine("Misc", "Ch2.cbz"),
                Manga = newManga,
                IsUpscaled = false,
            };
            newManga.Chapters.Add(newChapter);
            mutation.MangaSeries.Add(newManga);
            await LibraryGraphMutationVersioning.SaveGraphChangesAsync(
                mutation,
                roots,
                token => mutation.SaveChangesAsync(token),
                ct
            );
            newMangaId = newManga.Id;
            newChapterId = newChapter.Id;
        }

        LibraryMutationBatch batch = await LibraryArchiveMutationGate.AcquireBatchAsync(roots, ct);
        try
        {
            (OriginalArchiveIndex? reloaded, LibraryScanCache.LibraryMutationCommitEpoch? epoch) =
                await scanCache.AcquireEpochUnderHeldBatchAsync(ctx, library, counters, ct);

            Assert.NotNull(reloaded);
            Assert.NotNull(epoch);
            Assert.False(epoch!.IsPoisoned);
            Assert.Null(reloaded!.GetMutationStaleReason());
            Assert.True(
                LibraryMutationValidation.TryValidateVersionedSnapshot(
                    reloaded,
                    roots,
                    out string? validationReason
                ),
                validationReason
            );

            IReadOnlyList<string> renamedTitles = reloaded.GetTitlesForManga(manga.Id)!;
            Assert.Contains("New Title", renamedTitles);
            Assert.DoesNotContain("Old Title", renamedTitles);
            IReadOnlyList<string> newTitles = reloaded.GetTitlesForManga(newMangaId)!;
            Assert.Contains("New Series", newTitles);

            OriginalAliasResult oldCanonical = reloaded.FindSameOrAliasPath(
                Path.Combine(notRoot, "Old Title", "Ch1.cbz"),
                excludedChapterId: null
            );
            Assert.Equal(OriginalAliasStatus.NoMatch, oldCanonical.Status);
            OriginalAliasResult renamedCanonical = reloaded.FindSameOrAliasPath(
                Path.Combine(notRoot, "New Title", "Ch1.cbz"),
                excludedChapterId: null
            );
            Assert.Equal(OriginalAliasStatus.Match, renamedCanonical.Status);
            Assert.Equal(chapter.Id, renamedCanonical.MatchedEntry!.ChapterId);
            OriginalAliasResult newCanonical = reloaded.FindSameOrAliasPath(
                Path.Combine(notRoot, "New Series", "Ch2.cbz"),
                excludedChapterId: null
            );
            Assert.Equal(OriginalAliasStatus.Match, newCanonical.Status);
            Assert.Equal(newChapterId, newCanonical.MatchedEntry!.ChapterId);

            // The reload dropped the candidate-ownership snapshot so the next read reflects the
            // new graph instead of the pre-mutation title set.
            LibraryIntegrityChecker.CandidateOwnershipTitleSnapshot refreshedOwnership =
                await scanCache.GetCandidateOwnershipTitleSnapshotAsync(ctx, library, counters, ct);
            Assert.NotSame(staleOwnership, refreshedOwnership);
            Assert.Contains("New Title", refreshedOwnership.SeriesTitleMangaCounts.Keys);
            Assert.Contains("New Series", refreshedOwnership.SeriesTitleMangaCounts.Keys);
            Assert.True(refreshedOwnership.MangaOwnedTitles.ContainsKey(newMangaId));
            Assert.DoesNotContain("New Title", staleOwnership.SeriesTitleMangaCounts.Keys);
        }
        finally
        {
            await batch.DisposeAsync();
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task FirstCachedIndexLoad_AfterSourceCachesWarmedAndVersionAdvance_RefreshesGraphTitlesAndOwnership()
    {
        // Catches the residual fail-open where the mutation-version refresh only ran when a
        // cached original index baseline already existed: ownership/graph caches populated
        // before the first baseline would survive a version advance, and the first cached index
        // load would capture the new stamp over the stale pre-mutation graph.
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        await using ApplicationDbContext ctx = database.CreateContext();
        string notRoot = Path.Combine(_temp, "orig-first-load");
        string upscaledRoot = Path.Combine(_temp, "up-first-load");
        Directory.CreateDirectory(notRoot);
        Directory.CreateDirectory(upscaledRoot);
        var library = new Library
        {
            Name = "Lib",
            NotUpscaledLibraryPath = notRoot,
            UpscaledLibraryPath = upscaledRoot,
        };
        var manga = new Manga { PrimaryTitle = "Old Title", Library = library };
        var chapter = new Chapter
        {
            FileName = "Ch1.cbz",
            RelativePath = Path.Combine("Misc", "Ch1.cbz"),
            Manga = manga,
            IsUpscaled = false,
        };
        manga.Chapters.Add(chapter);
        library.MangaSeries.Add(manga);
        ctx.Libraries.Add(library);
        await ctx.SaveChangesAsync(ct);
        string?[] roots = [notRoot, upscaledRoot];

        var counters = new IntegrityCounters();
        await using var scanCache = new LibraryScanCache(counters);

        // Warm the graph and candidate-ownership source caches while no cached original index
        // baseline exists for the library.
        LibraryIntegrityChecker.CandidateOwnershipTitleSnapshot staleOwnership =
            await scanCache.GetCandidateOwnershipTitleSnapshotAsync(ctx, library, counters, ct);
        Assert.Contains("Old Title", staleOwnership.SeriesTitleMangaCounts.Keys);
        Assert.False(scanCache.OriginalIndexes.ContainsKey(library.Id));

        // A concurrent writer renames the manga and creates a new series, publishing a mutation
        // version bump before the first cache-backed original index load.
        int newMangaId;
        int newChapterId;
        await using (ApplicationDbContext mutation = await database.CreateContextAsync(ct))
        {
            Library trackedLibrary = await mutation.Libraries.SingleAsync(
                l => l.Id == library.Id,
                ct
            );
            Manga trackedManga = await mutation.MangaSeries.SingleAsync(m => m.Id == manga.Id, ct);
            trackedManga.PrimaryTitle = "New Title";
            var newManga = new Manga { PrimaryTitle = "New Series", Library = trackedLibrary };
            var newChapter = new Chapter
            {
                FileName = "Ch2.cbz",
                RelativePath = Path.Combine("Misc", "Ch2.cbz"),
                Manga = newManga,
                IsUpscaled = false,
            };
            newManga.Chapters.Add(newChapter);
            mutation.MangaSeries.Add(newManga);
            await LibraryGraphMutationVersioning.SaveGraphChangesAsync(
                mutation,
                roots,
                token => mutation.SaveChangesAsync(token),
                ct
            );
            newMangaId = newManga.Id;
            newChapterId = newChapter.Id;
        }

        // The first cache-backed original index load must rebuild from a fresh direct graph and
        // stamp the new mutation version, never from the pre-mutation cached graph.
        OriginalArchiveIndex firstIndex = await LibraryScanCache.GetOriginalArchiveIndexAsync(
            ctx,
            library,
            ct,
            scanCache
        );
        Assert.True(firstIndex.IsComplete);
        Assert.False(firstIndex.IsStale);
        Assert.Null(firstIndex.GetMutationStaleReason());
        Assert.True(
            LibraryMutationValidation.TryValidateVersionedSnapshot(
                firstIndex,
                roots,
                out string? validationReason
            ),
            validationReason
        );

        IReadOnlyList<string> renamedTitles = firstIndex.GetTitlesForManga(manga.Id)!;
        Assert.Contains("New Title", renamedTitles);
        Assert.DoesNotContain("Old Title", renamedTitles);
        Assert.Contains("New Series", firstIndex.GetTitlesForManga(newMangaId)!);
        OriginalAliasResult oldCanonical = firstIndex.FindSameOrAliasPath(
            Path.Combine(notRoot, "Old Title", "Ch1.cbz"),
            excludedChapterId: null
        );
        Assert.Equal(OriginalAliasStatus.NoMatch, oldCanonical.Status);
        OriginalAliasResult renamedCanonical = firstIndex.FindSameOrAliasPath(
            Path.Combine(notRoot, "New Title", "Ch1.cbz"),
            excludedChapterId: null
        );
        Assert.Equal(OriginalAliasStatus.Match, renamedCanonical.Status);
        Assert.Equal(chapter.Id, renamedCanonical.MatchedEntry!.ChapterId);
        OriginalAliasResult newCanonical = firstIndex.FindSameOrAliasPath(
            Path.Combine(notRoot, "New Series", "Ch2.cbz"),
            excludedChapterId: null
        );
        Assert.Equal(OriginalAliasStatus.Match, newCanonical.Status);
        Assert.Equal(newChapterId, newCanonical.MatchedEntry!.ChapterId);

        // The stale candidate-ownership snapshot was dropped and is rebuilt from the new graph.
        LibraryIntegrityChecker.CandidateOwnershipTitleSnapshot refreshedOwnership =
            await scanCache.GetCandidateOwnershipTitleSnapshotAsync(ctx, library, counters, ct);
        Assert.NotSame(staleOwnership, refreshedOwnership);
        Assert.Contains("New Title", refreshedOwnership.SeriesTitleMangaCounts.Keys);
        Assert.Contains("New Series", refreshedOwnership.SeriesTitleMangaCounts.Keys);
        Assert.DoesNotContain("Old Title", refreshedOwnership.SeriesTitleMangaCounts.Keys);
        Assert.True(refreshedOwnership.MangaOwnedTitles.ContainsKey(newMangaId));
        Assert.DoesNotContain("New Title", staleOwnership.SeriesTitleMangaCounts.Keys);

        // A later version advance is detected by the ownership snapshot's own captured stamp
        // even when no original index load runs first.
        await using (ApplicationDbContext secondMutation = await database.CreateContextAsync(ct))
        {
            Manga trackedManga = await secondMutation.MangaSeries.SingleAsync(
                m => m.Id == manga.Id,
                ct
            );
            trackedManga.PrimaryTitle = "Latest Title";
            await LibraryGraphMutationVersioning.SaveGraphChangesAsync(
                secondMutation,
                roots,
                token => secondMutation.SaveChangesAsync(token),
                ct
            );
        }

        LibraryIntegrityChecker.CandidateOwnershipTitleSnapshot latestOwnership =
            await scanCache.GetCandidateOwnershipTitleSnapshotAsync(ctx, library, counters, ct);
        Assert.NotSame(refreshedOwnership, latestOwnership);
        Assert.Contains("Latest Title", latestOwnership.SeriesTitleMangaCounts.Keys);
        Assert.DoesNotContain("New Title", latestOwnership.SeriesTitleMangaCounts.Keys);
        Assert.Contains("Latest Title", latestOwnership.MangaOwnedTitles[manga.Id].SeriesTitles);
    }

    /// <summary>
    /// Counts the SELECT queries that rebuild a full library original-archive index: the index
    /// loader is the only query that selects the chapter projection (including <c>FileName</c>)
    /// joined against <c>MangaSeries</c> filtered on the library. The epoch's row-path
    /// inventory query selects the same chapter rows WITHOUT <c>FileName</c> and must not count
    /// as an index build.
    /// </summary>
    private sealed class OriginalIndexBuildCountInterceptor : DbCommandInterceptor
    {
        private int _count;

        public int OriginalIndexBuildCount => Volatile.Read(ref _count);

        public override ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            DbDataReader result,
            CancellationToken cancellationToken = default
        )
        {
            CountIndexBuild(command);
            return ValueTask.FromResult(result);
        }

        public override DbDataReader ReaderExecuted(
            DbCommand command,
            CommandExecutedEventData eventData,
            DbDataReader result
        )
        {
            CountIndexBuild(command);
            return result;
        }

        private void CountIndexBuild(DbCommand command)
        {
            string text = command.CommandText;
            if (
                text.AsSpan().TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)
                && text.Contains("FROM \"Chapters\"", StringComparison.OrdinalIgnoreCase)
                && text.Contains("JOIN \"MangaSeries\"", StringComparison.OrdinalIgnoreCase)
                && text.Contains("\"FileName\"", StringComparison.OrdinalIgnoreCase)
            )
            {
                Interlocked.Increment(ref _count);
            }
        }
    }
}
