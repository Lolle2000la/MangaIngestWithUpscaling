using System.Data.Common;
using System.Threading;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.Upscaling.LegacyColorRepair;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Services.Upscaling.LegacyColorRepair;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace MangaIngestWithUpscaling.Tests.Services.Upscaling.LegacyColorRepair;

/// <summary>
/// Behaviour of <see cref="LegacyColorRepairStateService" />: the DB-only eligibility decision,
/// the claim lease (blocking, expiry reclaim, token fencing, release), the failure backoff, the
/// analysis persistence (page-row replacement, claim consumption) and the repair-execution
/// contract (<see cref="ILegacyColorRepairStateService.MarkRepairedAsync" /> /
/// <see cref="ILegacyColorRepairStateService.MarkFailedAsync" /> conditional transitions). Runs
/// against whichever backend <c>TEST_DB_PROVIDER</c> selects.
/// </summary>
public class LegacyColorRepairStateServiceTests : IAsyncDisposable
{
    private const string Fingerprint = "fingerprint-abc";

    private readonly TestDatabaseHelper.TestDbContext _testDb;
    private readonly ApplicationDbContext _context;

    public LegacyColorRepairStateServiceTests()
    {
        _testDb = TestDatabaseHelper.CreateDatabase();
        _context = _testDb.Context;
    }

    public async ValueTask DisposeAsync() => await _testDb.DisposeAsync();

    private LegacyColorRepairStateService CreateStateService() => new(_context);

    private LegacyColorRepairStateService CreateStateService(ApplicationDbContext context) =>
        new(context);

    // ------------------------------------------------------------------
    // Eligibility
    // ------------------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task IsEligibleAsync_RequiresAnUpscaledChapterWithBothLibraryPaths()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        LegacyColorRepairStateService stateService = CreateStateService();

        Chapter notUpscaled = await SeedChapterAsync(isUpscaled: false, ct: ct);
        Assert.False(await stateService.IsEligibleAsync(notUpscaled.Id, Fingerprint, ct));

        Chapter noUpscaledRoot = await SeedChapterAsync(
            upscaledLibraryPath: null,
            tag: "nourope",
            ct: ct
        );
        Assert.False(await stateService.IsEligibleAsync(noUpscaledRoot.Id, Fingerprint, ct));

        Chapter eligible = await SeedChapterAsync(ct: ct);
        Assert.True(await stateService.IsEligibleAsync(eligible.Id, Fingerprint, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task IsEligibleAsync_SyncStateDecidesWhetherTheRoutingWasAlreadyCaptured()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        LegacyColorRepairStateService stateService = CreateStateService();
        Chapter chapter = await SeedChapterAsync(ct: ct);

        // No sync row at all: the colour routing was never captured.
        Assert.True(await stateService.IsEligibleAsync(chapter.Id, Fingerprint, ct));

        foreach (
            ChapterUpscaleSyncStatus status in new[]
            {
                ChapterUpscaleSyncStatus.Unknown,
                ChapterUpscaleSyncStatus.LegacyMarker,
                ChapterUpscaleSyncStatus.NoMarker,
            }
        )
        {
            await SetSyncStatusAsync(chapter.Id, status, ct);
            Assert.True(
                await stateService.IsEligibleAsync(chapter.Id, Fingerprint, ct),
                $"{status} must stay eligible."
            );
        }

        // An unreadable marker is the marker backfill's problem, not this repair's.
        await SetSyncStatusAsync(chapter.Id, ChapterUpscaleSyncStatus.Unreadable, ct);
        Assert.False(await stateService.IsEligibleAsync(chapter.Id, Fingerprint, ct));

        // Synced with no per-page detail: the sync wrote nothing usable.
        await SetSyncStatusAsync(chapter.Id, ChapterUpscaleSyncStatus.Synced, ct);
        Assert.True(await stateService.IsEligibleAsync(chapter.Id, Fingerprint, ct));

        // Synced with detail-free rows is still eligible.
        _context.ChapterPageUpscales.Add(
            new ChapterPageUpscale { ChapterId = chapter.Id, PageIndex = 0 }
        );
        await _context.SaveChangesAsync(ct);
        Assert.True(await stateService.IsEligibleAsync(chapter.Id, Fingerprint, ct));

        // Synced with recorded per-page detail: the routing was captured, nothing to repair.
        ChapterPageUpscale row = await _context.ChapterPageUpscales.SingleAsync(
            p => p.ChapterId == chapter.Id,
            ct
        );
        row.IsGrayscale = true;
        await _context.SaveChangesAsync(ct);
        Assert.False(await stateService.IsEligibleAsync(chapter.Id, Fingerprint, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task IsEligibleAsync_RepairStateDecidesSettledClaimsBackoffAndFingerprints()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        LegacyColorRepairStateService stateService = CreateStateService();
        Chapter chapter = await SeedChapterAsync(ct: ct);

        // Completed by the current algorithm against the current pair: settled, not eligible.
        await SeedRepairStateAsync(
            chapter.Id,
            ChapterLegacyColorRepairStatus.Completed,
            AlgorithmVersion: LegacyColorRepairConstants.AlgorithmVersion,
            ArchiveFingerprint: Fingerprint,
            ct: ct
        );
        Assert.False(await stateService.IsEligibleAsync(chapter.Id, Fingerprint, ct));

        // The same completed decision against a changed pair: eligible again.
        await SeedRepairStateAsync(
            chapter.Id,
            ChapterLegacyColorRepairStatus.Completed,
            AlgorithmVersion: LegacyColorRepairConstants.AlgorithmVersion,
            ArchiveFingerprint: "changed-fingerprint",
            ct: ct
        );
        Assert.True(await stateService.IsEligibleAsync(chapter.Id, Fingerprint, ct));

        // An older algorithm version re-analyses even against the same fingerprint.
        await SeedRepairStateAsync(
            chapter.Id,
            ChapterLegacyColorRepairStatus.Completed,
            AlgorithmVersion: LegacyColorRepairConstants.AlgorithmVersion + 1,
            ArchiveFingerprint: Fingerprint,
            ct: ct
        );
        Assert.True(await stateService.IsEligibleAsync(chapter.Id, Fingerprint, ct));

        // An unexpired claim excludes the chapter.
        await SeedRepairStateAsync(
            chapter.Id,
            ChapterLegacyColorRepairStatus.Claimed,
            ClaimExpiresUtc: DateTime.UtcNow.AddMinutes(5),
            ct: ct
        );
        Assert.False(await stateService.IsEligibleAsync(chapter.Id, Fingerprint, ct));

        // An expired claim no longer excludes it.
        await SeedRepairStateAsync(
            chapter.Id,
            ChapterLegacyColorRepairStatus.Claimed,
            ClaimExpiresUtc: DateTime.UtcNow.AddMinutes(-5),
            ct: ct
        );
        Assert.True(await stateService.IsEligibleAsync(chapter.Id, Fingerprint, ct));

        // A failure inside its backoff window excludes the chapter ...
        await SeedRepairStateAsync(
            chapter.Id,
            ChapterLegacyColorRepairStatus.Failed,
            ArchiveFingerprint: Fingerprint,
            FailureCount: 1,
            LastAttemptUtc: DateTime.UtcNow,
            ct: ct
        );
        Assert.False(await stateService.IsEligibleAsync(chapter.Id, Fingerprint, ct));

        // ... and outside it the chapter is eligible again (delay for count 1 is 2 minutes).
        await SeedRepairStateAsync(
            chapter.Id,
            ChapterLegacyColorRepairStatus.Failed,
            ArchiveFingerprint: Fingerprint,
            FailureCount: 1,
            LastAttemptUtc: DateTime.UtcNow.AddMinutes(-5),
            ct: ct
        );
        Assert.True(await stateService.IsEligibleAsync(chapter.Id, Fingerprint, ct));

        // A failure recorded against a different pair is not this pair's backoff.
        await SeedRepairStateAsync(
            chapter.Id,
            ChapterLegacyColorRepairStatus.Failed,
            ArchiveFingerprint: "other-fingerprint",
            FailureCount: 1,
            LastAttemptUtc: DateTime.UtcNow,
            ct: ct
        );
        Assert.True(await stateService.IsEligibleAsync(chapter.Id, Fingerprint, ct));
    }

    // ------------------------------------------------------------------
    // Claiming
    // ------------------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TryClaimAsync_FreshChapter_ClaimsAndRecordsTheState()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        LegacyColorRepairStateService stateService = CreateStateService();
        Chapter chapter = await SeedChapterAsync(ct: ct);

        string? token = await stateService.TryClaimAsync(chapter.Id, Fingerprint, ct);

        Assert.NotNull(token);
        ChapterLegacyColorRepairState state = await ReadStateAsync(chapter.Id, ct);
        Assert.Equal(ChapterLegacyColorRepairStatus.Claimed, state.Status);
        Assert.Equal(token, state.ClaimToken);
        Assert.Equal(LegacyColorRepairConstants.AlgorithmVersion, state.AlgorithmVersion);
        Assert.Equal(Fingerprint, state.ArchiveFingerprint);
        Assert.NotNull(state.LastAttemptUtc);
        Assert.NotNull(state.ClaimExpiresUtc);
        TimeSpan lease = state.ClaimExpiresUtc!.Value - DateTime.UtcNow;
        Assert.InRange(
            lease,
            LegacyColorRepairConstants.ClaimLease - TimeSpan.FromMinutes(1),
            LegacyColorRepairConstants.ClaimLease
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TryClaimAsync_ActiveLease_BlocksASecondClaimant()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Chapter chapter = await SeedChapterAsync(ct: ct);
        LegacyColorRepairStateService first = CreateStateService();
        LegacyColorRepairStateService secondSameContext = CreateStateService();

        string? firstToken = await first.TryClaimAsync(chapter.Id, Fingerprint, ct);
        Assert.NotNull(firstToken);

        // The same context and a fresh context against the same database both see the live lease.
        Assert.Null(await secondSameContext.TryClaimAsync(chapter.Id, Fingerprint, ct));
        await using ApplicationDbContext otherContext = _testDb.CreateContext();
        Assert.Null(
            await CreateStateService(otherContext).TryClaimAsync(chapter.Id, Fingerprint, ct)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TryClaimAsync_ConcurrentClaimants_ExactlyOneWins()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Chapter chapter = await SeedChapterAsync(ct: ct);
        await using ApplicationDbContext contextA = _testDb.CreateContext();
        await using ApplicationDbContext contextB = _testDb.CreateContext();

        Task<string?>[] claims =
        [
            CreateStateService(contextA).TryClaimAsync(chapter.Id, Fingerprint, ct),
            CreateStateService(contextB).TryClaimAsync(chapter.Id, Fingerprint, ct),
        ];
        string?[] tokens = await Task.WhenAll(claims);

        // Whoever loses the insert race re-reads the winner's fresh claim and is blocked; no
        // interleaving may hand out two live claims for one chapter.
        Assert.Equal(1, tokens.Count(token => token is not null));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TryClaimAsync_SettledDecisionForTheCurrentPair_IsNotClaimable()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        LegacyColorRepairStateService stateService = CreateStateService();
        Chapter chapter = await SeedChapterAsync(ct: ct);
        await SeedRepairStateAsync(
            chapter.Id,
            ChapterLegacyColorRepairStatus.Completed,
            AlgorithmVersion: LegacyColorRepairConstants.AlgorithmVersion,
            ArchiveFingerprint: Fingerprint,
            ct: ct
        );

        Assert.Null(await stateService.TryClaimAsync(chapter.Id, Fingerprint, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TryClaimAsync_ChangedFingerprintOrVersion_ClaimsAgain()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        LegacyColorRepairStateService stateService = CreateStateService();
        Chapter chapter = await SeedChapterAsync(ct: ct);

        await SeedRepairStateAsync(
            chapter.Id,
            ChapterLegacyColorRepairStatus.Completed,
            AlgorithmVersion: LegacyColorRepairConstants.AlgorithmVersion,
            ArchiveFingerprint: "old-fingerprint",
            ct: ct
        );
        Assert.NotNull(await stateService.TryClaimAsync(chapter.Id, Fingerprint, ct));

        await SeedRepairStateAsync(
            chapter.Id,
            ChapterLegacyColorRepairStatus.Completed,
            AlgorithmVersion: LegacyColorRepairConstants.AlgorithmVersion + 1,
            ArchiveFingerprint: Fingerprint,
            ct: ct
        );
        Assert.NotNull(await stateService.TryClaimAsync(chapter.Id, Fingerprint, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TryClaimAsync_ExpiredClaim_IsReclaimedAndTheOldTokenIsFenced()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        LegacyColorRepairStateService stateService = CreateStateService();
        Chapter chapter = await SeedChapterAsync(ct: ct);
        await SeedRepairStateAsync(
            chapter.Id,
            ChapterLegacyColorRepairStatus.Claimed,
            ClaimToken: "expired-token",
            ClaimExpiresUtc: DateTime.UtcNow.AddMinutes(-1),
            ct: ct
        );

        string? freshToken = await stateService.TryClaimAsync(chapter.Id, Fingerprint, ct);
        Assert.NotNull(freshToken);
        Assert.NotEqual("expired-token", freshToken);

        ChapterLegacyColorRepairState state = await ReadStateAsync(chapter.Id, ct);
        Assert.Equal(freshToken, state.ClaimToken);

        // The dead worker's token can no longer persist anything.
        Assert.False(
            await stateService.PersistAnalysisAsync(
                chapter.Id,
                "expired-token",
                [],
                Fingerprint,
                ct
            )
        );
        Assert.True(
            await stateService.PersistAnalysisAsync(chapter.Id, freshToken!, [], Fingerprint, ct)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TryClaimAsync_FailedInsideBackoff_IsBlockedUntilTheWindowPasses()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        LegacyColorRepairStateService stateService = CreateStateService();
        Chapter chapter = await SeedChapterAsync(ct: ct);
        await SeedRepairStateAsync(
            chapter.Id,
            ChapterLegacyColorRepairStatus.Failed,
            ArchiveFingerprint: Fingerprint,
            FailureCount: 1,
            LastAttemptUtc: DateTime.UtcNow,
            ct: ct
        );

        Assert.Null(await stateService.TryClaimAsync(chapter.Id, Fingerprint, ct));

        // Delay for failure count 1 is 2 minutes; an attempt 5 minutes old is retryable.
        ChapterLegacyColorRepairState state =
            await _context.ChapterLegacyColorRepairStates.SingleAsync(
                s => s.ChapterId == chapter.Id,
                ct
            );
        state.LastAttemptUtc = DateTime.UtcNow.AddMinutes(-5);
        await _context.SaveChangesAsync(ct);

        Assert.NotNull(await stateService.TryClaimAsync(chapter.Id, Fingerprint, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TryClaimAsync_AnalysisCompleteState_IsNotFreshClaimable()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        LegacyColorRepairStateService stateService = CreateStateService();
        Chapter chapter = await SeedChapterAsync(ct: ct);
        await SeedRepairStateAsync(
            chapter.Id,
            ChapterLegacyColorRepairStatus.AnalysisComplete,
            ArchiveFingerprint: Fingerprint,
            ct: ct
        );

        // AnalysisComplete is the reconciliation state, not a fresh-analysis claim: the claim
        // must be refused and the state left exactly as the analysis persisted it.
        Assert.Null(await stateService.TryClaimAsync(chapter.Id, Fingerprint, ct));

        ChapterLegacyColorRepairState state = await ReadStateAsync(chapter.Id, ct);
        Assert.Equal(ChapterLegacyColorRepairStatus.AnalysisComplete, state.Status);
        Assert.Null(state.ClaimToken);
        Assert.Null(state.ClaimExpiresUtc);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TryClaimAsync_NewerFailureRecordedUnderneathTheReader_IsRejected()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        // A database of its own: this test needs a command interceptor that records a newer
        // failure between TryClaimAsync's observation read and its fenced update — the window
        // the Failed branch's field fence exists to close.
        await using TestDatabase database = TestDatabaseFactory.Create();
        var readerBuilder = new DbContextOptionsBuilder<ApplicationDbContext>();
        database.Configure(readerBuilder);
        NewerFailureInterceptor interceptor = new();
        readerBuilder.AddInterceptors(interceptor);
        await using ApplicationDbContext readerContext = new(readerBuilder.Options);
        await readerContext.Database.EnsureCreatedAsync(ct);

        // A separate writer without the interceptor: it stands in for the worker that records
        // the newer failure while the reader is between its observation and its update.
        var writerBuilder = new DbContextOptionsBuilder<ApplicationDbContext>();
        database.Configure(writerBuilder);
        await using ApplicationDbContext writerContext = new(writerBuilder.Options);

        Library library = new()
        {
            Name = $"Library {Guid.NewGuid():N}",
            NotUpscaledLibraryPath = "/regular",
            UpscaledLibraryPath = "/upscaled",
        };
        Manga manga = new() { PrimaryTitle = $"Manga {Guid.NewGuid():N}", Library = library };
        Chapter chapter = new()
        {
            FileName = "stale-failed.cbz",
            RelativePath = "Series/stale-failed.cbz",
            Manga = manga,
            IsUpscaled = true,
        };
        readerContext.Chapters.Add(chapter);
        await readerContext.SaveChangesAsync(ct);
        readerContext.ChapterLegacyColorRepairStates.Add(
            new ChapterLegacyColorRepairState
            {
                ChapterId = chapter.Id,
                Status = ChapterLegacyColorRepairStatus.Failed,
                AlgorithmVersion = LegacyColorRepairConstants.AlgorithmVersion,
                ArchiveFingerprint = Fingerprint,
                FailureCount = 1,
                // Backoff for count 1 is 2 minutes: an attempt 5 minutes old is retryable, so
                // the reader's observation passes the eligibility check.
                LastAttemptUtc = DateTime.UtcNow.AddMinutes(-5),
            }
        );
        await readerContext.SaveChangesAsync(ct);

        // The newer failure the concurrent worker records: a higher count, a later attempt and
        // a different pair fingerprint — a backoff the stale reader must not overwrite.
        interceptor.OnBeforeFencedUpdate = async () =>
        {
            ChapterLegacyColorRepairState row =
                await writerContext.ChapterLegacyColorRepairStates.SingleAsync(
                    s => s.ChapterId == chapter.Id,
                    ct
                );
            row.FailureCount += 1;
            row.LastAttemptUtc = DateTime.UtcNow;
            row.ArchiveFingerprint = "newer-fingerprint";
            await writerContext.SaveChangesAsync(ct);
        };

        LegacyColorRepairStateService stateService = new(readerContext);
        Assert.Null(await stateService.TryClaimAsync(chapter.Id, Fingerprint, ct));
        Assert.Equal(1, interceptor.TriggerCount);

        // The claim never landed and the newer backoff survived untouched.
        readerContext.ChangeTracker.Clear();
        ChapterLegacyColorRepairState state = await readerContext
            .ChapterLegacyColorRepairStates.AsNoTracking()
            .SingleAsync(s => s.ChapterId == chapter.Id, ct);
        Assert.Equal(ChapterLegacyColorRepairStatus.Failed, state.Status);
        Assert.Equal(2, state.FailureCount);
        Assert.Equal("newer-fingerprint", state.ArchiveFingerprint);
        Assert.Null(state.ClaimToken);
    }

    // ------------------------------------------------------------------
    // Failure recording and release
    // ------------------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task FailAttemptAsync_RecordsTheFailureAndConsumesTheClaim()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        LegacyColorRepairStateService stateService = CreateStateService();
        Chapter chapter = await SeedChapterAsync(ct: ct);
        string? token = await stateService.TryClaimAsync(chapter.Id, Fingerprint, ct);
        Assert.NotNull(token);

        // A wrong token fences the write out entirely.
        Assert.False(
            await stateService.FailAttemptAsync(chapter.Id, "wrong-token", Fingerprint, "boom", ct)
        );
        ChapterLegacyColorRepairState untouched = await ReadStateAsync(chapter.Id, ct);
        Assert.Equal(ChapterLegacyColorRepairStatus.Claimed, untouched.Status);
        Assert.Equal(token, untouched.ClaimToken);

        Assert.True(
            await stateService.FailAttemptAsync(
                chapter.Id,
                token!,
                Fingerprint,
                "decoder failed",
                ct
            )
        );
        ChapterLegacyColorRepairState state = await ReadStateAsync(chapter.Id, ct);
        Assert.Equal(ChapterLegacyColorRepairStatus.Failed, state.Status);
        Assert.Equal(1, state.FailureCount);
        Assert.Null(state.ClaimToken);
        Assert.Null(state.ClaimExpiresUtc);
        Assert.Equal("decoder failed", state.LastFailureMessage);
        Assert.Equal(Fingerprint, state.ArchiveFingerprint);
        Assert.Null(state.ResultSummary);
        Assert.NotNull(state.LastAttemptUtc);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ReleaseClaimAsync_OnlyReleasesTheCallersOwnClaim()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        LegacyColorRepairStateService stateService = CreateStateService();
        Chapter chapter = await SeedChapterAsync(ct: ct);
        string? token = await stateService.TryClaimAsync(chapter.Id, Fingerprint, ct);
        Assert.NotNull(token);

        // Another holder's token leaves the claim alone.
        await stateService.ReleaseClaimAsync(chapter.Id, "somebody-elses-token", ct);
        Assert.NotNull(await ReadStateOrNullAsync(chapter.Id, ct));

        await stateService.ReleaseClaimAsync(chapter.Id, token!, ct);
        Assert.Null(await ReadStateOrNullAsync(chapter.Id, ct));

        // A consumed claim (the row is gone, or the state completed) is never resurrected.
        string? secondToken = await stateService.TryClaimAsync(chapter.Id, Fingerprint, ct);
        Assert.NotNull(secondToken);
        await stateService.CompleteAnalysisAsync(
            chapter.Id,
            secondToken!,
            [],
            Fingerprint,
            "done",
            ct
        );
        await stateService.ReleaseClaimAsync(chapter.Id, secondToken!, ct);
        ChapterLegacyColorRepairState state = await ReadStateAsync(chapter.Id, ct);
        Assert.Equal(ChapterLegacyColorRepairStatus.Completed, state.Status);
    }

    // ------------------------------------------------------------------
    // Analysis persistence
    // ------------------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task PersistAnalysisAsync_ReplacesThePageRowsAndConsumesTheClaim()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        LegacyColorRepairStateService stateService = CreateStateService();
        Chapter chapter = await SeedChapterAsync(ct: ct);

        string? firstToken = await stateService.TryClaimAsync(chapter.Id, Fingerprint, ct);
        Assert.NotNull(firstToken);
        Assert.True(
            await stateService.PersistAnalysisAsync(
                chapter.Id,
                firstToken!,
                [
                    BuildPage(chapter.Id, 0, LegacyColorRepairPageOutcome.Clean),
                    BuildPage(chapter.Id, 1, LegacyColorRepairPageOutcome.Clean),
                ],
                Fingerprint,
                ct
            )
        );

        ChapterLegacyColorRepairState state = await ReadStateAsync(chapter.Id, ct);
        Assert.Equal(ChapterLegacyColorRepairStatus.AnalysisComplete, state.Status);
        Assert.Null(state.ClaimToken);
        Assert.Null(state.ClaimExpiresUtc);
        Assert.Equal(Fingerprint, state.ArchiveFingerprint);
        Assert.Equal(2, await CountPagesAsync(chapter.Id, ct));

        // A re-analysis supersedes the previous page rows entirely. It reaches a fresh claim
        // only after the orchestrator discarded the AnalysisComplete state (the stale
        // fingerprint/version path): TryClaimAsync itself never claims AnalysisComplete.
        Assert.True(await stateService.DiscardStaleAnalysisAsync(chapter.Id, ct));
        string? secondToken = await stateService.TryClaimAsync(chapter.Id, Fingerprint, ct);
        Assert.NotNull(secondToken);
        Assert.True(
            await stateService.PersistAnalysisAsync(
                chapter.Id,
                secondToken!,
                [BuildPage(chapter.Id, 7, LegacyColorRepairPageOutcome.SuspectSettingsInferred)],
                Fingerprint,
                ct
            )
        );
        List<ChapterLegacyColorRepairPage> pages = await _context
            .ChapterLegacyColorRepairPages.AsNoTracking()
            .Where(p => p.ChapterId == chapter.Id)
            .ToListAsync(ct);
        ChapterLegacyColorRepairPage only = Assert.Single(pages);
        Assert.Equal(7, only.PageIndex);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task PersistAnalysisAsync_StaleClaimToken_CannotPersistAndRollsBack()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        LegacyColorRepairStateService stateService = CreateStateService();
        Chapter chapter = await SeedChapterAsync(ct: ct);
        string? token = await stateService.TryClaimAsync(chapter.Id, Fingerprint, ct);
        Assert.NotNull(token);

        // A concurrent transition replaces the claim token underneath the analyst.
        await using ApplicationDbContext thiefContext = _testDb.CreateContext();
        ChapterLegacyColorRepairState stolen =
            await thiefContext.ChapterLegacyColorRepairStates.SingleAsync(
                s => s.ChapterId == chapter.Id,
                ct
            );
        stolen.ClaimToken = "concurrent-winner";
        await thiefContext.SaveChangesAsync(ct);

        Assert.False(
            await stateService.PersistAnalysisAsync(
                chapter.Id,
                token!,
                [BuildPage(chapter.Id, 0, LegacyColorRepairPageOutcome.Clean)],
                Fingerprint,
                ct
            )
        );

        // The fenced write rolled back: no page row was inserted for the stale analyst.
        Assert.Equal(0, await CountPagesAsync(chapter.Id, ct));
        ChapterLegacyColorRepairState state = await ReadStateAsync(chapter.Id, ct);
        Assert.Equal(ChapterLegacyColorRepairStatus.Claimed, state.Status);
        Assert.Equal("concurrent-winner", state.ClaimToken);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CompleteAnalysisAsync_RecordsTheSummaryAndCompletes()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        LegacyColorRepairStateService stateService = CreateStateService();
        Chapter chapter = await SeedChapterAsync(ct: ct);
        string? token = await stateService.TryClaimAsync(chapter.Id, Fingerprint, ct);
        Assert.NotNull(token);

        Assert.True(
            await stateService.CompleteAnalysisAsync(
                chapter.Id,
                token!,
                [BuildPage(chapter.Id, 0, LegacyColorRepairPageOutcome.Clean)],
                Fingerprint,
                "analysed 1 page(s); all clean",
                ct
            )
        );

        ChapterLegacyColorRepairState state = await ReadStateAsync(chapter.Id, ct);
        Assert.Equal(ChapterLegacyColorRepairStatus.Completed, state.Status);
        Assert.NotNull(state.CompletedAtUtc);
        Assert.Equal("analysed 1 page(s); all clean", state.ResultSummary);
        Assert.Null(state.ClaimToken);
        Assert.Equal(Fingerprint, state.ArchiveFingerprint);
    }

    // ------------------------------------------------------------------
    // Queueing and the repair-execution contract
    // ------------------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MarkQueuedAsync_MovesOnlyInferredPagesAndCompletesOnce()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        LegacyColorRepairStateService stateService = CreateStateService();
        Chapter chapter = await SeedChapterAsync(ct: ct);
        string? token = await stateService.TryClaimAsync(chapter.Id, Fingerprint, ct);
        Assert.NotNull(token);
        Assert.True(
            await stateService.PersistAnalysisAsync(
                chapter.Id,
                token!,
                [
                    BuildPage(chapter.Id, 0, LegacyColorRepairPageOutcome.SuspectSettingsInferred),
                    BuildPage(chapter.Id, 1, LegacyColorRepairPageOutcome.Clean),
                    BuildPage(chapter.Id, 2, LegacyColorRepairPageOutcome.Repaired),
                ],
                Fingerprint,
                ct
            )
        );

        Assert.True(await stateService.MarkQueuedAsync(chapter.Id, claimToken: null, ct));

        ChapterLegacyColorRepairState state = await ReadStateAsync(chapter.Id, ct);
        Assert.Equal(ChapterLegacyColorRepairStatus.Completed, state.Status);
        Assert.NotNull(state.CompletedAtUtc);

        Dictionary<int, LegacyColorRepairPageOutcome> outcomes = await ReadOutcomesAsync(
            chapter.Id,
            ct
        );
        Assert.Equal(LegacyColorRepairPageOutcome.Queued, outcomes[0]);
        Assert.Equal(LegacyColorRepairPageOutcome.Clean, outcomes[1]);
        Assert.Equal(LegacyColorRepairPageOutcome.Repaired, outcomes[2]);

        // The transition is conditional: a second call finds no AnalysisComplete state.
        Assert.False(await stateService.MarkQueuedAsync(chapter.Id, claimToken: null, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MarkQueuedAsync_WithoutAnAnalysisCompleteState_DoesNothing()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        LegacyColorRepairStateService stateService = CreateStateService();
        Chapter chapter = await SeedChapterAsync(ct: ct);

        Assert.False(await stateService.MarkQueuedAsync(chapter.Id, claimToken: null, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MarkRepairedAsync_MovesQueuedAndInferredPagesAndRecordsTheSummary()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        LegacyColorRepairStateService stateService = CreateStateService();
        Chapter chapter = await SeedChapterAsync(ct: ct);
        string? token = await stateService.TryClaimAsync(chapter.Id, Fingerprint, ct);
        Assert.NotNull(token);
        Assert.True(
            await stateService.CompleteAnalysisAsync(
                chapter.Id,
                token!,
                [
                    BuildPage(
                        chapter.Id,
                        0,
                        LegacyColorRepairPageOutcome.Queued,
                        "001.png",
                        "001.avif"
                    ),
                    BuildPage(
                        chapter.Id,
                        1,
                        LegacyColorRepairPageOutcome.SuspectSettingsInferred,
                        "002.png",
                        "002.avif"
                    ),
                    BuildPage(
                        chapter.Id,
                        2,
                        LegacyColorRepairPageOutcome.Clean,
                        "003.png",
                        "003.avif"
                    ),
                    BuildPage(
                        chapter.Id,
                        3,
                        LegacyColorRepairPageOutcome.Failed,
                        "004.png",
                        "004.avif"
                    ),
                ],
                Fingerprint,
                "queued",
                ct
            )
        );

        await ((ILegacyColorRepairStateService)stateService).MarkRepairedAsync(
            chapter.Id,
            ["001.avif", "002.avif", "003.avif", "004.avif"],
            "new-fingerprint",
            ct
        );

        Dictionary<int, LegacyColorRepairPageOutcome> outcomes = await ReadOutcomesAsync(
            chapter.Id,
            ct
        );
        // Only the Queued and SuspectSettingsInferred pages move; Clean and Failed stay.
        Assert.Equal(LegacyColorRepairPageOutcome.Repaired, outcomes[0]);
        Assert.Equal(LegacyColorRepairPageOutcome.Repaired, outcomes[1]);
        Assert.Equal(LegacyColorRepairPageOutcome.Clean, outcomes[2]);
        Assert.Equal(LegacyColorRepairPageOutcome.Failed, outcomes[3]);

        ChapterLegacyColorRepairState state = await ReadStateAsync(chapter.Id, ct);
        Assert.Equal(ChapterLegacyColorRepairStatus.Completed, state.Status);
        Assert.Equal("Repaired 2 page(s) via the legacy color-route repair.", state.ResultSummary);
        Assert.Equal("new-fingerprint", state.ArchiveFingerprint);
        Assert.Null(state.ClaimToken);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MarkRepairedAsync_WithoutAFingerprint_LeavesTheRecordedOne()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        LegacyColorRepairStateService stateService = CreateStateService();
        Chapter chapter = await SeedChapterAsync(ct: ct);
        string? token = await stateService.TryClaimAsync(chapter.Id, Fingerprint, ct);
        Assert.NotNull(token);
        Assert.True(
            await stateService.CompleteAnalysisAsync(
                chapter.Id,
                token!,
                [
                    BuildPage(
                        chapter.Id,
                        0,
                        LegacyColorRepairPageOutcome.Queued,
                        "001.png",
                        "001.avif"
                    ),
                ],
                Fingerprint,
                "queued",
                ct
            )
        );

        await ((ILegacyColorRepairStateService)stateService).MarkRepairedAsync(
            chapter.Id,
            ["001.avif"],
            null,
            ct
        );

        ChapterLegacyColorRepairState state = await ReadStateAsync(chapter.Id, ct);
        Assert.Equal(Fingerprint, state.ArchiveFingerprint);
        Assert.Equal(
            LegacyColorRepairPageOutcome.Repaired,
            (await ReadOutcomesAsync(chapter.Id, ct))[0]
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MarkRepairedAsync_WithoutAStateRow_CreatesTheCompletedDecision()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        LegacyColorRepairStateService stateService = CreateStateService();
        Chapter chapter = await SeedChapterAsync(ct: ct);

        await ((ILegacyColorRepairStateService)stateService).MarkRepairedAsync(
            chapter.Id,
            ["001.avif"],
            "fingerprint-xyz",
            ct
        );

        ChapterLegacyColorRepairState state = await ReadStateAsync(chapter.Id, ct);
        Assert.Equal(ChapterLegacyColorRepairStatus.Completed, state.Status);
        Assert.Equal(LegacyColorRepairConstants.AlgorithmVersion, state.AlgorithmVersion);
        Assert.Equal("fingerprint-xyz", state.ArchiveFingerprint);
        Assert.NotNull(state.CompletedAtUtc);
        Assert.Null(state.ClaimToken);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MarkFailedAsync_MovesMatchingPagesAndKeepsTheStateCompleted()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        LegacyColorRepairStateService stateService = CreateStateService();
        Chapter chapter = await SeedChapterAsync(ct: ct);
        string? token = await stateService.TryClaimAsync(chapter.Id, Fingerprint, ct);
        Assert.NotNull(token);
        // Truncate to whole microseconds: PostgreSQL's timestamp column stores microsecond
        // precision, so a pin with sub-microsecond ticks would read back unequal on that provider.
        DateTime completedAt = new DateTime(
            DateTime.UtcNow.AddMinutes(-1).Ticks / 10 * 10,
            DateTimeKind.Utc
        );
        Assert.True(
            await stateService.CompleteAnalysisAsync(
                chapter.Id,
                token!,
                [
                    BuildPage(
                        chapter.Id,
                        0,
                        LegacyColorRepairPageOutcome.Queued,
                        "001.png",
                        "001.avif"
                    ),
                    BuildPage(
                        chapter.Id,
                        1,
                        LegacyColorRepairPageOutcome.SuspectSettingsInferred,
                        "002.png",
                        "002.avif"
                    ),
                    BuildPage(
                        chapter.Id,
                        2,
                        LegacyColorRepairPageOutcome.Repaired,
                        "003.png",
                        "003.avif"
                    ),
                ],
                Fingerprint,
                "queued",
                ct
            )
        );
        // Pin CompletedAtUtc so the test can prove MarkFailed leaves the settled decision
        // untouched, and leave a stale claim behind so the test can prove MarkFailed clears it.
        ChapterLegacyColorRepairState pinned =
            await _context.ChapterLegacyColorRepairStates.SingleAsync(
                s => s.ChapterId == chapter.Id,
                ct
            );
        pinned.CompletedAtUtc = completedAt;
        pinned.ClaimToken = "stale-leftover-claim";
        pinned.ClaimExpiresUtc = DateTime.UtcNow.AddMinutes(5);
        await _context.SaveChangesAsync(ct);

        await ((ILegacyColorRepairStateService)stateService).MarkFailedAsync(
            chapter.Id,
            ["001.avif", "002.avif", "003.avif"],
            "encoder exploded",
            ct
        );

        Dictionary<int, LegacyColorRepairPageOutcome> outcomes = await ReadOutcomesAsync(
            chapter.Id,
            ct
        );
        Assert.Equal(LegacyColorRepairPageOutcome.Failed, outcomes[0]);
        Assert.Equal(LegacyColorRepairPageOutcome.Failed, outcomes[1]);
        // A Repaired page is not re-failed by a stale repair report.
        Assert.Equal(LegacyColorRepairPageOutcome.Repaired, outcomes[2]);

        List<ChapterLegacyColorRepairPage> pages = await _context
            .ChapterLegacyColorRepairPages.AsNoTracking()
            .Where(p => p.ChapterId == chapter.Id)
            .ToListAsync(ct);
        Assert.All(pages.Where(p => p.Outcome == LegacyColorRepairPageOutcome.Failed), p =>
            Assert.Equal("encoder exploded", p.FailureMessage)
        );

        // The chapter state deliberately stays Completed: a failed repair must not re-trigger
        // the inference loop. The state row records why the repair failed, and any leftover
        // claim is dropped so a stale repair report cannot resurrect one.
        ChapterLegacyColorRepairState state = await ReadStateAsync(chapter.Id, ct);
        Assert.Equal(ChapterLegacyColorRepairStatus.Completed, state.Status);
        Assert.Equal(completedAt, state.CompletedAtUtc);
        Assert.Equal("encoder exploded", state.LastFailureMessage);
        Assert.Equal("Repair failed: encoder exploded", state.ResultSummary);
        Assert.Null(state.ClaimToken);
        Assert.Null(state.ClaimExpiresUtc);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MarkFailedAsync_FromALiveClaim_SettlesTheStateCompletedAndDropsTheClaim()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        LegacyColorRepairStateService stateService = CreateStateService();
        Chapter chapter = await SeedChapterAsync(ct: ct);
        string? token = await stateService.TryClaimAsync(chapter.Id, Fingerprint, ct);
        Assert.NotNull(token);

        // The repair failed while the chapter still held a live claim — the claim was never
        // consumed by an analysis: the page is Queued and the state is Claimed.
        _context.ChapterLegacyColorRepairPages.Add(
            BuildPage(chapter.Id, 0, LegacyColorRepairPageOutcome.Queued, "001.png", "001.avif")
        );
        await _context.SaveChangesAsync(ct);

        await ((ILegacyColorRepairStateService)stateService).MarkFailedAsync(
            chapter.Id,
            ["001.avif"],
            "analysis exploded",
            ct
        );

        // The state cannot stay Claimed: an expired claim would re-trigger the analysis loop,
        // so the failure settles it as Completed and drops the claim with it.
        ChapterLegacyColorRepairState state = await ReadStateAsync(chapter.Id, ct);
        Assert.Equal(ChapterLegacyColorRepairStatus.Completed, state.Status);
        Assert.NotNull(state.CompletedAtUtc);
        Assert.Equal("analysis exploded", state.LastFailureMessage);
        Assert.Equal("Repair failed: analysis exploded", state.ResultSummary);
        Assert.Null(state.ClaimToken);
        Assert.Null(state.ClaimExpiresUtc);

        Assert.Equal(
            LegacyColorRepairPageOutcome.Failed,
            (await ReadOutcomesAsync(chapter.Id, ct))[0]
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MarkFailedAsync_FromAnalysisComplete_SettlesTheStateCompleted()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        LegacyColorRepairStateService stateService = CreateStateService();
        Chapter chapter = await SeedChapterAsync(ct: ct);
        string? token = await stateService.TryClaimAsync(chapter.Id, Fingerprint, ct);
        Assert.NotNull(token);
        Assert.True(
            await stateService.PersistAnalysisAsync(
                chapter.Id,
                token!,
                [
                    BuildPage(
                        chapter.Id,
                        0,
                        LegacyColorRepairPageOutcome.SuspectSettingsInferred,
                        "001.png",
                        "001.avif"
                    ),
                ],
                Fingerprint,
                ct
            )
        );

        // The analysis persisted but the queueing step failed: the state is AnalysisComplete
        // and a reconciliation pass would otherwise retry the enqueue for ever.
        await ((ILegacyColorRepairStateService)stateService).MarkFailedAsync(
            chapter.Id,
            ["001.avif"],
            "enqueue exploded",
            ct
        );

        ChapterLegacyColorRepairState state = await ReadStateAsync(chapter.Id, ct);
        Assert.Equal(ChapterLegacyColorRepairStatus.Completed, state.Status);
        Assert.NotNull(state.CompletedAtUtc);
        Assert.Equal("enqueue exploded", state.LastFailureMessage);
        Assert.Equal("Repair failed: enqueue exploded", state.ResultSummary);
        Assert.Null(state.ClaimToken);
        Assert.Null(state.ClaimExpiresUtc);

        Assert.Equal(
            LegacyColorRepairPageOutcome.Failed,
            (await ReadOutcomesAsync(chapter.Id, ct))[0]
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MarkFailedAsync_TruncatesOverlongFailureMessages()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        LegacyColorRepairStateService stateService = CreateStateService();
        Chapter chapter = await SeedChapterAsync(ct: ct);
        string? token = await stateService.TryClaimAsync(chapter.Id, Fingerprint, ct);
        Assert.NotNull(token);
        Assert.True(
            await stateService.CompleteAnalysisAsync(
                chapter.Id,
                token!,
                [
                    BuildPage(
                        chapter.Id,
                        0,
                        LegacyColorRepairPageOutcome.Queued,
                        "001.png",
                        "001.avif"
                    ),
                ],
                Fingerprint,
                "queued",
                ct
            )
        );

        await ((ILegacyColorRepairStateService)stateService).MarkFailedAsync(
            chapter.Id,
            ["001.avif"],
            new string('x', 1500),
            ct
        );

        ChapterLegacyColorRepairPage page = await _context
            .ChapterLegacyColorRepairPages.AsNoTracking()
            .SingleAsync(p => p.ChapterId == chapter.Id, ct);
        Assert.NotNull(page.FailureMessage);
        Assert.Equal(1000, page.FailureMessage!.Length);

        // The state row records the same truncated failure, both in LastFailureMessage and in
        // the "Repair failed: ..." summary (the 15-character prefix leaves 985 message
        // characters inside the 1000-character cap).
        ChapterLegacyColorRepairState state = await ReadStateAsync(chapter.Id, ct);
        Assert.NotNull(state.LastFailureMessage);
        Assert.Equal(1000, state.LastFailureMessage!.Length);
        Assert.Equal("Repair failed: " + new string('x', 985), state.ResultSummary);
        Assert.Equal(1000, state.ResultSummary!.Length);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeleteChapter_CascadesTheServiceWrittenRepairRows()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        LegacyColorRepairStateService stateService = CreateStateService();
        Chapter chapter = await SeedChapterAsync(ct: ct);
        string? token = await stateService.TryClaimAsync(chapter.Id, Fingerprint, ct);
        Assert.NotNull(token);
        Assert.True(
            await stateService.PersistAnalysisAsync(
                chapter.Id,
                token!,
                [BuildPage(chapter.Id, 0, LegacyColorRepairPageOutcome.Clean)],
                Fingerprint,
                ct
            )
        );

        // Delete through a context that does not track the dependents, so the database cascade
        // — not EF client-side cascade — is what removes them.
        await using ApplicationDbContext deleter = _testDb.CreateContext();
        Chapter tracked = await deleter.Chapters.SingleAsync(c => c.Id == chapter.Id, ct);
        deleter.Chapters.Remove(tracked);
        await deleter.SaveChangesAsync(ct);

        await using ApplicationDbContext verifier = _testDb.CreateContext();
        Assert.Equal(
            0,
            await verifier.ChapterLegacyColorRepairStates.CountAsync(
                s => s.ChapterId == chapter.Id,
                ct
            )
        );
        Assert.Equal(
            0,
            await verifier.ChapterLegacyColorRepairPages.CountAsync(
                p => p.ChapterId == chapter.Id,
                ct
            )
        );
    }

    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    private async Task<Chapter> SeedChapterAsync(
        bool isUpscaled = true,
        string? upscaledLibraryPath = "/upscaled",
        string tag = "chapter",
        CancellationToken ct = default
    )
    {
        string unique = Guid.NewGuid().ToString("N");
        Library library = new()
        {
            Name = $"Library {unique}",
            NotUpscaledLibraryPath = "/regular",
            UpscaledLibraryPath = upscaledLibraryPath,
        };
        Manga manga = new() { PrimaryTitle = $"Manga {unique}", Library = library };
        Chapter chapter = new()
        {
            FileName = $"{tag}.cbz",
            RelativePath = $"Manga {unique}/{tag}.cbz",
            Manga = manga,
            IsUpscaled = isUpscaled,
        };
        _context.Chapters.Add(chapter);
        await _context.SaveChangesAsync(ct);
        return chapter;
    }

    private async Task SetSyncStatusAsync(
        int chapterId,
        ChapterUpscaleSyncStatus status,
        CancellationToken ct
    )
    {
        ChapterUpscaleSyncState? state =
            await _context.ChapterUpscaleSyncStates.FirstOrDefaultAsync(
                s => s.ChapterId == chapterId,
                ct
            );
        if (state is null)
        {
            _context.ChapterUpscaleSyncStates.Add(
                new ChapterUpscaleSyncState { ChapterId = chapterId, Status = status }
            );
        }
        else
        {
            state.Status = status;
        }

        await _context.SaveChangesAsync(ct);
    }

    private async Task SeedRepairStateAsync(
        int chapterId,
        ChapterLegacyColorRepairStatus status,
        int AlgorithmVersion = LegacyColorRepairConstants.AlgorithmVersion,
        string? ArchiveFingerprint = null,
        string? ClaimToken = null,
        DateTime? ClaimExpiresUtc = null,
        int FailureCount = 0,
        DateTime? LastAttemptUtc = null,
        CancellationToken ct = default
    )
    {
        ChapterLegacyColorRepairState? existing =
            await _context.ChapterLegacyColorRepairStates.FirstOrDefaultAsync(
                s => s.ChapterId == chapterId,
                ct
            );
        if (existing is not null)
        {
            _context.ChapterLegacyColorRepairStates.Remove(existing);
            await _context.SaveChangesAsync(ct);
        }

        _context.ChapterLegacyColorRepairStates.Add(
            new ChapterLegacyColorRepairState
            {
                ChapterId = chapterId,
                Status = status,
                AlgorithmVersion = AlgorithmVersion,
                ArchiveFingerprint = ArchiveFingerprint,
                ClaimToken = ClaimToken,
                ClaimExpiresUtc = ClaimExpiresUtc,
                FailureCount = FailureCount,
                LastAttemptUtc = LastAttemptUtc,
            }
        );
        await _context.SaveChangesAsync(ct);
    }

    private static ChapterLegacyColorRepairPage BuildPage(
        int chapterId,
        int pageIndex,
        LegacyColorRepairPageOutcome outcome,
        string sourceEntryName = "source.png",
        string outputEntryName = "output.avif"
    ) =>
        new()
        {
            ChapterId = chapterId,
            PageIndex = pageIndex,
            SourceEntryName = sourceEntryName,
            OutputEntryName = outputEntryName,
            Outcome = outcome,
        };

    private async Task<ChapterLegacyColorRepairState?> ReadStateOrNullAsync(
        int chapterId,
        CancellationToken ct
    )
    {
        _context.ChangeTracker.Clear();
        return await _context
            .ChapterLegacyColorRepairStates.AsNoTracking()
            .FirstOrDefaultAsync(s => s.ChapterId == chapterId, ct);
    }

    private async Task<ChapterLegacyColorRepairState> ReadStateAsync(
        int chapterId,
        CancellationToken ct
    )
    {
        ChapterLegacyColorRepairState? state = await ReadStateOrNullAsync(chapterId, ct);
        return state
            ?? throw new InvalidOperationException($"No repair state for chapter {chapterId}.");
    }

    private async Task<int> CountPagesAsync(int chapterId, CancellationToken ct)
    {
        _context.ChangeTracker.Clear();
        return await _context.ChapterLegacyColorRepairPages.CountAsync(
            p => p.ChapterId == chapterId,
            ct
        );
    }

    private async Task<Dictionary<int, LegacyColorRepairPageOutcome>> ReadOutcomesAsync(
        int chapterId,
        CancellationToken ct
    )
    {
        _context.ChangeTracker.Clear();
        List<ChapterLegacyColorRepairPage> pages = await _context
            .ChapterLegacyColorRepairPages.AsNoTracking()
            .Where(p => p.ChapterId == chapterId)
            .ToListAsync(ct);
        return pages.ToDictionary(p => p.PageIndex, p => p.Outcome);
    }

    /// <summary>
    ///     Fires once — before the first fenced UPDATE against the repair-state table executes —
    ///     so a test can record a newer failure in the window between TryClaimAsync's observation
    ///     read and its conditional update: the race the Failed branch's field fence closes.
    /// </summary>
    private sealed class NewerFailureInterceptor : DbCommandInterceptor
    {
        private int _fired;

        internal Func<Task>? OnBeforeFencedUpdate { get; set; }

        internal int TriggerCount => Volatile.Read(ref _fired);

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            // Only the fenced claim UPDATE fires the handler: the seeding INSERTs into the same
            // table run before the handler is armed and must not consume the one-shot trigger.
            if (
                command
                    .CommandText.AsSpan()
                    .TrimStart()
                    .StartsWith("UPDATE", StringComparison.OrdinalIgnoreCase)
                && command.CommandText.Contains(
                    "ChapterLegacyColorRepairStates",
                    StringComparison.Ordinal
                )
                && Interlocked.Exchange(ref _fired, 1) == 0
            )
            {
                Func<Task>? handler = OnBeforeFencedUpdate;
                if (handler is not null)
                {
                    await handler();
                }
            }

            return result;
        }
    }
}
