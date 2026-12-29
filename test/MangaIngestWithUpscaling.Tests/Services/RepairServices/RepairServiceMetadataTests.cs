using System.IO.Compression;
using System.Text;
using System.Text.Json;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.RepairServices;
using MangaIngestWithUpscaling.Services.Upscaling;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using MangaIngestWithUpscaling.Tests.Services.ChapterMerging;
using MangaIngestWithUpscaling.Tests.Services.Upscaling;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.RepairServices;

/// <summary>
///     Covers the per-page metadata merge in <see cref="RepairService.MergeRepairResults" />:
///     untouched old pages keep their marker records, repaired pages take the repair work
///     archive's records, dropped extra pages disappear, the surviving page set is reindexed in
///     natural order, the merged full marker lands in the published archive before the commit and
///     the chapter's rows are persisted after the published archive verifies.
/// </summary>
public sealed class RepairServiceMetadataTests
{
    private static readonly DateTime OldUpscaledAtUtc = new(2025, 11, 2, 3, 4, 5, DateTimeKind.Utc);

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MergeRepairResults_MergesRecords_KeepsOldPages_UsesRepairedRecords_DropsExtras_ReindexesAndPersistsRows()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        RepairMetadataHarness harness = await RepairMetadataHarness.CreateAsync(ct);
        try
        {
            // Old archive: 001/002/003/005 plus a full marker recording every page (2x, 2x, 3x, 2x).
            harness.CreateOldArchive(
                [
                    ("001.jpg", [1, 1, 1]),
                    ("002.jpg", [2, 2, 2]),
                    ("003.jpg", [3, 3, 3]),
                    ("005.jpg", [5, 5, 5]),
                ],
                pages:
                [
                    OldRecord(0, ScaleFactor.TwoX),
                    OldRecord(1, ScaleFactor.TwoX),
                    OldRecord(2, ScaleFactor.ThreeX),
                    OldRecord(3, ScaleFactor.TwoX),
                ]
            );

            // Repair preparation kept 001/002/003 and dropped the extra 005; the repair work
            // archive carries the re-upscaled 003 and the newly found 004, each with its own
            // worker-side record.
            File.WriteAllBytes(Path.Combine(harness.UpscaledDirectory, "001.jpg"), [1, 1, 1]);
            File.WriteAllBytes(Path.Combine(harness.UpscaledDirectory, "002.jpg"), [2, 2, 2]);
            File.WriteAllBytes(Path.Combine(harness.UpscaledDirectory, "003.jpg"), [3, 3, 3]);
            harness.CreateRepairWorkArchive(
                [("003.jpg", [9, 9, 9]), ("004.jpg", [4, 4, 4])],
                pages:
                [
                    new PageUpscaleMetadata
                    {
                        PageIndex = 0,
                        Model = UpscaleModel.MangaJaNai2x1200pV1Esrgan70k,
                        ExecutionSide = UpscaleExecutionSide.Worker,
                        UpscaledAtUtc = OldUpscaledAtUtc,
                        ScaleFactor = ScaleFactor.FourX,
                    },
                    new PageUpscaleMetadata
                    {
                        PageIndex = 1,
                        Model = UpscaleModel.MangaJaNai2x1200pV1Esrgan70k,
                        ExecutionSide = UpscaleExecutionSide.Worker,
                        UpscaledAtUtc = OldUpscaledAtUtc,
                        ScaleFactor = ScaleFactor.TwoX,
                    },
                ]
            );

            harness.Service.MergeRepairResults(
                harness.Context,
                harness.Destination,
                Substitute.For<ILogger>(),
                harness.Index,
                ownerChapterId: harness.ChapterId,
                libraryRoots: harness.Roots,
                upscalerProfile: harness.Profile
            );

            // Published archive: 005 is gone, 003 holds the repaired bytes, 004 is present.
            using ZipArchive archive = ZipFile.OpenRead(harness.Destination);
            Assert.Equal([9, 9, 9], ReadEntry(archive, "003.jpg"));
            Assert.Equal([4, 4, 4], ReadEntry(archive, "004.jpg"));
            Assert.Null(archive.GetEntry("005.jpg"));
            Assert.NotNull(archive.GetEntry("001.jpg"));
            Assert.NotNull(archive.GetEntry("002.jpg"));

            // Merged marker: natural order over 001..004, reindexed 0..3; old records kept for
            // 001/002, repaired records win for 003, the extra 005 record is gone.
            using JsonDocument marker = JsonDocument.Parse(ReadEntryText(archive, "upscaler.json"));
            JsonElement markerRoot = marker.RootElement;
            Assert.Equal(2, markerRoot.GetProperty("schemaVersion").GetInt32());
            Assert.Equal("Repair Profile", markerRoot.GetProperty("name").GetString());
            JsonElement markerPages = markerRoot.GetProperty("pages");
            Assert.Equal(4, markerPages.GetArrayLength());
            AssertRecord(markerRoot, 0, UpscaleExecutionSide.Server, ScaleFactor.TwoX);
            AssertRecord(markerRoot, 1, UpscaleExecutionSide.Server, ScaleFactor.TwoX);
            AssertRecord(markerRoot, 2, UpscaleExecutionSide.Worker, ScaleFactor.FourX);
            AssertRecord(markerRoot, 3, UpscaleExecutionSide.Worker, ScaleFactor.TwoX);

            // Rows persisted after the publish: same merged set, Synced against the published bytes.
            await using ApplicationDbContext verify = await harness.Database.CreateContextAsync(ct);
            List<ChapterPageUpscale> rows = await verify
                .ChapterPageUpscales.AsNoTracking()
                .Include(p => p.ChapterPage)
                .Where(p => p.ChapterPage.ChapterId == harness.ChapterId)
                .OrderBy(p => p.ChapterPage.PageIndex)
                .ToListAsync(ct);
            Assert.Equal([0, 1, 2, 3], rows.Select(r => r.ChapterPage.PageIndex).ToArray());
            Assert.Equal(
                new ScaleFactor?[]
                {
                    ScaleFactor.TwoX,
                    ScaleFactor.TwoX,
                    ScaleFactor.FourX,
                    ScaleFactor.TwoX,
                },
                rows.Select(r => r.ScaleFactor).ToArray()
            );
            Assert.Equal(
                new UpscaleExecutionSide?[]
                {
                    UpscaleExecutionSide.Server,
                    UpscaleExecutionSide.Server,
                    UpscaleExecutionSide.Worker,
                    UpscaleExecutionSide.Worker,
                },
                rows.Select(r => r.ExecutionSide).ToArray()
            );
            Assert.All(rows, r => Assert.Equal(UpscaleModel.MangaJaNai2x1200pV1Esrgan70k, r.Model));

            ChapterUpscaleSyncState syncState = await verify
                .ChapterUpscaleSyncStates.AsNoTracking()
                .SingleAsync(s => s.ChapterId == harness.ChapterId, ct);
            Assert.Equal(ChapterUpscaleSyncStatus.Synced, syncState.Status);
            Assert.Equal(new FileInfo(harness.Destination).Length, syncState.ArchiveLength);
        }
        finally
        {
            await harness.DisposeAsync();
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MergeRepairResults_AlignsMergedPagesWithFinalEntries_KeepsEncodingAndFallsBackForNames()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        RepairMetadataHarness harness = await RepairMetadataHarness.CreateAsync(ct);
        try
        {
            // Old archive: 001/002/003/005. The 001 record carries a full identity and encoding
            // snapshot; the 002 record carries neither; the 003 record is superseded by the
            // re-encoded repair; the 005 record is dropped with its page.
            harness.CreateOldArchive(
                [
                    ("001.jpg", [1, 1, 1]),
                    ("002.jpg", [2, 2, 2]),
                    ("003.jpg", [3, 3, 3]),
                    ("005.jpg", [5, 5, 5]),
                ],
                pages:
                [
                    OldRecord(0, ScaleFactor.TwoX, "001.jpg", "001.jpg", CompressionFormat.Png, 90),
                    OldRecord(1, ScaleFactor.TwoX),
                    OldRecord(2, ScaleFactor.ThreeX, null, null, CompressionFormat.Webp, 80),
                    OldRecord(3, ScaleFactor.TwoX),
                ]
            );

            // Repair preparation kept 001/002, re-encoded 003 as .avif (a format conversion, so
            // the repair work entry name differs from any old name) and found the new 004; the
            // extra 005 is gone from the final page set.
            File.WriteAllBytes(Path.Combine(harness.UpscaledDirectory, "001.jpg"), [1, 1, 1]);
            File.WriteAllBytes(Path.Combine(harness.UpscaledDirectory, "002.jpg"), [2, 2, 2]);
            File.WriteAllBytes(Path.Combine(harness.UpscaledDirectory, "003.avif"), [9, 9, 9]);
            File.WriteAllBytes(Path.Combine(harness.UpscaledDirectory, "004.jpg"), [4, 4, 4]);
            harness.CreateRepairWorkArchive(
                [("003.avif", [9, 9, 9]), ("004.jpg", [4, 4, 4])],
                pages:
                [
                    new PageUpscaleMetadata
                    {
                        PageIndex = 0,
                        ExecutionSide = UpscaleExecutionSide.Worker,
                        UpscaledAtUtc = OldUpscaledAtUtc,
                        ScaleFactor = ScaleFactor.FourX,
                        // No entry names: the merge must fall back to the repair work entry name.
                        CompressionFormat = CompressionFormat.Jpg,
                        Quality = 70,
                    },
                    new PageUpscaleMetadata
                    {
                        PageIndex = 1,
                        ExecutionSide = UpscaleExecutionSide.Worker,
                        UpscaledAtUtc = OldUpscaledAtUtc,
                        ScaleFactor = ScaleFactor.TwoX,
                        SourceEntryName = "004.jpg",
                        OutputEntryName = "004.jpg",
                        CompressionFormat = CompressionFormat.Webp,
                        Quality = 60,
                    },
                ]
            );

            harness.Service.MergeRepairResults(
                harness.Context,
                harness.Destination,
                Substitute.For<ILogger>(),
                harness.Index,
                ownerChapterId: harness.ChapterId,
                libraryRoots: harness.Roots,
                upscalerProfile: harness.Profile
            );

            using ZipArchive archive = ZipFile.OpenRead(harness.Destination);
            Assert.Equal([9, 9, 9], ReadEntry(archive, "003.avif"));
            Assert.Equal([4, 4, 4], ReadEntry(archive, "004.jpg"));
            Assert.Null(archive.GetEntry("005.jpg"));
            Assert.Null(archive.GetEntry("003.jpg"));

            // Merged marker: natural order over the final entries, reindexed 0..3. Every page's
            // output entry name is the final entry it lands under; untouched pages keep their
            // record's identity (falling back to the old entry name) and encoding snapshot;
            // repaired pages keep the repair work record's identity (falling back to the repair
            // work entry name) and encoding snapshot.
            using JsonDocument marker = JsonDocument.Parse(ReadEntryText(archive, "upscaler.json"));
            JsonElement markerRoot = marker.RootElement;
            JsonElement markerPages = markerRoot.GetProperty("pages");
            Assert.Equal(4, markerPages.GetArrayLength());

            // Untouched 001: full record preserved verbatim.
            AssertRecord(markerRoot, 0, UpscaleExecutionSide.Server, ScaleFactor.TwoX);
            AssertRecordNames(markerRoot, 0, "001.jpg", "001.jpg");
            AssertRecordEncoding(markerRoot, 0, CompressionFormat.Png, 90);

            // Untouched 002: record carried no names; both fall back to the old (== final) entry
            // name, and the encoding inherits the root profile (Png/90).
            AssertRecord(markerRoot, 1, UpscaleExecutionSide.Server, ScaleFactor.TwoX);
            AssertRecordNames(markerRoot, 1, "002.jpg", "002.jpg");
            AssertRecordEncoding(markerRoot, 1, CompressionFormat.Png, 90);

            // Repaired 003.avif: the repair work record wins over the superseded old 003 record;
            // its name-less record falls back to the repair work entry name for the source side,
            // and its encoding snapshot (deliberately different from the old one) rides along.
            AssertRecord(markerRoot, 2, UpscaleExecutionSide.Worker, ScaleFactor.FourX);
            AssertRecordNames(markerRoot, 2, "003.avif", "003.avif");
            AssertRecordEncoding(markerRoot, 2, CompressionFormat.Jpg, 70);

            // New 004: the repair work record's own identity and encoding are kept.
            AssertRecord(markerRoot, 3, UpscaleExecutionSide.Worker, ScaleFactor.TwoX);
            AssertRecordNames(markerRoot, 3, "004.jpg", "004.jpg");
            AssertRecordEncoding(markerRoot, 3, CompressionFormat.Webp, 60);
        }
        finally
        {
            await harness.DisposeAsync();
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MergeRepairResults_PairsNamelessRepairRecordsByNaturalOrder_WhenStemsHaveMixedWidths()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        RepairMetadataHarness harness = await RepairMetadataHarness.CreateAsync(ct);
        try
        {
            // The producer writes the work archive entries and its marker pages in natural order,
            // so mixed-width stems ("2" before "10") stay valid schema 2 instead of degrading. The
            // old chapter is a complete schema-2 marker too, so the merged marker must stay v2 and
            // keep the repaired records' encoding and scale overrides.
            harness.CreateOldArchive(
                [("2.jpg", [2, 2, 2]), ("10.jpg", [10, 10, 10])],
                pages:
                [
                    OldRecord(0, ScaleFactor.TwoX, "2.jpg", "2.jpg"),
                    OldRecord(1, ScaleFactor.TwoX, "10.jpg", "10.jpg"),
                ]
            );

            File.WriteAllBytes(Path.Combine(harness.UpscaledDirectory, "2.jpg"), [2, 2, 2]);
            File.WriteAllBytes(Path.Combine(harness.UpscaledDirectory, "10.jpg"), [9, 9, 9]);
            harness.CreateRepairWorkArchive(
                [("10.jpg", [9, 9, 9]), ("2.jpg", [2, 2, 2])],
                pages:
                [
                    new PageUpscaleMetadata
                    {
                        PageIndex = 0,
                        ExecutionSide = UpscaleExecutionSide.Worker,
                        UpscaledAtUtc = OldUpscaledAtUtc,
                        ScaleFactor = ScaleFactor.FourX,
                        CompressionFormat = CompressionFormat.Webp,
                        Quality = 60,
                    },
                    new PageUpscaleMetadata
                    {
                        PageIndex = 1,
                        ExecutionSide = UpscaleExecutionSide.Worker,
                        UpscaledAtUtc = OldUpscaledAtUtc,
                        ScaleFactor = ScaleFactor.ThreeX,
                        CompressionFormat = CompressionFormat.Jpg,
                        Quality = 70,
                    },
                ]
            );

            // The work marker is genuinely a complete schema-2 marker in natural order.
            UpscalerMarkerReadResult workRead = await new UpscalerJsonHandlingService(
                Substitute.For<ILogger<UpscalerJsonHandlingService>>(),
                new GenericFileSystem()
            ).ReadUpscalerMarkerAsync(harness.Context.UpscaledMissingCbz, ct);
            Assert.Equal(UpscalerMarkerReadStatus.Found, workRead.Status);
            Assert.Equal(["2", "10"], workRead.Document!.Pages!.Select(p => p.FileName).ToArray());

            harness.Service.MergeRepairResults(
                harness.Context,
                harness.Destination,
                Substitute.For<ILogger>(),
                harness.Index,
                ownerChapterId: harness.ChapterId,
                libraryRoots: harness.Roots,
                upscalerProfile: harness.Profile
            );

            using ZipArchive archive = ZipFile.OpenRead(harness.Destination);
            Assert.Equal([2, 2, 2], ReadEntry(archive, "2.jpg"));
            Assert.Equal([9, 9, 9], ReadEntry(archive, "10.jpg"));

            // Natural order over the final entries reindexes 0..1: each repaired page pairs with
            // its own record, so the worker records' scales and encodings survive in a complete v2
            // marker.
            using JsonDocument marker = JsonDocument.Parse(ReadEntryText(archive, "upscaler.json"));
            JsonElement markerRoot = marker.RootElement;
            Assert.Equal(2, markerRoot.GetProperty("schemaVersion").GetInt32());
            JsonElement markerPages = markerRoot.GetProperty("pages");
            Assert.Equal(2, markerPages.GetArrayLength());
            AssertRecord(markerRoot, 0, UpscaleExecutionSide.Worker, ScaleFactor.FourX);
            AssertRecordNames(markerRoot, 0, "2.jpg", "2.jpg");
            AssertRecordEncoding(markerRoot, 0, CompressionFormat.Webp, 60);
            AssertRecord(markerRoot, 1, UpscaleExecutionSide.Worker, ScaleFactor.ThreeX);
            AssertRecordNames(markerRoot, 1, "10.jpg", "10.jpg");
            AssertRecordEncoding(markerRoot, 1, CompressionFormat.Jpg, 70);

            // The rows carry the same merged set.
            await using ApplicationDbContext verify = await harness.Database.CreateContextAsync(ct);
            List<ChapterPageUpscale> rows = await verify
                .ChapterPageUpscales.AsNoTracking()
                .Include(p => p.ChapterPage)
                .Where(p => p.ChapterPage.ChapterId == harness.ChapterId)
                .OrderBy(p => p.ChapterPage.PageIndex)
                .ToListAsync(ct);
            Assert.Equal([0, 1], rows.Select(r => r.ChapterPage.PageIndex).ToArray());
            Assert.Equal(
                new ScaleFactor?[] { ScaleFactor.FourX, ScaleFactor.ThreeX },
                rows.Select(r => r.ScaleFactor).ToArray()
            );
        }
        finally
        {
            await harness.DisposeAsync();
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MergeRepairResults_PairsRepairRecordsByOutputEntryName_WhenItDisagreesWithWritePosition()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        RepairMetadataHarness harness = await RepairMetadataHarness.CreateAsync(ct);
        try
        {
            // The work archive's physical write order is ("10.jpg", "2.jpg") while the marker
            // pages are stored in natural order ("2", "10") — the order both the strict reader and
            // the merge validate against. Each record names its output entry, so pairing follows
            // the archive's natural entry names, not the physical write position.
            harness.CreateOldArchive(
                [("2.jpg", [2, 2, 2]), ("10.jpg", [10, 10, 10])],
                pages:
                [
                    OldRecord(0, ScaleFactor.TwoX, "2.jpg", "2.jpg"),
                    OldRecord(1, ScaleFactor.TwoX, "10.jpg", "10.jpg"),
                ]
            );

            File.WriteAllBytes(Path.Combine(harness.UpscaledDirectory, "2.jpg"), [2, 2, 2]);
            File.WriteAllBytes(Path.Combine(harness.UpscaledDirectory, "10.jpg"), [9, 9, 9]);
            harness.CreateRepairWorkArchive(
                [("10.jpg", [9, 9, 9]), ("2.jpg", [2, 2, 2])],
                pages:
                [
                    new PageUpscaleMetadata
                    {
                        PageIndex = 0,
                        ExecutionSide = UpscaleExecutionSide.Worker,
                        UpscaledAtUtc = OldUpscaledAtUtc,
                        ScaleFactor = ScaleFactor.ThreeX,
                        OutputEntryName = "2.jpg",
                        CompressionFormat = CompressionFormat.Jpg,
                        Quality = 70,
                    },
                    new PageUpscaleMetadata
                    {
                        PageIndex = 1,
                        ExecutionSide = UpscaleExecutionSide.Worker,
                        UpscaledAtUtc = OldUpscaledAtUtc,
                        ScaleFactor = ScaleFactor.FourX,
                        OutputEntryName = "10.jpg",
                        CompressionFormat = CompressionFormat.Webp,
                        Quality = 60,
                    },
                ],
                naturalEntryOrder: false
            );

            harness.Service.MergeRepairResults(
                harness.Context,
                harness.Destination,
                Substitute.For<ILogger>(),
                harness.Index,
                ownerChapterId: harness.ChapterId,
                libraryRoots: harness.Roots,
                upscalerProfile: harness.Profile
            );

            using ZipArchive archive = ZipFile.OpenRead(harness.Destination);
            using JsonDocument marker = JsonDocument.Parse(ReadEntryText(archive, "upscaler.json"));
            JsonElement markerRoot = marker.RootElement;
            JsonElement markerPages = markerRoot.GetProperty("pages");
            Assert.Equal(2, markerPages.GetArrayLength());

            // "2.jpg" (final position 0) takes the record that names it — record 0 — and "10.jpg"
            // takes record 1, regardless of the physical write positions the archive uses.
            AssertRecord(markerRoot, 0, UpscaleExecutionSide.Worker, ScaleFactor.ThreeX);
            AssertRecordNames(markerRoot, 0, "2.jpg", "2.jpg");
            AssertRecordEncoding(markerRoot, 0, CompressionFormat.Jpg, 70);
            AssertRecord(markerRoot, 1, UpscaleExecutionSide.Worker, ScaleFactor.FourX);
            AssertRecordNames(markerRoot, 1, "10.jpg", "10.jpg");
            AssertRecordEncoding(markerRoot, 1, CompressionFormat.Webp, 60);
        }
        finally
        {
            await harness.DisposeAsync();
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MergeRepairResults_WorkMarkerWithStaleOutputName_IsUnreadableAndKeepsOldRecords()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        RepairMetadataHarness harness = await RepairMetadataHarness.CreateAsync(ct);
        try
        {
            // The work archive's entries are ("2.jpg", "10.jpg"); record 0 names its entry
            // correctly while record 1 carries a stale name from before a rename. The strict
            // schema-2 reader rejects that marker (its fileName no longer matches the archive
            // entry at its index), so the repaired pages degrade and the old records survive.
            harness.CreateOldArchive(
                [("2.jpg", [2, 2, 2]), ("10.jpg", [10, 10, 10])],
                pages:
                [
                    OldRecord(0, ScaleFactor.TwoX, "2.jpg", "2.jpg", CompressionFormat.Png, 80),
                    OldRecord(1, ScaleFactor.TwoX, "10.jpg", "10.jpg", CompressionFormat.Png, 90),
                ]
            );

            File.WriteAllBytes(Path.Combine(harness.UpscaledDirectory, "2.jpg"), [2, 2, 2]);
            File.WriteAllBytes(Path.Combine(harness.UpscaledDirectory, "10.jpg"), [9, 9, 9]);
            harness.CreateRepairWorkArchive(
                [("2.jpg", [2, 2, 2]), ("10.jpg", [9, 9, 9])],
                pages: null
            );
            // A raw schema-2 work marker whose second page still names a stale entry: the strict
            // reader rejects it as unreadable rather than silently writing a partial/v1 downgrade.
            harness.WriteRawMarker(
                harness.Context.UpscaledMissingCbz,
                ChapterUpscaleTestSupport.MarkerWithPagesJson(
                    string.Join(
                        ",",
                        ChapterUpscaleTestSupport.V2PageJson("2"),
                        ChapterUpscaleTestSupport.V2PageJson("renamed-away-2019")
                    ),
                    ChapterUpscaleTestSupport.ModelsUsedJson(1)
                )
            );

            harness.Service.MergeRepairResults(
                harness.Context,
                harness.Destination,
                Substitute.For<ILogger>(),
                harness.Index,
                ownerChapterId: harness.ChapterId,
                libraryRoots: harness.Roots,
                upscalerProfile: harness.Profile
            );

            using ZipArchive archive = ZipFile.OpenRead(harness.Destination);
            using JsonDocument marker = JsonDocument.Parse(ReadEntryText(archive, "upscaler.json"));
            JsonElement markerRoot = marker.RootElement;
            JsonElement markerPages = markerRoot.GetProperty("pages");
            Assert.Equal(2, markerPages.GetArrayLength());

            // Both pages fall back to their old records (Server/TwoX, per-page Png/80 and Png/90):
            // a stale work name must never mispair a repaired record onto an entry.
            AssertRecord(markerRoot, 0, UpscaleExecutionSide.Server, ScaleFactor.TwoX);
            AssertRecordNames(markerRoot, 0, "2.jpg", "2.jpg");
            AssertRecordEncoding(markerRoot, 0, CompressionFormat.Png, 80);
            AssertRecord(markerRoot, 1, UpscaleExecutionSide.Server, ScaleFactor.TwoX);
            AssertRecordNames(markerRoot, 1, "10.jpg", "10.jpg");
            AssertRecordEncoding(markerRoot, 1, CompressionFormat.Png, 90);
        }
        finally
        {
            await harness.DisposeAsync();
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MergeRepairResults_PartialWorkMarker_IsUnreadableAndKeepsOldRecords()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        RepairMetadataHarness harness = await RepairMetadataHarness.CreateAsync(ct);
        try
        {
            // The work archive has two entries but its marker records only one page: a partial
            // schema-2 marker never pairs by position or steals an entry — it is unreadable, so
            // both repaired pages degrade and the old records survive.
            harness.CreateOldArchive(
                [("2.jpg", [2, 2, 2]), ("10.jpg", [10, 10, 10])],
                pages:
                [
                    OldRecord(0, ScaleFactor.TwoX, "2.jpg", "2.jpg", CompressionFormat.Png, 80),
                    OldRecord(1, ScaleFactor.TwoX, "10.jpg", "10.jpg", CompressionFormat.Png, 90),
                ]
            );

            File.WriteAllBytes(Path.Combine(harness.UpscaledDirectory, "2.jpg"), [2, 2, 2]);
            File.WriteAllBytes(Path.Combine(harness.UpscaledDirectory, "10.jpg"), [9, 9, 9]);
            harness.CreateRepairWorkArchive(
                [("2.jpg", [2, 2, 2]), ("10.jpg", [9, 9, 9])],
                pages: null
            );
            // A raw partial schema-2 work marker: one page for a two-entry archive is unreadable
            // and must never pair by position or write a partial v2 marker.
            harness.WriteRawMarker(
                harness.Context.UpscaledMissingCbz,
                ChapterUpscaleTestSupport.MarkerWithPagesJson(
                    ChapterUpscaleTestSupport.V2PageJson("2"),
                    ChapterUpscaleTestSupport.ModelsUsedJson(1)
                )
            );

            harness.Service.MergeRepairResults(
                harness.Context,
                harness.Destination,
                Substitute.For<ILogger>(),
                harness.Index,
                ownerChapterId: harness.ChapterId,
                libraryRoots: harness.Roots,
                upscalerProfile: harness.Profile
            );

            using ZipArchive archive = ZipFile.OpenRead(harness.Destination);
            using JsonDocument marker = JsonDocument.Parse(ReadEntryText(archive, "upscaler.json"));
            JsonElement markerRoot = marker.RootElement;
            JsonElement markerPages = markerRoot.GetProperty("pages");
            Assert.Equal(2, markerPages.GetArrayLength());

            AssertRecord(markerRoot, 0, UpscaleExecutionSide.Server, ScaleFactor.TwoX);
            AssertRecordNames(markerRoot, 0, "2.jpg", "2.jpg");
            AssertRecordEncoding(markerRoot, 0, CompressionFormat.Png, 80);
            AssertRecord(markerRoot, 1, UpscaleExecutionSide.Server, ScaleFactor.TwoX);
            AssertRecordNames(markerRoot, 1, "10.jpg", "10.jpg");
            AssertRecordEncoding(markerRoot, 1, CompressionFormat.Png, 90);
        }
        finally
        {
            await harness.DisposeAsync();
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MergeRepairResults_KeepsUnknownPageFieldsThroughTheMergeRewrite()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        RepairMetadataHarness harness = await RepairMetadataHarness.CreateAsync(ct);
        try
        {
            // The old archive's record carries an unknown per-page field. The work archive
            // carries no marker, so the merged page keeps the old record: the unknown field
            // must survive the merge rewrite end to end.
            harness.CreateOldArchive(
                [("2.jpg", [2, 2, 2])],
                pages:
                [
                    OldRecord(
                        0,
                        ScaleFactor.TwoX,
                        "2.jpg",
                        "2.jpg",
                        CompressionFormat.Png,
                        80,
                        FutureField()
                    ),
                ]
            );

            File.WriteAllBytes(Path.Combine(harness.UpscaledDirectory, "2.jpg"), [2, 2, 2]);
            harness.CreateRepairWorkArchive([("2.jpg", [2, 2, 2])], pages: null);

            harness.Service.MergeRepairResults(
                harness.Context,
                harness.Destination,
                Substitute.For<ILogger>(),
                harness.Index,
                ownerChapterId: harness.ChapterId,
                libraryRoots: harness.Roots,
                upscalerProfile: harness.Profile
            );

            using ZipArchive archive = ZipFile.OpenRead(harness.Destination);
            using JsonDocument marker = JsonDocument.Parse(ReadEntryText(archive, "upscaler.json"));
            JsonElement page = marker.RootElement.GetProperty("pages")[0];
            Assert.True(page.GetProperty("futureField").GetProperty("kept").GetBoolean());
        }
        finally
        {
            await harness.DisposeAsync();
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MergeRepairResults_LegacyOldMarker_DegradesOldPagesToRootScale_AndKeepsRepairedRecords()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        RepairMetadataHarness harness = await RepairMetadataHarness.CreateAsync(ct);
        try
        {
            // Legacy marker (root only, no pages) at 3x: the old page degrades to the root's
            // scale factor; no supplied profile, so the marker's root stamps the merged marker.
            harness.CreateOldArchive(
                [("001.jpg", [1, 1, 1]), ("002.jpg", [2, 2, 2])],
                pages: null,
                legacyRootScale: ScaleFactor.ThreeX
            );
            File.WriteAllBytes(Path.Combine(harness.UpscaledDirectory, "001.jpg"), [1, 1, 1]);
            File.WriteAllBytes(Path.Combine(harness.UpscaledDirectory, "002.jpg"), [2, 2, 2]);
            harness.CreateRepairWorkArchive(
                [("002.jpg", [9, 9, 9])],
                pages:
                [
                    new PageUpscaleMetadata
                    {
                        PageIndex = 0,
                        ExecutionSide = UpscaleExecutionSide.Worker,
                        UpscaledAtUtc = OldUpscaledAtUtc,
                        ScaleFactor = ScaleFactor.TwoX,
                    },
                ]
            );

            harness.Service.MergeRepairResults(
                harness.Context,
                harness.Destination,
                Substitute.For<ILogger>(),
                harness.Index,
                ownerChapterId: harness.ChapterId,
                libraryRoots: harness.Roots
            );

            using ZipArchive archive = ZipFile.OpenRead(harness.Destination);
            Assert.Equal([9, 9, 9], ReadEntry(archive, "002.jpg"));
            using JsonDocument marker = JsonDocument.Parse(ReadEntryText(archive, "upscaler.json"));
            JsonElement markerRoot = marker.RootElement;
            // The degraded legacy page makes the merged set metadata-incomplete: the valid
            // existing schema-1 marker is left untouched (never a partial schema 2), while the
            // merged rows are still persisted below.
            Assert.Equal("Old Profile", markerRoot.GetProperty("name").GetString());
            Assert.Equal(3, markerRoot.GetProperty("scalingFactor").GetInt32());
            Assert.False(markerRoot.TryGetProperty("pages", out _));
            Assert.True(
                !markerRoot.TryGetProperty("schemaVersion", out JsonElement version)
                    || version.GetInt32() == 1
            );

            await using ApplicationDbContext verify = await harness.Database.CreateContextAsync(ct);
            List<ChapterPageUpscale> rows = await verify
                .ChapterPageUpscales.AsNoTracking()
                .Include(p => p.ChapterPage)
                .Where(p => p.ChapterPage.ChapterId == harness.ChapterId)
                .OrderBy(p => p.ChapterPage.PageIndex)
                .ToListAsync(ct);
            Assert.Equal([0, 1], rows.Select(r => r.ChapterPage.PageIndex).ToArray());
            Assert.Equal(ScaleFactor.ThreeX, rows[0].ScaleFactor);
            Assert.Equal(ScaleFactor.TwoX, rows[1].ScaleFactor);
        }
        finally
        {
            await harness.DisposeAsync();
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MergeRepairResults_NoOldMarker_DegradesOldPagesToUnknown_AndKeepsRepairedRecords()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        RepairMetadataHarness harness = await RepairMetadataHarness.CreateAsync(ct);
        try
        {
            // The old archive carries no marker at all: its pages degrade to Unknown while the
            // repaired page keeps its actual record.
            harness.CreateOldArchive([("001.jpg", [1, 1, 1]), ("002.jpg", [2, 2, 2])], pages: null);
            File.WriteAllBytes(Path.Combine(harness.UpscaledDirectory, "001.jpg"), [1, 1, 1]);
            File.WriteAllBytes(Path.Combine(harness.UpscaledDirectory, "002.jpg"), [2, 2, 2]);
            harness.CreateRepairWorkArchive(
                [("002.jpg", [9, 9, 9])],
                pages:
                [
                    new PageUpscaleMetadata
                    {
                        PageIndex = 0,
                        ExecutionSide = UpscaleExecutionSide.Worker,
                        UpscaledAtUtc = OldUpscaledAtUtc,
                        ScaleFactor = ScaleFactor.FourX,
                    },
                ]
            );

            harness.Service.MergeRepairResults(
                harness.Context,
                harness.Destination,
                Substitute.For<ILogger>(),
                harness.Index,
                ownerChapterId: harness.ChapterId,
                libraryRoots: harness.Roots,
                upscalerProfile: harness.Profile
            );

            using ZipArchive archive = ZipFile.OpenRead(harness.Destination);
            using JsonDocument marker = JsonDocument.Parse(ReadEntryText(archive, "upscaler.json"));
            JsonElement markerRoot = marker.RootElement;
            // The degraded old page makes the merged set metadata-incomplete and no valid v1
            // marker existed to preserve: the writer falls back to the legacy five-field profile
            // marker (no pages), while the merged rows are still persisted below.
            Assert.Equal("Repair Profile", markerRoot.GetProperty("name").GetString());
            Assert.Equal(2, markerRoot.GetProperty("scalingFactor").GetInt32());
            Assert.False(markerRoot.TryGetProperty("pages", out _));
            Assert.True(
                !markerRoot.TryGetProperty("schemaVersion", out JsonElement version)
                    || version.GetInt32() == 1
            );

            await using ApplicationDbContext verify = await harness.Database.CreateContextAsync(ct);
            List<ChapterPageUpscale> rows = await verify
                .ChapterPageUpscales.AsNoTracking()
                .Include(p => p.ChapterPage)
                .Where(p => p.ChapterPage.ChapterId == harness.ChapterId)
                .OrderBy(p => p.ChapterPage.PageIndex)
                .ToListAsync(ct);
            // The degraded old page carries the Unknown scale factor, which the row projection
            // stores as NULL (never 0); the repaired page keeps its actual record.
            Assert.Null(rows[0].ScaleFactor);
            Assert.Equal(ScaleFactor.FourX, rows[1].ScaleFactor);
        }
        finally
        {
            await harness.DisposeAsync();
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MergeRepairResults_NoProfileResolvable_PublishesWithoutMarkerAndWithoutRows()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        RepairMetadataHarness harness = await RepairMetadataHarness.CreateAsync(ct);
        try
        {
            // No supplied profile, no old marker and no repair marker: there is no root to stamp
            // the merged marker with, so the merge must skip the marker write and the row
            // persistence instead of guessing.
            harness.CreateOldArchive([("001.jpg", [1, 1, 1])], pages: null);
            File.WriteAllBytes(Path.Combine(harness.UpscaledDirectory, "001.jpg"), [1, 1, 1]);
            harness.CreateRepairWorkArchive([("002.jpg", [4, 4, 4])], pages: null);

            harness.Service.MergeRepairResults(
                harness.Context,
                harness.Destination,
                Substitute.For<ILogger>(),
                harness.Index,
                ownerChapterId: harness.ChapterId,
                libraryRoots: harness.Roots
            );

            using ZipArchive archive = ZipFile.OpenRead(harness.Destination);
            Assert.NotNull(archive.GetEntry("001.jpg"));
            Assert.NotNull(archive.GetEntry("002.jpg"));
            Assert.Null(archive.GetEntry("upscaler.json"));

            await using ApplicationDbContext verify = await harness.Database.CreateContextAsync(ct);
            Assert.Equal(
                0,
                await verify.ChapterPageUpscales.CountAsync(
                    p => p.ChapterPage.ChapterId == harness.ChapterId,
                    ct
                )
            );
            Assert.Equal(
                0,
                await verify.ChapterUpscaleSyncStates.CountAsync(
                    s => s.ChapterId == harness.ChapterId,
                    ct
                )
            );
        }
        finally
        {
            await harness.DisposeAsync();
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MergeRepairResults_WhenPublishFailsVerification_PreservesOldArchiveAndRows()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        RepairMetadataHarness harness = await RepairMetadataHarness.CreateAsync(ct);
        try
        {
            harness.CreateOldArchive(
                [("001.jpg", [1, 1, 1])],
                pages: [OldRecord(0, ScaleFactor.TwoX)]
            );
            File.WriteAllBytes(Path.Combine(harness.UpscaledDirectory, "001.jpg"), [1, 1, 1]);
            harness.CreateRepairWorkArchive(
                [("002.jpg", [4, 4, 4])],
                pages:
                [
                    new PageUpscaleMetadata
                    {
                        PageIndex = 0,
                        ExecutionSide = UpscaleExecutionSide.Worker,
                        UpscaledAtUtc = OldUpscaledAtUtc,
                        ScaleFactor = ScaleFactor.TwoX,
                    },
                ]
            );
            byte[] oldArchiveBytes = await File.ReadAllBytesAsync(harness.Destination, ct);

            // Seed stale rows that a failed publish must leave untouched: the row persistence
            // only runs after the published archive verifies.
            await using (ApplicationDbContext seed = await harness.Database.CreateContextAsync(ct))
            {
                var page0 = new MangaIngestWithUpscaling.Data.LibraryManagement.ChapterPage
                {
                    ChapterId = harness.ChapterId,
                    PageIndex = 0,
                };
                var page1 = new MangaIngestWithUpscaling.Data.LibraryManagement.ChapterPage
                {
                    ChapterId = harness.ChapterId,
                    PageIndex = 1,
                };
                seed.ChapterPages.AddRange(page0, page1);
                await seed.SaveChangesAsync(ct);

                seed.ChapterPageUpscales.AddRange(
                    new ChapterPageUpscale
                    {
                        ChapterPageId = page0.Id,
                        ScaleFactor = ScaleFactor.ThreeX,
                    },
                    new ChapterPageUpscale
                    {
                        ChapterPageId = page1.Id,
                        ScaleFactor = ScaleFactor.ThreeX,
                    }
                );
                await seed.SaveChangesAsync(ct);
            }

            // The staged move lands corrupt bytes at the destination, so the post-publish
            // verification fails and the backup is restored.
            harness.FileSystem.OnMove = (source, dest, _) =>
            {
                if (
                    source.Contains(".repair.", StringComparison.Ordinal)
                    && string.Equals(dest, harness.Destination, StringComparison.Ordinal)
                )
                {
                    File.WriteAllBytes(dest, [9, 9, 9]);
                    File.Delete(source);
                    return true;
                }

                return false;
            };

            Assert.Throws<IOException>(() =>
                harness.Service.MergeRepairResults(
                    harness.Context,
                    harness.Destination,
                    Substitute.For<ILogger>(),
                    harness.Index,
                    ownerChapterId: harness.ChapterId,
                    libraryRoots: harness.Roots,
                    upscalerProfile: harness.Profile
                )
            );

            Assert.Equal(oldArchiveBytes, File.ReadAllBytes(harness.Destination));
            await using ApplicationDbContext verify = await harness.Database.CreateContextAsync(ct);
            List<ChapterPageUpscale> rows = await verify
                .ChapterPageUpscales.AsNoTracking()
                .Include(p => p.ChapterPage)
                .Where(p => p.ChapterPage.ChapterId == harness.ChapterId)
                .OrderBy(p => p.ChapterPage.PageIndex)
                .ToListAsync(ct);
            Assert.Equal([0, 1], rows.Select(r => r.ChapterPage.PageIndex).ToArray());
            Assert.All(rows, r => Assert.Equal(ScaleFactor.ThreeX, r.ScaleFactor));
            Assert.Equal(
                0,
                await verify.ChapterUpscaleSyncStates.CountAsync(
                    s => s.ChapterId == harness.ChapterId,
                    ct
                )
            );
        }
        finally
        {
            await harness.DisposeAsync();
        }
    }

    private static PageUpscaleMetadata OldRecord(
        int pageIndex,
        ScaleFactor scale,
        string? sourceEntryName = null,
        string? outputEntryName = null,
        CompressionFormat? compressionFormat = null,
        int? quality = null,
        Dictionary<string, JsonElement>? extensionData = null
    ) =>
        new()
        {
            PageIndex = pageIndex,
            Model = UpscaleModel.MangaJaNai2x1200pV1Esrgan70k,
            ExecutionSide = UpscaleExecutionSide.Server,
            UpscaledAtUtc = OldUpscaledAtUtc,
            ScaleFactor = scale,
            SourceEntryName = sourceEntryName,
            OutputEntryName = outputEntryName,
            CompressionFormat = compressionFormat,
            Quality = quality,
            ExtensionData = extensionData,
        };

    /// <summary>
    ///     An unknown per-page field: the repair merge rewrite (marker read → record mapping →
    ///     record <c>with</c> → marker write) must carry it through or drop it.
    /// </summary>
    private static Dictionary<string, JsonElement> FutureField()
    {
        using JsonDocument document = JsonDocument.Parse("""{"kept":true}""");
        return new Dictionary<string, JsonElement>
        {
            ["futureField"] = document.RootElement.Clone(),
        };
    }

    private static JsonElement PageAt(JsonElement markerRoot, int pageIndex) =>
        markerRoot.GetProperty("pages")[pageIndex];

    private static void AssertRecord(
        JsonElement markerRoot,
        int pageIndex,
        UpscaleExecutionSide side,
        ScaleFactor scale
    )
    {
        JsonElement page = PageAt(markerRoot, pageIndex);
        JsonElement config = page.GetProperty("upscalerConfig");
        Assert.Equal(
            side == UpscaleExecutionSide.Server ? "server" : "worker",
            config.GetProperty("executionSide").GetString()
        );
        int effectiveScale = config.TryGetProperty("scalingFactor", out JsonElement overrideScale)
            ? overrideScale.GetInt32()
            : markerRoot.GetProperty("scalingFactor").GetInt32();
        Assert.Equal((int)scale, effectiveScale);
    }

    /// <summary>
    ///     Asserts the merged record's identity: the page's <c>fileName</c> is the expected
    ///     output entry's extension-less stem; the source identity is the explicit
    ///     <c>rawSourceFileName</c> when it differs from the output, else the aligned archive
    ///     entry (the output name) stands in for both.
    /// </summary>
    private static void AssertRecordNames(
        JsonElement markerRoot,
        int pageIndex,
        string expectedSourceEntryName,
        string expectedOutputEntryName
    )
    {
        JsonElement page = PageAt(markerRoot, pageIndex);
        string fileName = page.GetProperty("fileName").GetString()!;
        Assert.Equal(StripExtension(expectedOutputEntryName), fileName);
        bool hasRawSource = page.TryGetProperty("rawSourceFileName", out JsonElement rawSource);
        string derivedSource = hasRawSource ? rawSource.GetString()! : expectedOutputEntryName;
        Assert.Equal(expectedSourceEntryName, derivedSource);
    }

    /// <summary>
    ///     Asserts the merged record's effective encoding: a page <c>encoding</c> snapshot when
    ///     it differs from the root profile, else the root compression format and quality.
    /// </summary>
    private static void AssertRecordEncoding(
        JsonElement markerRoot,
        int pageIndex,
        CompressionFormat compressionFormat,
        int quality
    )
    {
        JsonElement page = PageAt(markerRoot, pageIndex);
        bool hasEncoding = page.TryGetProperty("encoding", out JsonElement encoding);
        CompressionFormat effectiveFormat = hasEncoding
            ? (CompressionFormat)encoding.GetProperty("compressionFormat").GetInt32()
            : (CompressionFormat)markerRoot.GetProperty("compressionFormat").GetInt32();
        int effectiveQuality = hasEncoding
            ? encoding.GetProperty("quality").GetInt32()
            : markerRoot.GetProperty("quality").GetInt32();
        Assert.Equal(compressionFormat, effectiveFormat);
        Assert.Equal(quality, effectiveQuality);
    }

    private static string StripExtension(string entryName)
    {
        string extension = Path.GetExtension(entryName);
        return extension.Length == 0 ? entryName : entryName[..^extension.Length];
    }

    private static byte[] ReadEntry(ZipArchive archive, string name)
    {
        ZipArchiveEntry? entry = archive.GetEntry(name);
        Assert.NotNull(entry);
        using Stream stream = entry!.Open();
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    private static string ReadEntryText(ZipArchive archive, string name) =>
        Encoding.UTF8.GetString(ReadEntry(archive, name));

    /// <summary>
    ///     Shared filesystem/database/gate harness: temp roots, a seeded chapter, a versioned
    ///     empty original index and the real metadata services the merge writes through.
    /// </summary>
    private sealed class RepairMetadataHarness : IAsyncDisposable
    {
        public required TestDatabase Database { get; init; }

        public required RepairService Service { get; init; }

        public required RepairContext Context { get; init; }

        public required string Destination { get; init; }

        public required string UpscaledDirectory { get; init; }

        public required string?[] Roots { get; init; }

        public required OriginalArchiveIndex Index { get; init; }

        public required UpscalerProfile Profile { get; init; }

        public required string Root { get; init; }

        /// <summary>The seeding context the metadata service writes through; kept alive for the harness lifetime.</summary>
        public required ApplicationDbContext DbContext { get; init; }

        public int ChapterId { get; private set; }

        public required HookedFileSystem FileSystem { get; init; }

        public static async Task<RepairMetadataHarness> CreateAsync(CancellationToken ct)
        {
            TestDatabase database = TestDatabaseFactory.Create();
            string root = Directory.CreateTempSubdirectory("repair-metadata-").FullName;
            string notUpscaledRoot = Path.Combine(root, "not_upscaled");
            string upscaledRoot = Path.Combine(root, "upscaled");
            string destDir = Path.Combine(root, "dest");
            string workDir = Path.Combine(root, "work");
            string upscaledDir = Path.Combine(upscaledRoot, "pages");
            Directory.CreateDirectory(notUpscaledRoot);
            Directory.CreateDirectory(upscaledRoot);
            Directory.CreateDirectory(destDir);
            Directory.CreateDirectory(workDir);
            Directory.CreateDirectory(upscaledDir);

            string destination = Path.Combine(destDir, "Chapter 1.cbz");
            File.WriteAllText(destination, "stale");

            ApplicationDbContext db = await database.CreateContextAsync(ct);
            var library = new Library
            {
                Name = "Repair Library",
                NotUpscaledLibraryPath = notUpscaledRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            var manga = new Manga { PrimaryTitle = "Series", Library = library };
            var chapter = new Chapter
            {
                Manga = manga,
                FileName = "Chapter 1.cbz",
                RelativePath = Path.Combine("Series", "Chapter 1.cbz"),
            };
            manga.Chapters.Add(chapter);
            library.MangaSeries.Add(manga);
            db.Libraries.Add(library);
            await db.SaveChangesAsync(ct);

            string originalPath = Path.Combine(notUpscaledRoot, chapter.RelativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
            await File.WriteAllTextAsync(originalPath, "original", ct);

            var profile = new UpscalerProfile
            {
                Name = "Repair Profile",
                ScalingFactor = ScaleFactor.TwoX,
                CompressionFormat = CompressionFormat.Png,
                Quality = 90,
            };
            var markerService = new UpscalerJsonHandlingService(
                Substitute.For<ILogger<UpscalerJsonHandlingService>>(),
                new GenericFileSystem()
            );
            string?[] roots = [notUpscaledRoot, upscaledRoot, destDir];
            // The service publishes through the hooked file system so the failure-injection test
            // can corrupt the staged move; the marker service reads real files.
            HookedFileSystem hookedFileSystem = new();
            return new RepairMetadataHarness
            {
                Database = database,
                Service = new RepairService(
                    hookedFileSystem,
                    markerService,
                    new ChapterUpscaleMetadataService(db)
                ),
                Context = new RepairContext
                {
                    WorkDirectory = workDir,
                    UpscaledDirectory = upscaledDir,
                    MissingPagesCbz = Path.Combine(workDir, "missing.cbz"),
                    UpscaledMissingCbz = Path.Combine(workDir, "upscaled_missing.cbz"),
                    HasMissingPages = true,
                },
                Destination = destination,
                UpscaledDirectory = upscaledDir,
                Roots = roots,
                Index = ChapterMergeMutationTestSupport.VersionedIndex([], roots),
                Profile = profile,
                Root = root,
                DbContext = db,
                FileSystem = hookedFileSystem,
                ChapterId = chapter.Id,
            };
        }

        /// <summary>
        ///     Writes the old upscaled archive at the destination. <paramref name="pages" /> null
        ///     with <paramref name="legacyRootScale" /> null writes no marker at all; a null
        ///     <paramref name="pages" /> with a root scale writes the legacy (page-less) marker.
        /// </summary>
        public void CreateOldArchive(
            (string Name, byte[] Content)[] pageEntries,
            PageUpscaleMetadata[]? pages,
            ScaleFactor? legacyRootScale = null
        )
        {
            // The harness seeds a stale placeholder at the destination; ZipFile.Open(Create)
            // refuses an existing file.
            if (File.Exists(Destination))
            {
                File.Delete(Destination);
            }

            using (ZipArchive archive = ZipFile.Open(Destination, ZipArchiveMode.Create))
            {
                foreach ((string name, byte[] content) in pageEntries)
                {
                    WriteEntry(archive, name, content);
                }
            }

            UpscalerProfile markerRoot = legacyRootScale is ScaleFactor legacyScale
                ? new UpscalerProfile
                {
                    Name = "Old Profile",
                    UpscalerMethod = Profile.UpscalerMethod,
                    ScalingFactor = legacyScale,
                    CompressionFormat = Profile.CompressionFormat,
                    Quality = Profile.Quality,
                }
                : Profile;
            if (pages is not null)
            {
                WriteMarker(
                    Destination,
                    markerRoot,
                    pages,
                    pageEntries.Select(entry => entry.Name).ToArray()
                );
            }
            else if (legacyRootScale is not null)
            {
                WriteLegacyMarker(Destination, markerRoot);
            }
        }

        /// <summary>
        ///     Writes a repair work archive. The producer writes the entries in natural order and
        ///     its marker pages in that same order; <paramref name="naturalEntryOrder" /> can be
        ///     turned off only for tests that deliberately give the archive a different physical
        ///     write order to prove the reader/merge do not depend on it.
        /// </summary>
        public void CreateRepairWorkArchive(
            (string Name, byte[] Content)[] entries,
            PageUpscaleMetadata[]? pages,
            bool naturalEntryOrder = true
        )
        {
            if (File.Exists(Context.UpscaledMissingCbz))
            {
                File.Delete(Context.UpscaledMissingCbz);
            }

            (string Name, byte[] Content)[] orderedEntries = naturalEntryOrder
                ? entries.OrderBy(entry => entry.Name, NaturalEntryNameComparer.Instance).ToArray()
                : entries;

            using (
                ZipArchive archive = ZipFile.Open(Context.UpscaledMissingCbz, ZipArchiveMode.Create)
            )
            {
                foreach ((string name, byte[] content) in orderedEntries)
                {
                    WriteEntry(archive, name, content);
                }
            }

            if (pages is not null)
            {
                WriteMarker(
                    Context.UpscaledMissingCbz,
                    Profile,
                    pages,
                    orderedEntries.Select(entry => entry.Name).ToArray()
                );
            }
        }

        /// <summary>
        ///     Writes a raw marker body into the archive (bypassing the writer's schema-2
        ///     validation) so tests can present a genuinely malformed or misordered v2 marker to
        ///     the strict reader.
        /// </summary>
        public void WriteRawMarker(string archivePath, string markerJson)
        {
            using FileStream stream = new(
                archivePath,
                FileMode.Open,
                FileAccess.ReadWrite,
                FileShare.None
            );
            using ZipArchive archive = new(stream, ZipArchiveMode.Update);
            WriteEntry(archive, "upscaler.json", Encoding.UTF8.GetBytes(markerJson));
        }

        private static void WriteMarker(
            string archivePath,
            UpscalerProfile profile,
            PageUpscaleMetadata[] pages,
            string[]? entryNamesByPageIndex
        )
        {
            var markerService = new UpscalerJsonHandlingService(
                Substitute.For<ILogger<UpscalerJsonHandlingService>>(),
                new GenericFileSystem()
            );
            PageUpscaleMetadata[] completePages = pages
                .Select(page => CompletePage(page, profile, entryNamesByPageIndex))
                .ToArray();
            using FileStream stream = new(
                archivePath,
                FileMode.Open,
                FileAccess.ReadWrite,
                FileShare.None
            );
            using ZipArchive archive = new(stream, ZipArchiveMode.Update);
            markerService
                .WriteUpscalerJsonAsync(archive, profile, completePages, CancellationToken.None)
                .GetAwaiter()
                .GetResult();
        }

        /// <summary>
        ///     Fills the fields a strict schema-2 page requires so the test fixtures produce a
        ///     complete marker (missing output names fall back to the archive's entry at the page
        ///     index, mirroring the archive as the authoritative output identity). Tests that
        ///     deliberately carry a stale/misordered name keep it and produce an unreadable v2
        ///     marker instead.
        /// </summary>
        private static PageUpscaleMetadata CompletePage(
            PageUpscaleMetadata page,
            UpscalerProfile profile,
            string[]? entryNamesByPageIndex
        )
        {
            string? outputEntryName = page.OutputEntryName;
            if (
                string.IsNullOrWhiteSpace(outputEntryName)
                && entryNamesByPageIndex is not null
                && page.PageIndex >= 0
                && page.PageIndex < entryNamesByPageIndex.Length
            )
            {
                outputEntryName = entryNamesByPageIndex[page.PageIndex];
            }

            return page with
            {
                Model =
                    page.Model == UpscaleModel.Unknown
                    && string.IsNullOrWhiteSpace(page.ModelFileName)
                        ? UpscaleModel.MangaJaNai2x1200pV1Esrgan70k
                        : page.Model,
                UpscalerVersion = string.IsNullOrWhiteSpace(page.UpscalerVersion)
                    ? "test-v1"
                    : page.UpscalerVersion,
                ExecutionSide =
                    page.ExecutionSide == UpscaleExecutionSide.Unknown
                        ? UpscaleExecutionSide.Server
                        : page.ExecutionSide,
                UpscaledAtUtc = page.UpscaledAtUtc ?? OldUpscaledAtUtc,
                OriginalWidth = page.OriginalWidth ?? 100,
                OriginalHeight = page.OriginalHeight ?? 200,
                UpscaledWidth = page.UpscaledWidth ?? 400,
                UpscaledHeight = page.UpscaledHeight ?? 800,
                ScaleFactor =
                    page.ScaleFactor == ScaleFactor.Unknown ? ScaleFactor.TwoX : page.ScaleFactor,
                CompressionFormat = page.CompressionFormat ?? profile.CompressionFormat,
                Quality = page.Quality ?? profile.Quality,
                IsGrayscale = page.IsGrayscale ?? false,
                OutputEntryName = outputEntryName,
            };
        }

        private static void WriteLegacyMarker(string archivePath, UpscalerProfile profile)
        {
            var markerService = new UpscalerJsonHandlingService(
                Substitute.For<ILogger<UpscalerJsonHandlingService>>(),
                new GenericFileSystem()
            );
            using FileStream stream = new(
                archivePath,
                FileMode.Open,
                FileAccess.ReadWrite,
                FileShare.None
            );
            using ZipArchive archive = new(stream, ZipArchiveMode.Update);
            markerService
                .WriteUpscalerJsonAsync(archive, profile, CancellationToken.None)
                .GetAwaiter()
                .GetResult();
        }

        private static void WriteEntry(ZipArchive archive, string name, byte[] data)
        {
            ZipArchiveEntry entry = archive.CreateEntry(name);
            using Stream stream = entry.Open();
            stream.Write(data);
        }

        public async ValueTask DisposeAsync()
        {
            await DbContext.DisposeAsync();
            await Database.DisposeAsync();
            if (Directory.Exists(Root))
            {
                Directory.Delete(Root, recursive: true);
            }
        }
    }

    private sealed class HookedFileSystem : IFileSystem
    {
        private readonly GenericFileSystem _inner = new();

        /// <summary>Return true when the hook fully handled the move.</summary>
        public Func<string, string, bool, bool>? OnMove { get; set; }

        public void ApplyPermissions(string path) => _inner.ApplyPermissions(path);

        public void CreateDirectory(string path) => _inner.CreateDirectory(path);

        public void Move(string sourceFileName, string destFileName) =>
            Move(sourceFileName, destFileName, overwrite: false);

        public void Move(string sourceFileName, string destFileName, bool overwrite)
        {
            if (OnMove?.Invoke(sourceFileName, destFileName, overwrite) == true)
            {
                return;
            }

            _inner.Move(sourceFileName, destFileName, overwrite);
        }

        public bool FileExists(string path) => _inner.FileExists(path);
    }
}
