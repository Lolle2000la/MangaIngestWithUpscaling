using System.IO.Compression;
using MangaIngestWithUpscaling.Shared.Constants;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.ChapterRecognition;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;

namespace MangaIngestWithUpscaling.Shared.Services.CbzConversion;

[RegisterScoped]
public class CbzConverter(
    IStringLocalizer<CbzConverter> localizer,
    IFileSystem fileSystem,
    ILogger<CbzConverter> logger
) : ICbzConverter
{
    public FoundChapter ConvertToCbz(FoundChapter chapter, string foundIn)
    {
        if (chapter.StorageType == ChapterStorageType.Cbz)
            return chapter;

        if (chapter.StorageType == ChapterStorageType.Folder)
        {
            var targetPath = Path.Combine(foundIn, chapter.RelativePath);
            var cbzPath = Path.Combine(foundIn, $"{chapter.RelativePath}.cbz");
            var newRelativePath = Path.GetRelativePath(foundIn, cbzPath);

            // Create CBZ with corrected image file extensions
            try
            {
                CreateCbzWithCorrectedExtensions(targetPath, cbzPath);
            }
            catch
            {
                // A half-built archive would be scanned as a chapter on the next sweep; remove it so
                // a failed conversion leaves the ingest folder exactly as it was.
                TryDelete(cbzPath);
                throw;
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

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception)
        {
            // Best effort: the conversion failure is the one worth reporting.
        }
    }

    /// <inheritdoc/>
    public bool FixImageExtensionsInCbz(string cbzPath)
    {
        if (!File.Exists(cbzPath))
            throw new FileNotFoundException(localizer["Error_CbzFileNotFound", cbzPath]);

        var tempExtractDir = Path.Combine(Path.GetTempPath(), $"cbz_fix_{Guid.NewGuid()}");

        // Built beside the chapter so publishing is a rename; AtomicFileReplacement also sweeps stale
        // temps here and publishes through IFileSystem, which applies the configured owner.
        using var chapterLock = ChapterArchiveWriteGate.Acquire(cbzPath);
        using AtomicFileReplacement replacement = AtomicFileReplacement.Begin(
            cbzPath,
            "extfix",
            logger
        );

        try
        {
            // The extract holds the chapter's private page bytes, so create it owner-only rather than
            // letting Directory.CreateDirectory honour the process umask.
            DirectoryPermissions.CreateDirectoryRestricted(tempExtractDir);
            ZipFile.ExtractToDirectory(cbzPath, tempExtractDir);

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
                        anyCorrections = true;
                    }
                }
            }

            // If corrections were made, repackage the CBZ
            if (anyCorrections)
            {
                // Create new CBZ from corrected files
                ZipFile.CreateFromDirectory(tempExtractDir, replacement.TempPath);

                // Rename rather than delete-and-replace, so a reader holding the chapter open keeps a
                // complete archive; Dispose removes the temp if the publish throws.
                replacement.Commit(fileSystem);
            }

            return anyCorrections;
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
}
