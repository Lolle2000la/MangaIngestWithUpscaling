using System.Data;
using System.Data.Common;
using System.IO.Compression;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.Upscaling;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.Upscaling;

/// <summary>
/// Behavior of <see cref="ChapterUpscaleSyncService" /> against real CBZ files and the real marker
/// reader: schema-2 pages, legacy markers, missing/corrupt/malformed archives, the stale-fingerprint
/// guard and the failure bookkeeping.
/// </summary>
public class ChapterUpscaleSyncServiceTests : IAsyncDisposable
{
    private readonly TestDatabaseHelper.TestDbContext _testDb;
    private readonly ApplicationDbContext _context;
    private readonly ChapterUpscaleSyncService _service;
    private readonly string _archiveRoot;

    public ChapterUpscaleSyncServiceTests()
    {
        _testDb = TestDatabaseHelper.CreateDatabase();
        _context = _testDb.Context;
        _archiveRoot = Path.Combine(Path.GetTempPath(), $"miwu-sync-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_archiveRoot);
        IUpscalerJsonHandlingService markerService = new UpscalerJsonHandlingService(
            NullLogger<UpscalerJsonHandlingService>.Instance,
            Substitute.For<IFileSystem>()
        );
        _service = new ChapterUpscaleSyncService(
            _context,
            markerService,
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
    public async Task Sync_MarkerWithPages_ReplacesRowsAndRecordsSyncedState()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Chapter chapter = await SeedChapterWithArchiveAsync([
            ("001.jpg", ChapterUpscaleTestSupport.ImageBytes("001")),
            ("002.png", ChapterUpscaleTestSupport.ImageBytes("002")),
            (
                "upscaler.json",
                System.Text.Encoding.UTF8.GetBytes(
                    ChapterUpscaleTestSupport.MarkerWithPagesJson(
                        ChapterUpscaleTestSupport.PageJson(
                            0,
                            "\"model\":1,\"modelFileName\":\"a.onnx\",\"upscalerVersion\":\"v1\""
                        )
                            + ","
                            + ChapterUpscaleTestSupport.PageJson(
                                1,
                                "\"modelFileName\":\"b.onnx\",\"executionSide\":2,\"upscaledAt\":\"2026-01-02T03:04:05Z\",\"originalWidth\":100,\"originalHeight\":200,\"upscaledWidth\":400,\"upscaledHeight\":800,\"scaleFactor\":2"
                            )
                    )
                )
            ),
        ]);

        ChapterUpscaleSyncResult result = await _service.SyncChapterAsync(
            chapter.Id,
            chapter.UpscaledFullPath!,
            ct
        );

        Assert.Equal(ChapterUpscaleSyncOutcome.Synced, result.Outcome);
        Assert.Equal(2, result.PagesWritten);

        List<ChapterPageUpscale> rows = await _context
            .ChapterPageUpscales.AsNoTracking()
            .Include(p => p.ModelFile)
            .Where(p => p.ChapterId == chapter.Id)
            .OrderBy(p => p.PageIndex)
            .ToListAsync(ct);
        Assert.Equal(2, rows.Count);
        Assert.Equal(UpscaleModel.MangaJaNai2x1200pV1Esrgan70k, rows[0].Model);
        Assert.Equal("a.onnx", rows[0].ModelFile!.FileName);
        Assert.Equal("v1", rows[0].UpscalerVersion);
        Assert.Null(rows[1].Model);
        Assert.Equal("b.onnx", rows[1].ModelFile!.FileName);
        Assert.Equal(UpscaleExecutionSide.Worker, rows[1].ExecutionSide);
        Assert.Equal(new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc), rows[1].UpscaledAtUtc);
        Assert.Equal(100, rows[1].OriginalWidth);
        Assert.Equal(800, rows[1].UpscaledHeight);

        // The marker pages carry no entry names, so the reconciliation completes both sides from
        // the archive's image entries by PageIndex (natural order: 001.jpg, 002.png): the output
        // side always takes the actual entry name, and a missing source name is completed with
        // the same entry. The encoding snapshot stays unknown because the marker never recorded one.
        Assert.Equal("001.jpg", rows[0].SourceEntryName);
        Assert.Equal("001.jpg", rows[0].OutputEntryName);
        Assert.Equal("002.png", rows[1].SourceEntryName);
        Assert.Equal("002.png", rows[1].OutputEntryName);
        Assert.All(rows, r =>
        {
            Assert.Null(r.CompressionFormat);
            Assert.Null(r.Quality);
        });

        ChapterUpscaleSyncState state = await _context
            .ChapterUpscaleSyncStates.AsNoTracking()
            .SingleAsync(s => s.ChapterId == chapter.Id, ct);
        FileInfo info = new(chapter.UpscaledFullPath!);
        Assert.Equal(ChapterUpscaleSyncStatus.Synced, state.Status);
        Assert.Equal(info.Length, state.ArchiveLength);
        Assert.Equal(0, state.FailureCount);
        Assert.Null(state.LastFailureMessage);
    }

    [Fact]
    public async Task Sync_MarkerWithPages_ReconcilesNamesAgainstArchiveEntriesAndKeepsEncodingSnapshot()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Chapter chapter = await SeedChapterWithArchiveAsync([
            ("001.jpg", ChapterUpscaleTestSupport.ImageBytes("001")),
            ("002.png", ChapterUpscaleTestSupport.ImageBytes("002")),
            (
                "upscaler.json",
                System.Text.Encoding.UTF8.GetBytes(
                    ChapterUpscaleTestSupport.MarkerWithPagesJson(
                        // Page 0 carries a stale output name from before an extension rename and
                        // its own encoding snapshot: the reconciliation refreshes the output side
                        // to the archive's actual entry (the stale name cannot survive) while the
                        // source name the marker recorded stays and the encoding values pass
                        // through — Avif's stored 0 included. Page 1 carries nothing, so the
                        // archive entry completes both sides.
                        ChapterUpscaleTestSupport.PageJson(
                            0,
                            "\"sourceEntryName\":\"pages/001.jpg\",\"outputEntryName\":\"pages/001.avif\",\"compressionFormat\":0,\"quality\":90"
                        )
                            + ","
                            + ChapterUpscaleTestSupport.PageJson(1)
                    )
                )
            ),
        ]);

        ChapterUpscaleSyncResult result = await _service.SyncChapterAsync(
            chapter.Id,
            chapter.UpscaledFullPath!,
            ct
        );

        Assert.Equal(ChapterUpscaleSyncOutcome.Synced, result.Outcome);

        List<ChapterPageUpscale> rows = await _context
            .ChapterPageUpscales.AsNoTracking()
            .Where(p => p.ChapterId == chapter.Id)
            .OrderBy(p => p.PageIndex)
            .ToListAsync(ct);
        Assert.Equal(2, rows.Count);

        // The marker's source name survives (the archive attests the output, not the source), but
        // the stale output name is replaced by the archive's actual entry.
        Assert.Equal("pages/001.jpg", rows[0].SourceEntryName);
        Assert.Equal("001.jpg", rows[0].OutputEntryName);
        // Avif is the defined value 0: it must survive the sync as 0, not collapse to NULL the way
        // the other nullable per-page enums collapse their Unknown (0).
        Assert.Equal(CompressionFormat.Avif, rows[0].CompressionFormat);
        Assert.Equal(90, rows[0].Quality);

        Assert.Equal("002.png", rows[1].SourceEntryName);
        Assert.Equal("002.png", rows[1].OutputEntryName);
        Assert.Null(rows[1].CompressionFormat);
        Assert.Null(rows[1].Quality);
    }

    [Fact]
    public async Task Sync_ExtensionRenamedArchive_RefreshesStaleMarkerOutputNamesFromTheActualEntries()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        // The archive's entries carry the extension the image filter renamed them to (.webp),
        // while the marker still records the pre-rename names (.jpg) — a stale marker.
        Chapter chapter = await SeedChapterWithArchiveAsync([
            ("001.webp", ChapterUpscaleTestSupport.ImageBytes("001")),
            ("002.webp", ChapterUpscaleTestSupport.ImageBytes("002")),
            (
                "upscaler.json",
                System.Text.Encoding.UTF8.GetBytes(
                    ChapterUpscaleTestSupport.MarkerWithPagesJson(
                        ChapterUpscaleTestSupport.PageJson(
                            0,
                            "\"sourceEntryName\":\"001.jpg\",\"outputEntryName\":\"001.jpg\""
                        )
                            + ","
                            + ChapterUpscaleTestSupport.PageJson(
                                1,
                                "\"sourceEntryName\":\"002.jpg\",\"outputEntryName\":\"002.jpg\""
                            )
                    )
                )
            ),
        ]);

        ChapterUpscaleSyncResult result = await _service.SyncChapterAsync(
            chapter.Id,
            chapter.UpscaledFullPath!,
            ct
        );

        Assert.Equal(ChapterUpscaleSyncOutcome.Synced, result.Outcome);
        Assert.Equal(2, result.PagesWritten);

        List<ChapterPageUpscale> rows = await _context
            .ChapterPageUpscales.AsNoTracking()
            .Where(p => p.ChapterId == chapter.Id)
            .OrderBy(p => p.PageIndex)
            .ToListAsync(ct);
        // The output side always takes the archive's actual entry name — the stale marker names
        // cannot survive. The source side keeps the marker's value: the archive attests the
        // output, not the source.
        Assert.Equal("001.jpg", rows[0].SourceEntryName);
        Assert.Equal("001.webp", rows[0].OutputEntryName);
        Assert.Equal("002.jpg", rows[1].SourceEntryName);
        Assert.Equal("002.webp", rows[1].OutputEntryName);

        ChapterUpscaleSyncState state = await _context
            .ChapterUpscaleSyncStates.AsNoTracking()
            .SingleAsync(s => s.ChapterId == chapter.Id, ct);
        Assert.Equal(ChapterUpscaleSyncStatus.Synced, state.Status);
    }

    [Fact]
    public async Task Sync_MarkerWithExtraPagesBeyondTheArchiveEntries_DropsTheStalePages()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        // The archive carries a single image entry while the marker still records pages 0..2 —
        // e.g. a stale marker left behind by a failed filter rewrite.
        Chapter chapter = await SeedChapterWithArchiveAsync([
            ("001.jpg", ChapterUpscaleTestSupport.ImageBytes("001")),
            (
                "upscaler.json",
                System.Text.Encoding.UTF8.GetBytes(
                    ChapterUpscaleTestSupport.MarkerWithPagesJson(
                        ChapterUpscaleTestSupport.PageJson(0, "\"outputEntryName\":\"001.jpg\"")
                            + ","
                            + ChapterUpscaleTestSupport.PageJson(
                                1,
                                "\"outputEntryName\":\"002.jpg\""
                            )
                            + ","
                            + ChapterUpscaleTestSupport.PageJson(
                                2,
                                "\"outputEntryName\":\"003.jpg\""
                            )
                    )
                )
            ),
        ]);

        ChapterUpscaleSyncResult result = await _service.SyncChapterAsync(
            chapter.Id,
            chapter.UpscaledFullPath!,
            ct
        );

        // Only the page the archive still carries survives; the two stale records are dropped
        // instead of being resurrected, and the chapter still syncs.
        Assert.Equal(ChapterUpscaleSyncOutcome.Synced, result.Outcome);
        Assert.Equal(1, result.PagesWritten);
        List<ChapterPageUpscale> rows = await _context
            .ChapterPageUpscales.AsNoTracking()
            .Where(p => p.ChapterId == chapter.Id)
            .OrderBy(p => p.PageIndex)
            .ToListAsync(ct);
        ChapterPageUpscale row = Assert.Single(rows);
        Assert.Equal(0, row.PageIndex);
        Assert.Equal("001.jpg", row.OutputEntryName);

        ChapterUpscaleSyncState state = await _context
            .ChapterUpscaleSyncStates.AsNoTracking()
            .SingleAsync(s => s.ChapterId == chapter.Id, ct);
        Assert.Equal(ChapterUpscaleSyncStatus.Synced, state.Status);
    }

    [Fact]
    public async Task Sync_MarkerSourceNames_ArePreservedWhenPresentAndCompletedWhenMissing()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Chapter chapter = await SeedChapterWithArchiveAsync([
            ("001.jpg", ChapterUpscaleTestSupport.ImageBytes("001")),
            ("002.png", ChapterUpscaleTestSupport.ImageBytes("002")),
            (
                "upscaler.json",
                System.Text.Encoding.UTF8.GetBytes(
                    ChapterUpscaleTestSupport.MarkerWithPagesJson(
                        // Page 0 carries a source name: it must survive untouched (the upscaled
                        // archive attests the output, not the source). Page 1 carries none: the
                        // archive's entry at its index completes it best-effort.
                        ChapterUpscaleTestSupport.PageJson(
                            0,
                            "\"sourceEntryName\":\"originals/001.jpg\",\"outputEntryName\":\"001.jpg\""
                        )
                            + ","
                            + ChapterUpscaleTestSupport.PageJson(1)
                    )
                )
            ),
        ]);

        ChapterUpscaleSyncResult result = await _service.SyncChapterAsync(
            chapter.Id,
            chapter.UpscaledFullPath!,
            ct
        );

        Assert.Equal(ChapterUpscaleSyncOutcome.Synced, result.Outcome);
        List<ChapterPageUpscale> rows = await _context
            .ChapterPageUpscales.AsNoTracking()
            .Where(p => p.ChapterId == chapter.Id)
            .OrderBy(p => p.PageIndex)
            .ToListAsync(ct);
        Assert.Equal(2, rows.Count);
        Assert.Equal("originals/001.jpg", rows[0].SourceEntryName);
        Assert.Equal("001.jpg", rows[0].OutputEntryName);
        Assert.Equal("002.png", rows[1].SourceEntryName);
        Assert.Equal("002.png", rows[1].OutputEntryName);
    }

    [Fact]
    public async Task Sync_ExactMarkerWithMatchingEntryNames_IsUnchanged()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Chapter chapter = await SeedChapterWithArchiveAsync([
            ("001.jpg", ChapterUpscaleTestSupport.ImageBytes("001")),
            ("002.png", ChapterUpscaleTestSupport.ImageBytes("002")),
            (
                "upscaler.json",
                System.Text.Encoding.UTF8.GetBytes(
                    ChapterUpscaleTestSupport.MarkerWithPagesJson(
                        ChapterUpscaleTestSupport.PageJson(
                            0,
                            "\"sourceEntryName\":\"001.jpg\",\"outputEntryName\":\"001.jpg\",\"modelFileName\":\"a.onnx\""
                        )
                            + ","
                            + ChapterUpscaleTestSupport.PageJson(
                                1,
                                "\"sourceEntryName\":\"002.png\",\"outputEntryName\":\"002.png\",\"modelFileName\":\"b.onnx\""
                            )
                    )
                )
            ),
        ]);

        ChapterUpscaleSyncResult result = await _service.SyncChapterAsync(
            chapter.Id,
            chapter.UpscaledFullPath!,
            ct
        );

        // A standard marker whose names already match the archive: the reconciliation leaves the
        // identity exactly as recorded — same set, same names — and the model files resolve as usual.
        Assert.Equal(ChapterUpscaleSyncOutcome.Synced, result.Outcome);
        Assert.Equal(2, result.PagesWritten);
        List<ChapterPageUpscale> rows = await _context
            .ChapterPageUpscales.AsNoTracking()
            .Include(p => p.ModelFile)
            .Where(p => p.ChapterId == chapter.Id)
            .OrderBy(p => p.PageIndex)
            .ToListAsync(ct);
        Assert.Equal(["001.jpg", "002.png"], rows.Select(r => r.SourceEntryName));
        Assert.Equal(["001.jpg", "002.png"], rows.Select(r => r.OutputEntryName));
        Assert.Equal(["a.onnx", "b.onnx"], rows.Select(r => r.ModelFile!.FileName));
    }

    [Fact]
    public async Task Sync_MarkerPages_WhenTheArchiveCannotBeEnumerated_KeepsTheRecordsTolerantly()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Chapter chapter = await SeedChapterWithArchiveAsync([
            ("001.jpg", ChapterUpscaleTestSupport.ImageBytes("001")),
            (
                "upscaler.json",
                System.Text.Encoding.UTF8.GetBytes(
                    ChapterUpscaleTestSupport.MarkerWithPagesJson(
                        ChapterUpscaleTestSupport.PageJson(
                            0,
                            "\"sourceEntryName\":\"001.jpg\",\"outputEntryName\":\"001.jpg\""
                        )
                    )
                )
            ),
        ]);
        string archivePath = chapter.UpscaledFullPath!;
        FileInfo info = new(archivePath);
        long lengthBefore = info.Length;
        DateTime writeBefore = info.LastWriteTimeUtc;

        // Read the marker while the archive is still valid, then corrupt it: the reconciliation's
        // enumeration now fails, and the sync must stay tolerant — the marker records stand as
        // they are (no refresh, no drops) instead of the sync failing.
        UpscalerMarkerReadResult read = await new UpscalerJsonHandlingService(
            NullLogger<UpscalerJsonHandlingService>.Instance,
            Substitute.For<IFileSystem>()
        ).ReadUpscalerMarkerAsync(archivePath, ct);
        Assert.Equal(UpscalerMarkerReadStatus.Found, read.Status);
        File.WriteAllBytes(archivePath, System.Text.Encoding.UTF8.GetBytes("not a zip archive"));

        ChapterUpscaleSyncResult result = await _service.ApplyMarkerReadResultAsync(
            chapter.Id,
            archivePath,
            read,
            lengthBefore,
            writeBefore,
            ct
        );

        Assert.Equal(ChapterUpscaleSyncOutcome.Synced, result.Outcome);
        Assert.Equal(1, result.PagesWritten);
        ChapterPageUpscale row = await _context
            .ChapterPageUpscales.AsNoTracking()
            .SingleAsync(p => p.ChapterId == chapter.Id, ct);
        // No refresh and no drops were possible: the marker's own names stand.
        Assert.Equal(0, row.PageIndex);
        Assert.Equal("001.jpg", row.SourceEntryName);
        Assert.Equal("001.jpg", row.OutputEntryName);
        ChapterUpscaleSyncState state = await _context
            .ChapterUpscaleSyncStates.AsNoTracking()
            .SingleAsync(s => s.ChapterId == chapter.Id, ct);
        Assert.Equal(ChapterUpscaleSyncStatus.Synced, state.Status);
    }

    [Fact]
    public async Task Sync_LegacyMarker_GeneratesOneRowPerImageEntryInNaturalOrder()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Chapter chapter = await SeedChapterWithArchiveAsync([
            // Ordinal order would place "10.jpg" before "2.jpg"; natural order must not.
            ("2.jpg", ChapterUpscaleTestSupport.ImageBytes("2")),
            ("10.jpg", ChapterUpscaleTestSupport.ImageBytes("10")),
            ("1.png", ChapterUpscaleTestSupport.ImageBytes("1")),
            ("readme.txt", System.Text.Encoding.UTF8.GetBytes("not a page")),
            (
                "upscaler.json",
                System.Text.Encoding.UTF8.GetBytes(
                    ChapterUpscaleTestSupport.LegacyMarkerJson(scalingFactor: 3)
                )
            ),
        ]);

        ChapterUpscaleSyncResult result = await _service.SyncChapterAsync(
            chapter.Id,
            chapter.UpscaledFullPath!,
            ct
        );

        Assert.Equal(ChapterUpscaleSyncOutcome.LegacyMarker, result.Outcome);
        Assert.Equal(3, result.PagesWritten);

        List<ChapterPageUpscale> rows = await _context
            .ChapterPageUpscales.AsNoTracking()
            .Where(p => p.ChapterId == chapter.Id)
            .OrderBy(p => p.PageIndex)
            .ToListAsync(ct);
        Assert.Equal([0, 1, 2], rows.Select(r => r.PageIndex));
        Assert.All(rows, r =>
        {
            Assert.Equal(ScaleFactor.ThreeX, r.ScaleFactor);
            Assert.Null(r.Model);
            Assert.Null(r.ModelFileId);
            Assert.Null(r.ExecutionSide);
            Assert.Null(r.UpscalerVersion);
            Assert.Null(r.UpscaledAtUtc);
            Assert.Null(r.OriginalWidth);
            Assert.Null(r.OriginalHeight);
            Assert.Null(r.PreprocessedWidth);
            Assert.Null(r.PreprocessedHeight);
            Assert.Null(r.UpscaledWidth);
            Assert.Null(r.UpscaledHeight);
            Assert.Null(r.MaxDimension);
            Assert.Null(r.MaxDimensionSelected);
            Assert.Null(r.MaxDimensionApplied);
            Assert.Null(r.SmartDownscaleFactor);
            Assert.Null(r.IsGrayscale);
            // A legacy marker records no per-page data, so the encoding snapshot stays unknown.
            Assert.Null(r.CompressionFormat);
            Assert.Null(r.Quality);
        });

        // Best-effort identity: a legacy marker names no pages, so each row carries the archive's
        // image entry (natural order: 1.png, 2.jpg, 10.jpg) on both sides.
        Assert.Equal("1.png", rows[0].SourceEntryName);
        Assert.Equal("1.png", rows[0].OutputEntryName);
        Assert.Equal("2.jpg", rows[1].SourceEntryName);
        Assert.Equal("2.jpg", rows[1].OutputEntryName);
        Assert.Equal("10.jpg", rows[2].SourceEntryName);
        Assert.Equal("10.jpg", rows[2].OutputEntryName);

        ChapterUpscaleSyncState state = await _context
            .ChapterUpscaleSyncStates.AsNoTracking()
            .SingleAsync(s => s.ChapterId == chapter.Id, ct);
        Assert.Equal(ChapterUpscaleSyncStatus.LegacyMarker, state.Status);
        Assert.Equal(0, state.FailureCount);
    }

    [Fact]
    public async Task Sync_LegacyMarker_OutOfRangeScalingFactorMapsToUnknown()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Chapter chapter = await SeedChapterWithArchiveAsync([
            ("001.jpg", ChapterUpscaleTestSupport.ImageBytes("001")),
            (
                "upscaler.json",
                System.Text.Encoding.UTF8.GetBytes(
                    ChapterUpscaleTestSupport.LegacyMarkerJson(scalingFactor: 7)
                )
            ),
        ]);

        ChapterUpscaleSyncResult result = await _service.SyncChapterAsync(
            chapter.Id,
            chapter.UpscaledFullPath!,
            ct
        );

        Assert.Equal(ChapterUpscaleSyncOutcome.LegacyMarker, result.Outcome);
        ChapterPageUpscale row = await _context
            .ChapterPageUpscales.AsNoTracking()
            .SingleAsync(p => p.ChapterId == chapter.Id, ct);
        Assert.Null(row.ScaleFactor);
    }

    [Fact]
    public async Task Sync_ReadableArchiveWithoutMarker_ClearsRowsAndRecordsNoMarker()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Chapter chapter = await SeedChapterWithArchiveAsync([
            ("001.jpg", ChapterUpscaleTestSupport.ImageBytes("001")),
            (
                "upscaler.json",
                System.Text.Encoding.UTF8.GetBytes(ChapterUpscaleTestSupport.LegacyMarkerJson())
            ),
        ]);
        await _service.SyncChapterAsync(chapter.Id, chapter.UpscaledFullPath!, ct);
        Assert.Equal(1, await _context.ChapterPageUpscales.CountAsync(ct));

        // Rewrite the archive without the marker entry.
        File.Delete(chapter.UpscaledFullPath!);
        ChapterUpscaleTestSupport.WriteCbz(
            chapter.UpscaledFullPath!,
            ("001.jpg", ChapterUpscaleTestSupport.ImageBytes("001"))
        );

        ChapterUpscaleSyncResult result = await _service.SyncChapterAsync(
            chapter.Id,
            chapter.UpscaledFullPath!,
            ct
        );

        Assert.Equal(ChapterUpscaleSyncOutcome.NoMarker, result.Outcome);
        Assert.Equal(0, await _context.ChapterPageUpscales.CountAsync(ct));
        ChapterUpscaleSyncState state = await _context
            .ChapterUpscaleSyncStates.AsNoTracking()
            .SingleAsync(s => s.ChapterId == chapter.Id, ct);
        Assert.Equal(ChapterUpscaleSyncStatus.NoMarker, state.Status);
        Assert.Equal(0, state.FailureCount);
        Assert.NotNull(state.ArchiveLength);
    }

    [Fact]
    public async Task Sync_MissingArchiveOrNonCbz_IsUnreadableAndLeavesRowsUntouched()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Chapter chapter = await SeedChapterWithArchiveAsync([
            ("001.jpg", ChapterUpscaleTestSupport.ImageBytes("001")),
            (
                "upscaler.json",
                System.Text.Encoding.UTF8.GetBytes(ChapterUpscaleTestSupport.LegacyMarkerJson())
            ),
        ]);
        await _service.SyncChapterAsync(chapter.Id, chapter.UpscaledFullPath!, ct);
        Assert.Equal(1, await _context.ChapterPageUpscales.CountAsync(ct));

        // Missing file.
        File.Delete(chapter.UpscaledFullPath!);
        ChapterUpscaleSyncResult missing = await _service.SyncChapterAsync(
            chapter.Id,
            chapter.UpscaledFullPath!,
            ct
        );
        Assert.Equal(ChapterUpscaleSyncOutcome.Unreadable, missing.Outcome);
        Assert.NotNull(missing.ErrorMessage);

        // Non-.cbz extension.
        ChapterUpscaleSyncResult wrongExtension = await _service.SyncChapterAsync(
            chapter.Id,
            Path.Combine(_archiveRoot, "chapter.zip"),
            ct
        );
        Assert.Equal(ChapterUpscaleSyncOutcome.Unreadable, wrongExtension.Outcome);

        // The pre-existing rows survived both failed attempts.
        Assert.Equal(1, await _context.ChapterPageUpscales.CountAsync(ct));
        ChapterUpscaleSyncState state = await _context
            .ChapterUpscaleSyncStates.AsNoTracking()
            .SingleAsync(s => s.ChapterId == chapter.Id, ct);
        Assert.Equal(ChapterUpscaleSyncStatus.Unreadable, state.Status);
        Assert.Equal(2, state.FailureCount);
        Assert.NotNull(state.LastFailureMessage);
    }

    [Fact]
    public async Task Sync_CorruptZip_IsUnreadableAndIncrementsTheFailureCount()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Chapter chapter = await SeedChapterWithArchiveAsync([]);
        // Not a zip at all: the marker reader reports Unreadable, not NotFound.
        File.WriteAllText(chapter.UpscaledFullPath!, "this is not a zip archive");

        // First failure with no prior state counts as 1.
        ChapterUpscaleSyncResult first = await _service.SyncChapterAsync(
            chapter.Id,
            chapter.UpscaledFullPath!,
            ct
        );
        Assert.Equal(ChapterUpscaleSyncOutcome.Unreadable, first.Outcome);
        ChapterUpscaleSyncState state = await _context
            .ChapterUpscaleSyncStates.AsNoTracking()
            .SingleAsync(s => s.ChapterId == chapter.Id, ct);
        Assert.Equal(1, state.FailureCount);
        Assert.NotNull(state.LastFailureMessage);

        // A prior Unreadable state accumulates.
        await _context
            .ChapterUpscaleSyncStates.Where(s => s.ChapterId == chapter.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.FailureCount, 4), ct);
        ChapterUpscaleSyncResult second = await _service.SyncChapterAsync(
            chapter.Id,
            chapter.UpscaledFullPath!,
            ct
        );
        Assert.Equal(ChapterUpscaleSyncOutcome.Unreadable, second.Outcome);
        ChapterUpscaleSyncState updated = await _context
            .ChapterUpscaleSyncStates.AsNoTracking()
            .SingleAsync(s => s.ChapterId == chapter.Id, ct);
        Assert.Equal(5, updated.FailureCount);
    }

    [Fact]
    public async Task Sync_MalformedMarker_IsUnreadableAndKeepsExistingRows()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Chapter chapter = await SeedChapterWithArchiveAsync([
            ("001.jpg", ChapterUpscaleTestSupport.ImageBytes("001")),
            ("upscaler.json", System.Text.Encoding.UTF8.GetBytes("{ this is not valid json ")),
        ]);
        // Seed an existing row set that must survive the unreadable read.
        await _context.ChapterPageUpscales.AddAsync(
            new ChapterPageUpscale { ChapterId = chapter.Id, PageIndex = 0 },
            ct
        );
        await _context.SaveChangesAsync(ct);

        ChapterUpscaleSyncResult result = await _service.SyncChapterAsync(
            chapter.Id,
            chapter.UpscaledFullPath!,
            ct
        );

        Assert.Equal(ChapterUpscaleSyncOutcome.Unreadable, result.Outcome);
        Assert.NotNull(result.ErrorMessage);
        Assert.Equal(1, await _context.ChapterPageUpscales.CountAsync(ct));
        ChapterUpscaleSyncState state = await _context
            .ChapterUpscaleSyncStates.AsNoTracking()
            .SingleAsync(s => s.ChapterId == chapter.Id, ct);
        Assert.Equal(ChapterUpscaleSyncStatus.Unreadable, state.Status);
        Assert.Equal(1, state.FailureCount);
    }

    [Fact]
    public async Task Sync_FuturePageEnumValuesAreToleratedAsUnknown()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Chapter chapter = await SeedChapterWithArchiveAsync([
            ("001.jpg", ChapterUpscaleTestSupport.ImageBytes("001")),
            (
                "upscaler.json",
                System.Text.Encoding.UTF8.GetBytes(
                    ChapterUpscaleTestSupport.MarkerWithPagesJson(
                        ChapterUpscaleTestSupport.PageJson(
                            0,
                            "\"model\":9999,\"executionSide\":77,\"scaleFactor\":55"
                        )
                    )
                )
            ),
        ]);

        ChapterUpscaleSyncResult result = await _service.SyncChapterAsync(
            chapter.Id,
            chapter.UpscaledFullPath!,
            ct
        );

        Assert.Equal(ChapterUpscaleSyncOutcome.Synced, result.Outcome);
        ChapterPageUpscale row = await _context
            .ChapterPageUpscales.AsNoTracking()
            .SingleAsync(p => p.ChapterId == chapter.Id, ct);
        Assert.Null(row.Model);
        Assert.Null(row.ExecutionSide);
        Assert.Null(row.ScaleFactor);
    }

    [Fact]
    public async Task Sync_ArchiveChangedBetweenReadAndPersist_ReturnsStaleWithoutDbChanges()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Chapter chapter = await SeedChapterWithArchiveAsync([]);
        string archivePath = chapter.UpscaledFullPath!;

        // Seed a distinguishable prior state and row so "no DB change" is observable.
        _context.ChapterPageUpscales.Add(
            new ChapterPageUpscale { ChapterId = chapter.Id, PageIndex = 0 }
        );
        _context.ChapterUpscaleSyncStates.Add(
            new ChapterUpscaleSyncState
            {
                ChapterId = chapter.Id,
                Status = ChapterUpscaleSyncStatus.Unreadable,
                ArchiveLength = 4242,
                FailureCount = 5,
                LastFailureMessage = "prior",
            }
        );
        await _context.SaveChangesAsync(ct);

        // The marker substitute grows the archive while "reading" it, so the post-read re-stat
        // differs from the pre-read fingerprint.
        IUpscalerJsonHandlingService mutatingMarker =
            Substitute.For<IUpscalerJsonHandlingService>();
        mutatingMarker
            .ReadUpscalerMarkerAsync(archivePath, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                File.AppendAllBytes(archivePath, [1, 2, 3]);
                return Task.FromResult(
                    new UpscalerMarkerReadResult(
                        UpscalerMarkerReadStatus.Found,
                        new UpscalerJsonDocumentDto
                        {
                            Name = "p",
                            UpscalerMethod = UpscalerMethod.MangaJaNai,
                            ScalingFactor = 2,
                            CompressionFormat = CompressionFormat.Jpg,
                            Quality = 90,
                            Pages = [],
                        }
                    )
                );
            });
        ChapterUpscaleSyncService staleService = new(
            _context,
            mutatingMarker,
            NullLogger<ChapterUpscaleSyncService>.Instance
        );

        ChapterUpscaleSyncResult result = await staleService.SyncChapterAsync(
            chapter.Id,
            archivePath,
            ct
        );

        Assert.Equal(ChapterUpscaleSyncOutcome.Stale, result.Outcome);
        Assert.Equal(0, result.PagesWritten);
        // Rows untouched.
        Assert.Equal(1, await _context.ChapterPageUpscales.CountAsync(ct));
        // State untouched: neither the fingerprint nor the failure bookkeeping moved.
        ChapterUpscaleSyncState state = await _context
            .ChapterUpscaleSyncStates.AsNoTracking()
            .SingleAsync(s => s.ChapterId == chapter.Id, ct);
        Assert.Equal(ChapterUpscaleSyncStatus.Unreadable, state.Status);
        Assert.Equal(4242, state.ArchiveLength);
        Assert.Equal(5, state.FailureCount);
        Assert.Equal("prior", state.LastFailureMessage);
    }

    [Fact]
    public async Task Sync_ArchiveDeletedBetweenReadAndPersist_ReturnsStale()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Chapter chapter = await SeedChapterWithArchiveAsync([]);
        string archivePath = chapter.UpscaledFullPath!;

        IUpscalerJsonHandlingService deletingMarker =
            Substitute.For<IUpscalerJsonHandlingService>();
        deletingMarker
            .ReadUpscalerMarkerAsync(archivePath, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                File.Delete(archivePath);
                return Task.FromResult(
                    new UpscalerMarkerReadResult(UpscalerMarkerReadStatus.NotFound, null)
                );
            });
        ChapterUpscaleSyncService service = new(
            _context,
            deletingMarker,
            NullLogger<ChapterUpscaleSyncService>.Instance
        );

        ChapterUpscaleSyncResult result = await service.SyncChapterAsync(
            chapter.Id,
            archivePath,
            ct
        );

        Assert.Equal(ChapterUpscaleSyncOutcome.Stale, result.Outcome);
        Assert.Equal(0, await _context.ChapterUpscaleSyncStates.CountAsync(ct));
    }

    [Fact]
    public async Task Sync_MissingChapter_IsChapterNotFoundAndWritesNothing()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string archivePath = Path.Combine(_archiveRoot, "ghost.cbz");
        ChapterUpscaleTestSupport.WriteCbz(archivePath, ("001.jpg", new byte[] { 1 }));

        ChapterUpscaleSyncResult result = await _service.SyncChapterAsync(999_999, archivePath, ct);

        Assert.Equal(ChapterUpscaleSyncOutcome.ChapterNotFound, result.Outcome);
        Assert.Equal(0, await _context.ChapterUpscaleSyncStates.CountAsync(ct));
        Assert.Equal(0, await _context.ChapterPageUpscales.CountAsync(ct));
    }

    [Fact]
    public async Task Sync_SecondRunIsIdempotent()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Chapter chapter = await SeedChapterWithArchiveAsync([
            ("001.jpg", ChapterUpscaleTestSupport.ImageBytes("001")),
            (
                "upscaler.json",
                System.Text.Encoding.UTF8.GetBytes(
                    ChapterUpscaleTestSupport.MarkerWithPagesJson(
                        ChapterUpscaleTestSupport.PageJson(0, "\"modelFileName\":\"a.onnx\"")
                    )
                )
            ),
        ]);

        await _service.SyncChapterAsync(chapter.Id, chapter.UpscaledFullPath!, ct);
        ChapterUpscaleSyncResult second = await _service.SyncChapterAsync(
            chapter.Id,
            chapter.UpscaledFullPath!,
            ct
        );

        Assert.Equal(ChapterUpscaleSyncOutcome.Synced, second.Outcome);
        Assert.Equal(1, await _context.ChapterPageUpscales.CountAsync(ct));
        Assert.Equal(1, await _context.UpscaleModelFiles.CountAsync(ct));
        ChapterUpscaleSyncState state = await _context
            .ChapterUpscaleSyncStates.AsNoTracking()
            .SingleAsync(s => s.ChapterId == chapter.Id, ct);
        Assert.Equal(ChapterUpscaleSyncStatus.Synced, state.Status);
        Assert.Equal(0, state.FailureCount);
    }

    [Fact]
    public async Task Sync_RowsAndStateCascadeWithTheChapter()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Chapter chapter = await SeedChapterWithArchiveAsync([
            ("001.jpg", ChapterUpscaleTestSupport.ImageBytes("001")),
            (
                "upscaler.json",
                System.Text.Encoding.UTF8.GetBytes(ChapterUpscaleTestSupport.LegacyMarkerJson())
            ),
        ]);
        await _service.SyncChapterAsync(chapter.Id, chapter.UpscaledFullPath!, ct);

        await using ApplicationDbContext deleter = _testDb.CreateContext();
        Chapter tracked = await deleter.Chapters.SingleAsync(c => c.Id == chapter.Id, ct);
        deleter.Chapters.Remove(tracked);
        await deleter.SaveChangesAsync(ct);

        await using ApplicationDbContext verifier = _testDb.CreateContext();
        Assert.Equal(0, await verifier.ChapterPageUpscales.CountAsync(ct));
        Assert.Equal(0, await verifier.ChapterUpscaleSyncStates.CountAsync(ct));
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 2)]
    [InlineData(2, 4)]
    [InlineData(3, 8)]
    [InlineData(4, 16)]
    [InlineData(5, 30)]
    [InlineData(6, 60)]
    [InlineData(7, 60)]
    [InlineData(-3, 1)]
    [InlineData(100, 60)]
    public void GetUnreadableRetryDelay_IsExponentialAndCapped(
        int failureCount,
        int expectedMinutes
    )
    {
        Assert.Equal(
            TimeSpan.FromMinutes(expectedMinutes),
            ChapterUpscaleSyncService.GetUnreadableRetryDelay(failureCount)
        );
    }

    private async Task<Chapter> SeedChapterWithArchiveAsync((string Name, byte[] Content)[] entries)
    {
        Chapter chapter = await ChapterUpscaleTestSupport.SeedChapterAsync(
            _context,
            upscaledLibraryPath: _archiveRoot,
            isUpscaled: true
        );
        ChapterUpscaleTestSupport.CreateArchiveFile(_archiveRoot, chapter, entries);
        return chapter;
    }
}
