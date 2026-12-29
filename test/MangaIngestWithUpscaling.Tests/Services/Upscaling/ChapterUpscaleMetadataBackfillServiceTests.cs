using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.Upscaling;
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
                        GrayscaleDetectionThreshold = 12.0,
                        ModelsUsed = new Dictionary<string, UpscalerMarkerModelInfoJsonDto>
                        {
                            ["1000001"] = new() { FileName = "a.onnx" },
                        },
                        Pages = [MarkerPage("001", 1_000_001), MarkerPage("002", 1_000_001)],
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
            await _context.ChapterPageUpscales.CountAsync(
                p => p.ChapterPage.ChapterId == chapters[0].Id,
                ct
            )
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
    public async Task Run_LegacyV1Marker_LeavesArchiveBytesUnchangedAndProducesLegacyMarkerRows()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        List<Chapter> chapters = await SeedChaptersAsync(1);
        string archivePath = chapters[0].UpscaledFullPath!;
        ChapterUpscaleTestSupport.CreateArchiveFile(
            _archiveRoot,
            chapters[0],
            ("001.jpg", ChapterUpscaleTestSupport.ImageBytes("001")),
            ("002.jpg", ChapterUpscaleTestSupport.ImageBytes("002")),
            (
                "upscaler.json",
                System.Text.Encoding.UTF8.GetBytes(
                    ChapterUpscaleTestSupport.LegacyMarkerJson(scalingFactor: 3)
                )
            )
        );
        byte[] before = await File.ReadAllBytesAsync(archivePath, ct);

        ChapterUpscaleBackfillSummary summary = await CreateServiceWith(RealMarkerService())
            .RunAsync(ct);

        Assert.Equal(1, summary.ChaptersSynced);
        Assert.Equal(0, summary.ChaptersUnreadable);
        Assert.Equal(before, await File.ReadAllBytesAsync(archivePath, ct));

        List<ChapterPageUpscale> rows = await _context
            .ChapterPageUpscales.AsNoTracking()
            .Include(p => p.ChapterPage)
            .Where(p => p.ChapterPage.ChapterId == chapters[0].Id)
            .OrderBy(p => p.ChapterPage.PageIndex)
            .ToListAsync(ct);
        Assert.Equal([0, 1], rows.Select(r => r.ChapterPage.PageIndex).ToArray());
        Assert.All(rows, row => Assert.Equal(ScaleFactor.ThreeX, row.ScaleFactor));
        Assert.Equal(["001.jpg", "002.jpg"], rows.Select(r => r.OutputEntryName).ToArray());
        ChapterUpscaleSyncState state = await _context
            .ChapterUpscaleSyncStates.AsNoTracking()
            .SingleAsync(s => s.ChapterId == chapters[0].Id, ct);
        Assert.Equal(ChapterUpscaleSyncStatus.LegacyMarker, state.Status);
    }

    [Fact]
    public async Task Run_MalformedPartialV2Marker_IsUnreadableAndPreservesExistingRows()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        List<Chapter> chapters = await SeedChaptersAsync(1);
        string archivePath = chapters[0].UpscaledFullPath!;
        ChapterUpscaleTestSupport.CreateArchiveFile(
            _archiveRoot,
            chapters[0],
            ("001.jpg", ChapterUpscaleTestSupport.ImageBytes("001")),
            ("002.jpg", ChapterUpscaleTestSupport.ImageBytes("002")),
            (
                "upscaler.json",
                System.Text.Encoding.UTF8.GetBytes(
                    ChapterUpscaleTestSupport.MarkerWithPagesJson(
                        ChapterUpscaleTestSupport.V2PageJson("001")
                            + ","
                            + """{"fileName":"002","upscalerConfig":{"upscalerVersion":"v1","executionSide":"server","model":1},"isColor":false}""",
                        ChapterUpscaleTestSupport.ModelsUsedJson(1)
                    )
                )
            )
        );
        var existingPage = new MangaIngestWithUpscaling.Data.LibraryManagement.ChapterPage
        {
            ChapterId = chapters[0].Id,
            PageIndex = 0,
        };
        _context.ChapterPages.Add(existingPage);
        await _context.SaveChangesAsync(ct);

        _context.ChapterPageUpscales.Add(
            new ChapterPageUpscale
            {
                ChapterPageId = existingPage.Id,
                OutputEntryName = "existing.jpg",
            }
        );
        await _context.SaveChangesAsync(ct);

        ChapterUpscaleBackfillSummary summary = await CreateServiceWith(RealMarkerService())
            .RunAsync(ct);

        Assert.Equal(1, summary.ChaptersUnreadable);
        ChapterPageUpscale row = await _context
            .ChapterPageUpscales.AsNoTracking()
            .Include(p => p.ChapterPage)
            .SingleAsync(p => p.ChapterPage.ChapterId == chapters[0].Id, ct);
        Assert.Equal("existing.jpg", row.OutputEntryName);
        ChapterUpscaleSyncState state = await _context
            .ChapterUpscaleSyncStates.AsNoTracking()
            .SingleAsync(s => s.ChapterId == chapters[0].Id, ct);
        Assert.Equal(ChapterUpscaleSyncStatus.Unreadable, state.Status);
        Assert.Equal(1, state.FailureCount);
    }

    [Fact]
    public async Task Run_CompleteV2Marker_ProducesSyncedRowsWithMappedOverrides()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        List<Chapter> chapters = await SeedChaptersAsync(1);
        ChapterUpscaleTestSupport.CreateArchiveFile(
            _archiveRoot,
            chapters[0],
            ("001.jpg", ChapterUpscaleTestSupport.ImageBytes("001")),
            ("002.png", ChapterUpscaleTestSupport.ImageBytes("002")),
            (
                "upscaler.json",
                System.Text.Encoding.UTF8.GetBytes(
                    ChapterUpscaleTestSupport.MarkerWithPagesJson(
                        ChapterUpscaleTestSupport.V2PageJson(
                            "001",
                            modelId: 1,
                            rawSourceFileName: "scans/001.jpg",
                            preprocessingJson: """{"maxDimension":1200,"maxDimensionApplied":true}""",
                            encodingJson: """{"compressionFormat":2,"quality":85}"""
                        )
                            + ","
                            + ChapterUpscaleTestSupport.V2PageJson(
                                "002",
                                modelId: 1_000_001,
                                upscaledAt: "2026-01-02T03:04:05Z"
                            ),
                        ChapterUpscaleTestSupport.ModelsUsedJson(
                            (1, null),
                            (1_000_001, "custom.onnx")
                        ),
                        compressionFormat: (int)CompressionFormat.Png,
                        quality: 80
                    )
                )
            )
        );

        ChapterUpscaleBackfillSummary summary = await CreateServiceWith(RealMarkerService())
            .RunAsync(ct);

        Assert.Equal(1, summary.ChaptersSynced);
        List<ChapterPageUpscale> rows = await _context
            .ChapterPageUpscales.AsNoTracking()
            .Include(p => p.ChapterPage)
            .Include(p => p.ModelFile)
            .Where(p => p.ChapterPage.ChapterId == chapters[0].Id)
            .OrderBy(p => p.ChapterPage.PageIndex)
            .ToListAsync(ct);
        Assert.Equal(2, rows.Count);
        Assert.Equal(UpscaleModel.MangaJaNai2x1200pV1Esrgan70k, rows[0].Model);
        Assert.Equal(
            UpscaleModelMapping.GetFileName(UpscaleModel.MangaJaNai2x1200pV1Esrgan70k),
            rows[0].ModelFile!.FileName
        );
        Assert.Equal("scans/001.jpg", rows[0].ChapterPage.EntryName);
        Assert.Equal("001.jpg", rows[0].OutputEntryName);
        Assert.Equal(CompressionFormat.Webp, rows[0].CompressionFormat);
        Assert.Equal(85, rows[0].Quality);
        Assert.Equal(1200, rows[0].MaxDimension);
        Assert.True(rows[0].MaxDimensionApplied);
        Assert.Equal(100, rows[0].ChapterPage.Width);
        Assert.Equal(400, rows[0].UpscaledWidth);

        Assert.Null(rows[1].Model);
        Assert.Equal("custom.onnx", rows[1].ModelFile!.FileName);
        Assert.Equal("002.png", rows[1].ChapterPage.EntryName);
        Assert.Equal("002.png", rows[1].OutputEntryName);
        Assert.Equal(ScaleFactor.TwoX, rows[1].ScaleFactor);
        Assert.Equal(CompressionFormat.Png, rows[1].CompressionFormat);
        Assert.Equal(80, rows[1].Quality);
        Assert.Equal(new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc), rows[1].UpscaledAtUtc);
        Assert.Equal(
            ChapterUpscaleSyncStatus.Synced,
            (
                await _context
                    .ChapterUpscaleSyncStates.AsNoTracking()
                    .SingleAsync(s => s.ChapterId == chapters[0].Id, ct)
            ).Status
        );
    }

    [Fact]
    public async Task Run_FormatConversionMarkerWrittenByWriter_KeepsSourceEntryExtension()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        List<Chapter> chapters = await SeedChaptersAsync(1);
        File.Delete(chapters[0].UpscaledFullPath!);
        ChapterUpscaleTestSupport.CreateArchiveFile(
            _archiveRoot,
            chapters[0],
            ("001.webp", ChapterUpscaleTestSupport.ImageBytes("001")),
            ("010.webp", ChapterUpscaleTestSupport.ImageBytes("010"))
        );
        ChapterUpscaleTestSupport.WriteFullMarker(
            chapters[0].UpscaledFullPath!,
            new UpscalerProfile
            {
                Name = "profile",
                UpscalerMethod = UpscalerMethod.MangaJaNai,
                ScalingFactor = ScaleFactor.TwoX,
                CompressionFormat = CompressionFormat.Webp,
                Quality = 85,
            },
            ChapterUpscaleTestSupport.CompletePageMetadata(0, "scans/001.jpg", "001.webp"),
            ChapterUpscaleTestSupport.CompletePageMetadata(1, "scans/010.png", "010.webp")
        );

        ChapterUpscaleBackfillSummary summary = await CreateServiceWith(RealMarkerService())
            .RunAsync(ct);

        Assert.Equal(1, summary.ChaptersSynced);
        List<ChapterPageUpscale> rows = await _context
            .ChapterPageUpscales.AsNoTracking()
            .Include(p => p.ChapterPage)
            .Where(p => p.ChapterPage.ChapterId == chapters[0].Id)
            .OrderBy(p => p.ChapterPage.PageIndex)
            .ToListAsync(ct);
        Assert.Equal(["scans/001.jpg", "scans/010.png"], rows.Select(r => r.ChapterPage.EntryName));
        Assert.Equal(["001.webp", "010.webp"], rows.Select(r => r.OutputEntryName));
    }

    [Fact]
    public async Task Run_ManyChaptersInOnePass_KeepsChangeTrackerBoundedAndSecondPassIsIdempotent()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        const int chapterCount = 20;
        List<Chapter> chapters = await SeedChaptersAsync(chapterCount);
        string markerJson = ChapterUpscaleTestSupport.MarkerWithPagesJson(
            ChapterUpscaleTestSupport.V2PageJson("001", modelId: 1)
                + ","
                + ChapterUpscaleTestSupport.V2PageJson("002", modelId: 1_000_001),
            ChapterUpscaleTestSupport.ModelsUsedJson((1, null), (1_000_001, "loop-custom.onnx"))
        );
        foreach (Chapter chapter in chapters)
        {
            ChapterUpscaleTestSupport.CreateArchiveFile(
                _archiveRoot,
                chapter,
                ("001.jpg", ChapterUpscaleTestSupport.ImageBytes("001")),
                ("002.png", ChapterUpscaleTestSupport.ImageBytes("002")),
                ("upscaler.json", System.Text.Encoding.UTF8.GetBytes(markerJson))
            );
        }

        _context.ChangeTracker.Clear();
        ChapterUpscaleMetadataBackfillService service = CreateServiceWith(
            RealMarkerService(),
            batchSize: 5
        );
        ChapterUpscaleBackfillSummary first = await service.RunAsync(ct);

        Assert.Equal(chapterCount, first.ChaptersSynced);
        Assert.Equal(chapterCount * 2, await _context.ChapterPageUpscales.CountAsync(ct));
        Assert.Equal(chapterCount, await _context.ChapterUpscaleSyncStates.CountAsync(ct));
        Assert.Equal(2, await _context.UpscaleModelFiles.CountAsync(ct));
        Assert.Empty(_context.ChangeTracker.Entries<ChapterPageUpscale>());
        Assert.Empty(_context.ChangeTracker.Entries<ChapterUpscaleSyncState>());
        Assert.Empty(_context.ChangeTracker.Entries<UpscaleModelFile>());

        var firstProjection = await _context
            .ChapterPageUpscales.AsNoTracking()
            .Include(p => p.ChapterPage)
            .OrderBy(p => p.ChapterPage.ChapterId)
            .ThenBy(p => p.ChapterPage.PageIndex)
            .Select(p => new
            {
                p.ChapterPage.ChapterId,
                p.ChapterPage.PageIndex,
                p.Model,
                p.ModelFileId,
                SourceEntryName = p.ChapterPage.EntryName,
                p.OutputEntryName,
            })
            .ToListAsync(ct);
        List<(
            int ChapterId,
            int PageIndex,
            UpscaleModel? Model,
            int? ModelFileId,
            string? Source,
            string? Output
        )> firstRows = firstProjection
            .Select(p =>
                (
                    p.ChapterId,
                    p.PageIndex,
                    p.Model,
                    p.ModelFileId,
                    p.SourceEntryName,
                    p.OutputEntryName
                )
            )
            .ToList();

        ChapterUpscaleBackfillSummary second = await service.RunAsync(ct);

        Assert.Equal(chapterCount, second.ChaptersSkipped);
        Assert.Equal(0, second.ChaptersSynced);
        Assert.Equal(chapterCount * 2, await _context.ChapterPageUpscales.CountAsync(ct));
        Assert.Equal(chapterCount, await _context.ChapterUpscaleSyncStates.CountAsync(ct));
        Assert.Equal(2, await _context.UpscaleModelFiles.CountAsync(ct));
        Assert.Empty(_context.ChangeTracker.Entries<ChapterPageUpscale>());
        Assert.Empty(_context.ChangeTracker.Entries<ChapterUpscaleSyncState>());
        Assert.Empty(_context.ChangeTracker.Entries<UpscaleModelFile>());
        var secondProjection = await _context
            .ChapterPageUpscales.AsNoTracking()
            .Include(p => p.ChapterPage)
            .OrderBy(p => p.ChapterPage.ChapterId)
            .ThenBy(p => p.ChapterPage.PageIndex)
            .Select(p => new
            {
                p.ChapterPage.ChapterId,
                p.ChapterPage.PageIndex,
                p.Model,
                p.ModelFileId,
                SourceEntryName = p.ChapterPage.EntryName,
                p.OutputEntryName,
            })
            .ToListAsync(ct);
        List<(
            int ChapterId,
            int PageIndex,
            UpscaleModel? Model,
            int? ModelFileId,
            string? Source,
            string? Output
        )> secondRows = secondProjection
            .Select(p =>
                (
                    p.ChapterId,
                    p.PageIndex,
                    p.Model,
                    p.ModelFileId,
                    p.SourceEntryName,
                    p.OutputEntryName
                )
            )
            .ToList();
        Assert.Equal(firstRows, secondRows);
    }

    private static IUpscalerJsonHandlingService RealMarkerService() =>
        new UpscalerJsonHandlingService(
            NullLogger<UpscalerJsonHandlingService>.Instance,
            new GenericFileSystem()
        );

    private ChapterUpscaleMetadataBackfillService CreateServiceWith(
        IUpscalerJsonHandlingService marker,
        int batchSize = 50
    ) =>
        new(
            _context,
            new ChapterUpscaleSyncService(
                _context,
                marker,
                NullLogger<ChapterUpscaleSyncService>.Instance
            ),
            Options.Create(new ChapterUpscaleBackfillOptions { BatchSize = batchSize }),
            NullLogger<ChapterUpscaleMetadataBackfillService>.Instance
        );

    private static UpscalerMarkerPageJsonDto MarkerPage(string fileName, int modelId) =>
        new()
        {
            FileName = fileName,
            UpscalerConfig = new UpscalerMarkerPageUpscalerConfigJsonDto
            {
                UpscalerVersion = "v1",
                ExecutionSide = "server",
                Model = modelId,
            },
            Dimensions = new UpscalerMarkerPageDimensionsJsonDto
            {
                Original = new UpscalerMarkerDimensionsValueJsonDto { Width = 100, Height = 200 },
                Final = new UpscalerMarkerDimensionsValueJsonDto { Width = 400, Height = 800 },
            },
            UpscaledAtUtc = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc),
            IsColor = false,
        };

    private ChapterUpscaleMetadataBackfillService CreateService(int batchSize = 50) =>
        new(
            _context,
            _sync,
            Options.Create(new ChapterUpscaleBackfillOptions { BatchSize = batchSize }),
            NullLogger<ChapterUpscaleMetadataBackfillService>.Instance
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
