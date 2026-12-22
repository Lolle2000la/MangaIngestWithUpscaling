using System.IO.Compression;
using System.Xml.Linq;
using MangaIngestWithUpscaling.Shared.Constants;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using Microsoft.Extensions.Logging;

namespace MangaIngestWithUpscaling.Shared.Services.MetadataHandling;

[RegisterScoped]
public class MetadataHandlingService(
    ILogger<MetadataHandlingService> logger,
    IFileSystem fileSystem
) : IMetadataHandlingService
{
    private static readonly ExtractedMetadata EmptyMetadata = new(
        string.Empty,
        string.Empty,
        string.Empty
    );

    /// <summary>
    ///     True for a CBZ archive path or a replacement temp built beside one by
    ///     <see cref="TempSiblingPath.For" /> (a dot-prefixed <c>.cbz.tmp</c> sibling). Archive
    ///     writers stage merged/rewritten CBZ files under such temp names, so metadata reads and
    ///     writes must recognise them instead of silently treating the temp as an unknown format.
    /// </summary>
    public static bool IsArchivePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        string fileName;
        try
        {
            fileName = Path.GetFileName(path);
        }
        catch
        {
            return false;
        }

        if (fileName.EndsWith(".cbz", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return fileName.StartsWith('.')
            && fileName.EndsWith(".cbz.tmp", StringComparison.OrdinalIgnoreCase)
            && !fileName.StartsWith(TempSiblingPath.SafetyTempPrefix, StringComparison.Ordinal);
    }

    /// <summary>True for a loose <c>ComicInfo.xml</c> file path.</summary>
    public static bool IsComicInfoXmlPath(string? path) =>
        !string.IsNullOrWhiteSpace(path)
        && Path.GetFileName(path).EndsWith("ComicInfo.xml", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    ///     True for paths <see cref="ReadComicInfoAsync" /> and
    ///     <see cref="WriteComicInfoAsync(string, ExtractedMetadata)" /> can handle. An unsupported
    ///     path would make the real write a silent no-op, so callers that must not report success
    ///     for a no-op check this before writing.
    /// </summary>
    public static bool IsSupportedMetadataPath(string? path) =>
        IsArchivePath(path) || IsComicInfoXmlPath(path);

    /// <summary>
    ///     True when a ZIP entry is a chapter page: its entry name carries a supported image
    ///     extension. This is the single page predicate shared by the archive readers and the
    ///     integrity inspector, so their page-set answers cannot drift apart.
    /// </summary>
    public static bool IsChapterPageEntry(ZipArchiveEntry entry) =>
        ImageConstants.IsSupportedImageExtension(Path.GetExtension(entry.FullName));

    /// <summary>
    ///     Parses a ComicInfo XML document into the series/title/number triple. This is the single
    ///     ComicInfo parsing rule shared by the archive/loose readers and the integrity inspector:
    ///     a null root or missing elements answer empty strings, never nulls.
    /// </summary>
    public static ExtractedMetadata ReadComicInfoMetadata(XDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (document.Root == null)
        {
            return EmptyMetadata;
        }

        return new ExtractedMetadata(
            document.Root.Element("Series")?.Value ?? string.Empty,
            document.Root.Element("Title")?.Value ?? string.Empty,
            document.Root.Element("Number")?.Value ?? string.Empty
        );
    }

    public async Task<ExtractedMetadata> GetSeriesAndTitleFromComicInfoAsync(string file) =>
        (await ReadComicInfoAsync(file)).Metadata;

    /// <inheritdoc/>
    public async Task<ComicInfoReadResult> ReadComicInfoAsync(string file)
    {
        if (!File.Exists(file))
        {
            return new ComicInfoReadResult(false, EmptyMetadata);
        }

        if (IsArchivePath(file))
        {
            await using ZipArchive archive = await ZipFile.OpenReadAsync(file);
            var comicInfoEntry = archive.GetEntry("ComicInfo.xml");
            if (comicInfoEntry == null)
            {
                return new ComicInfoReadResult(false, EmptyMetadata);
            }

            await using Stream stream = await comicInfoEntry.OpenAsync();
            return new ComicInfoReadResult(true, ReadComicInfoMetadata(XDocument.Load(stream)));
        }

        if (IsComicInfoXmlPath(file))
        {
            return new ComicInfoReadResult(true, ReadComicInfoMetadata(XDocument.Load(file)));
        }

        return new ComicInfoReadResult(false, EmptyMetadata);
    }

    /// <inheritdoc/>
    public async Task<bool> PagesEqualAsync(string? file1, string? file2)
    {
        if (string.IsNullOrEmpty(file1) || string.IsNullOrEmpty(file2))
            return false;

        if (!IsArchivePath(file1) || !IsArchivePath(file2))
        {
            return false;
        }

        try
        {
            List<string> files1 = [];
            if (File.Exists(file1))
            {
                await using ZipArchive archive1 = await ZipFile.OpenReadAsync(file1);
                files1 = archive1
                    .Entries.Where(e => IsChapterPageEntry(e))
                    .Select(e => Path.GetFileNameWithoutExtension(e.FullName)) // upscaled images can have different formats
                    .OrderBy(e => e)
                    .ToList();
            }

            List<string> files2 = [];
            if (File.Exists(file2))
            {
                await using ZipArchive archive2 = await ZipFile.OpenReadAsync(file2);
                files2 = archive2
                    .Entries.Where(e => IsChapterPageEntry(e))
                    .Select(e => Path.GetFileNameWithoutExtension(e.FullName))
                    .OrderBy(e => e)
                    .ToList();
            }

            if (files1.Count == 0 && files2.Count == 0)
            {
                // If neither exists or neither has images, we consider them "equal" only if both don't exist
                return !File.Exists(file1) && !File.Exists(file2);
            }

            if (files1.Count != files2.Count)
            {
                return false;
            }

            return files1.SequenceEqual(files2);
        }
        catch (InvalidDataException ex)
        {
            logger.LogError(
                ex,
                "The format of one of the following two archives is invalid.\n"
                    + "Tried to compare \"{file1}\" to \"{file2}\"",
                file1,
                file2
            );
            return false;
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Failed to compare cbz files.\n\n" + "Tried to compare \"{file1}\" to \"{file2}\"",
                file1,
                file2
            );
            return false;
        }
    }

    /// <inheritdoc/>
    public async Task<PageDifferenceResult> AnalyzePageDifferencesAsync(
        string? originalFile,
        string? upscaledFile
    )
    {
        if (string.IsNullOrEmpty(originalFile) || string.IsNullOrEmpty(upscaledFile))
        {
            // Cannot inspect, so not "no differences": flag it so a caller never completes a repair
            // without looking at the archives.
            return new PageDifferenceResult([], []) { ReadFailed = true };
        }

        if (!IsArchivePath(originalFile) || !IsArchivePath(upscaledFile))
        {
            return new PageDifferenceResult([], []) { ReadFailed = true };
        }

        try
        {
            List<string> originalPages = [];
            if (File.Exists(originalFile))
            {
                await using ZipArchive originalArchive = await ZipFile.OpenReadAsync(originalFile);
                originalPages = originalArchive
                    .Entries.Where(e => IsChapterPageEntry(e))
                    .Select(e => Path.GetFileNameWithoutExtension(e.FullName))
                    .OrderBy(e => e)
                    .ToList();
            }

            List<string> upscaledPages = [];
            if (File.Exists(upscaledFile))
            {
                await using ZipArchive upscaledArchive = await ZipFile.OpenReadAsync(upscaledFile);
                upscaledPages = upscaledArchive
                    .Entries.Where(e => IsChapterPageEntry(e))
                    .Select(e => Path.GetFileNameWithoutExtension(e.FullName))
                    .OrderBy(e => e)
                    .ToList();
            }

            var missingPages = originalPages.Except(upscaledPages).ToList();
            var extraPages = upscaledPages.Except(originalPages).ToList();

            return new PageDifferenceResult(missingPages, extraPages);
        }
        catch (InvalidDataException ex)
        {
            logger.LogError(
                ex,
                "The format of one of the following two archives is invalid.\n"
                    + "Tried to analyze differences between \"{originalFile}\" and \"{upscaledFile}\"",
                originalFile,
                upscaledFile
            );
            // Distinguish "no differences" from "could not read": the repair path classifies a corrupt
            // archive as terminal instead of a transient restart.
            return new PageDifferenceResult([], []) { Corrupt = true };
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Failed to analyze cbz file differences.\n\n"
                    + "Tried to analyze differences between \"{originalFile}\" and \"{upscaledFile}\"",
                originalFile,
                upscaledFile
            );
            // Not "no differences": a repair must not be finalized as successful when the archives
            // could not be read. Flagged separately from Corrupt so a caller can retry rather than fail.
            return new PageDifferenceResult([], []) { ReadFailed = true };
        }
    }

    public async Task WriteComicInfoAsync(string file, ExtractedMetadata metadata)
    {
        if (!File.Exists(file))
        {
            return;
        }

        metadata = metadata.CheckAndCorrect();
        if (IsArchivePath(file))
        {
            await WriteComicInfoThroughSiblingCopyAsync(file, metadata);
        }
        else if (IsComicInfoXmlPath(file))
        {
            var document = XDocument.Load(file);
            WriteMetadataToXmlDoc(document, metadata);
            document.Save(file);
        }
    }

    /// <summary>
    ///     Writes ComicInfo.xml into a copy of the chapter beside it and publishes that copy with a
    ///     rename, so a concurrent reader sees the old archive or the new one rather than a truncated
    ///     central directory.
    /// </summary>
    /// <remarks>
    ///     <see cref="AtomicFileReplacement" /> sweeps stale temps in this directory. Publishing through
    ///     <see cref="IFileSystem" /> applies the configured owner, and with <c>UnixPermissions</c>
    ///     unset the chapter ends up owned by the copying process. The gate serialises in-process
    ///     rewrites of the same chapter.
    /// </remarks>
    private async Task WriteComicInfoThroughSiblingCopyAsync(
        string file,
        ExtractedMetadata metadata
    )
    {
        using IDisposable chapterLock = await ChapterArchiveWriteGate.AcquireAsync(file);
        using AtomicFileReplacement replacement = AtomicFileReplacement.Begin(
            file,
            "comicinfo",
            logger
        );

        File.Copy(file, replacement.TempPath);
        await using (
            ZipArchive archive = await ZipFile.OpenAsync(
                replacement.TempPath,
                ZipArchiveMode.Update
            )
        )
        {
            await WriteComicInfoAsync(archive, metadata);
        }

        // Dispose removes the copy if anything above threw.
        replacement.Commit(fileSystem);
    }

    /// <summary>
    ///     Builds the corrected rewrite as a sibling staged archive without committing it, using
    ///     the same temp naming, stale-temp sweep and atomic publish machinery as the inline
    ///     sibling-copy write. The caller must hold the target's chapter write gate (or a permit
    ///     covering it); publishing is the caller's decision via <see cref="StagedComicInfoWrite.Publish" />.
    /// </summary>
    /// <inheritdoc/>
    public async Task<StagedComicInfoWrite?> TryStageComicInfoWriteAsync(
        string file,
        ExtractedMetadata metadata,
        CancellationToken cancellationToken = default
    )
    {
        if (!File.Exists(file) || !IsArchivePath(file))
        {
            // A missing file is a silent no-op for the inline write and a loose ComicInfo.xml is
            // rewritten in place; neither benefits from staging, so the caller writes inline.
            return null;
        }

        cancellationToken.ThrowIfCancellationRequested();
        metadata = metadata.CheckAndCorrect();
        AtomicFileReplacement replacement = AtomicFileReplacement.Begin(file, "comicinfo", logger);
        try
        {
            File.Copy(file, replacement.TempPath);
            await using (
                ZipArchive archive = await ZipFile.OpenAsync(
                    replacement.TempPath,
                    ZipArchiveMode.Update
                )
            )
            {
                await WriteComicInfoAsync(archive, metadata);
            }
        }
        catch
        {
            // Dispose removes the partial copy so a failed staging attempt leaks no temp.
            replacement.Dispose();
            throw;
        }

        return new StagedComicInfoWrite(replacement, fileSystem);
    }

    /// <summary>
    ///     Writes ComicInfo.xml metadata directly to an existing ZipArchive
    /// </summary>
    /// <param name="archive">The ZIP archive to write to</param>
    /// <param name="metadata">The metadata to write</param>
    public async Task WriteComicInfoAsync(ZipArchive archive, ExtractedMetadata metadata)
    {
        metadata = metadata.CheckAndCorrect();

        // Check if we can update existing entries (Update mode) or only create new ones (Create mode)
        ZipArchiveEntry? comicInfoEntry =
            archive.Mode != ZipArchiveMode.Create ? archive.GetEntry("ComicInfo.xml") : null;

        if (comicInfoEntry != null)
        {
            // Updating existing ComicInfo.xml in Update mode
            await using Stream stream = await comicInfoEntry.OpenAsync();
            XDocument document = XDocument.Load(stream);
            WriteMetadataToXmlDoc(document, metadata);
            stream.Seek(0, SeekOrigin.Begin);
            document.Save(stream);
            stream.SetLength(stream.Position); // Truncate - only works in Update mode
        }
        else
        {
            // Creating new ComicInfo.xml (works in both Create and Update modes)
            ZipArchiveEntry entry = archive.CreateEntry("ComicInfo.xml");
            await using Stream stream = await entry.OpenAsync();
            var document = new XDocument(
                new XElement(
                    "ComicInfo",
                    new XElement("Title", metadata.ChapterTitle),
                    new XElement("Series", metadata.Series),
                    new XElement("Number", metadata.Number)
                )
            );
            document.Save(stream);
            // No SetLength needed when creating new entries
        }
    }

    private void WriteMetadataToXmlDoc(XDocument document, ExtractedMetadata metadata)
    {
        if (document.Root == null)
        {
            return;
        }

        if (metadata.ChapterTitle != null)
        {
            XElement? titleElement = document.Root.Element("Title");
            if (titleElement != null && metadata.ChapterTitle != null)
            {
                titleElement.Value = metadata.ChapterTitle;
            }
            else if (metadata.ChapterTitle != null)
            {
                document.Root.Add(new XElement("Title", metadata.ChapterTitle));
            }
        }
        else
        {
            XElement? titleElement = document.Root.Element("Title");
            if (titleElement != null)
            {
                titleElement.Remove();
            }
        }

        if (metadata.Series != null)
        {
            XElement? seriesElement = document.Root.Element("Series");
            if (seriesElement != null && metadata.Series != null)
            {
                seriesElement.Value = metadata.Series;
            }
            else if (metadata.Series != null)
            {
                document.Root.Add(new XElement("Series", metadata.Series));
            }
        }
        else
        {
            XElement? seriesElement = document.Root.Element("Series");
            if (seriesElement != null)
            {
                seriesElement.Remove();
            }
        }

        if (metadata.Number != null)
        {
            XElement? numberElement = document.Root.Element("Number");
            if (numberElement != null)
            {
                numberElement.Value = metadata.Number;
            }
            else
            {
                document.Root.Add(new XElement("Number", metadata.Number));
            }
        }
        else
        {
            XElement? numberElement = document.Root.Element("Number");
            if (numberElement != null)
            {
                numberElement.Remove();
            }
        }
    }
}
