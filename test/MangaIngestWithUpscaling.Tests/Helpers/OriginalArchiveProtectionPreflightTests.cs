using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace MangaIngestWithUpscaling.Tests.Helpers;

/// <summary>
///     Pins the read-only library-gated preflight helper: a mutation-version advance published
///     during the index load is retried a bounded number of times, a permanently advancing stamp
///     fails closed without ever evaluating the stale index, and disposing the preflight session
///     never publishes a mutation version.
/// </summary>
public class OriginalArchiveProtectionPreflightTests : IAsyncDisposable
{
    private readonly TestDatabase _database = TestDatabaseFactory.Create();
    private readonly string _tempRoot = Directory
        .CreateTempSubdirectory("preflight-helper-")
        .FullName;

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
    public async Task TryAcquireAsync_WhenMutationAdvancesDuringFirstLoad_ReloadsOnceUnderGateEvaluatesProceedAndDoesNotPublishOnDispose()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (
            Library library,
            int chapterId,
            string originalPath,
            string upscaledDistinctPath,
            string?[] roots
        ) = await SeedAsync(ct);
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        int hookCalls = 0;
        int publications = 0;
        OriginalArchiveIndex.SetAfterMutationStampCapturedHookForTests(db, () =>
        {
            Interlocked.Increment(ref hookCalls);
            if (Interlocked.Exchange(ref publications, 1) == 0)
            {
                LibraryArchiveMutationGate.MarkLibraryMutated(roots);
            }
        });
        try
        {
            long versionBeforeAcquire = MutationGateTestSupport.Version(roots);

            await using LibraryMutationSession? session =
                await OriginalArchiveProtectionPreflight.TryAcquireAsync(
                    db,
                    library,
                    NullLogger.Instance,
                    ct
                );

            Assert.NotNull(session);
            long versionAfterAcquire = MutationGateTestSupport.Version(roots);
            Assert.NotEqual(versionBeforeAcquire, versionAfterAcquire);
            Assert.Equal(2, hookCalls);
            Assert.Equal(1, publications);
            OriginalArchiveIndex index = session!.Index;
            Assert.True(index.IsComplete, index.FailureReason);
            Assert.False(index.IsStale);
            Assert.Null(index.GetMutationStaleReason());

            ArchiveDecision ownOriginal = index.Evaluate(
                originalPath,
                chapterId,
                operationTargetsOwnOriginal: true,
                NullLogger.Instance
            );
            Assert.Equal(ArchiveMutationDecision.Proceed, ownOriginal.Action);
            ArchiveDecision upscaledDistinct = index.Evaluate(
                upscaledDistinctPath,
                chapterId,
                operationTargetsOwnOriginal: false,
                NullLogger.Instance
            );
            Assert.Equal(ArchiveMutationDecision.Proceed, upscaledDistinct.Action);

            long versionBeforeDispose = MutationGateTestSupport.Version(roots);
            await session.DisposeAsync();
            Assert.Equal(versionBeforeDispose, MutationGateTestSupport.Version(roots));
            Assert.False(LibraryArchiveMutationGate.IsTracked(library.NotUpscaledLibraryPath));
            Assert.False(LibraryArchiveMutationGate.IsTracked(library.UpscaledLibraryPath));
        }
        finally
        {
            OriginalArchiveIndex.SetAfterMutationStampCapturedHookForTests(db, null);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TryAcquireAsync_WhenEveryLoadAdvancesMutation_StopsAfterMaxLoadAttemptsAndFailsClosed()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, _, _, _, string?[] roots) = await SeedAsync(ct);
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        int hookCalls = 0;
        OriginalArchiveIndex.SetAfterMutationStampCapturedHookForTests(db, () =>
        {
            Interlocked.Increment(ref hookCalls);
            LibraryArchiveMutationGate.MarkLibraryMutated(roots);
        });
        try
        {
            LibraryMutationSession? session =
                await OriginalArchiveProtectionPreflight.TryAcquireAsync(
                    db,
                    library,
                    NullLogger.Instance,
                    ct
                );

            Assert.Null(session);
            Assert.Equal(OriginalArchiveProtectionPreflight.MaxLoadAttempts, hookCalls);
            Assert.False(LibraryArchiveMutationGate.IsTracked(library.NotUpscaledLibraryPath));
            Assert.False(LibraryArchiveMutationGate.IsTracked(library.UpscaledLibraryPath));
        }
        finally
        {
            OriginalArchiveIndex.SetAfterMutationStampCapturedHookForTests(db, null);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Evaluate_PreMutationSnapshot_StillRefusesCandidateAsCanonicalStaleForBothEvaluators()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (_, int chapterId, string originalPath, string upscaledDistinctPath, string?[] roots) =
            await SeedAsync(ct);
        OriginalArchiveIndex ownOriginalSnapshot = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(chapterId, originalPath)],
            libraryRoots: roots
        );
        OriginalArchiveIndex upscaledDistinctSnapshot = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(chapterId, originalPath)],
            libraryRoots: roots
        );

        Assert.Null(ownOriginalSnapshot.GetMutationStaleReason());
        Assert.Null(upscaledDistinctSnapshot.GetMutationStaleReason());
        LibraryArchiveMutationGate.MarkLibraryMutated(roots);

        ArchiveDecision ownOriginal = ownOriginalSnapshot.Evaluate(
            originalPath,
            chapterId,
            operationTargetsOwnOriginal: true,
            NullLogger.Instance
        );
        Assert.Equal(ArchiveMutationDecision.Refuse, ownOriginal.Action);
        Assert.Equal(LibraryMutationStamp.StaleLibraryMutationReason, ownOriginal.Reason);
        ArchiveDecision upscaledDistinct = upscaledDistinctSnapshot.Evaluate(
            upscaledDistinctPath,
            chapterId,
            operationTargetsOwnOriginal: false,
            NullLogger.Instance
        );
        Assert.Equal(ArchiveMutationDecision.Refuse, upscaledDistinct.Action);
        Assert.Equal(LibraryMutationStamp.StaleLibraryMutationReason, upscaledDistinct.Reason);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TryLoadValidatedUnderHeldBatchAsync_WhenFirstLoadAdvancesMutation_RetriesUnderUnionBatchAndReturnsCurrentSnapshot()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, int chapterId, string originalPath, _, string?[] roots) = await SeedAsync(
            ct
        );
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        string extraRoot = Path.Combine(_tempRoot, "extra-union-root");
        Directory.CreateDirectory(extraRoot);
        string?[] unionRoots = [.. roots, extraRoot];
        LibraryMutationBatch heldBatch = await LibraryArchiveMutationGate.AcquireBatchAsync(
            unionRoots,
            ct
        );
        int hookCalls = 0;
        int publications = 0;
        OriginalArchiveIndex.SetAfterMutationStampCapturedHookForTests(db, () =>
        {
            Interlocked.Increment(ref hookCalls);
            if (Interlocked.Exchange(ref publications, 1) == 0)
            {
                LibraryArchiveMutationGate.MarkLibraryMutated(roots);
            }
        });
        try
        {
            OriginalArchiveIndex? index =
                await OriginalArchiveProtectionPreflight.TryLoadValidatedUnderHeldBatchAsync(
                    db,
                    library,
                    heldBatch,
                    NullLogger.Instance,
                    ct
                );

            Assert.NotNull(index);
            Assert.Equal(2, hookCalls);
            Assert.Equal(1, publications);
            Assert.True(index!.IsComplete, index.FailureReason);
            Assert.False(index.IsStale);
            Assert.Null(index.GetMutationStaleReason());
            ArchiveDecision ownOriginal = index.Evaluate(
                originalPath,
                chapterId,
                operationTargetsOwnOriginal: true,
                NullLogger.Instance
            );
            Assert.Equal(ArchiveMutationDecision.Proceed, ownOriginal.Action);

            long versionBeforeDispose = MutationGateTestSupport.Version(roots);
            Assert.False(heldBatch.IsDisposed);
            Assert.True(LibraryArchiveMutationGate.IsTracked(library.NotUpscaledLibraryPath));
            heldBatch.Dispose();
            Assert.Equal(versionBeforeDispose, MutationGateTestSupport.Version(roots));
            Assert.False(LibraryArchiveMutationGate.IsTracked(library.NotUpscaledLibraryPath));
            Assert.False(LibraryArchiveMutationGate.IsTracked(extraRoot));
        }
        finally
        {
            OriginalArchiveIndex.SetAfterMutationStampCapturedHookForTests(db, null);
            heldBatch.Dispose();
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TryLoadValidatedUnderHeldBatchAsync_WhenEveryLoadAdvancesMutation_ReturnsNullAfterMaxAttemptsWithoutPublishing()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, _, _, _, string?[] roots) = await SeedAsync(ct);
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        LibraryMutationBatch heldBatch = await LibraryArchiveMutationGate.AcquireBatchAsync(
            roots,
            ct
        );
        int hookCalls = 0;
        OriginalArchiveIndex.SetAfterMutationStampCapturedHookForTests(db, () =>
        {
            Interlocked.Increment(ref hookCalls);
            LibraryArchiveMutationGate.MarkLibraryMutated(roots);
        });
        try
        {
            long versionBeforeLoad = MutationGateTestSupport.Version(roots);
            OriginalArchiveIndex? index =
                await OriginalArchiveProtectionPreflight.TryLoadValidatedUnderHeldBatchAsync(
                    db,
                    library,
                    heldBatch,
                    NullLogger.Instance,
                    ct
                );

            Assert.Null(index);
            Assert.Equal(OriginalArchiveProtectionPreflight.MaxLoadAttempts, hookCalls);
            long versionAfterLoad = MutationGateTestSupport.Version(roots);
            Assert.Equal(
                versionBeforeLoad
                    + OriginalArchiveProtectionPreflight.MaxLoadAttempts * roots.Length,
                versionAfterLoad
            );
            Assert.False(heldBatch.IsDisposed);
            heldBatch.Dispose();
            Assert.Equal(versionAfterLoad, MutationGateTestSupport.Version(roots));
            Assert.False(LibraryArchiveMutationGate.IsTracked(library.NotUpscaledLibraryPath));
        }
        finally
        {
            OriginalArchiveIndex.SetAfterMutationStampCapturedHookForTests(db, null);
            heldBatch.Dispose();
        }
    }

    private async Task<(
        Library Library,
        int ChapterId,
        string OriginalPath,
        string UpscaledDistinctPath,
        string?[] Roots
    )> SeedAsync(CancellationToken cancellationToken)
    {
        string notRoot = Path.Combine(_tempRoot, "not");
        string upscaledRoot = Path.Combine(_tempRoot, "up");
        Directory.CreateDirectory(notRoot);
        Directory.CreateDirectory(upscaledRoot);
        const string relativePath = "Series/Ch1.cbz";
        string originalPath = Path.Combine(notRoot, relativePath);
        string upscaledDistinctPath = Path.Combine(upscaledRoot, "Series", "Distinct.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(upscaledDistinctPath)!);
        await File.WriteAllBytesAsync(originalPath, "original"u8.ToArray(), cancellationToken);
        await File.WriteAllBytesAsync(
            upscaledDistinctPath,
            "upscaled"u8.ToArray(),
            cancellationToken
        );

        await using ApplicationDbContext seed = await _database.CreateContextAsync(
            cancellationToken
        );
        var library = new Library
        {
            Name = "Library",
            NotUpscaledLibraryPath = notRoot,
            UpscaledLibraryPath = upscaledRoot,
        };
        var manga = new Manga { PrimaryTitle = "Series", Library = library };
        var chapter = new Chapter
        {
            Manga = manga,
            FileName = "Ch1.cbz",
            RelativePath = relativePath,
            IsUpscaled = false,
        };
        manga.Chapters.Add(chapter);
        library.MangaSeries.Add(manga);
        seed.Libraries.Add(library);
        await seed.SaveChangesAsync(cancellationToken);
        return (library, chapter.Id, originalPath, upscaledDistinctPath, [notRoot, upscaledRoot]);
    }
}
