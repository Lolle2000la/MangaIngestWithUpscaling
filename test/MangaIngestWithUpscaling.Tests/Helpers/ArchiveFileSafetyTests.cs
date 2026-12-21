using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Helpers;

public class ArchiveFileSafetyTests : IDisposable
{
    private readonly ILogger _logger = Substitute.For<ILogger>();
    private readonly string _tempDir;

    public ArchiveFileSafetyTests()
    {
        _tempDir = Directory.CreateTempSubdirectory("archive-file-safety-test-").FullName;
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
    public void PathsEqual_NormalizesTrailingSeparatorsAndRelativeSegments()
    {
        string path = Path.Combine(_tempDir, "a", "b", "file.cbz");

        Assert.True(ArchiveFileSafety.PathsEqual(path, path + Path.DirectorySeparatorChar));
        Assert.True(
            ArchiveFileSafety.PathsEqual(Path.Combine(_tempDir, "a", ".", "b", "file.cbz"), path)
        );
        Assert.False(
            ArchiveFileSafety.PathsEqual(path, Path.Combine(_tempDir, "a", "b", "other.cbz"))
        );
        Assert.True(
            ArchiveFileSafety.PathsEqual(
                Path.Combine(_tempDir, "A", "B", "FILE.CBZ"),
                Path.Combine(_tempDir, "a", "b", "file.cbz")
            ),
            "Path equality is conservative and case-insensitive on every OS."
        );
        Assert.True(ArchiveFileSafety.PathsEqual(null, null));
        Assert.False(ArchiveFileSafety.PathsEqual(path, null));
        Assert.False(ArchiveFileSafety.PathsEqual("bad\0path", path));
        Assert.False(ArchiveFileSafety.PathsAreLexicallyEqual("", ""));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task FilesAreByteIdentical_ReturnsFalseForDifferentOrMissingFilesAndNeverThrows()
    {
        string left = Path.Combine(_tempDir, "left.cbz");
        string right = Path.Combine(_tempDir, "right.cbz");
        await File.WriteAllBytesAsync(
            left,
            "same-bytes"u8.ToArray(),
            TestContext.Current.CancellationToken
        );
        await File.WriteAllBytesAsync(
            right,
            "same-bytes"u8.ToArray(),
            TestContext.Current.CancellationToken
        );

        Assert.True(ArchiveFileSafety.FilesAreByteIdentical(left, right));

        await File.WriteAllBytesAsync(
            right,
            "diff-bytes"u8.ToArray(),
            TestContext.Current.CancellationToken
        );
        Assert.False(ArchiveFileSafety.FilesAreByteIdentical(left, right));
        Assert.False(
            ArchiveFileSafety.FilesAreByteIdentical(left, Path.Combine(_tempDir, "missing.cbz"))
        );
        Assert.False(ArchiveFileSafety.FilesAreByteIdentical(left, _tempDir));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ResolvePhysicalPath_ResolvesDirectoryAndFileSymlinksAndFallsBackForMissingPaths()
    {
        string realDirectory = Path.Combine(_tempDir, "real");
        Directory.CreateDirectory(realDirectory);
        string realFile = Path.Combine(realDirectory, "chapter.cbz");
        File.WriteAllBytes(realFile, "archive"u8.ToArray());
        string directoryLink = Path.Combine(_tempDir, "linked-dir");
        string fileLink = Path.Combine(realDirectory, "linked-file.cbz");
        if (!TryCreateLink(() => Directory.CreateSymbolicLink(directoryLink, realDirectory)))
        {
            Assert.Skip("Symbolic links are not supported in this environment.");
        }

        if (!TryCreateLink(() => File.CreateSymbolicLink(fileLink, realFile)))
        {
            Assert.Skip("Symbolic links are not supported in this environment.");
        }

        string viaDirectoryLink = Path.Combine(directoryLink, "chapter.cbz");
        Assert.True(
            ArchiveFileSafety.PathsEqual(
                ArchiveFileSafety.ResolvePhysicalPath(viaDirectoryLink),
                realFile
            )
        );
        Assert.True(
            ArchiveFileSafety.PathsEqual(ArchiveFileSafety.ResolvePhysicalPath(fileLink), realFile)
        );

        string missing = Path.Combine(directoryLink, "missing.cbz");
        Assert.True(
            ArchiveFileSafety.PathsEqual(
                ArchiveFileSafety.ResolvePhysicalPath(missing),
                Path.Combine(realDirectory, "missing.cbz")
            )
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void PathIdentity_DetectsDirectoryAndFileSymlinkAliases()
    {
        string realDirectory = Path.Combine(_tempDir, "real");
        Directory.CreateDirectory(realDirectory);
        string realFile = Path.Combine(realDirectory, "chapter.cbz");
        File.WriteAllBytes(realFile, "archive"u8.ToArray());
        string directoryLink = Path.Combine(_tempDir, "linked-dir");
        string fileLink = Path.Combine(realDirectory, "linked-file.cbz");
        if (!TryCreateLink(() => Directory.CreateSymbolicLink(directoryLink, realDirectory)))
        {
            Assert.Skip("Symbolic links are not supported in this environment.");
        }

        if (!TryCreateLink(() => File.CreateSymbolicLink(fileLink, realFile)))
        {
            Assert.Skip("Symbolic links are not supported in this environment.");
        }

        string viaDirectoryLink = Path.Combine(directoryLink, "chapter.cbz");
        Assert.False(ArchiveFileSafety.PathsAreLexicallyEqual(viaDirectoryLink, realFile));
        Assert.True(
            ArchiveFileSafety.PathsEqual(viaDirectoryLink, realFile),
            "Conservative path equality resolves symlinked components."
        );
        Assert.True(ArchiveFileSafety.IsProvenSameEntry(viaDirectoryLink, realFile));
        Assert.True(ArchiveFileSafety.IsProvenSameEntry(fileLink, realFile));
        Assert.True(ArchiveFileSafety.IsProvenSameEntry(realFile, realFile));
        Assert.False(
            ArchiveFileSafety.IsProvenSameEntry(realFile, Path.Combine(_tempDir, "unrelated.cbz"))
        );
        Assert.True(
            ArchiveFileSafety.IsDefinitelyDistinctEntry(
                realFile,
                Path.Combine(_tempDir, "unrelated.cbz")
            )
        );
        Assert.False(
            ArchiveFileSafety.MayReferToSamePath(realFile, Path.Combine(_tempDir, "unrelated.cbz"))
        );
        // Fail closed: an unknown identity must not be treated as distinct by deletion callers.
        Assert.True(ArchiveFileSafety.MayReferToSamePath(realFile, null));
        Assert.True(ArchiveFileSafety.MayReferToSamePath(null, realFile));
        Assert.True(ArchiveFileSafety.MayReferToSamePath(null, null));
        Assert.True(ArchiveFileSafety.MayReferToSamePath("", realFile));
        Assert.False(ArchiveFileSafety.IsProvenSameEntry(realFile, null));
        Assert.False(ArchiveFileSafety.IsProvenSameEntry(null, null));
        Assert.False(ArchiveFileSafety.IsDefinitelyDistinctEntry(viaDirectoryLink, realFile));
        Assert.False(ArchiveFileSafety.IsDefinitelyDistinctEntry(realFile, null));
        Assert.True(
            ArchiveFileSafety.IsDefinitelyDistinctPhysicalFile(
                realFile,
                Path.Combine(_tempDir, "unrelated.cbz")
            )
        );

        Assert.Equal(
            PathIdentity.Same,
            ArchiveFileSafety.ClassifyPathIdentity(viaDirectoryLink, realFile)
        );
        Assert.Equal(PathIdentity.Same, ArchiveFileSafety.ClassifyPathIdentity(fileLink, realFile));
        Assert.Equal(
            PathIdentity.Different,
            ArchiveFileSafety.ClassifyPathIdentity(
                realFile,
                Path.Combine(_tempDir, "unrelated.cbz")
            )
        );
        Assert.Equal(PathIdentity.Unknown, ArchiveFileSafety.ClassifyPathIdentity(realFile, null));
        Assert.Equal(PathIdentity.Unknown, ArchiveFileSafety.ClassifyPathIdentity(null, null));
        Assert.Equal(PathIdentity.Unknown, ArchiveFileSafety.ClassifyPathIdentity("", realFile));
        Assert.Equal(
            PathIdentity.Unknown,
            ArchiveFileSafety.ClassifyPathIdentity("bad\0path", realFile)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CaseOnlyVariants_WhenBothExistingDistinctFiles_AreDifferentAndNotAliased()
    {
        string lower = Path.Combine(_tempDir, "chapter.cbz");
        string upper = Path.Combine(_tempDir, "Chapter.cbz");
        byte[] lowerBytes = "lower-bytes"u8.ToArray();
        byte[] upperBytes = "upper-bytes"u8.ToArray();
        await File.WriteAllBytesAsync(lower, lowerBytes, TestContext.Current.CancellationToken);
        try
        {
            await File.WriteAllBytesAsync(upper, upperBytes, TestContext.Current.CancellationToken);
        }
        catch (IOException)
        {
            Assert.Skip("This file system does not support case-variant sibling files.");
        }

        if (
            File.ReadAllBytes(lower).AsSpan().SequenceEqual(File.ReadAllBytes(upper))
            || !File.ReadAllBytes(lower).AsSpan().SequenceEqual(lowerBytes)
        )
        {
            Assert.Skip("This file system is case-insensitive.");
        }

        Assert.True(File.Exists(lower));
        Assert.True(File.Exists(upper));
        Assert.False(ArchiveFileSafety.PathsAreExactlyEqual(lower, upper));
        Assert.False(ArchiveFileSafety.PathsAreLexicallyEqual(lower, upper));
        Assert.False(ArchiveFileSafety.PathsEqual(lower, upper));
        Assert.True(ArchiveFileSafety.IsDefinitelyDistinctEntry(lower, upper));
        Assert.False(ArchiveFileSafety.IsProvenSameEntry(lower, upper));
        Assert.False(ArchiveFileSafety.MayReferToSamePath(lower, upper));
        Assert.Equal(PathIdentity.Different, ArchiveFileSafety.ClassifyPathIdentity(lower, upper));

        Assert.False(ArchiveFileSafety.TryDeleteDuplicateFile(lower, upper, _logger));
        Assert.True(File.Exists(lower));
        Assert.True(File.Exists(upper));
        Assert.Equal(
            lowerBytes,
            await File.ReadAllBytesAsync(lower, TestContext.Current.CancellationToken)
        );
        Assert.Equal(
            upperBytes,
            await File.ReadAllBytesAsync(upper, TestContext.Current.CancellationToken)
        );
        Assert.Empty(
            Directory.GetFiles(_tempDir, ".miwu-delete-*.tmp", SearchOption.TopDirectoryOnly)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void CaseOnlyVariants_WhenNeitherSpellingExistsAndParentAccessible_ArePossibleAlias()
    {
        string left = Path.Combine(_tempDir, "missing.cbz");
        string right = Path.Combine(_tempDir, "MISSING.CBZ");

        Assert.Equal(
            PathIdentity.PossibleAlias,
            ArchiveFileSafety.ClassifyPathIdentity(left, right)
        );
        Assert.True(ArchiveFileSafety.PathsEqual(left, right));
        Assert.False(ArchiveFileSafety.PathsAreExactlyEqual(left, right));
        Assert.False(ArchiveFileSafety.IsProvenSameEntry(left, right));
        Assert.False(ArchiveFileSafety.IsDefinitelyDistinctEntry(left, right));
        Assert.True(ArchiveFileSafety.MayReferToSamePath(left, right));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void CaseOnlyVariants_WhenOneSpellingExistsAndOtherMissing_ArePossibleAliasNotDifferent()
    {
        string existing = Path.Combine(_tempDir, "present.cbz");
        string missingVariant = Path.Combine(_tempDir, "PRESENT.CBZ");
        File.WriteAllBytes(existing, "bytes"u8.ToArray());

        Assert.Equal(
            PathIdentity.PossibleAlias,
            ArchiveFileSafety.ClassifyPathIdentity(existing, missingVariant)
        );
        Assert.False(ArchiveFileSafety.IsDefinitelyDistinctEntry(existing, missingVariant));
        Assert.False(ArchiveFileSafety.IsProvenSameEntry(existing, missingVariant));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ClassifyPathIdentity_BrokenAndLoopingSymlinksAreUnknown()
    {
        string realFile = Path.Combine(_tempDir, "chapter.cbz");
        File.WriteAllBytes(realFile, "archive"u8.ToArray());
        string brokenLink = Path.Combine(_tempDir, "broken.cbz");
        string loopA = Path.Combine(_tempDir, "loop-a.cbz");
        string loopB = Path.Combine(_tempDir, "loop-b.cbz");
        if (
            !TryCreateLink(() =>
                File.CreateSymbolicLink(brokenLink, Path.Combine(_tempDir, "missing.cbz"))
            )
        )
        {
            Assert.Skip("Symbolic links are not supported in this environment.");
        }

        if (
            !TryCreateLink(() => File.CreateSymbolicLink(loopA, loopB))
            || !TryCreateLink(() => File.CreateSymbolicLink(loopB, loopA))
        )
        {
            Assert.Skip("Symbolic links are not supported in this environment.");
        }

        Assert.Equal(
            PathIdentity.Unknown,
            ArchiveFileSafety.ClassifyPathIdentity(brokenLink, realFile)
        );
        Assert.Equal(PathIdentity.Unknown, ArchiveFileSafety.ClassifyPathIdentity(loopA, realFile));
        Assert.Equal(PathIdentity.Unknown, ArchiveFileSafety.ClassifyPathIdentity(loopA, loopB));
        Assert.True(ArchiveFileSafety.MayReferToSamePath(brokenLink, realFile));
        Assert.False(ArchiveFileSafety.IsProvenSameEntry(brokenLink, realFile));
        Assert.False(ArchiveFileSafety.IsDefinitelyDistinctPhysicalFile(loopA, realFile));
        Assert.False(ArchiveFileSafety.PathsEqual(brokenLink, realFile));
        Assert.True(File.Exists(realFile));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryDeleteDuplicateFile_DeletesByteIdenticalDistinctSource()
    {
        string source = Path.Combine(_tempDir, "source.cbz");
        string target = Path.Combine(_tempDir, "target.cbz");
        byte[] bytes = "identical"u8.ToArray();
        await File.WriteAllBytesAsync(source, bytes, TestContext.Current.CancellationToken);
        await File.WriteAllBytesAsync(target, bytes, TestContext.Current.CancellationToken);

        bool deleted = ArchiveFileSafety.TryDeleteDuplicateFile(source, target, _logger);

        Assert.True(deleted);
        Assert.False(File.Exists(source));
        Assert.True(File.Exists(target));
        Assert.Equal(
            bytes,
            await File.ReadAllBytesAsync(target, TestContext.Current.CancellationToken)
        );
        Assert.Empty(
            Directory.GetFiles(
                Path.GetDirectoryName(source)!,
                ".miwu-delete-*.tmp",
                SearchOption.TopDirectoryOnly
            )
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryDeleteDuplicateFile_LibraryGatedContract_WithoutHeldBatchRootOrVersionedSnapshotRefuses()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string root = Path.Combine(_tempDir, "library-root");
        string otherRoot = Path.Combine(_tempDir, "other-root");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(otherRoot);
        string source = Path.Combine(root, "source.cbz");
        string target = Path.Combine(root, "target.cbz");
        byte[] bytes = "identical"u8.ToArray();
        await File.WriteAllBytesAsync(source, bytes, ct);
        await File.WriteAllBytesAsync(target, bytes, ct);

        OriginalArchiveIndex versionedSnapshot = OriginalArchiveIndex.FromEntries(
            [],
            isComplete: true,
            libraryRoots: [root]
        );
        OriginalArchiveIndex unversionedSnapshot = OriginalArchiveIndex.FromEntries(
            [],
            isComplete: true
        );
        OriginalArchiveIndex wrongRootSnapshot = OriginalArchiveIndex.FromEntries(
            [],
            isComplete: true,
            libraryRoots: [otherRoot]
        );

        Assert.False(
            ArchiveFileSafety.TryDeleteDuplicateFile(
                source,
                target,
                _logger,
                libraryRoot: null,
                heldLibraryBatch: null,
                protectedOriginals: versionedSnapshot,
                cancellationToken: ct
            )
        );

        await using LibraryMutationBatch held = await LibraryArchiveMutationGate.AcquireBatchAsync(
            [root],
            ct
        );
        Assert.False(
            ArchiveFileSafety.TryDeleteDuplicateFile(
                source,
                target,
                _logger,
                libraryRoot: root,
                heldLibraryBatch: null,
                protectedOriginals: versionedSnapshot,
                cancellationToken: ct
            )
        );
        Assert.False(
            ArchiveFileSafety.TryDeleteDuplicateFile(
                source,
                target,
                _logger,
                libraryRoot: root,
                heldLibraryBatch: held,
                protectedOriginals: null,
                cancellationToken: ct
            )
        );
        Assert.False(
            ArchiveFileSafety.TryDeleteDuplicateFile(
                source,
                target,
                _logger,
                libraryRoot: root,
                heldLibraryBatch: held,
                protectedOriginals: unversionedSnapshot,
                cancellationToken: ct
            )
        );
        Assert.False(
            ArchiveFileSafety.TryDeleteDuplicateFile(
                source,
                target,
                _logger,
                libraryRoot: root,
                heldLibraryBatch: held,
                protectedOriginals: wrongRootSnapshot,
                cancellationToken: ct
            )
        );
        Assert.False(
            ArchiveFileSafety.TryDeleteDuplicateFile(
                source,
                target,
                _logger,
                libraryRoot: otherRoot,
                heldLibraryBatch: held,
                protectedOriginals: versionedSnapshot,
                cancellationToken: ct
            )
        );
        Assert.True(File.Exists(source));
        Assert.True(File.Exists(target));
        Assert.False(held.MutationStarted);
        Assert.False(held.MutationVersionPublished);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryDeleteDuplicateFile_LibraryGatedContract_WithHeldBatchAndVersionedSnapshotDeletesAndPublishesOnDispose()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string root = Path.Combine(_tempDir, "library-gated");
        Directory.CreateDirectory(root);
        string source = Path.Combine(root, "source.cbz");
        string target = Path.Combine(root, "target.cbz");
        byte[] bytes = "identical"u8.ToArray();
        await File.WriteAllBytesAsync(source, bytes, ct);
        await File.WriteAllBytesAsync(target, bytes, ct);
        long versionBefore = MutationGateTestSupport.Version([root]);

        await using LibraryMutationBatch held = await LibraryArchiveMutationGate.AcquireBatchAsync(
            [root],
            ct
        );
        OriginalArchiveIndex snapshot = OriginalArchiveIndex.FromEntries(
            [],
            isComplete: true,
            libraryRoots: [root]
        );

        bool deleted = ArchiveFileSafety.TryDeleteDuplicateFile(
            source,
            target,
            _logger,
            libraryRoot: root,
            heldLibraryBatch: held,
            protectedOriginals: snapshot,
            sourceProtection: ArchiveMutationProtectionMode.Distinct,
            preservedTargetProtection: ArchiveMutationProtectionMode.Distinct,
            cancellationToken: ct
        );

        Assert.True(deleted);
        Assert.False(File.Exists(source));
        Assert.True(File.Exists(target));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(target, ct));
        Assert.True(snapshot.IsStale);
        Assert.True(held.MutationStarted);
        Assert.False(held.MutationVersionPublished);
        Assert.Equal(versionBefore, MutationGateTestSupport.Version([root]));

        await held.DisposeAsync();

        Assert.True(held.MutationVersionPublished);
        Assert.Equal(versionBefore + 1, MutationGateTestSupport.Version([root]));
        Assert.False(LibraryArchiveMutationGate.IsTracked(root));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryDeleteDuplicateFile_LibraryGatedContract_WithStaleSnapshotRefusesAndInvalidates()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string root = Path.Combine(_tempDir, "library-stale");
        Directory.CreateDirectory(root);
        string source = Path.Combine(root, "source.cbz");
        string target = Path.Combine(root, "target.cbz");
        byte[] bytes = "identical"u8.ToArray();
        await File.WriteAllBytesAsync(source, bytes, ct);
        await File.WriteAllBytesAsync(target, bytes, ct);
        OriginalArchiveIndex snapshot = OriginalArchiveIndex.FromEntries(
            [],
            isComplete: true,
            libraryRoots: [root]
        );
        LibraryArchiveMutationGate.MarkLibraryMutated([root]);
        long versionAfterEpoch = MutationGateTestSupport.Version([root]);

        await using LibraryMutationBatch held = await LibraryArchiveMutationGate.AcquireBatchAsync(
            [root],
            ct
        );
        bool deleted = ArchiveFileSafety.TryDeleteDuplicateFile(
            source,
            target,
            _logger,
            libraryRoot: root,
            heldLibraryBatch: held,
            protectedOriginals: snapshot,
            cancellationToken: ct
        );

        Assert.False(deleted);
        Assert.True(snapshot.IsStale);
        Assert.True(File.Exists(source));
        Assert.True(File.Exists(target));
        Assert.False(held.MutationStarted);
        Assert.False(held.MutationVersionPublished);
        Assert.Equal(versionAfterEpoch, MutationGateTestSupport.Version([root]));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryDeleteDuplicateFile_LibraryGatedContract_SourceOutsideRootTargetInsideRefusesWithoutMarkOrBump()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string root = Path.Combine(_tempDir, "library-root");
        string outside = Path.Combine(_tempDir, "outside-root");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(outside);
        string source = Path.Combine(outside, "source.cbz");
        string target = Path.Combine(root, "target.cbz");
        byte[] bytes = "identical-source-outside"u8.ToArray();
        await File.WriteAllBytesAsync(source, bytes, ct);
        await File.WriteAllBytesAsync(target, bytes, ct);
        OriginalArchiveIndex snapshot = OriginalArchiveIndex.FromEntries(
            [],
            isComplete: true,
            libraryRoots: [root]
        );
        long versionBefore = MutationGateTestSupport.Version([root]);

        await using LibraryMutationBatch held = await LibraryArchiveMutationGate.AcquireBatchAsync(
            [root],
            ct
        );
        bool deleted = ArchiveFileSafety.TryDeleteDuplicateFile(
            source,
            target,
            _logger,
            libraryRoot: root,
            heldLibraryBatch: held,
            protectedOriginals: snapshot,
            cancellationToken: ct
        );

        Assert.False(deleted);
        Assert.True(File.Exists(source));
        Assert.True(File.Exists(target));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(source, ct));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(target, ct));
        Assert.False(held.MutationStarted);
        Assert.False(held.MutationVersionPublished);
        Assert.Equal(versionBefore, MutationGateTestSupport.Version([root]));
        AssertWarningLoggedContainingAll("duplicate source", "not strictly under library root");

        await held.DisposeAsync();
        Assert.False(held.MutationVersionPublished);
        Assert.Equal(versionBefore, MutationGateTestSupport.Version([root]));
        Assert.False(LibraryArchiveMutationGate.IsTracked(root));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryDeleteDuplicateFile_LibraryGatedContract_SourceInsideRootTargetOutsideRefusesWithoutMarkOrBump()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string root = Path.Combine(_tempDir, "library-root");
        string outside = Path.Combine(_tempDir, "outside-root");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(outside);
        string source = Path.Combine(root, "source.cbz");
        string target = Path.Combine(outside, "target.cbz");
        byte[] bytes = "identical-target-outside"u8.ToArray();
        await File.WriteAllBytesAsync(source, bytes, ct);
        await File.WriteAllBytesAsync(target, bytes, ct);
        OriginalArchiveIndex snapshot = OriginalArchiveIndex.FromEntries(
            [],
            isComplete: true,
            libraryRoots: [root]
        );
        long versionBefore = MutationGateTestSupport.Version([root]);

        await using LibraryMutationBatch held = await LibraryArchiveMutationGate.AcquireBatchAsync(
            [root],
            ct
        );
        bool deleted = ArchiveFileSafety.TryDeleteDuplicateFile(
            source,
            target,
            _logger,
            libraryRoot: root,
            heldLibraryBatch: held,
            protectedOriginals: snapshot,
            cancellationToken: ct
        );

        Assert.False(deleted);
        Assert.True(File.Exists(source));
        Assert.True(File.Exists(target));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(source, ct));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(target, ct));
        Assert.False(held.MutationStarted);
        Assert.False(held.MutationVersionPublished);
        Assert.Equal(versionBefore, MutationGateTestSupport.Version([root]));
        AssertWarningLoggedContainingAll("preserved target", "not strictly under library root");

        await held.DisposeAsync();
        Assert.False(held.MutationVersionPublished);
        Assert.Equal(versionBefore, MutationGateTestSupport.Version([root]));
        Assert.False(LibraryArchiveMutationGate.IsTracked(root));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryDeleteDuplicateFile_RefusesDifferingBytesOrSameLexicalPath()
    {
        string source = Path.Combine(_tempDir, "source.cbz");
        string target = Path.Combine(_tempDir, "target.cbz");
        await File.WriteAllBytesAsync(
            source,
            "source-bytes"u8.ToArray(),
            TestContext.Current.CancellationToken
        );
        await File.WriteAllBytesAsync(
            target,
            "target-bytes-2"u8.ToArray(),
            TestContext.Current.CancellationToken
        );

        Assert.False(ArchiveFileSafety.TryDeleteDuplicateFile(source, target, _logger));
        Assert.True(File.Exists(source));
        Assert.True(File.Exists(target));
        AssertWarningLogged("not byte-identical");

        Assert.False(ArchiveFileSafety.TryDeleteDuplicateFile(target, target, _logger));
        Assert.True(File.Exists(target));
        AssertWarningLogged("same path as the preserved target");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryDeleteDuplicateFile_RefusesDirectoryAndFileSymlinkAliases()
    {
        string realDirectory = Path.Combine(_tempDir, "real");
        Directory.CreateDirectory(realDirectory);
        string realFile = Path.Combine(realDirectory, "chapter.cbz");
        byte[] bytes = "only-physical-archive"u8.ToArray();
        await File.WriteAllBytesAsync(realFile, bytes, TestContext.Current.CancellationToken);
        string directoryLink = Path.Combine(_tempDir, "linked-dir");
        if (!TryCreateLink(() => Directory.CreateSymbolicLink(directoryLink, realDirectory)))
        {
            Assert.Skip("Symbolic links are not supported in this environment.");
        }

        string directoryAlias = Path.Combine(directoryLink, "chapter.cbz");
        Assert.True(File.Exists(directoryAlias));
        Assert.False(ArchiveFileSafety.TryDeleteDuplicateFile(directoryAlias, realFile, _logger));
        Assert.True(File.Exists(realFile));
        Assert.True(File.Exists(directoryAlias));
        Assert.Equal(
            bytes,
            await File.ReadAllBytesAsync(realFile, TestContext.Current.CancellationToken)
        );
        AssertWarningLogged("same physical file");

        string fileLink = Path.Combine(realDirectory, "linked-file.cbz");
        if (!TryCreateLink(() => File.CreateSymbolicLink(fileLink, realFile)))
        {
            Assert.Skip("Symbolic links are not supported in this environment.");
        }

        Assert.False(ArchiveFileSafety.TryDeleteDuplicateFile(fileLink, realFile, _logger));
        Assert.True(File.Exists(realFile));
        Assert.True(File.Exists(fileLink));
        Assert.Equal(
            bytes,
            await File.ReadAllBytesAsync(realFile, TestContext.Current.CancellationToken)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryDeleteDuplicateFile_WhenIdentityUnknown_RefusesWithoutDeletingEitherEntry()
    {
        string targetDirectory = Path.Combine(_tempDir, "unknown-target");
        Directory.CreateDirectory(targetDirectory);
        string target = Path.Combine(targetDirectory, "chapter.cbz");
        byte[] bytes = "preserved-target"u8.ToArray();
        await File.WriteAllBytesAsync(target, bytes, TestContext.Current.CancellationToken);

        // Broken symlink: the source entry exists as a link but cannot be resolved, so identity is Unknown.
        string brokenLink = Path.Combine(_tempDir, "broken-source.cbz");
        if (
            !TryCreateLink(() =>
                File.CreateSymbolicLink(brokenLink, Path.Combine(_tempDir, "missing-source.cbz"))
            )
        )
        {
            Assert.Skip("Symbolic links are not supported in this environment.");
        }

        Assert.False(ArchiveFileSafety.TryDeleteDuplicateFile(brokenLink, target, _logger));
        Assert.NotNull(new FileInfo(brokenLink).LinkTarget);
        Assert.True(File.Exists(target));
        Assert.Equal(
            bytes,
            await File.ReadAllBytesAsync(target, TestContext.Current.CancellationToken)
        );
        AssertWarningLoggedContainingAll(
            "physical identity could not be verified as distinct",
            brokenLink,
            target
        );

        // Looping symlink: resolution cannot terminate, so identity is Unknown.
        string loopA = Path.Combine(_tempDir, "unknown-loop-a.cbz");
        string loopB = Path.Combine(_tempDir, "unknown-loop-b.cbz");
        if (
            !TryCreateLink(() => File.CreateSymbolicLink(loopA, loopB))
            || !TryCreateLink(() => File.CreateSymbolicLink(loopB, loopA))
        )
        {
            Assert.Skip("Symbolic links are not supported in this environment.");
        }

        Assert.False(ArchiveFileSafety.TryDeleteDuplicateFile(loopA, target, _logger));
        Assert.NotNull(new FileInfo(loopA).LinkTarget);
        Assert.NotNull(new FileInfo(loopB).LinkTarget);
        Assert.True(File.Exists(target));
        Assert.Equal(
            bytes,
            await File.ReadAllBytesAsync(target, TestContext.Current.CancellationToken)
        );
        AssertWarningLoggedContainingAll(
            "physical identity could not be verified as distinct",
            loopA,
            target
        );

        // A missing path reached through a broken directory link cannot be verified either.
        string brokenDirectory = Path.Combine(_tempDir, "broken-directory-link");
        if (
            !TryCreateLink(() =>
                Directory.CreateSymbolicLink(
                    brokenDirectory,
                    Path.Combine(_tempDir, "missing-directory")
                )
            )
        )
        {
            Assert.Skip("Symbolic links are not supported in this environment.");
        }

        string missingThroughBrokenLink = Path.Combine(brokenDirectory, "chapter.cbz");
        Assert.False(
            ArchiveFileSafety.TryDeleteDuplicateFile(missingThroughBrokenLink, target, _logger)
        );
        Assert.NotNull(new DirectoryInfo(brokenDirectory).LinkTarget);
        Assert.True(File.Exists(target));
        Assert.Equal(
            bytes,
            await File.ReadAllBytesAsync(target, TestContext.Current.CancellationToken)
        );
        AssertWarningLoggedContainingAll(
            "physical identity could not be verified as distinct",
            missingThroughBrokenLink,
            target
        );

        // Invalid path: identity cannot be classified, so both entries are preserved.
        Assert.False(ArchiveFileSafety.TryDeleteDuplicateFile("bad\0source", target, _logger));
        Assert.True(File.Exists(target));
        Assert.Equal(
            bytes,
            await File.ReadAllBytesAsync(target, TestContext.Current.CancellationToken)
        );
        AssertWarningLoggedContainingAll(
            "physical identity could not be verified as distinct",
            "bad\0source",
            target
        );

        // Empty/whitespace paths are rejected before any deletion.
        Assert.False(ArchiveFileSafety.TryDeleteDuplicateFile("", target, _logger));
        Assert.False(ArchiveFileSafety.TryDeleteDuplicateFile("   ", target, _logger));
        Assert.False(ArchiveFileSafety.TryDeleteDuplicateFile(target, "", _logger));
        Assert.True(File.Exists(target));
        Assert.Equal(
            bytes,
            await File.ReadAllBytesAsync(target, TestContext.Current.CancellationToken)
        );
        AssertWarningLoggedContainingAll("source or target path is empty", target);
    }

    [Fact]
    [Trait("Category", "Unit")]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public async Task TryDeleteDuplicateFile_WhenDeletionThrows_LogsWarningAndPreservesBoth()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix file modes are required.");

        string sourceDirectory = Path.Combine(_tempDir, "source-dir");
        string targetDirectory = Path.Combine(_tempDir, "target-dir");
        Directory.CreateDirectory(sourceDirectory);
        Directory.CreateDirectory(targetDirectory);
        string source = Path.Combine(sourceDirectory, "chapter.cbz");
        string target = Path.Combine(targetDirectory, "chapter.cbz");
        byte[] bytes = "identical"u8.ToArray();
        await File.WriteAllBytesAsync(source, bytes, TestContext.Current.CancellationToken);
        await File.WriteAllBytesAsync(target, bytes, TestContext.Current.CancellationToken);
        string probe = Path.Combine(sourceDirectory, ".probe");
        await File.WriteAllTextAsync(probe, "probe", TestContext.Current.CancellationToken);

        UnixFileMode originalMode = File.GetUnixFileMode(sourceDirectory);
        bool deleted;
        try
        {
            File.SetUnixFileMode(sourceDirectory, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            bool deletionBlocked = false;
            try
            {
                File.Delete(probe);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                deletionBlocked = true;
            }

            Assert.SkipWhen(
                !deletionBlocked,
                "This user can still delete files from a read-only directory."
            );
            deleted = ArchiveFileSafety.TryDeleteDuplicateFile(source, target, _logger);
        }
        finally
        {
            File.SetUnixFileMode(sourceDirectory, originalMode);
        }

        Assert.False(deleted);
        Assert.True(File.Exists(source));
        Assert.True(File.Exists(target));
        Assert.Equal(
            bytes,
            await File.ReadAllBytesAsync(source, TestContext.Current.CancellationToken)
        );
        AssertWarningLogged("could not delete byte-identical source");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryDeleteDuplicateFile_WhenTargetDisappearsAfterSourceMove_RestoresSourceAndReturnsFalse()
    {
        string sourceDirectory = Path.Combine(_tempDir, "source-dir");
        string targetDirectory = Path.Combine(_tempDir, "target-dir");
        Directory.CreateDirectory(sourceDirectory);
        Directory.CreateDirectory(targetDirectory);
        string source = Path.Combine(sourceDirectory, "chapter.cbz");
        string target = Path.Combine(targetDirectory, "chapter.cbz");
        byte[] bytes = "identical-archive"u8.ToArray();
        await File.WriteAllBytesAsync(source, bytes, TestContext.Current.CancellationToken);
        await File.WriteAllBytesAsync(target, bytes, TestContext.Current.CancellationToken);

        bool sourceMoved = false;
        bool result = ArchiveFileSafety.TryDeleteDuplicateFile(
            source,
            target,
            _logger,
            (from, to, overwrite) =>
            {
                File.Move(from, to, overwrite);
                sourceMoved = true;
            },
            File.Delete,
            path => path == target && sourceMoved ? false : File.Exists(path),
            ArchiveFileSafety.FilesAreByteIdentical
        );

        Assert.False(result);
        Assert.Equal(
            bytes,
            await File.ReadAllBytesAsync(source, TestContext.Current.CancellationToken)
        );
        Assert.Equal(
            bytes,
            await File.ReadAllBytesAsync(target, TestContext.Current.CancellationToken)
        );
        Assert.Empty(
            Directory.GetFiles(sourceDirectory, ".miwu-delete-*.tmp", SearchOption.TopDirectoryOnly)
        );
        AssertWarningLogged("Restored source");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryDeleteDuplicateFile_WhenPostMoveVerificationFails_RestoresSourceAndLogsReason()
    {
        string sourceDirectory = Path.Combine(_tempDir, "source-dir");
        string targetDirectory = Path.Combine(_tempDir, "target-dir");
        Directory.CreateDirectory(sourceDirectory);
        Directory.CreateDirectory(targetDirectory);
        string source = Path.Combine(sourceDirectory, "chapter.cbz");
        string target = Path.Combine(targetDirectory, "chapter.cbz");
        byte[] bytes = "identical-archive"u8.ToArray();
        await File.WriteAllBytesAsync(source, bytes, TestContext.Current.CancellationToken);
        await File.WriteAllBytesAsync(target, bytes, TestContext.Current.CancellationToken);

        int verificationCalls = 0;
        bool result = ArchiveFileSafety.TryDeleteDuplicateFile(
            source,
            target,
            _logger,
            File.Move,
            File.Delete,
            File.Exists,
            (candidate, preservedTarget) =>
            {
                Assert.Equal(target, preservedTarget);
                return Interlocked.Increment(ref verificationCalls) == 1;
            }
        );

        Assert.False(result);
        Assert.Equal(2, verificationCalls);
        Assert.True(File.Exists(target));
        Assert.Equal(
            bytes,
            await File.ReadAllBytesAsync(source, TestContext.Current.CancellationToken)
        );
        Assert.Equal(
            bytes,
            await File.ReadAllBytesAsync(target, TestContext.Current.CancellationToken)
        );
        Assert.Empty(
            Directory.GetFiles(sourceDirectory, ".miwu-delete-*.tmp", SearchOption.TopDirectoryOnly)
        );
        AssertWarningLoggedContainingAll(
            "the preserved target is no longer byte-identical to the moved source copy",
            "the source is missing, unreadable or not byte-identical to the preserved target"
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryDeleteDuplicateFile_WhenTargetDisappearsAndRestoreFails_LeavesTempFileAndLogsItsPath()
    {
        string sourceDirectory = Path.Combine(_tempDir, "source-dir");
        string targetDirectory = Path.Combine(_tempDir, "target-dir");
        Directory.CreateDirectory(sourceDirectory);
        Directory.CreateDirectory(targetDirectory);
        string source = Path.Combine(sourceDirectory, "chapter.cbz");
        string target = Path.Combine(targetDirectory, "chapter.cbz");
        byte[] bytes = "identical-archive"u8.ToArray();
        await File.WriteAllBytesAsync(source, bytes, TestContext.Current.CancellationToken);
        await File.WriteAllBytesAsync(target, bytes, TestContext.Current.CancellationToken);

        bool sourceMoved = false;
        bool result = ArchiveFileSafety.TryDeleteDuplicateFile(
            source,
            target,
            _logger,
            (from, to, overwrite) =>
            {
                if (sourceMoved && to == source)
                {
                    throw new IOException("restore failed");
                }

                File.Move(from, to, overwrite);
                sourceMoved = true;
            },
            File.Delete,
            path => path == target && sourceMoved ? false : File.Exists(path),
            ArchiveFileSafety.FilesAreByteIdentical
        );

        Assert.False(result);
        Assert.False(File.Exists(source));
        string tempFile = Assert.Single(
            Directory.GetFiles(sourceDirectory, ".miwu-delete-*.tmp", SearchOption.TopDirectoryOnly)
        );
        Assert.Equal(
            bytes,
            await File.ReadAllBytesAsync(tempFile, TestContext.Current.CancellationToken)
        );
        Assert.Equal(
            bytes,
            await File.ReadAllBytesAsync(target, TestContext.Current.CancellationToken)
        );
        AssertWarningLoggedContainingAll("Could not restore source", tempFile);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryDeleteDuplicateFile_WhenTempDeleteFails_LeavesTempFileAndLogsItsPath()
    {
        string sourceDirectory = Path.Combine(_tempDir, "source-dir");
        string targetDirectory = Path.Combine(_tempDir, "target-dir");
        Directory.CreateDirectory(sourceDirectory);
        Directory.CreateDirectory(targetDirectory);
        string source = Path.Combine(sourceDirectory, "chapter.cbz");
        string target = Path.Combine(targetDirectory, "chapter.cbz");
        byte[] bytes = "identical-archive"u8.ToArray();
        await File.WriteAllBytesAsync(source, bytes, TestContext.Current.CancellationToken);
        await File.WriteAllBytesAsync(target, bytes, TestContext.Current.CancellationToken);

        bool result = ArchiveFileSafety.TryDeleteDuplicateFile(
            source,
            target,
            _logger,
            File.Move,
            _ => throw new IOException("temporary file locked"),
            File.Exists,
            ArchiveFileSafety.FilesAreByteIdentical
        );

        Assert.False(result);
        Assert.False(File.Exists(source));
        string tempFile = Assert.Single(
            Directory.GetFiles(sourceDirectory, ".miwu-delete-*.tmp", SearchOption.TopDirectoryOnly)
        );
        Assert.Equal(
            bytes,
            await File.ReadAllBytesAsync(tempFile, TestContext.Current.CancellationToken)
        );
        Assert.Equal(
            bytes,
            await File.ReadAllBytesAsync(target, TestContext.Current.CancellationToken)
        );
        AssertWarningLoggedContainingAll("could not delete the temporary duplicate", tempFile);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EvaluateLibraryRootAliasesForScanAsync_IsNonMutatingAndReportsUnavailableForMissingRoot()
    {
        string leftRoot = Path.Combine(_tempDir, "scan-left");
        string rightRoot = Path.Combine(_tempDir, "scan-right");
        string missingRoot = Path.Combine(_tempDir, "scan-missing");
        Directory.CreateDirectory(leftRoot);
        Directory.CreateDirectory(rightRoot);
        await File.WriteAllTextAsync(
            Path.Combine(leftRoot, "existing.cbz"),
            "left",
            TestContext.Current.CancellationToken
        );

        ArchiveDecision distinct = await ArchiveFileSafety.EvaluateLibraryRootAliasesForScanAsync(
            leftRoot,
            rightRoot,
            _logger,
            TestContext.Current.CancellationToken
        );
        Assert.Equal(ArchiveMutationDecision.Proceed, distinct.Action);
        Assert.Single(Directory.GetFiles(leftRoot));
        Assert.Empty(Directory.GetFiles(rightRoot));
        Assert.Empty(Directory.GetFiles(leftRoot, ".miwu-*"));
        Assert.Empty(Directory.GetFiles(rightRoot, ".miwu-*"));

        ArchiveDecision equal = await ArchiveFileSafety.EvaluateLibraryRootAliasesForScanAsync(
            leftRoot,
            leftRoot,
            _logger,
            TestContext.Current.CancellationToken
        );
        Assert.Equal(ArchiveMutationDecision.Refuse, equal.Action);

        ArchiveDecision missing = await ArchiveFileSafety.EvaluateLibraryRootAliasesForScanAsync(
            leftRoot,
            missingRoot,
            _logger,
            TestContext.Current.CancellationToken
        );
        Assert.Equal(ArchiveMutationDecision.Unavailable, missing.Action);
        Assert.Contains("unavailable", missing.Reason);
        Assert.Empty(Directory.GetFiles(leftRoot, ".miwu-*"));
        Assert.False(Directory.Exists(missingRoot));

        ArchiveDecision unconfigured =
            await ArchiveFileSafety.EvaluateLibraryRootAliasesForScanAsync(
                " ",
                rightRoot,
                _logger,
                TestContext.Current.CancellationToken
            );
        Assert.Equal(ArchiveMutationDecision.Refuse, unconfigured.Action);
        Assert.Contains("not configured", unconfigured.Reason);

        string linkedRightRoot = Path.Combine(_tempDir, "scan-linked-right");
        if (!TryCreateLink(() => Directory.CreateSymbolicLink(linkedRightRoot, leftRoot)))
        {
            Assert.Skip("Symbolic links are not supported in this environment.");
        }

        ArchiveDecision aliased = await ArchiveFileSafety.EvaluateLibraryRootAliasesForScanAsync(
            leftRoot,
            linkedRightRoot,
            _logger,
            TestContext.Current.CancellationToken
        );
        Assert.Equal(ArchiveMutationDecision.Refuse, aliased.Action);
        Assert.Empty(Directory.GetFiles(leftRoot, ".miwu-*"));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EvaluateLibraryRootAliasesForMutationAsync_ProbeCleanupNeverDeletesUnexpectedMarker()
    {
        string leftRoot = Path.Combine(_tempDir, "probe-cleanup-left");
        string rightRoot = Path.Combine(_tempDir, "probe-cleanup-right");
        Directory.CreateDirectory(leftRoot);
        Directory.CreateDirectory(rightRoot);
        string markerName = ".miwu-root-alias-probe-test-cleanup.tmp";
        string rightMarker = Path.Combine(rightRoot, markerName);
        byte[] preExistingContent = "pre-existing-unrelated-marker"u8.ToArray();
        await File.WriteAllBytesAsync(
            rightMarker,
            preExistingContent,
            TestContext.Current.CancellationToken
        );

        ArchiveDecision decision =
            await ArchiveFileSafety.EvaluateLibraryRootAliasesForMutationAsync(
                leftRoot,
                rightRoot,
                _logger,
                markerName,
                "this-probe-content"u8.ToArray(),
                TestContext.Current.CancellationToken
            );

        Assert.Equal(ArchiveMutationDecision.Refuse, decision.Action);
        Assert.Contains("unexpected probe marker", decision.Reason);
        Assert.False(File.Exists(Path.Combine(leftRoot, markerName)));
        Assert.True(File.Exists(rightMarker));
        Assert.Equal(
            preExistingContent,
            await File.ReadAllBytesAsync(rightMarker, TestContext.Current.CancellationToken)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EvaluateLibraryRootAliasesForMutationAsync_WhenLeftMarkerCreationFails_DoesNotDeleteExistingMarker()
    {
        string leftRoot = Path.Combine(_tempDir, "probe-left-exists");
        string rightRoot = Path.Combine(_tempDir, "probe-right-exists");
        Directory.CreateDirectory(leftRoot);
        Directory.CreateDirectory(rightRoot);
        string markerName = ".miwu-root-alias-probe-pre-existing.tmp";
        string leftMarker = Path.Combine(leftRoot, markerName);
        byte[] preExistingContent = "already-there"u8.ToArray();
        await File.WriteAllBytesAsync(
            leftMarker,
            preExistingContent,
            TestContext.Current.CancellationToken
        );

        ArchiveDecision decision =
            await ArchiveFileSafety.EvaluateLibraryRootAliasesForMutationAsync(
                leftRoot,
                rightRoot,
                _logger,
                markerName,
                "probe-content"u8.ToArray(),
                TestContext.Current.CancellationToken
            );

        Assert.Equal(ArchiveMutationDecision.Refuse, decision.Action);
        Assert.True(File.Exists(leftMarker));
        Assert.Equal(
            preExistingContent,
            await File.ReadAllBytesAsync(leftMarker, TestContext.Current.CancellationToken)
        );
        Assert.False(File.Exists(Path.Combine(rightRoot, markerName)));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EvaluateLibraryRootAliases_MutationSweepsStaleRootProbesWhileScanLeavesThemUntouched()
    {
        string leftRoot = Path.Combine(_tempDir, "sweep-left");
        string rightRoot = Path.Combine(_tempDir, "sweep-right");
        Directory.CreateDirectory(leftRoot);
        Directory.CreateDirectory(rightRoot);
        string leftStale = Path.Combine(
            leftRoot,
            ".miwu-root-alias-probe-11111111111111111111111111111111.tmp"
        );
        string rightStale = Path.Combine(
            rightRoot,
            ".miwu-root-alias-probe-44444444444444444444444444444444.tmp"
        );
        string fresh = Path.Combine(
            leftRoot,
            ".miwu-root-alias-probe-22222222222222222222222222222222.tmp"
        );
        string quarantine = Path.Combine(
            leftRoot,
            ".miwu-delete-33333333333333333333333333333333.tmp"
        );
        string staged = Path.Combine(leftRoot, ".miwu-staged-55555555555555555555555555555555.cbz");
        string backup = Path.Combine(leftRoot, ".miwu-backup-66666666666666666666666666666666.cbz");
        await File.WriteAllTextAsync(
            leftStale,
            "stale left",
            TestContext.Current.CancellationToken
        );
        await File.WriteAllTextAsync(
            rightStale,
            "stale right",
            TestContext.Current.CancellationToken
        );
        await File.WriteAllTextAsync(fresh, "fresh", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(
            quarantine,
            "quarantined",
            TestContext.Current.CancellationToken
        );
        await File.WriteAllTextAsync(staged, "staged", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(backup, "backup", TestContext.Current.CancellationToken);
        DateTime old = DateTime.UtcNow - TimeSpan.FromDays(2);
        foreach (string aged in new[] { leftStale, rightStale, quarantine, staged, backup })
        {
            File.SetLastWriteTimeUtc(aged, old);
        }

        var logger = new CapturingLogger();
        ArchiveDecision scan = await ArchiveFileSafety.EvaluateLibraryRootAliasesForScanAsync(
            leftRoot,
            rightRoot,
            logger,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(ArchiveMutationDecision.Proceed, scan.Action);
        Assert.True(File.Exists(leftStale));
        Assert.True(File.Exists(rightStale));
        Assert.True(File.Exists(fresh));
        Assert.True(File.Exists(quarantine));
        Assert.True(File.Exists(staged));
        Assert.True(File.Exists(backup));
        Assert.Equal(
            "stale left",
            await File.ReadAllTextAsync(leftStale, TestContext.Current.CancellationToken)
        );
        Assert.DoesNotContain(logger.Entries, entry =>
            entry.Message.Contains(leftStale, StringComparison.Ordinal)
        );

        ArchiveDecision mutation =
            await ArchiveFileSafety.EvaluateLibraryRootAliasesForMutationAsync(
                leftRoot,
                rightRoot,
                logger,
                TestContext.Current.CancellationToken
            );

        Assert.Equal(ArchiveMutationDecision.Proceed, mutation.Action);
        Assert.False(File.Exists(leftStale));
        Assert.False(File.Exists(rightStale));
        Assert.True(File.Exists(fresh));
        Assert.Equal(
            "fresh",
            await File.ReadAllTextAsync(fresh, TestContext.Current.CancellationToken)
        );
        Assert.Equal(
            "quarantined",
            await File.ReadAllTextAsync(quarantine, TestContext.Current.CancellationToken)
        );
        Assert.Equal(
            "staged",
            await File.ReadAllTextAsync(staged, TestContext.Current.CancellationToken)
        );
        Assert.Equal(
            "backup",
            await File.ReadAllTextAsync(backup, TestContext.Current.CancellationToken)
        );
        Assert.Equal(new[] { fresh }, Directory.GetFiles(leftRoot, ".miwu-root-alias-probe-*.tmp"));
        Assert.Empty(Directory.GetFiles(rightRoot, ".miwu-root-alias-probe-*.tmp"));
        Assert.Contains(logger.Entries, entry =>
            entry.Level == LogLevel.Information
            && entry.Message.Contains(leftStale, StringComparison.Ordinal)
        );
        Assert.Contains(logger.Entries, entry =>
            entry.Level == LogLevel.Information
            && entry.Message.Contains(rightStale, StringComparison.Ordinal)
        );
        Assert.Contains(logger.Entries, entry =>
            entry.Level == LogLevel.Warning
            && entry.Message.Contains(quarantine, StringComparison.Ordinal)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public async Task EvaluateLibraryRootAliases_MutationSweepFailureInReadOnlyRoot_StillFailsClosed()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix file modes are required.");

        string leftRoot = Path.Combine(_tempDir, "sweep-readonly-left");
        string rightRoot = Path.Combine(_tempDir, "sweep-readonly-right");
        Directory.CreateDirectory(leftRoot);
        Directory.CreateDirectory(rightRoot);
        string staleProbe = Path.Combine(
            leftRoot,
            ".miwu-root-alias-probe-77777777777777777777777777777777.tmp"
        );
        await File.WriteAllTextAsync(staleProbe, "stale", TestContext.Current.CancellationToken);
        File.SetLastWriteTimeUtc(staleProbe, DateTime.UtcNow - TimeSpan.FromDays(2));
        UnixFileMode originalMode = File.GetUnixFileMode(leftRoot);
        ArchiveDecision decision;
        try
        {
            File.SetUnixFileMode(leftRoot, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            bool writeBlocked = false;
            try
            {
                using FileStream _ = new(
                    Path.Combine(leftRoot, ".probe-write"),
                    FileMode.CreateNew,
                    FileAccess.Write
                );
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                writeBlocked = true;
            }

            Assert.SkipWhen(!writeBlocked, "This user can still write in a read-only directory.");
            decision = await ArchiveFileSafety.EvaluateLibraryRootAliasesAsync(
                leftRoot,
                rightRoot,
                _logger,
                TestContext.Current.CancellationToken
            );
        }
        finally
        {
            File.SetUnixFileMode(leftRoot, originalMode);
        }

        Assert.Equal(ArchiveMutationDecision.Refuse, decision.Action);
        Assert.Contains("probe", decision.Reason);
        Assert.True(File.Exists(staleProbe));
        Assert.Equal(
            "stale",
            await File.ReadAllTextAsync(staleProbe, TestContext.Current.CancellationToken)
        );
        Assert.Empty(Directory.GetFiles(rightRoot, ".miwu-root-alias-probe-*.tmp"));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ContainmentHelpers_RespectSeparatorBoundaryAndRefuseUnresolvablePaths()
    {
        string root = Path.Combine(_tempDir, "contain-root");
        Directory.CreateDirectory(root);
        string nested = Path.Combine(root, "Series", "chapter.cbz");
        string siblingPrefix = Path.Combine(_tempDir, "contain-root-sibling", "chapter.cbz");

        Assert.True(ArchiveFileSafety.IsSameOrUnderDirectory(root, root));
        Assert.True(ArchiveFileSafety.IsSameOrUnderDirectory(nested, root));
        Assert.False(ArchiveFileSafety.IsStrictlyUnderDirectory(root, root));
        Assert.True(ArchiveFileSafety.IsStrictlyUnderDirectory(nested, root));
        Assert.False(ArchiveFileSafety.IsSameOrUnderDirectory(siblingPrefix, root));
        Assert.False(ArchiveFileSafety.IsStrictlyUnderDirectory("bad\0path", root));
        Assert.False(ArchiveFileSafety.IsSameOrUnderDirectory(nested, "bad\0root"));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EvaluateLibraryRootAliasesAsync_RefusesEqualAliasedUnknownAndUnconfiguredRootsAndProceedsForDistinct()
    {
        string leftRoot = Path.Combine(_tempDir, "policy-left");
        string rightRoot = Path.Combine(_tempDir, "policy-right");
        string missingRoot = Path.Combine(_tempDir, "policy-missing");
        Directory.CreateDirectory(leftRoot);
        Directory.CreateDirectory(rightRoot);

        ArchiveDecision equal = await ArchiveFileSafety.EvaluateLibraryRootAliasesAsync(
            leftRoot,
            leftRoot,
            _logger,
            TestContext.Current.CancellationToken
        );
        Assert.Equal(ArchiveMutationDecision.Refuse, equal.Action);
        Assert.Contains("same path or aliased", equal.Reason);
        Assert.Contains("resolve to the same physical file", equal.Reason);

        ArchiveDecision distinct = await ArchiveFileSafety.EvaluateLibraryRootAliasesAsync(
            leftRoot,
            rightRoot,
            _logger,
            TestContext.Current.CancellationToken
        );
        Assert.Equal(ArchiveMutationDecision.Proceed, distinct.Action);
        Assert.False(string.IsNullOrWhiteSpace(distinct.Reason));

        ArchiveDecision missingDistinct = await ArchiveFileSafety.EvaluateLibraryRootAliasesAsync(
            leftRoot,
            missingRoot,
            _logger,
            TestContext.Current.CancellationToken
        );
        Assert.Equal(ArchiveMutationDecision.Unavailable, missingDistinct.Action);
        Assert.Contains("unavailable", missingDistinct.Reason);
        Assert.Empty(Directory.GetFiles(leftRoot, ".miwu-root-alias-probe-*.tmp"));
        Assert.False(Directory.Exists(missingRoot));

        ArchiveDecision unconfigured = await ArchiveFileSafety.EvaluateLibraryRootAliasesAsync(
            leftRoot,
            "  ",
            _logger,
            TestContext.Current.CancellationToken
        );
        Assert.Equal(ArchiveMutationDecision.Refuse, unconfigured.Action);
        Assert.Contains("not configured", unconfigured.Reason);

        ArchiveDecision unknown = await ArchiveFileSafety.EvaluateLibraryRootAliasesAsync(
            "bad\0root",
            rightRoot,
            _logger,
            TestContext.Current.CancellationToken
        );
        Assert.Equal(ArchiveMutationDecision.Refuse, unknown.Action);
        Assert.Contains("failing closed", unknown.Reason);

        string linkedRightRoot = Path.Combine(_tempDir, "policy-linked-right");
        if (!TryCreateLink(() => Directory.CreateSymbolicLink(linkedRightRoot, leftRoot)))
        {
            Assert.Skip("Symbolic links are not supported in this environment.");
        }

        ArchiveDecision aliased = await ArchiveFileSafety.EvaluateLibraryRootAliasesAsync(
            leftRoot,
            linkedRightRoot,
            _logger,
            TestContext.Current.CancellationToken
        );
        Assert.Equal(ArchiveMutationDecision.Refuse, aliased.Action);
        Assert.Contains("same path or aliased", aliased.Reason);
        Assert.Empty(Directory.GetFiles(leftRoot, ".miwu-root-alias-probe-*.tmp"));
    }

    [Fact]
    [Trait("Category", "Unit")]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public async Task EvaluateLibraryRootAliasesAsync_WhenProbeCannotBeWritten_FailsClosed()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix file modes are required.");

        string leftRoot = Path.Combine(_tempDir, "readonly-left-root");
        string rightRoot = Path.Combine(_tempDir, "other-right-root");
        Directory.CreateDirectory(leftRoot);
        Directory.CreateDirectory(rightRoot);
        string probe = Path.Combine(leftRoot, ".probe");
        await File.WriteAllTextAsync(probe, "probe", TestContext.Current.CancellationToken);
        UnixFileMode originalMode = File.GetUnixFileMode(leftRoot);
        ArchiveDecision decision;
        try
        {
            File.SetUnixFileMode(leftRoot, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            bool writeBlocked = false;
            try
            {
                using FileStream _ = new(
                    Path.Combine(leftRoot, ".probe-write"),
                    FileMode.CreateNew,
                    FileAccess.Write
                );
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                writeBlocked = true;
            }

            Assert.SkipWhen(!writeBlocked, "This user can still write in a read-only directory.");
            decision = await ArchiveFileSafety.EvaluateLibraryRootAliasesAsync(
                leftRoot,
                rightRoot,
                _logger,
                TestContext.Current.CancellationToken
            );
        }
        finally
        {
            File.SetUnixFileMode(leftRoot, originalMode);
        }

        Assert.Equal(ArchiveMutationDecision.Refuse, decision.Action);
        Assert.Contains("probe", decision.Reason);
        Assert.Empty(Directory.GetFiles(leftRoot, ".miwu-root-alias-probe-*.tmp"));
        Assert.Empty(Directory.GetFiles(rightRoot, ".miwu-root-alias-probe-*.tmp"));
    }

    [Fact]
    [Trait("Category", "Unit")]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public async Task EvaluateLibraryRootAliasesAsync_WhenRightRootUnreadable_FailsClosed()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix file modes are required.");

        string leftRoot = Path.Combine(_tempDir, "probe-left-root");
        string rightRoot = Path.Combine(_tempDir, "unreadable-right-root");
        Directory.CreateDirectory(leftRoot);
        Directory.CreateDirectory(rightRoot);
        UnixFileMode originalMode = File.GetUnixFileMode(rightRoot);
        ArchiveDecision decision;
        try
        {
            File.SetUnixFileMode(rightRoot, UnixFileMode.None);
            bool listingBlocked = false;
            try
            {
                _ = Directory.EnumerateFiles(rightRoot).Any();
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                listingBlocked = true;
            }

            Assert.SkipWhen(!listingBlocked, "This user can still list an unreadable directory.");
            decision = await ArchiveFileSafety.EvaluateLibraryRootAliasesAsync(
                leftRoot,
                rightRoot,
                _logger,
                TestContext.Current.CancellationToken
            );
        }
        finally
        {
            File.SetUnixFileMode(rightRoot, originalMode);
        }

        Assert.Equal(ArchiveMutationDecision.Unavailable, decision.Action);
        Assert.Contains("unavailable", decision.Reason);
        Assert.Empty(Directory.GetFiles(leftRoot, ".miwu-root-alias-probe-*.tmp"));
        Assert.Empty(Directory.GetFiles(rightRoot, ".miwu-root-alias-probe-*.tmp"));
    }

    [Fact]
    [Trait("Category", "Unit")]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public async Task EvaluateLibraryRootAliasesForScanAsync_WhenRootReadOnly_WritesNothing()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix file modes are required.");

        string leftRoot = Path.Combine(_tempDir, "scan-readonly-left");
        string rightRoot = Path.Combine(_tempDir, "scan-readonly-right");
        Directory.CreateDirectory(leftRoot);
        Directory.CreateDirectory(rightRoot);
        await File.WriteAllTextAsync(
            Path.Combine(leftRoot, "keep.cbz"),
            "keep",
            TestContext.Current.CancellationToken
        );
        UnixFileMode originalMode = File.GetUnixFileMode(leftRoot);
        ArchiveDecision decision;
        try
        {
            File.SetUnixFileMode(leftRoot, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            decision = await ArchiveFileSafety.EvaluateLibraryRootAliasesForScanAsync(
                leftRoot,
                rightRoot,
                _logger,
                TestContext.Current.CancellationToken
            );
        }
        finally
        {
            File.SetUnixFileMode(leftRoot, originalMode);
        }

        Assert.Equal(ArchiveMutationDecision.Proceed, decision.Action);
        Assert.Single(Directory.GetFiles(leftRoot));
        Assert.Empty(Directory.GetFiles(rightRoot));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryDeleteDuplicateFile_WithSeparateRoots_DeletesSourceAndPublishesBothVersions()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string sourceRoot = Path.Combine(_tempDir, "separate-source");
        string targetRoot = Path.Combine(_tempDir, "separate-target");
        Directory.CreateDirectory(sourceRoot);
        Directory.CreateDirectory(targetRoot);
        string source = Path.Combine(sourceRoot, "source.cbz");
        string target = Path.Combine(targetRoot, "target.cbz");
        byte[] bytes = "identical-separate-roots"u8.ToArray();
        await File.WriteAllBytesAsync(source, bytes, ct);
        await File.WriteAllBytesAsync(target, bytes, ct);
        OriginalArchiveIndex snapshot = OriginalArchiveIndex.FromEntries(
            [],
            isComplete: true,
            libraryRoots: [sourceRoot, targetRoot]
        );
        long sourceVersionBefore = MutationGateTestSupport.Version([sourceRoot]);
        long targetVersionBefore = MutationGateTestSupport.Version([targetRoot]);

        await using LibraryMutationBatch held = await LibraryArchiveMutationGate.AcquireBatchAsync(
            [sourceRoot, targetRoot],
            ct
        );
        bool deleted = ArchiveFileSafety.TryDeleteDuplicateFile(
            source,
            target,
            _logger,
            libraryRoot: targetRoot,
            heldLibraryBatch: held,
            protectedOriginals: snapshot,
            cancellationToken: ct,
            sourceRoot: sourceRoot,
            preservedTargetRoot: targetRoot
        );

        Assert.True(deleted);
        Assert.False(File.Exists(source));
        Assert.True(File.Exists(target));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(target, ct));
        Assert.True(held.MutationStarted);
        Assert.False(held.MutationVersionPublished);
        Assert.Equal(sourceVersionBefore, MutationGateTestSupport.Version([sourceRoot]));
        Assert.Equal(targetVersionBefore, MutationGateTestSupport.Version([targetRoot]));

        await held.DisposeAsync();
        Assert.True(held.MutationVersionPublished);
        Assert.Equal(sourceVersionBefore + 1, MutationGateTestSupport.Version([sourceRoot]));
        Assert.Equal(targetVersionBefore + 1, MutationGateTestSupport.Version([targetRoot]));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryDeleteDuplicateFile_WithSeparateRoots_RefusesPathsOutsideDeclaredRoots()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string sourceRoot = Path.Combine(_tempDir, "declared-source");
        string targetRoot = Path.Combine(_tempDir, "declared-target");
        Directory.CreateDirectory(sourceRoot);
        Directory.CreateDirectory(targetRoot);
        string source = Path.Combine(sourceRoot, "source.cbz");
        string target = Path.Combine(targetRoot, "target.cbz");
        byte[] bytes = "identical-outside-declared"u8.ToArray();
        await File.WriteAllBytesAsync(source, bytes, ct);
        await File.WriteAllBytesAsync(target, bytes, ct);
        OriginalArchiveIndex snapshot = OriginalArchiveIndex.FromEntries(
            [],
            isComplete: true,
            libraryRoots: [sourceRoot, targetRoot]
        );
        long sourceVersionBefore = MutationGateTestSupport.Version([sourceRoot]);
        long targetVersionBefore = MutationGateTestSupport.Version([targetRoot]);

        await using LibraryMutationBatch held = await LibraryArchiveMutationGate.AcquireBatchAsync(
            [sourceRoot, targetRoot],
            ct
        );

        Assert.False(
            ArchiveFileSafety.TryDeleteDuplicateFile(
                target,
                target,
                _logger,
                libraryRoot: targetRoot,
                heldLibraryBatch: held,
                protectedOriginals: snapshot,
                cancellationToken: ct,
                sourceRoot: sourceRoot,
                preservedTargetRoot: targetRoot
            )
        );
        Assert.False(
            ArchiveFileSafety.TryDeleteDuplicateFile(
                source,
                source,
                _logger,
                libraryRoot: sourceRoot,
                heldLibraryBatch: held,
                protectedOriginals: snapshot,
                cancellationToken: ct,
                sourceRoot: sourceRoot,
                preservedTargetRoot: targetRoot
            )
        );
        Assert.False(
            ArchiveFileSafety.TryDeleteDuplicateFile(
                source,
                target,
                _logger,
                libraryRoot: targetRoot,
                heldLibraryBatch: held,
                protectedOriginals: OriginalArchiveIndex.FromEntries(
                    [],
                    isComplete: true,
                    libraryRoots: [sourceRoot]
                ),
                cancellationToken: ct,
                sourceRoot: sourceRoot,
                preservedTargetRoot: targetRoot
            )
        );

        Assert.True(File.Exists(source));
        Assert.True(File.Exists(target));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(source, ct));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(target, ct));
        Assert.False(held.MutationStarted);
        Assert.False(held.MutationVersionPublished);
        Assert.Equal(sourceVersionBefore, MutationGateTestSupport.Version([sourceRoot]));
        Assert.Equal(targetVersionBefore, MutationGateTestSupport.Version([targetRoot]));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryDeleteDuplicateFile_WithSeparateOverlappingRoots_RefusesWithoutMarkOrBump()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string sourceRoot = Path.Combine(_tempDir, "overlap-source");
        string targetRoot = Path.Combine(sourceRoot, "upscaled");
        Directory.CreateDirectory(sourceRoot);
        Directory.CreateDirectory(targetRoot);
        string source = Path.Combine(sourceRoot, "source.cbz");
        string target = Path.Combine(targetRoot, "target.cbz");
        byte[] bytes = "identical-overlap"u8.ToArray();
        await File.WriteAllBytesAsync(source, bytes, ct);
        await File.WriteAllBytesAsync(target, bytes, ct);
        OriginalArchiveIndex snapshot = OriginalArchiveIndex.FromEntries(
            [],
            isComplete: true,
            libraryRoots: [sourceRoot, targetRoot]
        );
        long versionBefore = MutationGateTestSupport.Version([sourceRoot, targetRoot]);

        await using LibraryMutationBatch held = await LibraryArchiveMutationGate.AcquireBatchAsync(
            [sourceRoot, targetRoot],
            ct
        );
        bool deleted = ArchiveFileSafety.TryDeleteDuplicateFile(
            source,
            target,
            _logger,
            libraryRoot: targetRoot,
            heldLibraryBatch: held,
            protectedOriginals: snapshot,
            cancellationToken: ct,
            sourceRoot: sourceRoot,
            preservedTargetRoot: targetRoot
        );

        Assert.False(deleted);
        Assert.True(File.Exists(source));
        Assert.True(File.Exists(target));
        Assert.False(held.MutationStarted);
        Assert.False(held.MutationVersionPublished);
        Assert.Equal(versionBefore, MutationGateTestSupport.Version([sourceRoot, targetRoot]));
        AssertWarningLoggedContainingAll("overlap or alias");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryDeleteDuplicateFile_WithSeparateRootsAndAliasedFiles_RefusesWithoutMarkOrBump()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string sourceRoot = Path.Combine(_tempDir, "alias-source");
        string targetRoot = Path.Combine(_tempDir, "alias-target");
        Directory.CreateDirectory(sourceRoot);
        Directory.CreateDirectory(targetRoot);
        string source = Path.Combine(sourceRoot, "source.cbz");
        string target = Path.Combine(targetRoot, "target.cbz");
        byte[] bytes = "identical-file-alias"u8.ToArray();
        await File.WriteAllBytesAsync(source, bytes, ct);
        if (!TryCreateLink(() => File.CreateSymbolicLink(target, source)))
        {
            Assert.Skip("Symbolic links are not supported in this environment.");
        }

        OriginalArchiveIndex snapshot = OriginalArchiveIndex.FromEntries(
            [],
            isComplete: true,
            libraryRoots: [sourceRoot, targetRoot]
        );
        long versionBefore = MutationGateTestSupport.Version([sourceRoot, targetRoot]);

        await using LibraryMutationBatch held = await LibraryArchiveMutationGate.AcquireBatchAsync(
            [sourceRoot, targetRoot],
            ct
        );
        bool deleted = ArchiveFileSafety.TryDeleteDuplicateFile(
            source,
            target,
            _logger,
            libraryRoot: targetRoot,
            heldLibraryBatch: held,
            protectedOriginals: snapshot,
            cancellationToken: ct,
            sourceRoot: sourceRoot,
            preservedTargetRoot: targetRoot
        );

        Assert.False(deleted);
        Assert.True(File.Exists(source));
        Assert.True(File.Exists(target));
        Assert.False(held.MutationStarted);
        Assert.False(held.MutationVersionPublished);
        Assert.Equal(versionBefore, MutationGateTestSupport.Version([sourceRoot, targetRoot]));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryDeleteSupersededUpscaledSource_DeletesDifferingBytesAfterVerificationAndNeverTouchesTarget()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string sourceDirectory = Path.Combine(_tempDir, "superseded-source");
        string targetDirectory = Path.Combine(_tempDir, "superseded-target");
        Directory.CreateDirectory(sourceDirectory);
        Directory.CreateDirectory(targetDirectory);
        string source = Path.Combine(sourceDirectory, "chapter.cbz");
        string target = Path.Combine(targetDirectory, "chapter.cbz");
        byte[] sourceBytes = "superseded-up"u8.ToArray();
        byte[] targetBytes = "strongly-verified-canonical-up"u8.ToArray();
        await File.WriteAllBytesAsync(source, sourceBytes, ct);
        await File.WriteAllBytesAsync(target, targetBytes, ct);

        int verifyCalls = 0;
        var moves = new List<(string From, string To, bool Overwrite)>();
        var deletedPaths = new List<string>();
        QuarantineDeleteCoreResult result =
            await ArchiveFileSafety.TryDeleteSupersededUpscaledSourceAsync(
                source,
                target,
                _logger,
                (from, to, overwrite) =>
                {
                    moves.Add((from, to, overwrite));
                    File.Move(from, to, overwrite);
                },
                path =>
                {
                    deletedPaths.Add(path);
                    File.Delete(path);
                },
                File.Exists,
                _ =>
                {
                    Interlocked.Increment(ref verifyCalls);
                    return Task.FromResult<(bool Verified, string? Reason)>((true, null));
                },
                ct
            );

        Assert.True(result.Deleted);
        Assert.True(result.Verified);
        Assert.Null(result.FailureReason);
        Assert.Equal(2, verifyCalls);
        Assert.False(File.Exists(source));
        Assert.Equal(targetBytes, await File.ReadAllBytesAsync(target, ct));
        string movedTo = Assert.Single(moves).To;
        Assert.Equal(sourceDirectory, Path.GetDirectoryName(movedTo));
        string tempName = Path.GetFileName(movedTo);
        Assert.StartsWith(".miwu-delete-", tempName);
        Assert.EndsWith(".tmp", tempName);
        Assert.Equal(movedTo, Assert.Single(deletedPaths));
        Assert.NotEqual(target, deletedPaths[0]);
        Assert.NotEqual(source, deletedPaths[0]);
        Assert.Empty(
            Directory.GetFiles(sourceDirectory, ".miwu-delete-*.tmp", SearchOption.TopDirectoryOnly)
        );
        AssertInformationLogged("removed superseded upscaled source");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryDeleteSupersededUpscaledSource_PreVerificationFailure_LeavesBothUntouchedWithoutMoving()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string sourceDirectory = Path.Combine(_tempDir, "preverify-source");
        Directory.CreateDirectory(sourceDirectory);
        string source = Path.Combine(sourceDirectory, "chapter.cbz");
        string target = Path.Combine(_tempDir, "preverify-target.cbz");
        byte[] sourceBytes = "superseded-preverify"u8.ToArray();
        byte[] targetBytes = "unverified-target"u8.ToArray();
        await File.WriteAllBytesAsync(source, sourceBytes, ct);
        await File.WriteAllBytesAsync(target, targetBytes, ct);

        bool moveCalled = false;
        int deleteCalls = 0;
        QuarantineDeleteCoreResult result =
            await ArchiveFileSafety.TryDeleteSupersededUpscaledSourceAsync(
                source,
                target,
                _logger,
                (from, to, overwrite) =>
                {
                    moveCalled = true;
                    File.Move(from, to, overwrite);
                },
                _ => Interlocked.Increment(ref deleteCalls),
                File.Exists,
                _ =>
                    Task.FromResult<(bool Verified, string? Reason)>(
                        (false, "the target archive has no ComicInfo.xml metadata")
                    ),
                ct
            );

        Assert.False(result.Deleted);
        Assert.False(result.Verified);
        Assert.Equal("the target archive has no ComicInfo.xml metadata", result.FailureReason);
        Assert.False(moveCalled);
        Assert.Equal(0, deleteCalls);
        Assert.True(File.Exists(source));
        Assert.Equal(sourceBytes, await File.ReadAllBytesAsync(source, ct));
        Assert.Equal(targetBytes, await File.ReadAllBytesAsync(target, ct));
        Assert.Empty(
            Directory.GetFiles(sourceDirectory, ".miwu-delete-*.tmp", SearchOption.TopDirectoryOnly)
        );
        AssertWarningLoggedContainingAll(
            "failed strong verification",
            "the target archive has no ComicInfo.xml metadata"
        );

        QuarantineDeleteCoreResult fallbackResult =
            await ArchiveFileSafety.TryDeleteSupersededUpscaledSourceAsync(
                source,
                target,
                _logger,
                (from, to, overwrite) =>
                {
                    moveCalled = true;
                    File.Move(from, to, overwrite);
                },
                _ => Interlocked.Increment(ref deleteCalls),
                File.Exists,
                _ => Task.FromResult<(bool Verified, string? Reason)>((false, null)),
                ct
            );

        Assert.False(fallbackResult.Deleted);
        Assert.False(fallbackResult.Verified);
        Assert.Equal(
            "strong verification of the preserved target failed",
            fallbackResult.FailureReason
        );
        Assert.False(moveCalled);
        Assert.Equal(0, deleteCalls);
        Assert.Equal(sourceBytes, await File.ReadAllBytesAsync(source, ct));
        Assert.Equal(targetBytes, await File.ReadAllBytesAsync(target, ct));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryDeleteSupersededUpscaledSource_PostMoveVerificationFailure_RestoresSourceAndReturnsFailure()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string sourceDirectory = Path.Combine(_tempDir, "postverify-source");
        Directory.CreateDirectory(sourceDirectory);
        string source = Path.Combine(sourceDirectory, "chapter.cbz");
        string target = Path.Combine(_tempDir, "postverify-target.cbz");
        byte[] sourceBytes = "superseded-postverify"u8.ToArray();
        byte[] targetBytes = "changed-target"u8.ToArray();
        await File.WriteAllBytesAsync(source, sourceBytes, ct);
        await File.WriteAllBytesAsync(target, targetBytes, ct);

        int verifyCalls = 0;
        bool deleteCalled = false;
        QuarantineDeleteCoreResult result =
            await ArchiveFileSafety.TryDeleteSupersededUpscaledSourceAsync(
                source,
                target,
                _logger,
                File.Move,
                _ => deleteCalled = true,
                File.Exists,
                _ =>
                {
                    int call = Interlocked.Increment(ref verifyCalls);
                    return call == 1
                        ? Task.FromResult<(bool Verified, string? Reason)>((true, null))
                        : Task.FromResult<(bool Verified, string? Reason)>(
                            (false, "post-move target content changed")
                        );
                },
                ct
            );

        Assert.False(result.Deleted);
        Assert.False(result.Verified);
        Assert.True(
            result.FailureReason?.Contains(
                "failed after the source entry was moved",
                StringComparison.Ordinal
            ) == true
        );
        Assert.True(
            result.FailureReason?.Contains(
                "post-move target content changed",
                StringComparison.Ordinal
            ) == true
        );
        Assert.Equal(2, verifyCalls);
        Assert.False(deleteCalled);
        Assert.True(File.Exists(source));
        Assert.Equal(sourceBytes, await File.ReadAllBytesAsync(source, ct));
        Assert.Equal(targetBytes, await File.ReadAllBytesAsync(target, ct));
        Assert.Empty(
            Directory.GetFiles(sourceDirectory, ".miwu-delete-*.tmp", SearchOption.TopDirectoryOnly)
        );
        AssertWarningLoggedContainingAll(
            "Restored superseded upscaled source",
            "failed after the source entry was moved"
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryDeleteSupersededUpscaledSource_TargetDisappearsAfterSourceMove_RestoresSourceAndReturnsFailure()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string sourceDirectory = Path.Combine(_tempDir, "disappear-source");
        Directory.CreateDirectory(sourceDirectory);
        string source = Path.Combine(sourceDirectory, "chapter.cbz");
        string target = Path.Combine(_tempDir, "disappear-target.cbz");
        byte[] sourceBytes = "superseded-disappear"u8.ToArray();
        byte[] targetBytes = "vanished-target"u8.ToArray();
        await File.WriteAllBytesAsync(source, sourceBytes, ct);
        await File.WriteAllBytesAsync(target, targetBytes, ct);

        bool sourceMoved = false;
        QuarantineDeleteCoreResult result =
            await ArchiveFileSafety.TryDeleteSupersededUpscaledSourceAsync(
                source,
                target,
                _logger,
                (from, to, overwrite) =>
                {
                    File.Move(from, to, overwrite);
                    if (from == source)
                    {
                        sourceMoved = true;
                    }
                },
                File.Delete,
                path => path == target && sourceMoved ? false : File.Exists(path),
                _ => Task.FromResult<(bool Verified, string? Reason)>((true, null)),
                ct
            );

        Assert.False(result.Deleted);
        Assert.False(result.Verified);
        Assert.True(
            result.FailureReason?.Contains(
                "disappeared after moving the source entry",
                StringComparison.Ordinal
            ) == true
        );
        Assert.True(File.Exists(source));
        Assert.Equal(sourceBytes, await File.ReadAllBytesAsync(source, ct));
        Assert.Equal(targetBytes, await File.ReadAllBytesAsync(target, ct));
        Assert.Empty(
            Directory.GetFiles(sourceDirectory, ".miwu-delete-*.tmp", SearchOption.TopDirectoryOnly)
        );
        AssertWarningLoggedContainingAll(
            "Restored superseded upscaled source",
            "disappeared after moving the source entry"
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryDeleteSupersededUpscaledSource_RestoreFailure_LeavesDurableQuarantineTempWithBytes()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string sourceDirectory = Path.Combine(_tempDir, "restorefail-source");
        Directory.CreateDirectory(sourceDirectory);
        string source = Path.Combine(sourceDirectory, "chapter.cbz");
        string target = Path.Combine(_tempDir, "restorefail-target.cbz");
        byte[] sourceBytes = "superseded-restorefail"u8.ToArray();
        byte[] targetBytes = "target-restorefail"u8.ToArray();
        await File.WriteAllBytesAsync(source, sourceBytes, ct);
        await File.WriteAllBytesAsync(target, targetBytes, ct);

        bool sourceMoved = false;
        QuarantineDeleteCoreResult result =
            await ArchiveFileSafety.TryDeleteSupersededUpscaledSourceAsync(
                source,
                target,
                _logger,
                (from, to, overwrite) =>
                {
                    if (sourceMoved && to == source)
                    {
                        throw new IOException("restore failed");
                    }

                    File.Move(from, to, overwrite);
                    if (from == source)
                    {
                        sourceMoved = true;
                    }
                },
                File.Delete,
                path => path == target && sourceMoved ? false : File.Exists(path),
                _ => Task.FromResult<(bool Verified, string? Reason)>((true, null)),
                ct
            );

        Assert.False(result.Deleted);
        Assert.False(File.Exists(source));
        Assert.NotNull(result.RemainingQuarantinePath);
        string tempFile = Assert.Single(
            Directory.GetFiles(sourceDirectory, ".miwu-delete-*.tmp", SearchOption.TopDirectoryOnly)
        );
        Assert.Equal(tempFile, result.RemainingQuarantinePath);
        Assert.Equal(sourceBytes, await File.ReadAllBytesAsync(tempFile, ct));
        Assert.Equal(targetBytes, await File.ReadAllBytesAsync(target, ct));
        AssertWarningLoggedContainingAll("Could not restore superseded upscaled source", tempFile);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryDeleteSupersededUpscaledSource_TempDeleteFailure_LeavesQuarantineTempAndWarnsItsPath()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string sourceDirectory = Path.Combine(_tempDir, "tempdeletefail-source");
        Directory.CreateDirectory(sourceDirectory);
        string source = Path.Combine(sourceDirectory, "chapter.cbz");
        string target = Path.Combine(_tempDir, "tempdeletefail-target.cbz");
        byte[] sourceBytes = "superseded-tempdeletefail"u8.ToArray();
        byte[] targetBytes = "target-tempdeletefail"u8.ToArray();
        await File.WriteAllBytesAsync(source, sourceBytes, ct);
        await File.WriteAllBytesAsync(target, targetBytes, ct);

        string? attemptedDeletePath = null;
        QuarantineDeleteCoreResult result =
            await ArchiveFileSafety.TryDeleteSupersededUpscaledSourceAsync(
                source,
                target,
                _logger,
                File.Move,
                path =>
                {
                    attemptedDeletePath = path;
                    throw new IOException("temporary file locked");
                },
                File.Exists,
                _ => Task.FromResult<(bool Verified, string? Reason)>((true, null)),
                ct
            );

        Assert.False(result.Deleted);
        Assert.True(result.Verified);
        Assert.NotNull(attemptedDeletePath);
        string tempPath = attemptedDeletePath!;
        Assert.Equal(tempPath, result.RemainingQuarantinePath);
        Assert.True(
            result.FailureReason?.Contains(
                "could not delete the temporary quarantine copy",
                StringComparison.Ordinal
            ) == true
        );
        Assert.True(result.FailureReason?.Contains(tempPath, StringComparison.Ordinal) == true);
        Assert.False(File.Exists(source));
        string tempFile = Assert.Single(
            Directory.GetFiles(sourceDirectory, ".miwu-delete-*.tmp", SearchOption.TopDirectoryOnly)
        );
        Assert.Equal(tempPath, tempFile);
        Assert.Equal(sourceBytes, await File.ReadAllBytesAsync(tempFile, ct));
        Assert.Equal(targetBytes, await File.ReadAllBytesAsync(target, ct));
        AssertWarningLoggedContainingAll(
            "could not delete the temporary quarantine copy",
            tempPath
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryDeleteSupersededUpscaledSource_RefusesSamePathAliasAndMissingEntriesWithoutDeletingTarget()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int moveCalls = 0;
        int deleteCalls = 0;
        int verifyCalls = 0;
        Action<string, string, bool> moveSpy = (from, to, overwrite) =>
        {
            Interlocked.Increment(ref moveCalls);
            File.Move(from, to, overwrite);
        };
        Action<string> deleteSpy = _ => Interlocked.Increment(ref deleteCalls);
        Func<CancellationToken, Task<(bool Verified, string? Reason)>> verify = _ =>
        {
            Interlocked.Increment(ref verifyCalls);
            return Task.FromResult<(bool Verified, string? Reason)>((true, null));
        };

        string samePath = Path.Combine(_tempDir, "same-path.cbz");
        byte[] sameBytes = "same-path-bytes"u8.ToArray();
        await File.WriteAllBytesAsync(samePath, sameBytes, ct);

        QuarantineDeleteCoreResult sameResult =
            await ArchiveFileSafety.TryDeleteSupersededUpscaledSourceAsync(
                samePath,
                samePath,
                _logger,
                moveSpy,
                deleteSpy,
                File.Exists,
                verify,
                ct
            );

        Assert.False(sameResult.Deleted);
        Assert.False(sameResult.Verified);
        Assert.True(
            sameResult.FailureReason?.Contains(
                "same path as the preserved target",
                StringComparison.Ordinal
            ) == true
        );
        Assert.Equal(0, verifyCalls);
        Assert.Equal(0, moveCalls);
        Assert.Equal(0, deleteCalls);
        Assert.True(File.Exists(samePath));
        Assert.Equal(sameBytes, await File.ReadAllBytesAsync(samePath, ct));
        AssertWarningLoggedContainingAll("same path as the preserved target", samePath);

        string linkDirectory = Path.Combine(_tempDir, "alias-dir");
        Directory.CreateDirectory(linkDirectory);
        string realTarget = Path.Combine(linkDirectory, "real.cbz");
        byte[] realBytes = "real-target-bytes"u8.ToArray();
        await File.WriteAllBytesAsync(realTarget, realBytes, ct);
        string aliasSource = Path.Combine(linkDirectory, "alias.cbz");
        if (!TryCreateLink(() => File.CreateSymbolicLink(aliasSource, realTarget)))
        {
            Assert.Skip("Symbolic links are not supported in this environment.");
        }

        QuarantineDeleteCoreResult aliasResult =
            await ArchiveFileSafety.TryDeleteSupersededUpscaledSourceAsync(
                aliasSource,
                realTarget,
                _logger,
                moveSpy,
                deleteSpy,
                File.Exists,
                verify,
                ct
            );

        Assert.False(aliasResult.Deleted);
        Assert.False(aliasResult.Verified);
        Assert.True(
            aliasResult.FailureReason?.Contains(
                "resolves to the same physical file",
                StringComparison.Ordinal
            ) == true
        );
        Assert.Equal(0, verifyCalls);
        Assert.Equal(0, moveCalls);
        Assert.Equal(0, deleteCalls);
        Assert.True(File.Exists(realTarget));
        Assert.True(File.Exists(aliasSource));
        Assert.Equal(realBytes, await File.ReadAllBytesAsync(realTarget, ct));

        string target = Path.Combine(_tempDir, "missing-cases-target.cbz");
        byte[] targetBytes = "missing-cases-target"u8.ToArray();
        await File.WriteAllBytesAsync(target, targetBytes, ct);
        string missingSource = Path.Combine(_tempDir, "missing-source.cbz");

        QuarantineDeleteCoreResult missingSourceResult =
            await ArchiveFileSafety.TryDeleteSupersededUpscaledSourceAsync(
                missingSource,
                target,
                _logger,
                moveSpy,
                deleteSpy,
                File.Exists,
                verify,
                ct
            );

        Assert.False(missingSourceResult.Deleted);
        Assert.False(missingSourceResult.Verified);
        Assert.True(
            missingSourceResult.FailureReason?.Contains(
                "the superseded source",
                StringComparison.Ordinal
            ) == true
        );
        Assert.True(
            missingSourceResult.FailureReason?.Contains("does not exist", StringComparison.Ordinal)
                == true
        );

        string source = Path.Combine(_tempDir, "missing-target-source.cbz");
        byte[] sourceBytes = "missing-target-source"u8.ToArray();
        await File.WriteAllBytesAsync(source, sourceBytes, ct);
        string missingTarget = Path.Combine(_tempDir, "missing-target.cbz");

        QuarantineDeleteCoreResult missingTargetResult =
            await ArchiveFileSafety.TryDeleteSupersededUpscaledSourceAsync(
                source,
                missingTarget,
                _logger,
                moveSpy,
                deleteSpy,
                File.Exists,
                verify,
                ct
            );

        Assert.False(missingTargetResult.Deleted);
        Assert.False(missingTargetResult.Verified);
        Assert.True(
            missingTargetResult.FailureReason?.Contains(
                "the preserved target",
                StringComparison.Ordinal
            ) == true
        );
        Assert.True(
            missingTargetResult.FailureReason?.Contains("does not exist", StringComparison.Ordinal)
                == true
        );
        Assert.Equal(0, verifyCalls);
        Assert.Equal(0, moveCalls);
        Assert.Equal(0, deleteCalls);
        Assert.True(File.Exists(source));
        Assert.Equal(sourceBytes, await File.ReadAllBytesAsync(source, ct));
        Assert.True(File.Exists(target));
        Assert.Equal(targetBytes, await File.ReadAllBytesAsync(target, ct));
        Assert.Empty(
            Directory.GetFiles(_tempDir, ".miwu-delete-*.tmp", SearchOption.TopDirectoryOnly)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryDeleteSupersededUpscaledSource_CancellationAfterSourceMoved_RestoresSourceAndPropagates()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string sourceDirectory = Path.Combine(_tempDir, "cancel-source");
        Directory.CreateDirectory(sourceDirectory);
        string source = Path.Combine(sourceDirectory, "chapter.cbz");
        string target = Path.Combine(_tempDir, "cancel-target.cbz");
        byte[] sourceBytes = "superseded-cancel"u8.ToArray();
        byte[] targetBytes = "target-cancel"u8.ToArray();
        await File.WriteAllBytesAsync(source, sourceBytes, ct);
        await File.WriteAllBytesAsync(target, targetBytes, ct);

        using var cancellation = new CancellationTokenSource();
        int verifyCalls = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ArchiveFileSafety.TryDeleteSupersededUpscaledSourceAsync(
                source,
                target,
                _logger,
                File.Move,
                File.Delete,
                File.Exists,
                _ =>
                {
                    Interlocked.Increment(ref verifyCalls);
                    return Task.FromResult<(bool Verified, string? Reason)>((true, null));
                },
                cancellation.Token,
                afterSourceMoved: () => cancellation.Cancel()
            )
        );

        // The pre-move verification runs exactly once before the hook cancels; the post-move
        // verification must never run after cancellation.
        Assert.Equal(1, verifyCalls);
        Assert.True(File.Exists(source));
        Assert.Equal(sourceBytes, await File.ReadAllBytesAsync(source, ct));
        Assert.Equal(targetBytes, await File.ReadAllBytesAsync(target, ct));
        Assert.Empty(
            Directory.GetFiles(sourceDirectory, ".miwu-delete-*.tmp", SearchOption.TopDirectoryOnly)
        );
        AssertWarningLoggedContainingAll("Restored superseded upscaled source", "canceled");

        using var preCanceled = new CancellationTokenSource();
        preCanceled.Cancel();
        bool moveCalled = false;
        int preVerifyCalls = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ArchiveFileSafety.TryDeleteSupersededUpscaledSourceAsync(
                source,
                target,
                _logger,
                (from, to, overwrite) =>
                {
                    moveCalled = true;
                    File.Move(from, to, overwrite);
                },
                File.Delete,
                File.Exists,
                _ =>
                {
                    Interlocked.Increment(ref preVerifyCalls);
                    return Task.FromResult<(bool Verified, string? Reason)>((true, null));
                },
                preCanceled.Token
            )
        );

        Assert.False(moveCalled);
        Assert.Equal(0, preVerifyCalls);
        Assert.True(File.Exists(source));
        Assert.Equal(sourceBytes, await File.ReadAllBytesAsync(source, ct));
        Assert.Equal(targetBytes, await File.ReadAllBytesAsync(target, ct));
        Assert.Empty(
            Directory.GetFiles(sourceDirectory, ".miwu-delete-*.tmp", SearchOption.TopDirectoryOnly)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryDeleteSupersededUpscaledSource_BeforeFirstWrite_NotCalledOnPreMoveRefusal()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string directory = Path.Combine(_tempDir, "before-refusal");
        Directory.CreateDirectory(directory);
        string source = Path.Combine(directory, "chapter.cbz");
        string target = Path.Combine(_tempDir, "before-refusal-target.cbz");
        await File.WriteAllBytesAsync(source, "source-bytes"u8.ToArray(), ct);
        await File.WriteAllBytesAsync(target, "target-bytes"u8.ToArray(), ct);

        int beforeFirstWriteCalls = 0;
        int moveCalls = 0;
        Action<string, string, bool> moveSpy = (from, to, overwrite) =>
        {
            Interlocked.Increment(ref moveCalls);
            File.Move(from, to, overwrite);
        };
        void BeforeFirstWrite() => Interlocked.Increment(ref beforeFirstWriteCalls);

        // Pre-move verification refusal.
        QuarantineDeleteCoreResult preVerifyRefusal =
            await ArchiveFileSafety.TryDeleteSupersededUpscaledSourceAsync(
                source,
                target,
                _logger,
                moveSpy,
                _ => { },
                File.Exists,
                _ => Task.FromResult<(bool Verified, string? Reason)>((false, "target refused")),
                ct,
                beforeFirstWrite: BeforeFirstWrite
            );

        Assert.False(preVerifyRefusal.Deleted);
        Assert.Equal("target refused", preVerifyRefusal.FailureReason);
        Assert.Equal(0, Volatile.Read(ref beforeFirstWriteCalls));
        Assert.Equal(0, Volatile.Read(ref moveCalls));
        Assert.True(File.Exists(source));

        // Missing preserved target.
        string missingTarget = Path.Combine(_tempDir, "before-refusal-missing.cbz");
        QuarantineDeleteCoreResult missingTargetRefusal =
            await ArchiveFileSafety.TryDeleteSupersededUpscaledSourceAsync(
                source,
                missingTarget,
                _logger,
                moveSpy,
                _ => { },
                File.Exists,
                _ => Task.FromResult<(bool Verified, string? Reason)>((true, null)),
                ct,
                beforeFirstWrite: BeforeFirstWrite
            );

        Assert.False(missingTargetRefusal.Deleted);
        Assert.Equal(0, Volatile.Read(ref beforeFirstWriteCalls));
        Assert.Equal(0, Volatile.Read(ref moveCalls));
        Assert.True(File.Exists(source));

        // Same lexical path for source and target.
        QuarantineDeleteCoreResult samePathRefusal =
            await ArchiveFileSafety.TryDeleteSupersededUpscaledSourceAsync(
                source,
                source,
                _logger,
                moveSpy,
                _ => { },
                File.Exists,
                _ => Task.FromResult<(bool Verified, string? Reason)>((true, null)),
                ct,
                beforeFirstWrite: BeforeFirstWrite
            );

        Assert.False(samePathRefusal.Deleted);
        Assert.Equal(0, Volatile.Read(ref beforeFirstWriteCalls));
        Assert.Equal(0, Volatile.Read(ref moveCalls));
        Assert.True(File.Exists(source));
        Assert.Empty(
            Directory.GetFiles(directory, ".miwu-delete-*.tmp", SearchOption.TopDirectoryOnly)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryDeleteSupersededUpscaledSource_BeforeFirstWrite_CalledOnceImmediatelyBeforeMoveOnSuccess()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string sourceDirectory = Path.Combine(_tempDir, "before-success-source");
        Directory.CreateDirectory(sourceDirectory);
        string source = Path.Combine(sourceDirectory, "chapter.cbz");
        string target = Path.Combine(_tempDir, "before-success-target.cbz");
        byte[] sourceBytes = "before-success-source-bytes"u8.ToArray();
        await File.WriteAllBytesAsync(source, sourceBytes, ct);
        await File.WriteAllBytesAsync(target, "before-success-target-bytes"u8.ToArray(), ct);

        var events = new List<string>();
        int beforeFirstWriteCalls = 0;
        int sourceExistedAtCallback = 0;
        int tempCountAtCallback = -1;
        QuarantineDeleteCoreResult result =
            await ArchiveFileSafety.TryDeleteSupersededUpscaledSourceAsync(
                source,
                target,
                _logger,
                (from, to, overwrite) =>
                {
                    events.Add("move");
                    File.Move(from, to, overwrite);
                },
                File.Delete,
                File.Exists,
                _ =>
                {
                    events.Add("verify");
                    return Task.FromResult<(bool Verified, string? Reason)>((true, null));
                },
                ct,
                beforeFirstWrite: () =>
                {
                    Interlocked.Increment(ref beforeFirstWriteCalls);
                    events.Add("beforeFirstWrite");
                    sourceExistedAtCallback = File.Exists(source) ? 1 : 0;
                    tempCountAtCallback = Directory
                        .GetFiles(
                            sourceDirectory,
                            ".miwu-delete-*.tmp",
                            SearchOption.TopDirectoryOnly
                        )
                        .Length;
                }
            );

        Assert.True(result.Deleted);
        Assert.Null(result.RemainingQuarantinePath);
        Assert.Equal(1, Volatile.Read(ref beforeFirstWriteCalls));
        Assert.Equal(1, sourceExistedAtCallback);
        Assert.Equal(0, tempCountAtCallback);
        Assert.Equal(["verify", "beforeFirstWrite", "move", "verify"], events);
        Assert.False(File.Exists(source));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryDeleteSupersededUpscaledSource_BeforeFirstWrite_CalledOnceImmediatelyBeforeMoveOnPostMoveFailure()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string sourceDirectory = Path.Combine(_tempDir, "before-postfail-source");
        Directory.CreateDirectory(sourceDirectory);
        string source = Path.Combine(sourceDirectory, "chapter.cbz");
        string target = Path.Combine(_tempDir, "before-postfail-target.cbz");
        byte[] sourceBytes = "before-postfail-source-bytes"u8.ToArray();
        byte[] targetBytes = "before-postfail-target-bytes"u8.ToArray();
        await File.WriteAllBytesAsync(source, sourceBytes, ct);
        await File.WriteAllBytesAsync(target, targetBytes, ct);

        var events = new List<string>();
        int beforeFirstWriteCalls = 0;
        int sourceExistedAtCallback = 0;
        int tempCountAtCallback = -1;
        int verifyCalls = 0;
        QuarantineDeleteCoreResult result =
            await ArchiveFileSafety.TryDeleteSupersededUpscaledSourceAsync(
                source,
                target,
                _logger,
                (from, to, overwrite) =>
                {
                    events.Add("move");
                    File.Move(from, to, overwrite);
                },
                _ => { },
                File.Exists,
                _ =>
                {
                    int call = Interlocked.Increment(ref verifyCalls);
                    events.Add($"verify{call}");
                    return call == 1
                        ? Task.FromResult<(bool Verified, string? Reason)>((true, null))
                        : Task.FromResult<(bool Verified, string? Reason)>(
                            (false, "post-move target changed")
                        );
                },
                ct,
                beforeFirstWrite: () =>
                {
                    Interlocked.Increment(ref beforeFirstWriteCalls);
                    events.Add("beforeFirstWrite");
                    sourceExistedAtCallback = File.Exists(source) ? 1 : 0;
                    tempCountAtCallback = Directory
                        .GetFiles(
                            sourceDirectory,
                            ".miwu-delete-*.tmp",
                            SearchOption.TopDirectoryOnly
                        )
                        .Length;
                }
            );

        Assert.False(result.Deleted);
        Assert.Null(result.RemainingQuarantinePath);
        Assert.Equal(1, Volatile.Read(ref beforeFirstWriteCalls));
        Assert.Equal(1, sourceExistedAtCallback);
        Assert.Equal(0, tempCountAtCallback);
        Assert.Equal(["verify1", "beforeFirstWrite", "move", "verify2", "move"], events);
        Assert.True(File.Exists(source));
        Assert.Equal(sourceBytes, await File.ReadAllBytesAsync(source, ct));
        Assert.Equal(targetBytes, await File.ReadAllBytesAsync(target, ct));
        Assert.Empty(
            Directory.GetFiles(sourceDirectory, ".miwu-delete-*.tmp", SearchOption.TopDirectoryOnly)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryDeleteSupersededUpscaledSource_PostMoveVerifyException_RestoresSourceAndReturnsFailure()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string sourceDirectory = Path.Combine(_tempDir, "postverify-throw-source");
        Directory.CreateDirectory(sourceDirectory);
        string source = Path.Combine(sourceDirectory, "chapter.cbz");
        string target = Path.Combine(_tempDir, "postverify-throw-target.cbz");
        byte[] sourceBytes = "postverify-throw-source"u8.ToArray();
        byte[] targetBytes = "postverify-throw-target"u8.ToArray();
        await File.WriteAllBytesAsync(source, sourceBytes, ct);
        await File.WriteAllBytesAsync(target, targetBytes, ct);

        int verifyCalls = 0;
        bool deleteCalled = false;
        QuarantineDeleteCoreResult result =
            await ArchiveFileSafety.TryDeleteSupersededUpscaledSourceAsync(
                source,
                target,
                _logger,
                File.Move,
                _ => deleteCalled = true,
                File.Exists,
                _ =>
                {
                    int call = Interlocked.Increment(ref verifyCalls);
                    if (call == 1)
                    {
                        return Task.FromResult<(bool Verified, string? Reason)>((true, null));
                    }

                    throw new InvalidOperationException("verification crashed");
                },
                ct
            );

        Assert.False(result.Deleted);
        Assert.False(result.Verified);
        Assert.Equal(2, verifyCalls);
        Assert.False(deleteCalled);
        Assert.Null(result.RemainingQuarantinePath);
        Assert.True(
            result.FailureReason?.Contains(
                "failed after the source entry was moved",
                StringComparison.Ordinal
            ) == true
        );
        Assert.True(
            result.FailureReason?.Contains(
                "strong verification of the preserved target threw an unexpected error",
                StringComparison.Ordinal
            ) == true
        );
        Assert.True(
            result.FailureReason?.Contains("verification crashed", StringComparison.Ordinal) == true
        );
        Assert.True(File.Exists(source));
        Assert.Equal(sourceBytes, await File.ReadAllBytesAsync(source, ct));
        Assert.Equal(targetBytes, await File.ReadAllBytesAsync(target, ct));
        Assert.Empty(
            Directory.GetFiles(sourceDirectory, ".miwu-delete-*.tmp", SearchOption.TopDirectoryOnly)
        );
        AssertWarningLoggedContainingAll(
            "Restored superseded upscaled source",
            "failed after the source entry was moved"
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ValidateQuarantineDeleteContext_SupersededPolicy_SourceOutsideRootUsesSupersededWording()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string root = Path.Combine(_tempDir, "context-superseded-root");
        string outside = Path.Combine(_tempDir, "context-superseded-outside");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(outside);
        string source = Path.Combine(outside, "source.cbz");
        string target = Path.Combine(root, "target.cbz");
        byte[] bytes = "context-superseded"u8.ToArray();
        await File.WriteAllBytesAsync(source, bytes, ct);
        await File.WriteAllBytesAsync(target, bytes, ct);
        OriginalArchiveIndex snapshot = OriginalArchiveIndex.FromEntries(
            [],
            isComplete: true,
            libraryRoots: [root]
        );

        await using LibraryMutationBatch held = await LibraryArchiveMutationGate.AcquireBatchAsync(
            [root],
            ct
        );
        bool valid = ArchiveFileSafety.ValidateQuarantineDeleteContext(
            source,
            target,
            root,
            held,
            snapshot,
            out string? failureReason,
            policy: QuarantineDeleteContextPolicy.SupersededUpscaledSource
        );

        Assert.False(valid);
        Assert.NotNull(failureReason);
        Assert.Contains("superseded source", failureReason!, StringComparison.Ordinal);
        Assert.Contains("not strictly under library root", failureReason, StringComparison.Ordinal);
        Assert.DoesNotContain("duplicate", failureReason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ValidateQuarantineDeleteContext_SupersededPolicy_RequiresLibraryRootAndHeldBatchWithoutDuplicateWording()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string root = Path.Combine(_tempDir, "context-superseded-required-root");
        Directory.CreateDirectory(root);
        string source = Path.Combine(root, "source.cbz");
        string target = Path.Combine(root, "target.cbz");
        byte[] bytes = "context-required"u8.ToArray();
        await File.WriteAllBytesAsync(source, bytes, ct);
        await File.WriteAllBytesAsync(target, bytes, ct);

        bool missingRoot = ArchiveFileSafety.ValidateQuarantineDeleteContext(
            source,
            target,
            libraryRoot: null,
            heldLibraryBatch: null,
            protectedOriginals: null,
            out string? missingRootReason,
            policy: QuarantineDeleteContextPolicy.SupersededUpscaledSource
        );

        Assert.False(missingRoot);
        Assert.NotNull(missingRootReason);
        Assert.Contains(
            "a library root is required for a superseded upscaled source deletion",
            missingRootReason!,
            StringComparison.Ordinal
        );
        Assert.DoesNotContain("duplicate", missingRootReason, StringComparison.OrdinalIgnoreCase);

        bool missingBatch = ArchiveFileSafety.ValidateQuarantineDeleteContext(
            source,
            target,
            libraryRoot: root,
            heldLibraryBatch: null,
            protectedOriginals: null,
            out string? missingBatchReason,
            policy: QuarantineDeleteContextPolicy.SupersededUpscaledSource
        );

        Assert.False(missingBatch);
        Assert.NotNull(missingBatchReason);
        Assert.Contains(
            "a held library mutation batch is required for a superseded upscaled source deletion",
            missingBatchReason!,
            StringComparison.Ordinal
        );
        Assert.DoesNotContain("duplicate", missingBatchReason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ValidateQuarantineDeleteContext_DuplicatePolicy_PreservesDuplicateWording()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string root = Path.Combine(_tempDir, "context-duplicate-root");
        string outside = Path.Combine(_tempDir, "context-duplicate-outside");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(outside);
        string outsideSource = Path.Combine(outside, "source.cbz");
        string insideSource = Path.Combine(root, "source.cbz");
        string target = Path.Combine(root, "target.cbz");
        byte[] bytes = "context-duplicate"u8.ToArray();
        await File.WriteAllBytesAsync(outsideSource, bytes, ct);
        await File.WriteAllBytesAsync(insideSource, bytes, ct);
        await File.WriteAllBytesAsync(target, bytes, ct);

        bool missingRoot = ArchiveFileSafety.ValidateQuarantineDeleteContext(
            insideSource,
            target,
            libraryRoot: null,
            heldLibraryBatch: null,
            protectedOriginals: null,
            out string? missingRootReason,
            policy: QuarantineDeleteContextPolicy.Duplicate
        );

        Assert.False(missingRoot);
        Assert.NotNull(missingRootReason);
        Assert.Contains(
            "a library root is required for a duplicate archive deletion",
            missingRootReason!,
            StringComparison.Ordinal
        );
        Assert.DoesNotContain("superseded", missingRootReason, StringComparison.OrdinalIgnoreCase);

        OriginalArchiveIndex snapshot = OriginalArchiveIndex.FromEntries(
            [],
            isComplete: true,
            libraryRoots: [root]
        );
        await using LibraryMutationBatch held = await LibraryArchiveMutationGate.AcquireBatchAsync(
            [root],
            ct
        );
        bool outsideValid = ArchiveFileSafety.ValidateQuarantineDeleteContext(
            outsideSource,
            target,
            root,
            held,
            snapshot,
            out string? outsideReason,
            policy: QuarantineDeleteContextPolicy.Duplicate
        );

        Assert.False(outsideValid);
        Assert.NotNull(outsideReason);
        Assert.Contains("duplicate source", outsideReason!, StringComparison.Ordinal);
        Assert.Contains("not strictly under library root", outsideReason, StringComparison.Ordinal);
        Assert.DoesNotContain("superseded", outsideReason, StringComparison.OrdinalIgnoreCase);

        bool missingBatch = ArchiveFileSafety.ValidateQuarantineDeleteContext(
            insideSource,
            target,
            libraryRoot: root,
            heldLibraryBatch: null,
            protectedOriginals: null,
            out string? missingBatchReason,
            policy: QuarantineDeleteContextPolicy.Duplicate
        );

        Assert.False(missingBatch);
        Assert.NotNull(missingBatchReason);
        Assert.Contains(
            "a held library mutation batch is required for a duplicate archive deletion",
            missingBatchReason!,
            StringComparison.Ordinal
        );
        Assert.DoesNotContain("superseded", missingBatchReason, StringComparison.OrdinalIgnoreCase);
    }

    private void AssertInformationLogged(string fragment)
    {
        _logger
            .Received()
            .Log(
                LogLevel.Information,
                Arg.Any<EventId>(),
                Arg.Is<object>(o => o.ToString()!.Contains(fragment)),
                Arg.Any<Exception>(),
                Arg.Any<Func<object, Exception?, string>>()
            );
    }

    private static bool TryCreateLink(Action create)
    {
        try
        {
            create();
            return true;
        }
        catch (Exception ex)
            when (ex
                    is IOException
                        or UnauthorizedAccessException
                        or PlatformNotSupportedException
                        or System.Security.SecurityException
            )
        {
            return false;
        }
    }

    private void AssertWarningLogged(string fragment)
    {
        _logger
            .Received()
            .Log(
                LogLevel.Warning,
                Arg.Any<EventId>(),
                Arg.Is<object>(o => o.ToString()!.Contains(fragment)),
                Arg.Any<Exception>(),
                Arg.Any<Func<object, Exception?, string>>()
            );
    }

    private void AssertWarningLoggedContainingAll(params string[] fragments)
    {
        _logger
            .Received()
            .Log(
                LogLevel.Warning,
                Arg.Any<EventId>(),
                Arg.Is<object>(o => fragments.All(fragment => o.ToString()!.Contains(fragment))),
                Arg.Any<Exception>(),
                Arg.Any<Func<object, Exception?, string>>()
            );
    }

    private sealed class CapturingLogger : ILogger
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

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
            Entries.Add((logLevel, formatter(state, exception)));
        }
    }
}
