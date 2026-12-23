using System.IO.Compression;
using System.Xml.Linq;
using MangaIngestWithUpscaling.Shared.Constants;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.ChapterRecognition;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;

namespace MangaIngestWithUpscaling.Services.ChapterMerging;

/// <summary>
///     Test-only deterministic probe counters. Scope one instance with
///     <see cref="ChapterMergeFileProbe.BeginMetricsScope" /> to observe which archives a planning or
///     execution operation touched without timing assertions.
/// </summary>
internal sealed class ChapterMergeProbeMetrics
{
    private readonly object _sync = new();
    private readonly List<string> _fullProbePaths = [];
    private readonly List<string> _lightProbePaths = [];
    private readonly List<string> _hashPaths = [];
    private readonly List<string> _structuralValidationPaths = [];

    public IReadOnlyList<string> FullProbePaths => Snapshot(_fullProbePaths);
    public IReadOnlyList<string> LightProbePaths => Snapshot(_lightProbePaths);
    public IReadOnlyList<string> HashPaths => Snapshot(_hashPaths);
    public IReadOnlyList<string> StructuralValidationPaths => Snapshot(_structuralValidationPaths);

    public int FullProbeCount => FullProbePaths.Count;
    public int LightProbeCount => LightProbePaths.Count;
    public int HashCount => HashPaths.Count;
    public int StructuralValidationCount => StructuralValidationPaths.Count;

    internal void RecordFullProbe(string? path) => Add(_fullProbePaths, path);

    internal void RecordLightProbe(string? path) => Add(_lightProbePaths, path);

    internal void RecordHash(string? path) => Add(_hashPaths, path);

    internal void RecordStructuralValidation(string? path) => Add(_structuralValidationPaths, path);

    private IReadOnlyList<string> Snapshot(List<string> paths)
    {
        lock (_sync)
        {
            return paths.ToList();
        }
    }

    private void Add(List<string> paths, string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        lock (_sync)
        {
            paths.Add(path);
        }
    }
}

/// <summary>
///     Read-only filesystem probe shared by the merge planner callers. It fills
///     <see cref="ChapterMergeFileFacts" /> from real archive bytes without writing anything.
/// </summary>
public static class ChapterMergeFileProbe
{
    private static readonly AsyncLocal<ChapterMergeProbeMetrics?> ActiveMetrics = new();

    internal static ChapterMergeProbeMetrics? CurrentMetrics => ActiveMetrics.Value;

    internal static IDisposable BeginMetricsScope(ChapterMergeProbeMetrics metrics)
    {
        ArgumentNullException.ThrowIfNull(metrics);
        ChapterMergeProbeMetrics? previous = ActiveMetrics.Value;
        ActiveMetrics.Value = metrics;
        return new MetricsScope(previous);
    }

    private sealed class MetricsScope(ChapterMergeProbeMetrics? previous) : IDisposable
    {
        public void Dispose() => ActiveMetrics.Value = previous;
    }

    public static ChapterMergeFileFacts Probe(string? fullPath, string? relativePath = null)
    {
        CurrentMetrics?.RecordFullProbe(fullPath);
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

            CurrentMetrics?.RecordHash(fullPath);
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
        CurrentMetrics?.RecordFullProbe(fullPath);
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

            CurrentMetrics?.RecordHash(fullPath);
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

    /// <summary>
    ///     Cheap planning probe: exists/symlink/regular non-empty file, ZIP directory and page
    ///     entries, and ComicInfo metadata. It deliberately does <b>not</b> hash the archive or
    ///     decompress/validate image page payloads; execution must run the strict
    ///     <see cref="ProbeAsync" /> before journaling or writing.
    /// </summary>
    public static ChapterMergeFileFacts ProbePlanning(string? fullPath, string? relativePath = null)
    {
        CurrentMetrics?.RecordLightProbe(fullPath);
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

            if (info.Length <= 0)
            {
                return new ChapterMergeFileFacts
                {
                    RelativePath = relativePath,
                    FullPath = fullPath,
                    Exists = true,
                    IsValidArchive = false,
                    Problem = "archive is empty",
                };
            }

            return ProbeArchivePlanning(fullPath, relativePath);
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

    public static Task<ChapterMergeFileFacts> ProbePlanningAsync(
        string? fullPath,
        string? relativePath = null,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(ProbePlanning(fullPath, relativePath));
    }

    private static ChapterMergeFileFacts ProbeArchivePlanning(string fullPath, string? relativePath)
    {
        try
        {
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
                IsValidArchive = null,
                PageNames = pageEntries.Select(entry => entry.Name).ToList(),
                PageCount = pageEntries.Count,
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
            CurrentMetrics?.RecordStructuralValidation(fullPath);
            // Every archive the merge planner or writer trusts must pass the same strict structural
            // validation upstream #580 applies to preserved/canonical archives: supported pages must
            // be non-empty, CRC32-valid and structurally framed for their detected content format
            // (the extension only selects which entries are pages), and at least one usable page
            // must exist. A lenient check here would let a merge publish or consume pages upstream
            // validation refuses.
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
