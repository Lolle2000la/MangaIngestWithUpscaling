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
    /// service that returns no metadata leaves the file untouched. Missing or corrupt archives are
    /// logged and left untouched instead of throwing, so metadata upkeep can never lose an archive.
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

        try
        {
            Task<ExtractedMetadata>? readTask =
                metadataHandling.GetSeriesAndTitleFromComicInfoAsync(filePath);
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
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Could not update metadata for upscaled chapter {FilePath} while ensuring series {ExpectedSeries}; leaving the archive metadata unchanged.",
                filePath,
                expectedSeries
            );
            return false;
        }
    }

    /// <summary>
    /// Moves an upscaled archive from <paramref name="sourcePath"/> to <paramref name="targetPath"/>
    /// and reconciles metadata, without overwriting or deleting an archive whose identity cannot be
    /// proven. An existing target is only treated as the same archive when the two files are
    /// byte-for-byte identical; any other target/source combination preserves both files unchanged.
    /// </summary>
    /// <returns>
    /// <c>true</c> when the target now holds the chapter (moved, kept a byte-identical target, or
    /// corrected metadata in place); <c>false</c> when neither source nor target exists, when an
    /// in-place reconciliation made no change, or when differing/unverifiable archives were both
    /// preserved for integrity recovery.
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
            // Another actor already moved/adopted the archive to the canonical path. Never delete
            // anything here; only bring the existing target's metadata forward on a best-effort
            // basis and report success when the target actually exists.
            if (!fileSystem.FileExists(targetPath))
            {
                return false;
            }

            await EnsureSeriesMetadataAsync(
                metadataHandling,
                logger,
                targetPath,
                expectedSeries,
                cancellationToken
            );
            return true;
        }

        if (!fileSystem.FileExists(targetPath))
        {
            // Normal case: bring the source metadata forward before moving it. A corrupt/unreadable
            // source archive must not prevent the move itself; leave metadata for integrity recovery.
            await EnsureSeriesMetadataAsync(
                metadataHandling,
                logger,
                sourcePath,
                expectedSeries,
                cancellationToken
            );

            EnsureTargetDirectory(fileSystem, targetPath);
            fileSystem.Move(sourcePath, targetPath);
            CleanupEmptySourceDirectory(chapter, sourcePath, logger);
            return true;
        }

        // Both files exist and the paths differ. Only a byte-for-byte identical duplicate may be
        // removed: page-name equality does not prove the bytes (or upscaler profile) match, and an
        // unreadable/locked target must never be treated as safe to replace.
        if (FilesAreByteIdentical(sourcePath, targetPath))
        {
            await EnsureSeriesMetadataAsync(
                metadataHandling,
                logger,
                targetPath,
                expectedSeries,
                cancellationToken
            );
            DeleteSource(sourcePath, targetPath, logger);
            CleanupEmptySourceDirectory(chapter, sourcePath, logger);
            return true;
        }

        logger.LogWarning(
            "Upscaled chapter source {SourcePath} and existing target {TargetPath} both exist but are not byte-identical (or could not be read to verify identity). Refusing to overwrite or delete either file. Leaving both files untouched for integrity recovery.",
            sourcePath,
            targetPath
        );
        return false;
    }

    /// <summary>
    /// Reconciles a just-committed upscaled output with the chapter's current row, following a
    /// rename that may commit before, during, or after assembly. Each iteration reloads the chapter
    /// and recomputes the canonical path/title, moves the output there through the byte-identity
    /// safety helper when needed, updates <c>Series</c>, and reloads again to confirm the row did
    /// not change underneath it. A conflicting target (differing bytes) or a missing/unconverged
    /// output is reported as not reconciled with every file preserved, so callers never mark the
    /// chapter upscaled or delete data on an unverified result.
    /// </summary>
    public static async Task<CommittedOutputReconciliationResult> ReconcileCommittedUpscaledOutputAsync(
        IFileSystem fileSystem,
        IMetadataHandlingService metadataHandling,
        ILogger logger,
        Chapter chapter,
        string committedOutputPath,
        Func<CancellationToken, Task> reloadContextAsync,
        CancellationToken cancellationToken = default
    )
    {
        const int maxConvergenceAttempts = 4;
        string currentOutputPath = committedOutputPath;

        for (int attempt = 0; attempt < maxConvergenceAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            await reloadContextAsync(cancellationToken);

            string? canonicalPath = chapter.UpscaledFullPath;
            string? seriesTitle = chapter.Manga?.PrimaryTitle;
            if (canonicalPath is null || string.IsNullOrEmpty(seriesTitle))
            {
                string reason = "The chapter row has no current upscaled path or series title.";
                logger.LogWarning(
                    "Cannot reconcile committed upscaled output {OutputPath}: {Reason}",
                    currentOutputPath,
                    reason
                );
                return CommittedOutputReconciliationResult.NotReconciled(currentOutputPath, reason);
            }

            if (!PathsEqual(currentOutputPath, canonicalPath))
            {
                bool reconciled = await MoveUpscaledFileWithReconciliationAsync(
                    fileSystem,
                    metadataHandling,
                    logger,
                    chapter,
                    currentOutputPath,
                    canonicalPath,
                    seriesTitle,
                    cancellationToken
                );

                if (!reconciled)
                {
                    bool sourceExists = FileExists(fileSystem, currentOutputPath);
                    bool targetExists = FileExists(fileSystem, canonicalPath);
                    if (!sourceExists && targetExists)
                    {
                        // Another actor already relocated the archive to the canonical path.
                        currentOutputPath = canonicalPath;
                    }
                    else
                    {
                        string reason =
                            $"The committed output at '{currentOutputPath}' could not be moved to '{canonicalPath}' without risking an overwrite (sourceExists={sourceExists}, targetExists={targetExists}).";
                        logger.LogWarning(
                            "Committed upscaled output for chapter {ChapterId} was not reconciled: {Reason} Leaving all files untouched for integrity recovery.",
                            chapter.Id,
                            reason
                        );
                        return CommittedOutputReconciliationResult.NotReconciled(
                            currentOutputPath,
                            reason
                        );
                    }
                }
                else
                {
                    currentOutputPath = canonicalPath;
                }
            }

            await EnsureSeriesMetadataAsync(
                metadataHandling,
                logger,
                canonicalPath,
                seriesTitle,
                cancellationToken
            );

            // Re-read the row after moving/writing: a rename that committed while we worked makes
            // the path/title we just used stale, so the loop has to converge on the newest values.
            await reloadContextAsync(cancellationToken);

            string? refreshedCanonicalPath = chapter.UpscaledFullPath;
            string? refreshedSeriesTitle = chapter.Manga?.PrimaryTitle;
            if (refreshedCanonicalPath is null || string.IsNullOrEmpty(refreshedSeriesTitle))
            {
                string reason =
                    "The chapter row lost its upscaled path or series title during reconciliation.";
                logger.LogWarning(
                    "Committed upscaled output for chapter {ChapterId} was not reconciled: {Reason}",
                    chapter.Id,
                    reason
                );
                return CommittedOutputReconciliationResult.NotReconciled(currentOutputPath, reason);
            }

            if (
                PathsEqual(refreshedCanonicalPath, canonicalPath)
                && string.Equals(refreshedSeriesTitle, seriesTitle, StringComparison.Ordinal)
            )
            {
                if (!FileExists(fileSystem, canonicalPath))
                {
                    string reason =
                        $"The committed upscaled output is missing at the chapter's canonical path '{canonicalPath}'.";
                    logger.LogWarning(
                        "Committed upscaled output for chapter {ChapterId} was not reconciled: {Reason}",
                        chapter.Id,
                        reason
                    );
                    return CommittedOutputReconciliationResult.NotReconciled(
                        currentOutputPath,
                        reason
                    );
                }

                return CommittedOutputReconciliationResult.Success(canonicalPath);
            }

            // A rename committed while the metadata was being written. Track where our archive
            // actually is so the next iteration moves it to the new canonical path (or adopts it
            // when the rename already moved it there).
            currentOutputPath =
                !FileExists(fileSystem, canonicalPath)
                && FileExists(fileSystem, refreshedCanonicalPath)
                    ? refreshedCanonicalPath
                    : canonicalPath;
        }

        string exhaustedReason =
            "The chapter's title/path kept changing while reconciling the committed upscaled output.";
        logger.LogWarning(
            "Committed upscaled output for chapter {ChapterId} was not reconciled after {Attempts} attempts: {Reason} Preserving all files for integrity recovery.",
            chapter.Id,
            maxConvergenceAttempts,
            exhaustedReason
        );
        return CommittedOutputReconciliationResult.NotReconciled(
            currentOutputPath,
            exhaustedReason
        );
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

    private static bool FileExists(IFileSystem fileSystem, string path) =>
        fileSystem.FileExists(path) || File.Exists(path);

    private static void EnsureTargetDirectory(IFileSystem fileSystem, string targetPath)
    {
        string? targetDirectory = Path.GetDirectoryName(targetPath);
        if (targetDirectory is not null && !Directory.Exists(targetDirectory))
        {
            fileSystem.CreateDirectory(targetDirectory);
        }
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

        try
        {
            File.Delete(sourcePath);
            logger.LogInformation(
                "Kept existing upscaled chapter at {TargetPath} and removed byte-identical source {SourcePath}.",
                targetPath,
                sourcePath
            );
        }
        catch (Exception ex)
        {
            // The target is already the canonical archive; a failed cleanup of the duplicate must
            // not fail the caller or become an accidental overwrite.
            logger.LogWarning(
                ex,
                "Kept existing upscaled chapter at {TargetPath} but could not delete byte-identical source {SourcePath}; leaving it for integrity recovery.",
                targetPath,
                sourcePath
            );
        }
    }

    /// <summary>Outcome of reconciling a committed upscale with the chapter's current path.</summary>
    public sealed record CommittedOutputReconciliationResult(
        bool Reconciled,
        string Path,
        string? FailureReason
    )
    {
        public static CommittedOutputReconciliationResult Success(string path) =>
            new(true, path, null);

        public static CommittedOutputReconciliationResult NotReconciled(
            string path,
            string failureReason
        ) => new(false, path, failureReason);
    }
}
