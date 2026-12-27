using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;

namespace MangaIngestWithUpscaling.Services.RepairServices;

/// <summary>
/// Service for handling chapter repair operations, including preparation and merging of upscaled content.
/// </summary>
public interface IRepairService
{
    /// <summary>
    /// Prepares a repair context by analyzing differences, extracting pages, and creating temporary CBZ files.
    /// </summary>
    /// <param name="prepareMissingPagesCbz">
    /// When true (the default), also zips the extracted missing pages into a CBZ for batch upscaling.
    /// The remote page-streaming path reads the missing pages from the original source, so it passes
    /// false to skip that I/O.
    /// </param>
    /// <param name="forcedReupscaleStems">
    /// Page stems whose existing upscaled files are removed from the extracted temp output before
    /// merging, so the same page held under a differently spelled extension (a legacy
    /// <c>001.jpeg</c> or <c>001.JPG</c> when the repair writes <c>001.jpg</c>) cannot leave a
    /// duplicate archive entry for the same page. Only the temp work copy is touched; the live
    /// archive is only replaced by the existing atomic merge.
    /// </param>
    RepairContext PrepareRepairContext(
        PageDifferenceResult differences,
        string originalPath,
        string upscaledPath,
        ILogger logger,
        bool prepareMissingPagesCbz = true,
        IReadOnlyCollection<string>? forcedReupscaleStems = null
    );

    /// <summary>
    /// Merges upscaled missing pages back into the upscaled directory and creates the final CBZ.
    /// At least one valid library root in <paramref name="libraryRoots" /> is required for the
    /// library mutation gate/version protocol; without one the call throws
    /// <see cref="InvalidOperationException" /> before touching the filesystem. The repaired ZIP
    /// is staged as a sibling temp under the exclusive chapter gate only (the library gate is not
    /// held for the build); the protected original archive snapshot is then re-evaluated and the
    /// destination fingerprint revalidated under the held library and exclusive chapter gates
    /// immediately before publishing. The snapshot must be a complete, current, versioned snapshot
    /// covering every required root (or be replaced by a fresh loader invoked while the gate is
    /// held). Missing, stale or unversioned snapshots, a busy gate, a protection refusal or a
    /// destination that changed between staging and publishing throw without overwriting the
    /// destination. The previous destination is backed up to a durable
    /// <c>.miwu-backup-*</c> sibling and the published archive is verified after the commit.
    /// The per-page upscale metadata is merged before staging: untouched old pages keep their
    /// marker records, repaired pages take the repair work archive's records, dropped extra pages
    /// disappear and the surviving page set is reindexed in natural order. The merged
    /// <c>upscaler.json</c> marker is written into the staged archive before the commit and the
    /// chapter's rows are persisted after the published archive verifies; a persistence failure is
    /// logged, not thrown (the archive and its marker remain the source of truth).
    /// </summary>
    /// <param name="upscalerProfile">
    /// The profile whose root fields stamp the merged marker. When null, the merge falls back to
    /// the root recorded in the old archive's marker, then the repair work archive's marker; with
    /// no resolvable profile the marker write and the row persistence are skipped with a warning.
    /// </param>
    void MergeRepairResults(
        RepairContext context,
        string finalUpscaledPath,
        ILogger logger,
        OriginalArchiveIndex? protectedOriginals = null,
        int ownerChapterId = 0,
        IReadOnlyCollection<string?>? libraryRoots = null,
        Func<OriginalArchiveIndex?>? freshOriginalsLoader = null,
        UpscalerProfile? upscalerProfile = null
    );

    /// <summary>
    /// Creates a CBZ file containing all missing pages for batch upscaling.
    /// </summary>
    Task<string> CreateMissingPagesBatch(
        string inputDir,
        ILogger logger,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Processes batch upscaled results and extracts them to the output directory.
    /// </summary>
    Task ProcessBatchUpscaleResults(
        string batchOutputCbz,
        string outputDir,
        int expectedPageCount,
        IProgress<UpscaleProgress> progress,
        ILogger logger,
        CancellationToken cancellationToken = default
    );
}
