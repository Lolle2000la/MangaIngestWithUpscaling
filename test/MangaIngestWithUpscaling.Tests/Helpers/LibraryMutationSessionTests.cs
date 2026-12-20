using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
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
