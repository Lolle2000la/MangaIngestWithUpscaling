using System.IO.Compression;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling.Spool;
using Microsoft.EntityFrameworkCore;

namespace MangaIngestWithUpscaling.Services.Upscaling;

/// <summary>What a <see cref="IChapterUpscaleSyncService.SyncChapterAsync" /> pass concluded.</summary>
public enum ChapterUpscaleSyncOutcome
{
    /// <summary>A schema-2 marker with pages was read; the rows were replaced.</summary>
    Synced,

    /// <summary>A legacy marker (no <c>pages</c> property) was read; rows were generated per image entry.</summary>
    LegacyMarker,

    /// <summary>The readable archive carries no marker; the chapter's rows were cleared.</summary>
    NoMarker,

    /// <summary>The archive or marker could not be read; existing rows were left untouched.</summary>
    Unreadable,

    /// <summary>
    /// The archive changed between the fingerprint capture and the marker read (or vanished), so
    /// no database change was made and the caller should retry against the new content.
    /// </summary>
    Stale,

    /// <summary>The chapter row does not exist; nothing was read or written.</summary>
    ChapterNotFound,
}

/// <summary>
/// Result of one <see cref="IChapterUpscaleSyncService.SyncChapterAsync" /> pass.
/// <paramref name="PagesWritten" /> is the number of per-page rows the pass left in place
/// (0 for Unreadable/Stale/ChapterNotFound; the generated count for LegacyMarker/NoMarker-with-rows).
/// </summary>
public sealed record ChapterUpscaleSyncResult(
    ChapterUpscaleSyncOutcome Outcome,
    int PagesWritten,
    string? ErrorMessage = null
);

/// <summary>
/// Syncs one chapter's legacy <c>upscaler.json</c> marker into durable per-page rows and the
/// chapter's sync state. Reads are fingerprint-guarded: an archive that changes mid-pass produces
/// <see cref="ChapterUpscaleSyncOutcome.Stale" /> and no database change.
/// </summary>
public interface IChapterUpscaleSyncService
{
    /// <summary>
    /// Reads <paramref name="archivePath" />'s marker and applies its content to the chapter's
    /// rows/state atomically. See the outcome enum for the per-status behavior.
    /// </summary>
    Task<ChapterUpscaleSyncResult> SyncChapterAsync(
        int chapterId,
        string archivePath,
        CancellationToken cancellationToken = default
    );
}

/// <inheritdoc cref="IChapterUpscaleSyncService" />
public sealed class ChapterUpscaleSyncService(
    ApplicationDbContext dbContext,
    IUpscalerJsonHandlingService markerService,
    ILogger<ChapterUpscaleSyncService> logger
) : IChapterUpscaleSyncService
{
    /// <summary>
    /// Exponential backoff for rescanning chapters whose marker was unreadable, indexed by the
    /// consecutive failure count and capped: 1, 2, 4, 8, 16, 30, 60 minutes. Counts below 0 and
    /// above 6 clamp to the first/last entry. The backfill consults this before reopening an
    /// archive; <see cref="SyncChapterAsync" /> itself never skips a retry.
    /// </summary>
    public static TimeSpan GetUnreadableRetryDelay(int failureCount) =>
        UnreadableRetryDelays[Math.Clamp(failureCount, 0, UnreadableRetryDelays.Length - 1)];

    private static readonly TimeSpan[] UnreadableRetryDelays =
    [
        TimeSpan.FromMinutes(1),
        TimeSpan.FromMinutes(2),
        TimeSpan.FromMinutes(4),
        TimeSpan.FromMinutes(8),
        TimeSpan.FromMinutes(16),
        TimeSpan.FromMinutes(30),
        TimeSpan.FromMinutes(60),
    ];

    /// <inheritdoc />
    public async Task<ChapterUpscaleSyncResult> SyncChapterAsync(
        int chapterId,
        string archivePath,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(archivePath);

        if (
            !await ChapterUpscaleMetadataPersistence.ChapterExistsAsync(
                dbContext,
                chapterId,
                cancellationToken
            )
        )
        {
            return new ChapterUpscaleSyncResult(ChapterUpscaleSyncOutcome.ChapterNotFound, 0);
        }

        // Pre-read fingerprint. A path that cannot even be stat'd is unreadable by definition:
        // missing file, non-.cbz, directory or a broken filesystem entry.
        if (
            !TryStatArchive(
                archivePath,
                out long length,
                out DateTime lastWriteUtc,
                out string? statError
            )
        )
        {
            logger.LogDebug(
                "Chapter {ChapterId} archive is unreadable: {Error}",
                chapterId,
                statError
            );
            return await ApplyUnreadableAsync(
                chapterId,
                statError!,
                archiveLength: null,
                archiveLastWriteUtc: null,
                cancellationToken
            );
        }

        UpscalerMarkerReadResult read = await markerService.ReadUpscalerMarkerAsync(
            archivePath,
            cancellationToken
        );

        // Stale guard: the archive must still carry the exact fingerprint the marker was read
        // from. Any difference (including the file disappearing) means the content the read saw
        // no longer exists, so nothing is written and the caller retries against fresh content.
        if (
            !TryStatArchive(
                archivePath,
                out long recheckedLength,
                out DateTime recheckedWriteUtc,
                out _
            )
            || recheckedLength != length
            || recheckedWriteUtc != lastWriteUtc
        )
        {
            return new ChapterUpscaleSyncResult(ChapterUpscaleSyncOutcome.Stale, 0);
        }

        return await ApplyMarkerReadResultAsync(
            chapterId,
            archivePath,
            read,
            length,
            lastWriteUtc,
            cancellationToken
        );
    }

    /// <summary>
    /// Applies an already-read marker result to the chapter's rows/state. This is the deterministic
    /// test seam: a test can hand in a pre-read result (or one produced against a since-mutated
    /// archive) without racing the real reader.
    /// </summary>
    internal async Task<ChapterUpscaleSyncResult> ApplyMarkerReadResultAsync(
        int chapterId,
        string archivePath,
        UpscalerMarkerReadResult read,
        long fingerprintLength,
        DateTime fingerprintLastWriteUtc,
        CancellationToken cancellationToken
    )
    {
        switch (read.Status)
        {
            case UpscalerMarkerReadStatus.Found:
                UpscalerJsonDocumentDto document = read.Document!;
                if (document.Pages is not null)
                {
                    IReadOnlyList<PageUpscaleMetadata> pages =
                        PageUpscaleMetadataJsonMapping.FromJsonList(document.Pages);
                    // Reconcile the marker records against the archive's actual image entries
                    // (natural order, no decoding): the entries are the authoritative output-side
                    // identity, so a stale marker output name (e.g. after an image-filter
                    // extension rename) is refreshed, and a record whose PageIndex is beyond the
                    // entry count describes a page the archive no longer carries — it is dropped
                    // instead of being resurrected. The source side keeps the marker's value when
                    // it has one (the upscaled archive attests the output, not the source); a
                    // missing source name is completed best-effort from the same entry. When the
                    // archive cannot be enumerated at all, the marker records stand as they are —
                    // the sync stays tolerant and never fails on the enumeration itself.
                    IReadOnlyList<string>? entryNames = await TryEnumerateImageEntryNamesAsync(
                        archivePath,
                        chapterId,
                        cancellationToken
                    );
                    List<PageUpscaleMetadata> reconciledPages = entryNames is null
                        ? pages.ToList()
                        : ReconcilePagesAgainstEntries(pages, entryNames, chapterId);
                    int written = await ChapterUpscaleMetadataPersistence.ReplaceWithSyncStateAsync(
                        dbContext,
                        chapterId,
                        reconciledPages,
                        ChapterUpscaleSyncStateIntent.Synced,
                        fingerprintLength,
                        fingerprintLastWriteUtc,
                        cancellationToken: cancellationToken
                    );
                    return new ChapterUpscaleSyncResult(ChapterUpscaleSyncOutcome.Synced, written);
                }

                // Legacy marker: one row per image entry in the archive's natural page order, the
                // same selection/ordering policy PageManifestBuilder uses (no image decoding).
                // Unlike the best-effort completion above, an enumeration failure here is a real
                // failure: the row set is defined by the archive's entries, so a chapter whose
                // archive cannot be enumerated becomes Unreadable (existing rows stay) instead of
                // a guessed empty set. The sync contract is outcome-based — the failure is
                // reported, never thrown at the caller.
                IReadOnlyList<string> legacyEntryNames;
                try
                {
                    legacyEntryNames = await EnumerateImageEntryNamesAsync(
                        archivePath,
                        cancellationToken
                    );
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(
                        ex,
                        "Chapter {ChapterId} archive could not be enumerated for its legacy-marker rows.",
                        chapterId
                    );
                    return await ApplyUnreadableAsync(
                        chapterId,
                        $"the legacy marker's chapter archive could not be enumerated: {ex.Message}",
                        fingerprintLength,
                        fingerprintLastWriteUtc,
                        cancellationToken
                    );
                }
                ScaleFactor scaleFactor = document.ScalingFactor is >= 1 and <= 4
                    ? (ScaleFactor)document.ScalingFactor
                    : ScaleFactor.Unknown;
                var legacyPages = legacyEntryNames
                    .Select(
                        (entryName, index) =>
                            new PageUpscaleMetadata
                            {
                                PageIndex = index,
                                ScaleFactor = scaleFactor,
                                // Best-effort identity: a legacy marker records no per-page data, so the
                                // archive's entry names the page on both sides. The encoding snapshot
                                // stays null — the legacy root carries the profile, not per-page values.
                                SourceEntryName =
                                    ChapterUpscaleMetadataPersistence.NormalizeEntryName(entryName),
                                OutputEntryName =
                                    ChapterUpscaleMetadataPersistence.NormalizeEntryName(entryName),
                            }
                    )
                    .ToList();
                int legacyWritten =
                    await ChapterUpscaleMetadataPersistence.ReplaceWithSyncStateAsync(
                        dbContext,
                        chapterId,
                        legacyPages,
                        ChapterUpscaleSyncStateIntent.LegacyMarker,
                        fingerprintLength,
                        fingerprintLastWriteUtc,
                        cancellationToken: cancellationToken
                    );
                return new ChapterUpscaleSyncResult(
                    ChapterUpscaleSyncOutcome.LegacyMarker,
                    legacyWritten
                );

            case UpscalerMarkerReadStatus.NotFound:
                // A readable .cbz without a marker: nothing to backfill, so the rows are cleared.
                await ChapterUpscaleMetadataPersistence.ReplaceWithSyncStateAsync(
                    dbContext,
                    chapterId,
                    [],
                    ChapterUpscaleSyncStateIntent.NoMarker,
                    fingerprintLength,
                    fingerprintLastWriteUtc,
                    cancellationToken: cancellationToken
                );
                return new ChapterUpscaleSyncResult(ChapterUpscaleSyncOutcome.NoMarker, 0);

            case UpscalerMarkerReadStatus.Unreadable:
            default:
                // Corrupt archive or malformed marker: keep the existing rows and record the
                // failure with its fingerprint.
                return await ApplyUnreadableAsync(
                    chapterId,
                    read.ErrorMessage,
                    fingerprintLength,
                    fingerprintLastWriteUtc,
                    cancellationToken
                );
        }
    }

    private async Task<ChapterUpscaleSyncResult> ApplyUnreadableAsync(
        int chapterId,
        string? errorMessage,
        long? archiveLength,
        DateTime? archiveLastWriteUtc,
        CancellationToken cancellationToken
    )
    {
        // pages: null — the existing rows stay exactly as they were.
        await ChapterUpscaleMetadataPersistence.ReplaceWithSyncStateAsync(
            dbContext,
            chapterId,
            pages: null,
            ChapterUpscaleSyncStateIntent.Unreadable,
            archiveLength,
            archiveLastWriteUtc,
            errorMessage,
            cancellationToken
        );
        return new ChapterUpscaleSyncResult(
            ChapterUpscaleSyncOutcome.Unreadable,
            0,
            errorMessage ?? "upscaler.json could not be read"
        );
    }

    /// <summary>
    ///     Enumerates the archive's image entry names with the shared page-selection policy
    ///     (supported image extension, safe entry name, first occurrence of a repeated name,
    ///     natural name order), in natural page order, without opening or decoding any image.
    /// </summary>
    private static async Task<IReadOnlyList<string>> EnumerateImageEntryNamesAsync(
        string archivePath,
        CancellationToken cancellationToken
    )
    {
        await using ZipArchive archive = await ZipFile.OpenReadAsync(
            archivePath,
            cancellationToken
        );
        return ArchivePageEnumerator
            .SelectOrderedImageEntries(archive)
            .Select(entry => entry.FullName)
            .ToList();
    }

    /// <summary>
    ///     Best-effort variant of <see cref="EnumerateImageEntryNamesAsync" /> for reconciling
    ///     marker pages against the archive: an archive that cannot be enumerated yields null —
    ///     the marker records stand as they are (no refresh, no drops) instead of failing the
    ///     whole sync, because the rows are still worth writing. Cancellation still propagates.
    /// </summary>
    private async Task<IReadOnlyList<string>?> TryEnumerateImageEntryNamesAsync(
        string archivePath,
        int chapterId,
        CancellationToken cancellationToken
    )
    {
        try
        {
            return await EnumerateImageEntryNamesAsync(archivePath, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogDebug(
                ex,
                "Chapter {ChapterId} archive could not be enumerated for the marker reconciliation; the marker records stand as they are.",
                chapterId
            );
            return null;
        }
    }

    /// <summary>
    ///     Reconciles marker page records against the archive's enumerated image entries: a record
    ///     whose <see cref="PageUpscaleMetadata.PageIndex" /> is within the entry count is refreshed
    ///     against the actual entry (see <see cref="ReconcileEntryNames" />); a record beyond the
    ///     entry count describes a page the archive no longer carries and is dropped — counted and
    ///     logged — so a stale marker cannot resurrect pages that are gone. Every other field,
    ///     including the extension-data carrier, rides along untouched.
    /// </summary>
    private List<PageUpscaleMetadata> ReconcilePagesAgainstEntries(
        IReadOnlyList<PageUpscaleMetadata> pages,
        IReadOnlyList<string> entryNames,
        int chapterId
    )
    {
        var reconciled = new List<PageUpscaleMetadata>(pages.Count);
        int dropped = 0;
        foreach (PageUpscaleMetadata page in pages)
        {
            if (page.PageIndex < 0 || page.PageIndex >= entryNames.Count)
            {
                dropped++;
                continue;
            }

            reconciled.Add(ReconcileEntryNames(page, entryNames[page.PageIndex]));
        }

        if (dropped > 0)
        {
            logger.LogInformation(
                "Chapter {ChapterId}: dropped {DroppedCount} marker page record(s) whose page index is no longer present in the archive ({EntryCount} image entries).",
                chapterId,
                dropped,
                entryNames.Count
            );
        }

        return reconciled;
    }

    /// <summary>
    ///     Refreshes one marker record against the archive's actual image entry at its page index.
    ///     The output side always takes the entry's name — the archive is the authority on what it
    ///     carries, so a stale marker output name cannot survive the sync. The source side keeps
    ///     the marker's value when present (the upscaled archive does not attest the source name);
    ///     when the record carries none, the entry name completes it best-effort so the backfill
    ///     does not leave the identity empty.
    /// </summary>
    private static PageUpscaleMetadata ReconcileEntryNames(
        PageUpscaleMetadata page,
        string archiveEntryName
    )
    {
        string? normalizedEntryName = ChapterUpscaleMetadataPersistence.NormalizeEntryName(
            archiveEntryName
        );
        string? sourceEntryName = string.IsNullOrWhiteSpace(page.SourceEntryName)
            ? normalizedEntryName
            : page.SourceEntryName;
        return page with
        {
            SourceEntryName = sourceEntryName,
            OutputEntryName = normalizedEntryName,
        };
    }

    /// <summary>
    /// Stats the archive for the fingerprint. Fails (with a descriptive error) for a missing file,
    /// a non-.cbz path or any stat exception; the sync service classifies that as Unreadable
    /// rather than letting the marker reader's NotFound conflate it with "no marker".
    /// </summary>
    internal static bool TryStatArchive(
        string archivePath,
        out long length,
        out DateTime lastWriteUtc,
        out string? error
    )
    {
        length = 0;
        lastWriteUtc = default;
        error = null;

        if (string.IsNullOrWhiteSpace(archivePath))
        {
            error = "no archive path was provided";
            return false;
        }

        if (!archivePath.EndsWith(".cbz", StringComparison.OrdinalIgnoreCase))
        {
            error = $"archive '{archivePath}' is not a .cbz file";
            return false;
        }

        if (!File.Exists(archivePath))
        {
            error = $"archive '{archivePath}' does not exist";
            return false;
        }

        try
        {
            FileInfo info = new(archivePath);
            length = info.Length;
            lastWriteUtc = info.LastWriteTimeUtc;
            return true;
        }
        catch (Exception ex)
        {
            error = $"archive '{archivePath}' could not be inspected ({ex.Message})";
            return false;
        }
    }
}
