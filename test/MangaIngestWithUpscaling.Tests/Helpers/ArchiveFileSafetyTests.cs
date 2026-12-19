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
        Assert.True(ArchiveFileSafety.PathsEqual(null, null));
        Assert.False(ArchiveFileSafety.PathsEqual(path, null));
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
        Assert.False(ArchiveFileSafety.PathsEqual(viaDirectoryLink, realFile));
        Assert.True(ArchiveFileSafety.AreSamePhysicalFile(viaDirectoryLink, realFile));
        Assert.True(ArchiveFileSafety.AreSamePhysicalFile(fileLink, realFile));
        Assert.True(ArchiveFileSafety.AreSamePhysicalFile(realFile, realFile));
        Assert.False(
            ArchiveFileSafety.AreSamePhysicalFile(realFile, Path.Combine(_tempDir, "unrelated.cbz"))
        );
        Assert.False(ArchiveFileSafety.AreSamePhysicalFile(realFile, null));
        Assert.False(ArchiveFileSafety.AreSamePhysicalFile(null, realFile));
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
    public async Task TryDeleteDuplicateFile_WhenDeletionThrows_LogsWarningAndPreservesBoth()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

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
}
