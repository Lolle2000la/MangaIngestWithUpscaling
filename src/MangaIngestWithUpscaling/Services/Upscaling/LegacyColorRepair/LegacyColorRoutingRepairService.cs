using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.RepairServices;
using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling.LegacyColorRepair;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MangaIngestWithUpscaling.Services.Upscaling.LegacyColorRepair;

/// <summary>
///     Runs the one-time legacy colour-routing repair orchestration for one chapter: re-checks
///     the database, claims the chapter, analyses the source/upscaled pair with the shared
///     analyzer, persists the per-page verdicts, and — when suspect pages were inferred —
///     enqueues the forced <see cref="RepairUpscaleTask" /> that re-runs them with the inferred
///     settings. Everything is idempotent through the chapter's repair state: completed,
///     actively claimed, backoff-failed and already-queued chapters are left alone, and a
///     crash between analysis and queueing is reconciled from the persisted rows.
/// </summary>
public interface ILegacyColorRoutingRepairService
{
    /// <summary>
    ///     Runs the orchestration for one chapter. Non-fatal failures (corrupt archives,
    ///     pairing failures, enqueue failures) are recorded in the chapter's repair state and
    ///     swallowed; cancellation propagates after the claim is released.
    /// </summary>
    Task RunAsync(int chapterId, CancellationToken cancellationToken);
}

/// <inheritdoc cref="ILegacyColorRoutingRepairService" />
public sealed class LegacyColorRoutingRepairService(
    ApplicationDbContext dbContext,
    LegacyColorRepairStateService stateService,
    LegacyColorRepairAnalyzer analyzer,
    IUpscaler upscaler,
    IOptions<UpscalerConfig> upscalerConfig,
    ITaskQueue taskQueue,
    ILogger<LegacyColorRoutingRepairService> logger
) : ILegacyColorRoutingRepairService
{
    /// <inheritdoc />
    public async Task RunAsync(int chapterId, CancellationToken cancellationToken)
    {
        Chapter? chapter = await dbContext
            .Chapters.AsNoTracking()
            .Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .Include(c => c.UpscalerProfile)
            .FirstOrDefaultAsync(c => c.Id == chapterId, cancellationToken);
        if (chapter is null || !chapter.IsUpscaled || chapter.Manga?.Library is null)
        {
            return;
        }

        string? sourcePath = chapter.NotUpscaledFullPath;
        string? upscaledPath = chapter.UpscaledFullPath;
        if (string.IsNullOrWhiteSpace(sourcePath) || string.IsNullOrWhiteSpace(upscaledPath))
        {
            return;
        }

        // Re-check active tasks: an upscale, a repair or a merge that owns this chapter (or its
        // manga) must finish first. This very task is Processing in the queue, so routing tasks
        // are excluded — they are the reconciliation path, not a conflict.
        if (await HasConflictingTaskAsync(chapter, cancellationToken))
        {
            return;
        }

        string? fingerprint = LegacyColorRepairFingerprint.Compute(sourcePath, upscaledPath);
        if (fingerprint is null)
        {
            return;
        }

        ChapterLegacyColorRepairState? state = await dbContext
            .ChapterLegacyColorRepairStates.AsNoTracking()
            .FirstOrDefaultAsync(s => s.ChapterId == chapterId, cancellationToken);

        if (state is not null)
        {
            if (state.Status == ChapterLegacyColorRepairStatus.AnalysisComplete)
            {
                // Reconcile only against an analysis that still describes this archive: a state
                // recorded by a different algorithm version or against a different pair is stale
                // — discard it and re-analyse, never reconcile it into a repair.
                if (
                    state.AlgorithmVersion != LegacyColorRepairConstants.AlgorithmVersion
                    || !string.Equals(
                        state.ArchiveFingerprint,
                        fingerprint,
                        StringComparison.Ordinal
                    )
                )
                {
                    bool discarded = await stateService.DiscardStaleAnalysisAsync(
                        chapterId,
                        cancellationToken
                    );
                    if (!discarded)
                    {
                        // The state moved on underneath us (another reconciler claimed or
                        // replaced it): fail safe and let a later pass decide.
                        return;
                    }

                    logger.LogInformation(
                        "Chapter {ChapterId} ({FileName}) carried a stale AnalysisComplete state (algorithm version {StoredVersion}, fingerprint {StoredFingerprint}); it was discarded for a fresh analysis.",
                        chapterId,
                        chapter.FileName,
                        state.AlgorithmVersion,
                        state.ArchiveFingerprint
                    );
                    // The stale state is gone: fall through to the fresh claim below.
                }
                else
                {
                    // Two reconcilers can meet here: the claim is a single conditional update,
                    // so exactly one of them reconstructs and enqueues the repair.
                    string? reconciliationToken = await stateService.TryClaimReconciliationAsync(
                        chapterId,
                        fingerprint,
                        cancellationToken
                    );
                    if (reconciliationToken is null)
                    {
                        // Another reconciler won the claim and owns the enqueue.
                        return;
                    }

                    // The payload carries the stored analysis' fingerprint — equal to the freshly
                    // computed one by the check above, but taken from the stored state.
                    await ReconcileAnalysisCompleteAsync(
                        chapter,
                        state.ArchiveFingerprint ?? fingerprint,
                        reconciliationToken,
                        cancellationToken
                    );
                    return;
                }
            }
            else if (
                LegacyColorRepairStateService.IsExcludedFromFreshClaim(
                    state,
                    fingerprint,
                    DateTime.UtcNow
                )
            )
            {
                // A settled decision for this pair, another worker's live lease, or a failure
                // inside its backoff window: nothing to do here.
                return;
            }
        }

        string? claimToken = await stateService.TryClaimAsync(
            chapterId,
            fingerprint,
            cancellationToken
        );
        if (claimToken is null)
        {
            // Lost the race against another worker or the state settled underneath us.
            return;
        }

        LegacyColorRepairAnalysisResult analysis;
        try
        {
            analysis = await analyzer.AnalyzeAsync(
                sourcePath,
                upscaledPath,
                chapter.UpscalerProfile,
                cancellationToken
            );
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Release before propagating: a dead worker's claim would otherwise block the
            // chapter for the whole lease.
            await ReleaseClaimBestEffortAsync(chapterId, claimToken);
            throw;
        }
        catch (Exception ex)
        {
            // Corrupt archives, IO faults and decode failures are the chapter's failed state,
            // not a queue-level failure: the backoff decides when to retry, and the queue's
            // own retry policy must not fight it.
            bool consumed = await stateService.FailAttemptAsync(
                chapterId,
                claimToken,
                fingerprint,
                ex.Message,
                CancellationToken.None
            );
            if (!consumed)
            {
                await ReleaseClaimBestEffortAsync(chapterId, claimToken);
            }

            logger.LogWarning(
                ex,
                "Legacy colour-route analysis failed for chapter {ChapterId} ({FileName}); the attempt is recorded and the chapter will retry after the backoff.",
                chapterId,
                chapter.FileName
            );
            return;
        }

        // The archives may have changed while the analysis ran (a re-upscale, a replacement):
        // re-stat and drop the claim rather than persist verdicts for pages that no longer
        // exist.
        string? refreshedFingerprint = LegacyColorRepairFingerprint.Compute(
            sourcePath,
            upscaledPath
        );
        if (refreshedFingerprint != fingerprint)
        {
            await stateService.ReleaseClaimAsync(chapterId, claimToken, cancellationToken);
            logger.LogInformation(
                "Chapter {ChapterId} ({FileName}) changed during the legacy colour-route analysis; the claim was released and the chapter will be reconsidered.",
                chapterId,
                chapter.FileName
            );
            return;
        }

        if (analysis.AlreadyHasPageMetadata)
        {
            bool persisted = await stateService.CompleteAnalysisAsync(
                chapterId,
                claimToken,
                [],
                fingerprint,
                "already has per-page metadata",
                cancellationToken
            );
            if (!persisted)
            {
                logger.LogWarning(
                    "Lost the claim for chapter {ChapterId} while recording its per-page metadata.",
                    chapterId
                );
            }

            return;
        }

        if (analysis.PairingFailed)
        {
            bool persisted = await stateService.CompleteAnalysisAsync(
                chapterId,
                claimToken,
                [],
                fingerprint,
                $"pairing failed: {analysis.PairingFailureReason}",
                cancellationToken
            );
            if (!persisted)
            {
                logger.LogWarning(
                    "Lost the claim for chapter {ChapterId} while recording its pairing failure.",
                    chapterId
                );
            }

            return;
        }

        List<LegacyColorPageAnalysis> pages = [.. analysis.Pages];
        LegacyColorRepairSettings? chapterSettings = analysis.ChapterSettings;

        // The forced repair re-runs pages through the upscaler's preprocessing override. An
        // upscaler without it cannot reproduce the inferred geometry, so every inferred page
        // downgrades to unknown — never queued — instead of being repaired with wrong settings.
        if (pages.Any(p => p.Outcome == LegacyColorRepairPageOutcome.SuspectSettingsInferred))
        {
            if (upscaler is not IPreprocessingOverrideUpscaler)
            {
                logger.LogWarning(
                    "Chapter {ChapterId} ({FileName}) has inferred suspect pages but the upscaler does not support preprocessing overrides; downgrading them to unknown.",
                    chapterId,
                    chapter.FileName
                );
                pages =
                [
                    .. pages.Select(page =>
                        page.Outcome == LegacyColorRepairPageOutcome.SuspectSettingsInferred
                            ? page with
                            {
                                Outcome = LegacyColorRepairPageOutcome.SuspectSettingsUnknown,
                                Detail = "preprocessing override unsupported",
                            }
                            : page
                    ),
                ];
                chapterSettings = null;
            }
        }

        int inferredCount = pages.Count(p =>
            p.Outcome == LegacyColorRepairPageOutcome.SuspectSettingsInferred
        );

        List<ChapterLegacyColorRepairPage> pageRows =
        [
            .. pages.Select(page => BuildPageRow(chapterId, page)),
        ];

        if (inferredCount == 0)
        {
            string summary = pages.All(p => p.Outcome == LegacyColorRepairPageOutcome.Clean)
                ? $"analysed {pages.Count} page(s); all clean"
                : $"analysed {pages.Count} page(s); no settings could be inferred";
            bool persisted = await stateService.CompleteAnalysisAsync(
                chapterId,
                claimToken,
                pageRows,
                fingerprint,
                summary,
                cancellationToken
            );
            if (!persisted)
            {
                logger.LogWarning(
                    "Lost the claim for chapter {ChapterId} while completing its analysis.",
                    chapterId
                );
            }

            return;
        }

        // The inferred settings must survive the same validation the forced repair applies:
        // every page needs both entry names to be targeted, and the settings must be within
        // every range the repair pipeline enforces. Rejected settings downgrade the pages to
        // unknown (never queued) and finish the chapter terminally, so a corrupted inference
        // cannot loop through reconciliation forever.
        ForcedRepairSettings? forcedSettings = null;
        string? rejectionReason = null;
        if (
            chapterSettings is null
            || !TryBuildForcedPayload(
                chapterSettings,
                pages,
                fingerprint,
                out forcedSettings,
                out rejectionReason
            )
        )
        {
            string rejection = rejectionReason ?? "no chapter-level settings were derivable";
            logger.LogWarning(
                "Chapter {ChapterId} ({FileName}) inferred suspect pages but the settings were rejected: {Reason}",
                chapterId,
                chapter.FileName,
                rejection
            );
            pages =
            [
                .. pages.Select(page =>
                    page.Outcome == LegacyColorRepairPageOutcome.SuspectSettingsInferred
                        ? page with
                        {
                            Outcome = LegacyColorRepairPageOutcome.SuspectSettingsUnknown,
                            Detail = "settings rejected",
                        }
                        : page
                ),
            ];
            pageRows = [.. pages.Select(page => BuildPageRow(chapterId, page))];
            bool persisted = await stateService.CompleteAnalysisAsync(
                chapterId,
                claimToken,
                pageRows,
                fingerprint,
                $"inferred settings rejected: {rejection}",
                cancellationToken
            );
            if (!persisted)
            {
                logger.LogWarning(
                    "Lost the claim for chapter {ChapterId} while rejecting its inferred settings.",
                    chapterId
                );
            }

            return;
        }

        // Persist the analysis first: from here on the chapter is AnalysisComplete, and a crash
        // before the queueing step is reconciled from these rows.
        bool analysisPersisted = await stateService.PersistAnalysisAsync(
            chapterId,
            claimToken,
            pageRows,
            fingerprint,
            cancellationToken
        );
        if (!analysisPersisted)
        {
            logger.LogWarning(
                "Lost the claim for chapter {ChapterId} while persisting its analysis.",
                chapterId
            );
            return;
        }

        // An existing pending/in-flight repair for the chapter already carries these pages:
        // treat it as queued instead of enqueuing a duplicate.
        bool repairTaskActive = await PersistedTaskQueries
            .ForTaskTypeAndChapter<RepairUpscaleTask>(
                dbContext,
                chapterId,
                [PersistedTaskStatus.Pending, PersistedTaskStatus.Processing]
            )
            .AnyAsync(cancellationToken);
        if (repairTaskActive)
        {
            bool queued = await stateService.MarkQueuedAsync(
                chapterId,
                claimToken: null,
                cancellationToken
            );
            logger.LogInformation(
                "Chapter {ChapterId} ({FileName}) already has an active repair task; its inferred pages were marked queued without enqueueing a duplicate (queued={Queued}).",
                chapterId,
                chapter.FileName,
                queued
            );
            return;
        }

        var repairTask = new RepairUpscaleTask
        {
            ChapterId = chapter.Id,
            UpscalerProfileId = chapter.UpscalerProfileId ?? 0,
            FriendlyEntryName = chapter.FileName,
            ForcedPages =
            [
                .. pages
                    .Where(p => p.Outcome == LegacyColorRepairPageOutcome.SuspectSettingsInferred)
                    .Select(p => new ForcedRepairPage
                    {
                        SourceEntryName = p.SourceEntryName,
                        OutputEntryName = p.OutputEntryName,
                    }),
            ],
            ForcedSettings = forcedSettings,
        };

        try
        {
            await taskQueue.EnqueueAsync(repairTask);
        }
        catch (Exception ex)
        {
            // Leave the state AnalysisComplete: the next reconciliation reconstructs the
            // settings from the persisted rows and retries the enqueue.
            logger.LogError(
                ex,
                "Could not enqueue the forced repair for chapter {ChapterId} ({FileName}); the analysis stays complete for a later reconciliation.",
                chapterId,
                chapter.FileName
            );
            return;
        }

        bool markQueued = await stateService.MarkQueuedAsync(
            chapterId,
            claimToken: null,
            cancellationToken
        );
        if (!markQueued)
        {
            logger.LogWarning(
                "Chapter {ChapterId} ({FileName}) was enqueued for forced repair but its state no longer allowed the queued transition (another reconciler won the race).",
                chapterId,
                chapter.FileName
            );
        }
    }

    /// <summary>
    ///     Reconciles an <see cref="ChapterLegacyColorRepairStatus.AnalysisComplete" /> state —
    ///     the crash-recovery path between a persisted analysis and the queueing of its forced
    ///     repair, under the reconciliation claim <paramref name="reconciliationToken" />. Pages
    ///     already Queued/Repaired/Failed mean the repair ran or was queued by an earlier pass:
    ///     the state completes. Inferred pages mean the queueing never happened: an active repair
    ///     task is adopted, otherwise the settings are reconstructed from the persisted rows and
    ///     the task is enqueued. A failed enqueue reverts the claim so a later pass retries.
    /// </summary>
    /// <param name="chapter">The chapter being reconciled.</param>
    /// <param name="storedFingerprint">
    ///     The <c>ArchiveFingerprint</c> stored with the reconciled analysis (not the freshly
    ///     computed pair fingerprint): the reconstructed repair payload must describe the
    ///     archive the analysis actually read.
    /// </param>
    /// <param name="reconciliationToken">
    ///     The claim token from <c>TryClaimReconciliationAsync</c>; every queued transition is
    ///     fenced on it.
    /// </param>
    /// <param name="cancellationToken">Propagates notification that operations should be canceled.</param>
    private async Task ReconcileAnalysisCompleteAsync(
        Chapter chapter,
        string storedFingerprint,
        string reconciliationToken,
        CancellationToken cancellationToken
    )
    {
        List<ChapterLegacyColorRepairPage> pageRows = await dbContext
            .ChapterLegacyColorRepairPages.AsNoTracking()
            .Where(p => p.ChapterId == chapter.Id)
            .OrderBy(p => p.PageIndex)
            .ToListAsync(cancellationToken);

        if (pageRows.Any(p => p.Outcome is LegacyColorRepairPageOutcome.SuspectSettingsInferred))
        {
            bool repairTaskActive = await PersistedTaskQueries
                .ForTaskTypeAndChapter<RepairUpscaleTask>(
                    dbContext,
                    chapter.Id,
                    [PersistedTaskStatus.Pending, PersistedTaskStatus.Processing]
                )
                .AnyAsync(cancellationToken);
            if (repairTaskActive)
            {
                bool queued = await stateService.MarkQueuedAsync(
                    chapter.Id,
                    reconciliationToken,
                    cancellationToken
                );
                logger.LogInformation(
                    "Reconciled chapter {ChapterId} ({FileName}): an active repair task already covers its inferred pages (queued={Queued}).",
                    chapter.Id,
                    chapter.FileName,
                    queued
                );
                return;
            }

            ForcedRepairSettings? reconstructed = ReconstructSettings(pageRows, storedFingerprint);
            List<ForcedRepairPage> forcedPages =
            [
                .. pageRows
                    .Where(p => p.Outcome == LegacyColorRepairPageOutcome.SuspectSettingsInferred)
                    .Select(p => new ForcedRepairPage
                    {
                        SourceEntryName = p.SourceEntryName ?? string.Empty,
                        OutputEntryName = p.OutputEntryName ?? string.Empty,
                    }),
            ];

            if (
                reconstructed is null
                || forcedPages.Any(p =>
                    string.IsNullOrWhiteSpace(p.SourceEntryName)
                    || string.IsNullOrWhiteSpace(p.OutputEntryName)
                )
            )
            {
                // The persisted rows cannot be rebuilt into a valid repair payload. Complete
                // the state so the chapter is not re-analysed forever; the pages stay as they
                // are and no task is enqueued.
                bool queued = await stateService.MarkQueuedAsync(
                    chapter.Id,
                    reconciliationToken,
                    cancellationToken
                );
                logger.LogWarning(
                    "Reconciled chapter {ChapterId} ({FileName}): its inferred pages could not be rebuilt into a valid repair payload; no task was enqueued (completed={Completed}).",
                    chapter.Id,
                    chapter.FileName,
                    queued
                );
                return;
            }

            var repairTask = new RepairUpscaleTask
            {
                ChapterId = chapter.Id,
                UpscalerProfileId = chapter.UpscalerProfileId ?? 0,
                FriendlyEntryName = chapter.FileName,
                ForcedPages = forcedPages,
                ForcedSettings = reconstructed,
            };

            try
            {
                await taskQueue.EnqueueAsync(repairTask);
            }
            catch (Exception ex)
            {
                // Hand the claim back: the state stays AnalysisComplete (under its own
                // fingerprint and version) so a later reconciliation pass retries the enqueue.
                // Best effort on a fresh token, like ReleaseClaimBestEffortAsync: the enqueue
                // failure may coincide with a cancelled caller token, and a revert riding on it
                // would throw too and leave the state Claimed until the lease expires.
                bool reverted = false;
                try
                {
                    reverted = await stateService.RevertReconciliationClaimAsync(
                        chapter.Id,
                        reconciliationToken,
                        CancellationToken.None
                    );
                }
                catch (Exception revertEx)
                {
                    logger.LogWarning(
                        revertEx,
                        "Could not revert the reconciliation claim for chapter {ChapterId} ({FileName}); the claim expires on its own.",
                        chapter.Id,
                        chapter.FileName
                    );
                }
                logger.LogError(
                    ex,
                    "Could not enqueue the reconstructed repair for chapter {ChapterId} ({FileName}); the reconciliation claim revert was attempted for a later pass (reverted={Reverted}).",
                    chapter.Id,
                    chapter.FileName,
                    reverted
                );
                return;
            }

            bool markQueued = await stateService.MarkQueuedAsync(
                chapter.Id,
                reconciliationToken,
                cancellationToken
            );
            logger.LogInformation(
                "Reconciled chapter {ChapterId} ({FileName}): enqueued the reconstructed forced repair for its inferred pages (queued={Queued}).",
                chapter.Id,
                chapter.FileName,
                markQueued
            );
            return;
        }

        if (
            pageRows.Any(p =>
                p.Outcome
                    is LegacyColorRepairPageOutcome.Queued
                        or LegacyColorRepairPageOutcome.Repaired
                        or LegacyColorRepairPageOutcome.Failed
            )
        )
        {
            bool completed = await stateService.MarkQueuedAsync(
                chapter.Id,
                reconciliationToken,
                cancellationToken
            );
            logger.LogInformation(
                "Reconciled chapter {ChapterId} ({FileName}): its pages already moved past inference; completed the state (completed={Completed}).",
                chapter.Id,
                chapter.FileName,
                completed
            );
            return;
        }

        // AnalysisComplete with no suspect pages at all is not a state the analysis writes
        // (it completes directly); treat it as settled anyway.
        bool settled = await stateService.MarkQueuedAsync(
            chapter.Id,
            reconciliationToken,
            cancellationToken
        );
        logger.LogInformation(
            "Reconciled chapter {ChapterId} ({FileName}): no suspect pages remained; completed the state (completed={Completed}).",
            chapter.Id,
            chapter.FileName,
            settled
        );
    }

    /// <summary>
    ///     Rebuilds the forced settings from the persisted inferred page rows. The rows carry
    ///     every setting the analysis ran with, the grayscale detection threshold included: the
    ///     snapshot must survive crash recovery, so reconciliation reproduces the analysis'
    ///     routing decisions rather than guessing. Only a row persisted without the snapshot
    ///     (an older algorithm version) falls back to the current configuration's value — the
    ///     same value any re-analysis would run with. The fingerprint is the one stored with the
    ///     reconciled analysis, not a freshly computed pair fingerprint: the payload must
    ///     describe the archive the analysis actually read.
    /// </summary>
    /// <param name="pageRows">The chapter's persisted page rows.</param>
    /// <param name="storedFingerprint">
    ///     The <c>ArchiveFingerprint</c> stored with the analysis being reconciled.
    /// </param>
    private ForcedRepairSettings? ReconstructSettings(
        IReadOnlyList<ChapterLegacyColorRepairPage> pageRows,
        string storedFingerprint
    )
    {
        ChapterLegacyColorRepairPage? sample = pageRows.FirstOrDefault(p =>
            p.Outcome == LegacyColorRepairPageOutcome.SuspectSettingsInferred
        );
        if (
            sample is null
            || sample.ScaleFactor is null
            || sample.CompressionFormat is null
            || sample.Quality is null
        )
        {
            return null;
        }

        return new ForcedRepairSettings
        {
            ScaleFactor = sample.ScaleFactor.Value,
            CompressionFormat = sample.CompressionFormat.Value,
            Quality = sample.Quality.Value,
            MaxDimension = sample.MaxDimension,
            EnableSmartDownscale = sample.EnableSmartDownscale ?? false,
            SmartDownscaleThreshold = sample.SmartDownscaleThreshold,
            SmartDownscaleFactor = sample.SmartDownscaleFactor,
            GrayscaleDetectionThreshold = sample.GrayscaleDetectionThreshold
                ?? upscalerConfig.Value.GrayscaleDetectionThreshold,
            QualityProvenance = sample.QualityProvenance,
            ArchiveFingerprint = storedFingerprint,
        };
    }

    /// <summary>
    ///     Builds the forced repair payload from the chapter-level analysis settings, validating
    ///     the page entry names and the settings themselves. Returns false with the rejection
    ///     reason when either fails.
    /// </summary>
    private static bool TryBuildForcedPayload(
        LegacyColorRepairSettings chapterSettings,
        IReadOnlyList<LegacyColorPageAnalysis> pages,
        string fingerprint,
        out ForcedRepairSettings? forcedSettings,
        out string? rejectionReason
    )
    {
        forcedSettings = null;
        rejectionReason = null;

        List<LegacyColorPageAnalysis> inferred =
        [
            .. pages.Where(p => p.Outcome == LegacyColorRepairPageOutcome.SuspectSettingsInferred),
        ];
        if (inferred.Count == 0)
        {
            rejectionReason = "no inferred pages";
            return false;
        }

        if (
            inferred.Any(p =>
                string.IsNullOrWhiteSpace(p.SourceEntryName)
                || string.IsNullOrWhiteSpace(p.OutputEntryName)
            )
        )
        {
            rejectionReason = "an inferred page is missing an archive entry name";
            return false;
        }

        ForcedRepairSettings settings = ForcedRepairSettings.FromLegacy(
            chapterSettings,
            fingerprint
        );
        if (!settings.TryValidate(out rejectionReason))
        {
            forcedSettings = null;
            return false;
        }

        forcedSettings = settings;
        return true;
    }

    private static ChapterLegacyColorRepairPage BuildPageRow(
        int chapterId,
        LegacyColorPageAnalysis page
    ) =>
        new()
        {
            ChapterId = chapterId,
            PageIndex = page.PageIndex,
            SourceEntryName = page.SourceEntryName,
            OutputEntryName = page.OutputEntryName,
            Outcome = page.Outcome,
            SourceIsGrayscale = page.SourceIsGrayscale,
            SourceGrayscaleScore = page.SourceGrayscaleScore,
            OutputIsGrayscale = page.OutputIsGrayscale,
            OutputGrayscaleScore = page.OutputGrayscaleScore,
            ScaleFactor = page.InferredSettings?.ScaleFactor,
            MaxDimension = page.InferredSettings?.MaxDimension,
            EnableSmartDownscale = page.InferredSettings?.EnableSmartDownscale,
            SmartDownscaleThreshold = page.InferredSettings?.SmartDownscaleThreshold,
            SmartDownscaleFactor = page.InferredSettings?.SmartDownscaleFactor,
            GrayscaleDetectionThreshold = page.InferredSettings?.GrayscaleDetectionThreshold,
            CompressionFormat = page.InferredSettings?.CompressionFormat,
            Quality = page.InferredSettings?.Quality,
            QualityProvenance = page.InferredSettings?.QualityProvenance
                ?? LegacyColorRepairQualityProvenance.Unknown,
            UpdatedAtUtc = DateTime.UtcNow,
        };

    /// <summary>
    ///     True while another active task owns this chapter or its manga: any chapter-scoped
    ///     task for the chapter except routing tasks (this orchestration's own type, which the
    ///     queue runs one per chapter), or a merge moving the chapter's manga.
    /// </summary>
    private async Task<bool> HasConflictingTaskAsync(
        Chapter chapter,
        CancellationToken cancellationToken
    )
    {
        List<PersistedTask> activeTasks = await dbContext
            .PersistedTasks.AsNoTracking()
            .Where(t =>
                t.Status == PersistedTaskStatus.Pending
                || t.Status == PersistedTaskStatus.Processing
            )
            .ToListAsync(cancellationToken);

        foreach (PersistedTask task in activeTasks)
        {
            switch (task.Data)
            {
                case IChapterTask chapterTask
                    when chapterTask.ChapterId == chapter.Id
                        && task.Data is not LegacyColorRoutingRepairTask:
                    return true;
                case MergeMangaTask mergeTask:
                    if (
                        mergeTask.IntoMangaId == chapter.MangaId
                        || mergeTask.ToMerge.Contains(chapter.MangaId)
                    )
                    {
                        return true;
                    }

                    break;
                default:
                    break;
            }
        }

        return false;
    }

    /// <summary>
    ///     Releases a claim after cancellation, best effort: the cancellation token is already
    ///     cancelled, so the bookkeeping write runs on a fresh token and its failure must not
    ///     mask the cancellation.
    /// </summary>
    private async Task ReleaseClaimBestEffortAsync(int chapterId, string claimToken)
    {
        try
        {
            await stateService.ReleaseClaimAsync(chapterId, claimToken, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Could not release the legacy colour-route claim for chapter {ChapterId}; the claim expires on its own.",
                chapterId
            );
        }
    }
}
