using MangaIngestWithUpscaling.Shared.Helpers;

namespace MangaIngestWithUpscaling.Shared.Tests.Helpers;

public sealed class SafeFileMoveTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        $"miwu-safe-move-tests-{Guid.NewGuid():N}"
    );

    public SafeFileMoveTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void AreSameDevice_SameDirectory_ReturnsTrue()
    {
        string source = Path.Combine(_root, "source.cbz");
        string dest = Path.Combine(_root, "dest.cbz");
        File.WriteAllText(source, "payload");

        Assert.True(SafeFileMove.AreSameDevice(source, dest));
    }

    [Fact]
    public void AreSameDevice_MissingSourceOrDestinationDirectory_ReturnsFalse()
    {
        string missingSource = Path.Combine(_root, "missing.cbz");
        string destInExistingDir = Path.Combine(_root, "dest.cbz");
        Assert.False(SafeFileMove.AreSameDevice(missingSource, destInExistingDir));

        string existingSource = Path.Combine(_root, "source.cbz");
        File.WriteAllText(existingSource, "payload");
        string destInMissingDir = Path.Combine(_root, "does-not-exist", "dest.cbz");
        Assert.False(SafeFileMove.AreSameDevice(existingSource, destInMissingDir));
    }

    [Fact]
    public void MoveCore_SameDevice_UsesFastPathWithoutCopying()
    {
        string source = Path.Combine(_root, "source.cbz");
        string dest = Path.Combine(_root, "dest.cbz");
        File.WriteAllText(source, "same-device-bytes");

        bool copyCalled = false;
        string? permissionTarget = null;

        SafeFileMove.MoveCore(
            source,
            dest,
            overwrite: false,
            applyPermissions: path => permissionTarget = path,
            tempTag: "test",
            areSameDevice: (_, _) => true,
            copyFile: (_, _) => copyCalled = true
        );

        Assert.False(copyCalled);
        Assert.False(File.Exists(source));
        Assert.Equal("same-device-bytes", File.ReadAllText(dest));
        Assert.Equal(dest, permissionTarget);
    }

    [Fact]
    public void MoveCore_CrossDevice_CopiesViaSiblingAppliesPermissionsBeforeRenameAndDeletesSource()
    {
        string source = Path.Combine(_root, "source.cbz");
        string dest = Path.Combine(_root, "dest.cbz");
        File.WriteAllText(source, "cross-device-bytes");

        string? copiedTempPath = null;
        string? permissionPath = null;
        bool destExistedDuringPermissions = true;

        SafeFileMove.MoveCore(
            source,
            dest,
            overwrite: false,
            applyPermissions: path =>
            {
                permissionPath = path;
                destExistedDuringPermissions = File.Exists(dest);
            },
            tempTag: "xdev",
            areSameDevice: (_, _) => false,
            copyFile: (src, tmp) =>
            {
                copiedTempPath = tmp;
                File.Copy(src, tmp, overwrite: false);
            }
        );

        Assert.NotNull(copiedTempPath);
        Assert.Equal(_root, Path.GetDirectoryName(copiedTempPath));
        Assert.True(TempSiblingPath.IsReplacementName(Path.GetFileName(copiedTempPath)));
        Assert.Equal(copiedTempPath, permissionPath);
        Assert.False(destExistedDuringPermissions);
        Assert.False(File.Exists(copiedTempPath));
        Assert.False(File.Exists(source));
        Assert.Equal("cross-device-bytes", File.ReadAllText(dest));
    }

    [Fact]
    public void MoveCore_CrossDevice_OverwriteFalse_ThrowsAndPreservesBothFiles()
    {
        string source = Path.Combine(_root, "source.cbz");
        string dest = Path.Combine(_root, "dest.cbz");
        File.WriteAllText(source, "new-bytes");
        File.WriteAllText(dest, "existing-bytes");

        bool copyCalled = false;

        Assert.Throws<IOException>(() =>
            SafeFileMove.MoveCore(
                source,
                dest,
                overwrite: false,
                applyPermissions: null,
                tempTag: "xdev",
                areSameDevice: (_, _) => false,
                copyFile: (_, _) => copyCalled = true
            )
        );

        Assert.False(copyCalled);
        Assert.Equal("new-bytes", File.ReadAllText(source));
        Assert.Equal("existing-bytes", File.ReadAllText(dest));
        Assert.Equal(2, Directory.GetFiles(_root).Length);
    }

    [Fact]
    public void MoveCore_CrossDevice_OverwriteTrue_ReplacesDestinationAndRemovesSource()
    {
        string source = Path.Combine(_root, "source.cbz");
        string dest = Path.Combine(_root, "dest.cbz");
        File.WriteAllText(source, "replacement-bytes");
        File.WriteAllText(dest, "old-bytes");

        SafeFileMove.MoveCore(
            source,
            dest,
            overwrite: true,
            applyPermissions: null,
            tempTag: "xdev",
            areSameDevice: (_, _) => false,
            copyFile: (src, tmp) => File.Copy(src, tmp, overwrite: false)
        );

        Assert.False(File.Exists(source));
        Assert.Equal("replacement-bytes", File.ReadAllText(dest));
        Assert.Single(Directory.GetFiles(_root));
    }

    [Fact]
    public void MoveCore_CrossDevice_CopyFailure_CleansUpTempAndPreservesSourceAndDestination()
    {
        string source = Path.Combine(_root, "source.cbz");
        string dest = Path.Combine(_root, "dest.cbz");
        File.WriteAllText(source, "new-bytes");
        File.WriteAllText(dest, "existing-bytes");

        string? createdTemp = null;

        Assert.Throws<IOException>(() =>
            SafeFileMove.MoveCore(
                source,
                dest,
                overwrite: true,
                applyPermissions: null,
                tempTag: "fail",
                areSameDevice: (_, _) => false,
                copyFile: (_, tmp) =>
                {
                    createdTemp = tmp;
                    File.WriteAllText(tmp, "partial");
                    throw new IOException("simulated disk full");
                }
            )
        );

        Assert.NotNull(createdTemp);
        Assert.False(File.Exists(createdTemp));
        Assert.Equal("new-bytes", File.ReadAllText(source));
        Assert.Equal("existing-bytes", File.ReadAllText(dest));
    }

    [Fact]
    public void CopyAtomic_PreservesSourceAndWritesCompleteDestination()
    {
        string source = Path.Combine(_root, "source.cbz");
        string dest = Path.Combine(_root, "dest.cbz");
        File.WriteAllText(source, "atomic-copy-bytes");

        SafeFileMove.CopyAtomic(source, dest, overwrite: false, tempTag: "copy");

        Assert.Equal("atomic-copy-bytes", File.ReadAllText(source));
        Assert.Equal("atomic-copy-bytes", File.ReadAllText(dest));
        Assert.Equal(2, Directory.GetFiles(_root).Length);
    }
}
