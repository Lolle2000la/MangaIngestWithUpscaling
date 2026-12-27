using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.Integrations;
using MangaIngestWithUpscaling.Services.LibraryIntegrity;
using MangaIngestWithUpscaling.Services.MetadataHandling;
using MangaIngestWithUpscaling.Services.RepairServices;
using MangaIngestWithUpscaling.Services.Upscaling.LegacyColorRepair;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.ImageProcessing;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling.LegacyColorRepair;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;

/// <summary>
/// Task for repairing partially corrupted upscaled chapters by upscaling only missing pages
/// and removing extra pages, then merging them back into the existing CBZ.
/// </summary>
public class RepairUpscaleTask : BaseTask, IChapterTask
{
    public RepairUpscaleTask() { }

    public RepairUpscaleTask(Chapter chapter)
    {
        if (chapter.Manga == null)
        {
            throw new InvalidOperationException(
                $"Chapter {chapter.FileName} has no associated manga."
            );
        }

        if (chapter.Manga.EffectiveUpscalerProfile == null)
        {
            throw new InvalidOperationException(
                $"Chapter {chapter.FileName} of {chapter.Manga?.PrimaryTitle ?? "Unknown"} has no effective upscaler profile set."
            );
        }

        ChapterId = chapter.Id;
        UpscalerProfileId = chapter.Manga.EffectiveUpscalerProfile.Id;
    }

    public RepairUpscaleTask(Chapter chapter, UpscalerProfile profile)
    {
        ChapterId = chapter.Id;
        UpscalerProfileId = profile.Id;
    }

    public int UpscalerProfileId { get; set; }
    public int ChapterId { get; set; }

    public string FriendlyEntryName { get; set; } = string.Empty;

    /// <summary>
    ///     The pages a forced legacy colour-route repair must re-run, with the settings inferred
    ///     for them. Empty for an ordinary repair: the payload of a task written before this
    ///     feature deserializes to an empty list and null settings, which the repair execution
    ///     treats as "no forced pages".
    /// </summary>
    public List<ForcedRepairPage> ForcedPages { get; set; } = [];

    /// <summary>
    ///     The settings the forced repair runs with, or null when this task is not a forced
    ///     legacy colour-route repair.
    /// </summary>
    public ForcedRepairSettings? ForcedSettings { get; set; }

    public override int RetryFor { get; set; } = 3;

    public override async Task ProcessAsync(
        IServiceProvider services,
        CancellationToken cancellationToken
    )
    {
        var logger = services.GetRequiredService<ILogger<RepairUpscaleTask>>();
        var localizer = services.GetRequiredService<IStringLocalizer<RepairUpscaleTask>>();
        var dbContext = services.GetRequiredService<ApplicationDbContext>();
        var metadataChanger = services.GetRequiredService<IMangaMetadataChanger>();
        var metadataHandling = services.GetRequiredService<IMetadataHandlingService>();
        var chapterChangedNotifier = services.GetRequiredService<IChapterChangedNotifier>();

        // A forced legacy colour-route repair validates its payload before anything is read or
        // written: a corrupted or hand-edited payload must fail terminally without touching the
        // archives, and the failure is recorded so the chapter's repair state reflects it.
        bool hasForcedPages = ForcedPages.Count > 0;
        if (hasForcedPages)
        {
            string? forcedPayloadError = null;
            if (ForcedSettings is null)
            {
                forcedPayloadError = "the task carries forced pages but no forced repair settings";
            }
            else if (!ForcedSettings.TryValidate(out string? settingsError))
            {
                forcedPayloadError = settingsError;
            }
            else if (
                ForcedPages.Any(page =>
                    string.IsNullOrWhiteSpace(page.SourceEntryName)
                    || string.IsNullOrWhiteSpace(page.OutputEntryName)
                )
            )
            {
                forcedPayloadError = "a forced page is missing an archive entry name";
            }

            if (forcedPayloadError is not null)
            {
                string message =
                    $"Refusing to run the forced legacy colour-route repair for chapter {ChapterId}: {forcedPayloadError}. No files were modified.";
                logger.LogError(message);
                await MarkLegacyRepairFailedBestEffortAsync(
                    services,
                    logger,
                    ChapterId,
                    ForcedPages,
                    message
                );
                throw new InvalidOperationException(message);
            }
        }

        Chapter? chapter = await dbContext
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
                    .ThenInclude(l => l.UpscalerProfile)
            .Include(c => c.UpscalerProfile)
            .FirstOrDefaultAsync(c => c.Id == ChapterId, cancellationToken);
        UpscalerProfile? upscalerProfile = chapter?.UpscalerProfile
            ?? await dbContext.UpscalerProfiles.FirstOrDefaultAsync(
                c => c.Id == UpscalerProfileId,
                cancellationToken
            );

        if (chapter == null || (!hasForcedPages && upscalerProfile == null))
        {
            throw new InvalidOperationException(
                localizer[
                    "Error_ChapterOrProfileNotFound",
                    chapter?.RelativePath ?? "Not found",
                    upscalerProfile?.Name ?? "Not found",
                    UpscalerProfileId
                ]
            );
        }

        // The forced repair runs with the settings it inferred, never with the chapter's stored
        // profile: the transient profile is detached (Id 0) and is never persisted. An ordinary
        // repair keeps using the resolved chapter profile.
        UpscalerProfile effectiveProfile = hasForcedPages
            ? ForcedSettings!.ToProfile()
            : upscalerProfile!;

        // A rename, merge or library move can commit while the preflight waits for the mutation
        // gate. The preflight reloads the tracked chapter graph on each attempt and recomputes
        // paths, root/identity checks and protection decisions from those refreshed rows; the
        // refreshed values below are what the rest of the repair uses.
        OriginalArchivePreflightEvaluation<RepairPreflightResult> evaluation =
            await OriginalArchiveProtectionPreflight.EvaluateAsync(
                dbContext,
                token =>
                    OriginalArchiveProtectionPreflight.ReloadChapterGraphAsync(
                        dbContext,
                        chapter,
                        token
                    ),
                logger,
                EvaluatePreflightAsync,
                cancellationToken
            );

        if (!evaluation.Succeeded || evaluation.Index is null)
        {
            string refusalReason = evaluation.RefusalReason
                ?? OriginalArchiveProtectionPreflight.SessionUnavailableRefusalReason;
            string message =
                $"Refusing to repair chapter \"{chapter.FileName}\" of {chapter.Manga!.PrimaryTitle}: original archive protection refused the source or upscaled path: {refusalReason}. No files were modified.";
            logger.LogError(message);
            throw new InvalidOperationException(message);
        }

        RepairPreflightResult preflight = evaluation.Value;
        OriginalArchiveIndex protectedOriginals = evaluation.Index;
        string upscaleTargetPath = preflight.UpscaleTargetPath;
        string currentStoragePath = preflight.CurrentStoragePath;
        ArchiveDecision sourceProtection = preflight.SourceProtection;
        ArchiveDecision targetProtection = preflight.TargetProtection;

        if (preflight.RootDecision.Action != ArchiveMutationDecision.Proceed)
        {
            string message =
                $"Refusing to repair chapter \"{chapter.FileName}\" of {chapter.Manga!.PrimaryTitle}: {preflight.RootDecision.Reason}. No files were modified.";
            logger.LogError(message);
            throw new InvalidOperationException(message);
        }

        // A symlinked directory/file inside a distinct upscaled root can still make the target
        // resolve to the original archive; refuse before analysis or repair can touch either path.
        if (preflight.ChapterIdentity != PathIdentity.Different)
        {
            string message =
                $"Refusing to repair chapter \"{chapter.FileName}\" of {chapter.Manga!.PrimaryTitle}: the upscaled path '{upscaleTargetPath}' is not verified as physically distinct from the original archive '{currentStoragePath}' ({preflight.ChapterIdentity}). No files were modified.";
            logger.LogError(message);
            throw new InvalidOperationException(message);
        }

        if (
            sourceProtection.Action != ArchiveMutationDecision.Proceed
            || targetProtection.Action != ArchiveMutationDecision.Proceed
        )
        {
            string refusalReason =
                sourceProtection.Action != ArchiveMutationDecision.Proceed
                    ? sourceProtection.Reason
                    : targetProtection.Reason;
            string message =
                $"Refusing to repair chapter \"{chapter.FileName}\" of {chapter.Manga!.PrimaryTitle}: original archive protection refused the source or upscaled path: {refusalReason}. No files were modified.";
            logger.LogError(message);
            throw new InvalidOperationException(message);
        }

        async Task<RepairPreflightResult> EvaluatePreflightAsync(
            OriginalArchiveIndex index,
            Library refreshedLibrary,
            CancellationToken token
        )
        {
            token.ThrowIfCancellationRequested();
            Library currentLibrary = chapter.Manga?.Library ?? refreshedLibrary;
            string? currentTargetPath = chapter.UpscaledFullPath;
            if (currentTargetPath is null)
            {
                throw new InvalidOperationException(
                    localizer[
                        "Error_UpscaledLibraryPathNotSet",
                        currentLibrary.Name ?? "Unknown",
                        currentLibrary.Id
                    ]
                );
            }

            string currentSourcePath = chapter.NotUpscaledFullPath;
            ArchiveDecision rootDecision = await ArchiveFileSafety.EvaluateLibraryRootAliasesAsync(
                currentLibrary.NotUpscaledLibraryPath,
                currentLibrary.UpscaledLibraryPath,
                logger,
                token
            );
            PathIdentity chapterIdentity = ArchiveFileSafety.ClassifyPathIdentity(
                currentSourcePath,
                currentTargetPath
            );
            ArchiveDecision sourceDecision;
            ArchiveDecision targetDecision;
            if (
                rootDecision.Action != ArchiveMutationDecision.Proceed
                || chapterIdentity != PathIdentity.Different
            )
            {
                sourceDecision = new ArchiveDecision(
                    ArchiveMutationDecision.Refuse,
                    rootDecision.Action != ArchiveMutationDecision.Proceed
                        ? rootDecision.Reason
                        : "source and target paths are not verified as physically distinct"
                );
                targetDecision = sourceDecision;
            }
            else
            {
                sourceDecision = index.Evaluate(
                    currentSourcePath,
                    chapter.Id,
                    operationTargetsOwnOriginal: true,
                    logger
                );
                targetDecision =
                    sourceDecision.Action == ArchiveMutationDecision.Proceed
                        ? index.Evaluate(
                            currentTargetPath,
                            chapter.Id,
                            operationTargetsOwnOriginal: false,
                            logger
                        )
                        : sourceDecision;
            }

            return new RepairPreflightResult(
                currentLibrary,
                currentSourcePath,
                currentTargetPath,
                rootDecision,
                chapterIdentity,
                sourceDecision,
                targetDecision
            );
        }

        if (!File.Exists(currentStoragePath))
        {
            // A missing source cannot be repaired. AnalyzePageDifferencesAsync treats it as an empty
            // archive, so every upscaled page would look like an extra page and the repair would
            // rebuild the upscaled CBZ from nothing. Fail terminally without touching that file.
            throw new FileNotFoundException(
                $"The source archive for chapter \"{chapter.FileName}\" is missing: {currentStoragePath}"
            );
        }

        // A forced repair acts only against the exact archive pair the analyzer fingerprinted, and
        // only through an upscaler that can apply the inferred preprocessing settings. Both checks
        // run before any archive is read for repair, so a stale decision or an unsuitable upscaler
        // fails without a single byte being written.
        if (hasForcedPages)
        {
            string? currentFingerprint = LegacyColorRepairFingerprint.Compute(
                currentStoragePath,
                upscaleTargetPath
            );
            if (
                !string.Equals(
                    currentFingerprint,
                    ForcedSettings!.ArchiveFingerprint,
                    StringComparison.Ordinal
                )
            )
            {
                string message =
                    $"Refusing to run the forced legacy colour-route repair for chapter \"{chapter.FileName}\" of {chapter.Manga!.PrimaryTitle}: the archive pair changed since the repair was queued (fingerprint mismatch). No files were modified.";
                logger.LogError(message);
                await MarkLegacyRepairFailedBestEffortAsync(
                    services,
                    logger,
                    chapter.Id,
                    ForcedPages,
                    message
                );
                throw new InvalidDataException(message);
            }

            if (services.GetRequiredService<IUpscaler>() is not IPreprocessingOverrideUpscaler)
            {
                string message =
                    $"Refusing to run the forced legacy colour-route repair for chapter \"{chapter.FileName}\" of {chapter.Manga!.PrimaryTitle}: the registered upscaler does not support preprocessing overrides. No files were modified.";
                logger.LogError(message);
                await MarkLegacyRepairFailedBestEffortAsync(
                    services,
                    logger,
                    chapter.Id,
                    ForcedPages,
                    message
                );
                throw new InvalidOperationException(message);
            }
        }

        logger.LogInformation(
            "Starting repair of chapter \"{chapterFileName}\" of {seriesTitle}",
            chapter.FileName,
            chapter.Manga!.PrimaryTitle
        );

        // Analyze what pages need repair
        PageDifferenceResult differences = await metadataHandling.AnalyzePageDifferencesAsync(
            currentStoragePath,
            upscaleTargetPath
        );

        if (differences.Corrupt)
        {
            // A malformed archive reports no missing pages; returning here would mark a corrupt source
            // as successfully repaired. Fail terminally instead.
            string message = $"The source archive for chapter \"{chapter.FileName}\" is corrupt.";
            if (hasForcedPages)
            {
                // The queued forced pages must not stay Queued behind a terminal failure:
                // record the failure on them and the state row first.
                await MarkLegacyRepairFailedBestEffortAsync(
                    services,
                    logger,
                    chapter.Id,
                    ForcedPages,
                    message
                );
            }
            throw new InvalidDataException(message);
        }

        if (differences.ReadFailed)
        {
            // The local path has no requeue signal; fail rather than silently completing the repair.
            string message =
                $"Could not read the source archive for chapter \"{chapter.FileName}\".";
            if (hasForcedPages)
            {
                await MarkLegacyRepairFailedBestEffortAsync(
                    services,
                    logger,
                    chapter.Id,
                    ForcedPages,
                    message
                );
            }
            throw new IOException(message);
        }

        // A forced page can be present in both archives, so the raw difference above may not list
        // it. Resolve the forced pages against the archive pair and let the effective difference
        // drive the repair below.
        IReadOnlyCollection<string> forcedStems = [];
        if (hasForcedPages)
        {
            RepairPageSelectionResult selection = await RepairPageSelection.ResolveAsync(
                differences,
                currentStoragePath,
                upscaleTargetPath,
                ForcedPages,
                cancellationToken
            );

            if (selection.FailureReason is not null)
            {
                string message =
                    $"Refusing to run the forced legacy colour-route repair for chapter \"{chapter.FileName}\" of {chapter.Manga!.PrimaryTitle}: {selection.FailureReason}. No files were modified.";
                logger.LogError(message);
                await MarkLegacyRepairFailedBestEffortAsync(
                    services,
                    logger,
                    chapter.Id,
                    ForcedPages,
                    message
                );
                throw new InvalidDataException(message);
            }

            differences = selection.Differences;
            forcedStems = selection.ForcedStems;

            // Re-check after the forced-page resolution: reading the archives can itself reveal
            // corruption or a transient read failure that the raw analysis did not see.
            if (differences.Corrupt)
            {
                // A malformed archive reports no missing pages; returning here would mark a corrupt source
                // as successfully repaired. Fail terminally instead.
                string message =
                    $"The source archive for chapter \"{chapter.FileName}\" is corrupt.";
                await MarkLegacyRepairFailedBestEffortAsync(
                    services,
                    logger,
                    chapter.Id,
                    ForcedPages,
                    message
                );
                throw new InvalidDataException(message);
            }

            if (differences.ReadFailed)
            {
                // The local path has no requeue signal; fail rather than silently completing the repair.
                string message =
                    $"Could not read the source archive for chapter \"{chapter.FileName}\".";
                await MarkLegacyRepairFailedBestEffortAsync(
                    services,
                    logger,
                    chapter.Id,
                    ForcedPages,
                    message
                );
                throw new IOException(message);
            }
        }

        if (differences.AreEqual)
        {
            logger.LogInformation(
                "Chapter \"{chapterFileName}\" of {seriesTitle} no longer needs repair",
                chapter.FileName,
                chapter.Manga.PrimaryTitle
            );
            return;
        }

        var upscaler = services.GetRequiredService<IUpscaler>();
        var repairService = services.GetRequiredService<IRepairService>();
        // Hand the pre-flight protectedOriginals index to the merge instead of reloading here:
        // everything between the pre-flight load and the merge is read-only analysis, and the
        // merge session re-validates the snapshot under the held library gate, reloading fresh
        // through freshOriginalsLoader when it went stale, incomplete or unversioned meanwhile.
        try
        {
            Library library = chapter.Manga!.Library;
            string?[] libraryRoots = [library.NotUpscaledLibraryPath, library.UpscaledLibraryPath];
            Func<OriginalArchiveIndex?> freshOriginalsLoader = () =>
                OriginalArchiveIndex
                    .LoadForLibraryAsync(dbContext, library, CancellationToken.None)
                    .GetAwaiter()
                    .GetResult();
            await PerformRepair(
                upscaler,
                repairService,
                currentStoragePath,
                upscaleTargetPath,
                effectiveProfile,
                differences,
                forcedStems,
                hasForcedPages ? ForcedSettings!.ToPreprocessingOptions() : null,
                logger,
                cancellationToken,
                protectedOriginals!,
                chapter.Id,
                libraryRoots,
                freshOriginalsLoader
            );
            if (hasForcedPages)
            {
                // Record the repair against the pair it produced; the state row is bookkeeping,
                // so a failure here must not undo the already-committed repair.
                await MarkLegacyRepairRepairedBestEffortAsync(
                    services,
                    logger,
                    chapter.Id,
                    ForcedPages,
                    currentStoragePath,
                    upscaleTargetPath
                );
            }
            _ = chapterChangedNotifier.Notify(chapter, true);
        }
        catch (Exception ex)
        {
            // Do not delete the upscaled file. The final merge is atomic, so the destination is
            // either the fully repaired archive or the untouched original; deleting it here would
            // destroy the user's only copy. Let the integrity checker decide what to do.
            logger.LogError(
                ex,
                "Repair of chapter \"{chapterFileName}\" of {seriesTitle} failed",
                chapter.FileName,
                chapter.Manga.PrimaryTitle
            );

            if (hasForcedPages)
            {
                await MarkLegacyRepairFailedBestEffortAsync(
                    services,
                    logger,
                    chapter.Id,
                    ForcedPages,
                    ex.Message
                );
            }

            throw;
        }

        // Reload chapter, manga and library from db in case the row, title or library changed.
        await OriginalArchiveProtectionPreflight.ReloadChapterGraphAsync(
            dbContext,
            chapter,
            cancellationToken
        );

        // Apply any title changes
        try
        {
            await metadataChanger.ApplyMangaTitleToUpscaledAsync(
                chapter,
                chapter.Manga.PrimaryTitle,
                upscaleTargetPath
            );
        }
        catch (Exception ex)
        {
            // The repair itself already committed the repaired archive; metadata application failing
            // must not delete or roll back those files. Leave them for integrity recovery instead.
            logger.LogError(
                ex,
                "Repair of chapter \"{chapterFileName}\" of {seriesTitle} succeeded but applying the upscaled title metadata failed; preserving the repaired archive for integrity recovery.",
                chapter.FileName,
                chapter.Manga.PrimaryTitle
            );
            try
            {
                ITaskQueue? taskQueue = services.GetService<ITaskQueue>();
                await LibraryIntegrityRecoveryScheduler.TryEnqueueAsync(
                    dbContext,
                    taskQueue,
                    chapter.Manga.Library,
                    logger
                );
            }
            catch (Exception recoveryEx)
            {
                logger.LogWarning(
                    recoveryEx,
                    "Could not schedule library integrity recovery for library {LibraryId} after metadata application failed for chapter {ChapterId}.",
                    chapter.Manga.Library.Id,
                    chapter.Id
                );
            }
        }
    }

    private sealed record RepairPreflightResult(
        Library OriginalLibrary,
        string CurrentStoragePath,
        string UpscaleTargetPath,
        ArchiveDecision RootDecision,
        PathIdentity ChapterIdentity,
        ArchiveDecision SourceProtection,
        ArchiveDecision TargetProtection
    );

    /// <summary>
    ///     Records a failed forced repair on the chapter's legacy colour-route state. The state
    ///     row is bookkeeping only: when the service is not registered or the write fails, the
    ///     failure is logged and swallowed so the repair's own exception still surfaces.
    /// </summary>
    private static async Task MarkLegacyRepairFailedBestEffortAsync(
        IServiceProvider services,
        ILogger logger,
        int chapterId,
        IReadOnlyCollection<ForcedRepairPage> forcedPages,
        string failureMessage
    )
    {
        try
        {
            ILegacyColorRepairStateService? stateService =
                services.GetService<ILegacyColorRepairStateService>();
            if (stateService is null)
            {
                return;
            }

            await stateService.MarkFailedAsync(
                chapterId,
                forcedPages.Select(page => page.OutputEntryName).ToList(),
                failureMessage,
                CancellationToken.None
            );
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Could not record the failed legacy colour-route repair for chapter {ChapterId}.",
                chapterId
            );
        }
    }

    /// <summary>
    ///     Records a completed forced repair on the chapter's legacy colour-route state, re-
    ///     fingerprinting the pair the repair just produced. Bookkeeping only: a failure is
    ///     logged and swallowed so the committed repair is not reported as failed.
    /// </summary>
    private static async Task MarkLegacyRepairRepairedBestEffortAsync(
        IServiceProvider services,
        ILogger logger,
        int chapterId,
        IReadOnlyCollection<ForcedRepairPage> forcedPages,
        string sourceArchivePath,
        string upscaledArchivePath
    )
    {
        try
        {
            ILegacyColorRepairStateService? stateService =
                services.GetService<ILegacyColorRepairStateService>();
            if (stateService is null)
            {
                return;
            }

            await stateService.MarkRepairedAsync(
                chapterId,
                forcedPages.Select(page => page.OutputEntryName).ToList(),
                LegacyColorRepairFingerprint.Compute(sourceArchivePath, upscaledArchivePath),
                CancellationToken.None
            );
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Could not record the completed legacy colour-route repair for chapter {ChapterId}.",
                chapterId
            );
        }
    }

    private async Task PerformRepair(
        IUpscaler upscaler,
        IRepairService repairService,
        string originalPath,
        string upscaledPath,
        UpscalerProfile profile,
        PageDifferenceResult differences,
        IReadOnlyCollection<string> forcedStems,
        ImagePreprocessingOptions? forcedPreprocessing,
        ILogger logger,
        CancellationToken cancellationToken,
        OriginalArchiveIndex protectedOriginals,
        int ownerChapterId,
        IReadOnlyCollection<string?> libraryRoots,
        Func<OriginalArchiveIndex?> freshOriginalsLoader
    )
    {
        var repairContext = repairService.PrepareRepairContext(
            differences,
            originalPath,
            upscaledPath,
            logger,
            forcedReupscaleStems: forcedStems
        );

        try
        {
            // Only upscale if there are missing pages
            if (differences.MissingPages.Count > 0)
            {
                // Update progress for missing pages upscaling
                Progress.Total = differences.MissingPages.Count;
                Progress.Current = 0;
                // Progress.ProgressUnit = "pages";
                // Progress.StatusMessage = "Upscaling missing pages";

                var reporter = new Progress<UpscaleProgress>(p =>
                {
                    if (p.Total.HasValue)
                    {
                        Progress.Total = p.Total.Value;
                    }

                    if (p.Current.HasValue)
                    {
                        Progress.Current = p.Current.Value;
                    }
                });

                // Use the repair service for batch processing
                await UpscaleFolderContents(
                    upscaler,
                    repairService,
                    repairContext,
                    profile,
                    forcedStems,
                    forcedPreprocessing,
                    reporter,
                    logger,
                    cancellationToken
                );
            }

            // Update progress for final packaging
            // Progress.StatusMessage = "Packaging repaired CBZ";

            // Use the repair service to merge results
            repairService.MergeRepairResults(
                repairContext,
                upscaledPath,
                logger,
                protectedOriginals,
                ownerChapterId,
                libraryRoots,
                freshOriginalsLoader,
                profile
            );

            logger.LogInformation(
                "Successfully repaired chapter with {missingCount} missing pages and {extraCount} extra pages removed",
                differences.MissingPages.Count,
                differences.ExtraPages.Count
            );
        }
        finally
        {
            repairContext.Dispose();
        }
    }

    private async Task UpscaleFolderContents(
        IUpscaler upscaler,
        IRepairService repairService,
        RepairContext repairContext,
        UpscalerProfile profile,
        IReadOnlyCollection<string> forcedStems,
        ImagePreprocessingOptions? forcedPreprocessing,
        IProgress<UpscaleProgress> progress,
        ILogger logger,
        CancellationToken cancellationToken
    )
    {
        // Get all missing pages directory for batch processing
        string tempMissingDir = Path.Combine(repairContext.WorkDirectory, "missing");

        // Basic progress info before starting batch upscale
        progress.Report(
            new UpscaleProgress(
                null,
                0,
                "Upscaling missing pages (batch)",
                "Preparing batch upscale"
            )
        );

        // Create batch CBZ using the repair service
        if (repairContext.HasMissingPages)
        {
            if (forcedStems.Count > 0)
            {
                // The forced branch runs exactly the preprocessing settings the repair inferred,
                // bypassing the shared configuration; ProcessAsync has already verified the
                // registered upscaler supports the override.
                IPreprocessingOverrideUpscaler overrideUpscaler =
                    upscaler as IPreprocessingOverrideUpscaler
                    ?? throw new InvalidOperationException(
                        "The registered upscaler does not support preprocessing overrides, which the forced legacy colour-route repair requires."
                    );

                // The same spool shape as the metadata branch: a fresh run key keeps this
                // repair's page spool independent, the fingerprint pins the batch's source bytes.
                string sourceFingerprint = await ContentHash.ComputeSha256HexAsync(
                    repairContext.MissingPagesCbz,
                    cancellationToken
                );
                await overrideUpscaler.UpscaleWithMetadataAsync(
                    repairContext.MissingPagesCbz,
                    repairContext.UpscaledMissingCbz,
                    profile,
                    forcedPreprocessing
                        ?? throw new InvalidOperationException(
                            "A forced repair requires its inferred preprocessing settings."
                        ),
                    progress,
                    new PageUpscaleSpoolContext(
                        $"repair-{Guid.NewGuid():N}",
                        sourceFingerprint,
                        DestinationIdentity: repairContext.UpscaledMissingCbz,
                        SourcePath: repairContext.MissingPagesCbz
                    ),
                    cancellationToken
                );
            }
            else if (upscaler is IUpscalerWithMetadata metadataUpscaler)
            {
                // The metadata overload writes the same output archive and additionally stamps
                // the full per-page marker the repair merge reads back. A fresh spool task key
                // keeps this repair run's page spool independent of any earlier run's; the
                // fingerprint pins the batch's source bytes.
                string sourceFingerprint = await ContentHash.ComputeSha256HexAsync(
                    repairContext.MissingPagesCbz,
                    cancellationToken
                );
                await metadataUpscaler.UpscaleWithMetadataAsync(
                    repairContext.MissingPagesCbz,
                    repairContext.UpscaledMissingCbz,
                    profile,
                    progress,
                    new PageUpscaleSpoolContext(
                        $"repair-{Guid.NewGuid():N}",
                        sourceFingerprint,
                        DestinationIdentity: repairContext.UpscaledMissingCbz,
                        SourcePath: repairContext.MissingPagesCbz
                    ),
                    cancellationToken
                );
            }
            else
            {
                // Use the repair service method which handles CBZ creation internally
                await upscaler.Upscale(
                    repairContext.MissingPagesCbz,
                    repairContext.UpscaledMissingCbz,
                    profile,
                    cancellationToken
                );
            }

            // Process results using the repair service
            string tempUpscaledMissingDir = Path.Combine(
                repairContext.WorkDirectory,
                "upscaled_missing"
            );
            await repairService.ProcessBatchUpscaleResults(
                repairContext.UpscaledMissingCbz,
                tempUpscaledMissingDir,
                Directory.GetFiles(tempMissingDir).Length,
                progress,
                logger,
                cancellationToken
            );

            // Copy the extracted files to the upscaled directory
            foreach (var upscaledFile in Directory.GetFiles(tempUpscaledMissingDir))
            {
                var destFile = Path.Combine(
                    repairContext.UpscaledDirectory,
                    Path.GetFileName(upscaledFile)
                );
                File.Copy(upscaledFile, destFile, true);
                logger.LogDebug("Added repaired page: {fileName}", Path.GetFileName(upscaledFile));
            }
        }
    }
}
