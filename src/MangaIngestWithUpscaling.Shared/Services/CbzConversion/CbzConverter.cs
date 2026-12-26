using System.IO.Compression;
using System.Text.Json;
using MangaIngestWithUpscaling.Shared.Constants;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.ChapterRecognition;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.ImageProcessing;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;

namespace MangaIngestWithUpscaling.Shared.Services.CbzConversion;

[RegisterScoped]
public class CbzConverter(
    IStringLocalizer<CbzConverter> localizer,
    IFileSystem fileSystem,
    ILogger<CbzConverter> logger,
    IUpscalerJsonHandlingService upscalerJsonHandlingService
) : ICbzConverter
{
    /// <inheritdoc/>
    public FoundChapter ConvertToCbz(FoundChapter chapter, string foundIn)
    {
        if (chapter.StorageType == ChapterStorageType.Cbz)
            return chapter;

        if (chapter.StorageType == ChapterStorageType.Folder)
        {
            var targetPath = Path.Combine(foundIn, chapter.RelativePath);
            var cbzPath = Path.Combine(foundIn, $"{chapter.RelativePath}.cbz");
            var newRelativePath = Path.GetRelativePath(foundIn, cbzPath);

            // Build beside the destination and publish with a rename: a failed pack leaves no archive
            // behind (Dispose removes the temp), and a concurrent reader never sees a partial CBZ.
            using (ChapterArchiveWriteGate.Acquire(cbzPath))
            using (
                AtomicFileReplacement replacement = AtomicFileReplacement.Begin(
                    cbzPath,
                    "to-cbz",
                    logger
                )
            )
            {
                CreateCbzWithCorrectedExtensions(targetPath, replacement.TempPath);
                replacement.Commit(fileSystem);
            }

            return chapter with
            {
                StorageType = ChapterStorageType.Cbz,
                RelativePath = newRelativePath,
                FileName = Path.GetFileName(cbzPath),
            };
        }

        throw new InvalidOperationException(localizer["Error_UnsupportedChapterFormat"]);
    }

    /// <inheritdoc/>
    public StagedCbzRewrite? TryStageConvertToCbz(
        FoundChapter chapter,
        string foundIn,
        CancellationToken cancellationToken = default
    )
    {
        if (chapter.StorageType != ChapterStorageType.Folder)
        {
            return null;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var targetPath = Path.Combine(foundIn, chapter.RelativePath);
        var cbzPath = Path.Combine(foundIn, $"{chapter.RelativePath}.cbz");
        AtomicFileReplacement replacement = AtomicFileReplacement.Begin(cbzPath, "to-cbz", logger);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            CreateCbzWithCorrectedExtensions(targetPath, replacement.TempPath);
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch
        {
            replacement.Dispose();
            throw;
        }

        return new StagedCbzRewrite(replacement, fileSystem, changed: true);
    }

    /// <inheritdoc/>
    public bool FixImageExtensionsInCbz(string cbzPath)
    {
        if (!File.Exists(cbzPath))
            throw new FileNotFoundException(localizer["Error_CbzFileNotFound", cbzPath]);

        using var chapterLock = ChapterArchiveWriteGate.Acquire(cbzPath);
        using StagedCbzRewrite? staged = TryStageImageExtensionFix(cbzPath);
        if (staged is null || !staged.Changed)
        {
            return false;
        }

        staged.Publish();
        return true;
    }

    /// <inheritdoc/>
    public StagedCbzRewrite? TryStageImageExtensionFix(
        string cbzPath,
        CancellationToken cancellationToken = default
    )
    {
        if (!File.Exists(cbzPath))
            throw new FileNotFoundException(localizer["Error_CbzFileNotFound", cbzPath]);

        cancellationToken.ThrowIfCancellationRequested();
        var tempExtractDir = Path.Combine(Path.GetTempPath(), $"cbz_fix_{Guid.NewGuid()}");
        AtomicFileReplacement? replacement = null;

        try
        {
            // The extract holds the chapter's private page bytes, so create it owner-only rather than
            // letting Directory.CreateDirectory honour the process umask.
            DirectoryPermissions.CreateDirectoryRestricted(tempExtractDir);
            ZipFile.ExtractToDirectory(cbzPath, tempExtractDir);
            cancellationToken.ThrowIfCancellationRequested();

            // Read the marker once up front: the extension fix renames image entries, and a
            // schema-2 marker's page records name the archive's entries — the output names they
            // carry must follow the renames (the source names belong to the source archive and
            // stay). This staging flow runs on the caller's thread, which may be a single-
            // threaded renderer context that cannot pump the async reader's continuations, so
            // the read must not block on them: the registered marker service is the concrete
            // UpscalerJsonHandlingService, whose synchronous reader shares the async one's
            // validation; any other implementation is read on the thread pool (no context
            // capture). The reader never throws except on cancellation, which propagates.
            UpscalerMarkerReadResult markerRead = upscalerJsonHandlingService
                is UpscalerJsonHandlingService synchronousReader
                ? synchronousReader.ReadUpscalerMarker(cbzPath, cancellationToken)
                : Task.Run(
                        () =>
                            upscalerJsonHandlingService.ReadUpscalerMarkerAsync(
                                cbzPath,
                                cancellationToken
                            ),
                        cancellationToken
                    )
                    .GetAwaiter()
                    .GetResult();
            var entryNameRenames = new Dictionary<string, string>(StringComparer.Ordinal);

            // Check if any extensions need fixing
            bool anyCorrections = false;
            foreach (
                var filePath in Directory.EnumerateFiles(
                    tempExtractDir,
                    "*",
                    SearchOption.AllDirectories
                )
            )
            {
                cancellationToken.ThrowIfCancellationRequested();
                var currentExtension = Path.GetExtension(filePath);

                // Skip non-image files
                if (!ImageConstants.IsSupportedImageExtension(currentExtension))
                    continue;

                // Detect actual image format
                if (
                    ImageConstants.DetectImageFormatFromFile(filePath) is ImageFormat detectedFormat
                )
                {
                    string detectedExtension = ImageConstants.ToExtension(detectedFormat);

                    // If extension is incorrect, rename the file
                    if (
                        !currentExtension.Equals(
                            detectedExtension,
                            StringComparison.OrdinalIgnoreCase
                        )
                    )
                    {
                        var directory = Path.GetDirectoryName(filePath)!;
                        var fileNameWithoutExt = Path.GetFileNameWithoutExtension(filePath);
                        var newFilePath = Path.Combine(
                            directory,
                            $"{fileNameWithoutExt}{detectedExtension}"
                        );

                        // Rename the file
                        File.Move(filePath, newFilePath);
                        string oldEntryName = Path.GetRelativePath(tempExtractDir, filePath)
                            .Replace('\\', '/');
                        string newEntryName = Path.GetRelativePath(tempExtractDir, newFilePath)
                            .Replace('\\', '/');
                        entryNameRenames[
                            PreprocessedPageMetadata.NormalizeEntryName(oldEntryName)
                        ] = newEntryName;
                        anyCorrections = true;
                    }
                }
            }

            cancellationToken.ThrowIfCancellationRequested();

            // If corrections were made, repackage the CBZ beside the chapter so publishing is a
            // rename; AtomicFileReplacement also sweeps stale temps here and publishes through
            // IFileSystem, which applies the configured owner.
            if (!anyCorrections)
            {
                return new StagedCbzRewrite(null, fileSystem, changed: false);
            }

            // The renames above changed the archive's entry names: correct the marker's page
            // records to follow them before the repack publishes the extract.
            RemapMarkerPageNames(tempExtractDir, markerRead, entryNameRenames);

            replacement = AtomicFileReplacement.Begin(cbzPath, "extfix", logger);
            try
            {
                ZipFile.CreateFromDirectory(tempExtractDir, replacement.TempPath);
                cancellationToken.ThrowIfCancellationRequested();
            }
            catch
            {
                replacement.Dispose();
                replacement = null;
                throw;
            }

            var staged = new StagedCbzRewrite(replacement, fileSystem, changed: true);
            replacement = null;
            return staged;
        }
        finally
        {
            // A delete failure must not replace the exception that brought us here, nor skip Dispose.
            try
            {
                if (Directory.Exists(tempExtractDir))
                {
                    Directory.Delete(tempExtractDir, true);
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(
                    ex,
                    "Failed to delete the temporary extract directory {Directory}.",
                    tempExtractDir
                );
            }
        }
    }

    private static void CreateCbzWithCorrectedExtensions(string sourceDirectory, string cbzPath)
    {
        using var archive = ZipFile.Open(cbzPath, ZipArchiveMode.Create);

        foreach (
            var filePath in Directory.EnumerateFiles(
                sourceDirectory,
                "*",
                SearchOption.AllDirectories
            )
        )
        {
            var currentExtension = Path.GetExtension(filePath);

            // Skip non-image files
            if (!ImageConstants.IsSupportedImageExtension(currentExtension))
            {
                // Add non-image files as-is
                var entryName = Path.GetRelativePath(sourceDirectory, filePath).Replace('\\', '/');
                archive.CreateEntryFromFile(filePath, entryName);
                continue;
            }

            // Detect actual image format from file header
            var entryPath = Path.GetRelativePath(sourceDirectory, filePath).Replace('\\', '/');

            // If the header identifies a different format, correct the extension in the entry name
            if (ImageConstants.DetectImageFormatFromFile(filePath) is ImageFormat detectedFormat)
            {
                string detectedExtension = ImageConstants.ToExtension(detectedFormat);
                if (!currentExtension.Equals(detectedExtension, StringComparison.OrdinalIgnoreCase))
                {
                    // Replace the extension in the entry name
                    var fileNameWithoutExt = Path.GetFileNameWithoutExtension(entryPath);
                    var directory = Path.GetDirectoryName(entryPath)?.Replace('\\', '/');
                    entryPath = string.IsNullOrEmpty(directory)
                        ? $"{fileNameWithoutExt}{detectedExtension}"
                        : $"{directory}/{fileNameWithoutExt}{detectedExtension}";
                }
            }

            archive.CreateEntryFromFile(filePath, entryPath);
        }
    }

    /// <summary>
    /// Corrects the extracted marker's page records so their <c>outputEntryName</c> values follow
    /// the extension fix's entry renames — the upscaled archive is the authority on the entries it
    /// carries — then overwrites the extracted marker file in place so the repack publishes the
    /// corrected document under the same entry name. <c>sourceEntryName</c> values are never
    /// remapped: they belong to the source/original archive, whose entries this fix does not
    /// touch. Only a schema-2 marker with pages is touched: a legacy (page-less), missing or
    /// unreadable marker stays verbatim, and so does a marker whose output names none of the
    /// renamed entries. Everything the reader preserved — root fields, schema version and unknown
    /// fields — round-trips with the remapped document.
    /// </summary>
    private void RemapMarkerPageNames(
        string tempExtractDir,
        UpscalerMarkerReadResult markerRead,
        Dictionary<string, string> entryNameRenames
    )
    {
        if (
            markerRead.Status != UpscalerMarkerReadStatus.Found
            || markerRead.Document?.Pages is not { Count: > 0 } pages
            || entryNameRenames.Count == 0
        )
        {
            return;
        }

        bool anyNameChanged = false;
        foreach (PageUpscaleJsonDto page in pages)
        {
            // Only the output side follows the renames: SourceEntryName belongs to the
            // source/original archive, whose entries the extension fix never touches. Mapping it
            // through the upscaled archive's rename map could rewrite a source name that merely
            // collides with a renamed upscaled entry.
            if (TryRemappedEntryName(page.OutputEntryName, entryNameRenames, out string? output))
            {
                page.OutputEntryName = output;
                anyNameChanged = true;
            }
        }

        if (!anyNameChanged)
        {
            return;
        }

        File.WriteAllText(
            Path.Combine(tempExtractDir, "upscaler.json"),
            JsonSerializer.Serialize(
                markerRead.Document,
                UpscalerJsonContext.Default.UpscalerJsonDocumentDto
            )
        );
        logger.LogDebug(
            "Remapped the upscaler.json page entry names of {Path} to follow the extension fix's entry renames.",
            tempExtractDir
        );
    }

    /// <summary>
    /// Resolves a marker page entry name through the rename map (canonical name comparison), or
    /// false when the name is empty or names none of the renamed entries.
    /// </summary>
    private static bool TryRemappedEntryName(
        string? entryName,
        Dictionary<string, string> entryNameRenames,
        out string? remappedName
    )
    {
        remappedName = null;
        if (string.IsNullOrWhiteSpace(entryName))
        {
            return false;
        }

        return entryNameRenames.TryGetValue(
            PreprocessedPageMetadata.NormalizeEntryName(entryName),
            out remappedName
        );
    }
}
