using System.IO.Compression;
using System.Security.Cryptography;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.Upscaling;
using MangaIngestWithUpscaling.Shared.Constants;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling.Spool;
using Microsoft.Extensions.Localization;
using NetVips;

namespace MangaIngestWithUpscaling.Services.ImageFiltering;

[RegisterScoped]
public class ImageFilterService : IImageFilterService
{
    /// <summary>
    /// Maximum Hamming distance at which a near-match is logged for diagnostics when tuning
    /// <see cref="ImageFilterMatchPolicy.MaxPerceptualHashHammingDistance" />.
    /// </summary>
    private const int NearMatchLogMaxHammingDistance = 16;

    private readonly ILogger<ImageFilterService> _logger;
    private readonly IStringLocalizer<ImageFilterService> _localizer;
    private readonly IFileSystem _fileSystem;
    private readonly NetVipsPerceptualHash _perceptualHasher;
    private readonly IUpscalerJsonHandlingService? _markerService;
    private readonly IChapterUpscaleSyncService? _upscaleSyncService;
    private readonly IChapterUpscaleMetadataService? _upscaleMetadataService;

    public ImageFilterService(
        ILogger<ImageFilterService> logger,
        IStringLocalizer<ImageFilterService> localizer,
        IFileSystem fileSystem,
        IUpscalerJsonHandlingService? markerService = null,
        IChapterUpscaleSyncService? upscaleSyncService = null,
        IChapterUpscaleMetadataService? upscaleMetadataService = null
    )
    {
        _logger = logger;
        _localizer = localizer;
        _fileSystem = fileSystem;
        // Optional: the marker remap and row sync/clear are skipped entirely without them, so
        // direct test constructions keep compiling and the filter behaves as before.
        _markerService = markerService;
        _upscaleSyncService = upscaleSyncService;
        _upscaleMetadataService = upscaleMetadataService;
        // Use NetVips-based perceptual hash implementation
        _perceptualHasher = new NetVipsPerceptualHash();
    }

    public async Task<ImageFilterResult> ApplyFiltersToChapterAsync(
        string originalCbzPath,
        string? upscaledCbzPath,
        IEnumerable<FilteredImage> filters,
        ImageFilterLibraryMutationScope libraryMutationScope,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(libraryMutationScope);
        return await ApplyFiltersToChapterCoreAsync(
            originalCbzPath,
            upscaledCbzPath,
            filters,
            libraryMutationScope,
            cancellationToken
        );
    }

    private async Task<ImageFilterResult> ApplyFiltersToChapterCoreAsync(
        string originalCbzPath,
        string? upscaledCbzPath,
        IEnumerable<FilteredImage> filters,
        ImageFilterLibraryMutationScope libraryMutationScope,
        CancellationToken cancellationToken
    )
    {
        var result = new ImageFilterResult();

        if (!File.Exists(originalCbzPath))
        {
            result.ErrorMessages.Add($"Original CBZ file not found: {originalCbzPath}");
            return result;
        }

        if (!string.IsNullOrEmpty(upscaledCbzPath) && !File.Exists(upscaledCbzPath))
        {
            result.ErrorMessages.Add($"Upscaled CBZ file not found: {upscaledCbzPath}");
            return result;
        }

        var filterList = filters.ToList();
        if (!filterList.Any())
        {
            return result; // No filters to apply
        }

        // Decode/prepare usable dense filter descriptors and perceptual eligibility once per call,
        // never per archive entry.
        IReadOnlyList<PreparedDenseFilter> denseFilters =
            DenseImageMatchPolicy.PrepareUsableDenseFilters(filterList, _logger);
        IReadOnlyList<PreparedPerceptualFilter> perceptualFilters =
            ImageFilterMatchPolicy.PreparePerceptualFilters(filterList);

        try
        {
            var imagesToRemove = new List<string>();

            // First pass: scan for images to filter using the original CBZ (read-only access)
            await using (
                ZipArchive archive = await ZipFile.OpenAsync(
                    originalCbzPath,
                    ZipArchiveMode.Read,
                    cancellationToken
                )
            )
            {
                var imageEntries = archive
                    .Entries.Where(e => !string.IsNullOrEmpty(e.Name))
                    .Where(e =>
                        ImageConstants.IsSupportedImageExtension(Path.GetExtension(e.FullName))
                    )
                    .ToList();

                foreach (var entry in imageEntries)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    try
                    {
                        // Read the image data
                        await using Stream entryStream = await entry.OpenAsync(cancellationToken);
                        using var memoryStream = new MemoryStream();
                        await entryStream.CopyToAsync(memoryStream, cancellationToken);
                        var imageBytes = memoryStream.ToArray();

                        _logger.LogDebug(
                            "Processing image {ImageName} in {CbzPath} - size: {ImageSize} bytes",
                            entry.FullName,
                            originalCbzPath,
                            imageBytes.Length
                        );

                        // Check if this image matches any filter
                        FilteredImage? matchingFilter = FindMatchingFilter(
                            imageBytes,
                            entry.FullName,
                            filterList,
                            perceptualFilters,
                            denseFilters
                        );

                        if (matchingFilter != null)
                        {
                            _logger.LogInformation(
                                "Marking filtered image {ImageName} from {CbzPath} for removal (filter: {FilterDescription})",
                                entry.FullName,
                                originalCbzPath,
                                matchingFilter.Description ?? matchingFilter.OriginalFileName
                            );

                            imagesToRemove.Add(entry.FullName);
                            result.FilteredImageNames.Add(entry.FullName);

                            // Record the match on the per-call result; the caller persists it on
                            // the owning tracked entities on its own thread.
                            result.FilterMatchCounts[matchingFilter] =
                                result.FilterMatchCounts.GetValueOrDefault(matchingFilter) + 1;
                        }
                        else
                        {
                            _logger.LogDebug(
                                "No filter match found for image {ImageName} in {CbzPath}",
                                entry.FullName,
                                originalCbzPath
                            );
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(
                            ex,
                            "Error processing image {ImageName} in {CbzPath}",
                            entry.FullName,
                            originalCbzPath
                        );
                        string errorMessage = $"Error processing {entry.FullName}: {ex.Message}";
                        result.ErrorMessages.Add(errorMessage);
                        result.DecodeErrorMessages.Add(errorMessage);
                    }
                }
            }

            if (imagesToRemove.Count == 0)
            {
                return result;
            }

            // Second pass: remove the marked images from both original and upscaled CBZ files.
            if (
                libraryMutationScope.Mode == ImageFilterMutationScopeMode.ScratchOutsideLibraryRoots
            )
            {
                if (
                    !ValidateScopeTargetContainment(
                        libraryMutationScope,
                        originalCbzPath,
                        upscaledCbzPath,
                        result,
                        "in ingest scratch mode"
                    )
                )
                {
                    return result;
                }

                CbzCleanupMutationScope cleanupScope =
                    CbzCleanupMutationScope.ForScratchOutsideLibraryRoots(
                        NormalizeContainmentRoots(CollectLibraryMutationRoots(libraryMutationScope))
                    );
                // The filter removes pages from an archive that may carry an upscaler.json
                // marker: capture the aligned marker before the rewrite so it can be remapped
                // onto the survivors afterwards (schema-2 pages match surviving entry names;
                // legacy schema-1 pages degrade and the rewrite leaves the v1 marker untouched).
                // Scratch mode has no database row to sync.
                ArchiveUpscaleMetadataReadResult? scratchPreRemoval =
                    await TryReadUpscaleMarkerBeforeRemovalsAsync(
                        originalCbzPath,
                        upscaledCbzPath,
                        cancellationToken
                    );
                await ApplyFilterRemovalsAsync(
                    originalCbzPath,
                    upscaledCbzPath,
                    imagesToRemove,
                    cleanupScope,
                    cleanupScope,
                    result
                );
                await RemapUpscaleMarkerAfterRemovalsAsync(
                    originalCbzPath,
                    upscaledCbzPath,
                    scratchPreRemoval,
                    ownerChapterId: 0,
                    syncDatabase: false,
                    result,
                    cancellationToken
                );
                return result;
            }

            await ApplyFilterRemovalsUnderLibraryMutationAsync(
                originalCbzPath,
                upscaledCbzPath,
                imagesToRemove,
                libraryMutationScope,
                result,
                cancellationToken
            );
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error applying filters to {CbzPath}", originalCbzPath);
            result.ErrorMessages.Add($"Error accessing CBZ file: {ex.Message}");
        }

        return result;
    }

    private async Task ApplyFilterRemovalsUnderLibraryMutationAsync(
        string originalCbzPath,
        string? upscaledCbzPath,
        List<string> imagesToRemove,
        ImageFilterLibraryMutationScope scope,
        ImageFilterResult result,
        CancellationToken cancellationToken
    )
    {
        string?[] roots = CollectLibraryMutationRoots(scope);
        if (roots.Length == 0)
        {
            RefuseFilterMutation(
                result,
                "no configured library roots are available for a library mutation"
            );
            return;
        }

        if (scope.OwnerChapterId < 0 || (!scope.OriginalIsNewlyPlaced && scope.OwnerChapterId <= 0))
        {
            RefuseFilterMutation(
                result,
                "a positive owner chapter id is required to evaluate the chapter's original archive"
            );
            return;
        }

        if (
            !ValidateScopeTargetContainment(
                scope,
                originalCbzPath,
                upscaledCbzPath,
                result,
                "before acquiring the library mutation gate"
            )
        )
        {
            return;
        }

        LibraryMutationSession? ownedSession = null;
        OriginalArchiveIndex? evaluationIndex = null;
        IDisposable? chapterGate = null;
        IDisposable? permit = null;
        LibraryIndexWorkspace? originalsWorkspace = scope.OriginalsWorkspace;
        string? originalsSlot = scope.OriginalsWorkspaceSlot;
        LibraryRootSet? originalsRoots = scope.OriginalsWorkspaceRoots;
        bool useOriginalsWorkspace =
            originalsWorkspace is not null
            && originalsSlot is not null
            && originalsRoots is not null
            && scope.HeldLibraryMutationBatch is null;
        try
        {
            LibraryMutationBatch effectiveBatch;
            OriginalArchiveIndex? snapshot = scope.Originals;
            if (scope.HeldLibraryMutationBatch is not null)
            {
                effectiveBatch = scope.HeldLibraryMutationBatch;
                if (!effectiveBatch.CoversAll(roots))
                {
                    RefuseFilterMutation(
                        result,
                        "the held library mutation batch does not cover the library roots for the filtered archive rewrite"
                    );
                    return;
                }

                if (scope.FreshOriginalsLoader is not null)
                {
                    (snapshot, string? loadFailure) = await LoadFreshOriginalsAsync(
                        scope.FreshOriginalsLoader,
                        cancellationToken
                    );
                    if (snapshot is null)
                    {
                        RefuseFilterMutation(result, loadFailure!);
                        return;
                    }
                }

                string? snapshotFailure = ValidateVersionedSnapshot(
                    snapshot,
                    roots,
                    effectiveBatch
                );
                if (snapshotFailure is not null)
                {
                    RefuseFilterMutation(result, snapshotFailure);
                    return;
                }

                evaluationIndex = snapshot;
            }
            else
            {
                FreshOriginalArchiveIndexLoader? freshOriginalsLoader = scope.FreshOriginalsLoader;
                if (useOriginalsWorkspace)
                {
                    if (freshOriginalsLoader is null)
                    {
                        RefuseFilterMutation(
                            result,
                            "an originals workspace requires a fresh original archive index loader"
                        );
                        return;
                    }

                    freshOriginalsLoader = originalsWorkspace!.CreateFreshLoaderAdapter(
                        originalsSlot!,
                        originalsRoots!,
                        freshOriginalsLoader
                    );
                }

                ownedSession = await LibraryMutationSession.TryAcquireAsync(
                    roots,
                    scope.Originals,
                    freshOriginalsLoader,
                    _logger,
                    cancellationToken
                );
                if (ownedSession is null)
                {
                    RefuseFilterMutation(
                        result,
                        "no current complete versioned original archive index could be loaded under the library mutation gate"
                    );
                    return;
                }

                effectiveBatch = ownedSession.Batch;
                evaluationIndex = ownedSession.Index;
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (
                !EvaluateFilterTargets(
                    evaluationIndex!,
                    scope,
                    originalCbzPath,
                    upscaledCbzPath,
                    result,
                    stage: "under the library mutation gate"
                )
            )
            {
                return;
            }

            string[] gatedPaths = string.IsNullOrEmpty(upscaledCbzPath)
                ? [originalCbzPath]
                : [originalCbzPath, upscaledCbzPath!];
            // AcquireAsync honours an outer boundary's ArchiveMutationPermit (for example ingest
            // placement already owning the placed archive's chapter gate); without a covering
            // permit it takes the same real exclusive gate.
            chapterGate = await ChapterArchiveWriteGate.AcquireAsync(gatedPaths, cancellationToken);
            try
            {
                permit = ArchiveMutationPermit.CreateScope(gatedPaths);
            }
            catch
            {
                chapterGate.Dispose();
                chapterGate = null;
                throw;
            }

            if (
                !EvaluateFilterTargets(
                    evaluationIndex!,
                    scope,
                    originalCbzPath,
                    upscaledCbzPath,
                    result,
                    stage: "under the held library and chapter gates"
                )
            )
            {
                return;
            }

            // The replaceable archive is about to be touched: record the mutation before the
            // sibling temp write / stale-temp sweep so any partial failure still publishes the
            // version while the held gate is active. A recorded owner original also invalidates
            // its snapshot; a newly placed target is not recorded, so the held session's snapshot
            // of recorded originals stays valid for the rest of that session.
            effectiveBatch.MarkMutationStarting();
            if (!scope.OriginalIsNewlyPlaced)
            {
                evaluationIndex!.Invalidate();
                if (
                    scope.Originals is not null
                    && !ReferenceEquals(scope.Originals, evaluationIndex)
                )
                {
                    scope.Originals.Invalidate();
                }
            }

            CbzCleanupMutationScope originalCleanupScope =
                CbzCleanupMutationScope.ForLibraryMutation(
                    NormalizeContainmentRoots(scope.OriginalLibraryRoots),
                    effectiveBatch
                );
            CbzCleanupMutationScope? upscaledCleanupScope = string.IsNullOrEmpty(upscaledCbzPath)
                ? null
                : CbzCleanupMutationScope.ForLibraryMutation(
                    NormalizeContainmentRoots(scope.UpscaledLibraryRoots),
                    effectiveBatch
                );

            // Capture the aligned marker while the gates are held and before the removal rewrites
            // the archive, so the post-removal remap can match old pages by entry name (schema-2
            // pages map to entry names; legacy schema-1 pages degrade and stay a v1 marker). The
            // database sync only runs for a retroactive filter over a real chapter row: the
            // ingest flow (OriginalIsNewlyPlaced) syncs itself after publishing, and scratch mode
            // has no row at all.
            ArchiveUpscaleMetadataReadResult? preRemovalMarker =
                await TryReadUpscaleMarkerBeforeRemovalsAsync(
                    originalCbzPath,
                    upscaledCbzPath,
                    cancellationToken
                );

            await ApplyFilterRemovalsAsync(
                originalCbzPath,
                upscaledCbzPath,
                imagesToRemove,
                originalCleanupScope,
                upscaledCleanupScope,
                result
            );

            await RemapUpscaleMarkerAfterRemovalsAsync(
                originalCbzPath,
                upscaledCbzPath,
                preRemovalMarker,
                scope.OwnerChapterId,
                syncDatabase: scope.OwnerChapterId > 0 && !scope.OriginalIsNewlyPlaced,
                result,
                cancellationToken
            );

            if (useOriginalsWorkspace && ownedSession is not null)
            {
                await SettleOriginalsWorkspaceAsync(
                    originalsWorkspace!,
                    originalsSlot!,
                    originalsRoots!,
                    ownedSession,
                    cancellationToken
                );
            }
        }
        finally
        {
            permit?.Dispose();
            chapterGate?.Dispose();
            ownedSession?.Dispose();
        }
    }

    /// <summary>
    ///     Publishes the chapter's marked mutation version while the session still holds the
    ///     library gate and settles the operation workspace snapshot against that exact +1
    ///     publication. A failed settlement drops the slot; the next chapter then reloads fresh
    ///     fail-closed.
    /// </summary>
    private async Task SettleOriginalsWorkspaceAsync(
        LibraryIndexWorkspace workspace,
        string slotKey,
        LibraryRootSet roots,
        LibraryMutationSession session,
        CancellationToken cancellationToken
    )
    {
        if (!session.Batch.MutationStarted)
        {
            return;
        }

        if (!session.Batch.MutationVersionPublished)
        {
            session.PublishMutationVersion();
        }

        bool settled = await workspace
            .SettleAsync(slotKey, roots, null, session.Batch, cancellationToken)
            .ConfigureAwait(false);
        if (!settled)
        {
            _logger.LogWarning(
                "The image filter workspace snapshot could not be settled after publishing the chapter mutation; the next chapter will reload the original archive index."
            );
        }
    }

    private async Task ApplyFilterRemovalsAsync(
        string originalCbzPath,
        string? upscaledCbzPath,
        List<string> imagesToRemove,
        CbzCleanupMutationScope originalCleanupScope,
        CbzCleanupMutationScope? upscaledCleanupScope,
        ImageFilterResult result
    )
    {
        // Remove from original CBZ: one batched rewrite publishes every matched image at once
        // instead of one scratch copy/rewrite/publish per image.
        try
        {
            CbzCleanupRemovalOutcome originalOutcome =
                await CbzCleanupHelpers.RemoveImagesByNameAsync(
                    originalCbzPath,
                    imagesToRemove,
                    _fileSystem,
                    originalCleanupScope,
                    _logger
                );
            result.FilteredCount += originalOutcome.Removed.Count;
            // Only the entries actually removed from the archive may later map to ChapterPage
            // rows; the matched-but-missing names stay out of this list.
            result.RemovedImageNames.AddRange(originalOutcome.Removed);
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Error removing filtered images from original {CbzPath}",
                originalCbzPath
            );
            foreach (var imageToRemove in imagesToRemove)
            {
                result.ErrorMessages.Add(
                    $"Error removing {imageToRemove} from original: {ex.Message}"
                );
            }
        }

        // Remove from upscaled CBZ if provided (using base name to handle format changes), with
        // the same single batched rewrite.
        if (!string.IsNullOrEmpty(upscaledCbzPath))
        {
            try
            {
                CbzCleanupRemovalOutcome upscaledOutcome =
                    await CbzCleanupHelpers.RemoveImagesByBaseNameAsync(
                        upscaledCbzPath,
                        imagesToRemove,
                        _fileSystem,
                        upscaledCleanupScope!,
                        _logger
                    );
                HashSet<string> removedNames = new(upscaledOutcome.Removed, StringComparer.Ordinal);
                foreach (var imageToRemove in imagesToRemove)
                {
                    if (removedNames.Contains(imageToRemove))
                    {
                        _logger.LogInformation(
                            "Removed corresponding upscaled image for {ImageName} from {UpscaledCbzPath}",
                            imageToRemove,
                            upscaledCbzPath
                        );
                    }
                    else
                    {
                        _logger.LogWarning(
                            "Could not find corresponding upscaled image for {ImageName} in {UpscaledCbzPath}",
                            imageToRemove,
                            upscaledCbzPath
                        );
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "Error removing filtered images from upscaled {CbzPath}",
                    upscaledCbzPath
                );
                foreach (var imageToRemove in imagesToRemove)
                {
                    result.ErrorMessages.Add(
                        $"Error removing {imageToRemove} from upscaled: {ex.Message}"
                    );
                }
            }
        }
    }

    /// <summary>
    ///     Reads the archive that carries the chapter's <c>upscaler.json</c> marker (the upscaled
    ///     archive when the filter targets one, otherwise the filtered original — the ingest flow
    ///     passes the upscaled archive as the original) aligned with its image entries, before
    ///     the removal rewrites it. Returns null when no marker service is injected or the read
    ///     failed unexpectedly; every read failure mode the mapper reports comes back as a
    ///     status, never an exception.
    /// </summary>
    private async Task<ArchiveUpscaleMetadataReadResult?> TryReadUpscaleMarkerBeforeRemovalsAsync(
        string originalCbzPath,
        string? upscaledCbzPath,
        CancellationToken cancellationToken
    )
    {
        if (_markerService is null)
        {
            return null;
        }

        string markerPath = ResolveUpscaleMarkerPath(originalCbzPath, upscaledCbzPath);
        try
        {
            return await UpscaleMetadataArchiveMapper.ReadAlignedAsync(
                _markerService,
                markerPath,
                cancellationToken
            );
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Could not read the upscaler.json marker of {MarkerPath} before the image-filter removal; the marker will be left untouched.",
                markerPath
            );
            return null;
        }
    }

    /// <summary>
    ///     Rewrites the chapter's <c>upscaler.json</c> marker after the image-filter removal so
    ///     it describes exactly the surviving pages: pages of removed entries are dropped, the
    ///     survivors keep every marker field and are reindexed to <c>0..n-1</c>. A schema-2 marker
    ///     with complete surviving pages is rewritten as strict schema 2; a legacy schema-1 marker
    ///     degrades its pages and the full write leaves a valid existing schema-1 marker untouched
    ///     (never a partial schema-2). A missing/unreadable marker is never invented. When
    ///     <paramref name="syncDatabase" /> is set, the owning chapter's rows are synced from the
    ///     rewritten marker (a schema-1 marker yields LegacyMarker rows for the survivors; or rows
    ///     are cleared when the rewrite failed, so no stale row survives); otherwise only the
    ///     marker file is touched.
    /// </summary>
    private async Task RemapUpscaleMarkerAfterRemovalsAsync(
        string originalCbzPath,
        string? upscaledCbzPath,
        ArchiveUpscaleMetadataReadResult? preRemoval,
        int ownerChapterId,
        bool syncDatabase,
        ImageFilterResult result,
        CancellationToken cancellationToken
    )
    {
        if (_markerService is null || preRemoval is null)
        {
            return;
        }

        string markerPath = ResolveUpscaleMarkerPath(originalCbzPath, upscaledCbzPath);

        // No marker or an unreadable one: never invent a marker. The sync (when a row exists)
        // records the NoMarker/unreadable outcome against the chapter's rows instead.
        if (preRemoval.MarkerStatus is not UpscalerMarkerReadStatus.Found)
        {
            _logger.LogInformation(
                "The marker of {MarkerPath} is {Status} after the image-filter removal; no marker rewrite was attempted.",
                markerPath,
                preRemoval.MarkerStatus
            );
            if (syncDatabase)
            {
                await TrySyncChapterUpscaleRowsAfterRemovalAsync(
                    ownerChapterId,
                    markerPath,
                    result
                );
            }
            return;
        }

        // Enumerate the survivors in the same natural page order the aligned read used, so the
        // index alignment between old pages and survivors holds.
        List<string> survivorNames;
        try
        {
            await using ZipArchive archive = await ZipFile.OpenReadAsync(
                markerPath,
                cancellationToken
            );
            survivorNames = ArchivePageEnumerator
                .SelectOrderedImageEntries(archive)
                .Select(entry => entry.FullName)
                .ToList();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Could not enumerate the surviving image entries of {MarkerPath} after the image-filter removal; the marker rewrite was skipped.",
                markerPath
            );
            result.ErrorMessages.Add(
                $"Error enumerating survivors for the marker remap of {Path.GetFileName(markerPath)}: {ex.Message}"
            );
            await TryClearChapterUpscaleRowsAfterRemovalFailureAsync(ownerChapterId, syncDatabase);
            return;
        }

        var oldPageByEntryName = new Dictionary<string, PageUpscaleMetadata>(
            StringComparer.Ordinal
        );
        for (int index = 0; index < preRemoval.ImageEntryNames.Count; index++)
        {
            oldPageByEntryName[preRemoval.ImageEntryNames[index]] = preRemoval.Pages[index];
        }

        UpscalerProfile? profile = UpscaleMetadataArchiveMapper.TryBuildProfile(
            preRemoval.MarkerDocument
        );
        if (profile is null)
        {
            // A Found marker always carries its root document; treat its absence as a failed
            // rewrite so stale rows cannot survive.
            _logger.LogWarning(
                "The marker of {MarkerPath} carried no readable root document after the image-filter removal; the marker rewrite was skipped.",
                markerPath
            );
            result.ErrorMessages.Add(
                $"The upscaler.json marker of {Path.GetFileName(markerPath)} could not be rewritten after the image-filter removal."
            );
            await TryClearChapterUpscaleRowsAfterRemovalFailureAsync(ownerChapterId, syncDatabase);
            return;
        }

        ScaleFactor legacyScaleFactor = preRemoval.MarkerDocument?.ScalingFactor is >= 1 and <= 4
            ? (ScaleFactor)preRemoval.MarkerDocument.ScalingFactor
            : ScaleFactor.Unknown;

        var pages = new List<PageUpscaleMetadata>(survivorNames.Count);
        foreach (string survivorName in survivorNames)
        {
            int pageIndex = pages.Count;
            PageUpscaleMetadata page = oldPageByEntryName.TryGetValue(
                survivorName,
                out PageUpscaleMetadata? oldPage
            )
                ? UpscaleMetadataArchiveMapper.WithFinalEntryName(
                    oldPage,
                    survivorName,
                    survivorName
                )
                : UpscaleMetadataArchiveMapper.DegradedPage(
                    pageIndex,
                    legacyScaleFactor,
                    survivorName
                );
            pages.Add(page with { PageIndex = pageIndex });
        }

        try
        {
            await _markerService.WriteUpscalerJsonToChapterAsync(
                markerPath,
                profile,
                pages,
                cancellationToken
            );
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Failed to rewrite the upscaler.json marker of {MarkerPath} after the image-filter removal.",
                markerPath
            );
            result.ErrorMessages.Add(
                $"Error rewriting the upscaler.json marker of {Path.GetFileName(markerPath)}: {ex.Message}"
            );
            // The archive lost pages but the marker still describes the pre-removal set: clear
            // the rows so no stale per-page metadata survives.
            await TryClearChapterUpscaleRowsAfterRemovalFailureAsync(ownerChapterId, syncDatabase);
            return;
        }

        _logger.LogInformation(
            "Remapped the upscaler.json marker of {MarkerPath} onto {PageCount} surviving page(s) after the image-filter removal.",
            markerPath,
            pages.Count
        );

        if (syncDatabase)
        {
            await TrySyncChapterUpscaleRowsAfterRemovalAsync(ownerChapterId, markerPath, result);
        }
    }

    private static string ResolveUpscaleMarkerPath(
        string originalCbzPath,
        string? upscaledCbzPath
    ) => string.IsNullOrEmpty(upscaledCbzPath) ? originalCbzPath : upscaledCbzPath!;

    /// <summary>
    ///     Best-effort sync of the chapter's rows from its (just rewritten or never-rewritten)
    ///     marker after an image-filter removal. A failure is logged and reported on the filter
    ///     result; the archive and marker remain the source of truth.
    /// </summary>
    private async Task TrySyncChapterUpscaleRowsAfterRemovalAsync(
        int ownerChapterId,
        string markerPath,
        ImageFilterResult result
    )
    {
        if (_upscaleSyncService is null)
        {
            return;
        }

        try
        {
            ChapterUpscaleSyncResult syncResult = await _upscaleSyncService.SyncChapterAsync(
                ownerChapterId,
                markerPath
            );
            if (
                syncResult.Outcome
                is not (
                    ChapterUpscaleSyncOutcome.Synced
                    or ChapterUpscaleSyncOutcome.LegacyMarker
                    or ChapterUpscaleSyncOutcome.NoMarker
                )
            )
            {
                _logger.LogWarning(
                    "Chapter {ChapterId}'s marker sync after the image-filter removal concluded {Outcome}: {Error}",
                    ownerChapterId,
                    syncResult.Outcome,
                    syncResult.ErrorMessage
                );
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Failed to sync chapter {ChapterId}'s per-page rows after the image-filter removal; the archive and marker are intact.",
                ownerChapterId
            );
            result.ErrorMessages.Add(
                $"Error syncing chapter {ownerChapterId}'s upscale metadata after filtering: {ex.Message}"
            );
        }
    }

    /// <summary>
    ///     Clears the chapter's rows after a failed marker rewrite, so rows describing removed
    ///     pages cannot survive. Best effort: a failure is logged only.
    /// </summary>
    private async Task TryClearChapterUpscaleRowsAfterRemovalFailureAsync(
        int ownerChapterId,
        bool syncDatabase
    )
    {
        if (!syncDatabase || _upscaleMetadataService is null)
        {
            return;
        }

        try
        {
            await _upscaleMetadataService.ClearChapterPageMetadataAsync(ownerChapterId);
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Failed to clear chapter {ChapterId}'s per-page rows after a failed image-filter marker rewrite.",
                ownerChapterId
            );
        }
    }

    private bool EvaluateFilterTargets(
        OriginalArchiveIndex index,
        ImageFilterLibraryMutationScope scope,
        string originalCbzPath,
        string? upscaledCbzPath,
        ImageFilterResult result,
        string stage
    )
    {
        if (!ValidateScopeTargetContainment(scope, originalCbzPath, upscaledCbzPath, result, stage))
        {
            return false;
        }

        ArchiveDecision originalDecision = index.Evaluate(
            originalCbzPath,
            scope.OwnerChapterId,
            operationTargetsOwnOriginal: !scope.OriginalIsNewlyPlaced,
            _logger
        );
        if (originalDecision.Action != ArchiveMutationDecision.Proceed)
        {
            RefuseFilterMutation(
                result,
                $"the original archive '{originalCbzPath}' was refused {stage}: {originalDecision.Reason}"
            );
            return false;
        }

        if (!string.IsNullOrEmpty(upscaledCbzPath))
        {
            ArchiveDecision upscaledDecision = index.Evaluate(
                upscaledCbzPath!,
                scope.OwnerChapterId,
                operationTargetsOwnOriginal: false,
                _logger
            );
            if (upscaledDecision.Action != ArchiveMutationDecision.Proceed)
            {
                RefuseFilterMutation(
                    result,
                    $"the upscaled archive '{upscaledCbzPath}' was refused {stage}: {upscaledDecision.Reason}"
                );
                return false;
            }
        }

        return true;
    }

    private void RefuseFilterMutation(ImageFilterResult result, string reason)
    {
        _logger.LogWarning(
            "Refusing destructive image-filter rewrite: {Reason}. No archive was changed.",
            reason
        );
        result.ErrorMessages.Add($"Refusing image-filter rewrite: {reason}");
    }

    private static string?[] NormalizeRoots(IEnumerable<string?>? roots)
    {
        if (roots is null)
        {
            return [];
        }

        var distinct = new List<string?>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string? root in roots)
        {
            if (
                string.IsNullOrWhiteSpace(root)
                || !PhysicalPathResolver.TryNormalizeFullPath(root, out string normalized)
            )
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

    private static string?[] CollectLibraryMutationRoots(ImageFilterLibraryMutationScope scope)
    {
        var combined = new List<string?>();
        combined.AddRange(scope.LibraryRoots);
        combined.AddRange(scope.OriginalLibraryRoots);
        combined.AddRange(scope.UpscaledLibraryRoots);
        return NormalizeRoots(combined);
    }

    private static string[] NormalizeContainmentRoots(IEnumerable<string?>? roots)
    {
        if (roots is null)
        {
            return [];
        }

        var distinct = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string? root in roots)
        {
            if (
                string.IsNullOrWhiteSpace(root)
                || !PhysicalPathResolver.TryNormalizeFullPath(root, out string normalized)
            )
            {
                continue;
            }

            if (seen.Add(normalized))
            {
                distinct.Add(normalized);
            }
        }

        return distinct.ToArray();
    }

    private bool ValidateScopeTargetContainment(
        ImageFilterLibraryMutationScope scope,
        string originalCbzPath,
        string? upscaledCbzPath,
        ImageFilterResult result,
        string stage
    )
    {
        if (scope.Mode == ImageFilterMutationScopeMode.ScratchOutsideLibraryRoots)
        {
            return ValidateScratchTargetsOutsideLibraryRoots(
                scope,
                originalCbzPath,
                upscaledCbzPath,
                result,
                stage
            );
        }

        if (
            !ValidateLibraryRoleContainment(
                originalCbzPath,
                scope.OriginalLibraryRoots,
                "original",
                result,
                stage
            )
        )
        {
            return false;
        }

        if (
            !string.IsNullOrEmpty(upscaledCbzPath)
            && !ValidateLibraryRoleContainment(
                upscaledCbzPath!,
                scope.UpscaledLibraryRoots,
                "upscaled",
                result,
                stage
            )
        )
        {
            return false;
        }

        return true;
    }

    private bool ValidateLibraryRoleContainment(
        string archivePath,
        IEnumerable<string?>? roleRoots,
        string role,
        ImageFilterResult result,
        string stage
    )
    {
        string[] roots = NormalizeContainmentRoots(roleRoots);
        if (roots.Length == 0)
        {
            RefuseFilterMutation(
                result,
                $"no {role} library root is supplied to prove the {role} archive '{archivePath}' lies strictly inside a configured library root ({stage})"
            );
            return false;
        }

        if (
            !PhysicalPathResolver.TryNormalizeFullPath(archivePath, out string normalizedArchive)
            || !PhysicalPathResolver.TryResolvePhysicalPath(archivePath, out string resolvedArchive)
        )
        {
            RefuseFilterMutation(
                result,
                $"the {role} archive '{archivePath}' could not be normalized and symlink-resolved, so it cannot be proven strictly under a configured {role} library root ({stage})"
            );
            return false;
        }

        foreach (string root in roots)
        {
            if (
                !PhysicalPathResolver.TryNormalizeFullPath(root, out string normalizedRoot)
                || !PhysicalPathResolver.TryResolvePhysicalPath(root, out string resolvedRoot)
            )
            {
                RefuseFilterMutation(
                    result,
                    $"the configured {role} library root '{root}' could not be normalized and symlink-resolved, so the {role} archive '{archivePath}' cannot be proven strictly under it ({stage})"
                );
                return false;
            }

            if (
                ArchiveFileSafety.IsStrictlyUnderNormalizedDirectory(
                    normalizedArchive,
                    normalizedRoot
                )
                && ArchiveFileSafety.IsStrictlyUnderNormalizedDirectory(
                    resolvedArchive,
                    resolvedRoot
                )
            )
            {
                return true;
            }
        }

        RefuseFilterMutation(
            result,
            $"the {role} archive '{archivePath}' is not strictly under a configured {role} library root in both its normalized lexical path and its symlink-resolved physical path ({stage})"
        );
        return false;
    }

    private bool ValidateScratchTargetsOutsideLibraryRoots(
        ImageFilterLibraryMutationScope scope,
        string originalCbzPath,
        string? upscaledCbzPath,
        ImageFilterResult result,
        string stage
    )
    {
        string[] roots = NormalizeContainmentRoots(CollectLibraryMutationRoots(scope));
        if (roots.Length == 0)
        {
            RefuseFilterMutation(
                result,
                $"ingest scratch filtering requires at least one normalized library root to prove the rewritten archives lie outside every library root ({stage})"
            );
            return false;
        }

        if (
            !ValidateScratchPathOutsideLibraryRoots(
                originalCbzPath,
                roots,
                "original",
                result,
                stage
            )
        )
        {
            return false;
        }

        if (
            !string.IsNullOrEmpty(upscaledCbzPath)
            && !ValidateScratchPathOutsideLibraryRoots(
                upscaledCbzPath!,
                roots,
                "upscaled",
                result,
                stage
            )
        )
        {
            return false;
        }

        return true;
    }

    private bool ValidateScratchPathOutsideLibraryRoots(
        string archivePath,
        IReadOnlyCollection<string> roots,
        string role,
        ImageFilterResult result,
        string stage
    )
    {
        if (
            !PhysicalPathResolver.TryNormalizeFullPath(archivePath, out string normalizedArchive)
            || !PhysicalPathResolver.TryResolvePhysicalPath(archivePath, out string resolvedArchive)
        )
        {
            RefuseFilterMutation(
                result,
                $"the scratch {role} archive '{archivePath}' could not be normalized and symlink-resolved, so it cannot be proven outside every library root ({stage})"
            );
            return false;
        }

        foreach (string root in roots)
        {
            if (
                !PhysicalPathResolver.TryNormalizeFullPath(root, out string normalizedRoot)
                || !PhysicalPathResolver.TryResolvePhysicalPath(root, out string resolvedRoot)
            )
            {
                RefuseFilterMutation(
                    result,
                    $"library root '{root}' could not be normalized and symlink-resolved, so the scratch {role} archive '{archivePath}' cannot be proven outside it ({stage})"
                );
                return false;
            }

            if (
                ArchiveFileSafety.IsSameOrUnderNormalizedDirectory(
                    normalizedArchive,
                    normalizedRoot
                )
                || ArchiveFileSafety.IsSameOrUnderNormalizedDirectory(resolvedArchive, resolvedRoot)
            )
            {
                RefuseFilterMutation(
                    result,
                    $"the scratch {role} archive '{archivePath}' lies inside library root '{root}' in its normalized lexical path or its symlink-resolved physical path ({stage})"
                );
                return false;
            }
        }

        return true;
    }

    private static string? ValidateVersionedSnapshot(
        OriginalArchiveIndex? index,
        IReadOnlyCollection<string?> requiredRoots,
        LibraryMutationBatch? knownBatch = null
    ) => LibraryMutationValidation.ValidateVersionedSnapshot(index, requiredRoots, knownBatch);

    private static async Task<(
        OriginalArchiveIndex? Index,
        string? Failure
    )> LoadFreshOriginalsAsync(
        FreshOriginalArchiveIndexLoader loader,
        CancellationToken cancellationToken
    )
    {
        try
        {
            Task<OriginalArchiveIndex> task = loader(cancellationToken);
            if (task is null)
            {
                return (null, "the fresh original archive index loader returned no task");
            }

            return (await task.ConfigureAwait(false), null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (null, $"the fresh original archive index loader failed: {ex.Message}");
        }
    }

    public async Task<FilteredImage> CreateFilteredImageFromFileAsync(
        string imagePath,
        Library library,
        string? description = null,
        CancellationToken cancellationToken = default
    )
    {
        if (!File.Exists(imagePath))
        {
            throw new FileNotFoundException(_localizer["Error_ImageFileNotFound", imagePath]);
        }

        var imageBytes = await File.ReadAllBytesAsync(imagePath, cancellationToken);
        var fileName = Path.GetFileName(imagePath);
        var mimeType = GetMimeTypeFromExtension(Path.GetExtension(imagePath));

        return await CreateFilteredImageFromBytesInternalAsync(
            imageBytes,
            fileName,
            library,
            mimeType,
            description
        );
    }

    public async Task<FilteredImage> CreateFilteredImageFromCbzAsync(
        string cbzPath,
        string imageEntryName,
        Library library,
        string? description = null,
        CancellationToken cancellationToken = default
    )
    {
        if (!File.Exists(cbzPath))
        {
            throw new FileNotFoundException(_localizer["Error_CbzFileNotFound", cbzPath]);
        }

        // A filter added from a page of an upscaled archive must fingerprint the ORIGINAL page:
        // the upscaler shifts the perceptual hash and re-encodes the bytes, so hashing the upscaled
        // entry would produce a filter that only fuzzily matches original pages.
        ResolvedOriginalPage? original = await TryResolveOriginalArchivePageAsync(
            cbzPath,
            imageEntryName,
            library,
            cancellationToken
        );
        if (original is not null)
        {
            return await CreateFilteredImageFromBytesInternalAsync(
                original.Bytes,
                original.EntryName,
                library,
                original.MimeType,
                description
            );
        }

        await using ZipArchive archive = await ZipFile.OpenAsync(
            cbzPath,
            ZipArchiveMode.Read,
            cancellationToken
        );
        var entry = archive.GetEntry(imageEntryName);

        if (entry == null)
        {
            // Try to find by filename only
            var fileName = Path.GetFileName(imageEntryName);
            entry = archive.Entries.FirstOrDefault(e => Path.GetFileName(e.FullName) == fileName);
        }

        if (entry == null)
        {
            throw new ArgumentException($"Image entry '{imageEntryName}' not found in CBZ file");
        }

        await using Stream entryStream = await entry.OpenAsync(cancellationToken);
        using var memoryStream = new MemoryStream();
        await entryStream.CopyToAsync(memoryStream, cancellationToken);
        var imageBytes = memoryStream.ToArray();

        var mimeType = GetMimeTypeFromExtension(Path.GetExtension(entry.FullName));

        return await CreateFilteredImageFromBytesInternalAsync(
            imageBytes,
            entry.FullName,
            library,
            mimeType,
            description
        );
    }

    private sealed record ResolvedOriginalPage(string EntryName, byte[] Bytes, string? MimeType);

    /// <summary>
    ///     When <paramref name="cbzPath" /> lies strictly under the library's upscaled root,
    ///     maps the same relative path into <see cref="Library.NotUpscaledLibraryPath" /> and reads
    ///     the counterpart page from the original CBZ (exact entry name first, then filename stem
    ///     ignoring the extension - for example original <c>002.jpg</c> for upscaled
    ///     <c>002.avif</c>). Returns null for any path not under the upscaled root, for a missing
    ///     original archive/page, or on a read error, so the caller falls back to the supplied
    ///     archive bytes. Loose uploaded or otherwise unarchived upscaled files are never resolved.
    /// </summary>
    private async Task<ResolvedOriginalPage?> TryResolveOriginalArchivePageAsync(
        string cbzPath,
        string imageEntryName,
        Library library,
        CancellationToken cancellationToken
    )
    {
        if (
            string.IsNullOrWhiteSpace(library.UpscaledLibraryPath)
            || string.IsNullOrWhiteSpace(library.NotUpscaledLibraryPath)
        )
        {
            return null;
        }

        if (
            !PhysicalPathResolver.TryNormalizeFullPath(
                library.UpscaledLibraryPath,
                out string normalizedUpscaledRoot
            )
            || !PhysicalPathResolver.TryNormalizeFullPath(
                library.NotUpscaledLibraryPath,
                out string normalizedOriginalRoot
            )
            || !PhysicalPathResolver.TryNormalizeFullPath(cbzPath, out string normalizedCbzPath)
        )
        {
            return null;
        }

        if (
            !ArchiveFileSafety.IsStrictlyUnderNormalizedDirectory(
                normalizedCbzPath,
                normalizedUpscaledRoot
            )
        )
        {
            return null;
        }

        string relativeCbzPath = Path.GetRelativePath(normalizedUpscaledRoot, normalizedCbzPath);
        if (
            relativeCbzPath.StartsWith("..", StringComparison.Ordinal)
            || Path.IsPathRooted(relativeCbzPath)
        )
        {
            return null;
        }

        string originalCbzPath;
        try
        {
            originalCbzPath = Path.GetFullPath(
                Path.Combine(normalizedOriginalRoot, relativeCbzPath)
            );
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(
                ex,
                "Could not build the original CBZ path for upscaled archive {UpscaledCbz}; falling back to the supplied page bytes.",
                cbzPath
            );
            return null;
        }

        if (
            !ArchiveFileSafety.IsStrictlyUnderNormalizedDirectory(
                originalCbzPath,
                normalizedOriginalRoot
            )
        )
        {
            return null;
        }

        if (!File.Exists(originalCbzPath))
        {
            _logger.LogDebug(
                "Original CBZ {OriginalCbz} for upscaled archive {UpscaledCbz} does not exist; falling back to the supplied page bytes.",
                originalCbzPath,
                cbzPath
            );
            return null;
        }

        try
        {
            using ZipArchive originalArchive = ZipFile.OpenRead(originalCbzPath);
            ZipArchiveEntry? originalEntry = FilterArchiveEntries.FindPageEntry(
                originalArchive,
                imageEntryName,
                _logger
            );
            if (originalEntry is null)
            {
                _logger.LogWarning(
                    "Could not resolve the original page for upscaled entry {EntryName} in {UpscaledCbz}: no matching entry exists in {OriginalCbz}. Falling back to the supplied page bytes.",
                    imageEntryName,
                    cbzPath,
                    originalCbzPath
                );
                return null;
            }

            byte[] originalBytes = await FilterArchiveEntries.ReadEntryBytesAsync(
                originalEntry,
                cancellationToken
            );
            string originalEntryName = originalEntry.FullName;
            string? originalMimeType = GetMimeTypeFromExtension(
                Path.GetExtension(originalEntryName)
            );

            _logger.LogInformation(
                "Resolved image filter page {UpscaledEntryName} from upscaled archive {UpscaledCbz} to the original page {OriginalEntryName} in {OriginalCbz}.",
                imageEntryName,
                cbzPath,
                originalEntryName,
                originalCbzPath
            );

            return new ResolvedOriginalPage(originalEntryName, originalBytes, originalMimeType);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Failed to read the original page for upscaled entry {EntryName} from {OriginalCbz}; falling back to the supplied page bytes.",
                imageEntryName,
                originalCbzPath
            );
            return null;
        }
    }

    public Task<string> GenerateThumbnailBase64Async(byte[] imageBytes, int maxSize = 150)
    {
        try
        {
            // Load image using NetVips
            using var image = Image.NewFromBuffer(imageBytes);

            // Calculate new dimensions while maintaining aspect ratio
            var ratio = Math.Min((double)maxSize / image.Width, (double)maxSize / image.Height);
            var newWidth = (int)(image.Width * ratio);
            var newHeight = (int)(image.Height * ratio);

            // Resize the image
            var resizedImage = image.Resize(ratio);

            // Save as JPEG with quality 80
            var jpegBytes = resizedImage.WriteToBuffer(".jpg[Q=80]");

            return Task.FromResult(Convert.ToBase64String(jpegBytes));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error generating thumbnail");
            throw;
        }
    }

    public string CalculateContentHash(byte[] imageBytes)
    {
        return Convert.ToHexStringLower(MD5.HashData(imageBytes));
    }

    /// <summary>
    /// Calculates a perceptual hash using pHash algorithm. This hash is excellent for finding visually similar images
    /// even when they've been resized, recompressed, or slightly modified.
    /// </summary>
    /// <param name="imageBytes">The image data</param>
    /// <returns>Perceptual hash as ulong value</returns>
    public ulong CalculatePerceptualHash(byte[] imageBytes)
    {
        try
        {
            // Use NetVips-based implementation that maintains compatibility with existing database hashes
            ulong hash = _perceptualHasher.Hash(imageBytes, _logger);
            return hash; // Returns ulong directly
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Error calculating perceptual hash");
            throw;
        }
    }

    /// <inheritdoc />
    public PageFingerprint CalculatePageFingerprint(byte[] imageBytes)
    {
        try
        {
            // One decode feeds both the pHash and the coarse dense grid.
            using Image image = Image.NewFromBuffer(imageBytes);
            ulong perceptualHash = _perceptualHasher.Hash(image, _logger);
            byte[] coarseDescriptor = DenseImageDescriptorFactory.CreateCoarseDescriptor(image);
            return new PageFingerprint(perceptualHash, coarseDescriptor);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Error calculating page fingerprint");
            throw;
        }
    }

    /// <summary>
    /// Calculates the similarity between two perceptual hashes using NetVips implementation.
    /// Returns a value between 0.0 and 100.0 where 100.0 means identical images.
    /// </summary>
    /// <param name="hash1">First perceptual hash</param>
    /// <param name="hash2">Second perceptual hash</param>
    /// <returns>Similarity percentage (0-100)</returns>
    public double CalculateImageSimilarity(ulong hash1, ulong hash2)
    {
        try
        {
            return NetVipsPerceptualHash.CalculateSimilarity(hash1, hash2);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Error comparing perceptual hashes: {Hash1} vs {Hash2}",
                hash1,
                hash2
            );
            return 0.0;
        }
    }

    /// <summary>
    /// Legacy method for backward compatibility.
    /// Converts similarity percentage to Hamming distance approximation.
    /// </summary>
    /// <param name="hash1">First perceptual hash</param>
    /// <param name="hash2">Second perceptual hash</param>
    /// <returns>Approximate Hamming distance</returns>
    public int CalculateHammingDistance(ulong hash1, ulong hash2)
    {
        return NetVipsPerceptualHash.CalculateHammingDistance(hash1, hash2);
    }

    public async Task<FilteredImage> CreateFilteredImageFromBytesAsync(
        byte[] imageBytes,
        string fileName,
        Library library,
        string? mimeType = null,
        string? description = null
    )
    {
        return await CreateFilteredImageFromBytesInternalAsync(
            imageBytes,
            fileName,
            library,
            mimeType,
            description
        );
    }

    private async Task<FilteredImage> CreateFilteredImageFromBytesInternalAsync(
        byte[] imageBytes,
        string fileName,
        Library library,
        string? mimeType,
        string? description
    )
    {
        mimeType = ResolveMimeType(mimeType, fileName);
        string contentHash = CalculateContentHash(imageBytes);
        ulong perceptualHash = CalculatePerceptualHash(imageBytes);
        byte[] denseDescriptor = DenseDescriptorCodec.Encode(
            DenseImageDescriptorFactory.CreateFromImageBytes(imageBytes)
        );
        string thumbnailBase64 = await GenerateThumbnailBase64Async(imageBytes);

        return new FilteredImage
        {
            Library = library,
            LibraryId = library.Id,
            OriginalFileName = fileName,
            ThumbnailBase64 = thumbnailBase64,
            MimeType = mimeType,
            FileSizeBytes = imageBytes.Length,
            Description = description,
            ContentHash = contentHash,
            PerceptualHash = perceptualHash,
            // Computed from the real decoded page bytes supplied to this method.
            PerceptualHashProvenance = PerceptualHashProvenance.Original,
            DenseDescriptor = denseDescriptor,
            DateAdded = DateTime.UtcNow,
        };
    }

    /// <summary>
    ///     Keeps a valid image MIME type, otherwise infers one from <paramref name="fileName" />
    ///     and logs a warning. Note-like text (for example a user's description) must never be
    ///     stored in the MIME field.
    /// </summary>
    private string? ResolveMimeType(string? mimeType, string fileName)
    {
        if (string.IsNullOrWhiteSpace(mimeType))
        {
            return GetMimeTypeFromExtension(Path.GetExtension(fileName));
        }

        if (IsPlausibleImageMimeType(mimeType))
        {
            return mimeType.Trim();
        }

        string? inferred = GetMimeTypeFromExtension(Path.GetExtension(fileName));
        _logger.LogWarning(
            "Discarding non-MIME value '{InvalidMimeType}' supplied for {FileName}; inferred {InferredMimeType} from the file extension instead.",
            mimeType,
            fileName,
            inferred ?? "(unknown)"
        );
        return inferred;
    }

    private static bool IsPlausibleImageMimeType(string mimeType)
    {
        string trimmed = mimeType.Trim();
        if (!trimmed.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (trimmed.Any(char.IsWhiteSpace))
        {
            return false;
        }

        string subtype = trimmed["image/".Length..];
        return subtype.Length > 0 && !subtype.Contains('/');
    }

    private FilteredImage? FindMatchingFilter(
        byte[] imageBytes,
        string imageName,
        List<FilteredImage> filters,
        IReadOnlyList<PreparedPerceptualFilter> perceptualFilters,
        IReadOnlyList<PreparedDenseFilter> denseFilters
    )
    {
        // First try exact content hash matching (fastest)
        var contentHash = CalculateContentHash(imageBytes);
        var exactMatch = filters.FirstOrDefault(f => f.ContentHash == contentHash);
        if (exactMatch != null)
        {
            _logger.LogDebug(
                "Found exact content hash match for {ImageName}: {ContentHash}",
                imageName,
                contentHash
            );
            return exactMatch;
        }

        // Decode the entry once, lazily, only after an exact MD5 miss. The pHash, the Empty
        // check and the dense descriptor all reuse this image so an entry is decoded once, not
        // two or three times. Anything decoded here is disposed when this method returns; a
        // decode failure propagates to the per-entry catch as before.
        Image? decoded = null;
        byte[]? pageCoarse = null;
        Image GetDecoded()
        {
            if (decoded is null)
            {
                decoded = Image.NewFromBuffer(imageBytes);
            }

            return decoded;
        }

        byte[] GetPageCoarse()
        {
            if (pageCoarse is null)
            {
                pageCoarse = DenseImageDescriptorFactory.CreateCoarseDescriptor(GetDecoded());
            }

            return pageCoarse;
        }

        DenseImageClass GetPageClass() =>
            CoarseDescriptorCodec.TryReadHeader(GetPageCoarse().AsSpan(), out DenseImageClass cls)
                ? cls
                : DenseImageClass.Ordinary;

        try
        {
            ulong perceptualHash;
            try
            {
                perceptualHash = _perceptualHasher.Hash(GetDecoded(), _logger);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Error calculating perceptual hash");
                throw;
            }

            bool? pageIsEmpty = null;

            foreach (PreparedPerceptualFilter prepared in perceptualFilters)
            {
                FilteredImage filter = prepared.Filter;
                if (
                    ImageFilterMatchPolicy.TryMatchPerceptualHash(
                        perceptualHash,
                        prepared,
                        out int distance
                    )
                )
                {
                    pageIsEmpty ??= GetPageClass() == DenseImageClass.Empty;
                    if (pageIsEmpty.Value)
                    {
                        // A blank/information-free page must never be perceptually auto-deleted;
                        // only its exact MD5 match (checked above) may remove it. A flat image can
                        // still produce a popcount-32 pHash that collides across unrelated blanks.
                        _logger.LogDebug(
                            "Skipping perceptual hash match for {ImageName} against filter {FilterFileName}: page is information-free (Empty); only exact MD5 may remove it",
                            imageName,
                            filter.OriginalFileName
                        );
                        return null;
                    }

                    ulong filterHash = prepared.FilterHash!.Value;
                    var similarity = CalculateImageSimilarity(perceptualHash, filterHash);
                    _logger.LogInformation(
                        "Found perceptual hash match for {ImageName}: distance={Distance}, similarity={Similarity:F1}%, filter={FilterFileName}",
                        imageName,
                        distance,
                        similarity,
                        filter.OriginalFileName
                    );
                    return filter;
                }

                if (prepared.FilterHash is not ulong unrelatedFilterHash)
                {
                    continue;
                }

                if (filter.PerceptualHashProvenance == PerceptualHashProvenance.ThumbnailDerived)
                {
                    if (_logger.IsEnabled(LogLevel.Debug))
                    {
                        _logger.LogDebug(
                            "Skipping perceptual hash match for {ImageName} against filter {FilterFileName}: hash was derived from the lossy thumbnail and is not reliable (provenance={Provenance})",
                            imageName,
                            filter.OriginalFileName,
                            filter.PerceptualHashProvenance
                        );
                    }
                    continue;
                }

                if (_logger.IsEnabled(LogLevel.Debug))
                {
                    if (
                        !ImageFilterMatchPolicy.IsUsablePerceptualHash(perceptualHash)
                        || !prepared.IsHashUsable
                    )
                    {
                        _logger.LogDebug(
                            "Skipping perceptual hash match for {ImageName} against filter {FilterFileName}: degenerate hash (pagePopcount={PagePopcount}, filterPopcount={FilterPopcount})",
                            imageName,
                            filter.OriginalFileName,
                            System.Numerics.BitOperations.PopCount(perceptualHash),
                            System.Numerics.BitOperations.PopCount(unrelatedFilterHash)
                        );
                    }
                    else if (distance <= NearMatchLogMaxHammingDistance)
                    {
                        _logger.LogDebug(
                            "Near perceptual match for {ImageName}: distance={Distance}, filter={FilterFileName} (threshold: {Threshold})",
                            imageName,
                            distance,
                            filter.OriginalFileName,
                            ImageFilterMatchPolicy.MaxPerceptualHashHammingDistance
                        );
                    }
                }
            }

            // If no exact or perceptual hash match, verify against usable dense filter descriptors.
            // The coarse screen runs first on the same decoded image so the expensive 512/crop
            // grids are only built when at least one filter passes the screen.
            if (denseFilters.Count > 0)
            {
                byte[] pageCoarseBlob = GetPageCoarse();
                if (
                    !CoarseDescriptorCodec.TryReadHeader(
                        pageCoarseBlob.AsSpan(),
                        out DenseImageClass pageClass
                    )
                )
                {
                    _logger.LogDebug(
                        "Skipping dense filter matching for {ImageName}: page coarse descriptor is unreadable",
                        imageName
                    );
                }
                else if (pageClass == DenseImageClass.Empty)
                {
                    _logger.LogDebug(
                        "Skipping dense filter matching for {ImageName}: page is information-free (Empty); only exact MD5 may remove it",
                        imageName
                    );
                }
                else
                {
                    ReadOnlySpan<byte> pageCoarse16 = pageCoarseBlob.AsSpan(
                        CoarseDescriptorCodec.HeaderLength,
                        CoarseDescriptorCodec.Grid16Length
                    );
                    ByteGridStats pageStats = DenseImageMetrics.ComputeByteStats(pageCoarse16);
                    var candidateFilters = new List<PreparedDenseFilter>();
                    foreach (PreparedDenseFilter denseFilter in denseFilters)
                    {
                        if (
                            DenseImageMatchPolicy.IsCoarseCandidate(
                                pageClass,
                                pageCoarse16,
                                pageStats,
                                denseFilter.Descriptor.Class,
                                denseFilter.Descriptor.Coarse16Normalized,
                                out _
                            )
                        )
                        {
                            candidateFilters.Add(denseFilter);
                        }
                    }

                    if (candidateFilters.Count > 0)
                    {
                        DenseImageDescriptor pageDescriptor =
                            DenseImageDescriptorFactory.CreateFromImage(GetDecoded());
                        var preparedPage = new PreparedDenseDescriptor(pageDescriptor);
                        foreach (PreparedDenseFilter denseFilter in candidateFilters)
                        {
                            if (
                                DenseImageMatchPolicy.TryMatchDense(
                                    preparedPage,
                                    denseFilter.Descriptor,
                                    out DenseMatchResult match
                                )
                            )
                            {
                                _logger.LogInformation(
                                    "Found dense luminance match for {ImageName}: reason={Reason}, ncc512={GlobalNcc:F4}, tileNcc={TileNcc:F4}, grad={Gradient:F4}, cropNcc={CropNcc:F4}, collapse32={CollapseNcc:F4}, pageClass={PageClass}, filterClass={FilterClass}, filter={FilterFileName}",
                                    imageName,
                                    match.Reason,
                                    match.GlobalNcc512,
                                    match.TileNccMedian,
                                    match.GradientCosine,
                                    match.CropNcc,
                                    match.Collapse32Ncc,
                                    pageDescriptor.Class,
                                    denseFilter.Descriptor.Class,
                                    denseFilter.Filter.OriginalFileName
                                );
                                return denseFilter.Filter;
                            }

                            if (_logger.IsEnabled(LogLevel.Debug))
                            {
                                _logger.LogDebug(
                                    "Dense luminance mismatch for {ImageName} against filter {FilterFileName}: reason={Reason}, ncc512={GlobalNcc:F4}, tileNcc={TileNcc:F4}, grad={Gradient:F4}, cropNcc={CropNcc:F4}, collapse32={CollapseNcc:F4}",
                                    imageName,
                                    denseFilter.Filter.OriginalFileName,
                                    match.Reason,
                                    match.GlobalNcc512,
                                    match.TileNccMedian,
                                    match.GradientCosine,
                                    match.CropNcc,
                                    match.Collapse32Ncc
                                );
                            }
                        }
                    }
                }
            }

            _logger.LogDebug(
                "No matching filter found for {ImageName} (content hash: {ContentHash}, perceptual hash: {PerceptualHash})",
                imageName,
                contentHash,
                perceptualHash
            );
            return null;
        }
        finally
        {
            decoded?.Dispose();
        }
    }

    private static string? GetMimeTypeFromExtension(string extension)
    {
        return ImageConstants.GetMimeTypeFromExtension(extension);
    }
}
