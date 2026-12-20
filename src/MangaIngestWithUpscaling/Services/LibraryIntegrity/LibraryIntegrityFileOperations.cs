using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Shared.Helpers;
using Microsoft.Extensions.Logging;

namespace MangaIngestWithUpscaling.Services.LibraryIntegrity;

/// <summary>
/// Path helpers used by the library integrity checker when reconciling chapter archives. Every
/// helper here is conservative: containment resolves symlinks through
/// <see cref="ArchiveFileSafety" /> and directory cleanup only removes directories that are
/// completely empty, preserving every durable safety artifact.
/// </summary>
internal static class LibraryIntegrityFileOperations
{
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
    internal static string ComputeCanonicalRelativePath(Manga manga, Chapter chapter) =>
        ComputeCanonicalRelativePath(manga, chapter.RelativePath, chapter.FileName);

    internal static string ComputeCanonicalRelativePath(
        Manga manga,
        string relativePath,
        string fileName
    )
    {
        string canonicalDirectory = PathEscaper.EscapeDirectoryName(manga.PrimaryTitle);
        string currentDirectory = Path.GetDirectoryName(relativePath) ?? string.Empty;
        if (string.Equals(currentDirectory, canonicalDirectory, StringComparison.Ordinal))
        {
            return relativePath;
        }

        return ChapterArchivePath.Relative(manga.PrimaryTitle, fileName);
    }

    internal static bool FilesAreByteIdentical(string leftPath, string rightPath) =>
        ArchiveFileSafety.FilesAreByteIdentical(leftPath, rightPath);

    /// <summary>
    /// Removes now-empty directories from the parent of a moved/deleted file upward while still
    /// inside the library root. The root itself and any directory containing entries are preserved.
    /// Durable <c>.miwu-*</c> safety artifacts are never treated as throwaway content: a directory
    /// that holds one is preserved and the quarantined duplicate is surfaced in the log.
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
            if (
                ArchiveFileSafety.MayReferToSamePath(directory, root)
                || !ArchiveFileSafety.IsStrictlyUnderDirectory(directory, root)
            )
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

                string[] entries = Directory.GetFileSystemEntries(directory);
                if (entries.Length > 0)
                {
                    foreach (string entry in entries)
                    {
                        string name = Path.GetFileName(entry);
                        if (
                            name.StartsWith(
                                TempSiblingPath.DeleteQuarantinePrefix,
                                StringComparison.Ordinal
                            )
                        )
                        {
                            logger.LogWarning(
                                "Preserving quarantined duplicate artifact {QuarantinePath}; it was not deleted automatically and remains for operator recovery.",
                                entry
                            );
                        }
                    }

                    break;
                }

                if (
                    !EmptyDirectoryCleanup.DeleteIfEmpty(
                        directory,
                        logger,
                        protectedLibraryRoots: new string?[] { root }
                    )
                )
                {
                    break;
                }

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
}
