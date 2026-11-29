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
    /// The archive could not be opened or read. This is deliberately distinct from
    /// <see cref="NoUsablePages"/>: an unreadable archive says nothing about its contents, so callers
    /// must not treat it as proof that the chapter is empty.
    /// </summary>
    Unreadable,
}

/// <summary>
/// Structural check for chapter archives at ingest time.
/// </summary>
/// <remarks>
/// A structurally valid ZIP can still be useless as a chapter: a ComicInfo.xml plus a zero-byte
/// page passes every earlier check, becomes a <c>Chapter</c>, and then fails split detection on
/// every retry forever. This validator answers the narrower question "is there at least one image
/// page a reader could actually open?" and nothing more.
/// </remarks>
public static class ChapterArchiveValidator
{
    /// <summary>
    /// Determines whether the archive at <paramref name="archivePath"/> contains at least one usable
    /// image page: an entry with a supported image extension, a non-zero uncompressed length, and
    /// content the magic-byte detector recognises as an image.
    /// </summary>
    /// <param name="archivePath">Path to the archive to inspect.</param>
    /// <returns>
    /// <see cref="ChapterArchiveValidationResult.HasUsablePages"/> when a page qualifies,
    /// <see cref="ChapterArchiveValidationResult.NoUsablePages"/> when the archive read cleanly but
    /// none did, and <see cref="ChapterArchiveValidationResult.Unreadable"/> when the archive could
    /// not be opened or enumerated.
    /// </returns>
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
                    // An entry that cannot be read (encrypted, deflate64, one .NET cannot inflate,
                    // or a CRC/block error) might be a perfectly good page. Record it and keep
                    // looking; a single bad entry must not abort the caller's ingest sweep. The
                    // extension filter runs before the open, so a corrupt ComicInfo.xml or a junk
                    // non-image entry never reaches this point.
                    anyPageUnreadable = true;
                    continue;
                }

                if (usable)
                {
                    return ChapterArchiveValidationResult.HasUsablePages;
                }
            }

            // No page was found usable, but if a supported-extension page could not be read we do not
            // know whether the chapter is empty. Report it as unreadable so the caller fails open,
            // rather than quarantining an archive we never fully read.
            return anyPageUnreadable
                ? ChapterArchiveValidationResult.Unreadable
                : ChapterArchiveValidationResult.NoUsablePages;
        }
        catch (Exception ex)
            when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            // A missing, locked or malformed file is not evidence that the chapter is empty. Report
            // it separately so the caller can decide, rather than rejecting a chapter we never read.
            return ChapterArchiveValidationResult.Unreadable;
        }
    }

    private static bool IsUsablePage(ZipArchiveEntry entry)
    {
        string extension = Path.GetExtension(entry.FullName);
        if (!ImageConstants.IsSupportedImageExtension(extension))
        {
            return false;
        }

        // ComicInfo.xml and other metadata entries are filtered out by the extension check above.
        // A directory entry has a zero length and is filtered here.
        if (entry.Length == 0)
        {
            return false;
        }

        // Fail open on detection gaps. If the extension's format has no magic-byte signature the
        // detector understands, we cannot inspect its content, and silently dropping a good chapter
        // from the user's library is far worse than letting one bad archive through. Such an entry
        // counts as usable on its non-zero length alone. No current supported format hits this
        // branch (JPEG, PNG, WebP, BMP, TIFF and AVIF, including the .jpeg/.tif aliases, are all
        // detectable); it exists so a future format cannot become a false rejection.
        if (!ImageConstants.IsContentDetectableImageExtension(extension))
        {
            return true;
        }

        Span<byte> header = stackalloc byte[16];
        using Stream stream = entry.Open();
        int bytesRead = stream.Read(header);
        return ImageConstants.DetectImageFormatFromHeader(header[..bytesRead]) != null;
    }
}
