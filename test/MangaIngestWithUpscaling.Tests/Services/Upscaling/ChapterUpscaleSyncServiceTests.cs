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
                        ChapterUpscaleTestSupport.V2PageJson(
                            "001",
                            modelId: 1,
                            upscalerVersion: "v1"
                        )
                            + ","
                            + ChapterUpscaleTestSupport.V2PageJson(
                                "002",
                                modelId: 1_000_001,
                                executionSide: "worker",
                                upscaledAt: "2026-01-02T03:04:05Z"
                            ),
                        ChapterUpscaleTestSupport.ModelsUsedJson((1, null), (1_000_001, "b.onnx"))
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
            .Include(p => p.ChapterPage)
            .Include(p => p.ModelFile)
            .Where(p => p.ChapterPage.ChapterId == chapter.Id)
            .OrderBy(p => p.ChapterPage.PageIndex)
            .ToListAsync(ct);
        Assert.Equal(2, rows.Count);
        Assert.Equal(UpscaleModel.MangaJaNai2x1200pV1Esrgan70k, rows[0].Model);
        Assert.Equal(
            UpscaleModelMapping.GetFileName(UpscaleModel.MangaJaNai2x1200pV1Esrgan70k),
            rows[0].ModelFile!.FileName
        );
        Assert.Equal("v1", rows[0].UpscalerVersion);
        Assert.Null(rows[1].Model);
        Assert.Equal("b.onnx", rows[1].ModelFile!.FileName);
        Assert.Equal(UpscaleExecutionSide.Worker, rows[1].ExecutionSide);
        Assert.Equal(new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc), rows[1].UpscaledAtUtc);
        Assert.Equal(100, rows[1].ChapterPage.Width);
        Assert.Equal(800, rows[1].UpscaledHeight);

        // A marker page names its output by the extension-less stem; the archive's actual image
        // entries supply the authoritative output name (natural order: 001.jpg, 002.png). A
        // missing raw source name is completed from the same entry.
        Assert.Equal("001.jpg", rows[0].ChapterPage.EntryName);
        Assert.Equal("001.jpg", rows[0].OutputEntryName);
        Assert.Equal("002.png", rows[1].ChapterPage.EntryName);
        Assert.Equal("002.png", rows[1].OutputEntryName);
        // Pages without an encoding override inherit the root profile's encoding and quality.
        Assert.All(rows, r =>
        {
            Assert.Equal(CompressionFormat.Avif, r.CompressionFormat);
            Assert.Equal(90, r.Quality);
            Assert.Equal(ScaleFactor.TwoX, r.ScaleFactor);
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
                        // Page 0 records its raw source with extension and its own encoding
                        // snapshot (Avif/90) differing from the root profile (Png/80): the
                        // archive's actual entry supplies the output name, the raw source and the
                        // encoding snapshot pass through. Page 1 records nothing beyond its stem,
                        // so the archive entry completes both sides and the root encoding applies.
                        ChapterUpscaleTestSupport.V2PageJson(
                            "001",
                            rawSourceFileName: "pages/001.jpg",
                            preprocessingJson: """{"maxDimension":1500,"maxDimensionApplied":true}""",
                            encodingJson: "{\"compressionFormat\":0,\"quality\":90}"
                        )
                            + ","
                            + ChapterUpscaleTestSupport.V2PageJson("002"),
                        ChapterUpscaleTestSupport.ModelsUsedJson(1),
                        compressionFormat: (int)CompressionFormat.Png,
                        quality: 80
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
            .Include(p => p.ChapterPage)
            .Where(p => p.ChapterPage.ChapterId == chapter.Id)
            .OrderBy(p => p.ChapterPage.PageIndex)
            .ToListAsync(ct);
        Assert.Equal(2, rows.Count);

        // The marker's raw source name survives (the archive attests the output, not the source),
        // and the output side is the archive's actual entry.
        Assert.Equal("pages/001.jpg", rows[0].ChapterPage.EntryName);
        Assert.Equal("001.jpg", rows[0].OutputEntryName);
        // Avif is the defined value 0: it must survive the sync as 0, not collapse to NULL the way
        // the other nullable per-page enums collapse their Unknown (0).
        Assert.Equal(CompressionFormat.Avif, rows[0].CompressionFormat);
        Assert.Equal(90, rows[0].Quality);
        // The preprocessing object and the dimensions ride the marker into the rows.
        Assert.Equal(1500, rows[0].MaxDimension);
        Assert.True(rows[0].MaxDimensionSelected);
        Assert.True(rows[0].MaxDimensionApplied);
        Assert.Equal(100, rows[0].ChapterPage.Width);
        Assert.Equal(200, rows[0].ChapterPage.Height);
        Assert.Equal(100, rows[0].PreprocessedWidth);
        Assert.Equal(200, rows[0].PreprocessedHeight);
        Assert.Equal(400, rows[0].UpscaledWidth);
        Assert.Equal(800, rows[0].UpscaledHeight);

        Assert.Equal("002.png", rows[1].ChapterPage.EntryName);
        Assert.Equal("002.png", rows[1].OutputEntryName);
        Assert.Equal(CompressionFormat.Png, rows[1].CompressionFormat);
        Assert.Equal(80, rows[1].Quality);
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
                        ChapterUpscaleTestSupport.V2PageJson("001", rawSourceFileName: "001.jpg")
                            + ","
                            + ChapterUpscaleTestSupport.V2PageJson(
                                "002",
                                rawSourceFileName: "002.jpg"
                            ),
                        ChapterUpscaleTestSupport.ModelsUsedJson(1)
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
            .Include(p => p.ChapterPage)
            .Where(p => p.ChapterPage.ChapterId == chapter.Id)
            .OrderBy(p => p.ChapterPage.PageIndex)
            .ToListAsync(ct);
        // The output side always takes the archive's actual entry name — the stale marker names
        // cannot survive. The source side keeps the marker's value: the archive attests the
        // output, not the source.
        Assert.Equal("001.jpg", rows[0].ChapterPage.EntryName);
        Assert.Equal("001.webp", rows[0].OutputEntryName);
        Assert.Equal("002.jpg", rows[1].ChapterPage.EntryName);
        Assert.Equal("002.webp", rows[1].OutputEntryName);

        ChapterUpscaleSyncState state = await _context
            .ChapterUpscaleSyncStates.AsNoTracking()
            .SingleAsync(s => s.ChapterId == chapter.Id, ct);
        Assert.Equal(ChapterUpscaleSyncStatus.Synced, state.Status);
    }

    [Fact]
    public async Task Sync_MarkerPageCountMismatchWithArchive_IsUnreadableAndKeepsExistingRows()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        // The archive carries a single image entry while the marker still records pages 0..2 —
        // a strict schema-2 marker whose page count no longer matches the archive is unreadable
        // instead of silently dropping (or resurrecting) pages.
        Chapter chapter = await SeedChapterWithArchiveAsync([
            ("001.jpg", ChapterUpscaleTestSupport.ImageBytes("001")),
            (
                "upscaler.json",
                System.Text.Encoding.UTF8.GetBytes(
                    ChapterUpscaleTestSupport.MarkerWithPagesJson(
                        ChapterUpscaleTestSupport.V2PageJson("001")
                            + ","
                            + ChapterUpscaleTestSupport.V2PageJson("002")
                            + ","
                            + ChapterUpscaleTestSupport.V2PageJson("003"),
                        ChapterUpscaleTestSupport.ModelsUsedJson(1)
                    )
                )
            ),
        ]);
        await _context.ChapterPageUpscales.AddAsync(
            new ChapterPageUpscale
            {
                ChapterPage = new MangaIngestWithUpscaling.Data.LibraryManagement.ChapterPage
                {
                    ChapterId = chapter.Id,
                    PageIndex = 0,
                },
                OutputEntryName = "existing.jpg",
            },
            ct
        );
        await _context.SaveChangesAsync(ct);

        ChapterUpscaleSyncResult result = await _service.SyncChapterAsync(
            chapter.Id,
            chapter.UpscaledFullPath!,
            ct
        );

        Assert.Equal(ChapterUpscaleSyncOutcome.Unreadable, result.Outcome);
        Assert.Equal(0, result.PagesWritten);
        ChapterPageUpscale row = await _context
            .ChapterPageUpscales.AsNoTracking()
            .Include(p => p.ChapterPage)
            .SingleAsync(p => p.ChapterPage.ChapterId == chapter.Id, ct);
        Assert.Equal("existing.jpg", row.OutputEntryName);
        ChapterUpscaleSyncState state = await _context
            .ChapterUpscaleSyncStates.AsNoTracking()
            .SingleAsync(s => s.ChapterId == chapter.Id, ct);
        Assert.Equal(ChapterUpscaleSyncStatus.Unreadable, state.Status);
        Assert.Equal(1, state.FailureCount);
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
                        // Page 0 records its raw source with extension: it must survive untouched
                        // (the upscaled archive attests the output, not the source). Page 1
                        // records only its stem: the archive's entry completes the source.
                        ChapterUpscaleTestSupport.V2PageJson(
                            "001",
                            rawSourceFileName: "originals/001.jpg"
                        )
                            + ","
                            + ChapterUpscaleTestSupport.V2PageJson("002"),
                        ChapterUpscaleTestSupport.ModelsUsedJson(1)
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
            .Include(p => p.ChapterPage)
            .Where(p => p.ChapterPage.ChapterId == chapter.Id)
            .OrderBy(p => p.ChapterPage.PageIndex)
            .ToListAsync(ct);
        Assert.Equal(2, rows.Count);
        Assert.Equal("originals/001.jpg", rows[0].ChapterPage.EntryName);
        Assert.Equal("001.jpg", rows[0].OutputEntryName);
        Assert.Equal("002.png", rows[1].ChapterPage.EntryName);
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
                        ChapterUpscaleTestSupport.V2PageJson(
                            "001",
                            modelId: 1_000_001,
                            rawSourceFileName: "001.jpg"
                        )
                            + ","
                            + ChapterUpscaleTestSupport.V2PageJson(
                                "002",
                                modelId: 1_000_002,
                                rawSourceFileName: "002.png"
                            ),
                        ChapterUpscaleTestSupport.ModelsUsedJson(
                            (1_000_001, "a.onnx"),
                            (1_000_002, "b.onnx")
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
            .Include(p => p.ChapterPage)
            .Include(p => p.ModelFile)
            .Where(p => p.ChapterPage.ChapterId == chapter.Id)
            .OrderBy(p => p.ChapterPage.PageIndex)
            .ToListAsync(ct);
        Assert.Equal(["001.jpg", "002.png"], rows.Select(r => r.ChapterPage.EntryName));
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
                        ChapterUpscaleTestSupport.V2PageJson("001", rawSourceFileName: "001.jpg"),
                        ChapterUpscaleTestSupport.ModelsUsedJson(1)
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
            .Include(p => p.ChapterPage)
            .SingleAsync(p => p.ChapterPage.ChapterId == chapter.Id, ct);
        // The archive could not be enumerated for the mapping, so the marker's raw source stands
        // and the output falls back to the extension-less page stem.
        Assert.Equal(0, row.ChapterPage.PageIndex);
        Assert.Equal("001.jpg", row.ChapterPage.EntryName);
        Assert.Equal("001", row.OutputEntryName);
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
            .Include(p => p.ChapterPage)
            .Where(p => p.ChapterPage.ChapterId == chapter.Id)
            .OrderBy(p => p.ChapterPage.PageIndex)
            .ToListAsync(ct);
        Assert.Equal([0, 1, 2], rows.Select(r => r.ChapterPage.PageIndex));
        Assert.All(rows, r =>
        {
            Assert.Equal(ScaleFactor.ThreeX, r.ScaleFactor);
            Assert.Null(r.Model);
            Assert.Null(r.ModelFileId);
            Assert.Null(r.ExecutionSide);
            Assert.Null(r.UpscalerVersion);
            Assert.Null(r.UpscaledAtUtc);
            Assert.Null(r.ChapterPage.Width);
            Assert.Null(r.ChapterPage.Height);
            Assert.Null(r.PreprocessedWidth);
            Assert.Null(r.PreprocessedHeight);
            Assert.Null(r.UpscaledWidth);
            Assert.Null(r.UpscaledHeight);
            Assert.Null(r.MaxDimension);
            Assert.Null(r.MaxDimensionSelected);
            Assert.Null(r.MaxDimensionApplied);
            Assert.Null(r.SmartDownscaleFactor);
            Assert.Null(r.ChapterPage.IsGrayscale);
            // A legacy marker records no per-page data, so the encoding snapshot stays unknown.
            Assert.Null(r.CompressionFormat);
            Assert.Null(r.Quality);
        });

        // Best-effort identity: a legacy marker names no pages, so each row carries the archive's
        // image entry (natural order: 1.png, 2.jpg, 10.jpg) on both sides.
        Assert.Equal("1.png", rows[0].ChapterPage.EntryName);
        Assert.Equal("1.png", rows[0].OutputEntryName);
        Assert.Equal("2.jpg", rows[1].ChapterPage.EntryName);
        Assert.Equal("2.jpg", rows[1].OutputEntryName);
        Assert.Equal("10.jpg", rows[2].ChapterPage.EntryName);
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
            .Include(p => p.ChapterPage)
            .SingleAsync(p => p.ChapterPage.ChapterId == chapter.Id, ct);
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
            new ChapterPageUpscale
            {
                ChapterPage = new MangaIngestWithUpscaling.Data.LibraryManagement.ChapterPage
                {
                    ChapterId = chapter.Id,
                    PageIndex = 0,
                },
            },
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
    public async Task Sync_OldFlatSchemaVersionTwoMarker_IsUnreadableAndKeepsExistingRows()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Chapter chapter = await SeedChapterWithArchiveAsync([
            ("001.jpg", ChapterUpscaleTestSupport.ImageBytes("001")),
            (
                "upscaler.json",
                System.Text.Encoding.UTF8.GetBytes(
                    """
                    {"name":"profile","upscalerMethod":0,"scalingFactor":2,"compressionFormat":0,"quality":90,"schemaVersion":2,"pages":[{"pageIndex":0,"model":1,"executionSide":1,"scaleFactor":2}]}
                    """
                )
            ),
        ]);
        await _context.ChapterPageUpscales.AddAsync(
            new ChapterPageUpscale
            {
                ChapterPage = new MangaIngestWithUpscaling.Data.LibraryManagement.ChapterPage
                {
                    ChapterId = chapter.Id,
                    PageIndex = 0,
                },
                OutputEntryName = "existing.jpg",
            },
            ct
        );
        await _context.SaveChangesAsync(ct);

        ChapterUpscaleSyncResult result = await _service.SyncChapterAsync(
            chapter.Id,
            chapter.UpscaledFullPath!,
            ct
        );

        // The old flat schemaVersion:2 shape (pageIndex/flat page fields, no threshold,
        // modelsUsed or nested config) does not meet the strict schema and is never salvaged.
        Assert.Equal(ChapterUpscaleSyncOutcome.Unreadable, result.Outcome);
        ChapterPageUpscale row = await _context
            .ChapterPageUpscales.AsNoTracking()
            .Include(p => p.ChapterPage)
            .SingleAsync(p => p.ChapterPage.ChapterId == chapter.Id, ct);
        Assert.Equal("existing.jpg", row.OutputEntryName);
        ChapterUpscaleSyncState state = await _context
            .ChapterUpscaleSyncStates.AsNoTracking()
            .SingleAsync(s => s.ChapterId == chapter.Id, ct);
        Assert.Equal(ChapterUpscaleSyncStatus.Unreadable, state.Status);
    }

    [Fact]
    public async Task Sync_UnsupportedFutureSchemaVersion_IsUnreadableAndKeepsExistingRows()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Chapter chapter = await SeedChapterWithArchiveAsync([
            ("001.jpg", ChapterUpscaleTestSupport.ImageBytes("001")),
            (
                "upscaler.json",
                System.Text.Encoding.UTF8.GetBytes(
                    """
                    {"name":"profile","upscalerMethod":0,"scalingFactor":2,"compressionFormat":0,"quality":90,"schemaVersion":3}
                    """
                )
            ),
        ]);
        await _context.ChapterPageUpscales.AddAsync(
            new ChapterPageUpscale
            {
                ChapterPage = new MangaIngestWithUpscaling.Data.LibraryManagement.ChapterPage
                {
                    ChapterId = chapter.Id,
                    PageIndex = 0,
                },
                OutputEntryName = "existing.jpg",
            },
            ct
        );
        await _context.SaveChangesAsync(ct);

        ChapterUpscaleSyncResult result = await _service.SyncChapterAsync(
            chapter.Id,
            chapter.UpscaledFullPath!,
            ct
        );

        Assert.Equal(ChapterUpscaleSyncOutcome.Unreadable, result.Outcome);
        Assert.Equal(
            "existing.jpg",
            (
                await _context
                    .ChapterPageUpscales.AsNoTracking()
                    .Include(p => p.ChapterPage)
                    .SingleAsync(p => p.ChapterPage.ChapterId == chapter.Id, ct)
            ).OutputEntryName
        );
    }

    [Fact]
    public async Task Sync_MalformedPartialSchemaTwoMarker_IsUnreadableAndKeepsExistingRows()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Chapter chapter = await SeedChapterWithArchiveAsync([
            ("001.jpg", ChapterUpscaleTestSupport.ImageBytes("001")),
            (
                "upscaler.json",
                System.Text.Encoding.UTF8.GetBytes(
                    // schemaVersion 2 with a complete page 0 but a second page missing its
                    // dimensions: strict validation rejects the whole marker (never a partial set).
                    ChapterUpscaleTestSupport.MarkerWithPagesJson(
                        ChapterUpscaleTestSupport.V2PageJson("001")
                            + ","
                            + """{"fileName":"002","upscalerConfig":{"upscalerVersion":"v1","executionSide":"server","model":1},"isColor":false}""",
                        ChapterUpscaleTestSupport.ModelsUsedJson(1)
                    )
                )
            ),
        ]);
        await _context.ChapterPageUpscales.AddAsync(
            new ChapterPageUpscale
            {
                ChapterPage = new MangaIngestWithUpscaling.Data.LibraryManagement.ChapterPage
                {
                    ChapterId = chapter.Id,
                    PageIndex = 0,
                },
                OutputEntryName = "existing.jpg",
            },
            ct
        );
        await _context.SaveChangesAsync(ct);

        ChapterUpscaleSyncResult result = await _service.SyncChapterAsync(
            chapter.Id,
            chapter.UpscaledFullPath!,
            ct
        );

        Assert.Equal(ChapterUpscaleSyncOutcome.Unreadable, result.Outcome);
        Assert.Equal(
            "existing.jpg",
            (
                await _context
                    .ChapterPageUpscales.AsNoTracking()
                    .Include(p => p.ChapterPage)
                    .SingleAsync(p => p.ChapterPage.ChapterId == chapter.Id, ct)
            ).OutputEntryName
        );
    }

    [Fact]
    public async Task Sync_ArchiveChangedBetweenReadAndPersist_ReturnsStaleWithoutDbChanges()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Chapter chapter = await SeedChapterWithArchiveAsync([]);
        string archivePath = chapter.UpscaledFullPath!;

        // Seed a distinguishable prior state and row so "no DB change" is observable.
        _context.ChapterPageUpscales.Add(
            new ChapterPageUpscale
            {
                ChapterPage = new MangaIngestWithUpscaling.Data.LibraryManagement.ChapterPage
                {
                    ChapterId = chapter.Id,
                    PageIndex = 0,
                },
            }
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
                        ChapterUpscaleTestSupport.V2PageJson("001", modelId: 1_000_001),
                        ChapterUpscaleTestSupport.ModelsUsedJson((1_000_001, "a.onnx"))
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

    [Fact]
    public async Task Sync_FormatConversionMarkerWrittenByWriter_KeepsSourceEntryExtension()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Chapter chapter = await ChapterUpscaleTestSupport.SeedChapterAsync(
            _context,
            upscaledLibraryPath: _archiveRoot,
            isUpscaled: true
        );
        ChapterUpscaleTestSupport.CreateArchiveFile(
            _archiveRoot,
            chapter,
            ("001.webp", ChapterUpscaleTestSupport.ImageBytes("001")),
            ("010.webp", ChapterUpscaleTestSupport.ImageBytes("010"))
        );
        ChapterUpscaleTestSupport.WriteFullMarker(
            chapter.UpscaledFullPath!,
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

        ChapterUpscaleSyncResult result = await _service.SyncChapterAsync(
            chapter.Id,
            chapter.UpscaledFullPath!,
            ct
        );

        Assert.Equal(ChapterUpscaleSyncOutcome.Synced, result.Outcome);
        List<ChapterPageUpscale> rows = await _context
            .ChapterPageUpscales.AsNoTracking()
            .Include(p => p.ChapterPage)
            .Where(p => p.ChapterPage.ChapterId == chapter.Id)
            .OrderBy(p => p.ChapterPage.PageIndex)
            .ToListAsync(ct);
        Assert.Equal(["scans/001.jpg", "scans/010.png"], rows.Select(r => r.ChapterPage.EntryName));
        Assert.Equal(["001.webp", "010.webp"], rows.Select(r => r.OutputEntryName));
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
