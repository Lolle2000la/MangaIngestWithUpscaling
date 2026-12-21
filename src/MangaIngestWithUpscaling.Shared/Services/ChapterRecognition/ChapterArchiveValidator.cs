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

        Span<byte> header = stackalloc byte[16];
        using Stream stream = entry.Open();
        int bytesRead = stream.Read(header);
        return ImageConstants.DetectImageFormatFromHeader(header[..bytesRead]) != null;
    }
}
