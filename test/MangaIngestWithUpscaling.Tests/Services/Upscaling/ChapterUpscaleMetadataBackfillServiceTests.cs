using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.Upscaling;
using MangaIngestWithUpscaling.Services.Upscaling.LegacyColorRepair;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.Upscaling;

/// <summary>
/// Behavior of <see cref="ChapterUpscaleMetadataBackfillService" />: eligibility, healthy-state
/// skips without marker reads, fingerprint rescans, unreadable backoff, active-task skips,
/// bounded batches, per-chapter failure isolation, cancellation/resume and the hosted wrapper.
/// </summary>
public class ChapterUpscaleMetadataBackfillServiceTests : IAsyncDisposable
{
    private readonly TestDatabaseHelper.TestDbContext _testDb;
    private readonly ApplicationDbContext _context;
    private readonly IUpscalerJsonHandlingService _marker;
    private readonly IChapterUpscaleSyncService _sync;
    private readonly string _archiveRoot;

    public ChapterUpscaleMetadataBackfillServiceTests()
    {
        _testDb = TestDatabaseHelper.CreateDatabase();
        _context = _testDb.Context;
        _archiveRoot = Path.Combine(Path.GetTempPath(), $"miwu-backfill-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_archiveRoot);
        // Default: every archive reads as a readable CBZ without a marker.
        _marker = Substitute.For<IUpscalerJsonHandlingService>();
        _marker
            .ReadUpscalerMarkerAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new UpscalerMarkerReadResult(UpscalerMarkerReadStatus.NotFound, null));
        _sync = new ChapterUpscaleSyncService(
            _context,
            _marker,
            NullLogger<ChapterUpscaleSyncService>.Instance
        );
    }

    public async ValueTask DisposeAsync()
    {
        await _testDb.DisposeAsync();
        if (Directory.Exists(_archiveRoot))
        {
            Directory.Delete(_archiveRoot, recursive: true);
        }
    }

    [Fact]
    public async Task Run_ImportsAllEligibleUpscaledChapters()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        List<Chapter> chapters = await SeedChaptersAsync(3);
        // The marker below records pages 0 and 1, and the sync reconciles marker records against
        // the archive's actual image entries: an out-of-range record is dropped. Give the archive
        // the second entry the marker describes so both pages are within range.
        File.Delete(chapters[0].UpscaledFullPath!);
        ChapterUpscaleTestSupport.CreateArchiveFile(
            _archiveRoot,
            chapters[0],
            ("001.jpg", ChapterUpscaleTestSupport.ImageBytes("001")),
            ("002.jpg", ChapterUpscaleTestSupport.ImageBytes("002"))
        );
        // One chapter carries a schema-2 marker; the others have none.
        _marker
            .ReadUpscalerMarkerAsync(chapters[0].UpscaledFullPath!, Arg.Any<CancellationToken>())
            .Returns(
                new UpscalerMarkerReadResult(
                    UpscalerMarkerReadStatus.Found,
                    new UpscalerJsonDocumentDto
                    {
                        Name = "p",
                        UpscalerMethod = UpscalerMethod.MangaJaNai,
                        ScalingFactor = 2,
                        CompressionFormat = CompressionFormat.Jpg,
                        Quality = 90,
                        SchemaVersion = 2,
                        Pages =
                        [
                            new PageUpscaleJsonDto { PageIndex = 0, ModelFileName = "a.onnx" },
                            new PageUpscaleJsonDto { PageIndex = 1 },
                        ],
                    }
                )
            );

        ChapterUpscaleBackfillSummary summary = await CreateService().RunAsync(ct);

        Assert.Equal(3, summary.ChaptersConsidered);
        Assert.Equal(3, summary.ChaptersSynced);
        Assert.Equal(0, summary.ChaptersSkipped);
        Assert.Equal(0, summary.ChaptersUnreadable);
        Assert.Equal(0, summary.ChaptersStale);
        Assert.Equal(0, summary.ChaptersFailed);
        Assert.Equal(1, summary.BatchesProcessed);
        Assert.Equal(
            2,
            await _context.ChapterPageUpscales.CountAsync(p => p.ChapterId == chapters[0].Id, ct)
        );
        Assert.Equal(1, await _context.UpscaleModelFiles.CountAsync(ct));
        ChapterUpscaleSyncState state0 = await _context
            .ChapterUpscaleSyncStates.AsNoTracking()
            .SingleAsync(s => s.ChapterId == chapters[0].Id, ct);
        Assert.Equal(ChapterUpscaleSyncStatus.Synced, state0.Status);
        ChapterUpscaleSyncState state1 = await _context
            .ChapterUpscaleSyncStates.AsNoTracking()
            .SingleAsync(s => s.ChapterId == chapters[1].Id, ct);
        Assert.Equal(ChapterUpscaleSyncStatus.NoMarker, state1.Status);
    }

    [Fact]
    public async Task Run_SkipsHealthyUnchangedChaptersWithoutReadingTheirMarkers()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        List<Chapter> chapters = await SeedChaptersAsync(3);
        ChapterUpscaleMetadataBackfillService service = CreateService();

        await service.RunAsync(ct);
        int callsAfterFirstRun = _marker.ReceivedCalls().Count();

        ChapterUpscaleBackfillSummary second = await service.RunAsync(ct);

        Assert.Equal(callsAfterFirstRun, _marker.ReceivedCalls().Count());
        Assert.Equal(3, second.ChaptersConsidered);
        Assert.Equal(3, second.ChaptersSkipped);
        Assert.Equal(0, second.ChaptersSynced);
        Assert.Equal(0, second.ChaptersFailed);
    }

    [Fact]
    public async Task Run_RescansChapterWhoseArchiveFingerprintChanged()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        List<Chapter> chapters = await SeedChaptersAsync(2);
        ChapterUpscaleMetadataBackfillService service = CreateService();
        await service.RunAsync(ct);

        // Change the first archive so its fingerprint no longer matches the stored state.
        File.AppendAllBytes(chapters[0].UpscaledFullPath!, [9, 9]);

        ChapterUpscaleBackfillSummary second = await service.RunAsync(ct);

        Assert.Equal(1, second.ChaptersSynced);
        Assert.Equal(1, second.ChaptersSkipped);
        await _marker
            .Received(2)
            .ReadUpscalerMarkerAsync(chapters[0].UpscaledFullPath!, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Run_UnreadableChapterBacksOffThenRescansOnceTheWindowPasses()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        List<Chapter> chapters = await SeedChaptersAsync(1);
        _marker
            .ReadUpscalerMarkerAsync(chapters[0].UpscaledFullPath!, Arg.Any<CancellationToken>())
            .Returns(
                new UpscalerMarkerReadResult(
                    UpscalerMarkerReadStatus.Unreadable,
                    null,
                    "corrupt zip"
                )
            );
        ChapterUpscaleMetadataBackfillService service = CreateService();

        ChapterUpscaleBackfillSummary first = await service.RunAsync(ct);
        Assert.Equal(1, first.ChaptersUnreadable);
        ChapterUpscaleSyncState state = await _context
            .ChapterUpscaleSyncStates.AsNoTracking()
            .SingleAsync(s => s.ChapterId == chapters[0].Id, ct);
        Assert.Equal(1, state.FailureCount);
        Assert.NotNull(state.LastAttemptUtc);
        int callsAfterFirstRun = _marker.ReceivedCalls().Count();

        // Immediately inside the backoff window: skipped without a marker read.
        ChapterUpscaleBackfillSummary second = await service.RunAsync(ct);
        Assert.Equal(1, second.ChaptersSkipped);
        Assert.Equal(0, second.ChaptersUnreadable);
        Assert.Equal(callsAfterFirstRun, _marker.ReceivedCalls().Count());

        // Age the last attempt past the delay: the next run rescans and accumulates.
        await _context
            .ChapterUpscaleSyncStates.Where(s => s.ChapterId == chapters[0].Id)
            .ExecuteUpdateAsync(
                s => s.SetProperty(x => x.LastAttemptUtc, DateTime.UtcNow.AddHours(-2)),
                ct
            );
        ChapterUpscaleBackfillSummary third = await service.RunAsync(ct);
        Assert.Equal(1, third.ChaptersUnreadable);
        Assert.Equal(callsAfterFirstRun + 1, _marker.ReceivedCalls().Count());
        ChapterUpscaleSyncState updated = await _context
            .ChapterUpscaleSyncStates.AsNoTracking()
            .SingleAsync(s => s.ChapterId == chapters[0].Id, ct);
        Assert.Equal(2, updated.FailureCount);
    }

    [Fact]
    public async Task Run_MissingOrUnsettledStateRowsAreRescanned()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        List<Chapter> chapters = await SeedChaptersAsync(2);

        // Chapter 1: a Synced row whose fingerprint cannot match (null length) → rescan.
        _context.ChapterUpscaleSyncStates.Add(
            new ChapterUpscaleSyncState
            {
                ChapterId = chapters[0].Id,
                Status = ChapterUpscaleSyncStatus.Synced,
            }
        );
        // Chapter 2: an Unknown row → not a settled decision → rescan.
        _context.ChapterUpscaleSyncStates.Add(
            new ChapterUpscaleSyncState
            {
                ChapterId = chapters[1].Id,
                Status = ChapterUpscaleSyncStatus.Unknown,
            }
        );
        await _context.SaveChangesAsync(ct);

        ChapterUpscaleBackfillSummary summary = await CreateService().RunAsync(ct);

        Assert.Equal(2, summary.ChaptersSynced);
        Assert.Equal(0, summary.ChaptersSkipped);
        await _marker
            .Received(1)
            .ReadUpscalerMarkerAsync(chapters[0].UpscaledFullPath!, Arg.Any<CancellationToken>());
        await _marker
            .Received(1)
            .ReadUpscalerMarkerAsync(chapters[1].UpscaledFullPath!, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Run_IgnoresChaptersThatAreNotUpscaled()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await SeedChaptersAsync(1, isUpscaled: false);

        ChapterUpscaleBackfillSummary summary = await CreateService().RunAsync(ct);

        Assert.Equal(0, summary.ChaptersConsidered);
        Assert.Equal(0, summary.BatchesProcessed);
        Assert.Empty(_marker.ReceivedCalls());
    }

    [Fact]
    public async Task Run_SkipsChaptersReferencedByActiveTasksButNotCompletedOnes()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        List<Chapter> chapters = await SeedChaptersAsync(5);

        _context.PersistedTasks.Add(
            new PersistedTask
            {
                Status = PersistedTaskStatus.Pending,
                Data = new UpscaleTask { ChapterId = chapters[0].Id },
            }
        );
        _context.PersistedTasks.Add(
            new PersistedTask
            {
                Status = PersistedTaskStatus.Processing,
                Data = new RepairUpscaleTask { ChapterId = chapters[1].Id },
            }
        );
        _context.PersistedTasks.Add(
            new PersistedTask
            {
                Status = PersistedTaskStatus.Pending,
                Data = new MergeMangaTask(chapters[2].Manga, [chapters[2].Manga]),
            }
        );
        // Completed tasks must not block the backfill.
        _context.PersistedTasks.Add(
            new PersistedTask
            {
                Status = PersistedTaskStatus.Completed,
                Data = new UpscaleTask { ChapterId = chapters[3].Id },
            }
        );
        await _context.SaveChangesAsync(ct);

        ChapterUpscaleBackfillSummary summary = await CreateService().RunAsync(ct);

        Assert.Equal(5, summary.ChaptersConsidered);
        Assert.Equal(3, summary.ChaptersSkippedActiveTask);
        Assert.Equal(2, summary.ChaptersSynced);
        // The two unblocked chapters were processed; the three blocked ones have no state rows.
        Assert.Equal(
            0,
            await _context.ChapterUpscaleSyncStates.CountAsync(
                s => s.ChapterId == chapters[0].Id,
                ct
            )
        );
        Assert.Equal(
            1,
            await _context.ChapterUpscaleSyncStates.CountAsync(
                s => s.ChapterId == chapters[3].Id,
                ct
            )
        );
    }

    [Fact]
    public async Task Run_PerChapterFailureIsCountedAndTheRunContinues()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        List<Chapter> chapters = await SeedChaptersAsync(2);
        _marker
            .ReadUpscalerMarkerAsync(chapters[0].UpscaledFullPath!, Arg.Any<CancellationToken>())
            .Returns(
                Task.FromException<UpscalerMarkerReadResult>(new InvalidOperationException("boom"))
            );

        ChapterUpscaleBackfillSummary summary = await CreateService().RunAsync(ct);

        Assert.Equal(2, summary.ChaptersConsidered);
        Assert.Equal(1, summary.ChaptersFailed);
        Assert.Equal(1, summary.ChaptersSynced);
        // The failed chapter got no state row, so a later run retries it.
        Assert.Equal(
            0,
            await _context.ChapterUpscaleSyncStates.CountAsync(
                s => s.ChapterId == chapters[0].Id,
                ct
            )
        );
    }

    [Fact]
    public async Task Run_CancellationStopsThePassAndTheNextRunResumes()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        List<Chapter> chapters = await SeedChaptersAsync(3);
        using CancellationTokenSource cts = new();
        int markerCalls = 0;
        _marker
            .ReadUpscalerMarkerAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                markerCalls++;
                if (markerCalls == 2)
                {
                    // Cancel while the second chapter is being processed.
                    cts.Cancel();
                }

                return Task.FromResult(
                    new UpscalerMarkerReadResult(UpscalerMarkerReadStatus.NotFound, null)
                );
            });
        ChapterUpscaleMetadataBackfillService service = CreateService();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.RunAsync(cts.Token));

        // A fresh run resumes: completed chapters are skipped, the rest are processed.
        ChapterUpscaleBackfillSummary second = await service.RunAsync(ct);
        Assert.Equal(3, second.ChaptersConsidered);
        Assert.Equal(3, second.ChaptersSynced + second.ChaptersSkipped);
        Assert.Equal(3, await _context.ChapterUpscaleSyncStates.CountAsync(ct));
        foreach (Chapter chapter in chapters)
        {
            Assert.True(
                await _context.ChapterUpscaleSyncStates.AnyAsync(s => s.ChapterId == chapter.Id, ct)
            );
        }
    }

    [Fact]
    public async Task Run_ProcessesChaptersInBoundedBatches()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        List<Chapter> chapters = await SeedChaptersAsync(5);

        ChapterUpscaleBackfillSummary summary = await CreateService(batchSize: 2).RunAsync(ct);

        Assert.Equal(5, summary.ChaptersConsidered);
        Assert.Equal(5, summary.ChaptersSynced);
        Assert.Equal(3, summary.BatchesProcessed);
    }

    [Fact]
    public async Task HostedService_RunsTheBackfillOnceAndNeverThrows()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        List<Chapter> chapters = await SeedChaptersAsync(1);
        _marker
            .ReadUpscalerMarkerAsync(chapters[0].UpscaledFullPath!, Arg.Any<CancellationToken>())
            .Returns(
                new UpscalerMarkerReadResult(UpscalerMarkerReadStatus.Unreadable, null, "corrupt")
            );

        await using ServiceProvider provider = BuildHostedProvider(useFailingBackfill: false);
        ChapterUpscaleMetadataBackfillHostedService hosted = new(
            provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<ChapterUpscaleMetadataBackfillHostedService>.Instance
        );
        await StartAndWaitAsync(hosted, ct);

        // The unreadable chapter was processed and recorded; the host never crashed.
        ChapterUpscaleSyncState state = await _context
            .ChapterUpscaleSyncStates.AsNoTracking()
            .SingleAsync(s => s.ChapterId == chapters[0].Id, ct);
        Assert.Equal(ChapterUpscaleSyncStatus.Unreadable, state.Status);
    }

    [Fact]
    public async Task HostedService_SwallowsBackfillFailures()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await SeedChaptersAsync(1);

        await using ServiceProvider provider = BuildHostedProvider(useFailingBackfill: true);
        ChapterUpscaleMetadataBackfillHostedService hosted = new(
            provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<ChapterUpscaleMetadataBackfillHostedService>.Instance
        );
        await StartAndWaitAsync(hosted, ct);
    }

    [Fact]
    public async Task HostedService_HandlesAnAlreadyCancelledTokenCleanly()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await SeedChaptersAsync(1);
        using CancellationTokenSource cts = new();
        await cts.CancelAsync();

        await using ServiceProvider provider = BuildHostedProvider(useFailingBackfill: false);
        ChapterUpscaleMetadataBackfillHostedService hosted = new(
            provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<ChapterUpscaleMetadataBackfillHostedService>.Instance
        );
        await StartAndWaitAsync(hosted, cts.Token);
        await hosted.StopAsync(ct);
    }

    /// <summary>
    /// Starts the hosted service and awaits its execution task before stopping it. .NET 10's
    /// BackgroundService runs ExecuteAsync on the thread pool and StopAsync cancels the linked
    /// stopping token, so a back-to-back Start/Stop would cancel the token before ExecuteAsync
    /// begins — an artifact of driving the service manually, not of the service itself.
    /// </summary>
    private static async Task StartAndWaitAsync(
        ChapterUpscaleMetadataBackfillHostedService hosted,
        CancellationToken ct
    )
    {
        await hosted.StartAsync(ct);
        if (hosted.ExecuteTask is Task executeTask)
        {
            try
            {
                await executeTask;
            }
            catch (OperationCanceledException)
            {
                // An already-cancelled start token means ExecuteAsync never ran.
            }
        }

        await hosted.StopAsync(ct);
    }

    [Fact]
    public async Task Run_SchedulesLegacyColorRepairAfterConcludedSync()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        List<Chapter> chapters = await SeedChaptersAsync(1);
        ILegacyColorRepairScheduler scheduler = Substitute.For<ILegacyColorRepairScheduler>();

        ChapterUpscaleBackfillSummary summary = await CreateService(
                legacyColorRepairScheduler: scheduler
            )
            .RunAsync(ct);

        // The marker sync decided the per-page rows, not the colour routing: the concluded
        // chapter is handed to the legacy repair scheduler, which applies its own rules.
        Assert.Equal(1, summary.ChaptersSynced);
        await scheduler.Received(1).TryScheduleAsync(chapters[0].Id, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Run_SchedulesLegacyColorRepairOnTheUnchangedSkipBranch()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        List<Chapter> chapters = await SeedChaptersAsync(1);

        // First pass: sync the chapter and record its archive fingerprint.
        ChapterUpscaleBackfillSummary first = await CreateService().RunAsync(ct);
        Assert.Equal(1, first.ChaptersSynced);

        // Second pass: the archive is unchanged, so the marker sync is skipped — but a healthy
        // marker state says nothing about the colour routing, so the scheduler still runs.
        ILegacyColorRepairScheduler scheduler = Substitute.For<ILegacyColorRepairScheduler>();
        ChapterUpscaleBackfillSummary second = await CreateService(
                legacyColorRepairScheduler: scheduler
            )
            .RunAsync(ct);

        Assert.Equal(1, second.ChaptersSkipped);
        Assert.Equal(0, second.ChaptersSynced);
        await scheduler.Received(1).TryScheduleAsync(chapters[0].Id, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Run_ContinuesWhenTheLegacyColorRepairSchedulerThrows()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await SeedChaptersAsync(2);
        ILegacyColorRepairScheduler scheduler = Substitute.For<ILegacyColorRepairScheduler>();
        scheduler
            .TryScheduleAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns<Task<bool>>(_ =>
                Task.FromException<bool>(new InvalidOperationException("scheduler exploded"))
            );

        ChapterUpscaleBackfillSummary summary = await CreateService(
                legacyColorRepairScheduler: scheduler
            )
            .RunAsync(ct);

        // A scheduling failure never fails the backfill pass.
        Assert.Equal(2, summary.ChaptersSynced);
        Assert.Equal(0, summary.ChaptersFailed);
        await scheduler.Received(2).TryScheduleAsync(Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    private ChapterUpscaleMetadataBackfillService CreateService(
        int batchSize = 50,
        ILegacyColorRepairScheduler? legacyColorRepairScheduler = null
    ) =>
        new(
            _context,
            _sync,
            Options.Create(new ChapterUpscaleBackfillOptions { BatchSize = batchSize }),
            NullLogger<ChapterUpscaleMetadataBackfillService>.Instance,
            legacyColorRepairScheduler
        );

    private async Task<List<Chapter>> SeedChaptersAsync(int count, bool isUpscaled = true)
    {
        var chapters = new List<Chapter>(count);
        for (int i = 0; i < count; i++)
        {
            Chapter chapter = await ChapterUpscaleTestSupport.SeedChapterAsync(
                _context,
                upscaledLibraryPath: _archiveRoot,
                isUpscaled: isUpscaled,
                fileName: $"chapter{i + 1}.cbz"
            );
            ChapterUpscaleTestSupport.CreateArchiveFile(
                _archiveRoot,
                chapter,
                ("001.jpg", ChapterUpscaleTestSupport.ImageBytes("001"))
            );
            chapters.Add(chapter);
        }

        return chapters;
    }

    /// <summary>
    /// A minimal host: the test's context and sync service behind a scope factory, optionally a
    /// backfill that always throws (to prove the hosted wrapper never crashes).
    /// </summary>
    private ServiceProvider BuildHostedProvider(bool useFailingBackfill)
    {
        ServiceCollection services = new();
        services.AddLogging();
        services.AddScoped(_ => _context);
        services.AddScoped<IChapterUpscaleSyncService>(_ => _sync);
        if (useFailingBackfill)
        {
            services.AddScoped<IChapterUpscaleMetadataBackfillService>(
                _ => new ThrowingBackfillService()
            );
        }
        else
        {
            services.AddScoped<IChapterUpscaleMetadataBackfillService>(
                sp => new ChapterUpscaleMetadataBackfillService(
                    _context,
                    sp.GetRequiredService<IChapterUpscaleSyncService>(),
                    Options.Create(new ChapterUpscaleBackfillOptions()),
                    NullLogger<ChapterUpscaleMetadataBackfillService>.Instance
                )
            );
        }

        return services.BuildServiceProvider(validateScopes: true);
    }

    private sealed class ThrowingBackfillService : IChapterUpscaleMetadataBackfillService
    {
        public Task<ChapterUpscaleBackfillSummary> RunAsync(
            CancellationToken cancellationToken = default
        ) => throw new InvalidOperationException("backfill exploded");
    }
}
