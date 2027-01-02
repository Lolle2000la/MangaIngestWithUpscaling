using System.IO.Compression;
using MangaIngestWithUpscaling.Shared.Constants;

namespace MangaIngestWithUpscaling.Services.ImageFiltering;

/// <summary>
/// Locates and reads a page entry inside a chapter CBZ archive. Shared by the filter-creation
/// original-page resolution and the hash backfill verification so both use the same
/// exact-name-then-filename-stem lookup.
/// </summary>
internal static class FilterArchiveEntries
{
    public static string NormalizeEntryName(string name) => name.Replace('\\', '/');

    /// <summary>
    /// Finds <paramref name="requestedEntryName" /> in <paramref name="archive" />: first by exact
    /// (normalized) entry name, then case-insensitively, then by filename stem ignoring the
    /// extension (for example original <c>002.jpg</c> matching upscaled <c>002.avif</c>). A stem
    /// match only considers supported image entries; multiple candidates are logged and resolved
    /// deterministically by ordinal full name.
    /// </summary>
    public static ZipArchiveEntry? FindPageEntry(
        ZipArchive archive,
        string? requestedEntryName,
        ILogger? logger = null
    )
    {
        if (string.IsNullOrWhiteSpace(requestedEntryName))
        {
            return null;
        }

        string normalizedRequested = NormalizeEntryName(requestedEntryName.Trim());

        ZipArchiveEntry? exact = archive.Entries.FirstOrDefault(e =>
            !string.IsNullOrEmpty(e.Name)
            && string.Equals(
                NormalizeEntryName(e.FullName),
                normalizedRequested,
                StringComparison.Ordinal
            )
        );
        if (exact is not null)
        {
            return exact;
        }

        ZipArchiveEntry? caseInsensitive = archive.Entries.FirstOrDefault(e =>
            !string.IsNullOrEmpty(e.Name)
            && string.Equals(
                NormalizeEntryName(e.FullName),
                normalizedRequested,
                StringComparison.OrdinalIgnoreCase
            )
        );
        if (caseInsensitive is not null)
        {
            return caseInsensitive;
        }

        string requestedStem = Path.GetFileNameWithoutExtension(
            Path.GetFileName(normalizedRequested)
        );
        if (string.IsNullOrEmpty(requestedStem))
        {
            return null;
        }

        List<ZipArchiveEntry> candidates = archive
            .Entries.Where(e => !string.IsNullOrEmpty(e.Name))
            .Where(e =>
                ImageConstants.IsSupportedImageExtension(
                    Path.GetExtension(NormalizeEntryName(e.FullName))
                )
            )
            .Where(e =>
                string.Equals(
                    Path.GetFileNameWithoutExtension(
                        Path.GetFileName(NormalizeEntryName(e.FullName))
                    ),
                    requestedStem,
                    StringComparison.OrdinalIgnoreCase
                )
            )
            .OrderBy(e => NormalizeEntryName(e.FullName), StringComparer.Ordinal)
            .ToList();
        if (candidates.Count == 0)
        {
            return null;
        }

        if (candidates.Count > 1)
        {
            logger?.LogWarning(
                "Multiple CBZ entries share the page stem '{Stem}' for requested entry '{RequestedEntryName}': {Candidates}. Using '{Chosen}'.",
                requestedStem,
                requestedEntryName,
                string.Join(", ", candidates.Select(e => e.FullName)),
                candidates[0].FullName
            );
        }

        return candidates[0];
    }

    public static async Task<byte[]> ReadEntryBytesAsync(
        ZipArchiveEntry entry,
        CancellationToken cancellationToken
    )
    {
        await using Stream stream = await entry.OpenAsync(cancellationToken);
        using var memoryStream = new MemoryStream();
        await stream.CopyToAsync(memoryStream, cancellationToken);
        return memoryStream.ToArray();
    }
}
