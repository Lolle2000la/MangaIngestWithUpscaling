using System.IO.Compression;
using MangaIngestWithUpscaling.Shared.Constants;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace MangaIngestWithUpscaling.Shared.Helpers;

public static class CbzCleanupHelpers
{
    /// <summary>
    /// Removes a specific image by name from a CBZ archive.
    /// Returns true if the image was found and removed.
    /// </summary>
    public static async Task<bool> TryRemoveImageByNameAsync(
        string cbzPath,
        string imageName,
        IFileSystem fileSystem,
        ILogger? logger = null,
        LibraryMutationBatch? heldLibraryMutationBatch = null
    )
    {
        try
        {
            if (!File.Exists(cbzPath))
                return false;

            return await RewriteThroughSiblingCopyAsync(
                cbzPath,
                fileSystem,
                logger,
                heldLibraryMutationBatch,
                archive =>
                {
                    var entry = archive.GetEntry(imageName);
                    if (entry == null)
                    {
                        // Try to find by name without path
                        var nameOnly = Path.GetFileName(imageName);
                        entry = archive.Entries.FirstOrDefault(e =>
                            Path.GetFileName(e.FullName) == nameOnly
                        );
                    }

                    if (entry == null)
                    {
                        logger?.LogWarning(
                            "Image {ImageName} not found in {Cbz}",
                            imageName,
                            cbzPath
                        );
                        return false;
                    }

                    logger?.LogInformation(
                        "Removing matching image from {Cbz}: {EntryFullName}",
                        cbzPath,
                        entry.FullName
                    );
                    entry.Delete();
                    return true;
                }
            );
        }
        catch (Exception ex)
        {
            logger?.LogError(
                ex,
                "Failed to remove image {ImageName} from {Cbz}",
                imageName,
                cbzPath
            );
            return false;
        }
    }

    /// <summary>
    /// Removes a specific image by base name (without extension) from a CBZ archive.
    /// This is useful when the file extension might have changed after processing (e.g., upscaling).
    /// Returns true if the image was found and removed.
    /// </summary>
    public static async Task<bool> TryRemoveImageByBaseNameAsync(
        string cbzPath,
        string imageName,
        IFileSystem fileSystem,
        ILogger? logger = null,
        LibraryMutationBatch? heldLibraryMutationBatch = null
    )
    {
        try
        {
            if (!File.Exists(cbzPath))
                return false;

            return await RewriteThroughSiblingCopyAsync(
                cbzPath,
                fileSystem,
                logger,
                heldLibraryMutationBatch,
                archive =>
                {
                    // Get the base name without extension from the original image
                    var baseNameWithoutExt = Path.GetFileNameWithoutExtension(imageName);
                    var directoryName = Path.GetDirectoryName(imageName);

                    // Find an image entry that matches the base name but potentially has a different extension
                    var entry = archive
                        .Entries.Where(e => !string.IsNullOrEmpty(e.Name)) // skip directories
                        .Where(e =>
                            ImageConstants.IsSupportedImageExtension(Path.GetExtension(e.FullName))
                        )
                        .FirstOrDefault(e =>
                        {
                            var entryBaseName = Path.GetFileNameWithoutExtension(e.FullName);
                            var entryDirectory = Path.GetDirectoryName(e.FullName);

                            // Match both the base name and directory path
                            return string.Equals(
                                    entryBaseName,
                                    baseNameWithoutExt,
                                    StringComparison.OrdinalIgnoreCase
                                )
                                && string.Equals(
                                    entryDirectory,
                                    directoryName,
                                    StringComparison.OrdinalIgnoreCase
                                );
                        });

                    if (entry == null)
                    {
                        // Fallback: try to find by base name only (ignore directory structure)
                        entry = archive
                            .Entries.Where(e => !string.IsNullOrEmpty(e.Name))
                            .Where(e =>
                                ImageConstants.IsSupportedImageExtension(
                                    Path.GetExtension(e.FullName)
                                )
                            )
                            .FirstOrDefault(e =>
                                string.Equals(
                                    Path.GetFileNameWithoutExtension(e.FullName),
                                    baseNameWithoutExt,
                                    StringComparison.OrdinalIgnoreCase
                                )
                            );
                    }

                    if (entry == null)
                    {
                        logger?.LogWarning(
                            "Image with base name {BaseImageName} not found in {Cbz}",
                            baseNameWithoutExt,
                            cbzPath
                        );
                        return false;
                    }

                    logger?.LogInformation(
                        "Removing matching image by base name from {Cbz}: {EntryFullName} (original: {OriginalName})",
                        cbzPath,
                        entry.FullName,
                        imageName
                    );
                    entry.Delete();
                    return true;
                }
            );
        }
        catch (Exception ex)
        {
            logger?.LogError(
                ex,
                "Failed to remove image with base name {BaseImageName} from {Cbz}",
                Path.GetFileNameWithoutExtension(imageName),
                cbzPath
            );
            return false;
        }
    }

    /// <summary>
    ///     Applies <paramref name="mutate" /> to a scratch copy of the chapter outside the library,
    ///     then builds a replacement beside the chapter and publishes it with a rename, so a reader
    ///     never sees the archive mid-rewrite. Returns false, publishing nothing, when
    ///     <paramref name="mutate" /> removes nothing; in that case no library sibling temp or stale
    ///     temp sweep happens and a held <paramref name="heldLibraryMutationBatch" /> is never marked.
    /// </summary>
    /// <remarks>
    ///     <see cref="AtomicFileReplacement" /> provides the stale-temp sweep for this directory and
    ///     the <paramref name="fileSystem" /> publish (configured owner, else the copying process's
    ///     uid/gid); the gate serialises in-process rewrites of the same chapter, which a copy-rename
    ///     publish does not do by itself. Scratch work happens in the system temp directory outside
    ///     the library, so it needs no library mutation version; a held batch is marked only
    ///     immediately before the first sibling replacement write in the library.
    /// </remarks>
    private static async Task<bool> RewriteThroughSiblingCopyAsync(
        string cbzPath,
        IFileSystem fileSystem,
        ILogger? logger,
        LibraryMutationBatch? heldLibraryMutationBatch,
        Func<ZipArchive, bool> mutate
    )
    {
        using IDisposable chapterLock = await ChapterArchiveWriteGate.AcquireAsync(cbzPath);
        ILogger effectiveLogger = logger ?? NullLogger.Instance;
        string scratchDirectory = Path.Combine(
            Path.GetTempPath(),
            $"miwu-cbz-cleanup-{Guid.NewGuid():N}"
        );
        DirectoryPermissions.CreateDirectoryRestricted(scratchDirectory, effectiveLogger);
        string scratchPath = Path.Combine(scratchDirectory, "chapter.tmp");
        try
        {
            File.Copy(cbzPath, scratchPath);
            bool changed;
            await using (
                ZipArchive archive = await ZipFile.OpenAsync(scratchPath, ZipArchiveMode.Update)
            )
            {
                changed = mutate(archive);
            }

            if (!changed)
            {
                return false;
            }

            // Scratch work outside the library is finished; the first library write is about to
            // start (stale-temp sweep, sibling copy and publish). Mark a held batch here so a
            // partial failure publishes the mutation version while the gate is still held.
            heldLibraryMutationBatch?.MarkMutationStarting();
            using AtomicFileReplacement replacement = AtomicFileReplacement.Begin(
                cbzPath,
                "cleanup",
                effectiveLogger
            );
            File.Copy(scratchPath, replacement.TempPath);
            replacement.Commit(fileSystem);
            return true;
        }
        finally
        {
            try
            {
                if (Directory.Exists(scratchDirectory))
                {
                    Directory.Delete(scratchDirectory, recursive: true);
                }
            }
            catch (Exception ex)
            {
                effectiveLogger.LogWarning(
                    ex,
                    "Failed to delete scratch cleanup directory {ScratchDirectory}.",
                    scratchDirectory
                );
            }
        }
    }
}
