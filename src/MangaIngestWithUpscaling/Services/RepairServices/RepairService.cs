using System.IO.Compression;
using System.Security.Cryptography;
using AutoRegisterInject;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.Upscaling;
using MangaIngestWithUpscaling.Shared.Constants;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.ImageProcessing;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling.Spool;

namespace MangaIngestWithUpscaling.Services.RepairServices;

/// <summary>
/// Service for handling chapter repair operations, including preparation and merging of upscaled content.
/// </summary>
[RegisterScoped]
public class RepairService(
    IFileSystem fileSystem,
    IUpscalerJsonHandlingService? upscalerJsonHandlingService = null,
    IChapterUpscaleMetadataService? metadataService = null
) : IRepairService
{
    /// <summary>The marker's zip entry name, mirroring the shared marker writer's exact name.</summary>
    private const string MarkerEntryName = "upscaler.json";

    /// <summary>
    /// Prepares a repair context by analyzing differences, extracting pages, and creating temporary CBZ files.
    /// </summary>
    public RepairContext PrepareRepairContext(
        PageDifferenceResult differences,
        string originalPath,
        string upscaledPath,
        ILogger logger,
        bool prepareMissingPagesCbz = true
    )
    {
        string tempWorkDir = Path.Combine(Path.GetTempPath(), $"manga_repair_{Guid.NewGuid()}");
        string tempOriginalDir = Path.Combine(tempWorkDir, "original");
        string tempUpscaledDir = Path.Combine(tempWorkDir, "upscaled");
        string tempMissingDir = Path.Combine(tempWorkDir, "missing");
        string tempMissingCbz = Path.Combine(tempWorkDir, "missing_pages.cbz");
        string tempUpscaledMissingCbz = Path.Combine(tempWorkDir, "upscaled_missing_pages.cbz");

        // These directories hold the chapter's private page bytes (original, upscaled and the
        // extracted missing pages); create them owner-only rather than letting
        // Directory.CreateDirectory honour the process umask.
        DirectoryPermissions.CreateDirectoryRestricted(tempWorkDir, logger);
        DirectoryPermissions.CreateDirectoryRestricted(tempOriginalDir, logger);
        DirectoryPermissions.CreateDirectoryRestricted(tempUpscaledDir, logger);
        DirectoryPermissions.CreateDirectoryRestricted(tempMissingDir, logger);

        // Extract both archives
        if (File.Exists(originalPath))
        {
            ZipFile.ExtractToDirectory(originalPath, tempOriginalDir);
        }
        else
        {
            logger.LogWarning("Original archive not found for repair: {path}", originalPath);
        }

        if (File.Exists(upscaledPath))
        {
            ZipFile.ExtractToDirectory(upscaledPath, tempUpscaledDir);
        }
        else
        {
            logger.LogWarning("Upscaled archive not found for repair: {path}", upscaledPath);
        }

        // Remove extra pages from upscaled version (index directory once instead of per page)
        if (differences.ExtraPages.Count > 0)
        {
            Dictionary<string, List<string>> upscaledByStem = IndexFilesByStem(tempUpscaledDir);
            foreach (var extraPage in differences.ExtraPages)
            {
                if (!upscaledByStem.TryGetValue(extraPage, out List<string>? extraFiles))
                {
                    continue;
                }

                foreach (var file in extraFiles)
                {
                    File.Delete(file);
                    logger.LogDebug("Removed extra page: {fileName}", Path.GetFileName(file));
                }
            }
        }

        // Extract missing pages to temporary directory (index directory once instead of per page)
        if (differences.MissingPages.Count > 0)
        {
            Dictionary<string, List<string>> originalByStem = IndexFilesByStem(tempOriginalDir);
            foreach (var missingPage in differences.MissingPages)
            {
                if (!originalByStem.TryGetValue(missingPage, out List<string>? missingFiles))
                {
                    continue;
                }

                foreach (var file in missingFiles)
                {
                    var destFile = Path.Combine(tempMissingDir, Path.GetFileName(file));
                    File.Copy(file, destFile);
                    logger.LogDebug(
                        "Extracted missing page for upscaling: {fileName}",
                        Path.GetFileName(file)
                    );
                }
            }
        }

        // Create CBZ with missing pages (only if there are missing pages). Skipped for the remote
        // page-streaming path, which reads the missing pages from the original source.
        if (prepareMissingPagesCbz && differences.MissingPages.Count > 0)
        {
            ZipFile.CreateFromDirectory(tempMissingDir, tempMissingCbz);
        }

        return new RepairContext
        {
            WorkDirectory = tempWorkDir,
            UpscaledDirectory = tempUpscaledDir,
            MissingPagesCbz = tempMissingCbz,
            UpscaledMissingCbz = tempUpscaledMissingCbz,
            HasMissingPages = differences.MissingPages.Count > 0,
        };
    }

    /// <summary>
    /// Merges upscaled missing pages back into the upscaled directory and creates the final CBZ.
    /// The repaired ZIP is staged as a sibling temp under the chapter gate only; the library
    /// session is then acquired briefly to revalidate the destination fingerprint and the
    /// protected-original snapshot, and to mark/commit/publish under the gate. The per-page
    /// upscale metadata is merged before staging (see <see cref="TryBuildMergedPageMetadata" />),
    /// written into the staged archive as the merged marker before the commit (schema 2 for
    /// complete pages, otherwise the legacy schema-1 policy of the marker writer), and persisted
    /// to the chapter's rows after the published archive verifies.
    /// </summary>
    public void MergeRepairResults(
        RepairContext context,
        string finalUpscaledPath,
        ILogger logger,
        OriginalArchiveIndex? protectedOriginals = null,
        int ownerChapterId = 0,
        IReadOnlyCollection<string?>? libraryRoots = null,
        Func<OriginalArchiveIndex?>? freshOriginalsLoader = null,
        UpscalerProfile? upscalerProfile = null
    )
    {
        // The library mutation gate/version protocol is mandatory: without a root the protected
        // original archive evaluation would be skipped and the destination could be mutated under
        // only the chapter gate. Refuse before any filesystem write.
        string[] roots = NormalizeLibraryRoots(libraryRoots);
        if (roots.Length == 0)
        {
            string refusal =
                "Refusing to publish repaired archive: library roots are required for the library mutation gate/version protocol so a protected original archive cannot be overwritten safely. The destination was not modified.";
            logger.LogError(refusal);
            throw new InvalidOperationException(refusal);
        }

        if (context.HasMissingPages)
        {
            // Extract upscaled missing pages
            string tempUpscaledMissingDir = Path.Combine(context.WorkDirectory, "upscaled_missing");
            DirectoryPermissions.CreateDirectoryRestricted(tempUpscaledMissingDir, logger);

            // If directory already populated (e.g., local flow already processed results), skip re-extracting
            bool alreadyPopulated = Directory
                .EnumerateFileSystemEntries(tempUpscaledMissingDir)
                .Any();
            if (!alreadyPopulated)
            {
                if (File.Exists(context.UpscaledMissingCbz))
                {
                    // Overwrite any existing files to be safe
                    ZipFile.ExtractToDirectory(
                        context.UpscaledMissingCbz,
                        tempUpscaledMissingDir,
                        true
                    );
                }
                else
                {
                    logger.LogError(
                        "Upscaled missing pages CBZ not found for merging: {path}",
                        context.UpscaledMissingCbz
                    );
                }
            }

            // Copy upscaled missing pages back to the upscaled directory. The repair work archive
            // can carry non-page entries (its upscaler.json marker, metadata sidecars): only image
            // pages are merged back; the marker is rebuilt by the metadata merge below instead of
            // being copied verbatim into the chapter.
            foreach (var upscaledFile in Directory.GetFiles(tempUpscaledMissingDir))
            {
                if (
                    !ImageConstants.IsSupportedImageExtension(
                        Path.GetExtension(upscaledFile).ToLowerInvariant()
                    )
                )
                {
                    logger.LogDebug(
                        "Skipped non-image entry from the repair work archive: {fileName}",
                        Path.GetFileName(upscaledFile)
                    );
                    continue;
                }

                var destFile = Path.Combine(
                    context.UpscaledDirectory,
                    Path.GetFileName(upscaledFile)
                );
                File.Copy(upscaledFile, destFile, true);
                logger.LogDebug("Added repaired page: {fileName}", Path.GetFileName(upscaledFile));
            }
        }

        // Merge the per-page upscale metadata before staging: untouched old pages keep their
        // marker records, repaired pages take the repair work archive's records, dropped extra
        // pages disappear and the surviving page set is reindexed in natural order. The merged
        // marker follows the writer policy (schema 2 for complete pages, legacy schema-1 otherwise)
        // and is written into the staged archive below before the commit; the chapter's rows are
        // persisted after the published archive verifies. Any metadata failure degrades to the
        // pre-metadata behaviour instead of failing the repair.
        IReadOnlyList<PageUpscaleMetadata>? mergedPages = null;
        UpscalerProfile? markerProfile = null;
        if (upscalerJsonHandlingService is not null)
        {
            try
            {
                mergedPages = TryBuildMergedPageMetadata(
                    context,
                    finalUpscaledPath,
                    upscalerProfile,
                    logger,
                    out markerProfile
                );
            }
            catch (Exception ex)
            {
                logger.LogWarning(
                    ex,
                    "Could not merge per-page upscale metadata for the repair publishing to '{Path}'; the repaired archive will be published without a merged marker and without row persistence.",
                    finalUpscaledPath
                );
                mergedPages = null;
                markerProfile = null;
            }
        }

        // Phase A: stage the repaired ZIP as a sibling temp under the chapter gate only. The
        // library session is not held here, so the expensive ZIP build never holds the library
        // gate; the destination probe captured under the gate is revalidated by the publish
        // below, which re-acquires the chapter gate in the library -> chapter -> permit order.
        AtomicFileReplacement? replacement = null;
        TargetProbeState stagedTargetState;
        LibraryMutationSession? librarySession = null;
        // True when the staged archive carries the merged marker entry (which the post-publish
        // verification must then expect even when the upscaled directory holds no marker file).
        bool mergedMarkerWritten = false;
        try
        {
            {
                // The exclusive alias-aware chapter gate (plus a permit for nested metadata writers)
                // is held while the replacement is built, because a copy-rename publish does not
                // lock the chapter; publishing through IFileSystem applies the configured owner.
                using IDisposable stagingChapterLock = ChapterArchiveWriteGate
                    .AcquireExclusiveAsync([finalUpscaledPath], CancellationToken.None)
                    .GetAwaiter()
                    .GetResult();
                using IDisposable stagingPermit = ArchiveMutationPermit.CreateScope([
                    finalUpscaledPath,
                ]);

                // A destination that cannot be probed fails closed before any write. The probe
                // samples existence, length, timestamps and a head+tail (≤ 8 KiB) hash — the same
                // sampled-fingerprint tradeoff the mutation boundary's staged publish accepts.
                if (
                    !TryProbeRepairTarget(
                        finalUpscaledPath,
                        out stagedTargetState,
                        out string probeReason
                    )
                )
                {
                    string reason =
                        $"the repair destination '{finalUpscaledPath}' could not be probed before staging the repaired archive: {probeReason}";
                    logger.LogError(reason);
                    throw new IOException($"{reason}. The existing archive was preserved.");
                }

                replacement = AtomicFileReplacement.Begin(finalUpscaledPath, "repair", logger);
                try
                {
                    ZipFile.CreateFromDirectory(context.UpscaledDirectory, replacement.TempPath);
                    if (mergedPages is not null && markerProfile is not null)
                    {
                        // Write the merged marker into the staged archive in update mode: complete
                        // merged pages become strict schema 2 (replacing any existing marker);
                        // incomplete pages leave a valid existing schema-1 marker untouched or
                        // replace/write the legacy profile-only schema-1 marker. In every branch
                        // the staged archive carries a marker entry: the untouched directory
                        // marker or the one the writer created. A failure here fails the staging
                        // (the destination is still untouched) rather than publishing an archive
                        // whose marker state is unknown to the verification below.
                        WriteMergedMarkerToStagedArchive(
                            upscalerJsonHandlingService!,
                            replacement.TempPath,
                            markerProfile,
                            mergedPages
                        );
                        mergedMarkerWritten = true;
                    }
                }
                catch
                {
                    // Dispose removes the partial copy so a failed staging attempt leaks no temp.
                    replacement.Dispose();
                    replacement = null;
                    throw;
                }
            }

            // Library-wide coordination comes before the chapter gate so every cooperating writer uses
            // the same lock order (library roots -> chapter paths -> permit) and cannot deadlock. The
            // session's exact-root reuse opt-in accepts the supplied snapshot only when it validates
            // under the held library gate (complete, current, versioned and root-covering) AND was
            // captured for exactly the required root set; a snapshot captured for a wider root set
            // may reflect configuration since changed, so it reloads through the fresh loader and
            // the reloaded snapshot must also match the exact required root set. A stale,
            // incomplete, unversioned or uncovered snapshot likewise falls through to the loader;
            // with no loader or a loader result that still does not match, acquisition fails closed
            // before any write. The session publishes its mutation version while still holding that
            // gate on completion or failure.
            // Blocking acquisition uses the context-free library gate wait, consistent with the
            // synchronous repair flow, and throws InvalidOperationException when the snapshot
            // cannot be validated.
            librarySession = LibraryMutationSession.Acquire(
                roots,
                protectedOriginals,
                freshOriginalsLoader,
                logger,
                reuseValidatedSnapshot: true
            );

            // Phase B: re-acquire the chapter gate under the library session and keep the
            // library-gate hold short: revalidate, mark, back up, publish and verify.
            using IDisposable chapterLock = ChapterArchiveWriteGate
                .AcquireExclusiveAsync([finalUpscaledPath], CancellationToken.None)
                .GetAwaiter()
                .GetResult();
            using IDisposable permit = ArchiveMutationPermit.CreateScope([finalUpscaledPath]);

            OriginalArchiveIndex evaluationIndex = librarySession.Index;

            // Re-evaluate original-archive protection under the held library + chapter gates
            // immediately before touching the destination: a symlink or chapter change that landed
            // after the caller's check must refuse without overwriting a protected original.
            ArchiveDecision decision = evaluationIndex.Evaluate(
                finalUpscaledPath,
                ownerChapterId,
                operationTargetsOwnOriginal: false,
                logger
            );
            if (decision.Action != ArchiveMutationDecision.Proceed)
            {
                string refusal =
                    $"Refusing to publish repaired archive to '{finalUpscaledPath}': {decision.Reason}. The existing archive was preserved.";
                logger.LogError(refusal);
                throw new InvalidOperationException(refusal);
            }

            // The destination must still be exactly what staging saw; anything else fails closed
            // rather than overwriting a concurrent rewrite with the staged repair.
            if (
                !TryProbeRepairTarget(
                    finalUpscaledPath,
                    out TargetProbeState publishState,
                    out string publishReason
                )
            )
            {
                string reason =
                    $"the repair destination '{finalUpscaledPath}' could not be revalidated before publishing the staged repair: {publishReason}";
                logger.LogError(reason);
                throw new IOException($"{reason}. The existing archive was preserved.");
            }

            if (publishState != stagedTargetState)
            {
                string reason =
                    $"the repair destination '{finalUpscaledPath}' changed between staging and publishing the repaired archive; refusing to overwrite it";
                logger.LogError(reason);
                throw new IOException($"{reason}. The existing archive was preserved.");
            }

            // Everything from backup through publish and any restore is a destructive mutation of
            // the library; mark it before the first write so a partial failure still invalidates
            // stale snapshots while the library gate is held.
            librarySession.MarkMutationStarting();
            // A started mutation invalidates both the supplied snapshot and the session snapshot so
            // neither can authorize a later destructive operation even if this publish fails.
            protectedOriginals?.Invalidate();
            librarySession.Index.Invalidate();

            bool destinationExistedBefore = stagedTargetState.Exists;
            string? backupPath = null;
            if (destinationExistedBefore)
            {
                string? destinationDirectory = Path.GetDirectoryName(finalUpscaledPath);
                if (string.IsNullOrEmpty(destinationDirectory))
                {
                    throw new IOException(
                        $"Could not determine the destination directory for '{finalUpscaledPath}' to back it up before repair."
                    );
                }

                string extension = Path.GetExtension(finalUpscaledPath);
                if (string.IsNullOrEmpty(extension))
                {
                    extension = ".cbz";
                }

                backupPath = Path.Combine(
                    destinationDirectory,
                    $"{TempSiblingPath.BackupSafetyPrefix}{Guid.NewGuid():N}{extension}"
                );
                try
                {
                    fileSystem.Move(finalUpscaledPath, backupPath, overwrite: false);
                }
                catch (Exception ex)
                {
                    throw new IOException(
                        $"Could not back up the existing archive '{finalUpscaledPath}' to '{backupPath}' before repair: {ex.Message}. The existing archive was preserved.",
                        ex
                    );
                }

                bool backupExists = File.Exists(backupPath) || fileSystem.FileExists(backupPath);
                bool destinationStillExists =
                    File.Exists(finalUpscaledPath) || fileSystem.FileExists(finalUpscaledPath);
                if (!backupExists || destinationStillExists)
                {
                    bool restored =
                        backupExists && !destinationStillExists
                            ? false
                            : TryRestoreRepairBackup(
                                backupPath,
                                finalUpscaledPath,
                                deletePublishedDestination: false,
                                logger
                            );
                    throw new IOException(
                        $"Backing up the existing archive '{finalUpscaledPath}' to '{backupPath}' could not be verified (backup exists: {backupExists}, destination still exists: {destinationStillExists}; restored: {restored}). The repair was not published."
                    );
                }

                logger.LogWarning(
                    "Preserved previous archive at durable backup '{BackupPath}' before replacing it with the repaired archive '{DestinationPath}'.",
                    backupPath,
                    finalUpscaledPath
                );
            }

            bool committed = false;
            try
            {
                replacement.CommitExclusive(fileSystem);
                committed = true;

                bool tempStillExists =
                    File.Exists(replacement.TempPath)
                    || fileSystem.FileExists(replacement.TempPath);
                if (tempStillExists || !FileExists(finalUpscaledPath))
                {
                    throw new IOException(
                        $"Committing the repaired archive to '{finalUpscaledPath}' could not be verified (temp still exists: {tempStillExists}, destination exists: {FileExists(finalUpscaledPath)})."
                    );
                }

                VerifyPublishedRepairArchive(
                    context,
                    finalUpscaledPath,
                    logger,
                    mergedMarkerWritten
                );
                PersistRepairedChapterPageMetadata(
                    ownerChapterId,
                    finalUpscaledPath,
                    mergedPages,
                    logger
                );
            }
            catch (Exception publishEx)
            {
                // Keep the built repair archive recoverable rather than letting AtomicFileReplacement's
                // dispose delete the only copy of the repaired bytes.
                string? stagedPath = TryPreserveRepairTemp(
                    replacement.TempPath,
                    finalUpscaledPath,
                    logger
                );

                bool restored = false;
                if (backupPath is not null)
                {
                    restored = TryRestoreRepairBackup(
                        backupPath,
                        finalUpscaledPath,
                        deletePublishedDestination: committed && File.Exists(finalUpscaledPath),
                        logger
                    );
                    if (restored)
                    {
                        logger.LogWarning(
                            "Restored previous archive from durable backup '{BackupPath}' to '{DestinationPath}' after the repaired archive could not be published.",
                            backupPath,
                            finalUpscaledPath
                        );
                    }
                    else if (FileExists(backupPath))
                    {
                        logger.LogError(
                            "Could not restore previous archive after repair publish failed; durable backup remains at '{BackupPath}' for recovery.",
                            backupPath
                        );
                    }
                }

                string stagedNote = stagedPath is null
                    ? string.Empty
                    : $" The uncommitted repaired archive was preserved at durable staged path '{stagedPath}'.";
                string backupNote =
                    backupPath is not null && FileExists(backupPath)
                        ? $" Previous archive backup remains at '{backupPath}'."
                        : string.Empty;
                throw new IOException(
                    $"Publishing the repaired archive to '{finalUpscaledPath}' failed: {publishEx.Message}.{stagedNote}{backupNote}",
                    publishEx
                );
            }
        }
        finally
        {
            // An unpublished replacement (staging failure, refusal or pre-commit failure) leaves no
            // temp sibling behind; a committed replacement is consumed and its dispose is a no-op.
            replacement?.Dispose();

            // Batch disposal publishes the mutation version while the library gate is still held,
            // including when the publish partially mutated and then failed/restored.
            librarySession?.Dispose();
        }
    }

    private static string[] NormalizeLibraryRoots(IReadOnlyCollection<string?>? libraryRoots)
    {
        if (libraryRoots is null)
        {
            return [];
        }

        var distinct = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string? root in libraryRoots)
        {
            if (string.IsNullOrWhiteSpace(root))
            {
                continue;
            }

            if (!PhysicalPathResolver.TryNormalizeFullPath(root, out string normalized))
            {
                continue;
            }

            if (seen.Add(normalized))
            {
                distinct.Add(root);
            }
        }

        return distinct.ToArray();
    }

    /// <summary>
    /// Builds the merged per-page metadata for the repaired chapter: untouched old pages keep the
    /// records from the marker of the archive being repaired (a schema-2 marker maps its pages
    /// onto that archive's image entries in natural order; a legacy schema-1 marker falls back to
    /// its root scale factor and a missing or unreadable marker degrades the old pages to
    /// Unknown), repaired pages take the repair work archive's schema-2 marker pages paired with
    /// its image entries (the page's extension-less <c>fileName</c> wins when it names an entry of
    /// that archive, else its array position in the marker's natural/page-index order, which is
    /// also the order the producer writes the archive entries in; a page that pairs with nothing
    /// degrades), dropped extra
    /// pages are absent and the surviving page set is enumerated in natural order over the
    /// upscaled directory's relative names and reindexed. Every merged page is aligned with the
    /// final archive entry it lands under: its output entry name becomes the final entry name,
    /// its source entry name keeps the mapped record's identity (falling back to the old entry
    /// name for untouched pages, the repair work entry name for repaired ones) and the encoding
    /// snapshot rides along with the record. Returns null (with a warning) when no root profile
    /// can be resolved, so the caller skips the marker write and the row persistence. The full
    /// marker write itself follows the writer policy: complete pages become schema 2, while
    /// incomplete pages leave a valid existing schema-1 marker untouched or write a legacy
    /// profile-only schema-1 marker.
    /// </summary>
    private IReadOnlyList<PageUpscaleMetadata>? TryBuildMergedPageMetadata(
        RepairContext context,
        string finalUpscaledPath,
        UpscalerProfile? upscalerProfile,
        ILogger logger,
        out UpscalerProfile? markerProfile
    )
    {
        markerProfile = null;

        // The old archive being repaired defines the marker's index space: its image entries in
        // natural order are what the marker's page indices name.
        UpscalerMarkerReadResult oldRead = ReadMarkerSafely(finalUpscaledPath, logger);
        UpscalerJsonDocumentDto? oldDocument =
            oldRead.Status == UpscalerMarkerReadStatus.Found ? oldRead.Document : null;
        List<string> oldPageNames = EnumerateArchiveImageEntryNames(finalUpscaledPath, logger);

        // A legacy marker (no pages) or a missing/unreadable marker leaves the old pages without
        // per-page records: degrade them to the root scale factor (1..4) or, without a usable
        // marker at all, to Unknown.
        ScaleFactor degradedScaleFactor =
            oldDocument is not null && oldDocument.ScalingFactor is >= 1 and <= 4
                ? (ScaleFactor)oldDocument.ScalingFactor
                : ScaleFactor.Unknown;

        // A schema-2 marker is validated strictly by the reader against the archive's entries; the
        // defensive count check and mapping catch degrade the old pages if the archive changed
        // between the read and this enumeration instead of failing the repair.
        IReadOnlyList<PageUpscaleMetadata>? oldAlignedPages = null;
        if (oldDocument?.Pages is not null && oldDocument.Pages.Count == oldPageNames.Count)
        {
            try
            {
                oldAlignedPages = UpscalerMarkerMetadataMapping.FromMarkerDocument(
                    oldDocument,
                    oldPageNames
                );
            }
            catch (Exception ex)
            {
                logger.LogWarning(
                    ex,
                    "Could not map the schema-2 marker pages of the old archive '{Path}' onto its image entries; its pages degrade in the merged marker.",
                    finalUpscaledPath
                );
            }
        }

        var oldByName = new Dictionary<string, PageUpscaleMetadata>(StringComparer.Ordinal);
        for (int index = 0; index < oldPageNames.Count; index++)
        {
            // A page the old marker carries no record for (a legacy page-less marker or a
            // degraded schema-2 mapping) degrades with the old archive's own entry name as its
            // best-effort identity; the encoding snapshot stays unknown.
            oldByName[oldPageNames[index]] = oldAlignedPages is not null
                ? oldAlignedPages[index]
                : UpscaleMetadataArchiveMapper.DegradedPage(
                    index,
                    degradedScaleFactor,
                    oldPageNames[index]
                );
        }

        // The repair work archive's schema-2 marker pages pair with its image entries: a page's
        // fileName (its extension-less canonical stem) wins when it matches an entry's stem, else
        // the page falls back to its array index, which is its natural/page-index order position
        // and matches the archive's natural entry order; a page that pairs with nothing degrades in
        // the merge below. Only the first claimant of an entry
        // keeps it, so a contested entry stays with the lower index. The entry name behind each
        // repaired page is kept alongside its record: a record that carries no source entry name
        // falls back to it when the merged page is aligned.
        UpscalerJsonDocumentDto? repairedDocument = null;
        var repairedByName = new Dictionary<string, PageUpscaleMetadata>(StringComparer.Ordinal);
        var repairedEntryNameByFile = new Dictionary<string, string>(StringComparer.Ordinal);
        var claimedRepairEntryNames = new HashSet<string>(StringComparer.Ordinal);
        if (context.HasMissingPages && File.Exists(context.UpscaledMissingCbz))
        {
            UpscalerMarkerReadResult repairedRead = ReadMarkerSafely(
                context.UpscaledMissingCbz,
                logger
            );
            repairedDocument =
                repairedRead.Status == UpscalerMarkerReadStatus.Found
                    ? repairedRead.Document
                    : null;
            try
            {
                using ZipArchive repairArchive = ZipFile.OpenRead(context.UpscaledMissingCbz);
                // The producer writes the work archive entries and its marker pages in the same
                // natural order (and reindexes 0..n-1), which is also the order the strict reader
                // validates the marker against. Enumerate in that same order so a marker page's
                // array position names the entry at that position.
                List<ZipArchiveEntry> repairEntries =
                    ArchivePageEnumerator.SelectOrderedImageEntries(repairArchive);
                foreach (ZipArchiveEntry entry in repairEntries)
                {
                    repairedEntryNameByFile[Path.GetFileName(entry.FullName)] = entry.FullName;
                }

                if (repairedDocument is { Pages: { } repairedMarkerPages })
                {
                    // Pair each marker page in array order so a contested entry keeps the lower
                    // index's claim.
                    for (
                        int recordIndex = 0;
                        recordIndex < repairedMarkerPages.Count;
                        recordIndex++
                    )
                    {
                        ZipArchiveEntry? entry = TryPairRepairEntry(
                            repairedMarkerPages[recordIndex],
                            recordIndex,
                            repairEntries,
                            claimedRepairEntryNames
                        );
                        if (entry is null)
                        {
                            continue;
                        }

                        try
                        {
                            repairedByName[Path.GetFileName(entry.FullName)] =
                                UpscalerMarkerMetadataMapping.FromMarkerPage(
                                    repairedDocument,
                                    recordIndex,
                                    entry.FullName
                                );
                        }
                        catch (Exception ex)
                        {
                            logger.LogWarning(
                                ex,
                                "Could not map repair work marker page {PageIndex} onto entry '{EntryName}' of '{Path}'; that repaired page degrades in the merged marker.",
                                recordIndex,
                                entry.FullName,
                                context.UpscaledMissingCbz
                            );
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                // The work archive's entries cannot be paired without enumerating it; the merge
                // degrades the repaired pages instead of failing the repair.
                logger.LogWarning(
                    ex,
                    "Could not pair the marker pages and image entries of the repair work archive '{Path}'; its pages degrade in the merged marker.",
                    context.UpscaledMissingCbz
                );
            }
        }

        markerProfile = upscalerProfile
            ?? ProfileFromMarkerDocument(oldDocument)
            ?? ProfileFromMarkerDocument(repairedDocument);
        if (markerProfile is null)
        {
            logger.LogWarning(
                "Could not resolve a root profile for the repaired chapter's merged {MarkerEntry} marker (no profile was supplied and neither the old nor the repair work archive carries a usable marker); the merged marker write and the per-page row persistence are skipped.",
                MarkerEntryName
            );
            return null;
        }

        // The final page set is the upscaled directory's image files in natural order over their
        // relative names; the reindexed page indices are what the published archive and the rows
        // carry. A page with neither an old nor a repaired record (only possible when the old
        // archive could not be inspected at all) degrades to Unknown like a missing marker does.
        List<string> finalPageNames = Directory
            .EnumerateFiles(context.UpscaledDirectory, "*", SearchOption.AllDirectories)
            .Where(file =>
                ImageConstants.IsSupportedImageExtension(Path.GetExtension(file).ToLowerInvariant())
            )
            .Select(file =>
                Path.GetRelativePath(context.UpscaledDirectory, file).Replace('\\', '/')
            )
            .OrderBy(name => name, NaturalEntryNameComparer.Instance)
            .ToList();

        var merged = new List<PageUpscaleMetadata>(finalPageNames.Count);
        for (int index = 0; index < finalPageNames.Count; index++)
        {
            string name = finalPageNames[index];
            PageUpscaleMetadata page;
            string fallbackSourceEntryName;
            if (repairedByName.TryGetValue(name, out PageUpscaleMetadata? repaired))
            {
                // Repaired page: the repair work record keeps its identity and encoding snapshot;
                // a record that carries no source name falls back to the repair work entry name.
                page = repaired;
                fallbackSourceEntryName = repairedEntryNameByFile[name];
            }
            else if (oldByName.TryGetValue(name, out PageUpscaleMetadata? old))
            {
                // Untouched old page: the page kept its name, so the old archive's entry name and
                // the final entry name coincide; the record's own identity and encoding win.
                page = old;
                fallbackSourceEntryName = name;
            }
            else
            {
                // Neither archive carries a record for the page (only possible when the old
                // archive could not be inspected at all): degrade to Unknown with the best
                // identity available — the repair work entry name when the page came from there,
                // else the final entry name.
                string bestEffortEntryName = repairedEntryNameByFile.TryGetValue(
                    name,
                    out string? repairedEntryName
                )
                    ? repairedEntryName
                    : name;
                page = UpscaleMetadataArchiveMapper.DegradedPage(
                    index,
                    ScaleFactor.Unknown,
                    bestEffortEntryName
                );
                fallbackSourceEntryName = name;
            }

            merged.Add(
                UpscaleMetadataArchiveMapper.WithFinalEntryName(
                    page,
                    name,
                    fallbackSourceEntryName
                ) with
                {
                    PageIndex = index,
                }
            );
        }

        return merged;
    }

    /// <summary>
    /// Reads an archive's marker without ever throwing: a reader exception is classified as
    /// Unreadable so the merge degrades instead of failing the repair.
    /// </summary>
    private UpscalerMarkerReadResult ReadMarkerSafely(string archivePath, ILogger logger)
    {
        try
        {
            return upscalerJsonHandlingService!
                .ReadUpscalerMarkerAsync(archivePath, CancellationToken.None)
                .GetAwaiter()
                .GetResult();
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Could not read the {MarkerEntry} marker from '{Path}'; treating it as unusable.",
                MarkerEntryName,
                archivePath
            );
            return new UpscalerMarkerReadResult(
                UpscalerMarkerReadStatus.Unreadable,
                null,
                ex.Message
            );
        }
    }

    /// <summary>
    /// The archive's image entry names in the shared page-selection order (supported image
    /// extension, safe entry name, first occurrence of a repeated name, natural name order).
    /// An archive that cannot be opened or read contributes no pages.
    /// </summary>
    private static List<string> EnumerateArchiveImageEntryNames(string archivePath, ILogger logger)
    {
        if (!File.Exists(archivePath))
        {
            return [];
        }

        try
        {
            using ZipArchive archive = ZipFile.OpenRead(archivePath);
            return ArchivePageEnumerator
                .SelectOrderedImageEntries(archive)
                .Select(entry => entry.FullName.Replace('\\', '/'))
                .ToList();
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Could not enumerate the image entries of '{Path}'; its marker pages cannot be paired with page names.",
                archivePath
            );
            return [];
        }
    }

    /// <summary>
    /// Pairs one repair work schema-2 marker page (at <paramref name="recordIndex" /> in the
    /// marker's page order, which is the producer's write order) with the work archive entry it
    /// describes. The page's <c>fileName</c> (its extension-less canonical stem) wins when it
    /// matches an archive entry's extension-less name (canonical comparison). When no entry
    /// matches — a stale name from before a rename — the page falls back to its array position in
    /// the marker's natural/page-index order, which is the archive's natural entry order. An entry
    /// an earlier page (lower index) already claimed is not claimed again: when the fallback
    /// position points at an already-claimed entry the page degrades instead of stealing it.
    /// Returns null when the page pairs with nothing — the merge degrades that page instead of
    /// guessing.
    /// </summary>
    private static ZipArchiveEntry? TryPairRepairEntry(
        UpscalerMarkerPageJsonDto record,
        int recordIndex,
        List<ZipArchiveEntry> repairEntries,
        HashSet<string> claimedEntryNames
    )
    {
        ZipArchiveEntry? entry = null;
        string? pageFileName = NormalizePairingEntryName(record.FileName);
        if (pageFileName is not null)
        {
            entry = repairEntries.FirstOrDefault(candidate =>
            {
                string? normalizedEntryName = NormalizePairingEntryName(candidate.FullName);
                return normalizedEntryName is not null
                    && string.Equals(
                        StripExtension(normalizedEntryName),
                        pageFileName,
                        StringComparison.Ordinal
                    );
            });
        }

        // Positional fallback: a missing name or a name that matches nothing leaves the page
        // unpaired; its array index still names a natural/page-index position. If an earlier page
        // already claimed that position's entry, the claim check below degrades this page
        // instead of stealing the entry back.
        if (entry is null && recordIndex >= 0 && recordIndex < repairEntries.Count)
        {
            entry = repairEntries[recordIndex];
        }

        return entry is not null && claimedEntryNames.Add(entry.FullName) ? entry : null;
    }

    /// <summary>Removes the final file extension from an archive entry name.</summary>
    private static string StripExtension(string entryName)
    {
        string extension = Path.GetExtension(entryName);
        return extension.Length == 0 ? entryName : entryName[..^extension.Length];
    }

    /// <summary>
    /// Canonicalizes an entry name for pairing comparisons (the same rule
    /// <see cref="PreprocessedPageMetadata.NormalizeEntryName" /> applies): null when empty.
    /// </summary>
    private static string? NormalizePairingEntryName(string? entryName)
    {
        if (string.IsNullOrWhiteSpace(entryName))
        {
            return null;
        }

        string normalized = PreprocessedPageMetadata.NormalizeEntryName(entryName);
        return normalized.Length == 0 ? null : normalized;
    }

    /// <summary>
    /// Rebuilds a profile entity from a marker document's root fields so the merged marker can be
    /// written when the caller supplied no profile. An undefined stored scale factor is preserved
    /// as-is (the marker reader only accepts a positive integer there).
    /// </summary>
    private static UpscalerProfile? ProfileFromMarkerDocument(UpscalerJsonDocumentDto? document) =>
        document is null
            ? null
            : new UpscalerProfile
            {
                Name = document.Name,
                UpscalerMethod = document.UpscalerMethod,
                ScalingFactor = (ScaleFactor)document.ScalingFactor,
                CompressionFormat = document.CompressionFormat,
                Quality = document.Quality,
            };

    /// <summary>
    /// Writes the merged marker into the staged repaired archive in update mode, following the
    /// marker writer's full-write policy (strict schema 2 for complete pages; an untouched valid
    /// schema-1 marker or a legacy profile-only schema-1 marker for incomplete pages). The marker
    /// entry is present after the call whether the writer replaced it, created it or deliberately
    /// left the existing schema-1 entry alone. Throws on failure so the caller fails the staging
    /// (the destination is still untouched) instead of publishing an archive whose marker state
    /// the verification could not predict.
    /// </summary>
    private static void WriteMergedMarkerToStagedArchive(
        IUpscalerJsonHandlingService upscalerJsonHandlingService,
        string stagedArchivePath,
        UpscalerProfile markerProfile,
        IReadOnlyList<PageUpscaleMetadata> mergedPages
    )
    {
        using FileStream stream = new(
            stagedArchivePath,
            FileMode.Open,
            FileAccess.ReadWrite,
            FileShare.Read
        );
        using ZipArchive archive = new(stream, ZipArchiveMode.Update);
        upscalerJsonHandlingService
            .WriteUpscalerJsonAsync(archive, markerProfile, mergedPages, CancellationToken.None)
            .GetAwaiter()
            .GetResult();
    }

    /// <summary>
    /// Persists the merged per-page rows for the repaired chapter after its archive published and
    /// verified. A failure is logged, not thrown: the archive and its marker are the source of
    /// truth and the rows are a projection the marker sync can rebuild.
    /// </summary>
    private void PersistRepairedChapterPageMetadata(
        int ownerChapterId,
        string finalUpscaledPath,
        IReadOnlyList<PageUpscaleMetadata>? mergedPages,
        ILogger logger
    )
    {
        if (ownerChapterId <= 0 || metadataService is null || mergedPages is null)
        {
            return;
        }

        try
        {
            metadataService
                .ReplaceChapterPageMetadataAsync(
                    ownerChapterId,
                    mergedPages,
                    finalUpscaledPath,
                    CancellationToken.None
                )
                .GetAwaiter()
                .GetResult();
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Failed to persist per-page upscale metadata for chapter {ChapterId} after repairing its upscaled archive at '{Path}'; the archive and its marker remain the source of truth.",
                ownerChapterId,
                finalUpscaledPath
            );
        }
    }

    private bool FileExists(string path) => File.Exists(path) || fileSystem.FileExists(path);

    /// <summary>
    ///     Sampled fingerprint of the repair target captured at staging time: existence, length,
    ///     write and creation timestamps plus a head+tail (≤ 8 KiB) sample hash. The same sampling
    ///     the mutation boundary's staged-publish recheck uses: a same-length, same-timestamp
    ///     mid-file change could slip through, and the sampled tradeoff is accepted there and here
    ///     alike. A missing destination is a valid staging state (a first repair publishes a new
    ///     file); the publish recheck compares the whole state, so a destination that appeared
    ///     after staging fails closed there.
    /// </summary>
    private readonly record struct TargetProbeState(
        bool Exists,
        long Length,
        DateTime LastWriteTimeUtc,
        DateTime CreationTimeUtc,
        string Fingerprint
    );

    private bool TryProbeRepairTarget(string path, out TargetProbeState state, out string reason)
    {
        state = default;
        reason = string.Empty;
        try
        {
            if (Directory.Exists(path))
            {
                reason = "the path is a directory, not an archive file";
                return false;
            }

            if (!FileExists(path))
            {
                state = new TargetProbeState(false, 0, default, default, string.Empty);
                return true;
            }

            var info = new FileInfo(path);
            using FileStream stream = new(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 4096,
                FileOptions.SequentialScan
            );
            long length = stream.Length;
            int sampleLength = (int)Math.Min(length, 8192);
            byte[] sample = new byte[sampleLength];
            if (sampleLength > 0)
            {
                int headLength = Math.Min(sampleLength, 4096);
                stream.ReadAtLeast(
                    sample.AsSpan(0, headLength),
                    headLength,
                    throwOnEndOfStream: false
                );
                int tailLength = sampleLength - headLength;
                if (tailLength > 0)
                {
                    stream.Seek(length - tailLength, SeekOrigin.Begin);
                    stream.ReadAtLeast(
                        sample.AsSpan(headLength, tailLength),
                        tailLength,
                        throwOnEndOfStream: false
                    );
                }
            }

            state = new TargetProbeState(
                true,
                length,
                info.LastWriteTimeUtc,
                info.CreationTimeUtc,
                Convert.ToHexString(SHA256.HashData(sample))
            );
            return true;
        }
        catch (Exception ex)
        {
            reason = ex.Message;
            return false;
        }
    }

    private string? TryPreserveRepairTemp(string tempPath, string finalUpscaledPath, ILogger logger)
    {
        try
        {
            if (!File.Exists(tempPath))
            {
                return null;
            }

            string directory = Path.GetDirectoryName(finalUpscaledPath) ?? Path.GetTempPath();
            string extension = Path.GetExtension(finalUpscaledPath);
            if (string.IsNullOrEmpty(extension))
            {
                extension = ".cbz";
            }

            string stagedPath = Path.Combine(
                directory,
                $"{TempSiblingPath.StagedSafetyPrefix}{Guid.NewGuid():N}{extension}"
            );
            fileSystem.Move(tempPath, stagedPath, overwrite: false);
            if (File.Exists(stagedPath) && !File.Exists(tempPath))
            {
                logger.LogWarning(
                    "Preserved the uncommitted repaired archive at durable staged path '{StagedPath}'.",
                    stagedPath
                );
                return stagedPath;
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Could not preserve the uncommitted repaired archive from '{TempPath}' as a durable staged artifact.",
                tempPath
            );
        }

        return null;
    }

    private bool TryRestoreRepairBackup(
        string backupPath,
        string finalUpscaledPath,
        bool deletePublishedDestination,
        ILogger logger
    )
    {
        try
        {
            if (deletePublishedDestination && File.Exists(finalUpscaledPath))
            {
                File.Delete(finalUpscaledPath);
            }

            if (File.Exists(finalUpscaledPath) || fileSystem.FileExists(finalUpscaledPath))
            {
                logger.LogWarning(
                    "Could not restore previous archive from backup '{BackupPath}' to '{DestinationPath}' because the destination path already exists; leaving the backup in place.",
                    backupPath,
                    finalUpscaledPath
                );
                return false;
            }

            if (!File.Exists(backupPath) && !fileSystem.FileExists(backupPath))
            {
                logger.LogWarning(
                    "Could not restore previous archive because backup '{BackupPath}' is missing.",
                    backupPath
                );
                return false;
            }

            fileSystem.Move(backupPath, finalUpscaledPath, overwrite: false);
            bool restored =
                (File.Exists(finalUpscaledPath) || fileSystem.FileExists(finalUpscaledPath))
                && !File.Exists(backupPath)
                && !fileSystem.FileExists(backupPath);
            if (!restored)
            {
                logger.LogWarning(
                    "Restoring previous archive from backup '{BackupPath}' to '{DestinationPath}' could not be verified; backup remains for recovery.",
                    backupPath,
                    finalUpscaledPath
                );
            }

            return restored;
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Could not restore previous archive from backup '{BackupPath}' to '{DestinationPath}'; backup remains for recovery.",
                backupPath,
                finalUpscaledPath
            );
            return false;
        }
    }

    private static void VerifyPublishedRepairArchive(
        RepairContext context,
        string finalUpscaledPath,
        ILogger logger,
        bool mergedMarkerWritten
    )
    {
        if (!File.Exists(finalUpscaledPath))
        {
            throw new IOException(
                $"Post-publish verification failed: the repaired archive '{finalUpscaledPath}' does not exist."
            );
        }

        long length;
        try
        {
            length = new FileInfo(finalUpscaledPath).Length;
        }
        catch (Exception ex)
        {
            throw new IOException(
                $"Post-publish verification failed: the repaired archive '{finalUpscaledPath}' could not be inspected: {ex.Message}",
                ex
            );
        }

        if (length <= 0)
        {
            throw new IOException(
                $"Post-publish verification failed: the repaired archive '{finalUpscaledPath}' is empty."
            );
        }

        string[] expectedEntries;
        try
        {
            IEnumerable<string> expected = Directory
                .EnumerateFiles(context.UpscaledDirectory, "*", SearchOption.AllDirectories)
                .Select(file =>
                    Path.GetRelativePath(context.UpscaledDirectory, file).Replace('\\', '/')
                );
            if (mergedMarkerWritten)
            {
                // The staged archive carries the merged upscaler.json even when the upscaled
                // directory holds no marker file (the first marker for a chapter that never had
                // one, or an existing schema-1 directory marker the writer left untouched), so
                // the expected entry set must include it (Distinct dedupes a directory marker).
                expected = expected.Append(MarkerEntryName);
            }

            expectedEntries = expected
                .Distinct(StringComparer.Ordinal)
                .OrderBy(name => name, StringComparer.Ordinal)
                .ToArray();
        }
        catch (Exception ex)
        {
            throw new IOException(
                $"Post-publish verification failed: the repaired archive's expected pages could not be enumerated: {ex.Message}",
                ex
            );
        }

        string[] actualEntries;
        try
        {
            using ZipArchive archive = ZipFile.OpenRead(finalUpscaledPath);
            actualEntries = archive
                .Entries.Where(entry => !string.IsNullOrEmpty(entry.Name))
                .Select(entry => entry.FullName.Replace('\\', '/'))
                .OrderBy(name => name, StringComparer.Ordinal)
                .ToArray();
        }
        catch (Exception ex)
        {
            throw new IOException(
                $"Post-publish verification failed: the repaired archive '{finalUpscaledPath}' is not a readable zip archive: {ex.Message}",
                ex
            );
        }

        if (!expectedEntries.SequenceEqual(actualEntries, StringComparer.Ordinal))
        {
            throw new IOException(
                $"Post-publish verification failed: the repaired archive '{finalUpscaledPath}' contains {actualEntries.Length} entries but {expectedEntries.Length} expected pages were built."
            );
        }

        logger.LogInformation(
            "Verified the published repaired archive at '{DestinationPath}' ({PageCount} pages).",
            finalUpscaledPath,
            actualEntries.Length
        );
    }

    /// <summary>
    /// Creates a CBZ file containing all missing pages for batch upscaling.
    /// </summary>
    public async Task<string> CreateMissingPagesBatch(
        string inputDir,
        ILogger logger,
        CancellationToken cancellationToken = default
    )
    {
        // Get all image files in the input directory
        var imageFiles = Directory
            .GetFiles(inputDir)
            .Where(f =>
                ImageConstants.IsSupportedImageExtension(Path.GetExtension(f).ToLowerInvariant())
            )
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase) // stable order
            .ToList();

        if (imageFiles.Count == 0)
        {
            logger.LogDebug("No image files found to upscale in {inputDir}", inputDir);
            return string.Empty;
        }

        string tempBatchInputCbz = Path.Combine(
            Path.GetTempPath(),
            $"temp_missing_batch_{Guid.NewGuid()}.cbz"
        );

        // Package all missing images into a single CBZ (entry names are the original basenames)
        await using (
            ZipArchive archive = await ZipFile.OpenAsync(
                tempBatchInputCbz,
                ZipArchiveMode.Create,
                cancellationToken
            )
        )
        {
            foreach (string file in imageFiles)
            {
                string entryName = Path.GetFileName(file);
                await archive.CreateEntryFromFileAsync(file, entryName, cancellationToken);
            }
        }

        // The archive holds the chapter's missing-page bytes and lives directly in the shared temp
        // root, so tighten it after the zip writer created it (there is no create-with-mode overload).
        DirectoryPermissions.RestrictToCurrentUser(tempBatchInputCbz, logger);

        await Task.CompletedTask; // Make this truly async if needed in the future
        return tempBatchInputCbz;
    }

    /// <summary>
    /// Processes batch upscaled results and extracts them to the output directory.
    /// </summary>
    public async Task ProcessBatchUpscaleResults(
        string batchOutputCbz,
        string outputDir,
        int expectedPageCount,
        IProgress<UpscaleProgress> progress,
        ILogger logger,
        CancellationToken cancellationToken = default
    )
    {
        // The output directory receives the extracted upscaled pages, so restrict it like the rest of
        // the repair scratch space.
        DirectoryPermissions.CreateDirectoryRestricted(outputDir, logger);

        // Extract all upscaled images to the output directory
        int extracted = 0;
        await using (
            ZipArchive outArchive = await ZipFile.OpenReadAsync(batchOutputCbz, cancellationToken)
        )
        {
            foreach (ZipArchiveEntry entry in outArchive.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();

                // filter only known image extensions
                if (
                    !ImageConstants.IsSupportedImageExtension(
                        Path.GetExtension(entry.Name).ToLowerInvariant()
                    )
                )
                {
                    continue;
                }

                // Sanitize entry name and ensure no directory traversal
                string safeName = Path.GetFileName(entry.FullName);
                if (string.IsNullOrWhiteSpace(safeName))
                {
                    continue;
                }

                string destPath = Path.Combine(outputDir, safeName);

                // Ensure destination overwrite if exists
                if (File.Exists(destPath))
                {
                    File.Delete(destPath);
                }

                entry.ExtractToFile(destPath);
                extracted++;

                // Report coarse-grained progress while extracting results
                progress.Report(
                    new UpscaleProgress(
                        expectedPageCount,
                        Math.Min(extracted, expectedPageCount),
                        "Upscaling missing pages (batch)",
                        $"Processed {Math.Min(extracted, expectedPageCount)}/{expectedPageCount} pages"
                    )
                );
            }
        }

        logger.LogDebug(
            "Batch upscaled {extracted}/{total} missing pages",
            extracted,
            expectedPageCount
        );
        await Task.CompletedTask; // Make this truly async if needed in the future
    }

    private static Dictionary<string, List<string>> IndexFilesByStem(string directory)
    {
        // Ordinal matches MetadataHandlingService.AnalyzePageDifferencesAsync so stems differing
        // only in case on Linux never collide and delete/copy the wrong page.
        var byStem = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        if (!Directory.Exists(directory))
        {
            return byStem;
        }

        foreach (
            string file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
        )
        {
            string stem = Path.GetFileNameWithoutExtension(file);
            if (!byStem.TryGetValue(stem, out List<string>? list))
            {
                list = [];
                byStem[stem] = list;
            }
            list.Add(file);
        }

        return byStem;
    }
}
