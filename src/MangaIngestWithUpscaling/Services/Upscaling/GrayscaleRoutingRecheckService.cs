using System.IO.Compression;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.Analysis;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling.Spool;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace MangaIngestWithUpscaling.Services.Upscaling;

/// <summary>
/// Outcome of trying to acquire the single per-chapter recheck claim row.
/// </summary>
internal enum GrayscaleRoutingRecheckClaimStatus
{
    /// <summary>
    /// The claim row was written (or a stale claim taken over) for the current key; the caller
    /// owns the chapter and must complete or release the claim.
    /// </summary>
    Claimed,

    /// <summary>
    /// Another scan holds a fresh claim for the current key; skip without touching the row.
    /// </summary>
    AlreadyClaimed,

    /// <summary>
    /// A terminal stamp for the current key already exists; skip without touching the row.
    /// </summary>
    AlreadyStamped,

    /// <summary>
    /// The atomic claim/replace lost a race with a concurrent writer; skip without touching the
    /// row. The chapter is revisited on a later scan.
    /// </summary>
    LostRace,
}

/// <summary>
/// Result of <see cref="GrayscaleRoutingRecheckService.TryClaimAsync" />: the claim status plus,
/// when the claim was acquired, the claim token (the <c>CheckedAt</c> value written with it).
/// </summary>
internal sealed record GrayscaleRoutingRecheckClaimResult(
    GrayscaleRoutingRecheckClaimStatus Status,
    DateTime? ClaimedAt
);

/// <summary>
/// Why a chapter recheck stopped without scheduling a repair. Used only for the run summary log.
/// </summary>
internal enum ChapterRecheckDisposition
{
    /// <summary>The scan found no misrouted page and stamped the chapter clean.</summary>
    Clean,

    /// <summary>A selective repair was enqueued and the chapter stamped.</summary>
    RepairScheduled,

    /// <summary>Misrouted pages were found but no usable profile exists; stamped skipped.</summary>
    SkippedNoProfile,

    /// <summary>
    /// The chapter was left without a stamp: missing/aliased files, an active chapter-scoped
    /// task, differing or ambiguous page sets, or files/rows changed mid-scan.
    /// </summary>
    Deferred,

    /// <summary>
    /// The chapter was left without a stamp because a page could not be read or classified
    /// (corrupt archive, unreadable header, decode failure).
    /// </summary>
    Unreadable,

    /// <summary>Another owner holds the chapter: a fresh claim, a terminal stamp, or a lost race.</summary>
    AlreadyOwned,
}

/// <summary>
/// Rechecks already-upscaled chapters for pages the grayscale/colour detector routed to the wrong
/// model, and schedules a selective <see cref="RepairUpscaleTask" /> for the affected pages. The
/// service never mutates an archive, extracts a page, or clears <c>Chapter.IsUpscaled</c>: it only
/// reads pages, classifies them, and writes its own per-chapter stamp rows.
/// </summary>
/// <remarks>
/// Concurrency is coordinated through one stamp row per chapter (<see cref="ChapterId" /> is the
/// primary key). A scan claims the row with <see cref="GrayscaleRoutingRecheckOutcome.Claimed" />
/// plus a token (the <c>CheckedAt</c> value); every later write matches the token as well, so a
/// stale claim takeover or a check-key replacement cannot be overwritten by the previous owner.
/// A claim older than <see cref="ClaimStaleAfter" /> is treated as dead and taken over.
/// </remarks>
[RegisterScoped]
public class GrayscaleRoutingRecheckService(
    ApplicationDbContext dbContext,
    ITaskQueue taskQueue,
    IOptions<UpscalerConfig> upscalerConfig,
    ILogger<GrayscaleRoutingRecheckService> logger
) : IGrayscaleRoutingRecheckService
{
    /// <summary>
    /// How long a <see cref="GrayscaleRoutingRecheckOutcome.Claimed" /> row may stay untouched
    /// before another scan may assume the owner died and take the claim over.
    /// </summary>
    internal static readonly TimeSpan ClaimStaleAfter = TimeSpan.FromMinutes(15);

    /// <summary>
    /// Chapter ids are handed to <see cref="PersistedTaskQueries.ForTaskTypesAndChapters" /> in
    /// batches so the active-task precomputation stays a handful of queries regardless of library
    /// size (and stays inside the parameter limits of both providers).
    /// </summary>
    private const int ActiveTaskBatchSize = 500;

    /// <summary>
    /// SQLITE_CONSTRAINT: SQLite reports every constraint failure (unique, primary key, ...) with
    /// this primary result code; the claim row's ChapterId primary key makes a PK collision the
    /// expected race shape, so the extended subcode is deliberately not checked.
    /// </summary>
    private const int SqliteConstraintErrorCode = 19;

    /// <summary>
    /// Test seam: invoked once per chapter after the page analysis and before the verify/stamp/
    /// enqueue step. Tests use it to mutate the on-disk files or the chapter row mid-scan.
    /// </summary>
    internal Func<int, CancellationToken, Task>? AfterAnalysisForTests { get; set; }

    /// <summary>
    /// Test seam: invoked just before the <c>SaveChangesAsync</c> that inserts a brand-new claim
    /// row. Tests use it to make a competing context insert the same row first, exercising the
    /// unique-key race path.
    /// </summary>
    internal Func<int, Task>? BeforeClaimInsertForTests { get; set; }

    /// <inheritdoc />
    public string GetCurrentCheckKey()
    {
        double threshold = upscalerConfig.Value.GrayscaleDetectionThreshold;

        // The startup validator (UpscalerConfigValidator) rejects non-finite thresholds, so this
        // is a defensive guard: a non-finite value would produce an unmatchable check key and a
        // meaningless classification, so fail loudly instead of stamping with a broken key.
        if (!double.IsFinite(threshold))
        {
            throw new InvalidOperationException(
                $"Upscaler:GrayscaleDetectionThreshold must be a finite number, got {threshold}."
            );
        }

        return GrayscaleRoutingRecheckKey.Build(threshold);
    }

    /// <inheritdoc />
    public async Task<bool> HasUncheckedChaptersAsync(
        int libraryId,
        CancellationToken cancellationToken = default
    )
    {
        string checkKey = GetCurrentCheckKey();
        DateTime staleBefore = DateTime.UtcNow.Add(-ClaimStaleAfter);

        // An upscaled chapter counts as unchecked when it has no stamp row for the current key
        // that is either terminal (anything other than an in-progress claim) or a fresh claim.
        // A stale claim, an old-key stamp, or no stamp at all all count as unchecked.
        return await UncheckedUpscaledChaptersQuery(libraryId, checkKey, staleBefore)
            .AnyAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task RecheckLibraryAsync(
        Library library,
        IProgress<GrayscaleRoutingRecheckProgress>? progress = null,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(library);

        string checkKey = GetCurrentCheckKey();
        DateTime staleBefore = DateTime.UtcNow.Add(-ClaimStaleAfter);

        List<int> candidateIds = await UncheckedUpscaledChaptersQuery(
                library.Id,
                checkKey,
                staleBefore
            )
            .OrderBy(c => c.Id)
            .Select(c => c.Id)
            .ToListAsync(cancellationToken);

        int total = candidateIds.Count;
        progress?.Report(new GrayscaleRoutingRecheckProgress(0, total));

        // Precompute which candidates already have an active chapter-scoped task, in batches, so
        // the per-chapter loop does not re-query the task table for every candidate.
        HashSet<int> activeChapterIds = await GetActiveChapterIdsAsync(
            candidateIds,
            cancellationToken
        );

        int activeSkipped = 0;
        int clean = 0;
        int repairScheduled = 0;
        int skippedNoProfile = 0;
        int deferred = 0;
        int unreadable = 0;
        int alreadyOwned = 0;
        int failed = 0;
        int processed = 0;

        foreach (int chapterId in candidateIds)
        {
            try
            {
                if (activeChapterIds.Contains(chapterId))
                {
                    // Skipped without claiming or stamping: the chapter is revisited once the
                    // in-flight work finishes.
                    activeSkipped++;
                    logger.LogDebug(
                        "Chapter {ChapterId}: skipped; an active chapter-scoped task is pending or in flight.",
                        chapterId
                    );
                    continue;
                }

                ChapterRecheckDisposition disposition = await ProcessChapterAsync(
                    chapterId,
                    checkKey,
                    cancellationToken
                );
                switch (disposition)
                {
                    case ChapterRecheckDisposition.Clean:
                        clean++;
                        break;
                    case ChapterRecheckDisposition.RepairScheduled:
                        repairScheduled++;
                        break;
                    case ChapterRecheckDisposition.SkippedNoProfile:
                        skippedNoProfile++;
                        break;
                    case ChapterRecheckDisposition.Deferred:
                        deferred++;
                        break;
                    case ChapterRecheckDisposition.Unreadable:
                        unreadable++;
                        break;
                    case ChapterRecheckDisposition.AlreadyOwned:
                        alreadyOwned++;
                        break;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // The claim (if any) was already released by ProcessChapterAsync's finally.
                throw;
            }
            catch (Exception ex)
            {
                // A single chapter failing must not abort the library-wide recheck. The claim,
                // if one was held, was released by ProcessChapterAsync's finally.
                failed++;
                logger.LogError(
                    ex,
                    "Chapter {ChapterId}: grayscale routing recheck failed; continuing with the next chapter.",
                    chapterId
                );
            }
            finally
            {
                processed++;
                progress?.Report(new GrayscaleRoutingRecheckProgress(processed, total));
            }
        }

        logger.LogInformation(
            "Grayscale routing recheck finished for library {LibraryId}: {Total} candidate(s); "
                + "{Clean} clean, {RepairScheduled} repair scheduled, {SkippedNoProfile} skipped (no profile), "
                + "{ActiveSkipped} skipped (active task), {Deferred} deferred, {Unreadable} unreadable, "
                + "{AlreadyOwned} already owned, {Failed} failed.",
            library.Id,
            total,
            clean,
            repairScheduled,
            skippedNoProfile,
            activeSkipped,
            deferred,
            unreadable,
            alreadyOwned,
            failed
        );
    }

    /// <summary>
    /// Upscaled chapters of the library that lack a stamp row for <paramref name="checkKey" />
    /// which is either terminal or a fresh (non-stale) claim. Shared by the unchecked probe and
    /// the candidate discovery so the two can never drift.
    /// </summary>
    private IQueryable<Chapter> UncheckedUpscaledChaptersQuery(
        int libraryId,
        string checkKey,
        DateTime staleBefore
    ) =>
        dbContext
            .Chapters.AsNoTracking()
            .Where(c => c.Manga.LibraryId == libraryId && c.IsUpscaled)
            .Where(c =>
                !dbContext.ChapterGrayscaleRoutingRechecks.Any(r =>
                    r.ChapterId == c.Id
                    && r.CheckKey == checkKey
                    && (
                        r.Outcome != GrayscaleRoutingRecheckOutcome.Claimed
                        || (
                            r.Outcome == GrayscaleRoutingRecheckOutcome.Claimed
                            && r.CheckedAt > staleBefore
                        )
                    )
                )
            );

    /// <summary>
    /// The subset of <paramref name="candidateIds" /> that already has a pending or in-flight
    /// chapter-scoped task, resolved in batches to keep the query count bounded.
    /// </summary>
    private async Task<HashSet<int>> GetActiveChapterIdsAsync(
        List<int> candidateIds,
        CancellationToken cancellationToken
    )
    {
        var activeChapterIds = new HashSet<int>();
        for (int start = 0; start < candidateIds.Count; start += ActiveTaskBatchSize)
        {
            List<int> batch = candidateIds.GetRange(
                start,
                Math.Min(ActiveTaskBatchSize, candidateIds.Count - start)
            );

            List<PersistedTask> activeTasks = await PersistedTaskQueries
                .ForTaskTypesAndChapters(
                    dbContext,
                    batch,
                    TaskClassifier.ChapterScopedTaskTypeNames,
                    [PersistedTaskStatus.Pending, PersistedTaskStatus.Processing]
                )
                .ToListAsync(cancellationToken);

            foreach (PersistedTask task in activeTasks)
            {
                int? chapterId = TaskClassifier.GetChapterId(task.Data);
                if (chapterId is not null)
                {
                    activeChapterIds.Add(chapterId.Value);
                }
            }
        }

        return activeChapterIds;
    }

    /// <summary>
    /// True when a chapter-scoped task (upscale family or apply-splits) for the chapter is
    /// pending or in flight. Used to re-check right after claiming and before enqueuing a repair.
    /// </summary>
    private Task<bool> HasActiveChapterTaskAsync(
        int chapterId,
        CancellationToken cancellationToken
    ) =>
        PersistedTaskQueries
            .ForTaskTypesAndChapters(
                dbContext,
                [chapterId],
                TaskClassifier.ChapterScopedTaskTypeNames,
                [PersistedTaskStatus.Pending, PersistedTaskStatus.Processing]
            )
            .AnyAsync(cancellationToken);

    /// <summary>
    /// Fresh, untracked chapter load with every navigation the recheck reads: the chapter's own
    /// profile, the manga's profile preference, and the library's default profile.
    /// </summary>
    private Task<Chapter?> LoadChapterAsync(int chapterId, CancellationToken cancellationToken) =>
        dbContext
            .Chapters.AsNoTracking()
            .Include(c => c.UpscalerProfile)
            .Include(c => c.Manga.UpscalerProfilePreference)
            .Include(c => c.Manga.Library.UpscalerProfile)
            .FirstOrDefaultAsync(c => c.Id == chapterId, cancellationToken);

    /// <summary>
    /// Rechecks one chapter: safety gates, claim, page analysis, verify, then stamp or schedule a
    /// selective repair. Every exit after the claim either completes the terminal stamp or releases
    /// the exact claim token in the <c>finally</c>, so a chapter is never left with a dangling
    /// <see cref="GrayscaleRoutingRecheckOutcome.Claimed" /> row (except a genuine DB release
    /// failure, which the stale-claim takeover recovers on a later scan).
    /// </summary>
    private async Task<ChapterRecheckDisposition> ProcessChapterAsync(
        int chapterId,
        string checkKey,
        CancellationToken cancellationToken
    )
    {
        Chapter? chapter = await LoadChapterAsync(chapterId, cancellationToken);
        if (chapter is null)
        {
            logger.LogDebug(
                "Chapter {ChapterId}: chapter row vanished; nothing to recheck.",
                chapterId
            );
            return ChapterRecheckDisposition.Deferred;
        }

        if (!chapter.IsUpscaled)
        {
            logger.LogDebug(
                "Chapter {ChapterId}: no longer upscaled; nothing to recheck.",
                chapterId
            );
            return ChapterRecheckDisposition.Deferred;
        }

        string? sourcePath = chapter.NotUpscaledFullPath;
        string? upscaledPath = chapter.UpscaledFullPath;
        if (string.IsNullOrWhiteSpace(sourcePath) || string.IsNullOrWhiteSpace(upscaledPath))
        {
            logger.LogDebug(
                "Chapter {ChapterId}: the library roots do not resolve to both file paths; nothing stamped.",
                chapterId
            );
            return ChapterRecheckDisposition.Deferred;
        }

        // Both archives must exist: a missing file means the chapter is mid-repair or mid-move,
        // not misrouted, so it is left for the normal repair path without a stamp.
        if (!File.Exists(sourcePath) || !File.Exists(upscaledPath))
        {
            logger.LogDebug(
                "Chapter {ChapterId}: source or upscaled file is missing; nothing stamped.",
                chapterId
            );
            return ChapterRecheckDisposition.Deferred;
        }

        // Fail closed on aliased or unverifiable roots: a symlink/bind mount or equal roots could
        // make the "original" appear upscaled, in which case the scan would compare a file with
        // itself and draw meaningless conclusions. This service never mutates archives, but the
        // same guard keeps it from stamping a chapter whose paths are not proven distinct.
        ArchiveDecision rootDecision = await ArchiveFileSafety.EvaluateLibraryRootAliasesAsync(
            chapter.Manga.Library.NotUpscaledLibraryPath,
            chapter.Manga.Library.UpscaledLibraryPath,
            logger,
            cancellationToken
        );
        if (rootDecision.Action != ArchiveMutationDecision.Proceed)
        {
            logger.LogDebug(
                "Chapter {ChapterId}: library root safety check did not proceed ({Reason}); nothing stamped.",
                chapterId,
                rootDecision.Reason
            );
            return ChapterRecheckDisposition.Deferred;
        }

        if (
            ArchiveFileSafety.ClassifyPathIdentity(sourcePath, upscaledPath)
            != PathIdentity.Different
        )
        {
            logger.LogDebug(
                "Chapter {ChapterId}: source and upscaled paths are not proven distinct; nothing stamped.",
                chapterId
            );
            return ChapterRecheckDisposition.Deferred;
        }

        // Signatures let the verify step detect a file changed while the scan ran.
        ChapterFileSignature? sourceBeforeOpt = ChapterFileSignature.TryCapture(sourcePath);
        ChapterFileSignature? upscaledBeforeOpt = ChapterFileSignature.TryCapture(upscaledPath);
        if (sourceBeforeOpt is null || upscaledBeforeOpt is null)
        {
            logger.LogDebug(
                "Chapter {ChapterId}: file signatures could not be captured; nothing stamped.",
                chapterId
            );
            return ChapterRecheckDisposition.Deferred;
        }

        // Non-null from here on: the verify step compares against these captured signatures.
        ChapterFileSignature sourceBefore = sourceBeforeOpt.Value;
        ChapterFileSignature upscaledBefore = upscaledBeforeOpt.Value;

        ChapterFieldSnapshot snapshot = new(
            chapter.IsUpscaled,
            chapter.MangaId,
            chapter.RelativePath,
            chapter.UpscalerProfileId,
            chapter.ModifiedAt
        );

        GrayscaleRoutingRecheckClaimResult claim = await TryClaimAsync(
            chapterId,
            checkKey,
            cancellationToken
        );
        if (claim.Status != GrayscaleRoutingRecheckClaimStatus.Claimed || claim.ClaimedAt is null)
        {
            // Another owner holds a fresh claim or a terminal stamp, or the atomic claim lost a
            // race. Leave the existing row untouched; the chapter is revisited on a later scan.
            logger.LogDebug(
                "Chapter {ChapterId}: recheck claim not acquired ({Status}); the existing stamp is left untouched.",
                chapterId,
                claim.Status
            );
            return ChapterRecheckDisposition.AlreadyOwned;
        }

        // The live claim token. The forced-repair heartbeat (ScheduleForcedRepairAsync) may renew
        // it in place; every release/complete below must use the current token, so an exception
        // after the renewal still releases the row the heartbeat wrote.
        ClaimToken token = new(claim.ClaimedAt.Value);
        bool settled = false;

        try
        {
            // Re-check right after claiming: work may have been enqueued between the batch
            // precomputation and this chapter's turn.
            if (await HasActiveChapterTaskAsync(chapterId, cancellationToken))
            {
                logger.LogDebug(
                    "Chapter {ChapterId}: an active chapter-scoped task appeared before the scan; claim released, nothing stamped.",
                    chapterId
                );
                await ReleaseClaimAsync(chapterId, checkKey, token.Value, CancellationToken.None);
                settled = true;
                return ChapterRecheckDisposition.Deferred;
            }

            double threshold = upscalerConfig.Value.GrayscaleDetectionThreshold;

            PageAnalysis analysis;
            try
            {
                analysis = await AnalyzePagesAsync(
                    chapterId,
                    sourcePath,
                    upscaledPath,
                    threshold,
                    cancellationToken
                );
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Corrupt archive, unreadable page bytes, or a decode failure: the page set could
                // not be classified. Never treat that as clean; leave it to the normal repair path.
                logger.LogWarning(
                    ex,
                    "Chapter {ChapterId}: page analysis failed; claim released, nothing stamped.",
                    chapterId
                );
                await ReleaseClaimAsync(chapterId, checkKey, token.Value, CancellationToken.None);
                settled = true;
                return ChapterRecheckDisposition.Unreadable;
            }

            switch (analysis.Outcome)
            {
                case PageAnalysisOutcome.PageSetsDiffer:
                    logger.LogDebug(
                        "Chapter {ChapterId}: page sets differ; leaving to repair.",
                        chapterId
                    );
                    await ReleaseClaimAsync(
                        chapterId,
                        checkKey,
                        token.Value,
                        CancellationToken.None
                    );
                    settled = true;
                    return ChapterRecheckDisposition.Deferred;
                case PageAnalysisOutcome.AmbiguousDuplicateStem:
                    // A stem appearing twice cannot be targeted by a stem-based repair. Limitation:
                    // such chapters are revisited on every scan until the duplicate is resolved.
                    logger.LogWarning(
                        "Chapter {ChapterId}: a page stem appears more than once in an archive; stem-based repair cannot target it safely, so nothing is stamped.",
                        chapterId
                    );
                    await ReleaseClaimAsync(
                        chapterId,
                        checkKey,
                        token.Value,
                        CancellationToken.None
                    );
                    settled = true;
                    return ChapterRecheckDisposition.Deferred;
                case PageAnalysisOutcome.UnreadableHeader:
                    logger.LogWarning(
                        "Chapter {ChapterId}: an upscaled page header could not be read; claim released, nothing stamped.",
                        chapterId
                    );
                    await ReleaseClaimAsync(
                        chapterId,
                        checkKey,
                        token.Value,
                        CancellationToken.None
                    );
                    settled = true;
                    return ChapterRecheckDisposition.Unreadable;
            }

            List<string> forcedStems = analysis.ForcedStems;

            if (AfterAnalysisForTests is not null)
            {
                await AfterAnalysisForTests(chapterId, cancellationToken);
            }

            // Verify nothing changed while the scan ran before stamping or enqueuing: a repair
            // scheduled against stale facts would re-upscale the wrong content.
            if (
                !FilesUnchanged(sourcePath, upscaledPath, sourceBefore, upscaledBefore)
                || !await ChapterUnchangedAsync(
                    chapterId,
                    snapshot,
                    sourcePath,
                    upscaledPath,
                    cancellationToken
                )
            )
            {
                logger.LogInformation(
                    "Chapter {ChapterId}: the chapter or its files changed during the recheck; claim released, nothing stamped.",
                    chapterId
                );
                await ReleaseClaimAsync(chapterId, checkKey, token.Value, CancellationToken.None);
                settled = true;
                return ChapterRecheckDisposition.Deferred;
            }

            if (forcedStems.Count == 0)
            {
                bool completed = await CompleteClaimAsync(
                    chapterId,
                    checkKey,
                    token.Value,
                    GrayscaleRoutingRecheckOutcome.Clean,
                    null,
                    cancellationToken
                );
                settled = true;
                if (completed)
                {
                    logger.LogDebug(
                        "Chapter {ChapterId}: no misrouted pages; stamped clean.",
                        chapterId
                    );
                }
                else
                {
                    logger.LogDebug(
                        "Chapter {ChapterId}: claim superseded before the clean stamp landed; row untouched.",
                        chapterId
                    );
                }

                return ChapterRecheckDisposition.Clean;
            }

            ChapterRecheckDisposition forcedDisposition = await ScheduleForcedRepairAsync(
                chapterId,
                checkKey,
                token,
                forcedStems,
                snapshot,
                sourcePath,
                upscaledPath,
                sourceBefore,
                upscaledBefore,
                cancellationToken
            );
            // Every normal return of the helper settles the claim (complete or release); an
            // exception propagates to the catch/finally above, which releases the token.
            settled = true;
            return forcedDisposition;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Unexpected failure (DB, enqueue, verification): the finally below releases the
            // claim; the chapter is left unstamped and the library run continues.
            logger.LogError(
                ex,
                "Chapter {ChapterId}: unexpected recheck failure; claim released, nothing stamped.",
                chapterId
            );
            return ChapterRecheckDisposition.Unreadable;
        }
        finally
        {
            if (!settled)
            {
                // Cancellation or an unmarked exit: release the exact token so the chapter is not
                // left claimed. A failed release is logged by ReleaseClaimAsync; the stale-claim
                // takeover recovers the row on a later scan.
                await ReleaseClaimAsync(chapterId, checkKey, token.Value, CancellationToken.None);
            }
        }
    }

    /// <summary>
    /// The forced (non-empty) branch of the recheck: re-check for an active chapter task, reload
    /// the chapter and re-verify its row and files against the snapshot, resolve a usable
    /// profile, renew the claim as a heartbeat, re-verify the files, enqueue the selective repair,
    /// and stamp. On no usable profile it stamps only after that re-verification. Every normal
    /// return settles the claim; enqueue exceptions propagate so the caller's finally releases
    /// the token and the chapter is left unstamped.
    /// </summary>
    private async Task<ChapterRecheckDisposition> ScheduleForcedRepairAsync(
        int chapterId,
        string checkKey,
        ClaimToken token,
        List<string> forcedStems,
        ChapterFieldSnapshot snapshot,
        string sourcePath,
        string upscaledPath,
        ChapterFileSignature sourceBefore,
        ChapterFileSignature upscaledBefore,
        CancellationToken cancellationToken
    )
    {
        // Re-check before enqueuing: a task may have been enqueued while the pages were scanned.
        if (await HasActiveChapterTaskAsync(chapterId, cancellationToken))
        {
            logger.LogDebug(
                "Chapter {ChapterId}: an active chapter-scoped task appeared before the repair enqueue; claim released, nothing stamped.",
                chapterId
            );
            await ReleaseClaimAsync(chapterId, checkKey, token.Value, CancellationToken.None);
            return ChapterRecheckDisposition.Deferred;
        }

        // Reload the chapter so profile resolution sees current references. Do not use
        // EffectiveUpscalerProfile blindly: it returns a soft-deleted preference/profile, which
        // a repair must not use. Filter to profiles that are actually usable instead.
        Chapter? reloaded = await LoadChapterAsync(chapterId, cancellationToken);

        // Verify the reloaded row and the files before resolving the profile or stamping: a
        // SkippedNoProfile stamp or an enqueued repair built on changed facts would suppress or
        // re-run work against content the scan never analysed. A vanished row counts as changed.
        if (
            reloaded is null
            || !ChapterMatchesSnapshot(reloaded, snapshot, sourcePath, upscaledPath)
            || !FilesUnchanged(sourcePath, upscaledPath, sourceBefore, upscaledBefore)
        )
        {
            logger.LogInformation(
                "Chapter {ChapterId}: the chapter or its files changed before the repair scheduling; claim released, nothing stamped.",
                chapterId
            );
            await ReleaseClaimAsync(chapterId, checkKey, token.Value, CancellationToken.None);
            return ChapterRecheckDisposition.Deferred;
        }

        UpscalerProfile? profile = UsableProfile(reloaded.UpscalerProfile)
            ?? UsableProfile(reloaded.Manga?.UpscalerProfilePreference)
            ?? UsableProfile(reloaded.Manga?.Library?.UpscalerProfile);

        if (profile is null)
        {
            // Tradeoff: stamping skipped avoids repeating the expensive scan on every run while
            // the profile situation is unchanged. Adding a profile later does not re-arm the
            // chapter under the same check key — a threshold/algorithm change (new key) or manual
            // stamp deletion re-arms it.
            string message = TruncateMessage(
                "No usable upscaler profile is configured; a selective repair cannot be scheduled."
            );
            bool skippedStamped = await CompleteClaimAsync(
                chapterId,
                checkKey,
                token.Value,
                GrayscaleRoutingRecheckOutcome.SkippedNoProfile,
                message,
                cancellationToken
            );
            logger.LogWarning(
                "Chapter {ChapterId}: misrouted pages found but no usable upscaler profile; stamped skipped (claim superseded: {Superseded}).",
                chapterId,
                !skippedStamped
            );
            return ChapterRecheckDisposition.SkippedNoProfile;
        }

        // Heartbeat: renew the claim so a slow enqueue cannot let the claim go stale mid-flight.
        // The renewed token is written back into the shared holder: if the enqueue (or the stamp
        // below) throws, the caller's finally must release the token the heartbeat wrote.
        DateTime? renewed = await TryRenewClaimAsync(
            chapterId,
            checkKey,
            token.Value,
            cancellationToken
        );
        if (renewed is null)
        {
            // The claim was taken over or replaced; enqueuing now would race the new owner. The
            // claim is already gone, so there is nothing to release.
            logger.LogDebug(
                "Chapter {ChapterId}: claim lost before the repair enqueue; not enqueueing.",
                chapterId
            );
            return ChapterRecheckDisposition.Deferred;
        }

        token.Value = renewed.Value;

        // Re-verify the files immediately before the side effect: the check above ran before
        // profile resolution, and the renewal in between could have taken long enough for a file
        // to change. Verifying at both points keeps the enqueue from acting on stale facts.
        if (!FilesUnchanged(sourcePath, upscaledPath, sourceBefore, upscaledBefore))
        {
            logger.LogInformation(
                "Chapter {ChapterId}: the files changed after the claim renewal; claim released, nothing stamped.",
                chapterId
            );
            await ReleaseClaimAsync(chapterId, checkKey, token.Value, CancellationToken.None);
            return ChapterRecheckDisposition.Deferred;
        }

        // Ordinal order: the manifest and merge paths consume stems in a stable order.
        List<string> orderedStems = forcedStems
            .OrderBy(stem => stem, StringComparer.Ordinal)
            .ToList();

        // An enqueue failure (including cancellation) propagates: the caller's finally releases
        // the token and the chapter is left unstamped, so a later run retries the enqueue.
        // The (Chapter, profile) constructor only reads the ids; the task reloads the chapter
        // when it runs.
        await taskQueue.EnqueueAsync(
            new RepairUpscaleTask(reloaded, profile) { ReupscalePageStems = orderedStems }
        );

        string stampMessage = TruncateMessage(
            $"Scheduled re-upscale of {orderedStems.Count} page(s): {string.Join(", ", orderedStems)}"
        );
        bool completed = await CompleteClaimAsync(
            chapterId,
            checkKey,
            token.Value,
            GrayscaleRoutingRecheckOutcome.RepairScheduled,
            stampMessage,
            cancellationToken
        );
        if (!completed)
        {
            // The claim was lost after the enqueue. The repair itself is idempotent and the
            // active-task check prevents stacking, so the enqueued task simply stands.
            logger.LogWarning(
                "Chapter {ChapterId}: claim lost after the repair enqueue; the enqueued repair stands.",
                chapterId
            );
        }

        return ChapterRecheckDisposition.RepairScheduled;
    }

    /// <summary>
    /// The live claim token for one chapter scan, shared between the scan and the forced-repair
    /// enqueue so the heartbeat renewal is visible to the caller's finally-release even when the
    /// enqueue throws and the helper's normal return path is skipped.
    /// </summary>
    private sealed class ClaimToken
    {
        public ClaimToken(DateTime value) => Value = value;

        public DateTime Value { get; set; }
    }

    /// <summary>
    /// A profile usable for scheduling a repair: not null and not soft-deleted.
    /// </summary>
    private static UpscalerProfile? UsableProfile(UpscalerProfile? profile) =>
        profile is { Deleted: false } ? profile : null;

    /// <summary>
    /// True when both files still carry the signature captured before the scan started.
    /// </summary>
    private static bool FilesUnchanged(
        string sourcePath,
        string upscaledPath,
        ChapterFileSignature sourceBefore,
        ChapterFileSignature upscaledBefore
    )
    {
        ChapterFileSignature? sourceAfter = ChapterFileSignature.TryCapture(sourcePath);
        ChapterFileSignature? upscaledAfter = ChapterFileSignature.TryCapture(upscaledPath);
        return sourceAfter == sourceBefore && upscaledAfter == upscaledBefore;
    }

    /// <summary>
    /// True when the chapter row still carries the snapshot taken before the scan and its computed
    /// paths still resolve to the analysed files.
    /// </summary>
    private async Task<bool> ChapterUnchangedAsync(
        int chapterId,
        ChapterFieldSnapshot snapshot,
        string sourcePath,
        string upscaledPath,
        CancellationToken cancellationToken
    )
    {
        Chapter? reloaded = await LoadChapterAsync(chapterId, cancellationToken);
        return ChapterMatchesSnapshot(reloaded, snapshot, sourcePath, upscaledPath);
    }

    /// <summary>
    /// Pure comparison behind <see cref="ChapterUnchangedAsync" />: a vanished row never matches,
    /// and every scanned field plus both resolved paths must still equal the snapshot.
    /// </summary>
    private static bool ChapterMatchesSnapshot(
        Chapter? chapter,
        ChapterFieldSnapshot snapshot,
        string sourcePath,
        string upscaledPath
    ) =>
        chapter is not null
        && chapter.IsUpscaled == snapshot.IsUpscaled
        && chapter.MangaId == snapshot.MangaId
        && chapter.RelativePath == snapshot.RelativePath
        && chapter.UpscalerProfileId == snapshot.UpscalerProfileId
        && chapter.ModifiedAt == snapshot.ModifiedAt
        && string.Equals(chapter.NotUpscaledFullPath, sourcePath, StringComparison.Ordinal)
        && string.Equals(chapter.UpscaledFullPath, upscaledPath, StringComparison.Ordinal);

    /// <summary>
    /// The chapter fields the verify step compares against a mid-scan reload.
    /// </summary>
    private readonly record struct ChapterFieldSnapshot(
        bool IsUpscaled,
        int MangaId,
        string RelativePath,
        int? UpscalerProfileId,
        DateTime ModifiedAt
    );

    /// <summary>
    /// Truncates a stamp message to <see cref="ChapterGrayscaleRoutingRecheck.MaxMessageLength" />.
    /// </summary>
    private static string TruncateMessage(string message) =>
        message.Length <= ChapterGrayscaleRoutingRecheck.MaxMessageLength
            ? message
            : message[..ChapterGrayscaleRoutingRecheck.MaxMessageLength];

    /// <summary>
    /// Why the page analysis stopped before producing a forced-stem list.
    /// </summary>
    private enum PageAnalysisOutcome
    {
        /// <summary>Both archives were read and every shared page classified; <see cref="PageAnalysis.ForcedStems" /> holds the misrouted stems.</summary>
        Completed,

        /// <summary>The source and upscaled archives hold different page stems; left to the normal repair path.</summary>
        PageSetsDiffer,

        /// <summary>A page stem appears more than once in an archive, so a stem-based repair cannot target it safely.</summary>
        AmbiguousDuplicateStem,

        /// <summary>An upscaled page header could not be read; never treated as a fallback signal.</summary>
        UnreadableHeader,
    }

    /// <summary>The result of <see cref="AnalyzePagesAsync" />.</summary>
    private sealed record PageAnalysis(PageAnalysisOutcome Outcome, List<string> ForcedStems);

    /// <summary>
    /// Opens both archives, compares their page stems, and classifies every shared page with the
    /// fixed detector. A page is forced when the fixed classifier says grayscale but the upscaled
    /// output is colour (or the format hides mono/colour and the old detector disagreed). Archive,
    /// entry, and decode failures throw so the caller can release the claim and leave the chapter
    /// unstamped.
    /// </summary>
    private async Task<PageAnalysis> AnalyzePagesAsync(
        int chapterId,
        string sourcePath,
        string upscaledPath,
        double threshold,
        CancellationToken cancellationToken
    )
    {
        using ZipArchive sourceArchive = await ZipFile.OpenReadAsync(sourcePath, cancellationToken);
        using ZipArchive upscaledArchive = await ZipFile.OpenReadAsync(
            upscaledPath,
            cancellationToken
        );

        var sourcePages = new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);
        var upscaledPages = new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);
        bool duplicateSource = CollectPageEntries(sourceArchive.Entries, sourcePages);
        bool duplicateUpscaled = CollectPageEntries(upscaledArchive.Entries, upscaledPages);

        if (
            sourcePages.Count != upscaledPages.Count
            || !sourcePages.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(upscaledPages.Keys)
        )
        {
            return new PageAnalysis(PageAnalysisOutcome.PageSetsDiffer, []);
        }

        if (duplicateSource || duplicateUpscaled)
        {
            return new PageAnalysis(PageAnalysisOutcome.AmbiguousDuplicateStem, []);
        }

        var forcedStems = new List<string>();
        foreach (string stem in sourcePages.Keys.OrderBy(stem => stem, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();

            PageHeaderColorRepresentation representation =
                PageImageHeaderReader.ReadOutputColorRepresentationFromZipEntry(
                    upscaledPages[stem],
                    logger
                );

            if (representation == PageHeaderColorRepresentation.Mono)
            {
                // The upscaled page is provably mono: the routing was correct.
                continue;
            }

            if (representation == PageHeaderColorRepresentation.Unreadable)
            {
                // An unreadable header is not a fallback signal: never classify the page from it.
                return new PageAnalysis(PageAnalysisOutcome.UnreadableHeader, []);
            }

            // Color (a 3+ band PNG/JPEG output) or Indistinguishable (WebP/AVIF): classify the
            // source page with the fixed detector.
            byte[] sourceBytes = await ReadEntryBytesAsync(sourcePages[stem], cancellationToken);
            using NetVips.Image sourceImage = NetVips.Image.NewFromBuffer(sourceBytes);
            bool fixedGrayscale = OnnxUpscaleEngine.IsGrayscale(sourceImage, threshold);
            if (!fixedGrayscale)
            {
                // The source page is colour: a colour upscaled page is correctly routed.
                continue;
            }

            if (representation == PageHeaderColorRepresentation.Indistinguishable)
            {
                // WebP/AVIF headers cannot distinguish mono from colour, so the header alone
                // cannot say whether the page was misrouted. Fall back to comparing the old and
                // fixed classifications of the source page: a page both detectors call grayscale
                // was routed to the mono model and is fine; only a page the old detector called
                // colour — a regression the fixed detector now catches — was misrouted to the
                // colour model and must be forced.
                bool legacyGrayscale = IsLegacyGrayscale(sourceImage);
                if (legacyGrayscale)
                {
                    continue;
                }
            }

            // The fixed classifier says grayscale but the upscaled page is colour (or the format
            // hides it and the old classifier disagreed): the page was misrouted to the colour
            // model and must be re-upscaled.
            forcedStems.Add(stem);
        }

        return new PageAnalysis(PageAnalysisOutcome.Completed, forcedStems);
    }

    /// <summary>
    /// Collects the page entries of an archive into a stem-keyed dictionary (ordinal). Returns
    /// true when a stem appears more than once, which makes a stem-based repair ambiguous.
    /// </summary>
    private static bool CollectPageEntries(
        IEnumerable<ZipArchiveEntry> entries,
        Dictionary<string, ZipArchiveEntry> target
    )
    {
        bool duplicate = false;
        foreach (ZipArchiveEntry entry in entries)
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

            if (!target.TryAdd(stem, entry))
            {
                duplicate = true;
            }
        }

        return duplicate;
    }

    /// <summary>Reads a zip entry's full content into memory.</summary>
    private static async Task<byte[]> ReadEntryBytesAsync(
        ZipArchiveEntry entry,
        CancellationToken cancellationToken
    )
    {
        using Stream stream = entry.Open();
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, cancellationToken);
        return buffer.ToArray();
    }

    /// <summary>
    /// The pre-#608 grayscale heuristic, replicated exactly: 1-band/Bw/Grey16 is grayscale;
    /// otherwise the max channel difference decides (≤2 grayscale, &gt;25 colour) with a mean-
    /// divergence tiebreaker (≤0.5 grayscale) in between. It exists only for the WebP/AVIF
    /// fallback: comparing the old classification against the fixed one finds pages the routing
    /// regression misrouted to the colour model. Do not "improve" it — its exact behaviour is the
    /// baseline the fallback compares against.
    /// </summary>
    private static bool IsLegacyGrayscale(NetVips.Image image)
    {
        if (
            image.Bands == 1
            || image.Interpretation
                is NetVips.Enums.Interpretation.Bw
                    or NetVips.Enums.Interpretation.Grey16
        )
        {
            return true;
        }

        if (image.Bands >= 3)
        {
            using NetVips.Image r = image[0];
            using NetVips.Image g = image[1];
            using NetVips.Image b = image[2];
            using NetVips.Image diff1 = (r - g).Abs();
            using NetVips.Image diff2 = (g - b).Abs();
            double maxDiff = Math.Max(diff1.Max(), diff2.Max());
            if (maxDiff <= 2.0)
            {
                return true;
            }

            // In scanned manga or digital releases with JPEG compression, isolated chroma noise
            // or subtle paper tint can produce small max differences across isolated pixels even
            // though the entire page is grayscale. Check average channel divergence.
            if (maxDiff <= 25.0)
            {
                double meanDiff = Math.Max(diff1.Avg(), diff2.Avg());
                return meanDiff <= 0.5;
            }

            return false;
        }

        return false;
    }

    /// <summary>
    /// The current UTC time truncated to microseconds. PostgreSQL stores <c>timestamp with time
    /// zone</c> at microsecond precision, so an untruncated token would never compare equal to the
    /// value read back; truncating before writing makes the stored value exactly the token, on
    /// both providers (SQLite round-trips the full tick count).
    /// </summary>
    private static DateTime NowToken()
    {
        DateTime now = DateTime.UtcNow;
        return now.AddTicks(-(now.Ticks % 10));
    }

    /// <summary>
    /// Tries to acquire the single claim row for the chapter under <paramref name="checkKey" />.
    /// <list type="bullet">
    /// <item>No row: insert a fresh claim; on a unique-key race, detach the failed row and
    /// re-read once.</item>
    /// <item>Same key, terminal outcome: <see cref="GrayscaleRoutingRecheckClaimStatus.AlreadyStamped" />.</item>
    /// <item>Same key, fresh claim: <see cref="GrayscaleRoutingRecheckClaimStatus.AlreadyClaimed" />.</item>
    /// <item>Same key, stale claim: atomic takeover; the new owner gets a fresh token.</item>
    /// <item>Different key, fresh claim: <see cref="GrayscaleRoutingRecheckClaimStatus.AlreadyClaimed" />
    /// — a live scan under another configuration is left to finish, so two live scans under
    /// different keys never race to enqueue the same chapter. The terminal or stale row that
    /// results is replaced by a later scan.</item>
    /// <item>Different key, terminal stamp or stale claim: atomic replace, because a stamp from
    /// another strategy must not suppress the current scan.</item>
    /// </list>
    /// Every takeover/replace is a single conditional <c>ExecuteUpdate</c>, so an old scan owning
    /// the old key can neither complete, release, nor renew: their <c>WHERE</c> clauses also match
    /// the key and the token, all of which have changed.
    /// </summary>
    internal async Task<GrayscaleRoutingRecheckClaimResult> TryClaimAsync(
        int chapterId,
        string checkKey,
        CancellationToken cancellationToken
    )
    {
        // One re-read after a lost race; a second loss means another writer is consistently
        // ahead, and skipping is always safe (the chapter is revisited on a later scan).
        for (int attempt = 0; attempt < 2; attempt++)
        {
            DateTime staleBefore = DateTime.UtcNow.Add(-ClaimStaleAfter);

            ChapterGrayscaleRoutingRecheck? existing = await dbContext
                .ChapterGrayscaleRoutingRechecks.AsNoTracking()
                .FirstOrDefaultAsync(r => r.ChapterId == chapterId, cancellationToken);

            if (existing is null)
            {
                DateTime token = NowToken();
                var entity = new ChapterGrayscaleRoutingRecheck
                {
                    ChapterId = chapterId,
                    CheckKey = checkKey,
                    Outcome = GrayscaleRoutingRecheckOutcome.Claimed,
                    CheckedAt = token,
                };
                dbContext.ChapterGrayscaleRoutingRechecks.Add(entity);
                try
                {
                    if (BeforeClaimInsertForTests is not null)
                    {
                        await BeforeClaimInsertForTests(chapterId);
                    }

                    await dbContext.SaveChangesAsync(cancellationToken);
                    return new GrayscaleRoutingRecheckClaimResult(
                        GrayscaleRoutingRecheckClaimStatus.Claimed,
                        token
                    );
                }
                catch (DbUpdateException ex) when (IsClaimInsertUniqueViolation(ex))
                {
                    // A concurrent writer inserted the same chapter row first. Detach the failed
                    // row so the context is not left tracking a row that does not exist, then
                    // re-read and evaluate whatever landed.
                    dbContext.Entry(entity).State = EntityState.Detached;
                    if (attempt == 1)
                    {
                        logger.LogDebug(
                            ex,
                            "Chapter {ChapterId}: recheck claim insert raced twice; giving up.",
                            chapterId
                        );
                        return new GrayscaleRoutingRecheckClaimResult(
                            GrayscaleRoutingRecheckClaimStatus.LostRace,
                            null
                        );
                    }

                    logger.LogDebug(
                        ex,
                        "Chapter {ChapterId}: recheck claim insert raced; re-reading the stamp row.",
                        chapterId
                    );
                    continue;
                }
                catch (DbUpdateException)
                {
                    // Not a unique-key race: a real DB failure (connection, constraint on some
                    // other column, ...). It must not be swallowed as a race — propagate it so
                    // RecheckLibraryAsync's per-chapter handler logs it. Detach the row first so
                    // the scoped context does not keep retrying the insert for later chapters.
                    // No claim row exists, so nothing is stamped and no claim is left behind.
                    dbContext.Entry(entity).State = EntityState.Detached;
                    throw;
                }
            }

            if (!string.Equals(existing.CheckKey, checkKey, StringComparison.Ordinal))
            {
                // A fresh live claim under another key is someone else's in-flight scan: leave it
                // to finish instead of racing two live scans under different keys to enqueue. The
                // resulting terminal (or old-key) stamp is replaceable by a later scan.
                if (
                    existing.Outcome == GrayscaleRoutingRecheckOutcome.Claimed
                    && existing.CheckedAt > staleBefore
                )
                {
                    return new GrayscaleRoutingRecheckClaimResult(
                        GrayscaleRoutingRecheckClaimStatus.AlreadyClaimed,
                        null
                    );
                }

                // A stamp from a different strategy, or a stale claim whose owner died: replace it
                // atomically. The WHERE still matches the old key and excludes a fresh claim that
                // raced in between the read and this update, so the old owner can neither renew
                // nor complete into the replacement, and a concurrent replace loses instead of
                // clobbering this one.
                DateTime token = NowToken();
                int affected = await dbContext
                    .ChapterGrayscaleRoutingRechecks.Where(r =>
                        r.ChapterId == chapterId
                        && r.CheckKey == existing.CheckKey
                        && (
                            r.Outcome != GrayscaleRoutingRecheckOutcome.Claimed
                            || r.CheckedAt <= staleBefore
                        )
                    )
                    .ExecuteUpdateAsync(
                        setters =>
                            setters
                                .SetProperty(r => r.CheckKey, checkKey)
                                .SetProperty(r => r.Outcome, GrayscaleRoutingRecheckOutcome.Claimed)
                                .SetProperty(r => r.CheckedAt, token)
                                .SetProperty(r => r.Message, (string?)null),
                        cancellationToken
                    );
                if (affected == 1)
                {
                    return new GrayscaleRoutingRecheckClaimResult(
                        GrayscaleRoutingRecheckClaimStatus.Claimed,
                        token
                    );
                }

                if (attempt == 1)
                {
                    break;
                }

                continue;
            }

            if (existing.Outcome != GrayscaleRoutingRecheckOutcome.Claimed)
            {
                return new GrayscaleRoutingRecheckClaimResult(
                    GrayscaleRoutingRecheckClaimStatus.AlreadyStamped,
                    null
                );
            }

            if (existing.CheckedAt > staleBefore)
            {
                return new GrayscaleRoutingRecheckClaimResult(
                    GrayscaleRoutingRecheckClaimStatus.AlreadyClaimed,
                    null
                );
            }

            // Stale claim: the previous owner died mid-run. Take it over atomically; the WHERE
            // matches the stale token, so a concurrent takeover loses instead of double-claiming.
            DateTime takeoverToken = NowToken();
            int taken = await dbContext
                .ChapterGrayscaleRoutingRechecks.Where(r =>
                    r.ChapterId == chapterId
                    && r.CheckKey == checkKey
                    && r.Outcome == GrayscaleRoutingRecheckOutcome.Claimed
                    && r.CheckedAt <= staleBefore
                )
                .ExecuteUpdateAsync(
                    setters =>
                        setters
                            .SetProperty(r => r.CheckedAt, takeoverToken)
                            .SetProperty(r => r.Message, (string?)null),
                    cancellationToken
                );
            if (taken == 1)
            {
                return new GrayscaleRoutingRecheckClaimResult(
                    GrayscaleRoutingRecheckClaimStatus.Claimed,
                    takeoverToken
                );
            }

            if (attempt == 1)
            {
                break;
            }
        }

        return new GrayscaleRoutingRecheckClaimResult(
            GrayscaleRoutingRecheckClaimStatus.LostRace,
            null
        );
    }

    /// <summary>
    /// True when a failed claim insert is a unique-constraint violation from either provider —
    /// SQLITE_CONSTRAINT (19) on SQLite, SQLSTATE 23505 (unique_violation) on PostgreSQL — which
    /// is the only failure that means "a concurrent writer inserted this chapter's row first".
    /// Any other <see cref="DbUpdateException" /> is a real DB failure and must propagate instead
    /// of being retried as a race. The provider exception can be wrapped, so the whole chain is
    /// walked.
    /// </summary>
    private static bool IsClaimInsertUniqueViolation(DbUpdateException ex) =>
        ExceptionChain.Contains(ex, static e =>
            e is SqliteException sqlite
                ? sqlite.SqliteErrorCode == SqliteConstraintErrorCode
                : e is PostgresException postgres
                    && postgres.SqlState == PostgresErrorCodes.UniqueViolation
        );

    /// <summary>
    /// Renews an owned claim (heartbeat) by writing a fresh token, matched on the old token.
    /// Returns the new token, or <c>null</c> when the claim was lost (taken over or replaced),
    /// in which case the caller must stop without writing.
    /// </summary>
    internal async Task<DateTime?> TryRenewClaimAsync(
        int chapterId,
        string checkKey,
        DateTime claimedAt,
        CancellationToken cancellationToken
    )
    {
        DateTime renewed = NowToken();
        int affected = await dbContext
            .ChapterGrayscaleRoutingRechecks.Where(r =>
                r.ChapterId == chapterId
                && r.CheckKey == checkKey
                && r.Outcome == GrayscaleRoutingRecheckOutcome.Claimed
                && r.CheckedAt == claimedAt
            )
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(r => r.CheckedAt, renewed),
                cancellationToken
            );
        return affected == 1 ? renewed : null;
    }

    /// <summary>
    /// Completes an owned claim with a terminal outcome, matched on the claim token. Returns
    /// false when the claim was superseded (stale takeover or key replacement); the caller must
    /// then leave the new owner's row untouched rather than overwrite it.
    /// </summary>
    internal async Task<bool> CompleteClaimAsync(
        int chapterId,
        string checkKey,
        DateTime claimedAt,
        GrayscaleRoutingRecheckOutcome outcome,
        string? message,
        CancellationToken cancellationToken
    )
    {
        DateTime completedAt = NowToken();
        int affected = await dbContext
            .ChapterGrayscaleRoutingRechecks.Where(r =>
                r.ChapterId == chapterId
                && r.CheckKey == checkKey
                && r.Outcome == GrayscaleRoutingRecheckOutcome.Claimed
                && r.CheckedAt == claimedAt
            )
            .ExecuteUpdateAsync(
                setters =>
                    setters
                        .SetProperty(r => r.Outcome, outcome)
                        .SetProperty(r => r.CheckedAt, completedAt)
                        .SetProperty(
                            r => r.Message,
                            message is null ? null : TruncateMessage(message)
                        ),
                cancellationToken
            );
        return affected == 1;
    }

    /// <summary>
    /// Releases an owned claim by deleting the row, matched on the claim token and restricted to
    /// the in-progress outcome so a completed stamp is never deleted. Best-effort: a non-
    /// cancellation DB failure is logged and swallowed (the caller runs this in a finally with
    /// <see cref="CancellationToken.None" />); a row left behind is recovered by the stale-claim
    /// takeover on a later scan. Returns true when a row was deleted.
    /// </summary>
    internal async Task<bool> ReleaseClaimAsync(
        int chapterId,
        string checkKey,
        DateTime claimedAt,
        CancellationToken cancellationToken
    )
    {
        try
        {
            int deleted = await dbContext
                .ChapterGrayscaleRoutingRechecks.Where(r =>
                    r.ChapterId == chapterId
                    && r.CheckKey == checkKey
                    && r.Outcome == GrayscaleRoutingRecheckOutcome.Claimed
                    && r.CheckedAt == claimedAt
                )
                .ExecuteDeleteAsync(cancellationToken);
            return deleted == 1;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(
                ex,
                "Chapter {ChapterId}: could not release the recheck claim; a stale-claim takeover will recover it.",
                chapterId
            );
            return false;
        }
    }
}
