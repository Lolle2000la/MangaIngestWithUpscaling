using Mono.Unix.Native;

namespace MangaIngestWithUpscaling.Shared.Helpers;

/// <summary>
///     Moves or copies files without allowing .NET's cross-device <c>EXDEV</c> fallback to rewrite
///     the destination non-atomically in place.
/// </summary>
/// <remarks>
///     On Linux, <see cref="File.Move(string, string, bool)" /> catches <c>EXDEV</c> internally and
///     silently copies directly onto the destination path before unlinking the source, exposing a
///     half-written file to concurrent readers and leaving a partial destination on failure. Checking
///     whether source and destination share a filesystem first keeps the zero-copy
///     <c>rename(2)</c> fast path on one mount and falls back to copy-to-sibling-temp,
///     <c>fsync</c>, permission application, atomic rename, and source removal across mounts.
/// </remarks>
public static class SafeFileMove
{
    private const int CopyBufferSize = 81920;

    /// <summary>
    ///     Returns <c>true</c> only when <paramref name="sourcePath" /> and the parent directory of
    ///     <paramref name="destinationPath" /> are positively confirmed to reside on the same
    ///     device (matching <c>st_dev</c> on Unix, matching volume root on Windows). Fails closed
    ///     (<c>false</c>) whenever the device cannot be determined so callers use the safe
    ///     copy-via-sibling path.
    /// </summary>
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

            if (
                OperatingSystem.IsLinux()
                || OperatingSystem.IsFreeBSD()
                || OperatingSystem.IsMacOS()
            )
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
    ///     Moves <paramref name="sourceFileName" /> to <paramref name="destFileName" /> using an
    ///     instant rename when both paths share a device, or a copy-via-sibling-temp + fsync +
    ///     atomic rename + source delete otherwise.
    /// </summary>
    /// <param name="sourceFileName">The source file to move.</param>
    /// <param name="destFileName">The destination file path.</param>
    /// <param name="overwrite">
    ///     When <c>false</c>, refuses to replace an existing file or directory at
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
            AreSameDevice,
            CopyStreamToDisk
        );

    /// <summary>
    ///     Copies <paramref name="sourceFileName" /> to <paramref name="destFileName" /> via a
    ///     sibling temp file, flushes the temp to disk, applies optional permissions, and
    ///     atomically renames it into place. Leaves <paramref name="sourceFileName" /> untouched.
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
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceFileName);
        ArgumentException.ThrowIfNullOrWhiteSpace(destFileName);

        if (areSameDevice(sourceFileName, destFileName))
        {
            File.Move(sourceFileName, destFileName, overwrite);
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

        // Fail fast before allocating and copying bytes when overwrite is forbidden.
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
            File.Move(tempPath, destFileName, overwrite);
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

    private static void CopyStreamToDisk(string sourceFileName, string tempPath)
    {
        using FileStream source = new(
            sourceFileName,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read
        );
        using FileStream destination = new(
            tempPath,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            CopyBufferSize
        );
        source.CopyTo(destination, CopyBufferSize);
        destination.Flush(flushToDisk: true);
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
