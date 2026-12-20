using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.Analysis;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.ChapterManagement;
using MangaIngestWithUpscaling.Services.Integrations;
using MangaIngestWithUpscaling.Services.LibraryIntegrity;
using MangaIngestWithUpscaling.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Data.Analysis;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.Analysis;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;

namespace MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;

public class UpscaleTask : BaseTask, IChapterTask
{
    public UpscaleTask() { }

    public UpscaleTask(Chapter chapter)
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

    public UpscaleTask(Chapter chapter, UpscalerProfile profile)
    {
        ChapterId = chapter.Id;
        UpscalerProfileId = profile.Id;
    }

    public int UpscalerProfileId { get; set; }
    public int ChapterId { get; set; }

    public string FriendlyEntryName { get; set; } = string.Empty;

    public bool UpdateIfProfileNew { get; set; } = false;

    public override int RetryFor { get; set; } = 3;

    public override async Task ProcessAsync(
        IServiceProvider services,
        CancellationToken cancellationToken
    )
    {
        var logger = services.GetRequiredService<ILogger<UpscaleTask>>();
        var localizer = services.GetRequiredService<IStringLocalizer<UpscaleTask>>();
        var dbContext = services.GetRequiredService<ApplicationDbContext>();
        var metadataHandling = services.GetRequiredService<IMetadataHandlingService>();
        var fileSystem = services.GetService<IFileSystem>() ?? new GenericFileSystem();
        var chapterChangedNotifier = services.GetRequiredService<IChapterChangedNotifier>();

        Chapter? chapter = await dbContext
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
                    .ThenInclude(l => l.UpscalerProfile)
            .Include(c => c.UpscalerProfile)
            .FirstOrDefaultAsync(c => c.Id == ChapterId, cancellationToken);
        UpscalerProfile? upscalerProfile = await dbContext.UpscalerProfiles.FirstOrDefaultAsync(
            c => c.Id == UpscalerProfileId,
            cancellationToken
        );

        if (chapter == null || upscalerProfile == null)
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

        if (string.IsNullOrWhiteSpace(chapter.Manga?.Library?.UpscaledLibraryPath))
        {
            throw new InvalidOperationException(
                localizer[
                    "Error_UpscaledLibraryPathNotSet",
                    chapter.Manga?.Library?.Name ?? "Unknown",
                    chapter.Manga?.Library?.Id ?? -1
                ]
            );
        }

        string upscaleTargetPath = Path.Combine(
            chapter.Manga.Library.UpscaledLibraryPath,
            chapter.RelativePath
        );
        string currentStoragePath = Path.Combine(
            chapter.Manga.Library.NotUpscaledLibraryPath,
            chapter.RelativePath
        );
        Library originalLibrary = chapter.Manga.Library;
        bool targetExistedBeforeRun =
            File.Exists(upscaleTargetPath) || fileSystem.FileExists(upscaleTargetPath);

        ArchiveDecision rootDecision = await ArchiveFileSafety.EvaluateLibraryRootAliasesAsync(
            chapter.Manga.Library.NotUpscaledLibraryPath,
            chapter.Manga.Library.UpscaledLibraryPath,
            logger,
            cancellationToken
        );
        if (rootDecision.Action != ArchiveMutationDecision.Proceed)
        {
            string message =
                $"Refusing to upscale chapter \"{chapter.FileName}\" of {chapter.Manga.PrimaryTitle}: {rootDecision.Reason}. The original archive must not be overwritten.";
            logger.LogError(message);
            throw new InvalidOperationException(message);
        }

        if (
            ArchiveFileSafety.ClassifyPathIdentity(currentStoragePath, upscaleTargetPath)
            != PathIdentity.Different
        )
        {
            string message =
                $"Refusing to upscale chapter \"{chapter.FileName}\" of {chapter.Manga.PrimaryTitle}: source {currentStoragePath} and target {upscaleTargetPath} resolve to the same physical file (equal, aliased or unverifiable paths). The original archive must not be overwritten.";
            logger.LogError(message);
            throw new InvalidOperationException(message);
        }

        OriginalArchiveIndex protectedOriginals = await OriginalArchiveIndex.LoadForLibraryAsync(
            dbContext,
            chapter.Manga.Library,
            cancellationToken
        );
        ArchiveDecision sourceProtection = protectedOriginals.Evaluate(
            currentStoragePath,
            chapter.Id,
            operationTargetsOwnOriginal: true,
            logger
        );
        ArchiveDecision targetProtection =
            sourceProtection.Action == ArchiveMutationDecision.Proceed
                ? protectedOriginals.Evaluate(
                    upscaleTargetPath,
                    chapter.Id,
                    operationTargetsOwnOriginal: false,
                    logger
                )
                : sourceProtection;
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
                $"Refusing to upscale chapter \"{chapter.FileName}\" of {chapter.Manga.PrimaryTitle}: the source or upscale target was refused by original archive protection: {refusalReason}. The original archive must not be overwritten.";
            logger.LogError(message);
            throw new InvalidOperationException(message);
        }

        // Await any preprocessed input the prefetch pipeline produced for this chapter.
        // Returns null (fall back to inline preprocessing) when no prefetch was started.
        var preprocessedCache = services.GetRequiredService<IPreprocessedInputCache>();
        using IPreprocessedInput? preprocessed = await preprocessedCache.TakeAsync(
            ChapterId,
            cancellationToken
        );

        if (
            chapter.IsUpscaled
            && (!UpdateIfProfileNew || chapter.UpscalerProfile?.Id == upscalerProfile.Id)
        )
        {
            if (await metadataHandling.PagesEqualAsync(currentStoragePath, upscaleTargetPath))
            {
                logger.LogInformation(
                    "Chapter \"{chapterFileName}\" of {seriesTitle} is already upscaled with {upscalerProfileName}",
                    chapter.FileName,
                    chapter.Manga.PrimaryTitle,
                    upscalerProfile.Name
                );
                return;
            }
        }

        // Check if splits are detected but not applied
        var splitState = await dbContext.ChapterSplitProcessingStates.FirstOrDefaultAsync(
            s => s.ChapterId == ChapterId,
            cancellationToken
        );

        // If splits were just applied, and we have an upscaled file, check if it's valid. The apply
        // itself never writes the upscaled file: it commits the split original and enqueues a
        // RepairUpscaleTask, which upscales only the pages the split renamed. When that repair has
        // already run the pages match, and upscaling the whole chapter here would redo all of it.
        if (
            splitState != null
            && splitState.Status == SplitProcessingStatus.Applied
            && splitState.LastAppliedDetectorVersion
                == SplitDetectionService.CURRENT_DETECTOR_VERSION
            && File.Exists(upscaleTargetPath)
        )
        {
            if (await metadataHandling.PagesEqualAsync(currentStoragePath, upscaleTargetPath))
            {
                logger.LogInformation(
                    "Skipping upscale for {Chapter} as splits were just applied and files match.",
                    chapter.FileName
                );
                return;
            }
        }

        if (
            splitState != null
            && splitState.Status == SplitProcessingStatus.Detected
            && splitState.LastAppliedDetectorVersion < splitState.LastProcessedDetectorVersion
        )
        {
            // Check if there are actually any findings
            var hasFindings = await dbContext.StripSplitFindings.AnyAsync(
                f =>
                    f.ChapterId == ChapterId
                    && f.DetectorVersion == splitState.LastProcessedDetectorVersion,
                cancellationToken
            );

            if (hasFindings)
            {
                throw new InvalidOperationException(
                    $"Chapter {chapter.FileName} has pending splits detected. Please apply splits before upscaling."
                );
            }
        }

        IReadOnlyCollection<string> ownedSeriesTitles =
            await MangaOwnership.LoadOwnedSeriesTitlesAsync(
                dbContext,
                chapter,
                logger,
                cancellationToken
            );

        bool FileExistsExact(string path) => File.Exists(path) || fileSystem.FileExists(path);

        // Before starting the upscale, strictly verify an existing destination as this chapter's own
        // upscaled archive. Only a verified destination replaced by an explicit profile update may be
        // backed up and replaced; anything else is preserved and the new output staged durably.
        if (FileExistsExact(upscaleTargetPath))
        {
            (bool existingVerified, string? existingFailure) =
                await UpscaledChapterFileHelper.TryVerifyAdoptableTargetAsync(
                    fileSystem,
                    metadataHandling,
                    logger,
                    chapter,
                    currentStoragePath,
                    upscaleTargetPath,
                    chapter.Manga.PrimaryTitle,
                    ownedSeriesTitles,
                    cancellationToken,
                    protectedOriginals,
                    currentStoragePath
                );
            if (existingVerified && UpdateIfProfileNew)
            {
                logger.LogInformation(
                    "Existing upscaled archive {UpscaledPath} for chapter {ChapterId} was strictly verified; an explicit profile update was requested, so it will be backed up and replaced.",
                    upscaleTargetPath,
                    chapter.Id
                );
            }
            else if (existingVerified)
            {
                logger.LogInformation(
                    "Existing upscaled archive {UpscaledPath} for chapter {ChapterId} was strictly verified but no explicit profile update was requested; it will be preserved and the new output staged durably.",
                    upscaleTargetPath,
                    chapter.Id
                );
            }
            else
            {
                logger.LogWarning(
                    "Existing destination {UpscaledPath} for chapter {ChapterId} was not strictly verified as this chapter's upscaled archive ({Reason}); it will be preserved and the new output staged durably.",
                    upscaleTargetPath,
                    chapter.Id,
                    existingFailure ?? "unknown verification failure"
                );
            }
        }

        // Stage the upscaler output at a run-owned sibling path under the target directory. The
        // upscaler never writes directly onto an existing chapter archive; the staged artifact is
        // published through the mutation boundary below.
        string stagingDirectory = Path.GetDirectoryName(upscaleTargetPath)
            ?? chapter.Manga.Library.UpscaledLibraryPath!;
        string runStagingPath = Path.Combine(
            stagingDirectory,
            $".miwu-upscale-{Guid.NewGuid():N}.cbz"
        );

        var upscaler = services.GetRequiredService<IUpscaler>();
        string[] stagingLibraryRoots = BuildLibraryRoots(
            originalLibrary.NotUpscaledLibraryPath,
            originalLibrary.UpscaledLibraryPath
        );
        LibraryMutationBatch? stagingBatch = null;
        bool createdStagingDirectory = false;
        try
        {
            if (stagingLibraryRoots.Length > 0)
            {
                stagingBatch = await LibraryArchiveMutationGate.AcquireBatchAsync(
                    stagingLibraryRoots,
                    cancellationToken
                );
            }

            if (!Directory.Exists(stagingDirectory))
            {
                stagingBatch?.MarkMutationStarting();
                fileSystem.CreateDirectory(stagingDirectory);
                createdStagingDirectory = true;
            }

            // The run-owned staging archive is written under the upscaled library root, so the
            // library gate is held and the mutation marked before the upscaler writes it.
            stagingBatch?.MarkMutationStarting();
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

                if (p.Phase is not null)
                {
                    Progress.Phase = p.Phase;
                }
            });

            if (preprocessed is not null)
            {
                await upscaler.UpscalePreprocessedAsync(
                    preprocessed,
                    runStagingPath,
                    upscalerProfile,
                    reporter,
                    cancellationToken
                );
            }
            else
            {
                await upscaler.Upscale(
                    currentStoragePath,
                    runStagingPath,
                    upscalerProfile,
                    reporter,
                    cancellationToken
                );
            }

            _ = chapterChangedNotifier.Notify(chapter, true);
        }
        catch (Exception ex)
        {
            if (targetExistedBeforeRun)
            {
                // Never delete a pre-existing upscaled archive because this run failed or was
                // cancelled: it may be the user's only copy. Preserve it and let recovery decide.
                logger.LogWarning(
                    ex,
                    "Upscaling chapter {ChapterId} failed or was cancelled; preserving the pre-existing upscaled archive at {UpscaledPath}.",
                    chapter.Id,
                    upscaleTargetPath
                );
            }
            else
            {
                logger.LogWarning(
                    ex,
                    "Upscaling chapter {ChapterId} failed or was cancelled; preserving the destination {UpscaledPath} (if any) and removing only this run's staging artifact at {StagingPath}.",
                    chapter.Id,
                    upscaleTargetPath,
                    runStagingPath
                );
            }

            // Cleanup only the run-owned staging path; never delete the destination, even when it
            // did not exist before this run (another writer may have created it while the upscale
            // was in progress). The staging artifact and created staging directory live under the
            // library root, so the held staging batch is marked before removing them.
            CleanupFailedStagingArtifacts(
                runStagingPath,
                stagingDirectory,
                createdStagingDirectory,
                stagingLibraryRoots,
                stagingBatch,
                logger
            );

            throw;
        }
        finally
        {
            if (stagingBatch is not null)
            {
                await stagingBatch.DisposeAsync();
            }
        }

        try
        {
            // A rename may commit before/during/after the upscale: reload to get the current row
            // path and publish the staged output to the current canonical location through the
            // boundary (which classifies an existing destination and backs up/replaces or preserves
            // and stages).
            await ReloadChapterContextAsync(dbContext, chapter, cancellationToken);
            string? publishTarget = chapter.UpscaledFullPath;
            Library publishLibrary = chapter.Manga?.Library ?? originalLibrary;
            if (
                publishTarget is null
                || string.IsNullOrWhiteSpace(publishLibrary.UpscaledLibraryPath)
            )
            {
                string reason =
                    "The chapter has no current upscaled path or library root after upscaling.";
                logger.LogWarning(
                    "Upscaled chapter {ChapterId} could not be published: {Reason} Preserving all files for integrity recovery.",
                    chapter.Id,
                    reason
                );
                await TryEnqueueIntegrityRecoveryAsync(services, chapter, logger);
                return;
            }

            if (protectedOriginals.IsStale)
            {
                protectedOriginals = await OriginalArchiveIndex.LoadForLibraryAsync(
                    dbContext,
                    publishLibrary,
                    cancellationToken
                );
            }

            string? publishDirectory = Path.GetDirectoryName(publishTarget);
            bool createdPublishDirectory = false;
            if (!string.IsNullOrEmpty(publishDirectory) && !Directory.Exists(publishDirectory))
            {
                string[] publishLibraryRoots = BuildLibraryRoots(
                    publishLibrary.NotUpscaledLibraryPath,
                    publishLibrary.UpscaledLibraryPath
                );
                LibraryMutationBatch? directoryBatch = null;
                try
                {
                    if (publishLibraryRoots.Length > 0)
                    {
                        directoryBatch = await LibraryArchiveMutationGate.AcquireBatchAsync(
                            publishLibraryRoots,
                            cancellationToken
                        );
                    }

                    directoryBatch?.MarkMutationStarting();
                    fileSystem.CreateDirectory(publishDirectory);
                    createdPublishDirectory = true;
                }
                finally
                {
                    if (directoryBatch is not null)
                    {
                        await directoryBatch.DisposeAsync();
                    }
                }
            }

            OriginalArchiveIndex publishOriginals = protectedOriginals;
            string expectedSeries = chapter.Manga?.PrimaryTitle ?? string.Empty;
            IReadOnlyCollection<string> publishOwnedTitles =
                await MangaOwnership.LoadOwnedSeriesTitlesAsync(
                    dbContext,
                    chapter,
                    logger,
                    cancellationToken
                );

            async Task<ArchivePublishTargetDecision> ClassifyExistingTargetAsync(
                string existingTarget,
                CancellationToken classifyToken
            )
            {
                await ReloadChapterContextAsync(dbContext, chapter, classifyToken);
                string freshSeries = chapter.Manga?.PrimaryTitle ?? expectedSeries;
                IReadOnlyCollection<string> freshOwnedTitles =
                    await MangaOwnership.LoadOwnedSeriesTitlesAsync(
                        dbContext,
                        chapter,
                        logger,
                        classifyToken
                    );
                Library currentPublishLibrary = chapter.Manga?.Library ?? publishLibrary;
                OriginalArchiveIndex freshOriginals =
                    await OriginalArchiveIndex.LoadForLibraryAsync(
                        dbContext,
                        currentPublishLibrary,
                        classifyToken
                    );
                (bool verified, string? failureReason) =
                    await UpscaledChapterFileHelper.TryVerifyAdoptableTargetAsync(
                        fileSystem,
                        metadataHandling,
                        logger,
                        chapter,
                        currentStoragePath,
                        existingTarget,
                        freshSeries,
                        freshOwnedTitles,
                        classifyToken,
                        freshOriginals,
                        currentStoragePath
                    );
                if (!verified)
                {
                    string reason = failureReason
                        ?? "the existing target could not be verified as this chapter's upscaled archive";
                    logger.LogWarning(
                        "Existing destination {DestinationPath} for chapter {ChapterId} could not be strictly verified: {Reason}. Preserving it and staging the new output durably.",
                        existingTarget,
                        chapter.Id,
                        reason
                    );
                    return ArchivePublishTargetDecision.PreserveAndStage(reason);
                }

                if (UpdateIfProfileNew)
                {
                    return ArchivePublishTargetDecision.ReplaceVerifiedPrevious(
                        "the existing destination was verified as this chapter's previous upscaled archive and an explicit profile update was requested"
                    );
                }

                return ArchivePublishTargetDecision.PreserveAndStage(
                    "the existing destination was verified as this chapter's upscaled archive but no explicit profile update was requested; preserving it and staging the new output durably"
                );
            }

            UpscaledFileReconciliationResult publishResult;
            try
            {
                publishResult = await ArchiveMutationBoundary.PublishStagedArchiveAsync(
                    new ArchivePublishRequest(
                        runStagingPath,
                        publishTarget,
                        publishLibrary.UpscaledLibraryPath!,
                        publishOriginals,
                        chapter.Id,
                        ClassifyExistingTargetAsync,
                        FreshOriginalsLoader: token =>
                            OriginalArchiveIndex.LoadForLibraryAsync(
                                dbContext,
                                publishLibrary,
                                token
                            )
                    ),
                    fileSystem,
                    logger,
                    cancellationToken
                );
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (createdPublishDirectory)
                {
                    await CleanupCreatedLibraryDirectoryAsync(
                        publishLibrary,
                        publishDirectory,
                        logger,
                        cancellationToken
                    );
                }

                logger.LogError(
                    ex,
                    "Publishing the upscaled output for chapter {ChapterId} failed unexpectedly; preserving all files and leaving the chapter without marking it upscaled for integrity recovery.",
                    chapter.Id
                );
                await TryEnqueueIntegrityRecoveryAsync(services, chapter, logger);
                return;
            }

            if (!publishResult.IsSatisfied)
            {
                if (createdPublishDirectory)
                {
                    await CleanupCreatedLibraryDirectoryAsync(
                        publishLibrary,
                        publishDirectory,
                        logger,
                        cancellationToken
                    );
                }

                if (
                    publishResult.Status == UpscaledReconciliationStatus.Refused
                    && !string.IsNullOrWhiteSpace(publishResult.RecoveryPath)
                )
                {
                    logger.LogWarning(
                        "Publishing upscaled output for chapter {ChapterId} hit a storage failure: {Reason} The run staging artifact will be cleaned up and the task retried.",
                        chapter.Id,
                        publishResult.Reason
                    );
                    throw new IOException(
                        publishResult.Reason
                            ?? $"publishing upscaled output for chapter {chapter.Id} failed"
                    );
                }

                if (
                    publishResult.Status == UpscaledReconciliationStatus.NeedsRecovery
                    && !IsDurableRecoveryArtifact(
                        fileSystem,
                        publishResult.RecoveryPath,
                        runStagingPath
                    )
                )
                {
                    logger.LogWarning(
                        "Publishing upscaled output for chapter {ChapterId} returned NeedsRecovery without a durable staged/backup artifact (reported recovery path: '{RecoveryPath}'): {Reason} The task will be retried.",
                        chapter.Id,
                        publishResult.RecoveryPath ?? "(none)",
                        publishResult.Reason
                    );
                    throw new IOException(
                        publishResult.Reason
                            ?? $"publishing upscaled output for chapter {chapter.Id} failed without a durable recovery artifact"
                    );
                }

                // A durable staged/backup artifact exists or the publish was refused without a
                // storage failure: preserve everything, do not mark the chapter upscaled, and hand
                // the preserved files to integrity recovery.
                await ReloadChapterContextAsync(dbContext, chapter, cancellationToken);
                logger.LogWarning(
                    "Upscaled chapter {ChapterId} was not marked upscaled because the publish did not complete: {Reason} Recovery artifact: '{RecoveryPath}'. All files were preserved for integrity recovery.",
                    chapter.Id,
                    publishResult.Reason,
                    publishResult.RecoveryPath ?? "(none)"
                );
                await TryEnqueueIntegrityRecoveryAsync(services, chapter, logger);
                return;
            }

            string committedPath = publishResult.FinalPath ?? publishTarget;
            await CleanupEmptySourceDirectoryUnderGateAsync(
                chapter,
                runStagingPath,
                publishLibrary,
                logger
            );

            // Reconcile the committed/adopted archive with the chapter's current row path/series;
            // a rename may commit while the publish/reconciliation is finishing.
            UpscaledFileReconciliationResult? reconciliation;
            try
            {
                reconciliation =
                    await UpscaledChapterFileHelper.ReconcileCommittedUpscaledOutputAsync(
                        fileSystem,
                        metadataHandling,
                        logger,
                        chapter,
                        committedPath,
                        token => ReloadChapterContextAsync(dbContext, chapter, token),
                        cancellationToken,
                        publishOwnedTitles,
                        publishOriginals,
                        token =>
                            OriginalArchiveIndex.LoadForLibraryAsync(
                                dbContext,
                                chapter.Manga?.Library ?? originalLibrary,
                                token
                            )
                    );
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogError(
                    ex,
                    "Reconciling committed upscaled output for chapter {ChapterId} failed unexpectedly; preserving all files and leaving the chapter without marking it upscaled for integrity recovery.",
                    chapter.Id
                );
                try
                {
                    await ReloadChapterContextAsync(dbContext, chapter, cancellationToken);
                }
                catch (Exception reloadEx)
                {
                    logger.LogWarning(
                        reloadEx,
                        "Could not reload chapter {ChapterId} after reconciliation failure; scheduling integrity recovery with the current tracked library.",
                        chapter.Id
                    );
                }

                await TryEnqueueIntegrityRecoveryAsync(services, chapter, logger);
                return;
            }

            if (reconciliation is { IsSatisfied: true })
            {
                chapter.IsUpscaled = true;
                chapter.UpscalerProfileId = upscalerProfile.Id;
                await LibraryGraphMutationVersioning.SaveGraphChangesAsync(
                    dbContext,
                    LibraryGraphMutationVersioning.ConfiguredRoots(
                        chapter.Manga?.Library ?? publishLibrary
                    ),
                    token => dbContext.SaveChangesAsync(token),
                    cancellationToken
                );
                return;
            }

            // Never mark the chapter upscaled on an unverified/conflicting result. Reload the fresh
            // row (preserving whatever flags the database actually holds) and hand the preserved
            // files to integrity recovery.
            await ReloadChapterContextAsync(dbContext, chapter, cancellationToken);
            logger.LogWarning(
                "Upscaled chapter {ChapterId} was not marked upscaled after reconciliation failed: {Reason} All files were preserved for integrity recovery.",
                chapter.Id,
                reconciliation?.Reason ?? "the reconciliation helper returned no result"
            );
            await TryEnqueueIntegrityRecoveryAsync(services, chapter, logger);
        }
        finally
        {
            // On success the staging artifact was moved away (by the boundary or to a durable
            // staged/backup path) so this only removes the run-owned staging file when it is still
            // present; it never touches the destination or any durable recovery artifact. The
            // run-owned artifact lives under the upscaled library root, so removal is performed
            // under a held, marked library mutation batch; a path outside every configured library
            // root is pure scratch and can only ever be the run-owned ".miwu-upscale-" file.
            await CleanupRunStagingFileUnderLibraryGateAsync(
                runStagingPath,
                originalLibrary,
                logger
            );
        }
    }

    private static string[] BuildLibraryRoots(params string?[] roots)
    {
        var distinct = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string? root in roots)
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

    private static bool IsDurableRecoveryArtifact(
        IFileSystem fileSystem,
        string? recoveryPath,
        string transientStagingPath
    )
    {
        if (
            string.IsNullOrWhiteSpace(recoveryPath)
            || string.IsNullOrWhiteSpace(transientStagingPath)
        )
        {
            return false;
        }

        try
        {
            string fullRecovery = Path.GetFullPath(recoveryPath);
            string fullStaging = Path.GetFullPath(transientStagingPath);
            if (string.Equals(fullRecovery, fullStaging, StringComparison.Ordinal))
            {
                return false;
            }

            string name = Path.GetFileName(fullRecovery);
            if (
                !TempSiblingPath.IsStagedSafetyName(name)
                && !TempSiblingPath.IsBackupSafetyName(name)
            )
            {
                return false;
            }

            return fileSystem.FileExists(fullRecovery) || File.Exists(fullRecovery);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsRunOwnedStagingFile(string runStagingPath) =>
        !string.IsNullOrWhiteSpace(runStagingPath)
        && Path.GetFileName(runStagingPath).StartsWith(".miwu-upscale-", StringComparison.Ordinal)
        && File.Exists(runStagingPath);

    private static bool IsStrictlyUnderAnyRoot(string? path, string[] roots)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        foreach (string root in roots)
        {
            if (
                !string.IsNullOrWhiteSpace(root)
                && ArchiveFileSafety.IsStrictlyUnderDirectory(path, root)
            )
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    ///     Cleans the run-owned staging file and optionally the staging directory created by this
    ///     run after a failure while the staging <see cref="LibraryMutationBatch" /> is still held.
    ///     Library-root artifacts are only removed after the batch is marked (so the mutation version
    ///     is published while the library gate is still held); a staging path outside every library
    ///     root is pure scratch.
    /// </summary>
    private static void CleanupFailedStagingArtifacts(
        string runStagingPath,
        string stagingDirectory,
        bool createdStagingDirectory,
        string[] stagingLibraryRoots,
        LibraryMutationBatch? stagingBatch,
        ILogger logger
    )
    {
        bool fileWillBeRemoved = IsRunOwnedStagingFile(runStagingPath);
        bool fileUnderLibrary =
            fileWillBeRemoved && IsStrictlyUnderAnyRoot(runStagingPath, stagingLibraryRoots);
        bool directoryWillBeRemoved =
            createdStagingDirectory
            && IsStrictlyUnderAnyRoot(stagingDirectory, stagingLibraryRoots)
            && EmptyDirectoryCleanup.IsDeletableEmptyDirectory(
                stagingDirectory,
                stagingLibraryRoots
            );
        if (!fileWillBeRemoved && !directoryWillBeRemoved)
        {
            return;
        }

        bool touchesLibrary = fileUnderLibrary || directoryWillBeRemoved;
        if (touchesLibrary && stagingBatch is null)
        {
            logger.LogWarning(
                "Skipping cleanup of failed upscale staging artifacts '{StagingPath}' and '{StagingDirectory}' because no library mutation batch is held for their library root.",
                runStagingPath,
                stagingDirectory
            );
            return;
        }

        if (fileWillBeRemoved && (!fileUnderLibrary || stagingBatch is not null))
        {
            if (CleanupRunStagingFile(runStagingPath, logger) && fileUnderLibrary)
            {
                stagingBatch?.MarkMutationStarting();
            }
        }

        if (directoryWillBeRemoved && stagingBatch is not null)
        {
            EmptyDirectoryCleanup.DeleteIfEmpty(
                stagingDirectory,
                logger,
                stagingLibraryRoots,
                stagingBatch.MarkMutationStarting
            );
        }
    }

    /// <summary>
    ///     Removes the run-owned staging file when it is still present, holding and marking a library
    ///     mutation batch when the path is inside a configured library root. A path outside every
    ///     configured library root is scratch and can only ever be the run-owned ".miwu-upscale-"
    ///     file.
    /// </summary>
    private static async Task CleanupRunStagingFileUnderLibraryGateAsync(
        string runStagingPath,
        Library library,
        ILogger logger
    )
    {
        if (!IsRunOwnedStagingFile(runStagingPath))
        {
            return;
        }

        string[] roots = BuildLibraryRoots(
            library.NotUpscaledLibraryPath,
            library.UpscaledLibraryPath
        );
        if (!IsStrictlyUnderAnyRoot(runStagingPath, roots))
        {
            CleanupRunStagingFile(runStagingPath, logger);
            return;
        }

        LibraryMutationBatch? batch = null;
        try
        {
            batch = await LibraryArchiveMutationGate.AcquireBatchAsync(
                roots,
                CancellationToken.None
            );
            if (!IsRunOwnedStagingFile(runStagingPath))
            {
                return;
            }

            if (CleanupRunStagingFile(runStagingPath, logger))
            {
                batch.MarkMutationStarting();
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Could not remove this run's staging artifact {StagingPath} under the library mutation gate; leaving it in place.",
                runStagingPath
            );
        }
        finally
        {
            if (batch is not null)
            {
                await batch.DisposeAsync();
            }
        }
    }

    /// <summary>
    ///     Removes a publish directory created by this run when it is still empty. The directory is
    ///     inside the upscaled library root, so removal is serialized under a library mutation batch
    ///     and marked before the delete (and the emptiness re-checked under the gate so a concurrent
    ///     writer's content is never deleted).
    /// </summary>
    private static async Task CleanupCreatedLibraryDirectoryAsync(
        Library library,
        string? directory,
        ILogger logger,
        CancellationToken cancellationToken
    )
    {
        if (string.IsNullOrEmpty(directory))
        {
            return;
        }

        string[] roots = BuildLibraryRoots(
            library.NotUpscaledLibraryPath,
            library.UpscaledLibraryPath
        );
        if (!EmptyDirectoryCleanup.IsDeletableEmptyDirectory(directory, roots))
        {
            return;
        }

        if (!IsStrictlyUnderAnyRoot(directory, roots))
        {
            // Outside every configured library root: scratch directory, only removed when empty.
            EmptyDirectoryCleanup.DeleteIfEmpty(directory, logger, roots);
            return;
        }

        LibraryMutationBatch? batch = null;
        try
        {
            batch = await LibraryArchiveMutationGate.AcquireBatchAsync(roots, cancellationToken);
            if (!EmptyDirectoryCleanup.IsDeletableEmptyDirectory(directory, roots))
            {
                return;
            }

            EmptyDirectoryCleanup.DeleteIfEmpty(
                directory,
                logger,
                roots,
                batch.MarkMutationStarting
            );
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(
                "Skipped cleanup of created publish directory {Directory} because the operation was cancelled before its library mutation gate could be acquired.",
                directory
            );
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Could not clean up created publish directory {Directory} under the library mutation gate; leaving it in place.",
                directory
            );
        }
        finally
        {
            if (batch is not null)
            {
                await batch.DisposeAsync();
            }
        }
    }

    private static async Task CleanupEmptySourceDirectoryUnderGateAsync(
        Chapter chapter,
        string sourcePath,
        Library library,
        ILogger logger
    )
    {
        string? directory = Path.GetDirectoryName(sourcePath);
        if (string.IsNullOrEmpty(directory))
        {
            return;
        }

        string[] roots = BuildLibraryRoots(
            library.NotUpscaledLibraryPath,
            library.UpscaledLibraryPath
        );
        if (!EmptyDirectoryCleanup.IsDeletableEmptyDirectory(directory, roots))
        {
            return;
        }

        if (!IsStrictlyUnderAnyRoot(directory, roots))
        {
            UpscaledChapterFileHelper.CleanupEmptySourceDirectory(
                chapter,
                sourcePath,
                logger,
                protectedLibraryRoots: roots
            );
            return;
        }

        LibraryMutationBatch? batch = null;
        try
        {
            batch = await LibraryArchiveMutationGate.AcquireBatchAsync(
                roots,
                CancellationToken.None
            );
            UpscaledChapterFileHelper.CleanupEmptySourceDirectory(
                chapter,
                sourcePath,
                logger,
                batch,
                roots
            );
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Could not clean up empty source directory for '{SourcePath}' under the library mutation gate; leaving it in place.",
                sourcePath
            );
        }
        finally
        {
            if (batch is not null)
            {
                await batch.DisposeAsync();
            }
        }
    }

    private static bool CleanupRunStagingFile(string runStagingPath, ILogger logger)
    {
        try
        {
            if (!IsRunOwnedStagingFile(runStagingPath))
            {
                return false;
            }

            File.Delete(runStagingPath);
            return true;
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Could not remove this run's staging artifact {StagingPath}; the destination was not touched.",
                runStagingPath
            );
            return false;
        }
    }

    private static async Task ReloadChapterContextAsync(
        ApplicationDbContext dbContext,
        Chapter chapter,
        CancellationToken cancellationToken
    )
    {
        await dbContext.Entry(chapter).ReloadAsync(cancellationToken);
        if (chapter.Manga is null)
        {
            return;
        }

        if (dbContext.Entry(chapter.Manga).State != EntityState.Detached)
        {
            await dbContext.Entry(chapter.Manga).ReloadAsync(cancellationToken);
        }

        if (
            chapter.Manga.Library is not null
            && dbContext.Entry(chapter.Manga.Library).State != EntityState.Detached
        )
        {
            await dbContext.Entry(chapter.Manga.Library).ReloadAsync(cancellationToken);
        }
    }

    private static async Task TryEnqueueIntegrityRecoveryAsync(
        IServiceProvider services,
        Chapter chapter,
        ILogger logger
    )
    {
        Library? library = chapter.Manga?.Library;
        ApplicationDbContext dbContext = services.GetRequiredService<ApplicationDbContext>();
        ITaskQueue? taskQueue = services.GetService<ITaskQueue>();
        await LibraryIntegrityRecoveryScheduler.TryEnqueueAsync(
            dbContext,
            taskQueue,
            library,
            logger
        );
    }

    /// <summary>
    /// Preprocesses the chapter for upscaling without performing the business checks
    /// (already-upscaled / split state). Used by the prefetch pipeline to get a head start
    /// while another chapter is being upscaled. Returns <c>null</c> when the chapter or
    /// profile can no longer be resolved.
    /// </summary>
    public async Task<IPreprocessedInput?> PreprocessForPrefetchAsync(
        IServiceProvider services,
        CancellationToken cancellationToken
    )
    {
        var dbContext = services.GetRequiredService<ApplicationDbContext>();

        Chapter? chapter = await dbContext
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .FirstOrDefaultAsync(c => c.Id == ChapterId, cancellationToken);
        UpscalerProfile? profile = await dbContext.UpscalerProfiles.FirstOrDefaultAsync(
            c => c.Id == UpscalerProfileId,
            cancellationToken
        );

        if (chapter?.Manga?.Library is null || profile is null)
        {
            return null;
        }

        // Skip the speculative preprocess when the chapter already looks upscaled, so a
        // no-op task doesn't burn CPU and make the consumer wait on a result it will discard.
        // (The full pages-equal check still runs in ProcessAsync.)
        if (
            chapter.IsUpscaled && (!UpdateIfProfileNew || chapter.UpscalerProfile?.Id == profile.Id)
        )
        {
            return null;
        }

        string currentStoragePath = Path.Combine(
            chapter.Manga.Library.NotUpscaledLibraryPath,
            chapter.RelativePath
        );

        var upscaler = services.GetRequiredService<IUpscaler>();
        return await upscaler.PreprocessAsync(currentStoragePath, profile, cancellationToken);
    }
}
