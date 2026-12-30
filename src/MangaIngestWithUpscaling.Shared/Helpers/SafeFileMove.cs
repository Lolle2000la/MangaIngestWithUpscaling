using System.Runtime.InteropServices;
using Mono.Unix.Native;

namespace MangaIngestWithUpscaling.Shared.Helpers;

/// <summary>
///     Moves or copies files without allowing .NET's cross-device <c>EXDEV</c> fallback to rewrite
///     the destination non-atomically in place, and without the <c>LStat</c>+`rename` TOCTOU window
///     for <c>overwrite: false</c> on Linux.
/// </summary>
/// <remarks>
///     On Linux, <see cref="File.Move(string, string, bool)" /> catches <c>EXDEV</c> internally and
///     silently copies directly onto the destination path before unlinking the source, exposing a
///     half-written file to concurrent readers and leaving a partial destination on failure.
///     Additionally, <c>st_dev</c> can match across Linux bind mounts where <c>rename(2)</c> still
///     returns <c>EXDEV</c>. Calling <c>rename(2)</c> / <c>renameat2(RENAME_NOREPLACE)</c> (or
///     <c>link(2)</c> + <c>unlink(2)</c>) directly makes <c>EXDEV</c> the authoritative trigger for
///     the copy-via-sibling-temp, <c>fsync</c>, mode/permission application, atomic rename, and
///     source removal fallback.
/// </remarks>
public static class SafeFileMove
{
    private const int CopyBufferSize = 81920;
    private const int AT_FDCWD = -100;
    private const uint RENAME_NOREPLACE = 1;

    private enum UnixRenameOutcome
    {
        Moved,
        CrossDevice,
    }

    [DllImport("libc", EntryPoint = "renameat2", SetLastError = true)]
    private static extern int RenameAt2(
        int olddirfd,
        string oldpath,
        int newdirfd,
        string newpath,
        uint flags
    );

    private static bool IsUnix =>
        OperatingSystem.IsLinux() || OperatingSystem.IsFreeBSD() || OperatingSystem.IsMacOS();

    /// <summary>
    ///     Returns <c>true</c> only when <paramref name="sourcePath" /> and the parent directory of
    ///     <paramref name="destinationPath" /> are positively confirmed to reside on the same
    ///     device (matching <c>st_dev</c> on Unix, matching volume root on Windows). Fails closed
    ///     (<c>false</c>) whenever the device cannot be determined.
    /// </summary>
    /// <remarks>
    ///     On Linux, bind mounts can share <c>st_dev</c> while still failing <c>rename(2)</c> with
    ///     <c>EXDEV</c>. <see cref="Move" /> and <see cref="TryMoveSameDevice" /> therefore do not
    ///     rely on this check alone; they treat <c>EXDEV</c> from the kernel as authoritative.
    /// </remarks>
    public static bool AreSameDevice(string sourcePath, string destinationPath)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || string.IsNullOrWhiteSpace(destinationPath))
        {
            return false;
        }

        try
        {
            string fullSource = Path.GetFullPath(sourcePath);
            string fullDestination = Path.GetFullPath(destinationPath);
            string? destinationDirectory = Path.GetDirectoryName(fullDestination);
            if (string.IsNullOrEmpty(destinationDirectory))
            {
                return false;
            }

            if (IsUnix)
            {
                // Use lstat for source to match rename(2) (moves the link itself), and stat for
                // the destination directory so directory symlinks resolve to the target mount.
                if (Syscall.lstat(fullSource, out Stat sourceStat) != 0)
                {
                    return false;
                }

                if (Syscall.stat(destinationDirectory, out Stat destinationDirStat) != 0)
                {
                    return false;
                }

                return sourceStat.st_dev == destinationDirStat.st_dev;
            }

            if (OperatingSystem.IsWindows())
            {
                string? sourceRoot = Path.GetPathRoot(fullSource);
                string? destinationRoot = Path.GetPathRoot(fullDestination);
                if (string.IsNullOrEmpty(sourceRoot) || string.IsNullOrEmpty(destinationRoot))
                {
                    return false;
                }

                return string.Equals(
                    sourceRoot,
                    destinationRoot,
                    StringComparison.OrdinalIgnoreCase
                );
            }

            return false;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    ///     Attempts an atomic, non-overwriting same-device move without ever falling back to a
    ///     copy. Returns <c>true</c> if the file was moved; returns <c>false</c> on cross-device
    ///     (<c>EXDEV</c>) or when the two paths do not share a device.
    /// </summary>
    /// <remarks>
    ///     Intended for callers like <c>PageSpoolStore</c> that want to take over the copy step
    ///     themselves (for example, to stream with cancellation or fsync).
    /// </remarks>
    public static bool TryMoveSameDevice(string sourceFileName, string destFileName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceFileName);
        ArgumentException.ThrowIfNullOrWhiteSpace(destFileName);

        if (IsUnix)
        {
            return TryUnixRenameNoCrossDevice(sourceFileName, destFileName, overwrite: false)
                == UnixRenameOutcome.Moved;
        }

        if (!AreSameDevice(sourceFileName, destFileName))
        {
            return false;
        }

        File.Move(sourceFileName, destFileName, overwrite: false);
        return true;
    }

    /// <summary>
    ///     Moves <paramref name="sourceFileName" /> to <paramref name="destFileName" /> using a
    ///     direct kernel rename when both paths share a mount, or a copy-via-sibling-temp +
    ///     fsync + mode/permission application + atomic rename + source delete on <c>EXDEV</c> /
    ///     cross-device paths.
    /// </summary>
    /// <param name="sourceFileName">The source file to move.</param>
    /// <param name="destFileName">The destination file path.</param>
    /// <param name="overwrite">
    ///     When <c>false</c>, atomically refuses to replace an existing entry at
    ///     <paramref name="destFileName" />.
    /// </param>
    /// <param name="applyPermissions">
    ///     Optional callback to apply ownership or permissions. On the same-device path it runs
    ///     after the rename on <paramref name="destFileName" />; on the cross-device path it runs
    ///     on the sibling temp file <em>before</em> the atomic rename so the destination never
    ///     appears with the wrong owner.
    /// </param>
    /// <param name="tempTag">Short tag passed to <see cref="TempSiblingPath.For" />.</param>
    public static void Move(
        string sourceFileName,
        string destFileName,
        bool overwrite = false,
        Action<string>? applyPermissions = null,
        string tempTag = "move"
    ) =>
        MoveCore(
            sourceFileName,
            destFileName,
            overwrite,
            applyPermissions,
            tempTag,
            TrySameDeviceMove,
            CopyStreamToDisk
        );

    /// <summary>
    ///     Copies <paramref name="sourceFileName" /> to <paramref name="destFileName" /> via a
    ///     sibling temp file, flushes the temp to disk, preserves Unix file mode, applies optional
    ///     permissions, and atomically renames it into place. Leaves
    ///     <paramref name="sourceFileName" /> untouched.
    /// </summary>
    public static void CopyAtomic(
        string sourceFileName,
        string destFileName,
        bool overwrite = false,
        Action<string>? applyPermissions = null,
        string tempTag = "copy"
    ) =>
        CopyViaSiblingCore(
            sourceFileName,
            destFileName,
            overwrite,
            applyPermissions,
            tempTag,
            CopyStreamToDisk
        );

    internal static void MoveCore(
        string sourceFileName,
        string destFileName,
        bool overwrite,
        Action<string>? applyPermissions,
        string tempTag,
        Func<string, string, bool> areSameDevice,
        Action<string, string> copyFile
    ) =>
        MoveCore(
            sourceFileName,
            destFileName,
            overwrite,
            applyPermissions,
            tempTag,
            (src, dst, ow) =>
            {
                if (!areSameDevice(src, dst))
                {
                    return false;
                }

                return TrySameDeviceMove(src, dst, ow);
            },
            copyFile
        );

    private static void MoveCore(
        string sourceFileName,
        string destFileName,
        bool overwrite,
        Action<string>? applyPermissions,
        string tempTag,
        Func<string, string, bool, bool> trySameDeviceMove,
        Action<string, string> copyFile
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceFileName);
        ArgumentException.ThrowIfNullOrWhiteSpace(destFileName);

        // Guard against self-move data loss: if overwrite is true and both paths refer to the same
        // file (canonical path or identical Unix (st_dev, st_ino)), never enter copy-via-sibling +
        // Delete(source). With overwrite: false, let the atomic rename/existence check throw EEXIST.
        if (overwrite && AreSameFile(sourceFileName, destFileName))
        {
            applyPermissions?.Invoke(destFileName);
            return;
        }

        if (trySameDeviceMove(sourceFileName, destFileName, overwrite))
        {
            applyPermissions?.Invoke(destFileName);
            return;
        }

        CopyViaSiblingCore(
            sourceFileName,
            destFileName,
            overwrite,
            applyPermissions,
            tempTag,
            copyFile
        );

        File.Delete(sourceFileName);
    }

    internal static void CopyViaSiblingCore(
        string sourceFileName,
        string destFileName,
        bool overwrite,
        Action<string>? applyPermissions,
        string tempTag,
        Action<string, string> copyFile
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceFileName);
        ArgumentException.ThrowIfNullOrWhiteSpace(destFileName);

        string fullDest = Path.GetFullPath(destFileName);
        if (string.IsNullOrEmpty(Path.GetDirectoryName(fullDest)))
        {
            throw new IOException($"Cannot determine parent directory for '{destFileName}'.");
        }

        // Fail fast before allocating and copying bytes when overwrite is forbidden. The final
        // rename below still enforces overwrite: false atomically against concurrent writers.
        if (!overwrite && EntryExists(destFileName))
        {
            throw new IOException(
                $"Cannot create '{destFileName}' because a file or directory already exists."
            );
        }

        string tempPath = TempSiblingPath.For(destFileName, tempTag);
        bool committed = false;
        try
        {
            copyFile(sourceFileName, tempPath);
            applyPermissions?.Invoke(tempPath);
            AtomicRenameSameDir(tempPath, destFileName, overwrite);
            committed = true;
        }
        finally
        {
            if (!committed)
            {
                TryDeleteTemp(tempPath);
            }
        }
    }

    private static bool TrySameDeviceMove(
        string sourceFileName,
        string destFileName,
        bool overwrite
    )
    {
        if (IsUnix)
        {
            return TryUnixRenameNoCrossDevice(sourceFileName, destFileName, overwrite)
                == UnixRenameOutcome.Moved;
        }

        if (!AreSameDevice(sourceFileName, destFileName))
        {
            return false;
        }

        File.Move(sourceFileName, destFileName, overwrite);
        return true;
    }

    private static void AtomicRenameSameDir(
        string sourceFileName,
        string destFileName,
        bool overwrite
    )
    {
        if (IsUnix)
        {
            UnixRenameOutcome outcome = TryUnixRenameNoCrossDevice(
                sourceFileName,
                destFileName,
                overwrite
            );
            if (outcome != UnixRenameOutcome.Moved)
            {
                throw new IOException(
                    $"Atomic same-directory rename from '{sourceFileName}' to '{destFileName}' returned EXDEV."
                );
            }

            return;
        }

        File.Move(sourceFileName, destFileName, overwrite);
    }

    private static UnixRenameOutcome TryUnixRenameNoCrossDevice(
        string sourcePath,
        string destPath,
        bool overwrite
    )
    {
        if (overwrite)
        {
            if (Syscall.rename(sourcePath, destPath) == 0)
            {
                return UnixRenameOutcome.Moved;
            }

            Errno errno = Stdlib.GetLastError();
            if (errno == Errno.EXDEV)
            {
                return UnixRenameOutcome.CrossDevice;
            }

            throw CreateExceptionForErrno(errno, sourcePath, destPath);
        }

        if (OperatingSystem.IsLinux())
        {
            if (RenameAt2(AT_FDCWD, sourcePath, AT_FDCWD, destPath, RENAME_NOREPLACE) == 0)
            {
                return UnixRenameOutcome.Moved;
            }

            Errno errno = NativeConvert.ToErrno(Marshal.GetLastPInvokeError());
            if (errno == Errno.EXDEV)
            {
                return UnixRenameOutcome.CrossDevice;
            }

            if (errno != Errno.ENOSYS && errno != Errno.EINVAL)
            {
                throw CreateExceptionForErrno(errno, sourcePath, destPath);
            }
        }

        // Atomic no-overwrite fallback when renameat2 is unavailable (non-Linux Unix or older
        // kernels/filesystems returning ENOSYS/EINVAL): hard-link fails with EEXIST if dest exists.
        if (Syscall.link(sourcePath, destPath) != 0)
        {
            Errno errno = Stdlib.GetLastError();
            if (errno == Errno.EXDEV)
            {
                return UnixRenameOutcome.CrossDevice;
            }

            throw CreateExceptionForErrno(errno, sourcePath, destPath);
        }

        if (Syscall.unlink(sourcePath) != 0)
        {
            Errno errno = Stdlib.GetLastError();
            throw CreateExceptionForErrno(errno, sourcePath, destPath);
        }

        return UnixRenameOutcome.Moved;
    }

    private static Exception CreateExceptionForErrno(
        Errno errno,
        string sourcePath,
        string destPath
    ) =>
        errno switch
        {
            Errno.ENOENT => new FileNotFoundException(
                $"Could not move '{sourcePath}' to '{destPath}': {Stdlib.strerror(errno)}.",
                sourcePath
            ),
            Errno.EACCES or Errno.EPERM => new UnauthorizedAccessException(
                $"Access denied moving '{sourcePath}' to '{destPath}': {Stdlib.strerror(errno)}."
            ),
            Errno.EEXIST => new IOException(
                $"Cannot create '{destPath}' because a file or directory already exists."
            ),
            _ => new IOException(
                $"Failed to move '{sourcePath}' to '{destPath}': {Stdlib.strerror(errno)} (errno {(int)errno})."
            ),
        };

    private static bool AreSameFile(string sourcePath, string destPath)
    {
        try
        {
            string fullSource = Path.GetFullPath(sourcePath);
            string fullDest = Path.GetFullPath(destPath);
            StringComparison comparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            if (string.Equals(fullSource, fullDest, comparison))
            {
                return true;
            }

            if (
                IsUnix
                && Syscall.lstat(fullSource, out Stat sourceStat) == 0
                && Syscall.lstat(fullDest, out Stat destStat) == 0
            )
            {
                return sourceStat.st_dev == destStat.st_dev && sourceStat.st_ino == destStat.st_ino;
            }
        }
        catch
        {
            // Fall through and let the actual move operation report any path error.
        }

        return false;
    }

    private static void CopyStreamToDisk(string sourceFileName, string tempPath)
    {
        UnixFileMode? sourceMode =
            OperatingSystem.IsLinux() || OperatingSystem.IsFreeBSD() || OperatingSystem.IsMacOS()
                ? File.GetUnixFileMode(sourceFileName)
                : null;

        using (
            FileStream source = new(sourceFileName, FileMode.Open, FileAccess.Read, FileShare.Read)
        )
        using (
            FileStream destination = new(
                tempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                CopyBufferSize
            )
        )
        {
            source.CopyTo(destination, CopyBufferSize);
            destination.Flush(flushToDisk: true);
        }

        if (
            (OperatingSystem.IsLinux() || OperatingSystem.IsFreeBSD() || OperatingSystem.IsMacOS())
            && sourceMode is { } mode
        )
        {
            File.SetUnixFileMode(tempPath, mode);
        }
    }

    private static bool EntryExists(string path) => File.Exists(path) || Directory.Exists(path);

    private static void TryDeleteTemp(string tempPath)
    {
        try
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
        catch
        {
            // Best-effort cleanup must not mask the original failure.
        }
    }
}
