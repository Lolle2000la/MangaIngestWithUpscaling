using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Testing;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Helpers;

public class EmptyDirectoryCleanupTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly ILogger _logger = Substitute.For<ILogger>();

    public EmptyDirectoryCleanupTests()
    {
        _tempRoot = Directory.CreateTempSubdirectory("empty-cleanup-test-").FullName;
    }

    public void Dispose()
    {
        InternalTestSeams.BeforeDirectoryDelete = null;
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void DeleteIfEmpty_DeletesAnEmptySubdirectoryAndMarksOnce()
    {
        string root = Path.Combine(_tempRoot, "library");
        string empty = Path.Combine(root, "Series");
        Directory.CreateDirectory(empty);
        int markCount = 0;

        bool deleted = EmptyDirectoryCleanup.DeleteIfEmpty(empty, _logger, [root], () =>
            markCount++
        );

        Assert.True(deleted);
        Assert.False(Directory.Exists(empty));
        Assert.True(Directory.Exists(root));
        Assert.Equal(1, markCount);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void DeleteIfEmpty_PreservesProtectedRootAliasAndAncestorWithoutMarking()
    {
        string root = Path.Combine(_tempRoot, "library");
        Directory.CreateDirectory(root);
        int markCount = 0;

        Assert.False(EmptyDirectoryCleanup.DeleteIfEmpty(root, _logger, [root], () => markCount++));
        Assert.True(Directory.Exists(root));

        string ancestor = Path.Combine(_tempRoot, "ancestor");
        string missingRootInside = Path.Combine(ancestor, "configured-root");
        Directory.CreateDirectory(ancestor);
        Assert.False(
            EmptyDirectoryCleanup.DeleteIfEmpty(ancestor, _logger, [missingRootInside], () =>
                markCount++
            )
        );
        Assert.True(Directory.Exists(ancestor));

        string alias = Path.Combine(_tempRoot, "library-alias");
        string aliasTarget = Path.Combine(root, "empty-target");
        Directory.CreateDirectory(aliasTarget);
        try
        {
            Directory.CreateSymbolicLink(alias, root);
        }
        catch (Exception ex)
            when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Assert.Skip("Symbolic links are not supported in this environment.");
        }

        Assert.False(
            EmptyDirectoryCleanup.DeleteIfEmpty(alias, _logger, [root], () => markCount++)
        );
        Assert.True(Directory.Exists(root));
        Assert.True(Directory.Exists(aliasTarget));
        Assert.Equal(0, markCount);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void DeleteIfEmpty_PreservesMissingNonEmptyAndSafetyArtifactDirectories()
    {
        string root = Path.Combine(_tempRoot, "library");
        Directory.CreateDirectory(root);
        string missing = Path.Combine(root, "missing");
        string occupied = Path.Combine(root, "occupied");
        Directory.CreateDirectory(occupied);
        string content = Path.Combine(occupied, "chapter.cbz");
        File.WriteAllText(content, "content");
        string withArtifact = Path.Combine(root, "artifact");
        Directory.CreateDirectory(withArtifact);
        string artifact = Path.Combine(
            withArtifact,
            $"{TempSiblingPath.DeleteQuarantinePrefix}0123456789abcdef.tmp"
        );
        File.WriteAllText(artifact, "recovery bytes");
        int markCount = 0;

        Assert.False(
            EmptyDirectoryCleanup.DeleteIfEmpty(missing, _logger, [root], () => markCount++)
        );
        Assert.False(
            EmptyDirectoryCleanup.DeleteIfEmpty(occupied, _logger, [root], () => markCount++)
        );
        Assert.False(
            EmptyDirectoryCleanup.DeleteIfEmpty(withArtifact, _logger, [root], () => markCount++)
        );
        Assert.True(File.Exists(content));
        Assert.True(File.Exists(artifact));
        Assert.Equal(0, markCount);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void DeleteIfEmpty_WhenDeleteFailsAfterPrecheck_PreservesDirectoryAndDoesNotMark()
    {
        string root = Path.Combine(_tempRoot, "library");
        string empty = Path.Combine(root, "Series");
        Directory.CreateDirectory(empty);
        int markCount = 0;
        Action<string>? previous = InternalTestSeams.BeforeDirectoryDelete;
        InternalTestSeams.BeforeDirectoryDelete = path =>
        {
            if (string.Equals(path, empty, StringComparison.Ordinal))
            {
                throw new IOException("injected directory deletion failure");
            }
        };
        try
        {
            bool deleted = EmptyDirectoryCleanup.DeleteIfEmpty(empty, _logger, [root], () =>
                markCount++
            );

            Assert.False(deleted);
            Assert.True(Directory.Exists(empty));
            Assert.Equal(0, markCount);
        }
        finally
        {
            InternalTestSeams.BeforeDirectoryDelete = previous;
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void DeleteEmptySubdirectories_RemovesEmptyNestedFoldersPreservesRootAndMarksOnce()
    {
        string root = Path.Combine(_tempRoot, "library");
        string nested = Path.Combine(root, "a", "b");
        Directory.CreateDirectory(nested);
        int markCount = 0;

        bool deleted = EmptyDirectoryCleanup.DeleteEmptySubdirectories(root, _logger, [root], () =>
            markCount++
        );

        Assert.True(deleted);
        Assert.False(Directory.Exists(Path.Combine(root, "a")));
        Assert.True(Directory.Exists(root));
        Assert.Equal(1, markCount);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void DeleteEmptySubdirectories_WithMissingOrEmptyStart_ReturnsFalseWithoutThrowing()
    {
        string root = Path.Combine(_tempRoot, "library");
        Directory.CreateDirectory(root);
        string missing = Path.Combine(_tempRoot, "missing");
        int markCount = 0;

        Assert.False(
            EmptyDirectoryCleanup.DeleteEmptySubdirectories(missing, _logger, [root], () =>
                markCount++
            )
        );
        Assert.False(
            EmptyDirectoryCleanup.DeleteEmptySubdirectories(root, _logger, [root], () =>
                markCount++
            )
        );
        Assert.Equal(0, markCount);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void DeleteEmptySubdirectories_PreservesNonEmptyAndSafetyArtifactSubdirectories()
    {
        string root = Path.Combine(_tempRoot, "library");
        string occupied = Path.Combine(root, "occupied");
        Directory.CreateDirectory(occupied);
        string content = Path.Combine(occupied, "chapter.cbz");
        File.WriteAllText(content, "content");
        string withArtifact = Path.Combine(root, "artifact");
        Directory.CreateDirectory(withArtifact);
        string artifact = Path.Combine(
            withArtifact,
            $"{TempSiblingPath.DeleteQuarantinePrefix}0123456789abcdef.tmp"
        );
        File.WriteAllText(artifact, "recovery bytes");
        int markCount = 0;

        bool deleted = EmptyDirectoryCleanup.DeleteEmptySubdirectories(root, _logger, [root], () =>
            markCount++
        );

        Assert.False(deleted);
        Assert.True(File.Exists(content));
        Assert.True(File.Exists(artifact));
        Assert.Equal(0, markCount);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void DeleteEmptySubdirectories_PreservesProtectedRootAliasAndNestedProtectedRootWithoutMarking()
    {
        string root = Path.Combine(_tempRoot, "library");
        string emptyChild = Path.Combine(root, "Empty");
        Directory.CreateDirectory(emptyChild);
        int markCount = 0;

        Assert.True(
            EmptyDirectoryCleanup.DeleteEmptySubdirectories(root, _logger, [root], () =>
                markCount++
            )
        );
        Assert.False(Directory.Exists(emptyChild));
        Assert.True(Directory.Exists(root));
        Assert.Equal(1, markCount);

        markCount = 0;
        string nestedRoot = Path.Combine(root, "nested-library");
        string nestedEmpty = Path.Combine(nestedRoot, "Series");
        string outerEmpty = Path.Combine(root, "outer-empty");
        Directory.CreateDirectory(nestedEmpty);
        Directory.CreateDirectory(outerEmpty);
        Assert.True(
            EmptyDirectoryCleanup.DeleteEmptySubdirectories(root, _logger, [root, nestedRoot], () =>
                markCount++
            )
        );
        Assert.False(Directory.Exists(outerEmpty));
        Assert.True(Directory.Exists(nestedRoot));
        Assert.True(Directory.Exists(nestedEmpty));
        Assert.Equal(1, markCount);

        markCount = 0;
        string alias = Path.Combine(_tempRoot, "library-alias");
        string aliasEmpty = Path.Combine(root, "alias-empty");
        Directory.CreateDirectory(aliasEmpty);
        try
        {
            Directory.CreateSymbolicLink(alias, root);
        }
        catch (Exception ex)
            when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Assert.Skip("Symbolic links are not supported in this environment.");
        }

        Assert.False(
            EmptyDirectoryCleanup.DeleteEmptySubdirectories(alias, _logger, [root], () =>
                markCount++
            )
        );
        Assert.True(Directory.Exists(aliasEmpty));
        Assert.Equal(0, markCount);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void DeleteEmptyParents_DeletesEmptyChainUpToProtectedRootAndMarksOnce()
    {
        string root = Path.Combine(_tempRoot, "library");
        string nested = Path.Combine(root, "Series", "Volume 1");
        Directory.CreateDirectory(nested);
        int markCount = 0;

        bool deleted = EmptyDirectoryCleanup.DeleteEmptyParents(nested, _logger, [root], () =>
            markCount++
        );

        Assert.True(deleted);
        Assert.False(Directory.Exists(Path.Combine(root, "Series")));
        Assert.True(Directory.Exists(root));
        Assert.Equal(1, markCount);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void DeleteEmptyParents_DoesNotDeleteUnrelatedEmptyDirectoryOrParentWithFiles()
    {
        string root = Path.Combine(_tempRoot, "library");
        string unrelatedEmpty = Path.Combine(root, "Unrelated Empty");
        string occupiedParent = Path.Combine(root, "Series");
        string emptiedChild = Path.Combine(occupiedParent, "Volume 1");
        Directory.CreateDirectory(unrelatedEmpty);
        Directory.CreateDirectory(emptiedChild);
        string siblingFile = Path.Combine(occupiedParent, "chapter2.cbz");
        File.WriteAllText(siblingFile, "content");
        int markCount = 0;

        bool deleted = EmptyDirectoryCleanup.DeleteEmptyParents(emptiedChild, _logger, [root], () =>
            markCount++
        );

        Assert.True(deleted);
        Assert.False(Directory.Exists(emptiedChild));
        Assert.True(Directory.Exists(occupiedParent));
        Assert.True(File.Exists(siblingFile));
        Assert.True(Directory.Exists(unrelatedEmpty));
        Assert.Equal(1, markCount);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void DeleteEmptyParents_WhenStartDirectoryWasAlreadyRemoved_CleansEmptyAncestorInsideRoot()
    {
        string root = Path.Combine(_tempRoot, "library");
        string seriesDirectory = Path.Combine(root, "Series");
        Directory.CreateDirectory(seriesDirectory);
        string alreadyRemoved = Path.Combine(seriesDirectory, "Volume 1");
        int markCount = 0;

        bool deleted = EmptyDirectoryCleanup.DeleteEmptyParents(
            alreadyRemoved,
            _logger,
            [root],
            () => markCount++
        );

        Assert.True(deleted);
        Assert.False(Directory.Exists(seriesDirectory));
        Assert.True(Directory.Exists(root));
        Assert.Equal(1, markCount);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void DeleteEmptyParents_PreservesProtectedRootAncestorOutsideRootAndAliasWithoutMarking()
    {
        string root = Path.Combine(_tempRoot, "library");
        Directory.CreateDirectory(root);
        string outside = Path.Combine(_tempRoot, "outside");
        Directory.CreateDirectory(outside);
        int markCount = 0;

        Assert.False(
            EmptyDirectoryCleanup.DeleteEmptyParents(root, _logger, [root], () => markCount++)
        );
        Assert.True(Directory.Exists(root));

        Assert.False(
            EmptyDirectoryCleanup.DeleteEmptyParents(outside, _logger, [root], () => markCount++)
        );
        Assert.True(Directory.Exists(outside));

        string alias = Path.Combine(_tempRoot, "library-alias");
        string aliasTarget = Path.Combine(root, "empty-target");
        Directory.CreateDirectory(aliasTarget);
        try
        {
            Directory.CreateSymbolicLink(alias, root);
        }
        catch (Exception ex)
            when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Assert.Skip("Symbolic links are not supported in this environment.");
        }

        Assert.False(
            EmptyDirectoryCleanup.DeleteEmptyParents(alias, _logger, [root], () => markCount++)
        );
        Assert.True(Directory.Exists(root));
        Assert.True(Directory.Exists(aliasTarget));
        Assert.Equal(0, markCount);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void DeleteEmptyParents_PreservesNonEmptyAndSafetyArtifactDirectories()
    {
        string root = Path.Combine(_tempRoot, "library");
        string withArtifact = Path.Combine(root, "Series", "Artifact");
        Directory.CreateDirectory(withArtifact);
        string artifact = Path.Combine(
            withArtifact,
            $"{TempSiblingPath.DeleteQuarantinePrefix}0123456789abcdef.tmp"
        );
        File.WriteAllText(artifact, "recovery bytes");
        int markCount = 0;

        Assert.False(
            EmptyDirectoryCleanup.DeleteEmptyParents(withArtifact, _logger, [root], () =>
                markCount++
            )
        );
        Assert.True(Directory.Exists(withArtifact));
        Assert.True(Directory.Exists(Path.Combine(root, "Series")));
        Assert.True(File.Exists(artifact));
        Assert.Equal(0, markCount);
    }
}
