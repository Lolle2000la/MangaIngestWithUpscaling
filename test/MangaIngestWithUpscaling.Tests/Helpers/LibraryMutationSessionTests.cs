using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.ChapterMerging;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;

namespace MangaIngestWithUpscaling.Tests.Helpers;

public class LibraryMutationSessionTests : IDisposable
{
    private readonly string _tempDir = Directory
        .CreateTempSubdirectory("library-mutation-session-test-")
        .FullName;

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryAcquireAsync_AcquiresGateValidatesFreshIndexAndPublishesMarkedVersionOnDispose()
    {
        string root = Path.Combine(_tempDir, "session-ok");
        Directory.CreateDirectory(root);
        string originalPath = Path.Combine(root, "Series", "Ch1.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
        await File.WriteAllTextAsync(
            originalPath,
            "original",
            TestContext.Current.CancellationToken
        );
        Chapter chapter = CreateChapter(root);
        long before = MutationGateTestSupport.Version([root]);

        LibraryMutationSession? session = await LibraryMutationSession.TryAcquireAsync(
            [root],
            snapshot: null,
            freshOriginalsLoader: _ =>
                Task.FromResult(OriginalArchiveIndex.FromSingleChapter(chapter, root)),
            NullLogger.Instance,
            TestContext.Current.CancellationToken
        );

        Assert.NotNull(session);
        Assert.True(LibraryArchiveMutationGate.IsTracked(root));
        Assert.Equal(1, LibraryArchiveMutationGate.ReferencesFor(root));
        Assert.Equal(before, MutationGateTestSupport.Version([root]));
        Assert.False(session!.Index.IsStale);
        Assert.True(session.CoversRoot(root));
        Assert.Null(session.Index.GetMutationStaleReason());
        // The snapshot captured before the session's own publication is stale only once published.
        Assert.False(session.Batch.MutationVersionPublished);

        session.MarkMutationStarting();
        Assert.True(session.Batch.MutationStarted);
        Assert.Equal(before, MutationGateTestSupport.Version([root]));

        await session.DisposeAsync();

        Assert.True(session.Batch.MutationVersionPublished);
        Assert.True(MutationGateTestSupport.Version([root]) > before);
        Assert.False(LibraryArchiveMutationGate.IsTracked(root));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryAcquireAsync_WithoutMarkingMutation_DoesNotPublishVersion()
    {
        string root = Path.Combine(_tempDir, "session-no-mark");
        Directory.CreateDirectory(root);
        Chapter chapter = CreateChapter(root);
        long before = MutationGateTestSupport.Version([root]);

        LibraryMutationSession? session = await LibraryMutationSession.TryAcquireAsync(
            [root],
            OriginalArchiveIndex.FromSingleChapter(chapter, root),
            freshOriginalsLoader: null,
            NullLogger.Instance,
            TestContext.Current.CancellationToken
        );
        Assert.NotNull(session);
        await session!.DisposeAsync();

        Assert.False(session.Batch.MutationVersionPublished);
        Assert.Equal(before, MutationGateTestSupport.Version([root]));
        Assert.False(LibraryArchiveMutationGate.IsTracked(root));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryAcquireAsync_WithValidSuppliedSnapshot_ReusesSnapshotWithoutInvokingLoader()
    {
        string root = Path.Combine(_tempDir, "session-reuse-valid");
        Directory.CreateDirectory(root);
        Chapter chapter = CreateChapter(root);
        OriginalArchiveIndex snapshot = OriginalArchiveIndex.FromSingleChapter(chapter, root);
        int loaderCalls = 0;

        LibraryMutationSession? session = await LibraryMutationSession.TryAcquireAsync(
            [root],
            snapshot,
            freshOriginalsLoader: _ =>
            {
                Interlocked.Increment(ref loaderCalls);
                return Task.FromResult(
                    OriginalArchiveIndex.FromEntries(
                        [
                            new OriginalArchiveEntry(
                                chapter.Id,
                                Path.Combine(root, "Series", "Other.cbz")
                            ),
                        ],
                        libraryRoots: [root]
                    )
                );
            },
            NullLogger.Instance,
            TestContext.Current.CancellationToken,
            reuseValidatedSnapshot: true
        );

        Assert.NotNull(session);
        Assert.Equal(0, loaderCalls);
        Assert.Same(snapshot, session!.Index);
        Assert.True(LibraryArchiveMutationGate.IsTracked(root));
        await session.DisposeAsync();
        Assert.False(LibraryArchiveMutationGate.IsTracked(root));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryAcquireAsync_WithReversedRootOrder_ReusesSnapshotWithoutInvokingLoader()
    {
        string rootA = Path.Combine(_tempDir, "session-reversed-a");
        string rootB = Path.Combine(_tempDir, "session-reversed-b");
        Directory.CreateDirectory(rootA);
        Directory.CreateDirectory(rootB);
        Chapter chapter = CreateChapter(rootA);
        OriginalArchiveIndex snapshot = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(chapter.Id, Path.Combine(rootA, "Series", "Ch1.cbz"))],
            libraryRoots: [rootA, rootB]
        );
        long before = MutationGateTestSupport.Version(rootA, rootB);
        int loaderCalls = 0;

        LibraryMutationSession? session = await LibraryMutationSession.TryAcquireAsync(
            [rootB, rootA],
            snapshot,
            freshOriginalsLoader: _ =>
            {
                Interlocked.Increment(ref loaderCalls);
                return Task.FromResult(snapshot);
            },
            NullLogger.Instance,
            TestContext.Current.CancellationToken,
            reuseValidatedSnapshot: true
        );

        Assert.NotNull(session);
        Assert.Equal(0, loaderCalls);
        Assert.Same(snapshot, session!.Index);
        Assert.True(LibraryArchiveMutationGate.IsTracked(rootA));
        Assert.True(LibraryArchiveMutationGate.IsTracked(rootB));
        Assert.Equal(before, MutationGateTestSupport.Version(rootA, rootB));

        session.MarkMutationStarting();
        await session.DisposeAsync();

        Assert.Equal(
            before + LibraryArchiveMutationGate.GetGateKeysForRoots([rootA, rootB]).Count,
            MutationGateTestSupport.Version(rootA, rootB)
        );
        Assert.False(LibraryArchiveMutationGate.IsTracked(rootA));
        Assert.False(LibraryArchiveMutationGate.IsTracked(rootB));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryAcquireAsync_WithWiderSuppliedSnapshot_ReloadsForExactRequiredRoots()
    {
        string rootA = Path.Combine(_tempDir, "session-reuse-wider-a");
        string rootB = Path.Combine(_tempDir, "session-reuse-wider-b");
        Directory.CreateDirectory(rootA);
        Directory.CreateDirectory(rootB);
        Chapter chapter = CreateChapter(rootA);
        OriginalArchiveIndex wider = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(chapter.Id, Path.Combine(rootA, "Series", "Ch1.cbz"))],
            libraryRoots: [rootA, rootB]
        );
        int loaderCalls = 0;
        OriginalArchiveIndex? reloaded = null;

        LibraryMutationSession? session = await LibraryMutationSession.TryAcquireAsync(
            [rootA],
            wider,
            freshOriginalsLoader: _ =>
            {
                Interlocked.Increment(ref loaderCalls);
                Assert.True(LibraryArchiveMutationGate.IsTracked(rootA));
                Assert.False(LibraryArchiveMutationGate.IsTracked(rootB));
                reloaded = OriginalArchiveIndex.FromEntries(
                    [
                        new OriginalArchiveEntry(
                            chapter.Id,
                            Path.Combine(rootA, "Series", "Ch1.cbz")
                        ),
                    ],
                    libraryRoots: [rootA]
                );
                return Task.FromResult(reloaded);
            },
            NullLogger.Instance,
            TestContext.Current.CancellationToken,
            reuseValidatedSnapshot: true
        );

        Assert.NotNull(session);
        Assert.Equal(1, loaderCalls);
        Assert.NotNull(reloaded);
        Assert.Same(reloaded, session!.Index);
        Assert.Null(LibraryMutationValidation.ValidateVersionedSnapshot(session.Index, [rootA]));
        await session.DisposeAsync();
        Assert.False(LibraryArchiveMutationGate.IsTracked(rootA));
        Assert.False(LibraryArchiveMutationGate.IsTracked(rootB));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Acquire_WithWiderSuppliedSnapshot_ReloadsForExactRequiredRoots()
    {
        string rootA = Path.Combine(_tempDir, "session-sync-reuse-wider-a");
        string rootB = Path.Combine(_tempDir, "session-sync-reuse-wider-b");
        Directory.CreateDirectory(rootA);
        Directory.CreateDirectory(rootB);
        Chapter chapter = CreateChapter(rootA);
        OriginalArchiveIndex wider = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(chapter.Id, Path.Combine(rootA, "Series", "Ch1.cbz"))],
            libraryRoots: [rootA, rootB]
        );
        int loaderCalls = 0;
        OriginalArchiveIndex? reloaded = null;

        LibraryMutationSession? session = LibraryMutationSession.Acquire(
            [rootA],
            wider,
            freshOriginalsLoader: () =>
            {
                Interlocked.Increment(ref loaderCalls);
                Assert.True(LibraryArchiveMutationGate.IsTracked(rootA));
                Assert.False(LibraryArchiveMutationGate.IsTracked(rootB));
                reloaded = OriginalArchiveIndex.FromEntries(
                    [
                        new OriginalArchiveEntry(
                            chapter.Id,
                            Path.Combine(rootA, "Series", "Ch1.cbz")
                        ),
                    ],
                    libraryRoots: [rootA]
                );
                return reloaded;
            },
            NullLogger.Instance,
            reuseValidatedSnapshot: true
        );

        Assert.NotNull(session);
        Assert.Equal(1, loaderCalls);
        Assert.NotNull(reloaded);
        Assert.Same(reloaded, session!.Index);
        Assert.Null(LibraryMutationValidation.ValidateVersionedSnapshot(session.Index, [rootA]));
        session.Dispose();
        Assert.False(LibraryArchiveMutationGate.IsTracked(rootA));
        Assert.False(LibraryArchiveMutationGate.IsTracked(rootB));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Acquire_WithValidExactRootSnapshot_ReusesSnapshotWithoutInvokingLoader()
    {
        string root = Path.Combine(_tempDir, "session-sync-reuse-exact");
        Directory.CreateDirectory(root);
        Chapter chapter = CreateChapter(root);
        OriginalArchiveIndex snapshot = OriginalArchiveIndex.FromSingleChapter(chapter, root);
        int loaderCalls = 0;

        LibraryMutationSession? session = LibraryMutationSession.Acquire(
            [root],
            snapshot,
            freshOriginalsLoader: () =>
            {
                Interlocked.Increment(ref loaderCalls);
                return OriginalArchiveIndex.FromSingleChapter(chapter, root);
            },
            NullLogger.Instance,
            reuseValidatedSnapshot: true
        );

        Assert.NotNull(session);
        Assert.Equal(0, loaderCalls);
        Assert.Same(snapshot, session!.Index);
        session.Dispose();
        Assert.False(LibraryArchiveMutationGate.IsTracked(root));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Acquire_WithReversedRootOrder_ReusesSnapshotWithoutInvokingLoader()
    {
        string rootA = Path.Combine(_tempDir, "session-sync-reversed-a");
        string rootB = Path.Combine(_tempDir, "session-sync-reversed-b");
        Directory.CreateDirectory(rootA);
        Directory.CreateDirectory(rootB);
        Chapter chapter = CreateChapter(rootA);
        OriginalArchiveIndex snapshot = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(chapter.Id, Path.Combine(rootA, "Series", "Ch1.cbz"))],
            libraryRoots: [rootA, rootB]
        );
        long before = MutationGateTestSupport.Version(rootA, rootB);
        int loaderCalls = 0;

        LibraryMutationSession? session = LibraryMutationSession.Acquire(
            [rootB, rootA],
            snapshot,
            freshOriginalsLoader: () =>
            {
                Interlocked.Increment(ref loaderCalls);
                return snapshot;
            },
            NullLogger.Instance,
            reuseValidatedSnapshot: true
        );

        Assert.NotNull(session);
        Assert.Equal(0, loaderCalls);
        Assert.Same(snapshot, session!.Index);
        Assert.True(LibraryArchiveMutationGate.IsTracked(rootA));
        Assert.True(LibraryArchiveMutationGate.IsTracked(rootB));

        session.Dispose();

        Assert.Equal(before, MutationGateTestSupport.Version(rootA, rootB));
        Assert.False(LibraryArchiveMutationGate.IsTracked(rootA));
        Assert.False(LibraryArchiveMutationGate.IsTracked(rootB));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryAcquireAsync_WithStaleSuppliedSnapshot_ReloadsFreshSnapshotUnderHeldGate()
    {
        string root = Path.Combine(_tempDir, "session-reuse-stale");
        Directory.CreateDirectory(root);
        Chapter chapter = CreateChapter(root);
        OriginalArchiveIndex stale = OriginalArchiveIndex.FromSingleChapter(chapter, root);
        LibraryArchiveMutationGate.MarkLibraryMutated([root]);
        int loaderCalls = 0;
        OriginalArchiveIndex? reloaded = null;

        LibraryMutationSession? session = await LibraryMutationSession.TryAcquireAsync(
            [root],
            stale,
            freshOriginalsLoader: _ =>
            {
                Interlocked.Increment(ref loaderCalls);
                Assert.True(LibraryArchiveMutationGate.IsTracked(root));
                reloaded = OriginalArchiveIndex.FromEntries(
                    [new OriginalArchiveEntry(chapter.Id, Path.Combine(root, "Series", "Ch1.cbz"))],
                    libraryRoots: [root]
                );
                return Task.FromResult(reloaded);
            },
            NullLogger.Instance,
            TestContext.Current.CancellationToken,
            reuseValidatedSnapshot: true
        );

        Assert.NotNull(session);
        Assert.Equal(1, loaderCalls);
        Assert.NotNull(reloaded);
        Assert.Same(reloaded, session!.Index);
        Assert.Null(session.Index.GetMutationStaleReason());
        await session.DisposeAsync();
        Assert.False(LibraryArchiveMutationGate.IsTracked(root));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryAcquireAsync_WithUncoveredSuppliedSnapshot_ReloadsCoveringSnapshotThroughLoader()
    {
        string rootA = Path.Combine(_tempDir, "session-reuse-uncovered-a");
        string rootB = Path.Combine(_tempDir, "session-reuse-uncovered-b");
        Directory.CreateDirectory(rootA);
        Directory.CreateDirectory(rootB);
        Chapter chapter = CreateChapter(rootA);
        OriginalArchiveIndex partialCoverage = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(chapter.Id, Path.Combine(rootA, "Series", "Ch1.cbz"))],
            libraryRoots: [rootA]
        );
        int loaderCalls = 0;
        OriginalArchiveIndex? reloaded = null;

        LibraryMutationSession? session = await LibraryMutationSession.TryAcquireAsync(
            [rootA, rootB],
            partialCoverage,
            freshOriginalsLoader: _ =>
            {
                Interlocked.Increment(ref loaderCalls);
                Assert.True(LibraryArchiveMutationGate.IsTracked(rootA));
                Assert.True(LibraryArchiveMutationGate.IsTracked(rootB));
                reloaded = OriginalArchiveIndex.FromEntries(
                    [
                        new OriginalArchiveEntry(
                            chapter.Id,
                            Path.Combine(rootA, "Series", "Ch1.cbz")
                        ),
                    ],
                    libraryRoots: [rootA, rootB]
                );
                return Task.FromResult(reloaded);
            },
            NullLogger.Instance,
            TestContext.Current.CancellationToken,
            reuseValidatedSnapshot: true
        );

        Assert.NotNull(session);
        Assert.Equal(1, loaderCalls);
        Assert.NotNull(reloaded);
        Assert.Same(reloaded, session!.Index);
        Assert.Null(
            LibraryMutationValidation.ValidateVersionedSnapshot(session.Index, [rootA, rootB])
        );
        await session.DisposeAsync();
        Assert.False(LibraryArchiveMutationGate.IsTracked(rootA));
        Assert.False(LibraryArchiveMutationGate.IsTracked(rootB));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryAcquireAsync_WhenSnapshotFailsAndLoaderReturnsInvalidSnapshot_FailsClosedAndReleasesGate()
    {
        string root = Path.Combine(_tempDir, "session-reuse-reload-invalid");
        Directory.CreateDirectory(root);
        Chapter chapter = CreateChapter(root);
        OriginalArchiveIndex stale = OriginalArchiveIndex.FromSingleChapter(chapter, root);
        LibraryArchiveMutationGate.MarkLibraryMutated([root]);

        LibraryMutationSession? session = await LibraryMutationSession.TryAcquireAsync(
            [root],
            stale,
            freshOriginalsLoader: _ =>
                Task.FromResult(
                    OriginalArchiveIndex.FromEntries([
                        new OriginalArchiveEntry(
                            chapter.Id,
                            Path.Combine(root, "Series", "Ch1.cbz")
                        ),
                    ])
                ),
            NullLogger.Instance,
            TestContext.Current.CancellationToken,
            reuseValidatedSnapshot: true
        );

        Assert.Null(session);
        Assert.False(LibraryArchiveMutationGate.IsTracked(root));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryAcquireAsync_WithReuseOptInAndWiderSnapshotWithoutLoader_FailsClosedAndReleasesGateWithoutPublishing()
    {
        string rootA = Path.Combine(_tempDir, "session-reuse-wider-noloader-a");
        string rootB = Path.Combine(_tempDir, "session-reuse-wider-noloader-b");
        Directory.CreateDirectory(rootA);
        Directory.CreateDirectory(rootB);
        Chapter chapter = CreateChapter(rootA);
        OriginalArchiveIndex wider = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(chapter.Id, Path.Combine(rootA, "Series", "Ch1.cbz"))],
            libraryRoots: [rootA, rootB]
        );
        // Coverage-only validation accepts the wider snapshot, which is what the reuse path
        // must not fall back to.
        Assert.Null(LibraryMutationValidation.ValidateVersionedSnapshot(wider, [rootA]));
        long before = MutationGateTestSupport.Version([rootA]);

        LibraryMutationSession? session = await LibraryMutationSession.TryAcquireAsync(
            [rootA],
            wider,
            freshOriginalsLoader: null,
            NullLogger.Instance,
            TestContext.Current.CancellationToken,
            reuseValidatedSnapshot: true
        );

        Assert.Null(session);
        Assert.False(LibraryArchiveMutationGate.IsTracked(rootA));
        Assert.False(LibraryArchiveMutationGate.IsTracked(rootB));
        Assert.Equal(before, MutationGateTestSupport.Version([rootA]));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryAcquireAsync_WithReuseOptInAndMissingRootSnapshotWithoutLoader_FailsClosedAndReleasesGateWithoutPublishing()
    {
        string rootA = Path.Combine(_tempDir, "session-reuse-missing-a");
        string rootB = Path.Combine(_tempDir, "session-reuse-missing-b");
        Directory.CreateDirectory(rootA);
        Directory.CreateDirectory(rootB);
        Chapter chapter = CreateChapter(rootA);
        OriginalArchiveIndex missingRoot = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(chapter.Id, Path.Combine(rootA, "Series", "Ch1.cbz"))],
            libraryRoots: [rootA]
        );
        long before = MutationGateTestSupport.Version(rootA, rootB);

        LibraryMutationSession? session = await LibraryMutationSession.TryAcquireAsync(
            [rootB, rootA],
            missingRoot,
            freshOriginalsLoader: null,
            NullLogger.Instance,
            TestContext.Current.CancellationToken,
            reuseValidatedSnapshot: true
        );

        Assert.Null(session);
        Assert.False(LibraryArchiveMutationGate.IsTracked(rootA));
        Assert.False(LibraryArchiveMutationGate.IsTracked(rootB));
        Assert.Equal(before, MutationGateTestSupport.Version(rootA, rootB));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryAcquireAsync_WithReuseOptInAndLoaderReturningSameWiderSnapshot_FailsClosedAndReleasesGate()
    {
        string rootA = Path.Combine(_tempDir, "session-reuse-wider-loader-a");
        string rootB = Path.Combine(_tempDir, "session-reuse-wider-loader-b");
        Directory.CreateDirectory(rootA);
        Directory.CreateDirectory(rootB);
        Chapter chapter = CreateChapter(rootA);
        OriginalArchiveIndex wider = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(chapter.Id, Path.Combine(rootA, "Series", "Ch1.cbz"))],
            libraryRoots: [rootA, rootB]
        );
        Assert.Null(LibraryMutationValidation.ValidateVersionedSnapshot(wider, [rootA]));
        long before = MutationGateTestSupport.Version([rootA]);
        int loaderCalls = 0;

        LibraryMutationSession? session = await LibraryMutationSession.TryAcquireAsync(
            [rootA],
            wider,
            freshOriginalsLoader: _ =>
            {
                Interlocked.Increment(ref loaderCalls);
                return Task.FromResult(wider);
            },
            NullLogger.Instance,
            TestContext.Current.CancellationToken,
            reuseValidatedSnapshot: true
        );

        Assert.Null(session);
        Assert.Equal(1, loaderCalls);
        Assert.False(LibraryArchiveMutationGate.IsTracked(rootA));
        Assert.False(LibraryArchiveMutationGate.IsTracked(rootB));
        Assert.Equal(before, MutationGateTestSupport.Version([rootA]));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Acquire_WithReuseOptInAndWiderSnapshotWithoutLoader_ThrowsAndReleasesGate()
    {
        string rootA = Path.Combine(_tempDir, "session-sync-reuse-wider-noloader-a");
        string rootB = Path.Combine(_tempDir, "session-sync-reuse-wider-noloader-b");
        Directory.CreateDirectory(rootA);
        Directory.CreateDirectory(rootB);
        Chapter chapter = CreateChapter(rootA);
        OriginalArchiveIndex wider = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(chapter.Id, Path.Combine(rootA, "Series", "Ch1.cbz"))],
            libraryRoots: [rootA, rootB]
        );
        Assert.Null(LibraryMutationValidation.ValidateVersionedSnapshot(wider, [rootA]));
        long before = MutationGateTestSupport.Version([rootA]);

        InvalidOperationException exception = Assert.Throws<InvalidOperationException>(() =>
            LibraryMutationSession.Acquire(
                [rootA],
                wider,
                freshOriginalsLoader: null,
                NullLogger.Instance,
                reuseValidatedSnapshot: true
            )
        );

        Assert.Contains("not reusable", exception.Message);
        Assert.False(LibraryArchiveMutationGate.IsTracked(rootA));
        Assert.False(LibraryArchiveMutationGate.IsTracked(rootB));
        Assert.Equal(before, MutationGateTestSupport.Version([rootA]));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Acquire_WithReuseOptInAndLoaderReturningWiderSnapshot_ThrowsAndReleasesGate()
    {
        string rootA = Path.Combine(_tempDir, "session-sync-reuse-wider-loader-a");
        string rootB = Path.Combine(_tempDir, "session-sync-reuse-wider-loader-b");
        Directory.CreateDirectory(rootA);
        Directory.CreateDirectory(rootB);
        Chapter chapter = CreateChapter(rootA);
        OriginalArchiveIndex wider = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(chapter.Id, Path.Combine(rootA, "Series", "Ch1.cbz"))],
            libraryRoots: [rootA, rootB]
        );
        Assert.Null(LibraryMutationValidation.ValidateVersionedSnapshot(wider, [rootA]));
        long before = MutationGateTestSupport.Version([rootA]);
        int loaderCalls = 0;

        InvalidOperationException exception = Assert.Throws<InvalidOperationException>(() =>
            LibraryMutationSession.Acquire(
                [rootA],
                wider,
                freshOriginalsLoader: () =>
                {
                    Interlocked.Increment(ref loaderCalls);
                    return wider;
                },
                NullLogger.Instance,
                reuseValidatedSnapshot: true
            )
        );

        Assert.Contains("not reusable", exception.Message);
        Assert.Equal(1, loaderCalls);
        Assert.False(LibraryArchiveMutationGate.IsTracked(rootA));
        Assert.False(LibraryArchiveMutationGate.IsTracked(rootB));
        Assert.Equal(before, MutationGateTestSupport.Version([rootA]));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ChapterMergeLibraryMutation_LoadFreshUnderHeldGate_WithWiderSnapshot_ReloadsExactRootSnapshot()
    {
        string rootA = Path.Combine(_tempDir, "merge-load-wider-a");
        string rootB = Path.Combine(_tempDir, "merge-load-wider-b");
        Directory.CreateDirectory(rootA);
        Directory.CreateDirectory(rootB);
        Chapter chapter = CreateChapter(rootA);
        OriginalArchiveIndex wider = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(chapter.Id, Path.Combine(rootA, "Series", "Ch1.cbz"))],
            libraryRoots: [rootA, rootB]
        );
        OriginalArchiveIndex exact = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(chapter.Id, Path.Combine(rootA, "Series", "Ch1.cbz"))],
            libraryRoots: [rootA]
        );
        string?[] roots = [rootA, null];
        int reloadCalls = 0;

        OriginalArchiveIndex result = await ChapterMergeLibraryMutation.LoadFreshUnderHeldGateAsync(
            wider,
            roots,
            _ =>
            {
                Interlocked.Increment(ref reloadCalls);
                return Task.FromResult<OriginalArchiveIndex?>(exact);
            },
            "merge chapter parts",
            NullLogger.Instance,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(1, reloadCalls);
        Assert.Same(exact, result);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ChapterMergeLibraryMutation_LoadFreshUnderHeldGate_WithWiderSnapshotAndNullReload_Throws()
    {
        string rootA = Path.Combine(_tempDir, "merge-load-wider-null-a");
        string rootB = Path.Combine(_tempDir, "merge-load-wider-null-b");
        Directory.CreateDirectory(rootA);
        Directory.CreateDirectory(rootB);
        Chapter chapter = CreateChapter(rootA);
        OriginalArchiveIndex wider = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(chapter.Id, Path.Combine(rootA, "Series", "Ch1.cbz"))],
            libraryRoots: [rootA, rootB]
        );
        string?[] roots = [rootA, null];
        int reloadCalls = 0;

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () =>
                ChapterMergeLibraryMutation.LoadFreshUnderHeldGateAsync(
                    wider,
                    roots,
                    _ =>
                    {
                        Interlocked.Increment(ref reloadCalls);
                        return Task.FromResult<OriginalArchiveIndex?>(null);
                    },
                    "merge chapter parts",
                    NullLogger.Instance,
                    TestContext.Current.CancellationToken
                )
        );

        Assert.Equal(1, reloadCalls);
        Assert.Contains("no complete fresh original archive index", exception.Message);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ChapterMergeLibraryMutation_LoadFreshUnderHeldGate_WithExactRootSnapshot_ReturnsWithoutReload()
    {
        string root = Path.Combine(_tempDir, "merge-load-exact");
        Directory.CreateDirectory(root);
        Chapter chapter = CreateChapter(root);
        OriginalArchiveIndex exact = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(chapter.Id, Path.Combine(root, "Series", "Ch1.cbz"))],
            libraryRoots: [root]
        );
        int reloadCalls = 0;

        OriginalArchiveIndex result = await ChapterMergeLibraryMutation.LoadFreshUnderHeldGateAsync(
            exact,
            [root, null],
            _ =>
            {
                Interlocked.Increment(ref reloadCalls);
                return Task.FromResult<OriginalArchiveIndex?>(null);
            },
            "merge chapter parts",
            NullLogger.Instance,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(0, reloadCalls);
        Assert.Same(exact, result);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ChapterMergeLibraryMutation_LoadFreshUnderHeldGate_WithReversedRootOrder_ReturnsSnapshotWithoutReload()
    {
        string rootA = Path.Combine(_tempDir, "merge-load-reversed-a");
        string rootB = Path.Combine(_tempDir, "merge-load-reversed-b");
        Directory.CreateDirectory(rootA);
        Directory.CreateDirectory(rootB);
        Chapter chapter = CreateChapter(rootA);
        OriginalArchiveIndex exact = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(chapter.Id, Path.Combine(rootA, "Series", "Ch1.cbz"))],
            libraryRoots: [rootA, rootB]
        );
        int reloadCalls = 0;

        OriginalArchiveIndex result = await ChapterMergeLibraryMutation.LoadFreshUnderHeldGateAsync(
            exact,
            [rootB, rootA, null],
            _ =>
            {
                Interlocked.Increment(ref reloadCalls);
                return Task.FromResult<OriginalArchiveIndex?>(null);
            },
            "merge chapter parts",
            NullLogger.Instance,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(0, reloadCalls);
        Assert.Same(exact, result);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ChapterMergeLibraryMutation_LoadFreshUnderHeldGate_WithWiderSnapshotAndReloadReturningReversedExactRoots_Succeeds()
    {
        string rootA = Path.Combine(_tempDir, "merge-load-wider-reversed-a");
        string rootB = Path.Combine(_tempDir, "merge-load-wider-reversed-b");
        string extraRoot = Path.Combine(_tempDir, "merge-load-wider-reversed-extra");
        Directory.CreateDirectory(rootA);
        Directory.CreateDirectory(rootB);
        Directory.CreateDirectory(extraRoot);
        Chapter chapter = CreateChapter(rootA);
        OriginalArchiveIndex wider = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(chapter.Id, Path.Combine(rootA, "Series", "Ch1.cbz"))],
            libraryRoots: [rootA, rootB, extraRoot]
        );
        OriginalArchiveIndex reloaded = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(chapter.Id, Path.Combine(rootA, "Series", "Ch1.cbz"))],
            libraryRoots: [rootB, rootA]
        );
        string?[] roots = [rootA, rootB, null];
        int reloadCalls = 0;

        OriginalArchiveIndex result = await ChapterMergeLibraryMutation.LoadFreshUnderHeldGateAsync(
            wider,
            roots,
            _ =>
            {
                Interlocked.Increment(ref reloadCalls);
                return Task.FromResult<OriginalArchiveIndex?>(reloaded);
            },
            "merge chapter parts",
            NullLogger.Instance,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(1, reloadCalls);
        Assert.Same(reloaded, result);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ChapterMergeLibraryMutation_LoadFreshUnderHeldGate_WithStaleExactRootSnapshot_Reloads()
    {
        string root = Path.Combine(_tempDir, "merge-load-stale");
        Directory.CreateDirectory(root);
        Chapter chapter = CreateChapter(root);
        OriginalArchiveIndex stale = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(chapter.Id, Path.Combine(root, "Series", "Ch1.cbz"))],
            libraryRoots: [root]
        );
        LibraryArchiveMutationGate.MarkLibraryMutated([root]);
        OriginalArchiveIndex fresh = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(chapter.Id, Path.Combine(root, "Series", "Ch1.cbz"))],
            libraryRoots: [root]
        );
        int reloadCalls = 0;

        OriginalArchiveIndex result = await ChapterMergeLibraryMutation.LoadFreshUnderHeldGateAsync(
            stale,
            [root, null],
            _ =>
            {
                Interlocked.Increment(ref reloadCalls);
                return Task.FromResult<OriginalArchiveIndex?>(fresh);
            },
            "merge chapter parts",
            NullLogger.Instance,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(1, reloadCalls);
        Assert.Same(fresh, result);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ChapterMergeLibraryMutation_LoadFreshUnderHeldGate_WithWiderReloadResult_Throws()
    {
        string rootA = Path.Combine(_tempDir, "merge-load-wider-reload-a");
        string rootB = Path.Combine(_tempDir, "merge-load-wider-reload-b");
        Directory.CreateDirectory(rootA);
        Directory.CreateDirectory(rootB);
        Chapter chapter = CreateChapter(rootA);
        OriginalArchiveIndex wider = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(chapter.Id, Path.Combine(rootA, "Series", "Ch1.cbz"))],
            libraryRoots: [rootA, rootB]
        );
        string?[] roots = [rootA, null];
        int reloadCalls = 0;

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () =>
                ChapterMergeLibraryMutation.LoadFreshUnderHeldGateAsync(
                    wider,
                    roots,
                    _ =>
                    {
                        Interlocked.Increment(ref reloadCalls);
                        return Task.FromResult<OriginalArchiveIndex?>(wider);
                    },
                    "merge chapter parts",
                    NullLogger.Instance,
                    TestContext.Current.CancellationToken
                )
        );

        Assert.Equal(1, reloadCalls);
        Assert.Contains("no complete fresh original archive index", exception.Message);
        Assert.Contains("different library root set", exception.Message);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryAcquireAsync_WithoutReuseOptIn_InvokesLoaderEvenWhenSuppliedSnapshotIsValid()
    {
        string root = Path.Combine(_tempDir, "session-reuse-opt-in-required");
        Directory.CreateDirectory(root);
        Chapter chapter = CreateChapter(root);
        OriginalArchiveIndex supplied = OriginalArchiveIndex.FromSingleChapter(chapter, root);
        int loaderCalls = 0;
        OriginalArchiveIndex? loaded = null;

        LibraryMutationSession? session = await LibraryMutationSession.TryAcquireAsync(
            [root],
            supplied,
            freshOriginalsLoader: _ =>
            {
                Interlocked.Increment(ref loaderCalls);
                loaded = OriginalArchiveIndex.FromEntries(
                    [new OriginalArchiveEntry(chapter.Id, Path.Combine(root, "Series", "Ch1.cbz"))],
                    libraryRoots: [root]
                );
                return Task.FromResult(loaded);
            },
            NullLogger.Instance,
            TestContext.Current.CancellationToken
        );

        Assert.NotNull(session);
        Assert.Equal(1, loaderCalls);
        Assert.NotNull(loaded);
        Assert.Same(loaded, session!.Index);
        Assert.NotSame(supplied, session.Index);
        await session.DisposeAsync();
        Assert.False(LibraryArchiveMutationGate.IsTracked(root));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryAcquireAsync_FailsClosedOnStaleUnversionedAndIncompleteSnapshots()
    {
        string root = Path.Combine(_tempDir, "session-reject");
        Directory.CreateDirectory(root);
        Chapter chapter = CreateChapter(root);
        OriginalArchiveIndex stale = OriginalArchiveIndex.FromSingleChapter(chapter, root);
        LibraryArchiveMutationGate.MarkLibraryMutated([root]);

        LibraryMutationSession? staleSession = await LibraryMutationSession.TryAcquireAsync(
            [root],
            stale,
            freshOriginalsLoader: null,
            NullLogger.Instance,
            TestContext.Current.CancellationToken
        );
        Assert.Null(staleSession);
        Assert.True(stale.IsStale);
        Assert.False(LibraryArchiveMutationGate.IsTracked(root));

        OriginalArchiveIndex unversioned = OriginalArchiveIndex.FromEntries([
            new OriginalArchiveEntry(1, Path.Combine(root, "Series", "Ch1.cbz")),
        ]);
        Assert.Null(
            await LibraryMutationSession.TryAcquireAsync(
                [root],
                unversioned,
                freshOriginalsLoader: null,
                NullLogger.Instance,
                TestContext.Current.CancellationToken
            )
        );
        Assert.False(LibraryArchiveMutationGate.IsTracked(root));

        OriginalArchiveIndex incomplete = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(1, Path.Combine(root, "Series", "Ch1.cbz"))],
            isComplete: false,
            failureReason: "database unavailable",
            libraryRoots: [root]
        );
        Assert.Null(
            await LibraryMutationSession.TryAcquireAsync(
                [root],
                incomplete,
                freshOriginalsLoader: null,
                NullLogger.Instance,
                TestContext.Current.CancellationToken
            )
        );
        Assert.False(LibraryArchiveMutationGate.IsTracked(root));
        Assert.Null(
            await LibraryMutationSession.TryAcquireAsync(
                [root],
                snapshot: null,
                freshOriginalsLoader: _ => Task.FromResult(unversioned),
                NullLogger.Instance,
                TestContext.Current.CancellationToken
            )
        );
        Assert.False(LibraryArchiveMutationGate.IsTracked(root));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryAcquireAsync_SnapshotMissingRequiredRootCoverage_RefusesAndReleasesGate()
    {
        string rootA = Path.Combine(_tempDir, "session-coverage-a");
        string rootB = Path.Combine(_tempDir, "session-coverage-b");
        Directory.CreateDirectory(rootA);
        Directory.CreateDirectory(rootB);
        Chapter chapter = CreateChapter(rootA);
        OriginalArchiveIndex partialCoverage = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(chapter.Id, Path.Combine(rootA, "Old", "Ch.cbz"))],
            libraryRoots: [rootA]
        );

        Assert.Null(
            await LibraryMutationSession.TryAcquireAsync(
                [rootA, rootB],
                partialCoverage,
                freshOriginalsLoader: null,
                NullLogger.Instance,
                TestContext.Current.CancellationToken
            )
        );
        Assert.False(LibraryArchiveMutationGate.IsTracked(rootA));
        Assert.False(LibraryArchiveMutationGate.IsTracked(rootB));

        Assert.Null(
            await LibraryMutationSession.TryAcquireAsync(
                [rootA, rootB],
                snapshot: null,
                freshOriginalsLoader: _ => Task.FromResult(partialCoverage),
                NullLogger.Instance,
                TestContext.Current.CancellationToken
            )
        );
        Assert.False(LibraryArchiveMutationGate.IsTracked(rootA));
        Assert.False(LibraryArchiveMutationGate.IsTracked(rootB));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryAcquire_Sync_FailsClosedWhileGateHeldAndValidatesStaleSnapshot()
    {
        string root = Path.Combine(_tempDir, "session-sync");
        Directory.CreateDirectory(root);
        Chapter chapter = CreateChapter(root);
        using LibraryMutationBatch held = await LibraryArchiveMutationGate.AcquireBatchAsync(
            [root],
            TestContext.Current.CancellationToken
        );

        LibraryMutationSession? busy = LibraryMutationSession.TryAcquire(
            [root],
            OriginalArchiveIndex.FromSingleChapter(chapter, root),
            freshOriginalsLoader: null,
            NullLogger.Instance
        );
        Assert.Null(busy);

        held.Dispose();

        OriginalArchiveIndex stale = OriginalArchiveIndex.FromSingleChapter(chapter, root);
        LibraryArchiveMutationGate.MarkLibraryMutated([root]);
        Assert.Null(
            LibraryMutationSession.TryAcquire(
                [root],
                stale,
                freshOriginalsLoader: null,
                NullLogger.Instance
            )
        );
        Assert.True(stale.IsStale);
        Assert.False(LibraryArchiveMutationGate.IsTracked(root));

        LibraryMutationSession? current = LibraryMutationSession.TryAcquire(
            [root],
            OriginalArchiveIndex.FromSingleChapter(chapter, root),
            freshOriginalsLoader: null,
            NullLogger.Instance
        );
        Assert.NotNull(current);
        Assert.True(LibraryArchiveMutationGate.IsTracked(root));
        current!.Dispose();
        Assert.False(LibraryArchiveMutationGate.IsTracked(root));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Session_HeldGateMoveAndDeleteDoNotDeadlockAndPublishVersionOnce()
    {
        string root = Path.Combine(_tempDir, "session-held-ops");
        Directory.CreateDirectory(root);
        string originalPath = Path.Combine(root, "Series", "Original.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
        await File.WriteAllTextAsync(
            originalPath,
            "original",
            TestContext.Current.CancellationToken
        );
        string sourcePath = Path.Combine(root, "Series", "Source.cbz");
        string targetPath = Path.Combine(root, "Series", "Target.cbz");
        await File.WriteAllTextAsync(sourcePath, "source", TestContext.Current.CancellationToken);
        string victimPath = Path.Combine(root, "Series", "Victim.cbz");
        await File.WriteAllTextAsync(victimPath, "victim", TestContext.Current.CancellationToken);
        Chapter chapter = CreateChapter(root, originalPath);
        long before = MutationGateTestSupport.Version([root]);

        LibraryMutationSession? session = await LibraryMutationSession.TryAcquireAsync(
            [root],
            OriginalArchiveIndex
                .FromSingleChapter(chapter, root)
                .WithEntries([new OriginalArchiveEntry(chapter.Id, originalPath)]),
            freshOriginalsLoader: null,
            NullLogger.Instance,
            TestContext.Current.CancellationToken
        );
        Assert.NotNull(session);

        ArchiveDecision move = await session!
            .MoveFileWithHeldGateAsync(
                new GenericFileSystem(),
                sourcePath,
                targetPath,
                root,
                NullLogger.Instance,
                ownerChapterId: chapter.Id,
                operationTargetsOwnOriginal: false,
                cancellationToken: TestContext.Current.CancellationToken,
                invalidateProtectedOriginals: false
            )
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(ArchiveMutationDecision.Proceed, move.Action);
        Assert.Equal(1, LibraryArchiveMutationGate.ReferencesFor(root));

        // The nested delete must reuse the same held batch rather than re-acquiring the
        // non-reentrant library gate or library mutation core.
        ArchiveDecision delete = await session
            .DeleteFileWithHeldGateAsync(
                victimPath,
                root,
                NullLogger.Instance,
                ownerChapterId: chapter.Id,
                operationTargetsOwnOriginal: false,
                cancellationToken: TestContext.Current.CancellationToken,
                invalidateProtectedOriginals: false
            )
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(ArchiveMutationDecision.Proceed, delete.Action);
        Assert.Equal(1, LibraryArchiveMutationGate.ReferencesFor(root));
        Assert.Equal(before, MutationGateTestSupport.Version([root]));

        session.Dispose();
        Assert.False(LibraryArchiveMutationGate.IsTracked(root));
        Assert.Equal(before + 1, MutationGateTestSupport.Version([root]));
    }

    private Chapter CreateChapter(string root, string? originalPath = null)
    {
        var library = new Library
        {
            Id = 1,
            Name = "SessionLib",
            NotUpscaledLibraryPath = root,
        };
        var manga = new Manga
        {
            Id = 1,
            PrimaryTitle = "Series",
            Library = library,
        };
        return new Chapter
        {
            Id = 1,
            FileName = "Ch1.cbz",
            RelativePath = originalPath is null
                ? Path.Combine("Series", "Ch1.cbz")
                : Path.Combine("Series", "Original.cbz"),
            Manga = manga,
        };
    }
}
