using System.IO.Compression;
using MangaIngestWithUpscaling.Shared.Constants;

namespace MangaIngestWithUpscaling.Shared.Services.ChapterRecognition;

/// <summary>
/// Outcome of inspecting a chapter archive for usable pages.
/// </summary>
public enum ChapterArchiveValidationResult
{
    /// <summary>At least one entry looks like a real, non-empty image page.</summary>
    HasUsablePages,

    /// <summary>The archive opened and was fully read, but held no usable image page.</summary>
    NoUsablePages,

    /// <summary>
    /// The archive could not be opened or fully read, so its contents are unknown. Distinct from
    /// <see cref="NoUsablePages"/> so callers fail open instead of treating it as empty.
    /// </summary>
    Unreadable,
}

/// <summary>
/// Structural checks for chapter archives. Validation is structural only: it never performs a full
/// image decode (no NetVips/libvips decode), it checks signatures, required structural framing,
/// decompressed length, and the ZIP CRC32 of the decompressed bytes.
/// </summary>
/// <remarks>
/// A structurally valid ZIP can still hold no page a reader could open. Non-image entries
/// (for example <c>ComicInfo.xml</c>, <c>upscaler.json</c> or any unsupported extension) are
/// skipped rather than validated.
/// </remarks>
public static partial class ChapterArchiveValidator
{
    /// <summary>
    /// Lenient, fail-open structural check for ingest-time screening: determines whether the archive
    /// at <paramref name="archivePath"/> contains at least one usable image page: an entry with a
    /// supported image extension, a non-zero uncompressed length, and content the magic-byte detector
    /// recognises as an image. It only inspects headers, ignores other pages, does not check CRC32 or
    /// full structure, skips non-image entries, and reports an unreadable archive/page as
    /// <see cref="ChapterArchiveValidationResult.Unreadable"/> so callers fail open.
    /// </summary>
    /// <param name="archivePath">Path to the archive to inspect.</param>
    public static ChapterArchiveValidationResult Validate(string archivePath)
    {
        try
        {
            using ZipArchive archive = ZipFile.OpenRead(archivePath);
            bool anyPageUnreadable = false;
            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                bool usable;
                try
                {
                    usable = IsUsablePage(entry);
                }
                catch (Exception)
                {
                    // A page we cannot read might still be a good page, so remember it. The extension
                    // filter runs before the open, so non-image entries never reach here.
                    anyPageUnreadable = true;
                    continue;
                }

                if (usable)
                {
                    return ChapterArchiveValidationResult.HasUsablePages;
                }
            }

            // An unreadable page leaves the archive's contents unknown; do not claim it is empty.
            return anyPageUnreadable
                ? ChapterArchiveValidationResult.Unreadable
                : ChapterArchiveValidationResult.NoUsablePages;
        }
        catch (Exception ex)
            when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            // A missing, locked or malformed file says nothing about its contents.
            return ChapterArchiveValidationResult.Unreadable;
        }
    }

    /// <summary>
    /// Strict positive validation for callers that are about to trust an archive as a preserved or
    /// canonical copy. Unlike <see cref="Validate" /> (which is lenient and fails open), every entry
    /// with a supported image extension must be non-empty, completely readable within the shared
    /// entry/archive size ceilings, pass a streamed standard IEEE CRC32 check against the central
    /// directory, and pass a format-specific structural check for the extension's
    /// <see cref="ImageFormat"/> (signature, required headers/chunks/boxes and framing). Non-image
    /// entries such as <c>ComicInfo.xml</c> and <c>upscaler.json</c> are skipped, and at least one
    /// supported image page must exist. No full image decode is performed; validation is structural
    /// and CRC32 only. Any empty/truncated/corrupt/unrecognised/missing-header/oversized page fails
    /// closed, and cancellation propagates as <see cref="OperationCanceledException"/> rather than a
    /// false result.
    /// </summary>
    /// <param name="archivePath">Path to the archive to inspect.</param>
    /// <param name="failureReason">
    /// Empty on success; otherwise a precise reason naming the offending page entry.</param>
    /// <returns>True only when every supported image entry passed the strict payload check.</returns>
    public static bool TryValidateAllUsablePages(string archivePath, out string failureReason) =>
        TryValidateAllUsablePages(archivePath, CancellationToken.None, out failureReason);

    /// <summary>
    /// Strict positive validation with cancellation. See
    /// <see cref="TryValidateAllUsablePages(string, out string)"/> for the checks; cancellation is
    /// observed before opening and on every decompressed read chunk and propagates as
    /// <see cref="OperationCanceledException"/>.
    /// </summary>
    public static bool TryValidateAllUsablePages(
        string archivePath,
        CancellationToken cancellationToken,
        out string failureReason
    ) =>
        TryValidateAllUsablePages(
            archivePath,
            cancellationToken,
            ArchiveSizeLimits.MaxEntryBytes,
            ArchiveSizeLimits.DefaultMaxArchiveBytes,
            out failureReason
        );

    /// <summary>
    /// Internal entry point used by tests to exercise small size ceilings and progress-driven
    /// cancellation without large allocations. Validates limits before reading, reports cumulative
    /// decompressed bytes read per chunk through <paramref name="pageValidationProgress"/>, checks
    /// cancellation on every read iteration, and enforces both the per-entry and cumulative declared
    /// and actual decompressed byte ceilings.
    /// </summary>
    internal static bool TryValidateAllUsablePages(
        string archivePath,
        CancellationToken cancellationToken,
        long maxEntryBytes,
        long maxArchiveBytes,
        out string failureReason,
        Action<long>? pageValidationProgress = null
    )
    {
        if (maxEntryBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxEntryBytes),
                "maxEntryBytes must be greater than zero"
            );
        }

        if (maxArchiveBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxArchiveBytes),
                "maxArchiveBytes must be greater than zero"
            );
        }

        cancellationToken.ThrowIfCancellationRequested();
        failureReason = string.Empty;
        try
        {
            using ZipArchive archive = ZipFile.OpenRead(archivePath);
            byte[] scratch = new byte[PageReadBufferSize];
            int pageCount = 0;
            long archiveBytes = 0;
            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string fullName = entry.FullName;
                string normalized = fullName.Replace('\\', '/');
                if (normalized.EndsWith('/') || string.IsNullOrEmpty(entry.Name))
                {
                    continue;
                }

                string extension = Path.GetExtension(normalized);
                if (!ImageConstants.IsSupportedImageExtension(extension))
                {
                    continue;
                }

                pageCount++;
                if (!ImageConstants.TryGetFormatForExtension(extension, out ImageFormat format))
                {
                    failureReason =
                        $"page entry '{fullName}' has no supported image format mapping";
                    return false;
                }

                if (entry.Length == 0)
                {
                    failureReason = $"page entry '{fullName}' is empty";
                    return false;
                }

                if (entry.Length > maxEntryBytes)
                {
                    failureReason =
                        $"page entry '{fullName}' exceeds the maximum allowed entry size of {maxEntryBytes} bytes";
                    return false;
                }

                if (entry.Length > maxArchiveBytes - archiveBytes)
                {
                    failureReason =
                        $"archive decompressed size would exceed the maximum allowed total of {maxArchiveBytes} bytes";
                    return false;
                }

                long archiveBytesBeforeEntry = archiveBytes;
                try
                {
                    uint expectedCrc = entry.Crc32;
                    using Stream stream = entry.Open();
                    var reader = new PageEntryReader(
                        stream,
                        fullName,
                        entry.Length,
                        maxEntryBytes,
                        maxArchiveBytes,
                        archiveBytesBeforeEntry,
                        cancellationToken,
                        pageValidationProgress,
                        scratch
                    );
                    ValidateImageStructure(format, reader);
                    reader.DrainRemaining();
                    if (reader.TotalRead != entry.Length)
                    {
                        failureReason = $"page entry '{fullName}' could not be read completely";
                        return false;
                    }

                    if (reader.ComputeCrc() != expectedCrc)
                    {
                        failureReason = $"page entry '{fullName}' failed its CRC32 integrity check";
                        return false;
                    }

                    archiveBytes = archiveBytesBeforeEntry + reader.TotalRead;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (NotRecognizedImageHeaderException)
                {
                    failureReason =
                        $"page entry '{fullName}' does not have a recognized image header";
                    return false;
                }
                catch (ImageStructureException ex)
                {
                    failureReason =
                        $"page entry '{fullName}' is not a structurally valid {FormatDisplayName(format)} image: {ex.Message}";
                    return false;
                }
                catch (EntryReadException)
                {
                    failureReason = $"page entry '{fullName}' could not be read completely";
                    return false;
                }
                catch (PageFailureException ex)
                {
                    failureReason = ex.Message;
                    return false;
                }
                catch (Exception ex)
                    when (ex
                            is IOException
                                or InvalidDataException
                                or UnauthorizedAccessException
                                or NotSupportedException
                    )
                {
                    failureReason = $"page entry '{fullName}' could not be read completely";
                    return false;
                }
            }

            if (pageCount == 0)
            {
                failureReason = "archive contains no supported image pages";
                return false;
            }

            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
            when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            failureReason =
                $"the archive could not be opened or read ({ex.GetType().Name}: {ex.Message})";
            return false;
        }
    }

    private static bool IsUsablePage(ZipArchiveEntry entry)
    {
        string extension = Path.GetExtension(entry.FullName);
        if (!ImageConstants.IsSupportedImageExtension(extension))
        {
            return false;
        }

        if (entry.Length == 0)
        {
            return false;
        }

        // Fail open for a format the detector cannot recognise: dropping a good chapter is worse than
        // letting a bad archive through, so a non-zero entry of such a format counts as usable.
        if (!ImageConstants.TryGetFormatForExtension(extension, out _))
        {
            return true;
        }

        using Stream stream = entry.Open();
        return ImageConstants.DetectImageFormatFromStream(stream) != null;
    }
}
