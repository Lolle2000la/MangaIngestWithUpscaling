using MangaIngestWithUpscaling.Helpers;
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
    public void AreSamePhysicalFile_DetectsDirectoryAndFileSymlinkAliases()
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
        Assert.True(ArchiveFileSafety.AreSamePhysicalFile(viaDirectoryLink, realFile));
        Assert.True(ArchiveFileSafety.AreSamePhysicalFile(fileLink, realFile));
        Assert.True(ArchiveFileSafety.AreSamePhysicalFile(realFile, realFile));
        Assert.False(
            ArchiveFileSafety.AreSamePhysicalFile(realFile, Path.Combine(_tempDir, "unrelated.cbz"))
        );
        // Fail closed: an unknown identity must not be treated as distinct by deletion callers.
        Assert.True(ArchiveFileSafety.AreSamePhysicalFile(realFile, null));
        Assert.True(ArchiveFileSafety.AreSamePhysicalFile(null, realFile));
        Assert.True(ArchiveFileSafety.AreSamePhysicalFile(null, null));
        Assert.True(ArchiveFileSafety.AreSamePhysicalFile("", realFile));
        Assert.False(
            ArchiveFileSafety.IsDefinitelyDistinctPhysicalFile(viaDirectoryLink, realFile)
        );
        Assert.False(ArchiveFileSafety.IsDefinitelyDistinctPhysicalFile(realFile, null));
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
        Assert.True(ArchiveFileSafety.AreSamePhysicalFile(brokenLink, realFile));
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
    public async Task AreLibraryRootsSameOrAliasedAsync_DetectsEqualAliasedAndDistinctRoots()
    {
        string leftRoot = Path.Combine(_tempDir, "left-root");
        string rightRoot = Path.Combine(_tempDir, "right-root");
        string missingRoot = Path.Combine(_tempDir, "missing-root");
        Directory.CreateDirectory(leftRoot);
        Directory.CreateDirectory(rightRoot);

        Assert.True(
            await ArchiveFileSafety.AreLibraryRootsSameOrAliasedAsync(
                leftRoot,
                leftRoot,
                _logger,
                TestContext.Current.CancellationToken
            )
        );
        Assert.False(
            await ArchiveFileSafety.AreLibraryRootsSameOrAliasedAsync(
                leftRoot,
                rightRoot,
                _logger,
                TestContext.Current.CancellationToken
            )
        );
        Assert.False(
            await ArchiveFileSafety.AreLibraryRootsSameOrAliasedAsync(
                leftRoot,
                missingRoot,
                _logger,
                TestContext.Current.CancellationToken
            )
        );
        Assert.False(
            await ArchiveFileSafety.AreLibraryRootsSameOrAliasedAsync(
                null,
                rightRoot,
                _logger,
                TestContext.Current.CancellationToken
            )
        );
        Assert.False(
            await ArchiveFileSafety.AreLibraryRootsSameOrAliasedAsync(
                " ",
                rightRoot,
                _logger,
                TestContext.Current.CancellationToken
            )
        );
        Assert.True(
            await ArchiveFileSafety.AreLibraryRootsSameOrAliasedAsync(
                "bad\0root",
                rightRoot,
                _logger,
                TestContext.Current.CancellationToken
            ),
            "Unknown root identity must fail closed as aliased."
        );

        string linkedRightRoot = Path.Combine(_tempDir, "linked-right-root");
        if (!TryCreateLink(() => Directory.CreateSymbolicLink(linkedRightRoot, leftRoot)))
        {
            Assert.Skip("Symbolic links are not supported in this environment.");
        }

        Assert.True(
            await ArchiveFileSafety.AreLibraryRootsSameOrAliasedAsync(
                leftRoot,
                linkedRightRoot,
                _logger,
                TestContext.Current.CancellationToken
            )
        );
        Assert.Empty(Directory.GetFiles(leftRoot, ".miwu-root-alias-probe-*.tmp"));
        Assert.Empty(Directory.GetFiles(rightRoot, ".miwu-root-alias-probe-*.tmp"));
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
        Assert.Equal(ArchiveMutationDecision.Proceed, missingDistinct.Action);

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

        Assert.Equal(ArchiveMutationDecision.Refuse, decision.Action);
        Assert.Contains("probe", decision.Reason);
        Assert.Empty(Directory.GetFiles(leftRoot, ".miwu-root-alias-probe-*.tmp"));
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
}
