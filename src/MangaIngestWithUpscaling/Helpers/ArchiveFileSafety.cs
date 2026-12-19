using Microsoft.Extensions.Logging;

namespace MangaIngestWithUpscaling.Helpers;

/// <summary>
/// Conservative path and byte-identity safety checks shared by rename, integrity recovery and
/// upscale reconciliation. Every helper refuses to treat two paths as distinct files when they may
/// be the same physical file through a symlinked directory or file, and no deletion decision is
/// made on unverifiable bytes.
/// </summary>
public static class ArchiveFileSafety
{
    /// <summary>
    /// Compares two paths after lexical normalisation, tolerating trailing directory separators.
    /// Windows paths compare case-insensitively; Unix paths compare ordinally.
    /// </summary>
    public static bool PathsEqual(string? left, string? right)
    {
        if (left is null || right is null)
        {
            return left is null && right is null;
        }

        string normalizedLeft = Path.TrimEndingDirectorySeparator(Path.GetFullPath(left));
        string normalizedRight = Path.TrimEndingDirectorySeparator(Path.GetFullPath(right));
        return string.Equals(
            normalizedLeft,
            normalizedRight,
            OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal
        );
    }

    /// <summary>
    /// Compares two files byte-for-byte using streaming reads. Any missing file or read error is
    /// reported as not identical, so a deletion decision is never made on an unreadable archive.
    /// Never throws.
    /// </summary>
    public static bool FilesAreByteIdentical(string leftPath, string rightPath)
    {
        try
        {
            var leftInfo = new FileInfo(leftPath);
            var rightInfo = new FileInfo(rightPath);
            if (!leftInfo.Exists || !rightInfo.Exists || leftInfo.Length != rightInfo.Length)
            {
                return false;
            }

            using FileStream left = File.OpenRead(leftPath);
            using FileStream right = File.OpenRead(rightPath);
            byte[] leftBuffer = new byte[81920];
            byte[] rightBuffer = new byte[81920];
            while (true)
            {
                int leftRead = left.Read(leftBuffer, 0, leftBuffer.Length);
                int rightRead = right.Read(rightBuffer, 0, rightBuffer.Length);
                if (leftRead != rightRead)
                {
                    return false;
                }

                if (leftRead == 0)
                {
                    return true;
                }

                if (!leftBuffer.AsSpan(0, leftRead).SequenceEqual(rightBuffer.AsSpan(0, rightRead)))
                {
                    return false;
                }
            }
        }
        catch
        {
            // A read error must never be interpreted as "identical" for deletion decisions.
            return false;
        }
    }

    /// <summary>
    /// Resolves symlinks in any component of <paramref name="path"/> (including symlinked parent
    /// directories and a symlink as the final file/directory) to a physical path. When the path or
    /// part of it cannot be resolved, the lexically normalised full path is returned instead; this
    /// helper never throws.
    /// </summary>
    public static string ResolvePhysicalPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return path;
        }

        string fallback;
        try
        {
            fallback = TrimPath(Path.GetFullPath(path));
        }
        catch
        {
            return path;
        }

        try
        {
            string current = fallback;
            for (int hop = 0; hop < 64; hop++)
            {
                if (!TryResolveFirstLink(current, out string resolved))
                {
                    return TrimPath(current);
                }

                if (PathsEqual(resolved, current))
                {
                    return TrimPath(current);
                }

                current = resolved;
            }

            // More hops than any legitimate path nesting: ambiguous, fall back conservatively.
            return fallback;
        }
        catch
        {
            return fallback;
        }
    }

    /// <summary>
    /// Returns true when both paths are lexically equal or resolve to the same physical path through
    /// symlinked directories or files. Never throws; unverifiable pairs report false.
    /// </summary>
    public static bool AreSamePhysicalFile(string? left, string? right)
    {
        if (left is null || right is null)
        {
            return left is null && right is null;
        }

        try
        {
            if (PathsEqual(left, right))
            {
                return true;
            }

            string resolvedLeft = ResolvePhysicalPath(left);
            string resolvedRight = ResolvePhysicalPath(right);
            if (string.IsNullOrEmpty(resolvedLeft) || string.IsNullOrEmpty(resolvedRight))
            {
                return false;
            }

            return PathsEqual(resolvedLeft, resolvedRight);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Deletes <paramref name="sourcePath"/> only when it is lexically and physically distinct from
    /// <paramref name="preservedTargetPath"/> and the two files are byte-for-byte identical. A
    /// missing source, a physical alias, differing bytes or an IO error all leave the source in
    /// place, log a warning and return false.
    /// </summary>
    public static bool TryDeleteDuplicateFile(
        string sourcePath,
        string preservedTargetPath,
        ILogger logger
    )
    {
        if (string.IsNullOrEmpty(sourcePath) || string.IsNullOrEmpty(preservedTargetPath))
        {
            logger.LogWarning(
                "Refusing to delete a duplicate archive because the source or target path is empty (source: {SourcePath}, target: {TargetPath}).",
                sourcePath,
                preservedTargetPath
            );
            return false;
        }

        try
        {
            if (PathsEqual(sourcePath, preservedTargetPath))
            {
                logger.LogWarning(
                    "Refusing to delete source {SourcePath} because it is the same path as the preserved target {TargetPath}.",
                    sourcePath,
                    preservedTargetPath
                );
                return false;
            }

            if (AreSamePhysicalFile(sourcePath, preservedTargetPath))
            {
                logger.LogWarning(
                    "Refusing to delete source {SourcePath} because it resolves to the same physical file as the preserved target {TargetPath} (for example through a symlinked directory or file alias). Preserving both paths.",
                    sourcePath,
                    preservedTargetPath
                );
                return false;
            }

            if (!FilesAreByteIdentical(sourcePath, preservedTargetPath))
            {
                logger.LogWarning(
                    "Refusing to delete source {SourcePath} because it is missing, unreadable or not byte-identical to the preserved target {TargetPath}. Preserving both files.",
                    sourcePath,
                    preservedTargetPath
                );
                return false;
            }

            File.Delete(sourcePath);
            logger.LogInformation(
                "Kept existing archive at {TargetPath} and removed byte-identical duplicate source {SourcePath}.",
                preservedTargetPath,
                sourcePath
            );
            return true;
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Kept existing archive at {TargetPath} but could not delete byte-identical source {SourcePath}; leaving it in place.",
                preservedTargetPath,
                sourcePath
            );
            return false;
        }
    }

    private static bool TryResolveFirstLink(string fullPath, out string resolved)
    {
        resolved = fullPath;
        string? root = Path.GetPathRoot(fullPath);
        if (string.IsNullOrEmpty(root))
        {
            return false;
        }

        string[] segments = fullPath[root.Length..]
            .Split(
                [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                StringSplitOptions.RemoveEmptyEntries
            );
        string prefix = root;
        for (int i = 0; i < segments.Length; i++)
        {
            string candidate = Path.Combine(prefix, segments[i]);
            string? linkTarget = TryGetLinkTarget(candidate);
            if (linkTarget is null)
            {
                prefix = candidate;
                continue;
            }

            string targetFull;
            try
            {
                targetFull = Path.IsPathRooted(linkTarget)
                    ? Path.GetFullPath(linkTarget)
                    : Path.GetFullPath(
                        Path.Combine(Path.GetDirectoryName(candidate) ?? prefix, linkTarget)
                    );
            }
            catch
            {
                return false;
            }

            string combined = targetFull;
            for (int remaining = i + 1; remaining < segments.Length; remaining++)
            {
                combined = Path.Combine(combined, segments[remaining]);
            }

            try
            {
                resolved = Path.GetFullPath(combined);
            }
            catch
            {
                return false;
            }

            return true;
        }

        return false;
    }

    private static string? TryGetLinkTarget(string path)
    {
        try
        {
            var fileInfo = new FileInfo(path);
            string? target = fileInfo.LinkTarget;
            if (target is not null)
            {
                return target;
            }
        }
        catch
        {
            // Fall through to DirectoryInfo; unreadable entries simply look like non-links.
        }

        try
        {
            return new DirectoryInfo(path).LinkTarget;
        }
        catch
        {
            return null;
        }
    }

    private static string TrimPath(string path) =>
        string.IsNullOrEmpty(path) ? path : Path.TrimEndingDirectorySeparator(path);
}
