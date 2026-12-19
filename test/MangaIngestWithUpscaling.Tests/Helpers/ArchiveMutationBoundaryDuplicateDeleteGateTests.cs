using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Helpers;

/// <summary>
/// Deterministic coverage for the fail-closed library gating of
/// <see cref="ArchiveMutationBoundary.TryDeleteDuplicateFile" />: a duplicate delete must never run
/// without a library gate/batch, a current versioned root-covering snapshot (or a fresh loader run
/// under the gates), and a mutation mark before touching files.
/// </summary>
public class ArchiveMutationBoundaryDuplicateDeleteGateTests : IDisposable
{
    private readonly ILogger _logger = Substitute.For<ILogger>();
    private readonly string _tempDir;

    public ArchiveMutationBoundaryDuplicateDeleteGateTests()
    {
        _tempDir = Directory.CreateTempSubdirectory("duplicate-delete-gate-").FullName;
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task WithHeldBatchButNullSnapshot_RefusesAndPreservesBothWithoutMarkingBatch()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string root = CreateRoot("missing-snapshot");
        string originalPath = CreateFile(
            root,
            Path.Combine("Series", "Original.cbz"),
            "original"u8.ToArray()
        );
        string source = CreateFile(
            root,
            Path.Combine("Series", "DuplicateA.cbz"),
            "duplicate"u8.ToArray()
        );
        string target = CreateFile(
            root,
            Path.Combine("Series", "DuplicateB.cbz"),
            "duplicate"u8.ToArray()
        );
        long versionBefore = LibraryArchiveMutationGate.GetMutationVersion([root]);

        await using LibraryMutationBatch held = await LibraryArchiveMutationGate.AcquireBatchAsync(
            [root],
            ct
        );
        int referencesBefore = LibraryArchiveMutationGate.ReferencesFor(root);

        bool deleted = ArchiveMutationBoundary.TryDeleteDuplicateFile(
            source,
            target,
            _logger,
            protectedOriginals: null,
            ownerChapterId: 1,
            operationTargetsOwnOriginal: false,
            cancellationToken: ct,
            libraryRoot: root,
            freshOriginalsLoader: null,
            heldLibraryBatch: held
        );

        Assert.False(deleted);
        Assert.True(File.Exists(source));
        Assert.True(File.Exists(target));
        Assert.True(File.Exists(originalPath));
        Assert.False(held.MutationStarted);
        Assert.Equal(referencesBefore, LibraryArchiveMutationGate.ReferencesFor(root));
        Assert.Equal(versionBefore, LibraryArchiveMutationGate.GetMutationVersion([root]));
        Assert.False(held.MutationVersionPublished);

        await held.DisposeAsync();
        Assert.False(held.MutationVersionPublished);
        Assert.Equal(versionBefore, LibraryArchiveMutationGate.GetMutationVersion([root]));
        Assert.False(LibraryArchiveMutationGate.IsTracked(root));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task WithStaleSnapshotAndHeldBatch_RefusesInvalidatesAndPreservesBoth()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string root = CreateRoot("stale-snapshot");
        string originalPath = CreateFile(
            root,
            Path.Combine("Series", "Original.cbz"),
            "original"u8.ToArray()
        );
        string source = CreateFile(
            root,
            Path.Combine("Series", "StaleA.cbz"),
            "duplicate"u8.ToArray()
        );
        string target = CreateFile(
            root,
            Path.Combine("Series", "StaleB.cbz"),
            "duplicate"u8.ToArray()
        );
        OriginalArchiveIndex staleSnapshot = CreateIndex(root, originalPath);
        LibraryArchiveMutationGate.MarkLibraryMutated([root]);
        long versionAfterEpoch = LibraryArchiveMutationGate.GetMutationVersion([root]);

        await using LibraryMutationBatch held = await LibraryArchiveMutationGate.AcquireBatchAsync(
            [root],
            ct
        );
        bool deleted = ArchiveMutationBoundary.TryDeleteDuplicateFile(
            source,
            target,
            _logger,
            protectedOriginals: staleSnapshot,
            ownerChapterId: 1,
            operationTargetsOwnOriginal: false,
            cancellationToken: ct,
            libraryRoot: root,
            freshOriginalsLoader: null,
            heldLibraryBatch: held
        );

        Assert.False(deleted);
        Assert.True(staleSnapshot.IsStale);
        Assert.False(held.MutationStarted);
        Assert.True(File.Exists(source));
        Assert.True(File.Exists(target));
        Assert.Equal(versionAfterEpoch, LibraryArchiveMutationGate.GetMutationVersion([root]));

        await held.DisposeAsync();
        Assert.Equal(versionAfterEpoch, LibraryArchiveMutationGate.GetMutationVersion([root]));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task WithFreshLoaderUnderGate_SucceedsAndPublishesVersionWhileGateHeld()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string root = CreateRoot("fresh-loader");
        string originalPath = CreateFile(
            root,
            Path.Combine("Series", "Original.cbz"),
            "original"u8.ToArray()
        );
        string source = CreateFile(
            root,
            Path.Combine("Series", "FreshA.cbz"),
            "duplicate"u8.ToArray()
        );
        string target = CreateFile(
            root,
            Path.Combine("Series", "FreshB.cbz"),
            "duplicate"u8.ToArray()
        );
        long versionBefore = LibraryArchiveMutationGate.GetMutationVersion([root]);
        bool libraryGateHeldInLoader = false;
        bool chapterGateHeldInLoader = false;

        await using LibraryMutationBatch held = await LibraryArchiveMutationGate.AcquireBatchAsync(
            [root],
            ct
        );
        bool deleted = ArchiveMutationBoundary.TryDeleteDuplicateFile(
            source,
            target,
            _logger,
            protectedOriginals: null,
            ownerChapterId: 1,
            operationTargetsOwnOriginal: false,
            cancellationToken: ct,
            libraryRoot: root,
            freshOriginalsLoader: () =>
            {
                libraryGateHeldInLoader = LibraryArchiveMutationGate.ReferencesFor(root) >= 1;
                chapterGateHeldInLoader =
                    ChapterArchiveWriteGate.IsTracked(source)
                    && ChapterArchiveWriteGate.IsTracked(target);
                return CreateIndex(root, originalPath);
            },
            heldLibraryBatch: held
        );

        Assert.True(deleted);
        Assert.True(libraryGateHeldInLoader);
        Assert.True(chapterGateHeldInLoader);
        Assert.True(held.MutationStarted);
        Assert.False(File.Exists(source));
        Assert.True(File.Exists(target));
        Assert.Equal("duplicate"u8.ToArray(), File.ReadAllBytes(target));
        Assert.Equal(versionBefore, LibraryArchiveMutationGate.GetMutationVersion([root]));
        Assert.False(held.MutationVersionPublished);

        await held.DisposeAsync();
        Assert.True(held.MutationVersionPublished);
        Assert.Equal(versionBefore + 1, LibraryArchiveMutationGate.GetMutationVersion([root]));
        Assert.False(LibraryArchiveMutationGate.IsTracked(root));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task WhenMoveFailsAfterMarkingWithOwnedBatch_PublishesVersionAndPreservesBoth()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string root = CreateRoot("partial-failure");
        string originalPath = CreateFile(
            root,
            Path.Combine("Series", "Original.cbz"),
            "original"u8.ToArray()
        );
        string source = CreateFile(
            root,
            Path.Combine("Series", "PartialA.cbz"),
            "duplicate"u8.ToArray()
        );
        string target = CreateFile(
            root,
            Path.Combine("Series", "PartialB.cbz"),
            "duplicate"u8.ToArray()
        );
        long versionBefore = LibraryArchiveMutationGate.GetMutationVersion([root]);
        IFileSystem failingMove = Substitute.For<IFileSystem>();
        failingMove
            .When(fs => fs.Move(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>()))
            .Do(_ => throw new IOException("injected move failure"));

        bool deleted = ArchiveMutationBoundary.TryDeleteDuplicateFile(
            source,
            target,
            _logger,
            protectedOriginals: null,
            ownerChapterId: 1,
            operationTargetsOwnOriginal: false,
            cancellationToken: ct,
            fileSystem: failingMove,
            libraryRoot: root,
            freshOriginalsLoader: () => CreateIndex(root, originalPath),
            heldLibraryBatch: null
        );

        Assert.False(deleted);
        Assert.True(File.Exists(source));
        Assert.True(File.Exists(target));
        Assert.Equal(versionBefore + 1, LibraryArchiveMutationGate.GetMutationVersion([root]));
        Assert.False(LibraryArchiveMutationGate.IsTracked(root));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task WithWrongRootHeldBatch_RefusesAndPreservesBoth()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string root = CreateRoot("wrong-root-a");
        string otherRoot = CreateRoot("wrong-root-b");
        string originalPath = CreateFile(
            root,
            Path.Combine("Series", "Original.cbz"),
            "original"u8.ToArray()
        );
        string source = CreateFile(
            root,
            Path.Combine("Series", "WrongRootA.cbz"),
            "duplicate"u8.ToArray()
        );
        string target = CreateFile(
            root,
            Path.Combine("Series", "WrongRootB.cbz"),
            "duplicate"u8.ToArray()
        );
        OriginalArchiveIndex snapshot = CreateIndex(root, originalPath);
        long otherVersionBefore = LibraryArchiveMutationGate.GetMutationVersion([otherRoot]);

        await using LibraryMutationBatch held = await LibraryArchiveMutationGate.AcquireBatchAsync(
            [otherRoot],
            ct
        );
        bool deleted = ArchiveMutationBoundary.TryDeleteDuplicateFile(
            source,
            target,
            _logger,
            protectedOriginals: snapshot,
            ownerChapterId: 1,
            operationTargetsOwnOriginal: false,
            cancellationToken: ct,
            libraryRoot: root,
            freshOriginalsLoader: null,
            heldLibraryBatch: held
        );

        Assert.False(deleted);
        Assert.False(held.MutationStarted);
        Assert.True(File.Exists(source));
        Assert.True(File.Exists(target));
        Assert.Equal(
            otherVersionBefore,
            LibraryArchiveMutationGate.GetMutationVersion([otherRoot])
        );
        await held.DisposeAsync();
        Assert.Equal(
            otherVersionBefore,
            LibraryArchiveMutationGate.GetMutationVersion([otherRoot])
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task WithoutLibraryRoot_RefusesAndPreservesBoth()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string root = CreateRoot("no-root");
        string originalPath = CreateFile(
            root,
            Path.Combine("Series", "Original.cbz"),
            "original"u8.ToArray()
        );
        string source = CreateFile(
            root,
            Path.Combine("Series", "NoRootA.cbz"),
            "duplicate"u8.ToArray()
        );
        string target = CreateFile(
            root,
            Path.Combine("Series", "NoRootB.cbz"),
            "duplicate"u8.ToArray()
        );
        OriginalArchiveIndex snapshot = CreateIndex(root, originalPath);

        bool deleted = ArchiveMutationBoundary.TryDeleteDuplicateFile(
            source,
            target,
            _logger,
            protectedOriginals: snapshot,
            ownerChapterId: 1,
            operationTargetsOwnOriginal: false,
            cancellationToken: ct,
            libraryRoot: null,
            freshOriginalsLoader: null,
            heldLibraryBatch: null
        );

        Assert.False(deleted);
        Assert.True(File.Exists(source));
        Assert.True(File.Exists(target));
    }

    private string CreateRoot(string name)
    {
        string root = Path.Combine(_tempDir, name);
        Directory.CreateDirectory(root);
        return root;
    }

    private static string CreateFile(string root, string relativePath, byte[] bytes)
    {
        string path = Path.Combine(root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static OriginalArchiveIndex CreateIndex(string root, params string[] protectedPaths) =>
        OriginalArchiveIndex.FromEntries(
            protectedPaths.Select(path => new OriginalArchiveEntry(1, path)),
            isComplete: true,
            libraryRoots: [root]
        );
}
