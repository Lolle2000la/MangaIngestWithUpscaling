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
            AssertRecord(markerPages[0], 0, UpscaleExecutionSide.Server, ScaleFactor.TwoX);
            AssertRecord(markerPages[1], 1, UpscaleExecutionSide.Server, ScaleFactor.TwoX);
            AssertRecord(markerPages[2], 2, UpscaleExecutionSide.Worker, ScaleFactor.FourX);
            AssertRecord(markerPages[3], 3, UpscaleExecutionSide.Worker, ScaleFactor.TwoX);

            // Rows persisted after the publish: same merged set, Synced against the published bytes.
            await using ApplicationDbContext verify = await harness.Database.CreateContextAsync(ct);
            List<ChapterPageUpscale> rows = await verify
                .ChapterPageUpscales.AsNoTracking()
                .Where(p => p.ChapterId == harness.ChapterId)
                .OrderBy(p => p.PageIndex)
                .ToListAsync(ct);
            Assert.Equal([0, 1, 2, 3], rows.Select(r => r.PageIndex).ToArray());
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
            JsonElement markerPages = marker.RootElement.GetProperty("pages");
            Assert.Equal(4, markerPages.GetArrayLength());

            // Untouched 001: full record preserved verbatim.
            AssertRecord(markerPages[0], 0, UpscaleExecutionSide.Server, ScaleFactor.TwoX);
            AssertRecordNames(markerPages[0], "001.jpg", "001.jpg");
            AssertRecordEncoding(markerPages[0], CompressionFormat.Png, 90);

            // Untouched 002: record carried no names; both fall back to the old (== final) entry
            // name, and the encoding snapshot stays unknown.
            AssertRecord(markerPages[1], 1, UpscaleExecutionSide.Server, ScaleFactor.TwoX);
            AssertRecordNames(markerPages[1], "002.jpg", "002.jpg");
            AssertRecordEncoding(markerPages[1], null, null);

            // Repaired 003.avif: the repair work record wins over the superseded old 003 record;
            // its name-less record falls back to the repair work entry name for the source side,
            // and its encoding snapshot (deliberately different from the old one) rides along.
            AssertRecord(markerPages[2], 2, UpscaleExecutionSide.Worker, ScaleFactor.FourX);
            AssertRecordNames(markerPages[2], "003.avif", "003.avif");
            AssertRecordEncoding(markerPages[2], CompressionFormat.Jpg, 70);

            // New 004: the repair work record's own identity and encoding are kept.
            AssertRecord(markerPages[3], 3, UpscaleExecutionSide.Worker, ScaleFactor.TwoX);
            AssertRecordNames(markerPages[3], "004.jpg", "004.jpg");
            AssertRecordEncoding(markerPages[3], CompressionFormat.Webp, 60);
        }
        finally
        {
            await harness.DisposeAsync();
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MergeRepairResults_PairsNamelessRepairRecordsByWriteOrder_WhenStemsHaveMixedWidths()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        RepairMetadataHarness harness = await RepairMetadataHarness.CreateAsync(ct);
        try
        {
            // Mixed-width stems: the producer enumerated the page descriptors ordinally ("10"
            // sorts before "2") and wrote one work-archive entry per descriptor in that order,
            // stamping each record's PageIndex from the same descriptor index. A natural re-sort
            // would swap the two positions ("2" sorts before "10"), so nameless records must pair
            // by their PageIndex position in the archive's WRITE order.
            harness.CreateOldArchive(
                [("2.jpg", [2, 2, 2]), ("10.jpg", [10, 10, 10])],
                pages:
                [
                    OldRecord(0, ScaleFactor.TwoX, "2.jpg", "2.jpg"),
                    OldRecord(1, ScaleFactor.TwoX, "10.jpg", "10.jpg"),
                ]
            );

            // Both pages were repaired; the work archive's write order is the descriptor order
            // ("10.jpg" first) and its records carry no output entry names.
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

            // Natural order over the final entries reindexes 0..1: "2.jpg" takes the record
            // written at position 1 and "10.jpg" the one written at position 0 — each record
            // stays with the page it describes, not with the position a natural re-sort hands it.
            using JsonDocument marker = JsonDocument.Parse(ReadEntryText(archive, "upscaler.json"));
            JsonElement markerPages = marker.RootElement.GetProperty("pages");
            Assert.Equal(2, markerPages.GetArrayLength());
            AssertRecord(markerPages[0], 0, UpscaleExecutionSide.Worker, ScaleFactor.ThreeX);
            AssertRecordNames(markerPages[0], "2.jpg", "2.jpg");
            AssertRecordEncoding(markerPages[0], CompressionFormat.Jpg, 70);
            AssertRecord(markerPages[1], 1, UpscaleExecutionSide.Worker, ScaleFactor.FourX);
            AssertRecordNames(markerPages[1], "10.jpg", "10.jpg");
            AssertRecordEncoding(markerPages[1], CompressionFormat.Webp, 60);

            // The rows carry the same merged set.
            await using ApplicationDbContext verify = await harness.Database.CreateContextAsync(ct);
            List<ChapterPageUpscale> rows = await verify
                .ChapterPageUpscales.AsNoTracking()
                .Where(p => p.ChapterId == harness.ChapterId)
                .OrderBy(p => p.PageIndex)
                .ToListAsync(ct);
            Assert.Equal([0, 1], rows.Select(r => r.PageIndex).ToArray());
            Assert.Equal(
                new ScaleFactor?[] { ScaleFactor.ThreeX, ScaleFactor.FourX },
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
            // The work archive's write order is ("2.jpg", "10.jpg"), but record 0 names "10.jpg"
            // and record 1 names "2.jpg": the record's own output entry name wins over the
            // position its PageIndex would suggest.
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
                [("2.jpg", [2, 2, 2]), ("10.jpg", [9, 9, 9])],
                pages:
                [
                    new PageUpscaleMetadata
                    {
                        PageIndex = 0,
                        ExecutionSide = UpscaleExecutionSide.Worker,
                        UpscaledAtUtc = OldUpscaledAtUtc,
                        ScaleFactor = ScaleFactor.FourX,
                        OutputEntryName = "10.jpg",
                        CompressionFormat = CompressionFormat.Webp,
                        Quality = 60,
                    },
                    new PageUpscaleMetadata
                    {
                        PageIndex = 1,
                        ExecutionSide = UpscaleExecutionSide.Worker,
                        UpscaledAtUtc = OldUpscaledAtUtc,
                        ScaleFactor = ScaleFactor.ThreeX,
                        OutputEntryName = "2.jpg",
                        CompressionFormat = CompressionFormat.Jpg,
                        Quality = 70,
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
            JsonElement markerPages = marker.RootElement.GetProperty("pages");
            Assert.Equal(2, markerPages.GetArrayLength());

            // "2.jpg" (final position 0) takes the record that names it — record 1 — and "10.jpg"
            // takes record 0, regardless of the write positions the indices would pair with.
            AssertRecord(markerPages[0], 0, UpscaleExecutionSide.Worker, ScaleFactor.ThreeX);
            AssertRecordNames(markerPages[0], "2.jpg", "2.jpg");
            AssertRecordEncoding(markerPages[0], CompressionFormat.Jpg, 70);
            AssertRecord(markerPages[1], 1, UpscaleExecutionSide.Worker, ScaleFactor.FourX);
            AssertRecordNames(markerPages[1], "10.jpg", "10.jpg");
            AssertRecordEncoding(markerPages[1], CompressionFormat.Webp, 60);
        }
        finally
        {
            await harness.DisposeAsync();
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MergeRepairResults_PairsRepairRecordWithStaleOutputEntryName_ByWritePosition()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        RepairMetadataHarness harness = await RepairMetadataHarness.CreateAsync(ct);
        try
        {
            // The work archive's write order is ("2.jpg", "10.jpg"). Record 0 names its entry
            // correctly; record 1 carries a stale name from before a rename that matches no
            // entry, so it must fall back to its PageIndex position (1) — not degrade.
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
                pages:
                [
                    new PageUpscaleMetadata
                    {
                        PageIndex = 0,
                        ExecutionSide = UpscaleExecutionSide.Worker,
                        UpscaledAtUtc = OldUpscaledAtUtc,
                        ScaleFactor = ScaleFactor.FourX,
                        OutputEntryName = "2.jpg",
                        CompressionFormat = CompressionFormat.Webp,
                        Quality = 60,
                    },
                    new PageUpscaleMetadata
                    {
                        PageIndex = 1,
                        ExecutionSide = UpscaleExecutionSide.Worker,
                        UpscaledAtUtc = OldUpscaledAtUtc,
                        ScaleFactor = ScaleFactor.ThreeX,
                        OutputEntryName = "renamed-away-2019.jpg",
                        CompressionFormat = CompressionFormat.Jpg,
                        Quality = 70,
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
            JsonElement markerPages = marker.RootElement.GetProperty("pages");
            Assert.Equal(2, markerPages.GetArrayLength());

            // "10.jpg" (write position 1) takes record 1 by position despite its stale name:
            // the work record's identity and encoding win over the old record's (which would
            // otherwise leave the page at Server/TwoX/quality 90).
            AssertRecord(markerPages[1], 1, UpscaleExecutionSide.Worker, ScaleFactor.ThreeX);
            AssertRecordNames(markerPages[1], "10.jpg", "10.jpg");
            AssertRecordEncoding(markerPages[1], CompressionFormat.Jpg, 70);
        }
        finally
        {
            await harness.DisposeAsync();
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MergeRepairResults_StaleNamePositionFallback_DoesNotStealAnAlreadyClaimedEntry()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        RepairMetadataHarness harness = await RepairMetadataHarness.CreateAsync(ct);
        try
        {
            // Record 0 names "10.jpg" and claims it by name (write position 1). Record 1 carries
            // a stale name whose positional fallback points at position 1 — the entry record 0
            // already claimed: record 1 must degrade instead of stealing it.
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
                pages:
                [
                    new PageUpscaleMetadata
                    {
                        PageIndex = 0,
                        ExecutionSide = UpscaleExecutionSide.Worker,
                        UpscaledAtUtc = OldUpscaledAtUtc,
                        ScaleFactor = ScaleFactor.FourX,
                        OutputEntryName = "10.jpg",
                        CompressionFormat = CompressionFormat.Webp,
                        Quality = 60,
                    },
                    new PageUpscaleMetadata
                    {
                        PageIndex = 1,
                        ExecutionSide = UpscaleExecutionSide.Worker,
                        UpscaledAtUtc = OldUpscaledAtUtc,
                        ScaleFactor = ScaleFactor.ThreeX,
                        OutputEntryName = "renamed-away-2019.jpg",
                        CompressionFormat = CompressionFormat.Jpg,
                        Quality = 70,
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
            JsonElement markerPages = marker.RootElement.GetProperty("pages");
            Assert.Equal(2, markerPages.GetArrayLength());

            // "10.jpg" keeps the record that claimed it by name (record 0).
            AssertRecord(markerPages[1], 1, UpscaleExecutionSide.Worker, ScaleFactor.FourX);
            AssertRecordEncoding(markerPages[1], CompressionFormat.Webp, 60);
            // "2.jpg" (position 0) has no work record claiming it: it degrades to its old record
            // rather than taking record 1, whose only reachable position was claimed.
            AssertRecord(markerPages[0], 0, UpscaleExecutionSide.Server, ScaleFactor.TwoX);
            AssertRecordEncoding(markerPages[0], CompressionFormat.Png, 80);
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
            // The merged root comes from the legacy marker's root (no profile was supplied).
            Assert.Equal("Old Profile", markerRoot.GetProperty("name").GetString());
            JsonElement markerPages = markerRoot.GetProperty("pages");
            Assert.Equal(2, markerPages.GetArrayLength());
            AssertRecord(markerPages[0], 0, UpscaleExecutionSide.Unknown, ScaleFactor.ThreeX);
            AssertRecord(markerPages[1], 1, UpscaleExecutionSide.Worker, ScaleFactor.TwoX);
            // The degraded old page carries the old archive's entry name as its best-effort
            // identity (source == output, the page kept its name) and an unknown encoding
            // snapshot; the repaired page's name-less record falls back to the repair work entry
            // name, with an unknown encoding snapshot too.
            AssertRecordNames(markerPages[0], "001.jpg", "001.jpg");
            AssertRecordEncoding(markerPages[0], null, null);
            AssertRecordNames(markerPages[1], "002.jpg", "002.jpg");
            AssertRecordEncoding(markerPages[1], null, null);

            await using ApplicationDbContext verify = await harness.Database.CreateContextAsync(ct);
            List<ChapterPageUpscale> rows = await verify
                .ChapterPageUpscales.AsNoTracking()
                .Where(p => p.ChapterId == harness.ChapterId)
                .OrderBy(p => p.PageIndex)
                .ToListAsync(ct);
            Assert.Equal([0, 1], rows.Select(r => r.PageIndex).ToArray());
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
            JsonElement markerPages = marker.RootElement.GetProperty("pages");
            Assert.Equal(2, markerPages.GetArrayLength());
            AssertRecord(markerPages[0], 0, UpscaleExecutionSide.Unknown, ScaleFactor.Unknown);
            AssertRecord(markerPages[1], 1, UpscaleExecutionSide.Worker, ScaleFactor.FourX);

            await using ApplicationDbContext verify = await harness.Database.CreateContextAsync(ct);
            List<ChapterPageUpscale> rows = await verify
                .ChapterPageUpscales.AsNoTracking()
                .Where(p => p.ChapterId == harness.ChapterId)
                .OrderBy(p => p.PageIndex)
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
                    p => p.ChapterId == harness.ChapterId,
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
                seed.ChapterPageUpscales.AddRange(
                    new ChapterPageUpscale
                    {
                        ChapterId = harness.ChapterId,
                        PageIndex = 0,
                        ScaleFactor = ScaleFactor.ThreeX,
                    },
                    new ChapterPageUpscale
                    {
                        ChapterId = harness.ChapterId,
                        PageIndex = 1,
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
                .Where(p => p.ChapterId == harness.ChapterId)
                .OrderBy(p => p.PageIndex)
                .ToListAsync(ct);
            Assert.Equal([0, 1], rows.Select(r => r.PageIndex).ToArray());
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

    private static void AssertRecord(
        JsonElement page,
        int pageIndex,
        UpscaleExecutionSide side,
        ScaleFactor scale
    )
    {
        Assert.Equal(pageIndex, page.GetProperty("pageIndex").GetInt32());
        Assert.Equal((int)side, page.GetProperty("executionSide").GetInt32());
        Assert.Equal((int)scale, page.GetProperty("scaleFactor").GetInt32());
    }

    /// <summary>
    ///     Asserts the merged record's entry names: an unknown name serializes as an explicit
    ///     null, a known one as its normalized string.
    /// </summary>
    private static void AssertRecordNames(
        JsonElement page,
        string? sourceEntryName,
        string? outputEntryName
    )
    {
        Assert.Equal(
            sourceEntryName,
            page.GetProperty("sourceEntryName").ValueKind == JsonValueKind.Null
                ? null
                : page.GetProperty("sourceEntryName").GetString()
        );
        Assert.Equal(
            outputEntryName,
            page.GetProperty("outputEntryName").ValueKind == JsonValueKind.Null
                ? null
                : page.GetProperty("outputEntryName").GetString()
        );
    }

    /// <summary>
    ///     Asserts the merged record's encoding snapshot: an unknown format/quality serializes as
    ///     an explicit null, a known one as its number (0 = Avif is a defined value).
    /// </summary>
    private static void AssertRecordEncoding(
        JsonElement page,
        CompressionFormat? compressionFormat,
        int? quality
    )
    {
        JsonElement formatElement = page.GetProperty("compressionFormat");
        Assert.Equal(
            compressionFormat is null ? JsonValueKind.Null : JsonValueKind.Number,
            formatElement.ValueKind
        );
        if (compressionFormat is CompressionFormat format)
        {
            Assert.Equal((int)format, formatElement.GetInt32());
        }

        JsonElement qualityElement = page.GetProperty("quality");
        Assert.Equal(
            quality is null ? JsonValueKind.Null : JsonValueKind.Number,
            qualityElement.ValueKind
        );
        if (quality is int qualityValue)
        {
            Assert.Equal(qualityValue, qualityElement.GetInt32());
        }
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

            using ZipArchive archive = ZipFile.Open(Destination, ZipArchiveMode.Create);
            foreach ((string name, byte[] content) in pageEntries)
            {
                WriteEntry(archive, name, content);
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
                WriteMarker(archive, markerRoot, pages);
            }
            else if (legacyRootScale is not null)
            {
                WriteLegacyMarker(archive, markerRoot);
            }
        }

        public void CreateRepairWorkArchive(
            (string Name, byte[] Content)[] entries,
            PageUpscaleMetadata[]? pages
        )
        {
            if (File.Exists(Context.UpscaledMissingCbz))
            {
                File.Delete(Context.UpscaledMissingCbz);
            }

            using ZipArchive archive = ZipFile.Open(
                Context.UpscaledMissingCbz,
                ZipArchiveMode.Create
            );
            foreach ((string name, byte[] content) in entries)
            {
                WriteEntry(archive, name, content);
            }

            if (pages is not null)
            {
                WriteMarker(archive, Profile, pages);
            }
        }

        private static void WriteMarker(
            ZipArchive archive,
            UpscalerProfile profile,
            PageUpscaleMetadata[] pages
        )
        {
            var markerService = new UpscalerJsonHandlingService(
                Substitute.For<ILogger<UpscalerJsonHandlingService>>(),
                new GenericFileSystem()
            );
            markerService
                .WriteUpscalerJsonAsync(archive, profile, pages, CancellationToken.None)
                .GetAwaiter()
                .GetResult();
        }

        private static void WriteLegacyMarker(ZipArchive archive, UpscalerProfile profile)
        {
            var markerService = new UpscalerJsonHandlingService(
                Substitute.For<ILogger<UpscalerJsonHandlingService>>(),
                new GenericFileSystem()
            );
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
