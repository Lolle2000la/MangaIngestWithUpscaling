using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using Microsoft.Extensions.Logging;

namespace MangaIngestWithUpscaling.Services.MetadataHandling;

/// <summary>
/// Keeps an upscaled chapter archive in line with the series title and relative path recorded on
/// its <see cref="Chapter"/> row. A rename can race an ongoing local or remote upscale, leaving a
/// stale <c>ComicInfo.xml</c> or an archive stranded under the old title directory; these helpers
/// reconcile those files without overwriting a valid archive at the canonical target path.
/// </summary>
public static class UpscaledChapterFileHelper
{
    /// <summary>
    /// Ensures the archive's ComicInfo.xml carries <paramref name="expectedSeries"/> and has a
    /// corrected chapter number. Writes only when the metadata actually changes; a mock metadata
    /// service that returns no metadata leaves the file untouched.
    /// </summary>
    public static async Task<bool> EnsureSeriesMetadataAsync(
        IMetadataHandlingService metadataHandling,
        ILogger logger,
        string filePath,
        string expectedSeries,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        Task<ExtractedMetadata>? readTask = metadataHandling.GetSeriesAndTitleFromComicInfoAsync(
            filePath
        );
        if (readTask is null)
        {
            return false;
        }

        ExtractedMetadata? original = await readTask;
        if (original is null)
        {
            return false;
        }

        ExtractedMetadata corrected = original.CheckAndCorrect();
        if (!string.Equals(corrected.Series, expectedSeries, StringComparison.Ordinal))
        {
            corrected = corrected with { Series = expectedSeries };
        }

        if (corrected == original)
        {
            return false;
        }

        await metadataHandling.WriteComicInfoAsync(filePath, corrected);
        return true;
    }

    /// <summary>
    /// Moves an upscaled archive from <paramref name="sourcePath"/> to <paramref name="targetPath"/>
    /// and reconciles metadata, without letting an older duplicate replace a valid canonical target.
    /// </summary>
    /// <returns>
    /// <c>true</c> when the target now holds the chapter (moved, replaced an invalid target, or
    /// corrected metadata in place); <c>false</c> when neither source nor target exists, when an
    /// in-place reconciliation made no change, or when a conflict left both source and target
    /// untouched for integrity recovery.
    /// </returns>
    public static async Task<bool> MoveUpscaledFileWithReconciliationAsync(
        IFileSystem fileSystem,
        IMetadataHandlingService metadataHandling,
        ILogger logger,
        Chapter chapter,
        string sourcePath,
        string targetPath,
        string expectedSeries,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (PathsEqual(sourcePath, targetPath))
        {
            return await EnsureSeriesMetadataAsync(
                metadataHandling,
                logger,
                targetPath,
                expectedSeries,
                cancellationToken
            );
        }

        if (!fileSystem.FileExists(sourcePath))
        {
            // Another actor already moved/adopted the archive to the canonical path.
            return fileSystem.FileExists(targetPath)
                && await EnsureSeriesMetadataAsync(
                    metadataHandling,
                    logger,
                    targetPath,
                    expectedSeries,
                    cancellationToken
                );
        }

        if (!fileSystem.FileExists(targetPath))
        {
            // Normal case: bring the source metadata forward before moving it. A corrupt/unreadable
            // source archive must not prevent the move itself; leave metadata for integrity recovery.
            try
            {
                await EnsureSeriesMetadataAsync(
                    metadataHandling,
                    logger,
                    sourcePath,
                    expectedSeries,
                    cancellationToken
                );
            }
            catch (Exception ex)
            {
                logger.LogWarning(
                    ex,
                    "Could not update metadata on upscaled chapter {SourcePath} before moving it to {TargetPath}.",
                    sourcePath,
                    targetPath
                );
            }

            EnsureTargetDirectory(fileSystem, targetPath);
            fileSystem.Move(sourcePath, targetPath);
            CleanupEmptySourceDirectory(chapter, sourcePath, logger);
            return true;
        }

        // The canonical target already exists (a real race or a test arrangement). Never overwrite a
        // valid/adopted target archive with stale source data.
        try
        {
            await EnsureSeriesMetadataAsync(
                metadataHandling,
                logger,
                targetPath,
                expectedSeries,
                cancellationToken
            );
        }
        catch (Exception ex)
        {
            // An unreadable/invalid target may be exactly the reason to replace it below.
            logger.LogWarning(
                ex,
                "Could not update metadata on existing upscaled chapter {TargetPath} while reconciling {SourcePath}.",
                targetPath,
                sourcePath
            );
        }

        string? originalPath = GetNotUpscaledFullPath(chapter);
        if (originalPath is null || !File.Exists(originalPath))
        {
            // Without the original archive the page sets cannot be compared; deleting either file
            // could destroy content that is not provably redundant.
            logger.LogWarning(
                "Original chapter archive for {TargetPath} is missing; cannot verify whether upscaled source {SourcePath} is redundant. Leaving both files untouched for integrity recovery.",
                targetPath,
                sourcePath
            );
            return false;
        }

        bool targetValid = await metadataHandling.PagesEqualAsync(originalPath, targetPath);
        bool sourceValid = await metadataHandling.PagesEqualAsync(originalPath, sourcePath);

        if (targetValid && sourceValid)
        {
            // Both archives hold the original chapter's page set: the target is canonical and the
            // source is a verified duplicate.
            DeleteSource(sourcePath, targetPath, logger);
            CleanupEmptySourceDirectory(chapter, sourcePath, logger);
            return true;
        }

        if (!targetValid && sourceValid)
        {
            // The source has the correct page set and the target does not: replace the invalid target.
            await EnsureSeriesMetadataAsync(
                metadataHandling,
                logger,
                sourcePath,
                expectedSeries,
                cancellationToken
            );
            EnsureTargetDirectory(fileSystem, targetPath);
            fileSystem.Move(sourcePath, targetPath, true);
            CleanupEmptySourceDirectory(chapter, sourcePath, logger);
            return true;
        }

        if (targetValid)
        {
            // The canonical target is a valid upscale, but the source is not provably a valid
            // upscale of the original (partial/corrupt/unreadable). Preserve both for recovery.
            logger.LogWarning(
                "Existing upscaled chapter at {TargetPath} is valid, but source {SourcePath} does not match the original archive. Leaving both files untouched for integrity recovery.",
                targetPath,
                sourcePath
            );
            return false;
        }

        logger.LogWarning(
            "Neither the existing upscaled chapter at {TargetPath} nor source {SourcePath} matches the original archive. Leaving both files untouched for integrity recovery.",
            targetPath,
            sourcePath
        );
        return false;
    }

    /// <summary>
    /// Compares two files byte-for-byte using streaming reads. Any missing file or read error is
    /// reported as not identical, so a deletion decision is never made on an unreadable archive.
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
    /// Compares two paths after normalisation, tolerating trailing directory separators.
    /// </summary>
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

    private static void EnsureTargetDirectory(IFileSystem fileSystem, string targetPath)
    {
        string? targetDirectory = Path.GetDirectoryName(targetPath);
        if (targetDirectory is not null && !Directory.Exists(targetDirectory))
        {
            fileSystem.CreateDirectory(targetDirectory);
        }
    }

    internal static string? GetNotUpscaledFullPath(Chapter chapter)
    {
        if (chapter.Manga?.Library?.NotUpscaledLibraryPath is null)
        {
            return null;
        }

        return chapter.NotUpscaledFullPath;
    }

    internal static void CleanupEmptySourceDirectory(
        Chapter chapter,
        string sourcePath,
        ILogger logger
    )
    {
        string? directory = Path.GetDirectoryName(sourcePath);
        if (directory is null)
        {
            return;
        }

        Library? library = chapter.Manga?.Library;
        // Never remove the library root itself, even if it happens to be empty.
        if (
            library is not null
            && (
                PathsEqual(directory, library.UpscaledLibraryPath)
                || PathsEqual(directory, library.NotUpscaledLibraryPath)
            )
        )
        {
            return;
        }

        FileSystemHelpers.DeleteIfEmpty(directory, logger);
    }

    private static void DeleteSource(string sourcePath, string targetPath, ILogger logger)
    {
        if (!File.Exists(sourcePath))
        {
            return;
        }

        File.Delete(sourcePath);
        logger.LogInformation(
            "Kept existing upscaled chapter at {TargetPath} and removed stale source {SourcePath}.",
            targetPath,
            sourcePath
        );
    }
}
