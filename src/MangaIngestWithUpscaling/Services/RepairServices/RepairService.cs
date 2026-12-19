using System.IO.Compression;
using AutoRegisterInject;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Shared.Constants;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;

namespace MangaIngestWithUpscaling.Services.RepairServices;

/// <summary>
/// Service for handling chapter repair operations, including preparation and merging of upscaled content.
/// </summary>
[RegisterScoped]
public class RepairService(IFileSystem fileSystem) : IRepairService
{
    /// <summary>
    /// Prepares a repair context by analyzing differences, extracting pages, and creating temporary CBZ files.
    /// </summary>
    public RepairContext PrepareRepairContext(
        PageDifferenceResult differences,
        string originalPath,
        string upscaledPath,
        ILogger logger,
        bool prepareMissingPagesCbz = true
    )
    {
        string tempWorkDir = Path.Combine(Path.GetTempPath(), $"manga_repair_{Guid.NewGuid()}");
        string tempOriginalDir = Path.Combine(tempWorkDir, "original");
        string tempUpscaledDir = Path.Combine(tempWorkDir, "upscaled");
        string tempMissingDir = Path.Combine(tempWorkDir, "missing");
        string tempMissingCbz = Path.Combine(tempWorkDir, "missing_pages.cbz");
        string tempUpscaledMissingCbz = Path.Combine(tempWorkDir, "upscaled_missing_pages.cbz");

        // These directories hold the chapter's private page bytes (original, upscaled and the
        // extracted missing pages); create them owner-only rather than letting
        // Directory.CreateDirectory honour the process umask.
        DirectoryPermissions.CreateDirectoryRestricted(tempWorkDir, logger);
        DirectoryPermissions.CreateDirectoryRestricted(tempOriginalDir, logger);
        DirectoryPermissions.CreateDirectoryRestricted(tempUpscaledDir, logger);
        DirectoryPermissions.CreateDirectoryRestricted(tempMissingDir, logger);

        // Extract both archives
        if (File.Exists(originalPath))
        {
            ZipFile.ExtractToDirectory(originalPath, tempOriginalDir);
        }
        else
        {
            logger.LogWarning("Original archive not found for repair: {path}", originalPath);
        }

        if (File.Exists(upscaledPath))
        {
            ZipFile.ExtractToDirectory(upscaledPath, tempUpscaledDir);
        }
        else
        {
            logger.LogWarning("Upscaled archive not found for repair: {path}", upscaledPath);
        }

        // Remove extra pages from upscaled version
        foreach (var extraPage in differences.ExtraPages)
        {
            var extraFiles = Directory.GetFiles(
                tempUpscaledDir,
                $"{extraPage}.*",
                SearchOption.AllDirectories
            );
            foreach (var file in extraFiles)
            {
                File.Delete(file);
                logger.LogDebug("Removed extra page: {fileName}", Path.GetFileName(file));
            }
        }

        // Extract missing pages to temporary directory
        foreach (var missingPage in differences.MissingPages)
        {
            var missingFiles = Directory.GetFiles(
                tempOriginalDir,
                $"{missingPage}.*",
                SearchOption.AllDirectories
            );
            foreach (var file in missingFiles)
            {
                var destFile = Path.Combine(tempMissingDir, Path.GetFileName(file));
                File.Copy(file, destFile);
                logger.LogDebug(
                    "Extracted missing page for upscaling: {fileName}",
                    Path.GetFileName(file)
                );
            }
        }

        // Create CBZ with missing pages (only if there are missing pages). Skipped for the remote
        // page-streaming path, which reads the missing pages from the original source.
        if (prepareMissingPagesCbz && differences.MissingPages.Count > 0)
        {
            ZipFile.CreateFromDirectory(tempMissingDir, tempMissingCbz);
        }

        return new RepairContext
        {
            WorkDirectory = tempWorkDir,
            UpscaledDirectory = tempUpscaledDir,
            MissingPagesCbz = tempMissingCbz,
            UpscaledMissingCbz = tempUpscaledMissingCbz,
            HasMissingPages = differences.MissingPages.Count > 0,
        };
    }

    /// <summary>
    /// Merges upscaled missing pages back into the upscaled directory and creates the final CBZ.
    /// </summary>
    public void MergeRepairResults(
        RepairContext context,
        string finalUpscaledPath,
        ILogger logger,
        OriginalArchiveIndex? protectedOriginals = null,
        int ownerChapterId = 0,
        IReadOnlyCollection<string?>? libraryRoots = null,
        Func<OriginalArchiveIndex?>? freshOriginalsLoader = null
    )
    {
        // The library mutation gate/version protocol is mandatory: without a root the protected
        // original archive evaluation would be skipped and the destination could be mutated under
        // only the chapter gate. Refuse before any filesystem write.
        string[] roots = NormalizeLibraryRoots(libraryRoots);
        if (roots.Length == 0)
        {
            string refusal =
                "Refusing to publish repaired archive: library roots are required for the library mutation gate/version protocol so a protected original archive cannot be overwritten safely. The destination was not modified.";
            logger.LogError(refusal);
            throw new InvalidOperationException(refusal);
        }

        if (context.HasMissingPages)
        {
            // Extract upscaled missing pages
            string tempUpscaledMissingDir = Path.Combine(context.WorkDirectory, "upscaled_missing");
            DirectoryPermissions.CreateDirectoryRestricted(tempUpscaledMissingDir, logger);

            // If directory already populated (e.g., local flow already processed results), skip re-extracting
            bool alreadyPopulated = Directory
                .EnumerateFileSystemEntries(tempUpscaledMissingDir)
                .Any();
            if (!alreadyPopulated)
            {
                if (File.Exists(context.UpscaledMissingCbz))
                {
                    // Overwrite any existing files to be safe
                    ZipFile.ExtractToDirectory(
                        context.UpscaledMissingCbz,
                        tempUpscaledMissingDir,
                        true
                    );
                }
                else
                {
                    logger.LogError(
                        "Upscaled missing pages CBZ not found for merging: {path}",
                        context.UpscaledMissingCbz
                    );
                }
            }

            // Copy upscaled missing pages back to the upscaled directory
            foreach (var upscaledFile in Directory.GetFiles(tempUpscaledMissingDir))
            {
                var destFile = Path.Combine(
                    context.UpscaledDirectory,
                    Path.GetFileName(upscaledFile)
                );
                File.Copy(upscaledFile, destFile, true);
                logger.LogDebug("Added repaired page: {fileName}", Path.GetFileName(upscaledFile));
            }
        }

        // Library-wide coordination comes before the chapter gate so every cooperating writer uses
        // the same lock order (library roots -> chapter paths -> permit) and cannot deadlock. The
        // session validates a versioned, current, root-covering snapshot under the held library gate
        // (reloading through the fresh loader when the supplied index is stale or pre-epoch) and
        // publishes its mutation version while still holding that gate on completion or failure.
        Func<OriginalArchiveIndex?> conditionalLoader = () =>
        {
            OriginalArchiveIndex? snapshot = protectedOriginals;
            if (
                snapshot is not null
                && snapshot.GetMutationStaleReason() is null
                && snapshot.LibraryMutationVersions.Count > 0
                && LibraryArchiveMutationGate.MutationVersionsCoverRoots(
                    snapshot.LibraryMutationVersions,
                    roots
                )
            )
            {
                return snapshot;
            }

            return freshOriginalsLoader?.Invoke() ?? snapshot;
        };
        // Blocking acquisition uses the context-free library gate wait, consistent with the
        // synchronous repair flow, and fails closed when the snapshot cannot be validated.
        LibraryMutationSession librarySession = LibraryMutationSession.Acquire(
            roots,
            protectedOriginals,
            conditionalLoader,
            logger
        );

        try
        {
            // The exclusive alias-aware chapter gate (plus a permit for nested metadata writers) is held
            // while the replacement is prepared and published, because a copy-rename publish does not
            // lock the chapter; publishing through IFileSystem applies the configured owner.
            using IDisposable chapterLock = ChapterArchiveWriteGate
                .AcquireExclusiveAsync([finalUpscaledPath], CancellationToken.None)
                .GetAwaiter()
                .GetResult();
            using IDisposable permit = ArchiveMutationPermit.CreateScope([finalUpscaledPath]);

            OriginalArchiveIndex evaluationIndex = librarySession.Index;

            // Re-evaluate original-archive protection under the held library + chapter gates
            // immediately before touching the destination: a symlink or chapter change that landed
            // after the caller's check must refuse without overwriting a protected original.
            ArchiveDecision decision = evaluationIndex.Evaluate(
                finalUpscaledPath,
                ownerChapterId,
                operationTargetsOwnOriginal: false,
                logger
            );
            if (decision.Action != ArchiveMutationDecision.Proceed)
            {
                string refusal =
                    $"Refusing to publish repaired archive to '{finalUpscaledPath}': {decision.Reason}. The existing archive was preserved.";
                logger.LogError(refusal);
                throw new InvalidOperationException(refusal);
            }

            // Everything from the temp sibling creation through backup, publish and any restore is a
            // destructive mutation of the library; mark it before the first write so a partial
            // failure still invalidates stale snapshots while the library gate is held.
            librarySession.MarkMutationStarting();
            // A started mutation invalidates both the supplied snapshot and the session snapshot so
            // neither can authorize a later destructive operation even if this publish fails.
            protectedOriginals?.Invalidate();
            librarySession.Index.Invalidate();

            using AtomicFileReplacement replacement = AtomicFileReplacement.Begin(
                finalUpscaledPath,
                "repair",
                logger
            );
            ZipFile.CreateFromDirectory(context.UpscaledDirectory, replacement.TempPath);

            bool destinationExistedBefore =
                File.Exists(finalUpscaledPath) || fileSystem.FileExists(finalUpscaledPath);
            string? backupPath = null;
            if (destinationExistedBefore)
            {
                string? destinationDirectory = Path.GetDirectoryName(finalUpscaledPath);
                if (string.IsNullOrEmpty(destinationDirectory))
                {
                    throw new IOException(
                        $"Could not determine the destination directory for '{finalUpscaledPath}' to back it up before repair."
                    );
                }

                string extension = Path.GetExtension(finalUpscaledPath);
                if (string.IsNullOrEmpty(extension))
                {
                    extension = ".cbz";
                }

                backupPath = Path.Combine(
                    destinationDirectory,
                    $"{TempSiblingPath.BackupSafetyPrefix}{Guid.NewGuid():N}{extension}"
                );
                try
                {
                    fileSystem.Move(finalUpscaledPath, backupPath, overwrite: false);
                }
                catch (Exception ex)
                {
                    throw new IOException(
                        $"Could not back up the existing archive '{finalUpscaledPath}' to '{backupPath}' before repair: {ex.Message}. The existing archive was preserved.",
                        ex
                    );
                }

                bool backupExists = File.Exists(backupPath) || fileSystem.FileExists(backupPath);
                bool destinationStillExists =
                    File.Exists(finalUpscaledPath) || fileSystem.FileExists(finalUpscaledPath);
                if (!backupExists || destinationStillExists)
                {
                    bool restored =
                        backupExists && !destinationStillExists
                            ? false
                            : TryRestoreRepairBackup(
                                backupPath,
                                finalUpscaledPath,
                                deletePublishedDestination: false,
                                logger
                            );
                    throw new IOException(
                        $"Backing up the existing archive '{finalUpscaledPath}' to '{backupPath}' could not be verified (backup exists: {backupExists}, destination still exists: {destinationStillExists}; restored: {restored}). The repair was not published."
                    );
                }

                logger.LogWarning(
                    "Preserved previous archive at durable backup '{BackupPath}' before replacing it with the repaired archive '{DestinationPath}'.",
                    backupPath,
                    finalUpscaledPath
                );
            }

            bool committed = false;
            try
            {
                replacement.CommitExclusive(fileSystem);
                committed = true;

                bool tempStillExists =
                    File.Exists(replacement.TempPath)
                    || fileSystem.FileExists(replacement.TempPath);
                if (tempStillExists || !FileExists(finalUpscaledPath))
                {
                    throw new IOException(
                        $"Committing the repaired archive to '{finalUpscaledPath}' could not be verified (temp still exists: {tempStillExists}, destination exists: {FileExists(finalUpscaledPath)})."
                    );
                }

                VerifyPublishedRepairArchive(context, finalUpscaledPath, logger);
            }
            catch (Exception publishEx)
            {
                // Keep the built repair archive recoverable rather than letting AtomicFileReplacement's
                // dispose delete the only copy of the repaired bytes.
                string? stagedPath = TryPreserveRepairTemp(
                    replacement.TempPath,
                    finalUpscaledPath,
                    logger
                );

                bool restored = false;
                if (backupPath is not null)
                {
                    restored = TryRestoreRepairBackup(
                        backupPath,
                        finalUpscaledPath,
                        deletePublishedDestination: committed && File.Exists(finalUpscaledPath),
                        logger
                    );
                    if (restored)
                    {
                        logger.LogWarning(
                            "Restored previous archive from durable backup '{BackupPath}' to '{DestinationPath}' after the repaired archive could not be published.",
                            backupPath,
                            finalUpscaledPath
                        );
                    }
                    else if (FileExists(backupPath))
                    {
                        logger.LogError(
                            "Could not restore previous archive after repair publish failed; durable backup remains at '{BackupPath}' for recovery.",
                            backupPath
                        );
                    }
                }

                string stagedNote = stagedPath is null
                    ? string.Empty
                    : $" The uncommitted repaired archive was preserved at durable staged path '{stagedPath}'.";
                string backupNote =
                    backupPath is not null && FileExists(backupPath)
                        ? $" Previous archive backup remains at '{backupPath}'."
                        : string.Empty;
                throw new IOException(
                    $"Publishing the repaired archive to '{finalUpscaledPath}' failed: {publishEx.Message}.{stagedNote}{backupNote}",
                    publishEx
                );
            }
        }
        finally
        {
            // Batch disposal publishes the mutation version while the library gate is still held,
            // including when the publish partially mutated and then failed/restored.
            librarySession.Dispose();
        }
    }

    private static string[] NormalizeLibraryRoots(IReadOnlyCollection<string?>? libraryRoots)
    {
        if (libraryRoots is null)
        {
            return [];
        }

        var distinct = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string? root in libraryRoots)
        {
            if (string.IsNullOrWhiteSpace(root))
            {
                continue;
            }

            if (!PhysicalPathResolver.TryNormalizeFullPath(root, out string normalized))
            {
                continue;
            }

            if (seen.Add(normalized))
            {
                distinct.Add(root);
            }
        }

        return distinct.ToArray();
    }

    private bool FileExists(string path) => File.Exists(path) || fileSystem.FileExists(path);

    private string? TryPreserveRepairTemp(string tempPath, string finalUpscaledPath, ILogger logger)
    {
        try
        {
            if (!File.Exists(tempPath))
            {
                return null;
            }

            string directory = Path.GetDirectoryName(finalUpscaledPath) ?? Path.GetTempPath();
            string extension = Path.GetExtension(finalUpscaledPath);
            if (string.IsNullOrEmpty(extension))
            {
                extension = ".cbz";
            }

            string stagedPath = Path.Combine(
                directory,
                $"{TempSiblingPath.StagedSafetyPrefix}{Guid.NewGuid():N}{extension}"
            );
            fileSystem.Move(tempPath, stagedPath, overwrite: false);
            if (File.Exists(stagedPath) && !File.Exists(tempPath))
            {
                logger.LogWarning(
                    "Preserved the uncommitted repaired archive at durable staged path '{StagedPath}'.",
                    stagedPath
                );
                return stagedPath;
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Could not preserve the uncommitted repaired archive from '{TempPath}' as a durable staged artifact.",
                tempPath
            );
        }

        return null;
    }

    private bool TryRestoreRepairBackup(
        string backupPath,
        string finalUpscaledPath,
        bool deletePublishedDestination,
        ILogger logger
    )
    {
        try
        {
            if (deletePublishedDestination && File.Exists(finalUpscaledPath))
            {
                File.Delete(finalUpscaledPath);
            }

            if (File.Exists(finalUpscaledPath) || fileSystem.FileExists(finalUpscaledPath))
            {
                logger.LogWarning(
                    "Could not restore previous archive from backup '{BackupPath}' to '{DestinationPath}' because the destination path already exists; leaving the backup in place.",
                    backupPath,
                    finalUpscaledPath
                );
                return false;
            }

            if (!File.Exists(backupPath) && !fileSystem.FileExists(backupPath))
            {
                logger.LogWarning(
                    "Could not restore previous archive because backup '{BackupPath}' is missing.",
                    backupPath
                );
                return false;
            }

            fileSystem.Move(backupPath, finalUpscaledPath, overwrite: false);
            bool restored =
                (File.Exists(finalUpscaledPath) || fileSystem.FileExists(finalUpscaledPath))
                && !File.Exists(backupPath)
                && !fileSystem.FileExists(backupPath);
            if (!restored)
            {
                logger.LogWarning(
                    "Restoring previous archive from backup '{BackupPath}' to '{DestinationPath}' could not be verified; backup remains for recovery.",
                    backupPath,
                    finalUpscaledPath
                );
            }

            return restored;
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Could not restore previous archive from backup '{BackupPath}' to '{DestinationPath}'; backup remains for recovery.",
                backupPath,
                finalUpscaledPath
            );
            return false;
        }
    }

    private static void VerifyPublishedRepairArchive(
        RepairContext context,
        string finalUpscaledPath,
        ILogger logger
    )
    {
        if (!File.Exists(finalUpscaledPath))
        {
            throw new IOException(
                $"Post-publish verification failed: the repaired archive '{finalUpscaledPath}' does not exist."
            );
        }

        long length;
        try
        {
            length = new FileInfo(finalUpscaledPath).Length;
        }
        catch (Exception ex)
        {
            throw new IOException(
                $"Post-publish verification failed: the repaired archive '{finalUpscaledPath}' could not be inspected: {ex.Message}",
                ex
            );
        }

        if (length <= 0)
        {
            throw new IOException(
                $"Post-publish verification failed: the repaired archive '{finalUpscaledPath}' is empty."
            );
        }

        string[] expectedEntries;
        try
        {
            expectedEntries = Directory
                .EnumerateFiles(context.UpscaledDirectory, "*", SearchOption.AllDirectories)
                .Select(file =>
                    Path.GetRelativePath(context.UpscaledDirectory, file).Replace('\\', '/')
                )
                .OrderBy(name => name, StringComparer.Ordinal)
                .ToArray();
        }
        catch (Exception ex)
        {
            throw new IOException(
                $"Post-publish verification failed: the repaired archive's expected pages could not be enumerated: {ex.Message}",
                ex
            );
        }

        string[] actualEntries;
        try
        {
            using ZipArchive archive = ZipFile.OpenRead(finalUpscaledPath);
            actualEntries = archive
                .Entries.Where(entry => !string.IsNullOrEmpty(entry.Name))
                .Select(entry => entry.FullName.Replace('\\', '/'))
                .OrderBy(name => name, StringComparer.Ordinal)
                .ToArray();
        }
        catch (Exception ex)
        {
            throw new IOException(
                $"Post-publish verification failed: the repaired archive '{finalUpscaledPath}' is not a readable zip archive: {ex.Message}",
                ex
            );
        }

        if (!expectedEntries.SequenceEqual(actualEntries, StringComparer.Ordinal))
        {
            throw new IOException(
                $"Post-publish verification failed: the repaired archive '{finalUpscaledPath}' contains {actualEntries.Length} entries but {expectedEntries.Length} expected pages were built."
            );
        }

        logger.LogInformation(
            "Verified the published repaired archive at '{DestinationPath}' ({PageCount} pages).",
            finalUpscaledPath,
            actualEntries.Length
        );
    }

    /// <summary>
    /// Creates a CBZ file containing all missing pages for batch upscaling.
    /// </summary>
    public async Task<string> CreateMissingPagesBatch(
        string inputDir,
        ILogger logger,
        CancellationToken cancellationToken = default
    )
    {
        // Get all image files in the input directory
        var imageFiles = Directory
            .GetFiles(inputDir)
            .Where(f =>
                ImageConstants.IsSupportedImageExtension(Path.GetExtension(f).ToLowerInvariant())
            )
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase) // stable order
            .ToList();

        if (imageFiles.Count == 0)
        {
            logger.LogDebug("No image files found to upscale in {inputDir}", inputDir);
            return string.Empty;
        }

        string tempBatchInputCbz = Path.Combine(
            Path.GetTempPath(),
            $"temp_missing_batch_{Guid.NewGuid()}.cbz"
        );

        // Package all missing images into a single CBZ (entry names are the original basenames)
        await using (
            ZipArchive archive = await ZipFile.OpenAsync(
                tempBatchInputCbz,
                ZipArchiveMode.Create,
                cancellationToken
            )
        )
        {
            foreach (string file in imageFiles)
            {
                string entryName = Path.GetFileName(file);
                await archive.CreateEntryFromFileAsync(file, entryName, cancellationToken);
            }
        }

        // The archive holds the chapter's missing-page bytes and lives directly in the shared temp
        // root, so tighten it after the zip writer created it (there is no create-with-mode overload).
        DirectoryPermissions.RestrictToCurrentUser(tempBatchInputCbz, logger);

        await Task.CompletedTask; // Make this truly async if needed in the future
        return tempBatchInputCbz;
    }

    /// <summary>
    /// Processes batch upscaled results and extracts them to the output directory.
    /// </summary>
    public async Task ProcessBatchUpscaleResults(
        string batchOutputCbz,
        string outputDir,
        int expectedPageCount,
        IProgress<UpscaleProgress> progress,
        ILogger logger,
        CancellationToken cancellationToken = default
    )
    {
        // The output directory receives the extracted upscaled pages, so restrict it like the rest of
        // the repair scratch space.
        DirectoryPermissions.CreateDirectoryRestricted(outputDir, logger);

        // Extract all upscaled images to the output directory
        int extracted = 0;
        await using (
            ZipArchive outArchive = await ZipFile.OpenReadAsync(batchOutputCbz, cancellationToken)
        )
        {
            foreach (ZipArchiveEntry entry in outArchive.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();

                // filter only known image extensions
                if (
                    !ImageConstants.IsSupportedImageExtension(
                        Path.GetExtension(entry.Name).ToLowerInvariant()
                    )
                )
                {
                    continue;
                }

                // Sanitize entry name and ensure no directory traversal
                string safeName = Path.GetFileName(entry.FullName);
                if (string.IsNullOrWhiteSpace(safeName))
                {
                    continue;
                }

                string destPath = Path.Combine(outputDir, safeName);

                // Ensure destination overwrite if exists
                if (File.Exists(destPath))
                {
                    File.Delete(destPath);
                }

                entry.ExtractToFile(destPath);
                extracted++;

                // Report coarse-grained progress while extracting results
                progress.Report(
                    new UpscaleProgress(
                        expectedPageCount,
                        Math.Min(extracted, expectedPageCount),
                        "Upscaling missing pages (batch)",
                        $"Processed {Math.Min(extracted, expectedPageCount)}/{expectedPageCount} pages"
                    )
                );
            }
        }

        logger.LogDebug(
            "Batch upscaled {extracted}/{total} missing pages",
            extracted,
            expectedPageCount
        );
        await Task.CompletedTask; // Make this truly async if needed in the future
    }
}
