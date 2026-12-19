using MangaIngestWithUpscaling.Helpers;

namespace MangaIngestWithUpscaling.Tests.Services.LibraryIntegrity.Helpers;

public class ArchiveFileSafetyLinkEntryTests : IDisposable
{
    private readonly string _tempDir;

    public ArchiveFileSafetyLinkEntryTests()
    {
        _tempDir = Directory.CreateTempSubdirectory("archive-file-safety-links-").FullName;
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // Best effort temp cleanup.
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void IsExistingDirectoryEntryOrLink_DanglingSymlink_IsEntryAndUnresolvable()
    {
        string linkPath = Path.Combine(_tempDir, "dangling.cbz");
        Assert.SkipWhen(
            !TryCreateLink(() =>
                File.CreateSymbolicLink(linkPath, Path.Combine(_tempDir, "missing.cbz"))
            ),
            "Symbolic links are not supported in this environment."
        );

        Assert.NotNull(new FileInfo(linkPath).LinkTarget);
        Assert.True(ArchiveFileSafety.IsExistingDirectoryEntryOrLink(linkPath));
        Assert.True(ArchiveFileSafety.IsUnresolvableLinkEntry(linkPath));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void IsExistingDirectoryEntryOrLink_LoopingSymlink_IsEntryAndUnresolvable()
    {
        string first = Path.Combine(_tempDir, "a.cbz");
        string second = Path.Combine(_tempDir, "b.cbz");
        Assert.SkipWhen(
            !TryCreateLink(() =>
            {
                File.CreateSymbolicLink(first, second);
                File.CreateSymbolicLink(second, first);
            }),
            "Symbolic links are not supported in this environment."
        );

        Assert.NotNull(new FileInfo(first).LinkTarget);
        Assert.True(ArchiveFileSafety.IsExistingDirectoryEntryOrLink(first));
        Assert.True(ArchiveFileSafety.IsUnresolvableLinkEntry(first));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void IsExistingDirectoryEntryOrLink_MissingPathUnderExistingDirectory_ReturnsFalse()
    {
        string missing = Path.Combine(_tempDir, "missing", "Ch1.cbz");
        Assert.False(ArchiveFileSafety.IsExistingDirectoryEntryOrLink(missing));
        Assert.False(ArchiveFileSafety.IsUnresolvableLinkEntry(missing));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void IsUnresolvableLinkEntry_BrokenDirectorySymlinkInAncestor_ReturnsTrue()
    {
        string directoryLink = Path.Combine(_tempDir, "Series");
        Assert.SkipWhen(
            !TryCreateLink(() =>
                Directory.CreateSymbolicLink(directoryLink, Path.Combine(_tempDir, "unmounted"))
            ),
            "Symbolic links are not supported in this environment."
        );
        string candidate = Path.Combine(directoryLink, "Ch1.cbz");
        Assert.False(File.Exists(candidate));
        Assert.True(ArchiveFileSafety.IsUnresolvableLinkEntry(candidate));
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
}
