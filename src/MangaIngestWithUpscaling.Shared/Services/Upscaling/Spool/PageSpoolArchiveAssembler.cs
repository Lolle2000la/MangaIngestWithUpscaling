using System.IO.Compression;
using MangaIngestWithUpscaling.Shared.Constants;

namespace MangaIngestWithUpscaling.Shared.Services.Upscaling.Spool;

/// <summary>
///     Assembles the final CBZ from a source archive plus spooled pages, mirroring the server's
///     page-streaming assembly and the local whole-CBZ writer's ordering: non-image entries first in
///     source order, then the pages in descriptor index order under their output names. Both the
///     streamed and the local path must produce the same archive, so the entry order, the duplicate
///     handling and the bounded copies match <c>PageStreamSpool.AssembleCore</c> entry for entry.
/// </summary>
public static class PageSpoolArchiveAssembler
{
    /// <summary>
    ///     Writes the assembled CBZ to <paramref name="destinationPath"/>. Throws
    ///     <see cref="PageStreamRestartException"/> with <c>resetSpool</c> when the source archive no
    ///     longer matches the descriptor set (the chapter must restart from scratch), and
    ///     <see cref="PageStreamRestartException"/> without a reset when a spooled page file is
    ///     missing (the page can simply be re-fetched). Duplicate output names fail loudly.
    /// </summary>
    /// <param name="sourcePath">The source CBZ being upscaled.</param>
    /// <param name="pages">The resolved page descriptors.</param>
    /// <param name="pagePathResolver">Maps a page index to its spooled page file.</param>
    /// <param name="destinationPath">The CBZ to write.</param>
    /// <param name="maxEntryBytes">Per-entry decompressed ceiling.</param>
    /// <param name="maxArchiveBytes">Total decompressed ceiling for the output archive.</param>
    /// <param name="precomputedPageBytes">
    ///     Bytes already accounted for the spooled pages (the spool's committed total), so the
    ///     pass-through entries are bounded against the same single archive ceiling.
    /// </param>
    public static void Assemble(
        string sourcePath,
        IReadOnlyList<PageSpoolPageDescriptor> pages,
        Func<int, string> pagePathResolver,
        string destinationPath,
        long maxEntryBytes,
        long maxArchiveBytes,
        long precomputedPageBytes = 0
    )
    {
        var bySource = new Dictionary<string, PageSpoolPageDescriptor>(StringComparer.Ordinal);
        foreach (PageSpoolPageDescriptor page in pages)
        {
            bySource.TryAdd(page.SourceName, page);
        }

        string? destinationDirectory = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(destinationDirectory))
        {
            Directory.CreateDirectory(destinationDirectory);
        }

        using ZipArchive source = ZipFile.OpenRead(sourcePath);

        // Guard against a source archive that changed since the descriptors were resolved (e.g. an
        // equal-size/mtime edit): assembling a different image set would silently mix stale spooled
        // bytes with new un-upscaled pages.
        var archiveImages = new HashSet<string>(StringComparer.Ordinal);
        foreach (ZipArchiveEntry entry in source.Entries)
        {
            if (
                !string.IsNullOrEmpty(entry.Name)
                && ImageConstants.IsSupportedImageExtension(Path.GetExtension(entry.FullName))
                && ArchiveEntryNameGuard.IsSafeEntryName(entry.FullName)
            )
            {
                archiveImages.Add(entry.FullName);
            }
        }

        if (!archiveImages.SetEquals(bySource.Keys))
        {
            throw new PageStreamRestartException(
                "The source archive no longer matches the resolved pages; restart the chapter.",
                resetSpool: true
            );
        }

        using ZipArchive output = ZipFile.Open(destinationPath, ZipArchiveMode.Create);

        // A malformed archive can repeat an entry name; the first occurrence wins, matching the
        // descriptor builder, so a duplicate is skipped here instead of colliding.
        var handledSources = new HashSet<string>(StringComparer.Ordinal);
        var written = new HashSet<string>(StringComparer.Ordinal);

        // Decompressed bytes already written: the spooled pages' committed total plus the
        // pass-through entries copied below. Counting both against one ceiling matches the local
        // whole-CBZ path, which bounds the archive it writes as a single total.
        long archiveBytes = precomputedPageBytes;

        // Non-page entries first (ComicInfo.xml and friends) in the source's own order, then the
        // pages in index order — exactly what the whole-CBZ writer does, because the two paths must
        // agree on the archive they produce.
        foreach (ZipArchiveEntry entry in source.Entries)
        {
            // Skip directory entries (zip stores them with an empty name).
            if (string.IsNullOrEmpty(entry.Name))
            {
                continue;
            }

            if (!handledSources.Add(entry.FullName))
            {
                continue;
            }

            // A page; it is written below, in index order.
            if (bySource.ContainsKey(entry.FullName))
            {
                continue;
            }

            // Do not propagate a parent-traversing name into the output archive.
            if (!ArchiveEntryNameGuard.IsSafeEntryName(entry.FullName))
            {
                continue;
            }

            ZipArchiveEntry outputEntry = output.CreateEntry(entry.FullName);
            using Stream input = entry.Open();
            using Stream target = outputEntry.Open();
            // Bounded per entry and per archive: a crafted non-image entry must not fill the disk or
            // blow up memory while the archive is assembled.
            archiveBytes += ArchiveEntryCopier.CopyWithLimits(
                input,
                target,
                maxEntryBytes,
                maxArchiveBytes,
                archiveBytes,
                entry.FullName
            );
        }

        // Iterate the deduplicated source map, as the server's assembler does: a malformed
        // descriptor list repeating a source name writes that page once, not twice.
        foreach (PageSpoolPageDescriptor page in bySource.Values.OrderBy(page => page.Index))
        {
            // A page whose source name could escape the archive is not carried into the output; the
            // pass-through loop above applies the same guard.
            if (!ArchiveEntryNameGuard.IsSafeEntryName(page.SourceName))
            {
                continue;
            }

            string pagePath = pagePathResolver(page.Index);
            if (!File.Exists(pagePath))
            {
                throw new PageStreamRestartException($"Spooled page {page.Index} is missing.");
            }

            // The descriptor builder disambiguates distinct sources, so this only fires if that
            // invariant is ever broken; fail loudly rather than silently dropping a page.
            if (!written.Add(page.OutputName))
            {
                throw new InvalidOperationException(
                    $"Two pages resolve to the same output name '{page.OutputName}'."
                );
            }

            ZipArchiveEntry outputEntry = output.CreateEntry(page.OutputName);
            using Stream input = File.OpenRead(pagePath);
            using Stream target = outputEntry.Open();
            archiveBytes += ArchiveEntryCopier.CopyWithLimits(
                input,
                target,
                maxEntryBytes,
                maxArchiveBytes,
                archiveBytes,
                page.OutputName
            );
        }
    }
}
