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
/// Structural checks for chapter archives. Validation is structural only: it never decodes image
/// data (no NetVips/libvips decode) and performs no semantic pixel validation. It combines a
/// bounded, streamed ZIP central-directory CRC32 check with a recognized image
/// container/framing check and requires at least one supported page. A payload whose container
/// framing is valid and whose ZIP CRC32 matches can still pass when its inner codec data is
/// corrupt.
/// </summary>
/// <remarks>
/// A structurally valid ZIP can still hold no page a reader could open. Non-image entries
/// (for example <c>ComicInfo.xml</c>, <c>upscaler.json</c> or any unsupported extension) are
/// skipped rather than validated. Strict validation
/// (<see cref="TryValidateAllUsablePages(string, out string)"/>) uses the supported image
/// extension only to decide which entries are pages; it selects the format parser by sniffing the
/// decompressed content header, so a page whose content is a different supported format than its
/// extension still validates under the detected format.
/// </remarks>
public static partial class ChapterArchiveValidator
{
    /// <summary>
    /// Lenient, fail-open header screening for ingest-time use: determines whether the archive
    /// at <paramref name="archivePath"/> contains at least one usable image page: an entry with a
    /// supported image extension, a non-zero uncompressed length, and content the magic-byte
    /// detector recognises as an image. It only inspects headers, ignores other pages, does not
    /// check CRC32 or full container framing, skips non-image entries, and reports an unreadable
    /// archive/page as <see cref="ChapterArchiveValidationResult.Unreadable"/> so callers fail
    /// open.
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
    /// Strict positive structural validation for callers that are about to trust an archive as a
    /// preserved or canonical copy. Unlike <see cref="Validate" /> (which is lenient and fails
    /// open), every entry with a supported image extension is treated as a page and must be
    /// non-empty, completely readable within the shared entry/archive size ceilings, pass a
    /// streamed standard IEEE CRC32 check against the central directory, and pass a
    /// format-specific container/framing check (signature, required headers/chunks/boxes and
    /// framing). The parser format is selected by sniffing the decompressed content header
    /// (<c>ImageConstants.DetectImageFormatFromHeader</c>) rather than by the ZIP entry extension,
    /// so valid WebP or PNG content mislabelled as <c>.jpg</c> passes while corrupt content still
    /// fails under its detected format; the extension only decides which entries are pages.
    /// Non-image entries such as <c>ComicInfo.xml</c> and <c>upscaler.json</c> are skipped, and at
    /// least one supported image page must exist. No full image decode or semantic pixel
    /// validation is performed: a payload whose container framing is valid and whose ZIP CRC32
    /// matches can still pass even when its inner codec data is corrupt. Empty/unreadable entries,
    /// truncated streams, CRC32 mismatches, unrecognized magic, malformed framing and oversized
    /// entries fail closed, and cancellation propagates as
    /// <see cref="OperationCanceledException"/> rather than a false result.
    /// </summary>
    /// <param name="archivePath">Path to the archive to inspect.</param>
    /// <param name="failureReason">
    /// Empty on success; otherwise a precise reason naming the offending page entry.</param>
    /// <returns>True only when every supported image entry passed the strict structural check.</returns>
    public static bool TryValidateAllUsablePages(string archivePath, out string failureReason) =>
        TryValidateAllUsablePages(archivePath, CancellationToken.None, out failureReason);

    /// <summary>
    /// Strict positive validation with cancellation. See
    /// <see cref="TryValidateAllUsablePages(string, out string)"/> for the checks; cancellation is
    /// observed before opening, on each entry, and per buffered decompression chunk (not per
    /// byte) and propagates as <see cref="OperationCanceledException"/>.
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
    /// decompressed bytes fetched from the stream per buffered read chunk through
    /// <paramref name="pageValidationProgress"/>, checks cancellation per buffered chunk and
    /// before opening, and enforces both the per-entry and cumulative declared and actual
    /// decompressed byte ceilings. When <paramref name="telemetry"/> is supplied it records the
    /// reader's per-call counters (underlying stream reads, byte/span reads and buffered
    /// consumes) so tests can prove the scan is chunked rather than byte-at-a-time. Format
    /// sniffing reads the first buffered chunk once without consuming it before selecting the
    /// parser.
    /// </summary>
    internal static bool TryValidateAllUsablePages(
        string archivePath,
        CancellationToken cancellationToken,
        long maxEntryBytes,
        long maxArchiveBytes,
        out string failureReason,
        Action<long>? pageValidationProgress = null,
        PageValidationTelemetry? telemetry = null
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
            byte[] readBuffer = new byte[PageReadBufferSize];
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
                if (!ImageConstants.TryGetFormatForExtension(extension, out _))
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
                ImageFormat detectedFormat = default;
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
                        readBuffer,
                        telemetry
                    );

                    // Select the parser from the decompressed content header rather than the ZIP
                    // entry extension: real archives mislabel WebP or PNG pages as .jpg.
                    // TryGetBuffered fills and exposes the leading buffer without consuming it, so
                    // the parser starts at byte 0 and the CRC32 still covers each byte once.
                    if (!reader.TryGetBuffered(out ReadOnlySpan<byte> pageHeader))
                    {
                        throw new NotRecognizedImageHeaderException();
                    }

                    ImageFormat? sniffedFormat = ImageConstants.DetectImageFormatFromHeader(
                        pageHeader
                    );
                    if (sniffedFormat is null)
                    {
                        throw new NotRecognizedImageHeaderException();
                    }

                    detectedFormat = sniffedFormat.Value;
                    ValidateImageStructure(detectedFormat, reader);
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
                        $"page entry '{fullName}' is not a structurally valid {FormatDisplayName(detectedFormat)} image: {ex.Message}";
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
        if (!ImageConstants.IsSupportedImageFileName(entry.FullName))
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
