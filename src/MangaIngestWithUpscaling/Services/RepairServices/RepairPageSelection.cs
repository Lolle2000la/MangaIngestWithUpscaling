using System.IO.Compression;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;

namespace MangaIngestWithUpscaling.Services.RepairServices;

/// <summary>
/// The page difference after forced re-upscaled page stems have been resolved against the source
/// archive, plus the forced stems that survived filtering (so the caller can remove stale
/// upscaled outputs for them before merging).
/// </summary>
/// <param name="Differences">
/// The effective difference: the original missing pages followed by the filtered forced stems,
/// with extra pages and read flags carried over unchanged.
/// </param>
/// <param name="ForcedStems">
/// The filtered forced stems (non-empty, distinct, present in the source archive, ordinal order);
/// empty whenever no forced stem was applied.
/// </param>
public sealed record RepairPageSelectionResult(
    PageDifferenceResult Differences,
    IReadOnlyList<string> ForcedStems
);

/// <summary>
/// Resolves a repair's forced re-upscaled page stems against the source archive so a page that is
/// present in both archives can still be re-upscaled on demand. Forced stems only narrow or redirect
/// the existing repair difference: they never invent pages the source archive does not hold, so a
/// stem absent from the source is ignored rather than upscaled from nothing.
/// </summary>
public static class RepairPageSelection
{
    /// <summary>
    /// Returns the effective difference for a repair: <paramref name="differences" /> unchanged when
    /// no forced stems were requested or the analysis already failed (corrupt/read-failed), otherwise
    /// the original missing pages followed by the forced stems that exist in the source archive.
    /// </summary>
    /// <param name="differences">The raw page difference from the archive analysis.</param>
    /// <param name="sourceArchivePath">The chapter's source archive the forced stems are checked against.</param>
    /// <param name="forcedPageStems">Page stems to force re-upscaling; null/empty means an ordinary repair.</param>
    /// <param name="cancellationToken">Cancellation token for reading the source archive.</param>
    public static async Task<RepairPageSelectionResult> ResolveAsync(
        PageDifferenceResult differences,
        string? sourceArchivePath,
        IReadOnlyCollection<string>? forcedPageStems,
        CancellationToken cancellationToken = default
    )
    {
        if (
            forcedPageStems is null
            || forcedPageStems.Count == 0
            || differences.Corrupt
            || differences.ReadFailed
        )
        {
            // No forced stems (or an analysis that already flagged the source corrupt/unreadable):
            // return the difference untouched. A corrupt or unreadable diff must not be mutated here
            // — the caller classifies it terminally or requeues — and the source archive is not read.
            return new RepairPageSelectionResult(differences, Array.Empty<string>());
        }

        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            // The forced stems are only meaningful against a readable source archive: a stem the
            // source does not hold cannot be upscaled, so it is ignored instead of inventing a page.
            using ZipArchive archive = await ZipFile.OpenReadAsync(
                sourceArchivePath!,
                cancellationToken
            );
            var sourceStems = new HashSet<string>(StringComparer.Ordinal);
            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                if (!MetadataHandlingService.IsChapterPageEntry(entry))
                {
                    continue;
                }

                // Directory entries carry no page stem; skip them rather than adding an empty stem.
                if (
                    string.IsNullOrEmpty(entry.Name)
                    || entry.FullName.EndsWith('/')
                    || entry.FullName.EndsWith('\\')
                )
                {
                    continue;
                }

                string stem = Path.GetFileNameWithoutExtension(entry.FullName);
                if (string.IsNullOrEmpty(stem))
                {
                    continue;
                }

                sourceStems.Add(stem);
            }

            var missing = differences.MissingPages.ToList();
            var forced = new List<string>();
            var seenForced = new HashSet<string>(StringComparer.Ordinal);
            // Ordinal order: the caller's collection order is not deterministic, and the manifest
            // and merge paths consume stems in a stable order.
            foreach (string stem in forcedPageStems.OrderBy(stem => stem, StringComparer.Ordinal))
            {
                if (string.IsNullOrEmpty(stem) || !seenForced.Add(stem))
                {
                    continue;
                }

                if (!sourceStems.Contains(stem))
                {
                    continue;
                }

                forced.Add(stem);
                if (!missing.Contains(stem))
                {
                    missing.Add(stem);
                }
            }

            return new RepairPageSelectionResult(
                new PageDifferenceResult(missing, differences.ExtraPages)
                {
                    Corrupt = differences.Corrupt,
                    ReadFailed = differences.ReadFailed,
                },
                forced
            );
        }
        catch (InvalidDataException)
        {
            // The source archive became unreadable between the analysis and this resolution. Report
            // it as corrupt rather than "no differences": a source change or read failure must never
            // read as a repair that no longer needs doing.
            return new RepairPageSelectionResult(
                new PageDifferenceResult(differences.MissingPages, differences.ExtraPages)
                {
                    Corrupt = true,
                },
                Array.Empty<string>()
            );
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A transient read failure (lock, I/O, permissions) is likewise not "no differences";
            // the caller requeues or restarts. Cancellation is never swallowed here.
            return new RepairPageSelectionResult(
                new PageDifferenceResult(differences.MissingPages, differences.ExtraPages)
                {
                    ReadFailed = true,
                },
                Array.Empty<string>()
            );
        }
    }
}
