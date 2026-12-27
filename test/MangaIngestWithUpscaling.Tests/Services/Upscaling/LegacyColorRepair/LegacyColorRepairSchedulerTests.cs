using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.Upscaling.LegacyColorRepair;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace MangaIngestWithUpscaling.Tests.Services.Upscaling.LegacyColorRepair;

/// <summary>
/// Behaviour of <see cref="LegacyColorRepairScheduler" />: the database-only eligibility decision
/// (sync state, repair state, active tasks) and the enqueue. The scheduler must never open or
/// decode an archive — the corrupt-pair test pins that: garbage bytes at both paths still schedule,
/// because only the stat-based fingerprint runs here.
/// </summary>
public class LegacyColorRepairSchedulerTests : IAsyncDisposable
{
    private readonly TestDatabaseHelper.TestDbContext _testDb;
    private readonly ApplicationDbContext _context;
    private readonly string _tempRoot;
    private readonly RecordingTaskQueue _taskQueue;

    public LegacyColorRepairSchedulerTests()
    {
        _testDb = TestDatabaseHelper.CreateDatabase();
        _context = _testDb.Context;
        _tempRoot = Directory.CreateTempSubdirectory("miwu-legacy-scheduler").FullName;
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

    private LegacyColorRepairScheduler CreateScheduler(
        ApplicationDbContext? context = null,
        RecordingTaskQueue? taskQueue = null
    )
    {
        ApplicationDbContext ctx = context ?? _context;
        return new LegacyColorRepairScheduler(
            ctx,
            new LegacyColorRepairStateService(ctx),
            taskQueue ?? _taskQueue,
            NullLogger<LegacyColorRepairScheduler>.Instance
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TryScheduleAsync_DecisiveMarkerStates_EnqueueTheRoutingRepair()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        // LegacyMarker: the marker decided the rows, not the colour routing.
        LegacyColorRepairTestSupport.SeededChapterPair legacy =
            await LegacyColorRepairTestSupport.SeedChapterPairAsync(_context, _tempRoot, "legacy");
        LegacyColorRepairTestSupport.WriteGarbagePair(legacy);
        await SeedSyncStatusAsync(legacy.Chapter.Id, ChapterUpscaleSyncStatus.LegacyMarker, ct);
        Assert.True(await CreateScheduler().TryScheduleAsync(legacy.Chapter.Id, ct));

        // NoMarker: nothing was ever captured.
        LegacyColorRepairTestSupport.SeededChapterPair noMarker =
            await LegacyColorRepairTestSupport.SeedChapterPairAsync(
                _context,
                _tempRoot,
                "nomarker"
            );
        LegacyColorRepairTestSupport.WriteGarbagePair(noMarker);
        await SeedSyncStatusAsync(noMarker.Chapter.Id, ChapterUpscaleSyncStatus.NoMarker, ct);
        Assert.True(await CreateScheduler().TryScheduleAsync(noMarker.Chapter.Id, ct));

        // Missing sync state at all: the one-time repair may still be owed.
        LegacyColorRepairTestSupport.SeededChapterPair missing =
            await LegacyColorRepairTestSupport.SeedChapterPairAsync(_context, _tempRoot, "missing");
        LegacyColorRepairTestSupport.WriteGarbagePair(missing);
        Assert.True(await CreateScheduler().TryScheduleAsync(missing.Chapter.Id, ct));

        // Synced without any per-page detail: the sync wrote nothing usable.
        LegacyColorRepairTestSupport.SeededChapterPair syncedBare =
            await LegacyColorRepairTestSupport.SeedChapterPairAsync(_context, _tempRoot, "synced");
        LegacyColorRepairTestSupport.WriteGarbagePair(syncedBare);
        await SeedSyncStatusAsync(syncedBare.Chapter.Id, ChapterUpscaleSyncStatus.Synced, ct);
        Assert.True(await CreateScheduler().TryScheduleAsync(syncedBare.Chapter.Id, ct));

        LegacyColorRoutingRepairTask[] tasks =
        [
            .. _taskQueue.Enqueued.OfType<LegacyColorRoutingRepairTask>(),
        ];
        Assert.Equal(4, tasks.Length);
        Assert.Equal(
            [legacy.Chapter.Id, noMarker.Chapter.Id, missing.Chapter.Id, syncedBare.Chapter.Id],
            tasks.Select(t => t.ChapterId)
        );
        Assert.Equal(
            [
                legacy.Chapter.FileName,
                noMarker.Chapter.FileName,
                missing.Chapter.FileName,
                syncedBare.Chapter.FileName,
            ],
            tasks.Select(t => t.FriendlyEntryName)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TryScheduleAsync_SyncedWithRecordedDetail_DoesNotSchedule()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        LegacyColorRepairTestSupport.SeededChapterPair pair =
            await LegacyColorRepairTestSupport.SeedChapterPairAsync(_context, _tempRoot, "detail");
        LegacyColorRepairTestSupport.WriteGarbagePair(pair);
        await SeedSyncStatusAsync(pair.Chapter.Id, ChapterUpscaleSyncStatus.Synced, ct);
        _context.ChapterPageUpscales.Add(
            new ChapterPageUpscale
            {
                ChapterId = pair.Chapter.Id,
                PageIndex = 0,
                IsGrayscale = true,
            }
        );
        await _context.SaveChangesAsync(ct);

        Assert.False(await CreateScheduler().TryScheduleAsync(pair.Chapter.Id, ct));
        Assert.Empty(_taskQueue.Enqueued);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TryScheduleAsync_UnreadableMarker_DoesNotSchedule()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        LegacyColorRepairTestSupport.SeededChapterPair pair =
            await LegacyColorRepairTestSupport.SeedChapterPairAsync(
                _context,
                _tempRoot,
                "unreadable"
            );
        LegacyColorRepairTestSupport.WriteGarbagePair(pair);
        await SeedSyncStatusAsync(pair.Chapter.Id, ChapterUpscaleSyncStatus.Unreadable, ct);

        Assert.False(await CreateScheduler().TryScheduleAsync(pair.Chapter.Id, ct));
        Assert.Empty(_taskQueue.Enqueued);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TryScheduleAsync_UnusableChapterOrMissingArchives_DoesNotSchedule()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        // Not upscaled: there is no legacy pair to repair.
        LegacyColorRepairTestSupport.SeededChapterPair notUpscaled =
            await LegacyColorRepairTestSupport.SeedChapterPairAsync(
                _context,
                _tempRoot,
                "notupscaled",
                isUpscaled: false
            );
        LegacyColorRepairTestSupport.WriteGarbagePair(notUpscaled);
        Assert.False(await CreateScheduler().TryScheduleAsync(notUpscaled.Chapter.Id, ct));

        // The upscaled archive is missing: the fingerprint is null and nothing is scheduled.
        LegacyColorRepairTestSupport.SeededChapterPair missing =
            await LegacyColorRepairTestSupport.SeedChapterPairAsync(
                _context,
                _tempRoot,
                "missingfile"
            );
        LegacyColorRepairTestSupport.WriteCbz(missing.SourcePath, ("001.png", new byte[] { 1 }));
        Assert.False(await CreateScheduler().TryScheduleAsync(missing.Chapter.Id, ct));

        Assert.Empty(_taskQueue.Enqueued);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TryScheduleAsync_SettledDecisionForTheCurrentPair_DoesNotEnqueueRepeatedly()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        LegacyColorRepairTestSupport.SeededChapterPair pair =
            await LegacyColorRepairTestSupport.SeedChapterPairAsync(_context, _tempRoot, "settled");
        LegacyColorRepairTestSupport.WriteGarbagePair(pair);
        string fingerprint = pair.CurrentPairFingerprint;
        _context.ChapterLegacyColorRepairStates.Add(
            new ChapterLegacyColorRepairState
            {
                ChapterId = pair.Chapter.Id,
                Status = ChapterLegacyColorRepairStatus.Completed,
                AlgorithmVersion = LegacyColorRepairConstants.AlgorithmVersion,
                ArchiveFingerprint = fingerprint,
            }
        );
        await _context.SaveChangesAsync(ct);

        LegacyColorRepairScheduler scheduler = CreateScheduler();
        Assert.False(await scheduler.TryScheduleAsync(pair.Chapter.Id, ct));
        Assert.False(await scheduler.TryScheduleAsync(pair.Chapter.Id, ct));
        Assert.Empty(_taskQueue.Enqueued);

        // A changed pair makes the settled decision stale: the chapter schedules again.
        File.AppendAllBytes(pair.UpscaledPath, [9, 9]);
        Assert.True(await scheduler.TryScheduleAsync(pair.Chapter.Id, ct));
        Assert.Single(_taskQueue.Enqueued);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TryScheduleAsync_ActiveClaimOrBackoffFailure_DoesNotSchedule()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        // An unexpired claim: another worker's analysis is in flight.
        LegacyColorRepairTestSupport.SeededChapterPair claimed =
            await LegacyColorRepairTestSupport.SeedChapterPairAsync(_context, _tempRoot, "claimed");
        LegacyColorRepairTestSupport.WriteGarbagePair(claimed);
        _context.ChapterLegacyColorRepairStates.Add(
            new ChapterLegacyColorRepairState
            {
                ChapterId = claimed.Chapter.Id,
                Status = ChapterLegacyColorRepairStatus.Claimed,
                ClaimToken = "worker-token",
                ClaimExpiresUtc = DateTime.UtcNow.AddMinutes(10),
            }
        );
        await _context.SaveChangesAsync(ct);
        Assert.False(await CreateScheduler().TryScheduleAsync(claimed.Chapter.Id, ct));

        // A failure inside its backoff window.
        LegacyColorRepairTestSupport.SeededChapterPair failed =
            await LegacyColorRepairTestSupport.SeedChapterPairAsync(_context, _tempRoot, "failed");
        LegacyColorRepairTestSupport.WriteGarbagePair(failed);
        _context.ChapterLegacyColorRepairStates.Add(
            new ChapterLegacyColorRepairState
            {
                ChapterId = failed.Chapter.Id,
                Status = ChapterLegacyColorRepairStatus.Failed,
                ArchiveFingerprint = failed.CurrentPairFingerprint,
                FailureCount = 1,
                LastAttemptUtc = DateTime.UtcNow,
            }
        );
        await _context.SaveChangesAsync(ct);
        Assert.False(await CreateScheduler().TryScheduleAsync(failed.Chapter.Id, ct));

        Assert.Empty(_taskQueue.Enqueued);
    }

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData("upscale")]
    [InlineData("repair")]
    [InlineData("routing")]
    [InlineData("merge")]
    public async Task TryScheduleAsync_ActiveTaskOwningTheChapter_DoesNotSchedule(string kind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        LegacyColorRepairTestSupport.SeededChapterPair pair =
            await LegacyColorRepairTestSupport.SeedChapterPairAsync(
                _context,
                _tempRoot,
                $"blocked-{kind}"
            );
        LegacyColorRepairTestSupport.WriteGarbagePair(pair);

        BaseTask blocking = kind switch
        {
            "upscale" => new UpscaleTask { ChapterId = pair.Chapter.Id },
            "repair" => new RepairUpscaleTask { ChapterId = pair.Chapter.Id },
            "routing" => new LegacyColorRoutingRepairTask { ChapterId = pair.Chapter.Id },
            _ => new MergeMangaTask(pair.Manga, [pair.Manga]),
        };
        _context.PersistedTasks.Add(
            new PersistedTask { Status = PersistedTaskStatus.Pending, Data = blocking }
        );
        await _context.SaveChangesAsync(ct);

        Assert.False(await CreateScheduler().TryScheduleAsync(pair.Chapter.Id, ct));
        Assert.Empty(_taskQueue.Enqueued);

        // A completed task no longer blocks: the same chapter schedules once the task settles.
        PersistedTask row = await _context.PersistedTasks.SingleAsync(
            t => t.Status == PersistedTaskStatus.Pending,
            ct
        );
        row.Status = PersistedTaskStatus.Completed;
        await _context.SaveChangesAsync(ct);
        Assert.True(await CreateScheduler().TryScheduleAsync(pair.Chapter.Id, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TryScheduleAsync_ProcessingTaskAlsoBlocks()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        LegacyColorRepairTestSupport.SeededChapterPair pair =
            await LegacyColorRepairTestSupport.SeedChapterPairAsync(
                _context,
                _tempRoot,
                "processing"
            );
        LegacyColorRepairTestSupport.WriteGarbagePair(pair);
        _context.PersistedTasks.Add(
            new PersistedTask
            {
                Status = PersistedTaskStatus.Processing,
                Data = new UpscaleTask { ChapterId = pair.Chapter.Id },
            }
        );
        await _context.SaveChangesAsync(ct);

        Assert.False(await CreateScheduler().TryScheduleAsync(pair.Chapter.Id, ct));
        Assert.Empty(_taskQueue.Enqueued);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TryScheduleAsync_CorruptArchives_StillSchedulesWithoutDecoding()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        LegacyColorRepairTestSupport.SeededChapterPair pair =
            await LegacyColorRepairTestSupport.SeedChapterPairAsync(_context, _tempRoot, "corrupt");
        // Garbage bytes are not a zip and not decodable by anything; the scheduler only stats.
        LegacyColorRepairTestSupport.WriteGarbagePair(pair);

        Assert.True(await CreateScheduler().TryScheduleAsync(pair.Chapter.Id, ct));
        LegacyColorRoutingRepairTask task = Assert.Single(
            _taskQueue.Enqueued.OfType<LegacyColorRoutingRepairTask>()
        );
        Assert.Equal(pair.Chapter.Id, task.ChapterId);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TryScheduleAsync_CancelledToken_PropagatesCancellation()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        LegacyColorRepairTestSupport.SeededChapterPair pair =
            await LegacyColorRepairTestSupport.SeedChapterPairAsync(
                _context,
                _tempRoot,
                "cancelled"
            );
        LegacyColorRepairTestSupport.WriteGarbagePair(pair);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CreateScheduler()
                .TryScheduleAsync(pair.Chapter.Id, new CancellationToken(canceled: true))
        );
        Assert.Empty(_taskQueue.Enqueued);
    }

    private async Task SeedSyncStatusAsync(
        int chapterId,
        ChapterUpscaleSyncStatus status,
        CancellationToken ct
    )
    {
        _context.ChapterUpscaleSyncStates.Add(
            new ChapterUpscaleSyncState { ChapterId = chapterId, Status = status }
        );
        await _context.SaveChangesAsync(ct);
    }
}
