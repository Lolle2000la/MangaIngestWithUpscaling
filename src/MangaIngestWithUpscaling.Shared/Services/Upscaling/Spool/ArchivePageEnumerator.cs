using System.IO.Compression;
using MangaIngestWithUpscaling.Shared.Constants;

namespace MangaIngestWithUpscaling.Shared.Services.Upscaling.Spool;

/// <summary>
/// The one archive page selection and output naming rules shared by the server's streamed manifest
/// builders and the local whole-CBZ engine, so page indices, order and names cannot drift between
/// the two paths.
/// </summary>
public static class ArchivePageEnumerator
{
    /// <summary>
    /// Returns the supported, safe, unique image entries of <paramref name="archive"/> in natural
    /// name order. Directory entries, unsupported extensions and repeated entry names are skipped
    /// (the first occurrence of a repeated name wins); unsafe names are passed to
    /// <paramref name="onUnsafeEntry"/> when supplied and skipped.
    /// </summary>
    public static List<ZipArchiveEntry> SelectOrderedImageEntries(
        ZipArchive archive,
        Action<string>? onUnsafeEntry = null
    )
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var eligible = new List<ZipArchiveEntry>();
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name))
            {
                continue;
            }

            // Reject names that could escape the output archive on extraction.
            if (!ArchiveEntryNameGuard.IsSafeEntryName(entry.FullName))
            {
                onUnsafeEntry?.Invoke(entry.FullName);
                continue;
            }

            if (!ImageConstants.IsSupportedImageExtension(Path.GetExtension(entry.FullName)))
            {
                continue;
            }

            if (!seen.Add(entry.FullName))
            {
                continue;
            }

            eligible.Add(entry);
        }

        // Natural order, not ordinal: page sequence is content-critical and an ordinal comparison
        // would place "10" before "2".
        return eligible.OrderBy(e => e.FullName, NaturalEntryNameComparer.Instance).ToList();
    }

    /// <summary>
    /// Replaces an archive entry's extension while preserving its folder prefix, e.g.
    /// "ch/005.jpg" with "webp" becomes "ch/005.webp". The extension may be given with or without a
    /// leading dot; an entry without an extension gets one appended.
    /// </summary>
    public static string ReplaceExtension(string entryName, string extension)
    {
        string normalized = extension.StartsWith('.') ? extension : "." + extension;
        string current = Path.GetExtension(entryName);
        return current.Length == 0
            ? entryName + normalized
            : entryName[..^current.Length] + normalized;
    }

    /// <summary>
    /// Adds <paramref name="outputName"/> to <paramref name="usedOutputNames"/> and returns it, or
    /// disambiguates colliding names as <c>stem_1.ext</c>, <c>stem_2.ext</c>, … while preserving the
    /// folder prefix.
    /// </summary>
    public static string UniqueOutputName(string outputName, HashSet<string> usedOutputNames)
    {
        if (usedOutputNames.Add(outputName))
        {
            return outputName;
        }

        string suffix = Path.GetExtension(outputName);
        string stem = outputName[..^suffix.Length];
        int n = 1;
        string candidate;
        do
        {
            candidate = $"{stem}_{n++}{suffix}";
        } while (!usedOutputNames.Add(candidate));
        return candidate;
    }
}
