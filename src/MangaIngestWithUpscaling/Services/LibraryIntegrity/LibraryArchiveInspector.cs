using System.Collections.Concurrent;
using System.IO.Compression;
using System.Threading;
using System.Xml.Linq;
using MangaIngestWithUpscaling.Shared.Constants;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;

namespace MangaIngestWithUpscaling.Services.LibraryIntegrity;

/// <summary>
/// The state of the <c>ComicInfo.xml</c> source of an inspected archive, mirroring what
/// <see cref="IMetadataHandlingService.ReadComicInfoAsync" /> reports: a legitimately absent entry
/// (empty metadata, not a failure) versus a corrupt source (an exception the caller must surface).
/// </summary>
public enum ArchiveComicInfoStatus
{
    /// <summary>The archive was read and carries no <c>ComicInfo.xml</c> entry.</summary>
    Absent,

    /// <summary>A <c>ComicInfo.xml</c> entry was read and parsed.</summary>
    Present,

    /// <summary>Reading or parsing the <c>ComicInfo.xml</c> source failed.</summary>
    Corrupt,
}

/// <summary>
/// Everything a single archive open can answer for the integrity read-only paths: the normalized
/// page entry names (the same projection
/// <see cref="IMetadataHandlingService.PagesEqualAsync" /> compares), the ComicInfo read status and
/// metadata, and — when image formats were sniffed — whether any supported image entry carries a
/// non-canonical extension (the <c>ArchiveRequiresImageExtensionFix</c> preflight answer).
/// </summary>
public sealed class ArchiveInspection
{
    /// <summary>
    /// True when the archive existed and opened as a zip. When false every other fact is
    /// unspecified and callers must fall back to their previous per-service reads.
    /// </summary>
    public required bool Opened { get; init; }

    /// <summary>
    /// Page entry names (file name without extension) of supported image entries, ordered exactly
    /// like the page lists <see cref="IMetadataHandlingService.PagesEqualAsync" /> compares.
    /// </summary>
    public IReadOnlyList<string> PageNames { get; init; } = [];

    /// <summary>ComicInfo read status; <see cref="ArchiveComicInfoStatus.Absent" /> when opened.</summary>
    public ArchiveComicInfoStatus ComicInfoStatus { get; init; }

    /// <summary>
    /// The parsed metadata, or empty metadata when the archive legitimately carries no
    /// <c>ComicInfo.xml</c>. Null when the status is <see cref="ArchiveComicInfoStatus.Corrupt" />.
    /// </summary>
    public ExtractedMetadata? Metadata { get; init; }

    /// <summary>
    /// The exception that made the ComicInfo source corrupt, when there was one, so callers can
    /// log it exactly like the metadata reader's exception.
    /// </summary>
    public Exception? ComicInfoException { get; init; }

    /// <summary>
    /// Whether a supported image entry's extension disagrees with its detected format, matching
    /// <c>ArchiveRequiresImageExtensionFix</c>. Only meaningful when <see cref="ImageFormatsSniffed" />.
    /// </summary>
    public bool RequiresImageExtensionFix { get; init; }

    /// <summary>True when image format sniffing ran during this inspection.</summary>
    public bool ImageFormatsSniffed { get; init; }
}

/// <summary>
/// Opens a chapter archive at most once per inspection and answers, from that single open, the
/// questions the healthy integrity paths used to ask through several separate opens (extension
/// preflight, page-set comparison, ComicInfo read). The per-entry semantics mirror
/// <see cref="MetadataHandlingService" /> and the <c>ArchiveRequiresImageExtensionFix</c>
/// preflight exactly; anything the inspection cannot answer (archive missing, not a zip) is
/// reported through <see cref="ArchiveInspection.Opened" /> so callers keep their previous
/// fallback reads instead of changing behaviour for unreadable files. A corrupt image entry
/// stream during extension sniffing answers the old preflight's catch-all "requires fix"
/// result instead of escaping the inspection.
/// </summary>
public sealed class LibraryArchiveInspector
{
    private static readonly ExtractedMetadata EmptyMetadata = new(
        string.Empty,
        string.Empty,
        string.Empty
    );

    private static readonly ConcurrentDictionary<string, int> NoTrackedOpens = new(
        StringComparer.Ordinal
    );

    private int _archiveOpenCount;
    private readonly ConcurrentDictionary<string, int>? _archiveOpensByPath;

    public LibraryArchiveInspector() { }

    /// <summary>
    ///     Test seam: opts into per-path open tracking. Production scans use the parameterless
    ///     constructor so a healthy scan pays no per-archive path dictionary entry and no
    ///     full-path normalization beyond the open counter itself.
    /// </summary>
    internal LibraryArchiveInspector(bool trackArchiveOpensByPath)
    {
        if (trackArchiveOpensByPath)
        {
            _archiveOpensByPath = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        }
    }

    /// <summary>
    /// Number of archive opens attempted through this inspector. Tests use it to pin that a
    /// healthy scan opens each archive at most once per phase; production code ignores it.
    /// </summary>
    public int ArchiveOpenCount => Volatile.Read(ref _archiveOpenCount);

    /// <summary>
    /// Archive open attempts keyed by full path, for tests that pin the per-archive open budget
    /// of a healthy scan. Empty unless the inspector was constructed with open tracking.
    /// </summary>
    internal IReadOnlyDictionary<string, int> ArchiveOpensByPath =>
        _archiveOpensByPath ?? NoTrackedOpens;

    /// <summary>
    /// Inspects one archive path. <paramref name="sniffImageFormats" /> enables the per-entry
    /// format detection needed for the extension-mismatch preflight; skip it when the caller does
    /// not need that answer so healthy scans do not pay for entry reads they will not use.
    /// </summary>
    public async Task<ArchiveInspection> InspectAsync(
        string? path,
        bool sniffImageFormats,
        CancellationToken cancellationToken
    )
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
        {
            return new ArchiveInspection { Opened = false };
        }

        if (!MetadataHandlingService.IsArchivePath(path))
        {
            // The metadata reader never opens a non-archive path (it reports absent metadata
            // instead); answer the same way so callers fall back instead of diverging.
            return new ArchiveInspection { Opened = false };
        }

        ZipArchive archive;
        try
        {
            Interlocked.Increment(ref _archiveOpenCount);
            if (_archiveOpensByPath is not null)
            {
                _archiveOpensByPath.AddOrUpdate(Path.GetFullPath(path), 1, (_, count) => count + 1);
            }
            archive = await ZipFile.OpenReadAsync(path);
        }
        catch (Exception)
        {
            // Missing/unreadable/non-archive: the caller falls back to its previous reads, which
            // keep their own failure logging and handling.
            return new ArchiveInspection { Opened = false };
        }

        await using (archive)
        {
            cancellationToken.ThrowIfCancellationRequested();

            List<string> pageNames = [];
            bool requiresExtensionFix = false;
            bool sniffed = false;
            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                // Page classification goes through the shared metadata-service predicate so the
                // integrity page-set answer and the metadata readers' page lists cannot drift.
                if (!MetadataHandlingService.IsChapterPageEntry(entry))
                {
                    continue;
                }

                string currentExtension = Path.GetExtension(entry.FullName);

                pageNames.Add(Path.GetFileNameWithoutExtension(entry.FullName));

                if (!sniffImageFormats)
                {
                    continue;
                }

                sniffed = true;
                try
                {
                    // Read the bounded full ftyp box for AVIF so a compatible brand beyond the old
                    // 64-byte sniffing window is detected consistently.
                    using Stream entryStream = entry.Open();
                    if (
                        ImageConstants.DetectImageFormatFromStream(entryStream)
                        is ImageFormat detected
                    )
                    {
                        string detectedExtension = ImageConstants.ToExtension(detected);
                        if (
                            !currentExtension.Equals(
                                detectedExtension,
                                StringComparison.OrdinalIgnoreCase
                            )
                        )
                        {
                            requiresExtensionFix = true;
                        }
                    }
                }
                catch (Exception)
                {
                    // A corrupt or unreadable entry stream cannot be sniffed. Mirror the old
                    // ArchiveRequiresImageExtensionFix preflight, which caught every exception and
                    // answered "requires fix", so the guarded fix path keeps its previous failure
                    // handling instead of the exception escaping InspectAsync; keep scanning the
                    // remaining entries so page names and ComicInfo are still answered from this
                    // open.
                    requiresExtensionFix = true;
                }
            }

            (
                ArchiveComicInfoStatus comicInfoStatus,
                ExtractedMetadata? metadata,
                Exception? comicInfoException
            ) = ReadComicInfo(archive);

            return new ArchiveInspection
            {
                Opened = true,
                // Same ordering as the page lists PagesEqualAsync compares.
                PageNames = pageNames.OrderBy(name => name).ToList(),
                ComicInfoStatus = comicInfoStatus,
                Metadata = metadata,
                ComicInfoException = comicInfoException,
                RequiresImageExtensionFix = requiresExtensionFix,
                ImageFormatsSniffed = sniffed,
            };
        }
    }

    private static (
        ArchiveComicInfoStatus Status,
        ExtractedMetadata? Metadata,
        Exception? Exception
    ) ReadComicInfo(ZipArchive archive)
    {
        ZipArchiveEntry? comicInfoEntry = archive.GetEntry("ComicInfo.xml");
        if (comicInfoEntry is null)
        {
            // A readable archive without ComicInfo.xml is legitimately absent, not a failure.
            return (ArchiveComicInfoStatus.Absent, EmptyMetadata, null);
        }

        try
        {
            using Stream stream = comicInfoEntry.Open();
            XDocument document = XDocument.Load(stream);
            // ComicInfo parsing goes through the shared metadata-service rule so the integrity
            // metadata answer and the metadata readers' parse cannot drift.
            return (
                ArchiveComicInfoStatus.Present,
                MetadataHandlingService.ReadComicInfoMetadata(document),
                null
            );
        }
        catch (Exception ex)
        {
            return (ArchiveComicInfoStatus.Corrupt, null, ex);
        }
    }
}

/// <summary>
/// Per-chapter holder so one original-archive inspection can be shared between the
/// original-integrity and upscaled-validity phases instead of reopening the archive. A fresh
/// instance is scoped to a single chapter check; it is never stored on the checker (parallel
/// chapter workers share the checker instance) and never outlives the chapter.
/// </summary>
internal sealed class ChapterArchiveInspectionSlot
{
    /// <summary>The original archive's inspection, when the original phase opened it.</summary>
    public ArchiveInspection? Original { get; set; }
}
