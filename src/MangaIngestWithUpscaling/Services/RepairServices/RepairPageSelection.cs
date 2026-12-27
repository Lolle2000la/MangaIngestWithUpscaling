using System.IO.Compression;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;

namespace MangaIngestWithUpscaling.Services.RepairServices;

/// <summary>
///     The effective page difference of a legacy colour-route repair plus the forced source stems
///     the repair applies, or the reason the forced pages cannot be resolved against the archive
///     pair. <see cref="FailureReason" /> being set means the caller must fail the repair without
///     acting on the pages.
/// </summary>
/// <param name="Differences">
///     The effective difference: on success the original missing pages followed by the distinct
///     forced source stems (ordinal order, duplicates dropped), with extra pages and the read
///     flags carried over; on failure the original instance, unmodified.
/// </param>
/// <param name="ForcedStems">
///     The distinct forced source stems (filename without extension of each forced source entry)
///     in ordinal order. Empty whenever no forced stem was applied, including every failure.
/// </param>
/// <param name="FailureReason">
///     Why the forced pages could not be resolved (a nested or duplicated page entry, an absent,
///     empty or stem-mismatched forced entry name), or null on success.
/// </param>
public sealed record RepairPageSelectionResult(
    PageDifferenceResult Differences,
    IReadOnlyList<string> ForcedStems,
    string? FailureReason
);

/// <summary>
///     Resolves the forced pages of a legacy colour-route repair against the chapter's archive
///     pair: every forced source entry must exist in the source archive, every forced output
///     entry must exist in the upscaled archive or share its stem with one of its entries (the
///     differently spelled or cased output — e.g. a legacy <c>001.jpeg</c> or <c>001.JPG</c> when
///     the repair writes <c>001.jpg</c> — a forced re-upscale replaces), the archives must
///     describe their pages unambiguously (no nested entry paths, no duplicated stems), and a
///     forced page's source and output stems must name the same page. The forced pages never
///     modify the archives — they only redirect the existing repair difference, so a page that
///     both archives already hold can still be re-upscaled on demand.
/// </summary>
public static class RepairPageSelection
{
    /// <summary>
    ///     Resolves <paramref name="forcedPages" /> against the source and upscaled archives.
    ///     Null/empty forced pages return the original <paramref name="differences" /> instance
    ///     (same reference) without opening any archive. When the archives hold entries the
    ///     forced pages cannot pair with safely, the original difference is returned with a
    ///     failure reason and no forced stems. A corrupt or unreadable zip propagates its
    ///     <see cref="InvalidDataException" /> / <see cref="IOException" />, and cancellation
    ///     propagates; neither is converted into a failure reason.
    /// </summary>
    /// <param name="differences">The raw page difference from the archive analysis.</param>
    /// <param name="sourceArchivePath">The chapter's source archive.</param>
    /// <param name="upscaledArchivePath">The chapter's upscaled archive.</param>
    /// <param name="forcedPages">
    ///     The pages the forced repair must re-run; null/empty means an ordinary repair.
    /// </param>
    /// <param name="cancellationToken">Cancellation token for reading the archives.</param>
    public static async Task<RepairPageSelectionResult> ResolveAsync(
        PageDifferenceResult differences,
        string sourceArchivePath,
        string upscaledArchivePath,
        IReadOnlyCollection<ForcedRepairPage>? forcedPages,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(differences);
        ArgumentException.ThrowIfNullOrEmpty(sourceArchivePath);
        ArgumentException.ThrowIfNullOrEmpty(upscaledArchivePath);

        if (forcedPages is null || forcedPages.Count == 0)
        {
            // An ordinary repair: the difference is returned untouched — same instance — and no
            // archive is opened.
            return new RepairPageSelectionResult(differences, Array.Empty<string>(), null);
        }

        cancellationToken.ThrowIfCancellationRequested();

        // Both archives are opened read-only and only enumerated; nothing here ever writes to a
        // library file. A corrupt or unreadable zip fails through as the zip layer's own
        // InvalidDataException / IOException, and cancellation through as OperationCanceledException.
        List<ArchivePage> sourcePages;
        List<ArchivePage> upscaledPages;
        using (
            ZipArchive sourceArchive = await ZipFile.OpenReadAsync(
                sourceArchivePath,
                cancellationToken
            )
        )
        using (
            ZipArchive upscaledArchive = await ZipFile.OpenReadAsync(
                upscaledArchivePath,
                cancellationToken
            )
        )
        {
            sourcePages = CollectPages(sourceArchive);
            upscaledPages = CollectPages(upscaledArchive);
        }

        // The repair pairs pages by stem, so an archive whose pages cannot be named by stem alone
        // (a nested entry path, or two entries sharing a stem) cannot carry a forced page safely.
        string? structureFailure = FindStructuralFailure(sourcePages, "source")
            ?? FindStructuralFailure(upscaledPages, "upscaled");
        if (structureFailure is not null)
        {
            return Failed(differences, structureFailure);
        }

        HashSet<string> sourceEntryNames = new(
            sourcePages.Select(page => page.EntryName),
            StringComparer.Ordinal
        );
        HashSet<string> upscaledEntryNames = new(
            upscaledPages.Select(page => page.EntryName),
            StringComparer.Ordinal
        );
        // The structural check above guarantees at most one page entry per stem in each archive,
        // so within the upscaled archive a stem names its page unambiguously.
        HashSet<string> upscaledStems = new(
            upscaledPages.Select(page => Path.GetFileNameWithoutExtension(page.EntryName)),
            StringComparer.OrdinalIgnoreCase
        );

        var forcedStems = new SortedSet<string>(StringComparer.Ordinal);
        foreach (ForcedRepairPage forcedPage in forcedPages)
        {
            if (
                string.IsNullOrWhiteSpace(forcedPage.SourceEntryName)
                || string.IsNullOrWhiteSpace(forcedPage.OutputEntryName)
            )
            {
                return Failed(differences, "a forced page is missing an archive entry name");
            }

            string sourceEntryName = NormalizeEntryName(forcedPage.SourceEntryName);
            string outputEntryName = NormalizeEntryName(forcedPage.OutputEntryName);
            string outputStem = Path.GetFileNameWithoutExtension(outputEntryName);

            if (!sourceEntryNames.Contains(sourceEntryName))
            {
                return Failed(
                    differences,
                    $"the forced source entry '{forcedPage.SourceEntryName}' is absent from the source archive"
                );
            }

            // The output entry may be absent when the upscaled archive still holds the page under
            // a differently spelled or cased extension (e.g. 001.jpeg or 001.JPG while the repair
            // writes 001.jpg): the forced repair re-upscales the source page and the merge
            // replaces the stale entry. Only a page the upscaled archive does not hold at all
            // cannot be paired.
            if (
                !upscaledEntryNames.Contains(outputEntryName) && !upscaledStems.Contains(outputStem)
            )
            {
                return Failed(
                    differences,
                    $"the forced output entry '{forcedPage.OutputEntryName}' is absent from the upscaled archive"
                );
            }

            // The repair re-upscales the source page under the forced output page: both entry
            // names must describe the same page, or the repair would pair the wrong bytes.
            string sourceStem = Path.GetFileNameWithoutExtension(sourceEntryName);
            if (!string.Equals(sourceStem, outputStem, StringComparison.OrdinalIgnoreCase))
            {
                return Failed(
                    differences,
                    $"the forced source entry '{forcedPage.SourceEntryName}' and output entry '{forcedPage.OutputEntryName}' describe different pages"
                );
            }

            forcedStems.Add(sourceStem);
        }

        // The forced stems join the genuinely missing pages so the existing repair machinery
        // upscales them; a stem the difference already carries is not duplicated. Ordinal order
        // keeps the appended set deterministic regardless of the payload's order.
        List<string> missingPages = [.. differences.MissingPages];
        foreach (string stem in forcedStems)
        {
            if (!missingPages.Contains(stem))
            {
                missingPages.Add(stem);
            }
        }

        return new RepairPageSelectionResult(
            new PageDifferenceResult(missingPages, differences.ExtraPages)
            {
                Corrupt = differences.Corrupt,
                ReadFailed = differences.ReadFailed,
            },
            [.. forcedStems],
            null
        );
    }

    private static RepairPageSelectionResult Failed(
        PageDifferenceResult differences,
        string failureReason
    ) => new(differences, Array.Empty<string>(), failureReason);

    /// <summary>
    ///     The image entries of an archive, each reduced to its normalized entry name and stem:
    ///     the selection the forced-page pairing consumes. Directory and non-image entries are
    ///     not pages and never take part.
    /// </summary>
    private static List<ArchivePage> CollectPages(ZipArchive archive)
    {
        var pages = new List<ArchivePage>();
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            if (!MetadataHandlingService.IsChapterPageEntry(entry))
            {
                continue;
            }

            pages.Add(new ArchivePage(NormalizeEntryName(entry.FullName)));
        }

        return pages;
    }

    /// <summary>
    ///     The first reason this archive's pages cannot be named by stem alone: a nested entry
    ///     path, or a stem two entries share (case-insensitive).
    /// </summary>
    private static string? FindStructuralFailure(List<ArchivePage> pages, string archiveName)
    {
        foreach (ArchivePage page in pages)
        {
            if (page.EntryName.Contains('/') || page.EntryName.Contains('\\'))
            {
                return $"the {archiveName} archive carries a nested page entry '{page.EntryName}'";
            }
        }

        var seenStems = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (ArchivePage page in pages)
        {
            if (!seenStems.Add(Path.GetFileNameWithoutExtension(page.EntryName)))
            {
                return $"the {archiveName} archive carries duplicate page names for stem '{Path.GetFileNameWithoutExtension(page.EntryName)}'";
            }
        }

        return null;
    }

    private static string NormalizeEntryName(string entryName) => entryName.Replace('\\', '/');

    private sealed record ArchivePage(string EntryName);
}
