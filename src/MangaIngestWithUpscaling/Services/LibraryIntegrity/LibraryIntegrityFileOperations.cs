using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using Microsoft.Extensions.Logging;

namespace MangaIngestWithUpscaling.Services.LibraryIntegrity;

/// <summary>
/// Filesystem and path helpers used by the library integrity checker when reconciling chapter
/// archives. Every helper here is conservative: it never overwrites another archive and only
/// deletes directories that are completely empty.
/// </summary>
internal static class LibraryIntegrityFileOperations
{
    internal static bool PathsEqual(string? left, string? right)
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

    internal static bool IsUnderDirectory(string path, string directory)
    {
        string fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        string fullDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (string.Equals(fullPath, fullDirectory, PathComparison))
        {
            return true;
        }

        string prefix = fullDirectory + Path.DirectorySeparatorChar;
        return fullPath.StartsWith(prefix, PathComparison);
    }

    internal static string? GetFirstDirectorySegment(string relativePath)
    {
        if (string.IsNullOrEmpty(relativePath))
        {
            return null;
        }

        string[] segments = relativePath.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries
        );
        return segments.Length > 1 ? segments[0] : null;
    }

    /// <summary>
    /// The canonical relative path for an existing chapter: keep the row path when it already lives
    /// in the escaped directory of the current primary title (so a file-name casing difference does
    /// not trigger a case-only rename), otherwise rebuild it from the row file name.
    /// </summary>
    internal static string ComputeCanonicalRelativePath(Manga manga, Chapter chapter)
    {
        string canonicalDirectory = PathEscaper.EscapeDirectoryName(manga.PrimaryTitle);
        string currentDirectory = Path.GetDirectoryName(chapter.RelativePath) ?? string.Empty;
        if (string.Equals(currentDirectory, canonicalDirectory, StringComparison.Ordinal))
        {
            return chapter.RelativePath;
        }

        return ChapterArchivePath.Relative(manga.PrimaryTitle, chapter.FileName);
    }

    internal static bool FilesAreByteIdentical(string leftPath, string rightPath)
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

    internal static bool TryDeleteFile(string path, ILogger logger)
    {
        try
        {
            if (!File.Exists(path))
            {
                return false;
            }

            File.Delete(path);
            return true;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to delete file {Path}.", path);
            return false;
        }
    }

    internal static bool MoveFile(
        string sourcePath,
        string targetPath,
        ILogger logger,
        bool overwrite
    )
    {
        if (PathsEqual(sourcePath, targetPath))
        {
            return File.Exists(targetPath);
        }

        try
        {
            if (!File.Exists(sourcePath))
            {
                return File.Exists(targetPath);
            }

            if (!overwrite && File.Exists(targetPath))
            {
                return false;
            }

            string? targetDirectory = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(targetDirectory) && !Directory.Exists(targetDirectory))
            {
                Directory.CreateDirectory(targetDirectory);
            }

            File.Move(sourcePath, targetPath, overwrite);
            return File.Exists(targetPath);
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Failed to move file from {SourcePath} to {TargetPath}.",
                sourcePath,
                targetPath
            );
            return false;
        }
    }

    /// <summary>
    /// Removes now-empty directories from the parent of a moved/deleted file upward while still
    /// inside the library root. The root itself and any directory containing entries are preserved.
    /// </summary>
    internal static void CleanupEmptyDirectoriesUpward(
        string sourceFilePath,
        string? libraryRoot,
        ILogger logger
    )
    {
        if (string.IsNullOrEmpty(libraryRoot))
        {
            return;
        }

        string root;
        string? directory;
        try
        {
            root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(libraryRoot));
            directory = Path.GetDirectoryName(Path.GetFullPath(sourceFilePath));
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Could not normalize cleanup paths for {SourcePath}.",
                sourceFilePath
            );
            return;
        }

        if (directory is null)
        {
            return;
        }

        directory = Path.TrimEndingDirectorySeparator(directory);
        for (int depth = 0; depth < 256; depth++)
        {
            if (PathsEqual(directory, root) || !IsUnderDirectory(directory, root))
            {
                break;
            }

            try
            {
                if (!Directory.Exists(directory))
                {
                    string? parent = Path.GetDirectoryName(directory);
                    if (parent is null)
                    {
                        break;
                    }

                    directory = Path.TrimEndingDirectorySeparator(parent);
                    continue;
                }

                if (Directory.EnumerateFileSystemEntries(directory).Any())
                {
                    break;
                }

                Directory.Delete(directory, false);
                logger.LogDebug("Removed empty directory {Directory}.", directory);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not remove empty directory {Directory}.", directory);
                break;
            }

            string? next = Path.GetDirectoryName(directory);
            if (next is null)
            {
                break;
            }

            directory = Path.TrimEndingDirectorySeparator(next);
        }
    }

    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
}
