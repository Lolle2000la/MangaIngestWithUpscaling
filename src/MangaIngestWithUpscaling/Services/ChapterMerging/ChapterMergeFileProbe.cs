using System.IO.Compression;
using System.Xml.Linq;
using MangaIngestWithUpscaling.Shared.Constants;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.ChapterRecognition;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;

namespace MangaIngestWithUpscaling.Services.ChapterMerging;

/// <summary>
///     Read-only filesystem probe shared by the merge planner callers. It fills
///     <see cref="ChapterMergeFileFacts" /> from real archive bytes without writing anything.
/// </summary>
public static class ChapterMergeFileProbe
{
    public static ChapterMergeFileFacts Probe(string? fullPath, string? relativePath = null)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            return new ChapterMergeFileFacts
            {
                RelativePath = relativePath,
                Exists = false,
                Problem = "path is missing",
            };
        }

        try
        {
            FileInfo info = new(fullPath);
            if (info.LinkTarget is not null)
            {
                return new ChapterMergeFileFacts
                {
                    RelativePath = relativePath,
                    FullPath = fullPath,
                    Exists = true,
                    IsValidArchive = false,
                    Problem = "archive path is a symbolic link",
                };
            }

            if (!info.Exists)
            {
                return new ChapterMergeFileFacts
                {
                    RelativePath = relativePath,
                    FullPath = fullPath,
                    Exists = false,
                };
            }

            using FileStream hashStream = new(
                fullPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                81920,
                FileOptions.SequentialScan
            );
            string hash = ContentHash.ComputeSha256Hex(hashStream);
            return ProbeArchive(fullPath, relativePath, hash, CancellationToken.None);
        }
        catch (Exception ex)
            when (ex
                    is IOException
                        or UnauthorizedAccessException
                        or InvalidDataException
                        or NotSupportedException
                        or System.Security.SecurityException
            )
        {
            return new ChapterMergeFileFacts
            {
                RelativePath = relativePath,
                FullPath = fullPath,
                Exists = true,
                IsValidArchive = false,
                Problem = ex.Message,
            };
        }
    }

    public static async Task<ChapterMergeFileFacts> ProbeAsync(
        string? fullPath,
        string? relativePath = null,
        CancellationToken cancellationToken = default
    )
    {
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            return new ChapterMergeFileFacts
            {
                RelativePath = relativePath,
                Exists = false,
                Problem = "path is missing",
            };
        }

        try
        {
            FileInfo info = new(fullPath);
            if (info.LinkTarget is not null)
            {
                return new ChapterMergeFileFacts
                {
                    RelativePath = relativePath,
                    FullPath = fullPath,
                    Exists = true,
                    IsValidArchive = false,
                    Problem = "archive path is a symbolic link",
                };
            }

            if (!info.Exists)
            {
                return new ChapterMergeFileFacts
                {
                    RelativePath = relativePath,
                    FullPath = fullPath,
                    Exists = false,
                };
            }

            string hash = await ContentHash.ComputeSha256HexAsync(fullPath, cancellationToken);
            return ProbeArchive(fullPath, relativePath, hash, cancellationToken);
        }
        catch (Exception ex)
            when (ex
                    is IOException
                        or UnauthorizedAccessException
                        or InvalidDataException
                        or NotSupportedException
                        or System.Security.SecurityException
            )
        {
            return new ChapterMergeFileFacts
            {
                RelativePath = relativePath,
                FullPath = fullPath,
                Exists = true,
                IsValidArchive = false,
                Problem = ex.Message,
            };
        }
    }

    private static ChapterMergeFileFacts ProbeArchive(
        string fullPath,
        string? relativePath,
        string? hash,
        CancellationToken cancellationToken
    )
    {
        try
        {
            // Every archive the merge planner or writer trusts must pass the same strict structural
            // validation upstream #580 applies to preserved/canonical archives: supported pages must
            // be non-empty, CRC32-valid and structurally framed for their extension, and at least
            // one usable page must exist. A lenient check here would let a merge publish or consume
            // pages upstream validation refuses.
            if (
                !ChapterArchiveValidator.TryValidateAllUsablePages(
                    fullPath,
                    cancellationToken,
                    out string failureReason
                )
            )
            {
                return new ChapterMergeFileFacts
                {
                    RelativePath = relativePath,
                    FullPath = fullPath,
                    Exists = true,
                    IsValidArchive = false,
                    ContentHash = hash,
                    Problem = $"archive failed structural validation: {failureReason}",
                };
            }

            using ZipArchive archive = ZipFile.OpenRead(fullPath);
            var pageEntries = archive
                .Entries.Where(entry =>
                    !entry.FullName.EndsWith('/')
                    && ImageConstants.IsSupportedImageFileName(entry.Name)
                )
                .OrderBy(entry => entry.Name, new NaturalStringComparer())
                .ToList();

            if (pageEntries.Count == 0)
            {
                return new ChapterMergeFileFacts
                {
                    RelativePath = relativePath,
                    FullPath = fullPath,
                    Exists = true,
                    IsValidArchive = false,
                    ContentHash = hash,
                    Problem = "archive contains no supported image pages",
                };
            }

            if (pageEntries.Any(entry => entry.Length <= 0))
            {
                return new ChapterMergeFileFacts
                {
                    RelativePath = relativePath,
                    FullPath = fullPath,
                    Exists = true,
                    IsValidArchive = false,
                    PageNames = pageEntries.Select(entry => entry.Name).ToList(),
                    PageCount = pageEntries.Count,
                    ContentHash = hash,
                    Problem = "archive contains an empty page entry",
                };
            }

            string? comicInfoXml = null;
            ExtractedMetadata? metadata = null;
            ZipArchiveEntry? comicInfoEntry = archive.Entries.FirstOrDefault(entry =>
                !entry.FullName.EndsWith('/')
                && string.Equals(
                    entry.FullName,
                    "ComicInfo.xml",
                    StringComparison.OrdinalIgnoreCase
                )
            );
            if (comicInfoEntry is not null)
            {
                using Stream stream = comicInfoEntry.Open();
                using var reader = new StreamReader(stream);
                comicInfoXml = reader.ReadToEnd();
                try
                {
                    XDocument document = XDocument.Parse(comicInfoXml);
                    XElement? root = document.Root;
                    metadata = root is null
                        ? new ExtractedMetadata(string.Empty, null, null)
                        : new ExtractedMetadata(
                            root.Element("Series")?.Value ?? string.Empty,
                            root.Element("Title")?.Value,
                            root.Element("Number")?.Value
                        );
                }
                catch (System.Xml.XmlException)
                {
                    metadata = null;
                }
            }

            return new ChapterMergeFileFacts
            {
                RelativePath = relativePath,
                FullPath = fullPath,
                Exists = true,
                IsValidArchive = true,
                PageNames = pageEntries.Select(entry => entry.Name).ToList(),
                PageCount = pageEntries.Count,
                ContentHash = hash,
                Metadata = metadata,
                OriginalComicInfoXml = comicInfoXml,
            };
        }
        catch (Exception ex)
            when (ex
                    is IOException
                        or UnauthorizedAccessException
                        or InvalidDataException
                        or NotSupportedException
                        or System.Security.SecurityException
            )
        {
            return new ChapterMergeFileFacts
            {
                RelativePath = relativePath,
                FullPath = fullPath,
                Exists = true,
                IsValidArchive = false,
                ContentHash = hash,
                Problem = ex.Message,
            };
        }
    }
}
