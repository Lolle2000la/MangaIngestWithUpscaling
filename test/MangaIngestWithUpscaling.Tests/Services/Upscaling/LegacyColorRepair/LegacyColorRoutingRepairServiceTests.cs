using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.RepairServices;
using MangaIngestWithUpscaling.Services.Upscaling.LegacyColorRepair;
using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling.LegacyColorRepair;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.Upscaling.LegacyColorRepair;

/// <summary>
/// Behaviour of <see cref="LegacyColorRoutingRepairService" /> against the real
/// <see cref="LegacyColorRepairAnalyzer" /> and real tiny CBZ archives: the per-pair verdicts
/// (clean / unknown / inferred), the single forced <see cref="RepairUpscaleTask" /> with its
/// payload, the crash reconciliation from a persisted AnalysisComplete state, the failure
/// backoff for corrupt archives, the changed-archive claim release, the preprocessing-override
/// downgrade and the two-concurrent-runs idempotence.
/// </summary>
public class LegacyColorRoutingRepairServiceTests : IAsyncDisposable
{
    private readonly TestDatabaseHelper.TestDbContext _testDb;
    private readonly ApplicationDbContext _context;
    private readonly string _tempRoot;
    private readonly IUpscalerJsonHandlingService _markerReader;
    private readonly UpscalerConfig _config;
    private readonly RecordingTaskQueue _taskQueue;

    public LegacyColorRoutingRepairServiceTests()
    {
        _testDb = TestDatabaseHelper.CreateDatabase();
        _context = _testDb.Context;
        _tempRoot = Directory.CreateTempSubdirectory("miwu-legacy-routing").FullName;
        // Default: no marker in any archive.
        _markerReader = Substitute.For<IUpscalerJsonHandlingService>();
        _markerReader
            .ReadUpscalerMarkerAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new UpscalerMarkerReadResult(UpscalerMarkerReadStatus.NotFound, null));
        _config = new UpscalerConfig();
        _taskQueue = new RecordingTaskQueue();
    }

    public async ValueTask DisposeAsync()
    {
        await _testDb.DisposeAsync();
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    private LegacyColorRoutingRepairService CreateService(
        ApplicationDbContext? context = null,
        IUpscaler? upscaler = null,
        ITaskQueue? taskQueue = null
    )
    {
        ApplicationDbContext ctx = context ?? _context;
        return new LegacyColorRoutingRepairService(
            ctx,
            new LegacyColorRepairStateService(ctx),
            new LegacyColorRepairAnalyzer(
                _markerReader,
                Options.Create(_config),
                NullLogger<LegacyColorRepairAnalyzer>.Instance
            ),
            upscaler ?? Substitute.For<IPreprocessingOverrideUpscaler>(),
            Options.Create(_config),
            taskQueue ?? _taskQueue,
            NullLogger<LegacyColorRoutingRepairService>.Instance
        );
    }

    // ------------------------------------------------------------------
    // Verdicts and the forced repair payload
    // ------------------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RunAsync_CleanColorPair_NoRepairTaskAndCleanPages()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        LegacyColorRepairTestSupport.SeededChapterPair pair =
            await LegacyColorRepairTestSupport.SeedChapterPairAsync(_context, _tempRoot, "clean");
        LegacyColorRepairTestSupport.WritePair(
            pair,
            [("001.png", LegacyColorRepairTestSupport.CreateColorCheckerboardPng(64, 64))],
            [("001.jpg", LegacyColorRepairTestSupport.CreateColorJpeg(64, 64))]
        );

        await CreateService().RunAsync(pair.Chapter.Id, ct);

        // A colour source resolves clean without a repair; the state settles as completed.
        Assert.Empty(_taskQueue.Enqueued);
        ChapterLegacyColorRepairState state = await ReadStateAsync(pair.Chapter.Id, ct);
        Assert.Equal(ChapterLegacyColorRepairStatus.Completed, state.Status);
        Assert.Equal("analysed 1 page(s); all clean", state.ResultSummary);
        ChapterLegacyColorRepairPage page = Assert.Single(
            await ReadPagesAsync(pair.Chapter.Id, ct)
        );
        Assert.Equal(LegacyColorRepairPageOutcome.Clean, page.Outcome);
        Assert.Equal("001.png", page.SourceEntryName);
        Assert.Equal("001.jpg", page.OutputEntryName);
        Assert.False(page.SourceIsGrayscale);

        // A repeat run is a no-op: the settled decision is terminal for this pair.
        await CreateService().RunAsync(pair.Chapter.Id, ct);
        Assert.Empty(_taskQueue.Enqueued);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RunAsync_SuspectUnknownSettings_NoRepairTaskAndUnknownPage()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        LegacyColorRepairTestSupport.SeededChapterPair pair =
            await LegacyColorRepairTestSupport.SeedChapterPairAsync(_context, _tempRoot, "unknown");
        // A marker whose scale (1) contradicts the 2x geometry and whose PNG format contradicts
        // the JPEG output: the analyzer refuses to infer and reports the page unknown.
        SetMarkerFound(LegacyColorRepairTestSupport.LegacyMarker(1, CompressionFormat.Png, 80));
        LegacyColorRepairTestSupport.WritePair(
            pair,
            [("001.png", LegacyColorRepairTestSupport.CreateGraySharpPng(64, 64))],
            [("001.jpg", LegacyColorRepairTestSupport.CreateColorJpeg(64, 64))]
        );

        await CreateService().RunAsync(pair.Chapter.Id, ct);

        Assert.Empty(_taskQueue.Enqueued);
        ChapterLegacyColorRepairState state = await ReadStateAsync(pair.Chapter.Id, ct);
        Assert.Equal(ChapterLegacyColorRepairStatus.Completed, state.Status);
        ChapterLegacyColorRepairPage page = Assert.Single(
            await ReadPagesAsync(pair.Chapter.Id, ct)
        );
        Assert.Equal(LegacyColorRepairPageOutcome.SuspectSettingsUnknown, page.Outcome);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RunAsync_SuspectInferred_EnqueuesExactlyOneForcedRepair()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        LegacyColorRepairTestSupport.SeededChapterPair pair =
            await LegacyColorRepairTestSupport.SeedChapterPairAsync(
                _context,
                _tempRoot,
                "inferred"
            );
        SetMarkerFound(LegacyColorRepairTestSupport.LegacyMarker(2, CompressionFormat.Jpg, 90));
        LegacyColorRepairTestSupport.WritePair(
            pair,
            [("001.png", LegacyColorRepairTestSupport.CreateGraySharpPng(200, 100))],
            [("001.jpg", LegacyColorRepairTestSupport.CreateColorJpeg(400, 200))]
        );
        string fingerprint = pair.CurrentPairFingerprint;

        await CreateService().RunAsync(pair.Chapter.Id, ct);

        // Exactly one forced repair task, carrying the inferred pages and settings.
        RepairUpscaleTask repair = Assert.Single(_taskQueue.Enqueued.OfType<RepairUpscaleTask>());
        Assert.Equal(pair.Chapter.Id, repair.ChapterId);
        Assert.Equal(0, repair.UpscalerProfileId);
        Assert.Equal(pair.Chapter.FileName, repair.FriendlyEntryName);
        ForcedRepairPage forcedPage = Assert.Single(repair.ForcedPages);
        Assert.Equal("001.png", forcedPage.SourceEntryName);
        Assert.Equal("001.jpg", forcedPage.OutputEntryName);
        ForcedRepairSettings? forced = repair.ForcedSettings;
        Assert.NotNull(forced);
        Assert.Equal(ScaleFactor.TwoX, forced.ScaleFactor);
        Assert.Equal(CompressionFormat.Jpg, forced.CompressionFormat);
        Assert.Equal(90, forced.Quality);
        Assert.Equal(LegacyColorRepairQualityProvenance.MarkerRoot, forced.QualityProvenance);
        Assert.Null(forced.MaxDimension);
        Assert.False(forced.EnableSmartDownscale);
        Assert.Equal(_config.GrayscaleDetectionThreshold, forced.GrayscaleDetectionThreshold);
        Assert.Equal(fingerprint, forced.ArchiveFingerprint);

        // The persisted analysis moved the inferred page to queued and completed the chapter.
        ChapterLegacyColorRepairState state = await ReadStateAsync(pair.Chapter.Id, ct);
        Assert.Equal(ChapterLegacyColorRepairStatus.Completed, state.Status);
        ChapterLegacyColorRepairPage page = Assert.Single(
            await ReadPagesAsync(pair.Chapter.Id, ct)
        );
        Assert.Equal(LegacyColorRepairPageOutcome.Queued, page.Outcome);

        // A repeat run does not enqueue a second repair.
        await CreateService().RunAsync(pair.Chapter.Id, ct);
        Assert.Single(_taskQueue.Enqueued.OfType<RepairUpscaleTask>());
    }

    // ------------------------------------------------------------------
    // Crash reconciliation
    // ------------------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RunAsync_AnalysisCompleteCrash_EnqueuesTheReconstructedRepairOnce()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        LegacyColorRepairTestSupport.SeededChapterPair pair =
            await LegacyColorRepairTestSupport.SeedChapterPairAsync(_context, _tempRoot, "crash");
        LegacyColorRepairTestSupport.WriteGarbagePair(pair);
        string fingerprint = pair.CurrentPairFingerprint;

        // Seed the state a crash leaves behind: the analysis persisted its inferred pages, but
        // the queueing step never ran. The reconciliation never re-analyses, so the archives'
        // content is irrelevant — only their stat identity (the fingerprint) is.
        _context.ChapterLegacyColorRepairStates.Add(
            new ChapterLegacyColorRepairState
            {
                ChapterId = pair.Chapter.Id,
                Status = ChapterLegacyColorRepairStatus.AnalysisComplete,
                AlgorithmVersion = LegacyColorRepairConstants.AlgorithmVersion,
                ArchiveFingerprint = fingerprint,
            }
        );
        _context.ChapterLegacyColorRepairPages.Add(
            new ChapterLegacyColorRepairPage
            {
                ChapterId = pair.Chapter.Id,
                PageIndex = 0,
                SourceEntryName = "001.png",
                OutputEntryName = "001.jpg",
                Outcome = LegacyColorRepairPageOutcome.SuspectSettingsInferred,
                ScaleFactor = ScaleFactor.TwoX,
                CompressionFormat = CompressionFormat.Jpg,
                Quality = 90,
                QualityProvenance = LegacyColorRepairQualityProvenance.MarkerRoot,
                MaxDimension = null,
                EnableSmartDownscale = false,
                // Deliberately different from the configuration's default (12.0): the payload
                // must carry the analysis' persisted snapshot, not the current configuration.
                GrayscaleDetectionThreshold = 7.0,
            }
        );
        await _context.SaveChangesAsync(ct);

        await CreateService().RunAsync(pair.Chapter.Id, ct);

        RepairUpscaleTask repair = Assert.Single(_taskQueue.Enqueued.OfType<RepairUpscaleTask>());
        Assert.Equal(pair.Chapter.Id, repair.ChapterId);
        ForcedRepairPage forcedPage = Assert.Single(repair.ForcedPages);
        Assert.Equal("001.png", forcedPage.SourceEntryName);
        Assert.Equal("001.jpg", forcedPage.OutputEntryName);
        ForcedRepairSettings? forced = repair.ForcedSettings;
        Assert.NotNull(forced);
        Assert.Equal(ScaleFactor.TwoX, forced.ScaleFactor);
        Assert.Equal(CompressionFormat.Jpg, forced.CompressionFormat);
        Assert.Equal(90, forced.Quality);
        Assert.Equal(LegacyColorRepairQualityProvenance.MarkerRoot, forced.QualityProvenance);
        // The grayscale threshold is a persisted snapshot of the analysis: reconciliation must
        // reproduce it exactly, not fall back to the current configuration's value.
        Assert.Equal(7.0, forced.GrayscaleDetectionThreshold);
        Assert.Equal(fingerprint, forced.ArchiveFingerprint);

        ChapterLegacyColorRepairState state = await ReadStateAsync(pair.Chapter.Id, ct);
        Assert.Equal(ChapterLegacyColorRepairStatus.Completed, state.Status);
        ChapterLegacyColorRepairPage page = Assert.Single(
            await ReadPagesAsync(pair.Chapter.Id, ct)
        );
        Assert.Equal(LegacyColorRepairPageOutcome.Queued, page.Outcome);

        // The reconciliation is idempotent: a second run enqueues nothing more.
        await CreateService().RunAsync(pair.Chapter.Id, ct);
        Assert.Single(_taskQueue.Enqueued.OfType<RepairUpscaleTask>());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RunAsync_ReconciliationEnqueueFailure_RevertsTheClaimEvenUnderACancelledCallerToken()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        LegacyColorRepairTestSupport.SeededChapterPair pair =
            await LegacyColorRepairTestSupport.SeedChapterPairAsync(
                _context,
                _tempRoot,
                "enqueuefail"
            );
        LegacyColorRepairTestSupport.WriteGarbagePair(pair);
        string fingerprint = pair.CurrentPairFingerprint;

        // Seed the crash state a reconciliation starts from: a persisted inferred analysis
        // whose queueing never ran.
        _context.ChapterLegacyColorRepairStates.Add(
            new ChapterLegacyColorRepairState
            {
                ChapterId = pair.Chapter.Id,
                Status = ChapterLegacyColorRepairStatus.AnalysisComplete,
                AlgorithmVersion = LegacyColorRepairConstants.AlgorithmVersion,
                ArchiveFingerprint = fingerprint,
            }
        );
        _context.ChapterLegacyColorRepairPages.Add(
            new ChapterLegacyColorRepairPage
            {
                ChapterId = pair.Chapter.Id,
                PageIndex = 0,
                SourceEntryName = "001.png",
                OutputEntryName = "001.jpg",
                Outcome = LegacyColorRepairPageOutcome.SuspectSettingsInferred,
                ScaleFactor = ScaleFactor.TwoX,
                CompressionFormat = CompressionFormat.Jpg,
                Quality = 90,
                QualityProvenance = LegacyColorRepairQualityProvenance.MarkerRoot,
                MaxDimension = null,
                EnableSmartDownscale = false,
                GrayscaleDetectionThreshold = 7.0,
            }
        );
        await _context.SaveChangesAsync(ct);

        // The first pass's enqueue fails — and the caller token dies underneath it (a cancelled
        // run, a shutting-down host). The claim revert must ride on a fresh token: a revert on
        // the dead caller token would throw too and leave the state Claimed until the lease
        // expires, blocking every later reconciliation pass.
        using CancellationTokenSource caller = new();
        var queue = new FailFirstEnqueueTaskQueue { OnFirstEnqueue = caller.Cancel };
        await CreateService(taskQueue: queue).RunAsync(pair.Chapter.Id, caller.Token);

        Assert.Empty(queue.Enqueued);
        ChapterLegacyColorRepairState state = await ReadStateAsync(pair.Chapter.Id, ct);
        Assert.Equal(ChapterLegacyColorRepairStatus.AnalysisComplete, state.Status);
        Assert.Null(state.ClaimToken);
        Assert.Null(state.ClaimExpiresUtc);

        // A later pass with a healthy token reconciles: the reconstructed repair is enqueued
        // and the state completes.
        await CreateService(taskQueue: queue).RunAsync(pair.Chapter.Id, ct);
        RepairUpscaleTask repair = Assert.Single(queue.Enqueued.OfType<RepairUpscaleTask>());
        Assert.Equal(pair.Chapter.Id, repair.ChapterId);
        state = await ReadStateAsync(pair.Chapter.Id, ct);
        Assert.Equal(ChapterLegacyColorRepairStatus.Completed, state.Status);
        ChapterLegacyColorRepairPage page = Assert.Single(
            await ReadPagesAsync(pair.Chapter.Id, ct)
        );
        Assert.Equal(LegacyColorRepairPageOutcome.Queued, page.Outcome);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RunAsync_AnalysisCompleteWithActiveRepairTask_DoesNotDuplicate()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        LegacyColorRepairTestSupport.SeededChapterPair pair =
            await LegacyColorRepairTestSupport.SeedChapterPairAsync(_context, _tempRoot, "dup");
        LegacyColorRepairTestSupport.WriteGarbagePair(pair);
        string fingerprint = pair.CurrentPairFingerprint;

        _context.ChapterLegacyColorRepairStates.Add(
            new ChapterLegacyColorRepairState
            {
                ChapterId = pair.Chapter.Id,
                Status = ChapterLegacyColorRepairStatus.AnalysisComplete,
                AlgorithmVersion = LegacyColorRepairConstants.AlgorithmVersion,
                ArchiveFingerprint = fingerprint,
            }
        );
        _context.ChapterLegacyColorRepairPages.Add(
            new ChapterLegacyColorRepairPage
            {
                ChapterId = pair.Chapter.Id,
                PageIndex = 0,
                SourceEntryName = "001.png",
                OutputEntryName = "001.jpg",
                Outcome = LegacyColorRepairPageOutcome.SuspectSettingsInferred,
                ScaleFactor = ScaleFactor.TwoX,
                CompressionFormat = CompressionFormat.Jpg,
                Quality = 90,
            }
        );
        // A repair for this chapter is already in flight.
        _context.PersistedTasks.Add(
            new PersistedTask
            {
                Status = PersistedTaskStatus.Pending,
                Data = new RepairUpscaleTask { ChapterId = pair.Chapter.Id },
            }
        );
        await _context.SaveChangesAsync(ct);

        await CreateService().RunAsync(pair.Chapter.Id, ct);

        // The conflicting repair task must finish first: no second task is enqueued.
        Assert.Empty(_taskQueue.Enqueued);
        Assert.Equal(1, await _context.PersistedTasks.CountAsync(ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RunAsync_StaleAnalysisCompleteVersion_IsDiscardedAndReAnalyzed()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        LegacyColorRepairTestSupport.SeededChapterPair pair =
            await LegacyColorRepairTestSupport.SeedChapterPairAsync(
                _context,
                _tempRoot,
                "staleversion"
            );
        SetMarkerFound(LegacyColorRepairTestSupport.LegacyMarker(2, CompressionFormat.Jpg, 90));
        LegacyColorRepairTestSupport.WritePair(
            pair,
            [("001.png", LegacyColorRepairTestSupport.CreateGraySharpPng(200, 100))],
            [("001.jpg", LegacyColorRepairTestSupport.CreateColorJpeg(400, 200))]
        );
        await SeedStaleAnalysisCompleteAsync(
            pair,
            algorithmVersion: LegacyColorRepairConstants.AlgorithmVersion - 1,
            archiveFingerprint: pair.CurrentPairFingerprint,
            ct
        );

        await CreateService().RunAsync(pair.Chapter.Id, ct);

        // The stale analysis was discarded and the chapter re-analysed: the repair carries the
        // fresh marker-inferred settings, never the stale row's quality or entry names.
        RepairUpscaleTask repair = Assert.Single(_taskQueue.Enqueued.OfType<RepairUpscaleTask>());
        ForcedRepairPage forcedPage = Assert.Single(repair.ForcedPages);
        Assert.Equal("001.png", forcedPage.SourceEntryName);
        Assert.Equal("001.jpg", forcedPage.OutputEntryName);
        ForcedRepairSettings? forced = repair.ForcedSettings;
        Assert.NotNull(forced);
        Assert.Equal(90, forced.Quality);
        Assert.Equal(CompressionFormat.Jpg, forced.CompressionFormat);

        ChapterLegacyColorRepairState state = await ReadStateAsync(pair.Chapter.Id, ct);
        Assert.Equal(ChapterLegacyColorRepairStatus.Completed, state.Status);
        Assert.Equal(LegacyColorRepairConstants.AlgorithmVersion, state.AlgorithmVersion);
        Assert.Equal(pair.CurrentPairFingerprint, state.ArchiveFingerprint);
        ChapterLegacyColorRepairPage page = Assert.Single(
            await ReadPagesAsync(pair.Chapter.Id, ct)
        );
        Assert.Equal(LegacyColorRepairPageOutcome.Queued, page.Outcome);
        Assert.Equal("001.png", page.SourceEntryName);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RunAsync_StaleAnalysisCompleteFingerprint_IsDiscardedAndReAnalyzed()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        LegacyColorRepairTestSupport.SeededChapterPair pair =
            await LegacyColorRepairTestSupport.SeedChapterPairAsync(
                _context,
                _tempRoot,
                "stalepair"
            );
        SetMarkerFound(LegacyColorRepairTestSupport.LegacyMarker(2, CompressionFormat.Jpg, 90));
        LegacyColorRepairTestSupport.WritePair(
            pair,
            [("001.png", LegacyColorRepairTestSupport.CreateGraySharpPng(200, 100))],
            [("001.jpg", LegacyColorRepairTestSupport.CreateColorJpeg(400, 200))]
        );
        await SeedStaleAnalysisCompleteAsync(
            pair,
            algorithmVersion: LegacyColorRepairConstants.AlgorithmVersion,
            archiveFingerprint: "stale-fingerprint",
            ct
        );

        await CreateService().RunAsync(pair.Chapter.Id, ct);

        // The archived pair changed since the analysis: the stale state and its rows are gone,
        // the repair comes from a fresh analysis of the current pair.
        RepairUpscaleTask repair = Assert.Single(_taskQueue.Enqueued.OfType<RepairUpscaleTask>());
        ForcedRepairPage forcedPage = Assert.Single(repair.ForcedPages);
        Assert.Equal("001.png", forcedPage.SourceEntryName);
        Assert.Equal("001.jpg", forcedPage.OutputEntryName);
        ForcedRepairSettings? forced = repair.ForcedSettings;
        Assert.NotNull(forced);
        Assert.Equal(90, forced.Quality);
        Assert.Equal(pair.CurrentPairFingerprint, forced.ArchiveFingerprint);

        ChapterLegacyColorRepairState state = await ReadStateAsync(pair.Chapter.Id, ct);
        Assert.Equal(ChapterLegacyColorRepairStatus.Completed, state.Status);
        Assert.Equal(pair.CurrentPairFingerprint, state.ArchiveFingerprint);
        ChapterLegacyColorRepairPage page = Assert.Single(
            await ReadPagesAsync(pair.Chapter.Id, ct)
        );
        Assert.Equal(LegacyColorRepairPageOutcome.Queued, page.Outcome);
        Assert.Equal("001.png", page.SourceEntryName);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RunAsync_TwoConcurrentReconciliations_EnqueueASingleRepairTask()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        LegacyColorRepairTestSupport.SeededChapterPair pair =
            await LegacyColorRepairTestSupport.SeedChapterPairAsync(
                _context,
                _tempRoot,
                "racereco"
            );
        LegacyColorRepairTestSupport.WriteGarbagePair(pair);
        string fingerprint = pair.CurrentPairFingerprint;

        // Seed the crash state a reconciliation starts from: a persisted inferred analysis
        // whose queueing never ran.
        _context.ChapterLegacyColorRepairStates.Add(
            new ChapterLegacyColorRepairState
            {
                ChapterId = pair.Chapter.Id,
                Status = ChapterLegacyColorRepairStatus.AnalysisComplete,
                AlgorithmVersion = LegacyColorRepairConstants.AlgorithmVersion,
                ArchiveFingerprint = fingerprint,
            }
        );
        _context.ChapterLegacyColorRepairPages.Add(
            new ChapterLegacyColorRepairPage
            {
                ChapterId = pair.Chapter.Id,
                PageIndex = 0,
                SourceEntryName = "001.png",
                OutputEntryName = "001.jpg",
                Outcome = LegacyColorRepairPageOutcome.SuspectSettingsInferred,
                ScaleFactor = ScaleFactor.TwoX,
                CompressionFormat = CompressionFormat.Jpg,
                Quality = 90,
                QualityProvenance = LegacyColorRepairQualityProvenance.MarkerRoot,
            }
        );
        await _context.SaveChangesAsync(ct);

        // Two reconcilers meet on the same AnalysisComplete state at the same time.
        await using ApplicationDbContext contextA = _testDb.CreateContext();
        await using ApplicationDbContext contextB = _testDb.CreateContext();
        await Task.WhenAll(
            CreateService(contextA).RunAsync(pair.Chapter.Id, ct),
            CreateService(contextB).RunAsync(pair.Chapter.Id, ct)
        );

        // The conditional reconciliation claim admits exactly one: one task, one completion,
        // and the claim cleared with it.
        RepairUpscaleTask repair = Assert.Single(_taskQueue.Enqueued.OfType<RepairUpscaleTask>());
        Assert.Equal(pair.Chapter.Id, repair.ChapterId);
        ChapterLegacyColorRepairState state = await ReadStateAsync(pair.Chapter.Id, ct);
        Assert.Equal(ChapterLegacyColorRepairStatus.Completed, state.Status);
        Assert.Null(state.ClaimToken);
        Assert.Null(state.ClaimExpiresUtc);
        ChapterLegacyColorRepairPage page = Assert.Single(
            await ReadPagesAsync(pair.Chapter.Id, ct)
        );
        Assert.Equal(LegacyColorRepairPageOutcome.Queued, page.Outcome);
    }

    // ------------------------------------------------------------------
    // Failure handling
    // ------------------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RunAsync_CorruptUpscaledArchive_FailsWithBackoffAndNeverCompletes()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        LegacyColorRepairTestSupport.SeededChapterPair pair =
            await LegacyColorRepairTestSupport.SeedChapterPairAsync(_context, _tempRoot, "corrupt");
        LegacyColorRepairTestSupport.WriteCbz(
            pair.SourcePath,
            ("001.png", LegacyColorRepairTestSupport.CreateGraySharpPng(64, 64))
        );
        // The upscaled archive is not a zip at all: the analyzer's zip layer throws.
        File.WriteAllBytes(pair.UpscaledPath, "definitely not a zip"u8);

        await CreateService().RunAsync(pair.Chapter.Id, ct);

        ChapterLegacyColorRepairState state = await ReadStateAsync(pair.Chapter.Id, ct);
        Assert.Equal(ChapterLegacyColorRepairStatus.Failed, state.Status);
        Assert.Equal(1, state.FailureCount);
        Assert.Null(state.ClaimToken);
        Assert.False(string.IsNullOrWhiteSpace(state.LastFailureMessage));
        Assert.Empty(await ReadPagesAsync(pair.Chapter.Id, ct));
        Assert.Empty(_taskQueue.Enqueued);

        // Inside the backoff window a second run changes nothing: the failure count stays 1.
        await CreateService().RunAsync(pair.Chapter.Id, ct);
        state = await ReadStateAsync(pair.Chapter.Id, ct);
        Assert.Equal(ChapterLegacyColorRepairStatus.Failed, state.Status);
        Assert.Equal(1, state.FailureCount);
        Assert.Empty(_taskQueue.Enqueued);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RunAsync_UnreadableMarker_FailsWithBackoff()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        LegacyColorRepairTestSupport.SeededChapterPair pair =
            await LegacyColorRepairTestSupport.SeedChapterPairAsync(
                _context,
                _tempRoot,
                "unreadable"
            );
        _markerReader
            .ReadUpscalerMarkerAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(
                new UpscalerMarkerReadResult(
                    UpscalerMarkerReadStatus.Unreadable,
                    null,
                    "malformed upscaler.json"
                )
            );
        LegacyColorRepairTestSupport.WritePair(
            pair,
            [("001.png", LegacyColorRepairTestSupport.CreateGraySharpPng(64, 64))],
            [("001.jpg", LegacyColorRepairTestSupport.CreateColorJpeg(64, 64))]
        );

        await CreateService().RunAsync(pair.Chapter.Id, ct);

        ChapterLegacyColorRepairState state = await ReadStateAsync(pair.Chapter.Id, ct);
        Assert.Equal(ChapterLegacyColorRepairStatus.Failed, state.Status);
        Assert.Equal(1, state.FailureCount);
        Assert.Contains("malformed upscaler.json", state.LastFailureMessage);
        Assert.Empty(_taskQueue.Enqueued);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RunAsync_ArchiveChangedDuringAnalysis_ReleasesTheClaimWithoutPersisting()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        LegacyColorRepairTestSupport.SeededChapterPair pair =
            await LegacyColorRepairTestSupport.SeedChapterPairAsync(_context, _tempRoot, "changed");
        LegacyColorRepairTestSupport.WritePair(
            pair,
            [("001.png", LegacyColorRepairTestSupport.CreateGraySharpPng(200, 100))],
            [("001.jpg", LegacyColorRepairTestSupport.CreateColorJpeg(400, 200))]
        );

        // The marker read is the seam where the analysis runs: change the upscaled archive's
        // identity (its write time, which the pair fingerprint covers) mid-analysis. The content
        // stays decodable, so the analysis itself succeeds — only the re-stat must notice.
        _markerReader
            .ReadUpscalerMarkerAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                File.SetLastWriteTimeUtc(pair.UpscaledPath, DateTime.UtcNow.AddHours(1));
                return new UpscalerMarkerReadResult(
                    UpscalerMarkerReadStatus.Found,
                    LegacyColorRepairTestSupport.LegacyMarker(2, CompressionFormat.Jpg, 90)
                );
            });

        await CreateService().RunAsync(pair.Chapter.Id, ct);

        // The claim was released (the state row is gone) and nothing was persisted or queued.
        Assert.Null(await ReadStateOrNullAsync(pair.Chapter.Id, ct));
        Assert.Empty(await ReadPagesAsync(pair.Chapter.Id, ct));
        Assert.Empty(_taskQueue.Enqueued);
    }

    // ------------------------------------------------------------------
    // Capability downgrade and concurrency
    // ------------------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RunAsync_UpscalerWithoutPreprocessingOverride_DowngradesInferredPages()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        LegacyColorRepairTestSupport.SeededChapterPair pair =
            await LegacyColorRepairTestSupport.SeedChapterPairAsync(_context, _tempRoot, "plain");
        SetMarkerFound(LegacyColorRepairTestSupport.LegacyMarker(2, CompressionFormat.Jpg, 90));
        LegacyColorRepairTestSupport.WritePair(
            pair,
            [("001.png", LegacyColorRepairTestSupport.CreateGraySharpPng(200, 100))],
            [("001.jpg", LegacyColorRepairTestSupport.CreateColorJpeg(400, 200))]
        );

        // A plain IUpscaler cannot reproduce the inferred geometry: never queue with wrong
        // settings.
        await CreateService(upscaler: Substitute.For<IUpscaler>()).RunAsync(pair.Chapter.Id, ct);

        Assert.Empty(_taskQueue.Enqueued);
        ChapterLegacyColorRepairState state = await ReadStateAsync(pair.Chapter.Id, ct);
        Assert.Equal(ChapterLegacyColorRepairStatus.Completed, state.Status);
        // The analyzer's reason code lives in memory only; the durable row records the verdict.
        ChapterLegacyColorRepairPage page = Assert.Single(
            await ReadPagesAsync(pair.Chapter.Id, ct)
        );
        Assert.Equal(LegacyColorRepairPageOutcome.SuspectSettingsUnknown, page.Outcome);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RunAsync_TwoConcurrentRuns_EnqueueASingleRepairTask()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        LegacyColorRepairTestSupport.SeededChapterPair pair =
            await LegacyColorRepairTestSupport.SeedChapterPairAsync(_context, _tempRoot, "race");
        SetMarkerFound(LegacyColorRepairTestSupport.LegacyMarker(2, CompressionFormat.Jpg, 90));
        LegacyColorRepairTestSupport.WritePair(
            pair,
            [("001.png", LegacyColorRepairTestSupport.CreateGraySharpPng(200, 100))],
            [("001.jpg", LegacyColorRepairTestSupport.CreateColorJpeg(400, 200))]
        );

        // Two workers run the orchestration for the same chapter at the same time; the claim
        // lease admits exactly one of them.
        await using ApplicationDbContext contextA = _testDb.CreateContext();
        await using ApplicationDbContext contextB = _testDb.CreateContext();
        await Task.WhenAll(
            CreateService(contextA).RunAsync(pair.Chapter.Id, ct),
            CreateService(contextB).RunAsync(pair.Chapter.Id, ct)
        );

        Assert.Single(_taskQueue.Enqueued.OfType<RepairUpscaleTask>());
        ChapterLegacyColorRepairState state = await ReadStateAsync(pair.Chapter.Id, ct);
        Assert.Equal(ChapterLegacyColorRepairStatus.Completed, state.Status);
        ChapterLegacyColorRepairPage page = Assert.Single(
            await ReadPagesAsync(pair.Chapter.Id, ct)
        );
        Assert.Equal(LegacyColorRepairPageOutcome.Queued, page.Outcome);
    }

    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    /// <summary>
    ///     Seeds the state a crash leaves behind at a given algorithm version and archive
    ///     fingerprint, plus one inferred page row whose settings must never reach a repair
    ///     payload: if reconciliation ran against the stale row instead of discarding and
    ///     re-analysing, the enqueued task would carry quality 42 and the stale entry names.
    /// </summary>
    private async Task SeedStaleAnalysisCompleteAsync(
        LegacyColorRepairTestSupport.SeededChapterPair pair,
        int algorithmVersion,
        string? archiveFingerprint,
        CancellationToken ct
    )
    {
        _context.ChapterLegacyColorRepairStates.Add(
            new ChapterLegacyColorRepairState
            {
                ChapterId = pair.Chapter.Id,
                Status = ChapterLegacyColorRepairStatus.AnalysisComplete,
                AlgorithmVersion = algorithmVersion,
                ArchiveFingerprint = archiveFingerprint,
            }
        );
        _context.ChapterLegacyColorRepairPages.Add(
            new ChapterLegacyColorRepairPage
            {
                ChapterId = pair.Chapter.Id,
                PageIndex = 0,
                SourceEntryName = "stale.png",
                OutputEntryName = "stale.jpg",
                Outcome = LegacyColorRepairPageOutcome.SuspectSettingsInferred,
                ScaleFactor = ScaleFactor.TwoX,
                CompressionFormat = CompressionFormat.Png,
                Quality = 42,
                QualityProvenance = LegacyColorRepairQualityProvenance.MarkerRoot,
            }
        );
        await _context.SaveChangesAsync(ct);
        // The discard path deletes these rows behind the change tracker, and the fresh claim
        // and analysis then insert new entities under the same keys: nothing may stay tracked.
        _context.ChangeTracker.Clear();
    }

    private void SetMarkerFound(UpscalerJsonDocumentDto document) =>
        _markerReader
            .ReadUpscalerMarkerAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new UpscalerMarkerReadResult(UpscalerMarkerReadStatus.Found, document));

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

    private async Task<List<ChapterLegacyColorRepairPage>> ReadPagesAsync(
        int chapterId,
        CancellationToken ct
    )
    {
        _context.ChangeTracker.Clear();
        return await _context
            .ChapterLegacyColorRepairPages.AsNoTracking()
            .Where(p => p.ChapterId == chapterId)
            .OrderBy(p => p.PageIndex)
            .ToListAsync(ct);
    }
}
