using System.Globalization;
using System.Security.Cryptography;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.Analysis;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.ChapterManagement;
using MangaIngestWithUpscaling.Services.Integrations;
using MangaIngestWithUpscaling.Services.LibraryIntegrity;
using MangaIngestWithUpscaling.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Data.Analysis;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.Analysis;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.ImageProcessing;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;

namespace MangaIngestWithUpscaling.Services.Upscaling;

public sealed record LocalChapterUpscaleRequest(
    int ChapterId,
    int UpscalerProfileId,
    bool UpdateIfProfileNew = false,
    string FriendlyEntryName = ""
);

public interface ILocalChapterUpscaleExecutor
{
    Task ExecuteAsync(
        LocalChapterUpscaleRequest request,
        ProgressInfo? progress,
        CancellationToken cancellationToken
    );

    Task<IPreprocessedInput?> PreprocessForPrefetchAsync(
        LocalChapterUpscaleRequest request,
        CancellationToken cancellationToken
    );

    /// <summary>
    ///     Runs preflight and ML inference into a durable staged archive without acquiring the
    ///     post-compute publish gate. Returns <c>null</c> when the chapter is already upscaled or
    ///     skipped due to already-applied splits.
    /// </summary>
    Task<DurableUpscaleStage?> ExecuteInferenceToStageAsync(
        LocalChapterUpscaleRequest request,
        ProgressInfo? progress,
        CancellationToken cancellationToken
    );

    /// <summary>
    ///     Publishes a staged archive produced by <see cref="ExecuteInferenceToStageAsync" />
    ///     under the mutation gate, deletion-marker check, and per-page metadata persistence,
    ///     then cleans up the run's private staging artifacts.
    /// </summary>
    Task PublishStagedOutputAsync(DurableUpscaleStage stage, CancellationToken cancellationToken);
}

public sealed class LocalChapterUpscaleExecutor(IServiceProvider services)
    : ILocalChapterUpscaleExecutor
{
    public async Task ExecuteAsync(
        LocalChapterUpscaleRequest request,
        ProgressInfo? progress,
        CancellationToken cancellationToken
    )
    {
        StagedInferenceResult? result = await RunInferenceCoreAsync(
            request,
            progress,
            cancellationToken
        );
        if (result is null)
        {
            return;
        }

        try
        {
            await PublishAndReconcileUpscaledOutputAsync(
                services,
                result.DeletionMarkers,
                result.DbContext,
                result.MetadataHandling,
                result.FileSystem,
                result.Logger,
                result.Chapter,
                result.UpscalerProfile,
                result.OriginalLibrary,
                result.ProtectedOriginals,
                result.UpscaleTargetPath,
                result.RunStagingPath,
                result.RunPrivateArtifacts,
                result.RenderedPages,
                request.UpdateIfProfileNew,
                cancellationToken
            );
        }
        finally
        {
            foreach (string artifactPath in result.RunPrivateArtifacts)
            {
                DeleteRunPrivateArtifact(artifactPath, result.Logger);
            }
        }
    }

    public async Task<DurableUpscaleStage?> ExecuteInferenceToStageAsync(
        LocalChapterUpscaleRequest request,
        ProgressInfo? progress,
        CancellationToken cancellationToken
    )
    {
        StagedInferenceResult? result = await RunInferenceCoreAsync(
            request,
            progress,
            cancellationToken
        );
        if (result is null)
        {
            return null;
        }

        return new DurableUpscaleStage(
            ChapterId: result.Chapter.Id,
            UpscalerProfileId: result.UpscalerProfile.Id,
            UpdateIfProfileNew: request.UpdateIfProfileNew,
            StagedArchivePath: result.RunStagingPath,
            SourceFingerprint: result.SourceFingerprint,
            EngineIdentity: null,
            CreatedAtUtc: DateTime.UtcNow,
            OriginalLibraryId: result.OriginalLibrary.Id,
            PlannedMangaId: result.Chapter.MangaId,
            PlannedRelativePath: result.Chapter.RelativePath,
            PlannedFileName: result.Chapter.FileName,
            OldTargetPath: result.UpscaleTargetPath,
            RenderedPages: result.RenderedPages,
            RunPrivateArtifacts: [result.RunStagingPath]
        );
    }

    public async Task PublishStagedOutputAsync(
        DurableUpscaleStage stage,
        CancellationToken cancellationToken
    )
    {
        if (string.IsNullOrWhiteSpace(stage.StagedArchivePath))
        {
            return;
        }

        var logger = services.GetRequiredService<ILogger<UpscaleTask>>();
        var runPrivateArtifacts = new List<string>();
        if (stage.RunPrivateArtifacts is not null)
        {
            runPrivateArtifacts.AddRange(stage.RunPrivateArtifacts);
        }

        if (!runPrivateArtifacts.Contains(stage.StagedArchivePath, StringComparer.Ordinal))
        {
            runPrivateArtifacts.Add(stage.StagedArchivePath);
        }

        bool cleanupStagedArtifacts = false;
        try
        {
            if (!File.Exists(stage.StagedArchivePath))
            {
                throw new FileNotFoundException(
                    $"Staged upscale archive for chapter {stage.ChapterId} was not found at '{stage.StagedArchivePath}'.",
                    stage.StagedArchivePath
                );
            }

            var dbContext = services.GetRequiredService<ApplicationDbContext>();
            var metadataHandling = services.GetRequiredService<IMetadataHandlingService>();
            var fileSystem = services.GetService<IFileSystem>() ?? new GenericFileSystem();
            IDeletionMarkerQuery deletionMarkers =
                services.GetRequiredService<IDeletionMarkerQuery>();

            Chapter? chapter = await dbContext
                .Chapters.Include(c => c.Manga)
                    .ThenInclude(m => m.Library)
                        .ThenInclude(l => l.UpscalerProfile)
                .Include(c => c.UpscalerProfile)
                .FirstOrDefaultAsync(c => c.Id == stage.ChapterId, cancellationToken);

            if (chapter is null)
            {
                logger.LogWarning(
                    "Skipping publish of staged upscale archive for chapter {ChapterId}: chapter row no longer exists.",
                    stage.ChapterId
                );
                cleanupStagedArtifacts = true;
                return;
            }

            UpscalerProfile? upscalerProfile = await dbContext.UpscalerProfiles.FirstOrDefaultAsync(
                p => p.Id == stage.UpscalerProfileId,
                cancellationToken
            );
            if (upscalerProfile is null)
            {
                throw new InvalidOperationException(
                    $"Upscaler profile {stage.UpscalerProfileId} not found while publishing staged archive for chapter {stage.ChapterId}."
                );
            }

            Library? originalLibrary = stage.OriginalLibraryId.HasValue
                ? await dbContext.Libraries.FirstOrDefaultAsync(
                    l => l.Id == stage.OriginalLibraryId.Value,
                    cancellationToken
                )
                : null;
            originalLibrary ??= chapter.Manga?.Library;
            if (originalLibrary is null)
            {
                throw new InvalidOperationException(
                    $"Library not found while publishing staged archive for chapter {stage.ChapterId}."
                );
            }

            OriginalArchiveIndex protectedOriginals =
                await OriginalArchiveIndex.LoadForLibraryAsync(
                    dbContext,
                    originalLibrary,
                    cancellationToken
                );

            await PublishAndReconcileUpscaledOutputCoreAsync(
                services,
                deletionMarkers,
                dbContext,
                metadataHandling,
                fileSystem,
                logger,
                chapter,
                upscalerProfile,
                originalLibrary,
                protectedOriginals,
                stage.OldTargetPath ?? chapter.UpscaledFullPath ?? string.Empty,
                stage.StagedArchivePath,
                runPrivateArtifacts,
                stage.RenderedPages,
                stage.UpdateIfProfileNew,
                stage.PlannedMangaId ?? chapter.MangaId,
                stage.PlannedRelativePath ?? chapter.RelativePath,
                stage.PlannedFileName ?? chapter.FileName,
                cancellationToken
            );
            cleanupStagedArtifacts = true;
        }
        finally
        {
            // Keep run-private staged artifacts intact if publish throws so FinalizeUpscaleHandler
            // can retry without re-running GPU inference; clean them once publish completes or
            // when the chapter row is gone.
            if (cleanupStagedArtifacts)
            {
                foreach (string artifactPath in runPrivateArtifacts)
                {
                    DeleteRunPrivateArtifact(artifactPath, logger);
                }
            }
        }
    }

    private sealed record StagedInferenceResult(
        IDeletionMarkerQuery DeletionMarkers,
        ApplicationDbContext DbContext,
        IMetadataHandlingService MetadataHandling,
        IFileSystem FileSystem,
        ILogger<UpscaleTask> Logger,
        Chapter Chapter,
        UpscalerProfile UpscalerProfile,
        Library OriginalLibrary,
        OriginalArchiveIndex ProtectedOriginals,
        string UpscaleTargetPath,
        string RunStagingPath,
        List<string> RunPrivateArtifacts,
        IReadOnlyList<PageUpscaleMetadata>? RenderedPages,
        string? SourceFingerprint
    );

    private async Task<StagedInferenceResult?> RunInferenceCoreAsync(
        LocalChapterUpscaleRequest request,
        ProgressInfo? progress,
        CancellationToken cancellationToken
    )
    {
        var logger = services.GetRequiredService<ILogger<UpscaleTask>>();
        var localizer = services.GetRequiredService<IStringLocalizer<UpscaleTask>>();
        var dbContext = services.GetRequiredService<ApplicationDbContext>();
        var metadataHandling = services.GetRequiredService<IMetadataHandlingService>();
        var fileSystem = services.GetService<IFileSystem>() ?? new GenericFileSystem();
        var chapterChangedNotifier = services.GetRequiredService<IChapterChangedNotifier>();
        IDeletionMarkerQuery deletionMarkers = services.GetRequiredService<IDeletionMarkerQuery>();

        Chapter? chapter = await dbContext
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
                    .ThenInclude(l => l.UpscalerProfile)
            .Include(c => c.UpscalerProfile)
            .FirstOrDefaultAsync(c => c.Id == request.ChapterId, cancellationToken);
        UpscalerProfile? upscalerProfile = await dbContext
            .UpscalerProfiles.IgnoreQueryFilters()
            .FirstOrDefaultAsync(c => c.Id == request.UpscalerProfileId, cancellationToken);

        if (chapter == null || upscalerProfile == null)
        {
            CultureInfo previousUiCulture = CultureInfo.CurrentUICulture;
            if (string.IsNullOrEmpty(previousUiCulture.Name))
            {
                CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
            }
            string message;
            try
            {
                message = localizer[
                    "Error_ChapterOrProfileNotFound",
                    chapter?.RelativePath ?? "Not found",
                    upscalerProfile?.Name ?? "Not found",
                    request.UpscalerProfileId
                ].Value;
            }
            finally
            {
                CultureInfo.CurrentUICulture = previousUiCulture;
            }
            throw new InvalidOperationException(message);
        }

        // A rename, merge or library move can commit while the preflight waits for the mutation
        // gate. The preflight reloads the tracked chapter graph on each attempt and recomputes
        // paths, root/identity checks and protection decisions from those refreshed rows; the
        // refreshed values below are what the rest of the run uses.
        OriginalArchivePreflightEvaluation<UpscalePreflightResult> evaluation =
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

        if (
            !evaluation.Succeeded
            && evaluation.RefusalReason == LibraryMutationStamp.StaleLibraryMutationReason
        )
        {
            // Under active library churn (concurrent ingests, renames, or upscale publishes), the
            // bounded optimistic preflight can lose 3 races in a row. Take one brief shared read
            // lease so any in-flight writer finishes before we reload and evaluate.
            logger.LogWarning(
                "Optimistic original archive preflight for chapter {ChapterId} saw repeated concurrent library-wide mutations; retrying once under a shared read lease.",
                chapter.Id
            );
            Library? latestLibrary =
                await OriginalArchiveProtectionPreflight.ReloadChapterGraphAsync(
                    dbContext,
                    chapter,
                    cancellationToken
                );
            if (latestLibrary is not null)
            {
                string?[] latestRoots = LibraryMutationValidation.ConfiguredRoots(latestLibrary);
                await using LibraryArchiveMutationLease readLease =
                    await LibraryArchiveMutationGate.AcquireReadAsync(
                        latestRoots,
                        cancellationToken
                    );
                Library? leasedLibrary =
                    await OriginalArchiveProtectionPreflight.ReloadChapterGraphAsync(
                        dbContext,
                        chapter,
                        cancellationToken
                    );
                if (leasedLibrary is not null)
                {
                    string?[] leasedRoots = LibraryMutationValidation.ConfiguredRoots(
                        leasedLibrary
                    );
                    LibraryRootSet leasedRootSet = LibraryRootSet.Create(leasedRoots);
                    if (leasedRootSet.Equals(LibraryRootSet.Create(latestRoots)))
                    {
                        OriginalArchiveIndex leasedIndex =
                            await OriginalArchiveIndex.LoadForLibraryAsync(
                                dbContext,
                                leasedLibrary,
                                cancellationToken
                            );
                        if (
                            LibraryMutationValidation.TryValidateVersionedSnapshot(
                                leasedIndex,
                                leasedRootSet,
                                out string? leasedReason
                            )
                        )
                        {
                            UpscalePreflightResult leasedPreflight = await EvaluatePreflightAsync(
                                leasedIndex,
                                leasedLibrary,
                                cancellationToken
                            );
                            evaluation =
                                OriginalArchivePreflightEvaluation<UpscalePreflightResult>.Success(
                                    leasedPreflight,
                                    new Dictionary<int, OriginalArchiveIndex>
                                    {
                                        [leasedLibrary.Id] = leasedIndex,
                                    }
                                );
                        }
                        else
                        {
                            leasedIndex.Invalidate();
                            evaluation =
                                OriginalArchivePreflightEvaluation<UpscalePreflightResult>.FailureForLibrary(
                                    leasedLibrary.Id,
                                    leasedReason ?? LibraryMutationStamp.StaleLibraryMutationReason
                                );
                        }
                    }
                }
            }
        }

        if (!evaluation.Succeeded || evaluation.Index is null)
        {
            string refusalReason = evaluation.RefusalReason
                ?? OriginalArchiveProtectionPreflight.SessionUnavailableRefusalReason;
            if (refusalReason == LibraryMutationStamp.StaleLibraryMutationReason)
            {
                string transientMessage =
                    $"Deferring upscale for chapter \"{chapter.FileName}\" of {chapter.Manga.PrimaryTitle}: {refusalReason}. The task will be retried.";
                logger.LogWarning(transientMessage);
                throw new IOException(transientMessage);
            }

            string message =
                $"Refusing to upscale chapter \"{chapter.FileName}\" of {chapter.Manga.PrimaryTitle}: the source or upscale target was refused by original archive protection: {refusalReason}. The original archive must not be overwritten.";
            logger.LogError(message);
            throw new InvalidOperationException(message);
        }

        UpscalePreflightResult preflight = evaluation.Value;
        OriginalArchiveIndex protectedOriginals = evaluation.Index;
        Library originalLibrary = preflight.OriginalLibrary;
        string currentStoragePath = preflight.CurrentStoragePath;
        string upscaleTargetPath = preflight.UpscaleTargetPath;
        bool targetExistedBeforeRun = preflight.TargetExistedBeforeRun;
        ArchiveDecision sourceProtection = preflight.SourceProtection;
        ArchiveDecision targetProtection = preflight.TargetProtection;

        if (preflight.RootDecision.Action != ArchiveMutationDecision.Proceed)
        {
            string message =
                $"Refusing to upscale chapter \"{chapter.FileName}\" of {chapter.Manga.PrimaryTitle}: {preflight.RootDecision.Reason}. The original archive must not be overwritten.";
            logger.LogError(message);
            throw new InvalidOperationException(message);
        }

        if (preflight.ChapterIdentity != PathIdentity.Different)
        {
            string message =
                $"Refusing to upscale chapter \"{chapter.FileName}\" of {chapter.Manga.PrimaryTitle}: source {currentStoragePath} and target {upscaleTargetPath} resolve to the same physical file (equal, aliased or unverifiable paths). The original archive must not be overwritten.";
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
                $"Refusing to upscale chapter \"{chapter.FileName}\" of {chapter.Manga.PrimaryTitle}: the source or upscale target was refused by original archive protection: {refusalReason}. The original archive must not be overwritten.";
            logger.LogError(message);
            throw new InvalidOperationException(message);
        }

        async Task<UpscalePreflightResult> EvaluatePreflightAsync(
            OriginalArchiveIndex index,
            Library refreshedLibrary,
            CancellationToken token
        )
        {
            token.ThrowIfCancellationRequested();
            Library currentLibrary = chapter.Manga?.Library ?? refreshedLibrary;
            if (string.IsNullOrWhiteSpace(currentLibrary.UpscaledLibraryPath))
            {
                throw new InvalidOperationException(
                    localizer[
                        "Error_UpscaledLibraryPathNotSet",
                        currentLibrary.Name ?? "Unknown",
                        currentLibrary.Id
                    ]
                );
            }

            string currentTargetPath = Path.Combine(
                currentLibrary.UpscaledLibraryPath,
                chapter.RelativePath
            );
            string currentSourcePath = Path.Combine(
                currentLibrary.NotUpscaledLibraryPath,
                chapter.RelativePath
            );
            bool currentTargetExisted =
                File.Exists(currentTargetPath) || fileSystem.FileExists(currentTargetPath);
            ArchiveDecision rootDecision = await ArchiveFileSafety.EvaluateLibraryRootAliasesAsync(
                currentLibrary.NotUpscaledLibraryPath,
                currentLibrary.UpscaledLibraryPath,
                logger,
                token
            );
            PathIdentity identity = ArchiveFileSafety.ClassifyPathIdentity(
                currentSourcePath,
                currentTargetPath
            );
            ArchiveDecision sourceDecision;
            ArchiveDecision targetDecision;
            if (
                rootDecision.Action != ArchiveMutationDecision.Proceed
                || identity != PathIdentity.Different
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

            return new UpscalePreflightResult(
                currentLibrary,
                currentSourcePath,
                currentTargetPath,
                currentTargetExisted,
                rootDecision,
                identity,
                sourceDecision,
                targetDecision
            );
        }

        // Await any preprocessed input the prefetch pipeline produced for this chapter.
        // Returns null (fall back to inline preprocessing) when no prefetch was started.
        var preprocessedCache = services.GetRequiredService<IPreprocessedInputCache>();
        using IPreprocessedInput? preprocessed = await preprocessedCache.TakeAsync(
            request.ChapterId,
            cancellationToken
        );

        if (
            chapter.IsUpscaled
            && (!request.UpdateIfProfileNew || chapter.UpscalerProfile?.Id == upscalerProfile.Id)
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
                return null;
            }
        }

        // Check if splits are detected but not applied
        var splitState = await dbContext.ChapterSplitProcessingStates.FirstOrDefaultAsync(
            s => s.ChapterId == request.ChapterId,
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
                return null;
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
                    f.ChapterId == request.ChapterId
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
                    protectedOriginals!,
                    currentStoragePath
                );
            if (existingVerified && request.UpdateIfProfileNew)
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

        // Stage the upscaler output at a run-owned private path directly under the upscaled library
        // root (stable across series-directory renames and on the same volume as the final path).
        // The upscaler never writes directly onto an existing chapter archive; the staged artifact
        // is published through the mutation boundary below. A private source snapshot lets the
        // upscaler read stable bytes even if a rename moves the original during the long inference.
        string upscaledRootPath = originalLibrary.UpscaledLibraryPath!;
        string runId = Guid.NewGuid().ToString("N");
        string runStagingPath = Path.Combine(
            upscaledRootPath,
            $"{TempSiblingPath.UpscaleRunArtifactPrefix}{runId}.cbz"
        );
        string sourceSnapshotPath = Path.Combine(
            upscaledRootPath,
            $"{TempSiblingPath.UpscaleRunArtifactPrefix}{runId}.source.cbz"
        );
        // Every private artifact path this run may touch is tracked so the finally cleanup removes
        // leftovers at the original root and at any relocated root after a library-root change.
        var runPrivateArtifacts = new List<string> { runStagingPath, sourceSnapshotPath };

        var upscaler = services.GetRequiredService<IUpscaler>();
        bool inferenceSucceeded = false;
        try
        {
            string upscalerInputPath = currentStoragePath;
            IPreprocessedInput? inferenceInput = preprocessed;
            bool createdSourceSnapshot = false;
            SourceArchiveFingerprint? prefetchedSourceFingerprint = null;
            if (preprocessed is null)
            {
                upscalerInputPath = await CreatePrivateSourceSnapshotAsync(
                    dbContext,
                    chapter,
                    originalLibrary,
                    protectedOriginals!,
                    sourceSnapshotPath,
                    logger,
                    cancellationToken
                );
                createdSourceSnapshot = true;
            }
            else if (preprocessed is IPrivatePreprocessedInput privateInput)
            {
                prefetchedSourceFingerprint = privateInput.SourceFingerprint;
                // The private input already owns its bytes, but the prefetch ran before this task
                // consumed it: a rename or library change may have moved the chapter in the
                // meantime, or a concurrent rewrite may have replaced the source. Re-validate the
                // current source/target state and the source fingerprint under a brief library
                // mutation read lease before inference (no copy is needed).
                PrefetchedInputValidation validation = await ValidatePrefetchedInputAsync(
                    dbContext,
                    chapter,
                    originalLibrary,
                    protectedOriginals!,
                    privateInput.SourceFingerprint,
                    logger,
                    cancellationToken
                );
                if (validation == PrefetchedInputValidation.Stale)
                {
                    // The prefetched bytes no longer correspond to the chapter's current source:
                    // discard them (the run's using-disposal releases the stale handle exactly once)
                    // and materialize a fresh private snapshot. The snapshot holds raw source bytes,
                    // so inference must run the full upscaler pipeline (which preprocesses) from it
                    // rather than treating it as an already-preprocessed input.
                    upscalerInputPath = await CreatePrivateSourceSnapshotAsync(
                        dbContext,
                        chapter,
                        originalLibrary,
                        protectedOriginals!,
                        sourceSnapshotPath,
                        logger,
                        cancellationToken
                    );
                    createdSourceSnapshot = true;
                    inferenceInput = null;
                }
            }
            else
            {
                // A pass-through prefetch only references the live library source path, which a
                // concurrent rename may move mid-inference. Materialize the private source snapshot
                // (already tracked in runPrivateArtifacts) and run the full upscaler pipeline from
                // it: the snapshot holds raw source bytes, so inference must preprocess them again
                // instead of reusing the pass-through handle, and it never reads a library-owned
                // path.
                upscalerInputPath = await CreatePrivateSourceSnapshotAsync(
                    dbContext,
                    chapter,
                    originalLibrary,
                    protectedOriginals!,
                    sourceSnapshotPath,
                    logger,
                    cancellationToken
                );
                createdSourceSnapshot = true;
                inferenceInput = null;
            }

            // The spool identity is stable across retries even though the private snapshot and
            // run-staging paths are GUID-named per run. The source fingerprint is the full SHA-256
            // of the raw source bytes: the private snapshot this run created when there is one,
            // otherwise the chapter's current source path after validation (including a validated
            // prefetch run whose raw source file still exists, so retries are comparable across
            // prefetch and normal paths). Only when that raw source file is unavailable does it
            // fall back to the prefetch fingerprint format
            // "prefetch|{length}|{ContentSampleHash}".
            ISpoolContextUpscaler? spoolAwareUpscaler = upscaler as ISpoolContextUpscaler;
            PageUpscaleSpoolContext? spoolContext = null;
            if (spoolAwareUpscaler is not null)
            {
                string? rawSourcePath =
                    createdSourceSnapshot ? sourceSnapshotPath
                    : File.Exists(currentStoragePath) ? currentStoragePath
                    : null;
                string? fingerprintSourcePath = rawSourcePath;
                string sourceFingerprint;
                if (rawSourcePath is not null)
                {
                    sourceFingerprint = await ComputeFileSha256HexAsync(
                        rawSourcePath,
                        cancellationToken
                    );
                }
                else if (prefetchedSourceFingerprint is { } prefetchedFingerprint)
                {
                    sourceFingerprint =
                        $"prefetch|{prefetchedFingerprint.Length}|{prefetchedFingerprint.ContentSampleHash}";
                }
                else if (File.Exists(upscalerInputPath))
                {
                    fingerprintSourcePath = upscalerInputPath;
                    sourceFingerprint = await ComputeFileSha256HexAsync(
                        upscalerInputPath,
                        cancellationToken
                    );
                }
                else
                {
                    throw new FileNotFoundException(
                        $"Cannot compute a stable source fingerprint for chapter {chapter.Id}: source archive '{currentStoragePath}' is missing.",
                        currentStoragePath
                    );
                }

                string? preprocessingFingerprint = null;
                if (
                    services.GetService<IOptions<UpscalerConfig>>() is { Value: { } upscalerConfig }
                )
                {
                    preprocessingFingerprint = ImagePreprocessingFingerprint.Compute(
                        ImagePreprocessingOptions.FromConfigAndProfile(
                            upscalerConfig,
                            upscalerProfile
                        )
                    );
                }

                spoolContext = new PageUpscaleSpoolContext(
                    $"chapter-{chapter.Id}",
                    sourceFingerprint,
                    DestinationIdentity: upscaleTargetPath,
                    PipelineFingerprint: null,
                    SourcePath: fingerprintSourcePath ?? currentStoragePath,
                    PreprocessingFingerprint: preprocessingFingerprint
                );
            }

            var reporter = new Progress<UpscaleProgress>(p =>
            {
                if (progress is null)
                {
                    return;
                }

                if (p.Total.HasValue)
                {
                    progress.Total = p.Total.Value;
                }

                if (p.Current.HasValue)
                {
                    progress.Current = p.Current.Value;
                }

                if (p.Phase is not null)
                {
                    progress.Phase = p.Phase;
                }
            });

            // Per-page execution metadata the engine captured during inference, when the resolved
            // upscaler advertises the metadata capability. Null when the run produced none; the
            // post-compute transaction persists it with the published archive.
            IReadOnlyList<PageUpscaleMetadata>? renderedPages = null;

            try
            {
                // Inference runs with no library mutation gate held: a rename, integrity scan or
                // other library mutation may complete while the upscaler works (~minutes). The
                // output lands at the private run staging path and is published under a short
                // post-compute transaction below.
                // Only an actually validated private prefetched input may skip preprocessing and go
                // straight to inference; a raw source snapshot (stale/moved prefetch fallback or a
                // pass-through prefetch) must run the full pipeline so it is preprocessed first.
                if (upscaler is IUpscalerWithMetadata metadataUpscaler)
                {
                    // The metadata overload writes the same output archive as the plain overload and
                    // additionally returns the engine's per-page execution metadata.
                    UpscaledChapterResult metadataResult = inferenceInput is not null
                        ? await metadataUpscaler.UpscalePreprocessedWithMetadataAsync(
                            inferenceInput,
                            runStagingPath,
                            upscalerProfile,
                            reporter,
                            spoolContext,
                            cancellationToken
                        )
                        : await metadataUpscaler.UpscaleWithMetadataAsync(
                            upscalerInputPath,
                            runStagingPath,
                            upscalerProfile,
                            reporter,
                            spoolContext,
                            cancellationToken
                        );
                    renderedPages = metadataResult.Pages;
                }
                else if (spoolAwareUpscaler is not null && spoolContext is not null)
                {
                    if (inferenceInput is not null)
                    {
                        await spoolAwareUpscaler.UpscalePreprocessedAsync(
                            inferenceInput,
                            runStagingPath,
                            upscalerProfile,
                            reporter,
                            spoolContext,
                            cancellationToken
                        );
                    }
                    else
                    {
                        await spoolAwareUpscaler.Upscale(
                            upscalerInputPath,
                            runStagingPath,
                            upscalerProfile,
                            reporter,
                            spoolContext,
                            cancellationToken
                        );
                    }
                }
                else if (inferenceInput is not null)
                {
                    await upscaler.UpscalePreprocessedAsync(
                        inferenceInput,
                        runStagingPath,
                        upscalerProfile,
                        reporter,
                        cancellationToken
                    );
                }
                else
                {
                    await upscaler.Upscale(
                        upscalerInputPath,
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

                throw;
            }

            inferenceSucceeded = true;
            return new StagedInferenceResult(
                deletionMarkers,
                dbContext,
                metadataHandling,
                fileSystem,
                logger,
                chapter,
                upscalerProfile,
                originalLibrary,
                protectedOriginals!,
                upscaleTargetPath,
                runStagingPath,
                runPrivateArtifacts,
                renderedPages,
                spoolContext?.SourceFingerprint
            );
        }
        finally
        {
            // Run-owned private artifacts are not library mutations: remove only this run's exact
            // staging/snapshot files (at the original and any relocated library root), never the
            // destination or a durable staged/backup artifact. When inference succeeded, hand
            // runStagingPath off to the caller (ExecuteAsync or FinalizeUpscaleHandler) so the
            // publish step owns its cleanup.
            foreach (string artifactPath in runPrivateArtifacts)
            {
                if (
                    inferenceSucceeded
                    && string.Equals(artifactPath, runStagingPath, StringComparison.Ordinal)
                )
                {
                    continue;
                }

                DeleteRunPrivateArtifact(artifactPath, logger);
            }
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

    /// <summary>
    ///     Result of inspecting the durable safety-artifact directories around a publish.
    ///     <see cref="Reliable" /> is false when a directory could not be enumerated, so no
    ///     before/after conclusion can be drawn; callers fail closed (retry) rather than treating the
    ///     scan as proof that no durable artifact exists.
    /// </summary>
    /// <param name="ArtifactPaths">
    ///     Normalized full paths of the durable staged/backup artifacts found (empty when the scan
    ///     was unreliable and nothing could be enumerated).
    /// </param>
    private readonly record struct DurableArtifactScan(
        bool Reliable,
        IReadOnlySet<string> ArtifactPaths
    );

    /// <summary>
    ///     Test seam: replaces <see cref="Directory.EnumerateFiles(string)" /> inside
    ///     <see cref="ScanDurableSafetyArtifacts" /> so tests can make the durable-artifact scan
    ///     fail deterministically. Null outside tests: production always enumerates the directory.
    /// </summary>
    internal static Func<string, IEnumerable<string>>? EnumerateFilesForTests { get; set; }

    /// <summary>
    ///     Scans <paramref name="directories" /> for durable safety artifacts (staged/backup) and
    ///     reports their normalized full paths. A missing/whitespace directory contributes nothing;
    ///     a directory that exists but cannot be enumerated makes the scan unreliable (never throws).
    /// </summary>
    private static DurableArtifactScan ScanDurableSafetyArtifacts(params string?[] directories)
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string? directory in directories)
        {
            if (string.IsNullOrWhiteSpace(directory))
            {
                continue;
            }

            try
            {
                if (!Directory.Exists(directory))
                {
                    continue;
                }

                Func<string, IEnumerable<string>> enumerate = EnumerateFilesForTests
                    ?? Directory.EnumerateFiles;
                foreach (string entry in enumerate(directory))
                {
                    string name = Path.GetFileName(entry);
                    if (
                        TempSiblingPath.IsStagedSafetyName(name)
                        || TempSiblingPath.IsBackupSafetyName(name)
                    )
                    {
                        paths.Add(
                            PhysicalPathResolver.TryNormalizeFullPath(entry, out string normalized)
                                ? normalized
                                : entry
                        );
                    }
                }
            }
            catch (Exception)
            {
                // Fail closed: an uninspectable directory may hold a durable artifact, so the scan
                // cannot conclude that none exists.
                return new DurableArtifactScan(false, paths);
            }
        }

        return new DurableArtifactScan(true, paths);
    }

    /// <summary>
    ///     Resolves the durable safety artifact that this run's publish produced or reported, so the
    ///     caller can decide between a retry and a recovery handoff. An artifact is this run's own
    ///     when it appeared after the pre-publish scan (the diff excludes durable artifacts that
    ///     already existed near the staging/destination directories) or when the boundary reported
    ///     <paramref name="reportedRecoveryPath" /> as a durable artifact that was not pre-existing.
    ///     Returns null when either scan is unreliable (the caller must fail closed) or when no own
    ///     durable artifact exists.
    /// </summary>
    private static string? ResolveOwnDurableSafetyArtifact(
        IFileSystem fileSystem,
        DurableArtifactScan before,
        DurableArtifactScan after,
        string runStagingPath,
        string? reportedRecoveryPath
    )
    {
        if (!before.Reliable || !after.Reliable)
        {
            // Unreliable inspection: the caller cannot prove no durable artifact exists, so it must
            // fail closed rather than hand off to recovery or report success.
            return null;
        }

        foreach (string path in after.ArtifactPaths)
        {
            if (!before.ArtifactPaths.Contains(path))
            {
                return path;
            }
        }

        if (
            !string.IsNullOrWhiteSpace(reportedRecoveryPath)
            && IsDurableRecoveryArtifact(fileSystem, reportedRecoveryPath, runStagingPath)
            && !before.ArtifactPaths.Contains(
                PhysicalPathResolver.TryNormalizeFullPath(
                    reportedRecoveryPath,
                    out string normalizedRecovery
                )
                    ? normalizedRecovery
                    : reportedRecoveryPath
            )
        )
        {
            return reportedRecoveryPath;
        }

        return null;
    }

    private enum PostComputeOutcome
    {
        Completed,
        Retry,
        EnqueueRecovery,

        /// <summary>
        ///     The chapter was deleted or marked for deletion (or its published destination was
        ///     undone for that reason): this run's own artifacts were discarded and no integrity
        ///     recovery is scheduled for an intentionally deleted chapter.
        /// </summary>
        DiscardedDueToDeletion,
    }

    /// <summary>
    ///     Result of validating a private prefetched input against the chapter's current source
    ///     before inference: the bytes are still current, or they went stale (the source moved or was
    ///     replaced) and must be re-materialized from a fresh snapshot.
    /// </summary>
    private enum PrefetchedInputValidation
    {
        Valid,
        Stale,
    }

    /// <summary>
    ///     Publishes the run's private staging archive to the chapter's current canonical path and
    ///     reconciles the committed output, holding the library mutation gate only for this short
    ///     post-compute transaction (never for inference). A rename may complete at any point before
    ///     the gate is acquired; the chapter row and library roots are reloaded and the protected
    ///     original index is reloaded fresh under the held gate. If the library roots change while
    ///     waiting for the gate, the transaction is retried against the current roots (bounded).
    /// </summary>
    private Task PublishAndReconcileUpscaledOutputAsync(
        IServiceProvider services,
        IDeletionMarkerQuery deletionMarkers,
        ApplicationDbContext dbContext,
        IMetadataHandlingService metadataHandling,
        IFileSystem fileSystem,
        ILogger logger,
        Chapter chapter,
        UpscalerProfile upscalerProfile,
        Library originalLibrary,
        OriginalArchiveIndex protectedOriginals,
        string oldTargetPath,
        string runStagingPath,
        List<string> runPrivateArtifacts,
        IReadOnlyList<PageUpscaleMetadata>? renderedPages,
        bool updateIfProfileNew,
        CancellationToken cancellationToken
    ) =>
        PublishAndReconcileUpscaledOutputCoreAsync(
            services,
            deletionMarkers,
            dbContext,
            metadataHandling,
            fileSystem,
            logger,
            chapter,
            upscalerProfile,
            originalLibrary,
            protectedOriginals,
            oldTargetPath,
            runStagingPath,
            runPrivateArtifacts,
            renderedPages,
            updateIfProfileNew,
            chapter.MangaId,
            chapter.RelativePath,
            chapter.FileName,
            cancellationToken
        );

    private async Task PublishAndReconcileUpscaledOutputCoreAsync(
        IServiceProvider services,
        IDeletionMarkerQuery deletionMarkers,
        ApplicationDbContext dbContext,
        IMetadataHandlingService metadataHandling,
        IFileSystem fileSystem,
        ILogger logger,
        Chapter chapter,
        UpscalerProfile upscalerProfile,
        Library originalLibrary,
        OriginalArchiveIndex protectedOriginals,
        string oldTargetPath,
        string runStagingPath,
        List<string> runPrivateArtifacts,
        IReadOnlyList<PageUpscaleMetadata>? renderedPages,
        bool updateIfProfileNew,
        int plannedMangaId,
        string plannedRelativePath,
        string plannedFileName,
        CancellationToken cancellationToken
    )
    {
        const int maxAttempts = 4;
        string currentRunStagingPath = runStagingPath;
        // The identity this run's output was computed for: the publish guard below compares the
        // fresh row against these so a rename/merge re-resolves the destination while a deletion
        // (marker or absent row) discards the output instead of publishing it.
        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            await OriginalArchiveProtectionPreflight.ReloadChapterGraphAsync(
                dbContext,
                chapter,
                cancellationToken
            );
            Library currentLibrary = chapter.Manga?.Library ?? originalLibrary;
            string? publishTarget = chapter.UpscaledFullPath;
            if (
                publishTarget is null
                || string.IsNullOrWhiteSpace(currentLibrary.UpscaledLibraryPath)
            )
            {
                string reason =
                    "The chapter has no current upscaled path or library root after upscaling.";
                logger.LogWarning(
                    "Upscaled chapter {ChapterId} could not be published: {Reason} No publish was attempted, so no durable recovery artifact exists; the task will be retried.",
                    chapter.Id,
                    reason
                );
                throw new IOException(
                    $"Upscaled chapter {chapter.Id} could not be published: {reason} No publish was attempted, so no durable recovery artifact exists; the task will be retried."
                );
            }

            string[] currentRoots = BuildLibraryRoots(
                currentLibrary.NotUpscaledLibraryPath,
                currentLibrary.UpscaledLibraryPath
            );
            LibraryMutationSession? session = await LibraryMutationSession.TryAcquireAsync(
                currentRoots,
                protectedOriginals,
                token => OriginalArchiveIndex.LoadForLibraryAsync(dbContext, currentLibrary, token),
                logger,
                cancellationToken,
                reuseValidatedSnapshot: true
            );
            if (session is null)
            {
                logger.LogWarning(
                    "Upscaled chapter {ChapterId} could not be published: a current versioned original archive index could not be validated under the library mutation gate after upscaling. No publish was attempted, so no durable recovery artifact exists; the task will be retried.",
                    chapter.Id
                );
                throw new IOException(
                    $"Upscaled chapter {chapter.Id} could not be published: a current versioned original archive index could not be validated under the library mutation gate after upscaling. No publish was attempted, so no durable recovery artifact exists; the task will be retried."
                );
            }

            bool retry = false;
            PostComputeOutcome outcome;
            try
            {
                // Re-read the row under the held gate: the chapter may have been renamed (or moved
                // to another library) while waiting for the gate.
                await OriginalArchiveProtectionPreflight.ReloadChapterGraphAsync(
                    dbContext,
                    chapter,
                    cancellationToken
                );

                // Orphan-free publish invariant: under the held gate and before any publish/move,
                // validate against fresh rows and active deletion markers. A deletion commits its
                // marker before acquiring this gate, so a marker seen here wins: discard only this
                // run's private staging artifacts (the caller's cleanup owns them) without
                // publishing and without integrity recovery for an intentionally deleted chapter.
                ChapterPublishGuardResult publishGuard =
                    await ChapterPublishGuard.TryValidateChapterPublishAsync(
                        dbContext,
                        deletionMarkers,
                        chapter.Id,
                        plannedMangaId,
                        plannedRelativePath,
                        plannedFileName,
                        cancellationToken
                    );
                if (
                    publishGuard.Outcome
                    is ChapterPublishValidationOutcome.ChapterMissing
                        or ChapterPublishValidationOutcome.MangaMissing
                        or ChapterPublishValidationOutcome.DeletionMarked
                )
                {
                    logger.LogWarning(
                        "Upscaled chapter {ChapterId} was deleted or is marked for deletion while its output was computed ({Outcome}: {Reason}); discarding this run's private staging artifacts without publishing and without scheduling integrity recovery.",
                        chapter.Id,
                        publishGuard.Outcome,
                        publishGuard.Reason
                    );
                    return;
                }

                if (publishGuard.Outcome == ChapterPublishValidationOutcome.ChapterChanged)
                {
                    // A rename/merge moved the chapter: the row was reloaded under the gate above,
                    // so the destination re-resolved below is the fresh current path — never the
                    // old one.
                    logger.LogInformation(
                        "Chapter {ChapterId} changed while its upscaled output was computed ({Reason}); re-resolving the publish destination from the row reloaded under the gate.",
                        chapter.Id,
                        publishGuard.Reason
                    );
                }

                Library publishLibrary = chapter.Manga?.Library ?? currentLibrary;
                publishTarget = chapter.UpscaledFullPath;
                string[] requiredRoots = BuildLibraryRoots(
                    publishLibrary.NotUpscaledLibraryPath,
                    publishLibrary.UpscaledLibraryPath
                );
                if (
                    publishTarget is null
                    || string.IsNullOrWhiteSpace(publishLibrary.UpscaledLibraryPath)
                )
                {
                    // The row was reloaded under the held gate: the library no longer names a
                    // publish target. No publish was attempted, so this run owns no durable recovery
                    // artifact and its computed staging output is about to be discarded by the
                    // private-artifact cleanup. Fail retryably rather than reporting success and
                    // handing nothing to integrity recovery.
                    string reason =
                        "The chapter has no current upscaled path or library root after upscaling.";
                    logger.LogWarning(
                        "Upscaled chapter {ChapterId} could not be published after waiting for the library mutation gate: {Reason} No publish was attempted, so no durable recovery artifact exists; the task will be retried.",
                        chapter.Id,
                        reason
                    );
                    throw new IOException(
                        $"Upscaled chapter {chapter.Id} could not be published after waiting for the library mutation gate: {reason} No publish was attempted, so no durable recovery artifact exists; the task will be retried."
                    );
                }
                else if (!session.Batch.CoversAll(requiredRoots))
                {
                    // The library roots changed while this attempt waited for the gate; dispose and
                    // retry against the current roots (bounded). The staging artifact is relocated
                    // only on the retry attempt, under the fresh session that actually covers the
                    // new library root.
                    retry = true;
                    outcome = PostComputeOutcome.Retry;
                }
                else if (
                    !TryRelocateRunStagingArtifact(
                        fileSystem,
                        session,
                        publishLibrary.UpscaledLibraryPath!,
                        currentRunStagingPath,
                        runPrivateArtifacts,
                        chapter.Id,
                        logger,
                        out string relocatedRunStagingPath
                    )
                )
                {
                    logger.LogWarning(
                        "Upscaled chapter {ChapterId} could not be published: this run's staging archive at {StagingPath} could not be relocated to the chapter's current upscaled library root '{UpscaledRoot}'. No publish was attempted, so no durable recovery artifact exists; the task will be retried.",
                        chapter.Id,
                        currentRunStagingPath,
                        publishLibrary.UpscaledLibraryPath
                    );
                    throw new IOException(
                        $"Upscaled chapter {chapter.Id} could not be published: this run's staging archive at {currentRunStagingPath} could not be relocated to the chapter's current upscaled library root '{publishLibrary.UpscaledLibraryPath}'. No publish was attempted, so no durable recovery artifact exists; the task will be retried."
                    );
                }
                else
                {
                    currentRunStagingPath = relocatedRunStagingPath;
                    outcome = await RunPostComputeTransactionAsync(
                        services,
                        dbContext,
                        metadataHandling,
                        fileSystem,
                        logger,
                        chapter,
                        upscalerProfile,
                        publishLibrary,
                        publishTarget,
                        oldTargetPath,
                        currentRunStagingPath,
                        session,
                        renderedPages,
                        updateIfProfileNew,
                        cancellationToken
                    );
                }
            }
            finally
            {
                await session.DisposeAsync();
            }

            if (retry)
            {
                continue;
            }

            if (outcome == PostComputeOutcome.EnqueueRecovery)
            {
                await TryEnqueueIntegrityRecoveryAsync(services, chapter, logger);
            }

            // PostComputeOutcome.DiscardedDueToDeletion intentionally falls through here: the run's
            // own destination/staging was already discarded and an intentionally deleted chapter
            // must not be handed to integrity recovery. The caller's private-artifact cleanup
            // removes this run's staging/snapshot files.
            return;
        }

        logger.LogWarning(
            "Upscaled chapter {ChapterId} could not be published because the chapter's library kept changing while waiting for the library mutation gate. No publish was attempted, so no durable recovery artifact exists; the task will be retried.",
            chapter.Id
        );
        throw new IOException(
            $"Upscaled chapter {chapter.Id} could not be published because the chapter's library kept changing while waiting for the library mutation gate. No publish was attempted, so no durable recovery artifact exists; the task will be retried."
        );
    }

    private async Task<PostComputeOutcome> RunPostComputeTransactionAsync(
        IServiceProvider services,
        ApplicationDbContext dbContext,
        IMetadataHandlingService metadataHandling,
        IFileSystem fileSystem,
        ILogger logger,
        Chapter chapter,
        UpscalerProfile upscalerProfile,
        Library publishLibrary,
        string publishTarget,
        string oldTargetPath,
        string runStagingPath,
        LibraryMutationSession session,
        IReadOnlyList<PageUpscaleMetadata>? renderedPages,
        bool updateIfProfileNew,
        CancellationToken cancellationToken
    )
    {
        string? publishDirectory = Path.GetDirectoryName(publishTarget);
        bool createdPublishDirectory = false;
        if (!string.IsNullOrEmpty(publishDirectory) && !Directory.Exists(publishDirectory))
        {
            session.MarkMutationStarting();
            fileSystem.CreateDirectory(publishDirectory);
            createdPublishDirectory = true;
        }

        OriginalArchiveIndex publishOriginals = session.Index;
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
            await OriginalArchiveProtectionPreflight.ReloadChapterGraphAsync(
                dbContext,
                chapter,
                classifyToken
            );
            string freshSeries = chapter.Manga?.PrimaryTitle ?? expectedSeries;
            Library currentPublishLibrary = chapter.Manga?.Library ?? publishLibrary;
            string[] classifierRoots = BuildLibraryRoots(
                currentPublishLibrary.NotUpscaledLibraryPath,
                currentPublishLibrary.UpscaledLibraryPath
            );
            if (!session.Batch.CoversAll(classifierRoots))
            {
                return ArchivePublishTargetDecision.PreserveAndStage(
                    "the chapter's library root changed while classifying the existing upscaled target; preserving it and staging the new output durably"
                );
            }

            string? freshSourcePath = string.IsNullOrWhiteSpace(
                currentPublishLibrary.NotUpscaledLibraryPath
            )
                ? null
                : Path.Combine(currentPublishLibrary.NotUpscaledLibraryPath, chapter.RelativePath);
            if (freshSourcePath is null)
            {
                return ArchivePublishTargetDecision.PreserveAndStage(
                    "the chapter has no current original archive path to verify the existing upscaled target; preserving it and staging the new output durably"
                );
            }

            IReadOnlyCollection<string> freshOwnedTitles =
                await MangaOwnership.LoadOwnedSeriesTitlesAsync(
                    dbContext,
                    chapter,
                    logger,
                    classifyToken
                );
            // The session's versioned index was loaded under this still-held gate and no mutation
            // version has been published yet, so it is the current under-gate snapshot (no extra
            // index load needed while classifying).
            (bool verified, string? failureReason) =
                await UpscaledChapterFileHelper.TryVerifyAdoptableTargetAsync(
                    fileSystem,
                    metadataHandling,
                    logger,
                    chapter,
                    freshSourcePath,
                    existingTarget,
                    freshSeries,
                    freshOwnedTitles,
                    classifyToken,
                    session.Index,
                    freshSourcePath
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

            if (updateIfProfileNew)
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
        // Pre-existence signal for the mark-conflict cleanup below: only a destination this run
        // created (no pre-existing/ambiguous target) may be deleted when the chapter row turns out
        // to be deleted/changed after publishing. Never delete pre-existing data.
        bool destinationExistedBeforePublish = File.Exists(publishTarget);
        // Snapshot the durable safety artifacts around the publish so only artifacts this publish
        // produced are attributed to this run (ResolveOwnDurableSafetyArtifact diffs before/after).
        DurableArtifactScan artifactsBeforePublish = ScanDurableSafetyArtifacts(
            Path.GetDirectoryName(runStagingPath),
            Path.GetDirectoryName(publishTarget)
        );
        try
        {
            publishResult = await ArchiveMutationBoundary.PublishStagedArchiveAsync(
                new ArchivePublishRequest(
                    runStagingPath,
                    publishTarget,
                    publishLibrary.UpscaledLibraryPath!,
                    publishOriginals,
                    chapter.Id,
                    ClassifyExistingTargetAsync
                ),
                fileSystem,
                logger,
                cancellationToken,
                heldLibraryBatch: session.Batch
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
                CleanupCreatedLibraryDirectory(
                    publishDirectory,
                    publishLibrary,
                    logger,
                    session.Batch
                );
            }

            logger.LogError(
                ex,
                "Publishing the upscaled output for chapter {ChapterId} failed unexpectedly; leaving the chapter without marking it upscaled.",
                chapter.Id
            );

            DurableArtifactScan artifactsAfterPublish = ScanDurableSafetyArtifacts(
                Path.GetDirectoryName(runStagingPath),
                Path.GetDirectoryName(publishTarget)
            );
            string? ownDurableArtifact = ResolveOwnDurableSafetyArtifact(
                fileSystem,
                artifactsBeforePublish,
                artifactsAfterPublish,
                runStagingPath,
                reportedRecoveryPath: null
            );
            if (ownDurableArtifact is not null)
            {
                // This publish produced a durable recovery artifact before failing: preserve
                // everything and hand the preserved files to integrity recovery instead of
                // retrying over them.
                logger.LogWarning(
                    "Publishing the upscaled output for chapter {ChapterId} failed unexpectedly but this run's durable recovery artifact '{OwnDurableArtifact}' was preserved; handing off to integrity recovery.",
                    chapter.Id,
                    ownDurableArtifact
                );
                return PostComputeOutcome.EnqueueRecovery;
            }

            // This run produced no durable artifact (the computed output would otherwise be silently
            // discarded by the private-artifact cleanup), or the directories could not be examined.
            // Fail closed with a retryable error rather than handing off to recovery.
            throw new IOException(
                $"Publishing the upscaled output for chapter {chapter.Id} failed unexpectedly and this run produced no durable staged/backup recovery artifact near the staging archive or the destination (or the directories could not be examined); the task will be retried.",
                ex
            );
        }

        if (!publishResult.IsSatisfied)
        {
            if (createdPublishDirectory)
            {
                CleanupCreatedLibraryDirectory(
                    publishDirectory,
                    publishLibrary,
                    logger,
                    session.Batch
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

            // Determine whether this publish produced (or reported) its own durable safety
            // artifact. The before/after diff excludes durable artifacts that already existed near
            // the staging/destination directories before this publish.
            DurableArtifactScan artifactsAfterPublish = ScanDurableSafetyArtifacts(
                Path.GetDirectoryName(runStagingPath),
                Path.GetDirectoryName(publishTarget)
            );

            if (!artifactsBeforePublish.Reliable || !artifactsAfterPublish.Reliable)
            {
                // Fail closed: the directories could not be examined, so this run cannot prove that
                // no durable artifact exists. Retry rather than hand off to recovery over an
                // unknown state.
                logger.LogWarning(
                    "Publishing upscaled output for chapter {ChapterId} did not complete and the durable safety-artifact directories could not be examined: {Reason} The task will be retried.",
                    chapter.Id,
                    publishResult.Reason
                );
                throw new IOException(
                    $"Publishing upscaled output for chapter {chapter.Id} did not complete and the durable safety-artifact directories could not be examined: {publishResult.Reason ?? "no reason was reported"} The task will be retried."
                );
            }

            string? ownDurableArtifact = ResolveOwnDurableSafetyArtifact(
                fileSystem,
                artifactsBeforePublish,
                artifactsAfterPublish,
                runStagingPath,
                publishResult.RecoveryPath
            );

            if (ownDurableArtifact is not null)
            {
                // This run's publish produced or reported a durable recovery artifact: preserve
                // everything, do not mark the chapter upscaled, and hand the preserved files to
                // integrity recovery.
                await OriginalArchiveProtectionPreflight.ReloadChapterGraphAsync(
                    dbContext,
                    chapter,
                    cancellationToken
                );
                logger.LogWarning(
                    "Upscaled chapter {ChapterId} was not marked upscaled because the publish did not complete: {Reason} This run's durable recovery artifact '{OwnDurableArtifact}' was preserved. All files were preserved for integrity recovery.",
                    chapter.Id,
                    publishResult.Reason,
                    ownDurableArtifact
                );
                return PostComputeOutcome.EnqueueRecovery;
            }

            // No durable artifact was produced by this run and the directories could be examined:
            // the computed output would otherwise be silently discarded by the private-artifact
            // cleanup with the task reported as successful. Fail retryably, preserving the
            // boundary's reason.
            logger.LogWarning(
                "Publishing upscaled output for chapter {ChapterId} did not complete and this run produced no durable recovery artifact: {Reason} The task will be retried.",
                chapter.Id,
                publishResult.Reason
            );
            throw new IOException(
                $"Publishing upscaled output for chapter {chapter.Id} did not complete and this run produced no durable staged/backup recovery artifact near the staging archive or the destination: {publishResult.Reason ?? "no reason was reported"} The task will be retried."
            );
        }

        string committedPath = publishResult.FinalPath ?? publishTarget;
        CleanupEmptySourceDirectoryUnderHeldBatch(
            chapter,
            oldTargetPath,
            publishLibrary,
            logger,
            session.Batch
        );

        // Reconcile the committed/adopted archive with the chapter's current row path/series; a
        // rename may commit while the publish/reconciliation is finishing.
        UpscaledFileReconciliationResult? reconciliation;
        try
        {
            reconciliation = await UpscaledChapterFileHelper.ReconcileCommittedUpscaledOutputAsync(
                fileSystem,
                metadataHandling,
                logger,
                chapter,
                committedPath,
                token =>
                    OriginalArchiveProtectionPreflight.ReloadChapterGraphAsync(
                        dbContext,
                        chapter,
                        token
                    ),
                cancellationToken,
                publishOwnedTitles,
                publishOriginals,
                token =>
                    OriginalArchiveIndex.LoadForLibraryAsync(
                        dbContext,
                        chapter.Manga?.Library ?? publishLibrary,
                        token
                    ),
                null,
                session.Batch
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
                await OriginalArchiveProtectionPreflight.ReloadChapterGraphAsync(
                    dbContext,
                    chapter,
                    cancellationToken
                );
            }
            catch (Exception reloadEx)
            {
                logger.LogWarning(
                    reloadEx,
                    "Could not reload chapter {ChapterId} after reconciliation failure; scheduling integrity recovery with the current tracked library.",
                    chapter.Id
                );
            }

            return PostComputeOutcome.EnqueueRecovery;
        }

        if (reconciliation is { IsSatisfied: true })
        {
            // Record the publish mutation on the session before the guarded write so the mutation
            // version is still published while the gate is held, including when the guarded write
            // finds the row was deleted/changed concurrently (files were already published).
            session.MarkMutationStarting();
            ChapterMarkUpscaledOutcome markOutcome =
                await ChapterRowWriteGuard.TryMarkUpscaledAsync(
                    dbContext,
                    chapter,
                    upscalerProfile.Id,
                    cancellationToken
                );
            if (markOutcome == ChapterMarkUpscaledOutcome.Updated)
            {
                await PersistUpscaledChapterPageMetadataAsync(
                    services,
                    logger,
                    chapter.Id,
                    publishResult,
                    committedPath,
                    renderedPages,
                    cancellationToken
                );
                return PostComputeOutcome.Completed;
            }

            // The destination file was created by this run itself (it did not exist before the
            // publish and the boundary committed to exactly this path) and no pre-existing or
            // ambiguous target was involved: when the row was deleted/changed concurrently, remove
            // only that destination under the still-held gate and discard this run's staging
            // (private-artifact cleanup) instead of preserving files for an intentionally deleted
            // chapter or scheduling integrity recovery for it. Pre-existing/ambiguous destinations
            // always fall through to preserve + recovery.
            bool destinationCreatedThisRun =
                !destinationExistedBeforePublish
                && string.Equals(committedPath, publishTarget, StringComparison.Ordinal);
            if (destinationCreatedThisRun)
            {
                try
                {
                    ArchiveDecision deleteDecision = await session.DeleteFileWithHeldGateAsync(
                        committedPath,
                        publishLibrary.UpscaledLibraryPath!,
                        logger,
                        chapter.Id,
                        operationTargetsOwnOriginal: false,
                        cancellationToken: cancellationToken,
                        invalidateProtectedOriginals: false
                    );
                    if (deleteDecision.Action == ArchiveMutationDecision.Proceed)
                    {
                        string? cleanupDirectory = Path.GetDirectoryName(committedPath);
                        if (cleanupDirectory is not null)
                        {
                            EmptyDirectoryCleanup.DeleteIfEmpty(
                                cleanupDirectory,
                                logger,
                                BuildLibraryRoots(
                                    publishLibrary.NotUpscaledLibraryPath,
                                    publishLibrary.UpscaledLibraryPath
                                ),
                                session.MarkMutationStarting
                            );
                        }

                        logger.LogWarning(
                            "Chapter {ChapterId} was {Outcome} concurrently after its upscaled output was published; deleted this run's created destination {CommittedPath} under the held gate and discarded this run's staging. No integrity recovery was scheduled for the intentionally deleted chapter.",
                            chapter.Id,
                            markOutcome == ChapterMarkUpscaledOutcome.Deleted
                                ? "deleted"
                                : "changed",
                            committedPath
                        );
                        return PostComputeOutcome.DiscardedDueToDeletion;
                    }

                    logger.LogWarning(
                        "Chapter {ChapterId} was {Outcome} concurrently after its upscaled output was published, but this run's created destination {CommittedPath} could not be deleted: {Reason}. It was preserved and integrity recovery was scheduled.",
                        chapter.Id,
                        markOutcome == ChapterMarkUpscaledOutcome.Deleted ? "deleted" : "changed",
                        committedPath,
                        deleteDecision.Reason ?? "the delete boundary refused without a reason"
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
                        "Chapter {ChapterId} was {Outcome} concurrently after its upscaled output was published, but deleting this run's created destination {CommittedPath} failed. It was preserved and integrity recovery was scheduled.",
                        chapter.Id,
                        markOutcome == ChapterMarkUpscaledOutcome.Deleted ? "deleted" : "changed",
                        committedPath
                    );
                }
            }

            logger.LogWarning(
                "Upscaled chapter {ChapterId} could not be marked upscaled because its row was {Outcome} concurrently; all published/reconciled files were preserved, the chapter was not overwritten, and integrity recovery was scheduled.",
                chapter.Id,
                markOutcome == ChapterMarkUpscaledOutcome.Deleted ? "deleted" : "changed"
            );
            return PostComputeOutcome.EnqueueRecovery;
        }

        // Never mark the chapter upscaled on an unverified/conflicting result. Reload the fresh row
        // (preserving whatever flags the database actually holds) and hand the preserved files to
        // integrity recovery.
        await OriginalArchiveProtectionPreflight.ReloadChapterGraphAsync(
            dbContext,
            chapter,
            cancellationToken
        );
        logger.LogWarning(
            "Upscaled chapter {ChapterId} was not marked upscaled after reconciliation failed: {Reason} All files were preserved for integrity recovery.",
            chapter.Id,
            reconciliation?.Reason ?? "the reconciliation helper returned no result"
        );
        return PostComputeOutcome.EnqueueRecovery;
    }

    /// <summary>
    ///     Persists the chapter's per-page rows after its upscaled output was published and the row
    ///     marked. A publish that adopted an existing destination kept that archive's own marker, so
    ///     the rows are synced from the marker on disk; a freshly published staged archive with
    ///     captured metadata writes the rows directly from it (the archive path also upserts the
    ///     sync state in the same step); without captured metadata the rows fall back to a marker
    ///     sync. Failures are logged and swallowed: the archive and its marker are the source of
    ///     truth, and the rows are a projection the marker sync can rebuild.
    /// </summary>
    private static async Task PersistUpscaledChapterPageMetadataAsync(
        IServiceProvider services,
        ILogger logger,
        int chapterId,
        UpscaledFileReconciliationResult publishResult,
        string committedPath,
        IReadOnlyList<PageUpscaleMetadata>? renderedPages,
        CancellationToken cancellationToken
    )
    {
        try
        {
            if (publishResult.Status == UpscaledReconciliationStatus.AlreadySatisfied)
            {
                // The adopted archive's marker, not this run's metadata, describes its pages.
                await SyncChapterPageMetadataAsync(
                    services,
                    logger,
                    chapterId,
                    committedPath,
                    cancellationToken
                );
            }
            else if (renderedPages is not null)
            {
                IChapterUpscaleMetadataService? metadataService =
                    services.GetService<IChapterUpscaleMetadataService>();
                if (metadataService is null)
                {
                    return;
                }

                await metadataService.ReplaceChapterPageMetadataAsync(
                    chapterId,
                    renderedPages,
                    committedPath,
                    cancellationToken
                );
            }
            else
            {
                await SyncChapterPageMetadataAsync(
                    services,
                    logger,
                    chapterId,
                    committedPath,
                    cancellationToken
                );
            }
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Failed to persist per-page upscale metadata for chapter {ChapterId} after publishing its upscaled output at '{Path}'; the archive and its marker remain the source of truth and the rows can be rebuilt by the marker sync.",
                chapterId,
                committedPath
            );
        }
    }

    private static async Task SyncChapterPageMetadataAsync(
        IServiceProvider services,
        ILogger logger,
        int chapterId,
        string committedPath,
        CancellationToken cancellationToken
    )
    {
        IChapterUpscaleSyncService? syncService = services.GetService<IChapterUpscaleSyncService>();
        if (syncService is null)
        {
            return;
        }

        ChapterUpscaleSyncResult sync = await syncService.SyncChapterAsync(
            chapterId,
            committedPath,
            cancellationToken
        );
        logger.LogDebug(
            "Synced per-page upscale metadata for chapter {ChapterId} from the published archive's marker: {Outcome} ({PagesWritten} page(s) written).",
            chapterId,
            sync.Outcome,
            sync.PagesWritten
        );
    }

    /// <summary>
    ///     Copies the current source archive into a private run snapshot under the upscaled library
    ///     root so the long inference can run without holding the library mutation gate and even if
    ///     a rename moves the source while it runs. The brief read lease validates the source/target
    ///     protection against a current versioned original index, opens the source stream with
    ///     rename-friendly sharing and is released without marking any mutation before the copy.
    /// </summary>
    private static async Task<string> CreatePrivateSourceSnapshotAsync(
        ApplicationDbContext dbContext,
        Chapter chapter,
        Library originalLibrary,
        OriginalArchiveIndex protectedOriginals,
        string snapshotPath,
        ILogger logger,
        CancellationToken cancellationToken
    )
    {
        const int maxAttempts = 3;
        FileStream? openedSource = null;
        string? attemptedSourcePath = null;

        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await OriginalArchiveProtectionPreflight.ReloadChapterGraphAsync(
                dbContext,
                chapter,
                cancellationToken
            );
            Library snapshotLibrary = chapter.Manga?.Library ?? originalLibrary;
            string[] libraryRoots = BuildLibraryRoots(
                snapshotLibrary.NotUpscaledLibraryPath,
                snapshotLibrary.UpscaledLibraryPath
            );

            LibraryMutationSession? readLease = await LibraryMutationSession.TryAcquireAsync(
                libraryRoots,
                protectedOriginals,
                freshOriginalsLoader: null,
                logger,
                cancellationToken
            );
            if (readLease is null)
            {
                // Another mutation completed since the pre-validation snapshot was loaded; reload a
                // fresh versioned index under the gate and re-run the protection checks.
                readLease = await LibraryMutationSession.TryAcquireAsync(
                    libraryRoots,
                    null,
                    token =>
                        OriginalArchiveIndex.LoadForLibraryAsync(dbContext, snapshotLibrary, token),
                    logger,
                    cancellationToken
                );
            }

            if (readLease is null)
            {
                throw new InvalidOperationException(
                    $"Refusing to upscale chapter \"{chapter.FileName}\" of {chapter.Manga?.PrimaryTitle}: a current versioned original archive index could not be validated under the library mutation gate before reading the source archive."
                );
            }

            bool retry = false;
            try
            {
                await OriginalArchiveProtectionPreflight.ReloadChapterGraphAsync(
                    dbContext,
                    chapter,
                    cancellationToken
                );
                Library currentLibrary = chapter.Manga?.Library ?? snapshotLibrary;
                string[] currentRoots = BuildLibraryRoots(
                    currentLibrary.NotUpscaledLibraryPath,
                    currentLibrary.UpscaledLibraryPath
                );
                if (!readLease.Batch.CoversAll(currentRoots))
                {
                    retry = true;
                }
                else
                {
                    attemptedSourcePath = Path.Combine(
                        currentLibrary.NotUpscaledLibraryPath,
                        chapter.RelativePath
                    );
                    string? currentTargetPath = chapter.UpscaledFullPath;
                    if (currentTargetPath is null)
                    {
                        throw new InvalidOperationException(
                            $"Refusing to upscale chapter \"{chapter.FileName}\" of {chapter.Manga?.PrimaryTitle}: the upscaled library path is not set."
                        );
                    }

                    if (
                        ArchiveFileSafety.ClassifyPathIdentity(
                            attemptedSourcePath,
                            currentTargetPath
                        ) != PathIdentity.Different
                    )
                    {
                        string message =
                            $"Refusing to upscale chapter \"{chapter.FileName}\" of {chapter.Manga?.PrimaryTitle}: source {attemptedSourcePath} and target {currentTargetPath} resolve to the same physical file (equal, aliased or unverifiable paths). The original archive must not be overwritten.";
                        logger.LogError(message);
                        throw new InvalidOperationException(message);
                    }

                    ArchiveDecision currentSourceProtection = readLease.Index.Evaluate(
                        attemptedSourcePath,
                        chapter.Id,
                        operationTargetsOwnOriginal: true,
                        logger
                    );
                    ArchiveDecision currentTargetProtection =
                        currentSourceProtection.Action == ArchiveMutationDecision.Proceed
                            ? readLease.Index.Evaluate(
                                currentTargetPath,
                                chapter.Id,
                                operationTargetsOwnOriginal: false,
                                logger
                            )
                            : currentSourceProtection;
                    if (
                        currentSourceProtection.Action != ArchiveMutationDecision.Proceed
                        || currentTargetProtection.Action != ArchiveMutationDecision.Proceed
                    )
                    {
                        string refusalReason =
                            currentSourceProtection.Action != ArchiveMutationDecision.Proceed
                                ? currentSourceProtection.Reason
                                : currentTargetProtection.Reason;
                        string message =
                            $"Refusing to upscale chapter \"{chapter.FileName}\" of {chapter.Manga?.PrimaryTitle}: the source or upscale target was refused by original archive protection: {refusalReason}. The original archive must not be overwritten.";
                        logger.LogError(message);
                        throw new InvalidOperationException(message);
                    }

                    try
                    {
                        openedSource = new FileStream(
                            attemptedSourcePath,
                            FileMode.Open,
                            FileAccess.Read,
                            FileShare.ReadWrite | FileShare.Delete,
                            bufferSize: 81920,
                            FileOptions.Asynchronous | FileOptions.SequentialScan
                        );
                    }
                    catch (FileNotFoundException)
                    {
                        retry = true;
                    }
                    catch (DirectoryNotFoundException)
                    {
                        retry = true;
                    }
                }
            }
            finally
            {
                // The read lease never marks a mutation (so no version is published) and is released
                // before copying. The opened handle keeps the archive readable if a rename moves or
                // deletes the original path while the private snapshot is copied.
                await readLease.DisposeAsync();
            }

            if (openedSource is not null)
            {
                break;
            }

            if (!retry || attempt == maxAttempts - 1)
            {
                throw new FileNotFoundException(
                    $"Refusing to upscale chapter \"{chapter.FileName}\" of {chapter.Manga?.PrimaryTitle}: the source archive '{attemptedSourcePath}' could not be opened for a private snapshot."
                );
            }
        }

        if (openedSource is null)
        {
            throw new IOException(
                $"Refusing to upscale chapter \"{chapter.FileName}\" of {chapter.Manga?.PrimaryTitle}: the private source snapshot could not be opened."
            );
        }

        try
        {
            await using (openedSource)
            await using (
                FileStream snapshot = new(
                    snapshotPath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    bufferSize: 81920,
                    FileOptions.Asynchronous | FileOptions.SequentialScan
                )
            )
            {
                await openedSource.CopyToAsync(snapshot, cancellationToken);
            }

            return snapshotPath;
        }
        catch
        {
            DeleteRunPrivateArtifact(snapshotPath, logger);
            throw;
        }
    }

    /// <summary>
    ///     Validates the chapter's current source/target state under a brief library mutation read
    ///     lease before a private prefetched input is fed to inference. The prefetch ran before
    ///     this task consumed it, so a rename or library change may have moved the chapter in the
    ///     meantime: the current row, library roots, source existence, source/target identity and
    ///     original-archive protection are re-checked, refreshing the versioned index when a
    ///     mutation completed and retrying a bounded number of times while the state converges.
    ///     When <paramref name="expectedFingerprint" /> is supplied, the source's current identity is
    ///     compared against it as well: a different source path, a replaced/rewritten source, or a
    ///     source that never reappears makes the prefetched bytes stale (the caller re-materializes
    ///     them from a fresh snapshot) instead of feeding them to inference. No copy is made: the
    ///     private input already owns its bytes.
    /// </summary>
    /// <returns>
    ///     <see cref="PrefetchedInputValidation.Valid" /> when the prefetched input may be fed to
    ///     inference; <see cref="PrefetchedInputValidation.Stale" /> when its bytes no longer
    ///     correspond to the chapter's current source. Refusals (protection/identity/gate failures)
    ///     still throw.
    /// </returns>
    private static async Task<PrefetchedInputValidation> ValidatePrefetchedInputAsync(
        ApplicationDbContext dbContext,
        Chapter chapter,
        Library originalLibrary,
        OriginalArchiveIndex protectedOriginals,
        SourceArchiveFingerprint? expectedFingerprint,
        ILogger logger,
        CancellationToken cancellationToken
    )
    {
        const int maxAttempts = 3;
        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await OriginalArchiveProtectionPreflight.ReloadChapterGraphAsync(
                dbContext,
                chapter,
                cancellationToken
            );
            Library snapshotLibrary = chapter.Manga?.Library ?? originalLibrary;
            string[] libraryRoots = BuildLibraryRoots(
                snapshotLibrary.NotUpscaledLibraryPath,
                snapshotLibrary.UpscaledLibraryPath
            );

            LibraryMutationSession? readLease = await LibraryMutationSession.TryAcquireAsync(
                libraryRoots,
                protectedOriginals,
                freshOriginalsLoader: null,
                logger,
                cancellationToken
            );
            if (readLease is null)
            {
                // Another mutation completed since the pre-validation snapshot was loaded; reload
                // a fresh versioned index under the gate and re-run the protection checks.
                readLease = await LibraryMutationSession.TryAcquireAsync(
                    libraryRoots,
                    null,
                    token =>
                        OriginalArchiveIndex.LoadForLibraryAsync(dbContext, snapshotLibrary, token),
                    logger,
                    cancellationToken
                );
            }

            if (readLease is null)
            {
                throw new InvalidOperationException(
                    $"Refusing to upscale chapter \"{chapter.FileName}\" of {chapter.Manga?.PrimaryTitle}: a current versioned original archive index could not be validated under the library mutation gate before upscaling the prefetched input."
                );
            }

            bool retry = false;
            try
            {
                await OriginalArchiveProtectionPreflight.ReloadChapterGraphAsync(
                    dbContext,
                    chapter,
                    cancellationToken
                );
                Library currentLibrary = chapter.Manga?.Library ?? snapshotLibrary;
                string[] currentRoots = BuildLibraryRoots(
                    currentLibrary.NotUpscaledLibraryPath,
                    currentLibrary.UpscaledLibraryPath
                );
                if (!readLease.Batch.CoversAll(currentRoots))
                {
                    retry = true;
                }
                else
                {
                    string currentSourcePath = Path.Combine(
                        currentLibrary.NotUpscaledLibraryPath,
                        chapter.RelativePath
                    );
                    string? currentTargetPath = chapter.UpscaledFullPath;
                    if (currentTargetPath is null)
                    {
                        throw new InvalidOperationException(
                            $"Refusing to upscale chapter \"{chapter.FileName}\" of {chapter.Manga?.PrimaryTitle}: the upscaled library path is not set."
                        );
                    }

                    if (
                        ArchiveFileSafety.ClassifyPathIdentity(currentSourcePath, currentTargetPath)
                        != PathIdentity.Different
                    )
                    {
                        string message =
                            $"Refusing to upscale chapter \"{chapter.FileName}\" of {chapter.Manga?.PrimaryTitle}: source {currentSourcePath} and target {currentTargetPath} resolve to the same physical file (equal, aliased or unverifiable paths). The original archive must not be overwritten.";
                        logger.LogError(message);
                        throw new InvalidOperationException(message);
                    }

                    ArchiveDecision currentSourceProtection = readLease.Index.Evaluate(
                        currentSourcePath,
                        chapter.Id,
                        operationTargetsOwnOriginal: true,
                        logger
                    );
                    ArchiveDecision currentTargetProtection =
                        currentSourceProtection.Action == ArchiveMutationDecision.Proceed
                            ? readLease.Index.Evaluate(
                                currentTargetPath,
                                chapter.Id,
                                operationTargetsOwnOriginal: false,
                                logger
                            )
                            : currentSourceProtection;
                    if (
                        currentSourceProtection.Action != ArchiveMutationDecision.Proceed
                        || currentTargetProtection.Action != ArchiveMutationDecision.Proceed
                    )
                    {
                        string refusalReason =
                            currentSourceProtection.Action != ArchiveMutationDecision.Proceed
                                ? currentSourceProtection.Reason
                                : currentTargetProtection.Reason;
                        string message =
                            $"Refusing to upscale chapter \"{chapter.FileName}\" of {chapter.Manga?.PrimaryTitle}: the source or upscale target was refused by original archive protection: {refusalReason}. The original archive must not be overwritten.";
                        logger.LogError(message);
                        throw new InvalidOperationException(message);
                    }

                    if (expectedFingerprint is not null)
                    {
                        // The prefetched bytes were produced from the fingerprinted source. If the
                        // chapter now points at a different path, the input is stale (a rename or
                        // library change moved it) and must be re-materialized.
                        if (
                            !string.Equals(
                                NormalizeSourcePathForComparison(currentSourcePath),
                                NormalizeSourcePathForComparison(expectedFingerprint.SourcePath),
                                StringComparison.Ordinal
                            )
                        )
                        {
                            return PrefetchedInputValidation.Stale;
                        }

                        if (!File.Exists(currentSourcePath))
                        {
                            // The source may be mid-rename; retry so it can reappear. If it never
                            // does, the exhausted loop reports stale.
                            retry = true;
                        }
                        else if (
                            !SourceArchiveFingerprint.TryCapture(
                                currentSourcePath,
                                out SourceArchiveFingerprint? currentFingerprint
                            ) || !expectedFingerprint.Matches(currentFingerprint)
                        )
                        {
                            // The source was rewritten/replaced after the prefetch (or became
                            // unreadable): the prefetched bytes no longer correspond to it.
                            return PrefetchedInputValidation.Stale;
                        }
                    }
                    else if (!File.Exists(currentSourcePath))
                    {
                        // The source may be mid-rename; retry so it can reappear at its new path.
                        retry = true;
                    }
                }
            }
            finally
            {
                // The read lease never marks a mutation (so no version is published) and is
                // released before inference starts.
                await readLease.DisposeAsync();
            }

            if (!retry)
            {
                return PrefetchedInputValidation.Valid;
            }
        }

        if (expectedFingerprint is not null)
        {
            // The source never reappeared at the fingerprinted path, so the prefetched bytes cannot
            // be validated. Report stale so the caller re-materializes them from a fresh snapshot.
            return PrefetchedInputValidation.Stale;
        }

        throw new FileNotFoundException(
            $"Refusing to upscale chapter \"{chapter.FileName}\" of {chapter.Manga?.PrimaryTitle}: the source archive could not be located while validating the prefetched input."
        );
    }

    private static string NormalizeSourcePathForComparison(string path) =>
        PhysicalPathResolver.TryNormalizeFullPath(path, out string normalized) ? normalized : path;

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

    private static bool IsRunOwnedPrivateArtifactPath(string? path) =>
        !string.IsNullOrWhiteSpace(path)
        && TempSiblingPath.IsUpscaleRunArtifactName(Path.GetFileName(path));

    /// <summary>
    ///     True when <paramref name="path" /> is strictly inside <paramref name="upscaledRoot" /> by
    ///     the same normalized lexical/physical rule the publish boundary applies to a staged archive.
    /// </summary>
    private static bool IsStrictlyUnderUpscaledRoot(string? path, string? upscaledRoot)
    {
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(upscaledRoot))
        {
            return false;
        }

        if (
            !PhysicalPathResolver.TryNormalizeFullPath(path, out string normalizedPath)
            || !PhysicalPathResolver.TryNormalizeFullPath(upscaledRoot, out string normalizedRoot)
        )
        {
            return false;
        }

        return ArchiveFileSafety.IsStrictlyUnderDirectory(normalizedPath, normalizedRoot);
    }

    /// <summary>
    ///     Relocates the run's private staging archive into the chapter's current upscaled library
    ///     root when a library configuration change moved that root during inference. Called while
    ///     the library mutation session covering the new root is held; the mutation is marked before
    ///     any write. Never overwrites an existing file at the target path: a failed relocation
    ///     leaves the chapter destination untouched and returns false so the caller fails safe to
    ///     integrity recovery. Both the old and new paths are tracked in
    ///     <paramref name="runPrivateArtifacts" /> for the run's final cleanup.
    /// </summary>
    private static bool TryRelocateRunStagingArtifact(
        IFileSystem fileSystem,
        LibraryMutationSession session,
        string upscaledLibraryRoot,
        string currentRunStagingPath,
        List<string> runPrivateArtifacts,
        int chapterId,
        ILogger logger,
        out string relocatedRunStagingPath,
        CancellationToken cancellationToken = default
    )
    {
        relocatedRunStagingPath = currentRunStagingPath;
        if (IsStrictlyUnderUpscaledRoot(currentRunStagingPath, upscaledLibraryRoot))
        {
            return true;
        }

        cancellationToken.ThrowIfCancellationRequested();

        if (!IsRunOwnedPrivateArtifactPath(currentRunStagingPath))
        {
            logger.LogWarning(
                "Refusing to relocate staging archive {StagingPath} for chapter {ChapterId}: the path is not a run-owned upscale artifact.",
                currentRunStagingPath,
                chapterId
            );
            return false;
        }

        string stagingName = Path.GetFileName(currentRunStagingPath);
        string targetPath = Path.Combine(upscaledLibraryRoot, stagingName);
        if (File.Exists(targetPath) || fileSystem.FileExists(targetPath))
        {
            logger.LogWarning(
                "Cannot relocate staging archive {StagingPath} for chapter {ChapterId} to '{TargetPath}': a file already exists at the target path. Preserving both files for recovery.",
                currentRunStagingPath,
                chapterId,
                targetPath
            );
            return false;
        }

        bool SourceExists() =>
            File.Exists(currentRunStagingPath) || fileSystem.FileExists(currentRunStagingPath);
        bool TargetExists() => File.Exists(targetPath) || fileSystem.FileExists(targetPath);

        if (!SourceExists())
        {
            logger.LogWarning(
                "Cannot relocate staging archive {StagingPath} for chapter {ChapterId} to the current upscaled library root '{UpscaledRoot}': the staging archive does not exist.",
                currentRunStagingPath,
                chapterId,
                upscaledLibraryRoot
            );
            return false;
        }

        if (!Directory.Exists(upscaledLibraryRoot))
        {
            session.MarkMutationStarting();
            fileSystem.CreateDirectory(upscaledLibraryRoot);
        }

        // Track the target before writing so a partial/failed move or copy is cleaned by the run
        // cleanup; it was verified absent above and uses this run's private staging file name.
        runPrivateArtifacts.Add(targetPath);
        session.MarkMutationStarting();

        bool moveReportedFailure = false;
        Exception? moveFailure = null;
        try
        {
            fileSystem.Move(currentRunStagingPath, targetPath, overwrite: false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            moveReportedFailure = true;
            moveFailure = ex;
        }

        if (TargetExists() && !SourceExists())
        {
            relocatedRunStagingPath = targetPath;
            return true;
        }

        if (moveReportedFailure && SourceExists() && !TargetExists())
        {
            // A move across volumes fails instead of copying; copy and then remove the old-root
            // copy, preserving the source when anything fails.
            try
            {
                File.Copy(currentRunStagingPath, targetPath, overwrite: false);
                if (!File.Exists(targetPath))
                {
                    throw new IOException(
                        $"the copied staging archive '{targetPath}' could not be verified"
                    );
                }

                try
                {
                    File.Delete(currentRunStagingPath);
                }
                catch (Exception deleteEx)
                {
                    logger.LogWarning(
                        deleteEx,
                        "Relocated staging archive for chapter {ChapterId} to '{TargetPath}' but could not delete the old copy '{SourcePath}'; the run cleanup will remove it.",
                        chapterId,
                        targetPath,
                        currentRunStagingPath
                    );
                }

                relocatedRunStagingPath = targetPath;
                return true;
            }
            catch (Exception copyEx)
            {
                logger.LogWarning(
                    copyEx,
                    "Could not relocate staging archive {StagingPath} for chapter {ChapterId} to '{TargetPath}' (move error: {MoveError}); preserving all files for recovery.",
                    currentRunStagingPath,
                    chapterId,
                    targetPath,
                    moveFailure?.Message ?? "(none)"
                );
                return false;
            }
        }

        if (moveReportedFailure)
        {
            logger.LogWarning(
                moveFailure,
                "Could not relocate staging archive {StagingPath} for chapter {ChapterId} to '{TargetPath}'; preserving all files for recovery.",
                currentRunStagingPath,
                chapterId,
                targetPath
            );
            return false;
        }

        if (!TargetExists() || SourceExists())
        {
            logger.LogWarning(
                "Could not verify relocation of staging archive {StagingPath} for chapter {ChapterId} to '{TargetPath}' (source exists: {SourceExists}, target exists: {TargetExists}); preserving all files for recovery.",
                currentRunStagingPath,
                chapterId,
                targetPath,
                SourceExists(),
                TargetExists()
            );
            return false;
        }

        relocatedRunStagingPath = targetPath;
        return true;
    }

    /// <summary>
    ///     Removes this run's exact private staging/snapshot file if it still exists. These are
    ///     run-owned transient artifacts (never the destination or a durable staged/backup recovery
    ///     artifact) and are not library mutations, so removal is a direct delete.
    /// </summary>
    private static void DeleteRunPrivateArtifact(string artifactPath, ILogger logger)
    {
        if (!IsRunOwnedPrivateArtifactPath(artifactPath) || !File.Exists(artifactPath))
        {
            return;
        }

        try
        {
            File.Delete(artifactPath);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Could not remove this run's private upscale artifact {ArtifactPath}; the destination was not touched.",
                artifactPath
            );
        }
    }

    /// <summary>
    ///     Removes a publish directory created by this run when it is still empty while the caller's
    ///     library mutation batch is held. The directory is inside the upscaled library root, so the
    ///     held batch is marked only if the directory is actually deleted (and a concurrent writer's
    ///     content is never deleted).
    /// </summary>
    private static void CleanupCreatedLibraryDirectory(
        string? directory,
        Library library,
        ILogger logger,
        LibraryMutationBatch heldBatch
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
            EmptyDirectoryCleanup.DeleteIfEmpty(directory, logger, roots);
            return;
        }

        EmptyDirectoryCleanup.DeleteIfEmpty(
            directory,
            logger,
            roots,
            heldBatch.MarkMutationStarting
        );
    }

    private static void CleanupEmptySourceDirectoryUnderHeldBatch(
        Chapter chapter,
        string sourcePath,
        Library library,
        ILogger logger,
        LibraryMutationBatch heldBatch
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
            // The library root moved during inference: the old target directory lies outside every
            // root the held batch covers, so removing it (or any of its ancestors) would be an
            // untracked mutation. Leave the stale tree to the user / integrity recovery.
            logger.LogDebug(
                "Skipping empty-directory cleanup for chapter {ChapterId}: the source directory '{Directory}' is not strictly inside a library root covered by the held mutation batch.",
                chapter.Id,
                directory
            );
            return;
        }

        UpscaledChapterFileHelper.CleanupEmptySourceDirectory(
            chapter,
            sourcePath,
            logger,
            heldBatch,
            roots
        );
    }

    private sealed record UpscalePreflightResult(
        Library OriginalLibrary,
        string CurrentStoragePath,
        string UpscaleTargetPath,
        bool TargetExistedBeforeRun,
        ArchiveDecision RootDecision,
        PathIdentity ChapterIdentity,
        ArchiveDecision SourceProtection,
        ArchiveDecision TargetProtection
    );

    private static async Task TryEnqueueIntegrityRecoveryAsync(
        IServiceProvider services,
        Chapter chapter,
        ILogger logger
    )
    {
        Library? library = chapter.Manga?.Library;
        UnifiedTaskScheduler taskScheduler = services.GetRequiredService<UnifiedTaskScheduler>();
        await LibraryIntegrityRecoveryScheduler.TryEnqueueAsync(taskScheduler, library, logger);
    }

    /// <summary>
    /// Preprocesses the chapter for upscaling without performing the business checks
    /// (already-upscaled / split state). Used by the prefetch pipeline to get a head start
    /// while another chapter is being upscaled. Returns <c>null</c> when the chapter or
    /// profile can no longer be resolved.
    /// </summary>
    public async Task<IPreprocessedInput?> PreprocessForPrefetchAsync(
        LocalChapterUpscaleRequest request,
        CancellationToken cancellationToken
    )
    {
        var dbContext = services.GetRequiredService<ApplicationDbContext>();

        Chapter? chapter = await dbContext
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .FirstOrDefaultAsync(c => c.Id == request.ChapterId, cancellationToken);
        UpscalerProfile? profile = await dbContext.UpscalerProfiles.FirstOrDefaultAsync(
            c => c.Id == request.UpscalerProfileId,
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
            chapter.IsUpscaled
            && (!request.UpdateIfProfileNew || chapter.UpscalerProfile?.Id == profile.Id)
        )
        {
            return null;
        }

        string currentStoragePath = Path.Combine(
            chapter.Manga.Library.NotUpscaledLibraryPath,
            chapter.RelativePath
        );

        // Capture the source archive's identity before preprocessing so the consuming task can later
        // verify the prefetched bytes still correspond to the chapter's current source. When the
        // source is not stable across the preprocess (capture fails, or the before/after identities
        // differ), the result is discarded without being cached.
        if (
            !SourceArchiveFingerprint.TryCapture(
                currentStoragePath,
                out SourceArchiveFingerprint? capturedBefore
            )
        )
        {
            return null;
        }

        SourceArchiveFingerprint fingerprintBefore = capturedBefore!;
        var upscaler = services.GetRequiredService<IUpscaler>();
        IPreprocessedInput preprocessed = await upscaler.PreprocessAsync(
            currentStoragePath,
            profile,
            cancellationToken
        );

        if (
            !SourceArchiveFingerprint.TryCapture(
                currentStoragePath,
                out SourceArchiveFingerprint? capturedAfter
            ) || !fingerprintBefore.Matches(capturedAfter)
        )
        {
            // The source was rewritten/replaced (or became unreadable) while preprocessing ran: the
            // result no longer corresponds to a stable source. Discard it.
            preprocessed.Dispose();
            return null;
        }

        if (preprocessed is not IPrivatePreprocessedInput privatePreprocessed)
        {
            // A pass-through result only references the live library source path, which a
            // concurrent rename may move before the consuming task reads it. Never hand it over:
            // dispose it and let the consumer fall back to its private source snapshot.
            preprocessed.Dispose();
            return null;
        }

        // Hand the private result over wrapped with the captured fingerprint so the consuming task
        // can detect a source that went stale before feeding the prefetched bytes to inference.
        return new FingerprintedPrivatePreprocessedInput(privatePreprocessed, fingerprintBefore);
    }

    /// <summary>
    ///     Wraps a private preprocessed input together with the source fingerprint captured around
    ///     preprocessing, so the consuming task can verify the prefetched bytes still correspond to
    ///     the chapter's current source before inference. Forwards <see cref="InputPath" /> and
    ///     <see cref="Dispose" /> to the wrapped input.
    /// </summary>
    private sealed class FingerprintedPrivatePreprocessedInput(
        IPrivatePreprocessedInput inner,
        SourceArchiveFingerprint fingerprint
    ) : IPrivatePreprocessedInput
    {
        public string InputPath => inner.InputPath;

        public SourceArchiveFingerprint? SourceFingerprint { get; } = fingerprint;

        public IReadOnlyDictionary<string, PreprocessedPageMetadata>? PageMetadata =>
            inner.PageMetadata;

        public void Dispose() => inner.Dispose();
    }

    /// <summary>
    ///     Full streaming SHA-256 of a source archive, used as the stable content component of the
    ///     page-spool identity. The file is opened with rename/delete sharing because a concurrent
    ///     library rename may move the source path while the run is starting.
    /// </summary>
    private static async Task<string> ComputeFileSha256HexAsync(
        string path,
        CancellationToken cancellationToken
    )
    {
        await using FileStream stream = new(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 81920,
            FileOptions.Asynchronous | FileOptions.SequentialScan
        );
        using var sha256 = SHA256.Create();
        byte[] hash = await sha256.ComputeHashAsync(stream, cancellationToken);
        return Convert.ToHexStringLower(hash);
    }
}
