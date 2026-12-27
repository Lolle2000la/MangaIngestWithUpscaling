using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Services.Upscaling.LegacyColorRepair;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace MangaIngestWithUpscaling.Services.Upscaling.LegacyColorRepair;

/// <summary>
///     The durable state of the one-time legacy colour-routing repair, as seen by the repair
///     execution side: what a completed repair did to its pages, and what a failed repair did.
///     The orchestrator-facing methods (eligibility, claim, analysis persistence) live on the
///     concrete <see cref="LegacyColorRepairStateService" />, which DI registers as both this
///     interface and the concrete type so every consumer shares one scoped instance.
/// </summary>
public interface ILegacyColorRepairStateService
{
    /// <summary>
    ///     Records a successful repair: every page whose <c>OutputEntryName</c> is in
    ///     <paramref name="outputEntryNames" /> and whose outcome is still
    ///     <see cref="LegacyColorRepairPageOutcome.Queued" /> or
    ///     <see cref="LegacyColorRepairPageOutcome.SuspectSettingsInferred" /> becomes
    ///     <see cref="LegacyColorRepairPageOutcome.Repaired" />, and the chapter state becomes
    ///     <see cref="ChapterLegacyColorRepairStatus.Completed" />.
    /// </summary>
    /// <param name="newArchiveFingerprint">
    ///     The pair fingerprint after the repair, when the caller knows it; the recorded
    ///     fingerprint is left untouched when null.
    /// </param>
    Task MarkRepairedAsync(
        int chapterId,
        IReadOnlyCollection<string> outputEntryNames,
        string? newArchiveFingerprint,
        CancellationToken cancellationToken
    );

    /// <summary>
    ///     Records a failed repair: every page whose <c>OutputEntryName</c> is in
    ///     <paramref name="outputEntryNames" /> and whose outcome is still
    ///     <see cref="LegacyColorRepairPageOutcome.Queued" /> or
    ///     <see cref="LegacyColorRepairPageOutcome.SuspectSettingsInferred" /> becomes
    ///     <see cref="LegacyColorRepairPageOutcome.Failed" /> with
    ///     <paramref name="failureMessage" />. The chapter state settles as
    ///     <see cref="ChapterLegacyColorRepairStatus.Completed" /> — whatever unsettled status
    ///     the repair ran under (a live claim, an analysis awaiting queueing): a failed repair
    ///     must not re-trigger the inference loop, only an explicit re-scan may retry it. The
    ///     state row additionally records why the repair failed — <c>LastFailureMessage</c> and
    ///     a <c>ResultSummary</c> of "Repair failed: …", both truncated — keeps any existing
    ///     <c>CompletedAtUtc</c> (setting it when the row never completed) and clears any
    ///     leftover claim token and expiry.
    /// </summary>
    Task MarkFailedAsync(
        int chapterId,
        IReadOnlyCollection<string> outputEntryNames,
        string failureMessage,
        CancellationToken cancellationToken
    );
}

/// <inheritdoc cref="ILegacyColorRepairStateService" />
public sealed class LegacyColorRepairStateService(ApplicationDbContext dbContext)
    : ILegacyColorRepairStateService
{
    private const int MessageMaxLength = 1000;

    /// <inheritdoc />
    public async Task MarkRepairedAsync(
        int chapterId,
        IReadOnlyCollection<string> outputEntryNames,
        string? newArchiveFingerprint,
        CancellationToken cancellationToken
    )
    {
        DateTime now = DateTime.UtcNow;
        string[] names = NormalizeEntryNames(outputEntryNames);

        await using IDbContextTransaction transaction =
            await dbContext.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            int repaired = await dbContext
                .ChapterLegacyColorRepairPages.Where(p =>
                    p.ChapterId == chapterId
                    && (
                        p.Outcome == LegacyColorRepairPageOutcome.Queued
                        || p.Outcome == LegacyColorRepairPageOutcome.SuspectSettingsInferred
                    )
                    && names.Contains(p.OutputEntryName!)
                )
                .ExecuteUpdateAsync(
                    s =>
                        s.SetProperty(p => p.Outcome, LegacyColorRepairPageOutcome.Repaired)
                            .SetProperty(p => p.UpdatedAtUtc, now),
                    cancellationToken
                );

            ChapterLegacyColorRepairState? state = await dbContext
                .ChapterLegacyColorRepairStates.AsTracking()
                .FirstOrDefaultAsync(s => s.ChapterId == chapterId, cancellationToken);
            if (state is null)
            {
                dbContext.ChapterLegacyColorRepairStates.Add(
                    new ChapterLegacyColorRepairState
                    {
                        ChapterId = chapterId,
                        AlgorithmVersion = LegacyColorRepairConstants.AlgorithmVersion,
                        ArchiveFingerprint = newArchiveFingerprint,
                        Status = ChapterLegacyColorRepairStatus.Completed,
                        CompletedAtUtc = now,
                        ResultSummary = BuildRepairedSummary(repaired),
                    }
                );
            }
            else
            {
                state.Status = ChapterLegacyColorRepairStatus.Completed;
                state.AlgorithmVersion = LegacyColorRepairConstants.AlgorithmVersion;
                state.CompletedAtUtc = now;
                state.ResultSummary = BuildRepairedSummary(repaired);
                state.ClaimToken = null;
                state.ClaimExpiresUtc = null;
                if (newArchiveFingerprint is not null)
                {
                    state.ArchiveFingerprint = newArchiveFingerprint;
                }
            }

            await dbContext.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch
        {
            await transaction.RollbackAsync(cancellationToken);
            throw;
        }
    }

    /// <inheritdoc />
    public async Task MarkFailedAsync(
        int chapterId,
        IReadOnlyCollection<string> outputEntryNames,
        string failureMessage,
        CancellationToken cancellationToken
    )
    {
        DateTime now = DateTime.UtcNow;
        string[] names = NormalizeEntryNames(outputEntryNames);
        string? truncated = Truncate(failureMessage, MessageMaxLength);

        // The chapter state settles as Completed whatever unsettled status the repair ran
        // under: a failed repair must not re-trigger the inference loop (a Claimed row would
        // expire into another analysis cycle, an AnalysisComplete row would be reconciled into
        // another enqueue attempt), only an explicit re-scan may retry it. The matching page
        // rows move to Failed, and the state row records the failure so the durable decision
        // carries its reason.
        await dbContext
            .ChapterLegacyColorRepairPages.Where(p =>
                p.ChapterId == chapterId
                && (
                    p.Outcome == LegacyColorRepairPageOutcome.Queued
                    || p.Outcome == LegacyColorRepairPageOutcome.SuspectSettingsInferred
                )
                && names.Contains(p.OutputEntryName!)
            )
            .ExecuteUpdateAsync(
                s =>
                    s.SetProperty(p => p.Outcome, LegacyColorRepairPageOutcome.Failed)
                        .SetProperty(p => p.FailureMessage, truncated)
                        .SetProperty(p => p.UpdatedAtUtc, now),
                cancellationToken
            );

        string? failedSummary = Truncate("Repair failed: " + failureMessage, MessageMaxLength);
        await dbContext
            .ChapterLegacyColorRepairStates.Where(s => s.ChapterId == chapterId)
            .ExecuteUpdateAsync(
                s =>
                    s.SetProperty(x => x.Status, ChapterLegacyColorRepairStatus.Completed)
                        .SetProperty(x => x.CompletedAtUtc, x => x.CompletedAtUtc ?? now)
                        .SetProperty(x => x.LastFailureMessage, truncated)
                        .SetProperty(x => x.ResultSummary, failedSummary)
                        .SetProperty(x => x.ClaimToken, (string?)null)
                        .SetProperty(x => x.ClaimExpiresUtc, (DateTime?)null),
                cancellationToken
            );
    }

    // ------------------------------------------------------------------
    // Orchestrator-facing methods (concrete class only; not part of the
    // repair-execution contract above).
    // ------------------------------------------------------------------

    /// <summary>
    ///     DB-only eligibility decision: never opens an archive. A chapter is eligible when it is
    ///     upscaled with both library paths configured, its marker sync state has not produced
    ///     per-page detail (LegacyMarker/NoMarker/missing/Unknown, or Synced only when no
    ///     <see cref="ChapterPageUpscale" /> row carries any detail), and its repair state is not
    ///     a settled decision for the current algorithm version and pair fingerprint: Completed
    ///     with the current version+fingerprint, an unexpired Claimed lease, and a Failed state
    ///     inside its exponential backoff window all exclude the chapter. A changed fingerprint,
    ///     an older algorithm version, an expired claim and an out-of-backoff failure are
    ///     eligible.
    /// </summary>
    public async Task<bool> IsEligibleAsync(
        int chapterId,
        string? currentPairFingerprint,
        CancellationToken cancellationToken
    )
    {
        Chapter? chapter = await dbContext
            .Chapters.AsNoTracking()
            .Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .FirstOrDefaultAsync(c => c.Id == chapterId, cancellationToken);
        if (chapter is null || !chapter.IsUpscaled)
        {
            return false;
        }

        if (
            string.IsNullOrWhiteSpace(chapter.Manga?.Library?.NotUpscaledLibraryPath)
            || string.IsNullOrWhiteSpace(chapter.Manga?.Library?.UpscaledLibraryPath)
        )
        {
            return false;
        }

        if (!await IsSyncStateEligibleAsync(chapterId, cancellationToken))
        {
            return false;
        }

        return await IsRepairStateEligibleAsync(
            chapterId,
            currentPairFingerprint,
            cancellationToken
        );
    }

    /// <summary>
    ///     Atomically claims the chapter for analysis. Returns the fresh claim token, or null
    ///     when the chapter is not claimable — an unexpired claim, a settled Completed state for
    ///     the current version+fingerprint, a failure inside its backoff, or an
    ///     <see cref="ChapterLegacyColorRepairStatus.AnalysisComplete" /> state, which
    ///     reconciliation owns — or when another worker won the race.
    /// </summary>
    public async Task<string?> TryClaimAsync(
        int chapterId,
        string pairFingerprint,
        CancellationToken cancellationToken
    )
    {
        string token = Guid.NewGuid().ToString("N");
        DateTime now = DateTime.UtcNow;
        DateTime expires = now + LegacyColorRepairConstants.ClaimLease;

        ChapterLegacyColorRepairState? observed = await dbContext
            .ChapterLegacyColorRepairStates.AsNoTracking()
            .FirstOrDefaultAsync(s => s.ChapterId == chapterId, cancellationToken);
        if (observed is not null && !IsClaimable(observed, pairFingerprint, now))
        {
            return null;
        }

        if (observed is null)
        {
            try
            {
                dbContext.ChapterLegacyColorRepairStates.Add(
                    new ChapterLegacyColorRepairState
                    {
                        ChapterId = chapterId,
                        AlgorithmVersion = LegacyColorRepairConstants.AlgorithmVersion,
                        ArchiveFingerprint = pairFingerprint,
                        Status = ChapterLegacyColorRepairStatus.Claimed,
                        ClaimToken = token,
                        ClaimExpiresUtc = expires,
                        LastAttemptUtc = now,
                    }
                );
                await dbContext.SaveChangesAsync(cancellationToken);
                return token;
            }
            catch (DbUpdateException)
            {
                // Lost the insert race against a concurrent claimant: re-read the winner's row
                // and treat it like any other observed state, so a fresh claim is never stolen.
                dbContext.ChangeTracker.Clear();
                observed = await dbContext
                    .ChapterLegacyColorRepairStates.AsNoTracking()
                    .FirstOrDefaultAsync(s => s.ChapterId == chapterId, cancellationToken);
                if (observed is null || !IsClaimable(observed, pairFingerprint, now))
                {
                    return null;
                }
            }
        }

        // Fence on the observed row so a concurrent transition (another claim, a completion, a
        // failure) is never overwritten: the update only lands while the row still looks exactly
        // the way this caller saw it. The null check itself cannot live inside the expression
        // tree, so the observed state picks the fence predicate.
        ChapterLegacyColorRepairStatus observedStatus = observed.Status;
        string? observedToken = observed.ClaimToken;

        IQueryable<ChapterLegacyColorRepairState> fencedStates =
            dbContext.ChapterLegacyColorRepairStates.Where(s => s.ChapterId == chapterId);
        if (observedStatus == ChapterLegacyColorRepairStatus.Claimed)
        {
            fencedStates = fencedStates.Where(s =>
                s.Status == ChapterLegacyColorRepairStatus.Claimed && s.ClaimToken == observedToken
            );
        }
        else if (observedStatus == ChapterLegacyColorRepairStatus.Failed)
        {
            // Fence on the whole observed failure, not just the status: a newer failure recorded
            // underneath this reader — a longer backoff window, a higher count or a different
            // fingerprint — must not be overwritten by a claim decided on stale data.
            string? observedFingerprint = observed.ArchiveFingerprint;
            DateTime? observedLastAttemptUtc = observed.LastAttemptUtc;
            int observedFailureCount = observed.FailureCount;
            fencedStates = fencedStates.Where(s =>
                s.Status == ChapterLegacyColorRepairStatus.Failed
                && s.ArchiveFingerprint == observedFingerprint
                && s.LastAttemptUtc == observedLastAttemptUtc
                && s.FailureCount == observedFailureCount
            );
        }
        else
        {
            fencedStates = fencedStates.Where(s => s.Status == observedStatus);
        }

        int rows = await fencedStates.ExecuteUpdateAsync(
            s =>
                s.SetProperty(x => x.Status, ChapterLegacyColorRepairStatus.Claimed)
                    .SetProperty(x => x.ClaimToken, token)
                    .SetProperty(x => x.ClaimExpiresUtc, expires)
                    .SetProperty(x => x.LastAttemptUtc, now)
                    .SetProperty(
                        x => x.AlgorithmVersion,
                        LegacyColorRepairConstants.AlgorithmVersion
                    )
                    .SetProperty(x => x.ArchiveFingerprint, pairFingerprint),
            cancellationToken
        );

        return rows == 1 ? token : null;
    }

    /// <summary>
    ///     Releases a claim: the state row is deleted, but only while it still carries this
    ///     caller's token and the Claimed status — a claim that already expired, was replaced or
    ///     was consumed is left alone.
    /// </summary>
    public async Task ReleaseClaimAsync(
        int chapterId,
        string claimToken,
        CancellationToken cancellationToken
    )
    {
        await dbContext
            .ChapterLegacyColorRepairStates.Where(s =>
                s.ChapterId == chapterId
                && s.ClaimToken == claimToken
                && s.Status == ChapterLegacyColorRepairStatus.Claimed
            )
            .ExecuteDeleteAsync(cancellationToken);
    }

    /// <summary>
    ///     Records a failed analysis attempt: the claim is consumed (status Failed, claim
    ///     cleared), the failure count grows, the fingerprint and attempt time are recorded and
    ///     any previous result summary is dropped. The existing page rows are kept: they are the
    ///     evidence of what the last analysis saw. Returns false when the claim was already
    ///     lost (expired, replaced or consumed), in which case nothing was written.
    /// </summary>
    public async Task<bool> FailAttemptAsync(
        int chapterId,
        string claimToken,
        string pairFingerprint,
        string failureMessage,
        CancellationToken cancellationToken
    )
    {
        DateTime now = DateTime.UtcNow;
        string? truncated = Truncate(failureMessage, MessageMaxLength);

        int rows = await dbContext
            .ChapterLegacyColorRepairStates.Where(s =>
                s.ChapterId == chapterId
                && s.ClaimToken == claimToken
                && s.Status == ChapterLegacyColorRepairStatus.Claimed
            )
            .ExecuteUpdateAsync(
                s =>
                    s.SetProperty(x => x.Status, ChapterLegacyColorRepairStatus.Failed)
                        .SetProperty(x => x.FailureCount, x => x.FailureCount + 1)
                        .SetProperty(x => x.LastAttemptUtc, now)
                        .SetProperty(x => x.LastFailureMessage, truncated)
                        .SetProperty(x => x.ArchiveFingerprint, pairFingerprint)
                        .SetProperty(
                            x => x.AlgorithmVersion,
                            LegacyColorRepairConstants.AlgorithmVersion
                        )
                        .SetProperty(x => x.ResultSummary, (string?)null)
                        .SetProperty(x => x.ClaimToken, (string?)null)
                        .SetProperty(x => x.ClaimExpiresUtc, (DateTime?)null),
                cancellationToken
            );

        return rows == 1;
    }

    /// <summary>
    ///     Atomically claims an <see cref="ChapterLegacyColorRepairStatus.AnalysisComplete" />
    ///     state for reconciliation: a single conditional update moves the state to
    ///     <see cref="ChapterLegacyColorRepairStatus.Claimed" /> with a fresh token — but only
    ///     while it is still AnalysisComplete for the current algorithm version and the given
    ///     pair fingerprint, so a stale analysis is never claimed and exactly one of several
    ///     concurrent reconcilers wins. Returns the new claim token, or null when the state
    ///     already moved on (another reconciler, a fresh claim or a re-analysis).
    /// </summary>
    public async Task<string?> TryClaimReconciliationAsync(
        int chapterId,
        string pairFingerprint,
        CancellationToken cancellationToken
    )
    {
        string token = Guid.NewGuid().ToString("N");
        DateTime now = DateTime.UtcNow;
        DateTime expires = now + LegacyColorRepairConstants.ClaimLease;

        int rows = await dbContext
            .ChapterLegacyColorRepairStates.Where(s =>
                s.ChapterId == chapterId
                && s.Status == ChapterLegacyColorRepairStatus.AnalysisComplete
                && s.AlgorithmVersion == LegacyColorRepairConstants.AlgorithmVersion
                && s.ArchiveFingerprint == pairFingerprint
            )
            .ExecuteUpdateAsync(
                s =>
                    s.SetProperty(x => x.Status, ChapterLegacyColorRepairStatus.Claimed)
                        .SetProperty(x => x.ClaimToken, token)
                        .SetProperty(x => x.ClaimExpiresUtc, expires)
                        .SetProperty(x => x.LastAttemptUtc, now),
                cancellationToken
            );

        return rows == 1 ? token : null;
    }

    /// <summary>
    ///     Returns a reconciliation claim to
    ///     <see cref="ChapterLegacyColorRepairStatus.AnalysisComplete" /> after a failed enqueue
    ///     attempt, so a later reconciliation pass retries it: fenced on the Claimed status and
    ///     this caller's token, the claim and its lease are dropped. Returns false when the claim
    ///     was already lost (expired, replaced or consumed), in which case nothing was written.
    /// </summary>
    public async Task<bool> RevertReconciliationClaimAsync(
        int chapterId,
        string claimToken,
        CancellationToken cancellationToken
    )
    {
        int rows = await dbContext
            .ChapterLegacyColorRepairStates.Where(s =>
                s.ChapterId == chapterId
                && s.Status == ChapterLegacyColorRepairStatus.Claimed
                && s.ClaimToken == claimToken
            )
            .ExecuteUpdateAsync(
                s =>
                    s.SetProperty(x => x.Status, ChapterLegacyColorRepairStatus.AnalysisComplete)
                        .SetProperty(x => x.ClaimToken, (string?)null)
                        .SetProperty(x => x.ClaimExpiresUtc, (DateTime?)null),
                cancellationToken
            );

        return rows == 1;
    }

    /// <summary>
    ///     Discards a stale <see cref="ChapterLegacyColorRepairStatus.AnalysisComplete" /> state
    ///     — one recorded by a different algorithm version or against a different archive pair —
    ///     together with its page rows, in one transaction, so the chapter is re-analysed from
    ///     scratch instead of being reconciled against data that no longer describes the current
    ///     archive. Fenced on the AnalysisComplete status: when the state already moved on, the
    ///     transaction rolls back and the method returns false without writing.
    /// </summary>
    public async Task<bool> DiscardStaleAnalysisAsync(
        int chapterId,
        CancellationToken cancellationToken
    )
    {
        await using IDbContextTransaction transaction =
            await dbContext.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            int rows = await dbContext
                .ChapterLegacyColorRepairStates.Where(s =>
                    s.ChapterId == chapterId
                    && s.Status == ChapterLegacyColorRepairStatus.AnalysisComplete
                )
                .ExecuteDeleteAsync(cancellationToken);
            if (rows != 1)
            {
                await transaction.RollbackAsync(cancellationToken);
                return false;
            }

            await dbContext
                .ChapterLegacyColorRepairPages.Where(p => p.ChapterId == chapterId)
                .ExecuteDeleteAsync(cancellationToken);

            await transaction.CommitAsync(cancellationToken);
            return true;
        }
        catch
        {
            await transaction.RollbackAsync(cancellationToken);
            throw;
        }
    }

    /// <summary>
    ///     Persists a finished analysis as <see cref="ChapterLegacyColorRepairStatus.AnalysisComplete" />:
    ///     every existing page row of the chapter is replaced by
    ///     <paramref name="pageRows" />, and the claim is consumed — all in one transaction, and
    ///     only while the state row still carries this caller's claim token. Returns false (and
    ///     rolls back) when the claim was already lost.
    /// </summary>
    public Task<bool> PersistAnalysisAsync(
        int chapterId,
        string claimToken,
        IReadOnlyList<ChapterLegacyColorRepairPage> pageRows,
        string pairFingerprint,
        CancellationToken cancellationToken
    ) =>
        PersistAnalysisCoreAsync(
            chapterId,
            claimToken,
            pageRows,
            pairFingerprint,
            ChapterLegacyColorRepairStatus.AnalysisComplete,
            completedAtUtc: null,
            resultSummary: null,
            cancellationToken
        );

    /// <summary>
    ///     Persists a finished analysis straight to
    ///     <see cref="ChapterLegacyColorRepairStatus.Completed" /> (nothing to repair, or the
    ///     chapter already carries per-page metadata): the page rows are replaced as in
    ///     <see cref="PersistAnalysisAsync" />, the claim is consumed and
    ///     <paramref name="resultSummary" /> records what the analysis concluded.
    /// </summary>
    public Task<bool> CompleteAnalysisAsync(
        int chapterId,
        string claimToken,
        IReadOnlyList<ChapterLegacyColorRepairPage> pageRows,
        string pairFingerprint,
        string? resultSummary,
        CancellationToken cancellationToken
    ) =>
        PersistAnalysisCoreAsync(
            chapterId,
            claimToken,
            pageRows,
            pairFingerprint,
            ChapterLegacyColorRepairStatus.Completed,
            completedAtUtc: DateTime.UtcNow,
            resultSummary: Truncate(resultSummary, MessageMaxLength),
            cancellationToken
        );

    /// <summary>
    ///     Moves the chapter from analysis to queue: every
    ///     <see cref="LegacyColorRepairPageOutcome.SuspectSettingsInferred" /> page becomes
    ///     <see cref="LegacyColorRepairPageOutcome.Queued" /> and the state becomes
    ///     <see cref="ChapterLegacyColorRepairStatus.Completed" />, in one transaction.
    ///     <paramref name="claimToken" /> fences the transition: null accepts the plain
    ///     AnalysisComplete state (the fresh claim/analysis path), a non-null token requires the
    ///     Claimed status with exactly that token (the reconciliation claim) and clears the claim
    ///     and its lease on completion. Returns false (and rolls back) when the state already
    ///     moved on, so two reconcilers never double-queue.
    /// </summary>
    public async Task<bool> MarkQueuedAsync(
        int chapterId,
        string? claimToken,
        CancellationToken cancellationToken
    )
    {
        DateTime now = DateTime.UtcNow;

        await using IDbContextTransaction transaction =
            await dbContext.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            IQueryable<ChapterLegacyColorRepairState> fencedStates =
                dbContext.ChapterLegacyColorRepairStates.Where(s => s.ChapterId == chapterId);
            if (claimToken is null)
            {
                fencedStates = fencedStates.Where(s =>
                    s.Status == ChapterLegacyColorRepairStatus.AnalysisComplete
                );
            }
            else
            {
                fencedStates = fencedStates.Where(s =>
                    s.Status == ChapterLegacyColorRepairStatus.Claimed && s.ClaimToken == claimToken
                );
            }

            int rows = await fencedStates.ExecuteUpdateAsync(
                s =>
                    s.SetProperty(x => x.Status, ChapterLegacyColorRepairStatus.Completed)
                        .SetProperty(x => x.CompletedAtUtc, now)
                        .SetProperty(x => x.ClaimToken, (string?)null)
                        .SetProperty(x => x.ClaimExpiresUtc, (DateTime?)null),
                cancellationToken
            );
            if (rows != 1)
            {
                await transaction.RollbackAsync(cancellationToken);
                return false;
            }

            await dbContext
                .ChapterLegacyColorRepairPages.Where(p =>
                    p.ChapterId == chapterId
                    && p.Outcome == LegacyColorRepairPageOutcome.SuspectSettingsInferred
                )
                .ExecuteUpdateAsync(
                    s =>
                        s.SetProperty(p => p.Outcome, LegacyColorRepairPageOutcome.Queued)
                            .SetProperty(p => p.UpdatedAtUtc, now),
                    cancellationToken
                );

            await transaction.CommitAsync(cancellationToken);
            return true;
        }
        catch
        {
            await transaction.RollbackAsync(cancellationToken);
            throw;
        }
    }

    private async Task<bool> PersistAnalysisCoreAsync(
        int chapterId,
        string claimToken,
        IReadOnlyList<ChapterLegacyColorRepairPage> pageRows,
        string pairFingerprint,
        ChapterLegacyColorRepairStatus status,
        DateTime? completedAtUtc,
        string? resultSummary,
        CancellationToken cancellationToken
    )
    {
        DateTime now = DateTime.UtcNow;

        await using IDbContextTransaction transaction =
            await dbContext.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            // Replace every page row of the chapter: a re-analysis supersedes the previous one.
            await dbContext
                .ChapterLegacyColorRepairPages.Where(p => p.ChapterId == chapterId)
                .ExecuteDeleteAsync(cancellationToken);
            if (pageRows.Count > 0)
            {
                await dbContext.ChapterLegacyColorRepairPages.AddRangeAsync(
                    pageRows,
                    cancellationToken
                );
                await dbContext.SaveChangesAsync(cancellationToken);
            }

            int rows = await dbContext
                .ChapterLegacyColorRepairStates.Where(s =>
                    s.ChapterId == chapterId
                    && s.ClaimToken == claimToken
                    && s.Status == ChapterLegacyColorRepairStatus.Claimed
                )
                .ExecuteUpdateAsync(
                    s =>
                        s.SetProperty(x => x.Status, status)
                            .SetProperty(x => x.ArchiveFingerprint, pairFingerprint)
                            .SetProperty(
                                x => x.AlgorithmVersion,
                                LegacyColorRepairConstants.AlgorithmVersion
                            )
                            .SetProperty(x => x.LastAttemptUtc, now)
                            .SetProperty(x => x.CompletedAtUtc, completedAtUtc)
                            .SetProperty(x => x.ResultSummary, resultSummary)
                            .SetProperty(x => x.ClaimToken, (string?)null)
                            .SetProperty(x => x.ClaimExpiresUtc, (DateTime?)null),
                    cancellationToken
                );
            if (rows != 1)
            {
                await transaction.RollbackAsync(cancellationToken);
                return false;
            }

            await transaction.CommitAsync(cancellationToken);
            return true;
        }
        catch
        {
            await transaction.RollbackAsync(cancellationToken);
            throw;
        }
    }

    private async Task<bool> IsSyncStateEligibleAsync(
        int chapterId,
        CancellationToken cancellationToken
    )
    {
        ChapterUpscaleSyncState? syncState = await dbContext
            .ChapterUpscaleSyncStates.AsNoTracking()
            .FirstOrDefaultAsync(s => s.ChapterId == chapterId, cancellationToken);

        return syncState?.Status switch
        {
            // No row, or a decision that produced no per-page detail: the colour routing was
            // never captured, so the one-time repair may still apply.
            null => true,
            ChapterUpscaleSyncStatus.Unknown => true,
            ChapterUpscaleSyncStatus.LegacyMarker => true,
            ChapterUpscaleSyncStatus.NoMarker => true,
            // A synced marker carries per-page metadata only when its rows have detail; rows
            // without any detail mean the sync wrote nothing usable.
            ChapterUpscaleSyncStatus.Synced => await SyncedRowsLackDetailAsync(
                chapterId,
                cancellationToken
            ),
            // An unreadable marker is retried by the marker backfill, not by this repair.
            ChapterUpscaleSyncStatus.Unreadable => false,
            _ => false,
        };
    }

    private async Task<bool> SyncedRowsLackDetailAsync(
        int chapterId,
        CancellationToken cancellationToken
    )
    {
        bool anyRow = await dbContext
            .ChapterPageUpscales.AsNoTracking()
            .AnyAsync(p => p.ChapterId == chapterId, cancellationToken);
        if (!anyRow)
        {
            return true;
        }

        bool anyDetail = await dbContext
            .ChapterPageUpscales.AsNoTracking()
            .AnyAsync(
                p =>
                    p.ChapterId == chapterId
                    && (
                        p.IsGrayscale != null
                        || p.Model != null
                        || p.CompressionFormat != null
                        || p.OriginalWidth != null
                        || p.Quality != null
                    ),
                cancellationToken
            );
        return !anyDetail;
    }

    private async Task<bool> IsRepairStateEligibleAsync(
        int chapterId,
        string? currentPairFingerprint,
        CancellationToken cancellationToken
    )
    {
        ChapterLegacyColorRepairState? repairState = await dbContext
            .ChapterLegacyColorRepairStates.AsNoTracking()
            .FirstOrDefaultAsync(s => s.ChapterId == chapterId, cancellationToken);
        if (repairState is null)
        {
            return true;
        }

        return !IsExcludedFromFreshClaim(repairState, currentPairFingerprint, DateTime.UtcNow);
    }

    /// <summary>
    ///     The shared eligibility decision, used by both the DB-only orchestrator eligibility
    ///     (<see cref="IsEligibleAsync" />) and the fresh claim (<see cref="TryClaimAsync" />),
    ///     so scheduler and orchestrator always agree. A state excludes the chapter from a fresh
    ///     claim when it is a settled decision for the current algorithm version and pair
    ///     fingerprint (Completed), an unexpired claim (Claimed), or a failure inside its
    ///     exponential backoff window recorded against the same fingerprint (Failed). Unknown and
    ///     AnalysisComplete are never excluded: AnalysisComplete is exactly the crash-recovery
    ///     state the orchestrator reconciles, and a failure outside its backoff (or against a
    ///     different fingerprint) is eligible again.
    /// </summary>
    /// <param name="state">The recorded state row.</param>
    /// <param name="currentPairFingerprint">The pair fingerprint as of right now.</param>
    /// <param name="now">The current UTC instant.</param>
    public static bool IsExcludedFromFreshClaim(
        ChapterLegacyColorRepairState state,
        string? currentPairFingerprint,
        DateTime now
    )
    {
        switch (state.Status)
        {
            case ChapterLegacyColorRepairStatus.Completed:
                // A settled decision only excludes the chapter while it was made by the current
                // algorithm against the current archive pair.
                return (
                    state.AlgorithmVersion == LegacyColorRepairConstants.AlgorithmVersion
                    && state.ArchiveFingerprint == currentPairFingerprint
                );
            case ChapterLegacyColorRepairStatus.Claimed:
                return state.ClaimExpiresUtc is DateTime expires && expires > now;
            case ChapterLegacyColorRepairStatus.Failed:
                return (
                    state.ArchiveFingerprint == currentPairFingerprint
                    && state.LastAttemptUtc is DateTime lastAttempt
                    && now
                        < lastAttempt + LegacyColorRepairConstants.GetRetryDelay(state.FailureCount)
                );
            default:
                // Unknown and AnalysisComplete are not settled decisions: AnalysisComplete is
                // exactly the crash-recovery state the orchestrator reconciles.
                return false;
        }
    }

    private static bool IsClaimable(
        ChapterLegacyColorRepairState state,
        string pairFingerprint,
        DateTime now
    ) =>
        // A fresh claim never takes an AnalysisComplete state: reconciliation owns it, and its
        // claim is fenced on the version and fingerprint the persisted analysis was made
        // against (TryClaimReconciliationAsync).
        state.Status != ChapterLegacyColorRepairStatus.AnalysisComplete
        && !IsExcludedFromFreshClaim(state, pairFingerprint, now);

    private static string[] NormalizeEntryNames(IReadOnlyCollection<string> outputEntryNames)
    {
        ArgumentNullException.ThrowIfNull(outputEntryNames);
        return [.. outputEntryNames.Where(name => !string.IsNullOrWhiteSpace(name)).Distinct()];
    }

    private static string? Truncate(string? value, int maxLength) =>
        value is null || value.Length <= maxLength ? value : value[..maxLength];

    private static string BuildRepairedSummary(int repairedPageCount) =>
        $"Repaired {repairedPageCount} page(s) via the legacy color-route repair.";
}
