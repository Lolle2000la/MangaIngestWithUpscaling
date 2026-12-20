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
/// Structural check for chapter archives at ingest time.
/// </summary>
/// <remarks>
/// A structurally valid ZIP can still hold no page a reader could open.
/// </remarks>
public static class ChapterArchiveValidator
{
    /// <summary>
    /// Determines whether the archive at <paramref name="archivePath"/> contains at least one usable
    /// image page: an entry with a supported image extension, a non-zero uncompressed length, and
    /// content the magic-byte detector recognises as an image.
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
    /// canonical copy. Unlike <see cref="Validate" /> (which fails open and only needs one usable
    /// page), this requires every supported image entry to be a non-empty, completely readable
    /// payload with a recognized image header and at least one image entry to exist. Any
    /// unreadable/truncated/corrupt/unsupported/missing-header page fails closed.
    /// </summary>
    /// <param name="archivePath">Path to the archive to inspect.</param>
    /// <param name="failureReason">
    /// Empty on success; otherwise a precise reason naming the offending page entry.</param>
    /// <returns>True only when every supported image entry passed the strict payload check.</returns>
    public static bool TryValidateAllUsablePages(string archivePath, out string failureReason)
    {
        failureReason = string.Empty;
        try
        {
            using ZipArchive archive = ZipFile.OpenRead(archivePath);
            byte[] drainBuffer = new byte[81920];
            int pageCount = 0;
            foreach (ZipArchiveEntry entry in archive.Entries)
            {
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

                // Capture enough of the header to cover the ISO-BMFF ftyp major brand, minor
                // version and compatible brands (AVIF compatible brands start at offset 16).
                byte[] header = new byte[64];
                int headerLength = 0;
                long totalRead = 0;
                try
                {
                    using Stream stream = entry.Open();
                    while (headerLength < header.Length)
                    {
                        int read = stream.Read(header, headerLength, header.Length - headerLength);
                        if (read <= 0)
                        {
                            break;
                        }

                        headerLength += read;
                    }

                    totalRead = headerLength;
                    while (true)
                    {
                        int read = stream.Read(drainBuffer, 0, drainBuffer.Length);
                        if (read <= 0)
                        {
                            break;
                        }

                        totalRead += read;
                    }
                }
                catch (Exception)
                {
                    failureReason = $"page entry '{fullName}' could not be read completely";
                    return false;
                }

                if (totalRead != entry.Length)
                {
                    failureReason = $"page entry '{fullName}' could not be read completely";
                    return false;
                }

                if (
                    ImageConstants.DetectImageFormatFromHeader(header.AsSpan(0, headerLength))
                    is null
                )
                {
                    failureReason =
                        $"page entry '{fullName}' does not have a recognized image header";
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
        catch (Exception ex)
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

        Span<byte> header = stackalloc byte[64];
        using Stream stream = entry.Open();
        int headerLength = 0;
        while (headerLength < header.Length)
        {
            int read = stream.Read(header[headerLength..]);
            if (read <= 0)
            {
                break;
            }

            headerLength += read;
        }

        return ImageConstants.DetectImageFormatFromHeader(header[..headerLength]) != null;
    }
}
