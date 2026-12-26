using System.IO.Compression;
using System.Security.Cryptography;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.ImageFiltering;
using MangaIngestWithUpscaling.Services.Upscaling;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging.Abstractions;
using NetVips;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.ImageFiltering;

/// <summary>
/// Regression tests for the upscaler.json marker remap that follows an image-filter removal:
/// the marker must describe exactly the surviving pages (dropped pages, reindexed positions,
/// preserved fields, legacy markers upgraded to full page lists), never be invented when absent,
/// and the owning chapter's rows must be synced (or cleared on rewrite failure) only when the
/// filter runs in library mode over a real chapter row.
/// </summary>
public class ImageFilterServiceUpscaleMarkerTests : IDisposable
{
    private readonly string _tempDir;
    private readonly IUpscalerJsonHandlingService _markerService;

    public ImageFilterServiceUpscaleMarkerTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"image-filter-marker-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _markerService = new UpscalerJsonHandlingService(
            NullLogger<UpscalerJsonHandlingService>.Instance,
            new GenericFileSystem()
        );
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task LibraryMode_PaginatedMarker_DropsRemovedPageAndReindexesSurvivorsInNaturalOrder()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string cbzPath = Path.Combine(_tempDir, "chapter1.cbz");
        // Natural page order is 2, 3, 10 — not lexical (10 would sort between 2 and 3 lexically).
        byte[] page2Bytes = CreateValidImageBytes(variant: 1);
        byte[] blockedBytes = CreateValidImageBytes(variant: 7);
        byte[] page10Bytes = CreateValidImageBytes(variant: 2);
        CreateCbz(
            cbzPath,
            ("page2.jpg", page2Bytes),
            ("page3.jpg", blockedBytes),
            ("page10.jpg", page10Bytes)
        );
        WriteMarkerEntry(
            cbzPath,
            """
            {"name":"profile","upscalerMethod":0,"scalingFactor":2,"compressionFormat":0,"quality":90,"schemaVersion":2,"pages":[
              {"pageIndex":0,"modelFileName":"model-a.onnx","sourceEntryName":"page2.jpg","outputEntryName":"page2.jpg","futureField":{"kept":true}},
              {"pageIndex":1,"modelFileName":"model-b.onnx","sourceEntryName":"page3.jpg","outputEntryName":"page3.jpg"},
              {"pageIndex":2,"modelFileName":"model-c.onnx","sourceEntryName":"page10.jpg","outputEntryName":"page10.jpg"}
            ]}
            """
        );

        IChapterUpscaleSyncService sync = RecordingSyncService();
        ImageFilterService service = CreateService(_markerService, sync, null);
        await using LibraryModeFixture fixture = await CreateLibraryModeFixtureAsync(cbzPath, ct);

        ImageFilterResult result = await service.ApplyFiltersToChapterAsync(
            cbzPath,
            null,
            [BlockedFilter(blockedBytes)],
            fixture.CreateScope(),
            ct
        );

        Assert.Equal(1, result.FilteredCount);
        Assert.Empty(result.ErrorMessages);
        Assert.Equal(
            ["page2.jpg", "page10.jpg"],
            ReadEntryNames(cbzPath).Where(n => n != "upscaler.json").ToList()
        );

        UpscalerMarkerReadResult marker = await ReadMarkerAsync(cbzPath, ct);
        Assert.Equal(UpscalerMarkerReadStatus.Found, marker.Status);
        Assert.NotNull(marker.Document);
        Assert.Equal(2, marker.Document!.Pages!.Count);
        Assert.Equal(0, marker.Document.Pages[0].PageIndex);
        Assert.Equal("page2.jpg", marker.Document.Pages[0].OutputEntryName);
        Assert.Equal("model-a.onnx", marker.Document.Pages[0].ModelFileName);
        Assert.Equal(1, marker.Document.Pages[1].PageIndex);
        // The survivor keeps its own record verbatim: the removed page's record must not leak
        // into the reindexed survivor.
        Assert.Equal("page10.jpg", marker.Document.Pages[1].OutputEntryName);
        Assert.Equal("model-c.onnx", marker.Document.Pages[1].ModelFileName);
        // The survivor's unknown per-page field rides the remap rewrite.
        Assert.True(
            marker.Document.Pages[0].ExtensionData!["futureField"].GetProperty("kept").GetBoolean()
        );
        Assert.Equal(2, marker.Document.ScalingFactor);

        await sync.Received(1).SyncChapterAsync(1, cbzPath, Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task LibraryMode_OutOfRangeRootScalingFactor_SurvivesTheRemapRewriteVerbatim()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string cbzPath = Path.Combine(_tempDir, "chapter-out-of-range-scale.cbz");
        byte[] blockedBytes = CreateValidImageBytes(variant: 7);
        CreateCbz(
            cbzPath,
            ("page2.jpg", CreateValidImageBytes(variant: 1)),
            ("page3.jpg", blockedBytes),
            ("page10.jpg", CreateValidImageBytes(variant: 2))
        );
        // The root scalingFactor 5 lies outside the defined 1x..4x members but is a valid
        // positive integer. The rewrite must preserve it as stored — collapsing it to
        // Unknown (0) would make the rewrite write "scalingFactor":0 and fail the root's own
        // "non-positive scalingFactor" validation on the next read.
        WriteMarkerEntry(
            cbzPath,
            """
            {"name":"profile","upscalerMethod":0,"scalingFactor":5,"compressionFormat":0,"quality":90,"schemaVersion":2,"pages":[
              {"pageIndex":0,"modelFileName":"model-a.onnx","sourceEntryName":"page2.jpg","outputEntryName":"page2.jpg","scaleFactor":3},
              {"pageIndex":1,"modelFileName":"model-b.onnx","sourceEntryName":"page3.jpg","outputEntryName":"page3.jpg","scaleFactor":3},
              {"pageIndex":2,"modelFileName":"model-c.onnx","sourceEntryName":"page10.jpg","outputEntryName":"page10.jpg","scaleFactor":3}
            ]}
            """
        );

        IChapterUpscaleSyncService sync = RecordingSyncService();
        ImageFilterService service = CreateService(_markerService, sync, null);
        await using LibraryModeFixture fixture = await CreateLibraryModeFixtureAsync(cbzPath, ct);

        ImageFilterResult result = await service.ApplyFiltersToChapterAsync(
            cbzPath,
            null,
            [BlockedFilter(blockedBytes)],
            fixture.CreateScope(),
            ct
        );

        Assert.Equal(1, result.FilteredCount);
        Assert.Empty(result.ErrorMessages);

        // The rewritten marker keeps the out-of-range root value verbatim …
        UpscalerMarkerReadResult marker = await ReadMarkerAsync(cbzPath, ct);
        Assert.Equal(UpscalerMarkerReadStatus.Found, marker.Status);
        Assert.Equal(5, marker.Document!.ScalingFactor);
        // … and stays readable by the marker reader: Found is reported only when the strict root
        // validator accepted the whole document (scalingFactor >= 1 covers the stored 5).
        // Surviving records keep their own per-page scale factor.
        Assert.Equal(2, marker.Document.Pages!.Count);
        Assert.Equal(3, (int)marker.Document.Pages[0].ScaleFactor);
        Assert.Equal(3, (int)marker.Document.Pages[1].ScaleFactor);

        await sync.Received(1).SyncChapterAsync(1, cbzPath, Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task LibraryMode_LegacyMarker_BecomesFullPaginatedMarkerForSurvivors()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string cbzPath = Path.Combine(_tempDir, "chapter-legacy.cbz");
        byte[] blockedBytes = CreateValidImageBytes(variant: 7);
        CreateCbz(
            cbzPath,
            ("page1.jpg", CreateValidImageBytes(variant: 1)),
            ("page2.jpg", blockedBytes)
        );
        WriteMarkerEntry(
            cbzPath,
            """
            {"name":"profile","upscalerMethod":0,"scalingFactor":3,"compressionFormat":0,"quality":90}
            """
        );

        IChapterUpscaleSyncService sync = RecordingSyncService();
        ImageFilterService service = CreateService(_markerService, sync, null);
        await using LibraryModeFixture fixture = await CreateLibraryModeFixtureAsync(cbzPath, ct);

        ImageFilterResult result = await service.ApplyFiltersToChapterAsync(
            cbzPath,
            null,
            [BlockedFilter(blockedBytes)],
            fixture.CreateScope(),
            ct
        );

        Assert.Equal(1, result.FilteredCount);
        Assert.Empty(result.ErrorMessages);

        UpscalerMarkerReadResult marker = await ReadMarkerAsync(cbzPath, ct);
        Assert.Equal(UpscalerMarkerReadStatus.Found, marker.Status);
        Assert.NotNull(marker.Document);
        // The legacy marker was upgraded: one full page record per survivor.
        Assert.Single(marker.Document!.Pages!);
        Assert.Equal(0, marker.Document.Pages[0].PageIndex);
        Assert.Equal("page1.jpg", marker.Document.Pages[0].OutputEntryName);
        Assert.Equal(3, (int)marker.Document.Pages[0].ScaleFactor);
        Assert.Equal(3, marker.Document.ScalingFactor);

        await sync.Received(1).SyncChapterAsync(1, cbzPath, Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task LibraryMode_WithoutMarker_DoesNotInventMarkerAndStillSyncsRows()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string cbzPath = Path.Combine(_tempDir, "chapter-nomarker.cbz");
        byte[] blockedBytes = CreateValidImageBytes(variant: 7);
        CreateCbz(
            cbzPath,
            ("page1.jpg", CreateValidImageBytes(variant: 1)),
            ("page2.jpg", blockedBytes)
        );

        IChapterUpscaleSyncService sync = RecordingSyncService();
        ImageFilterService service = CreateService(_markerService, sync, null);
        await using LibraryModeFixture fixture = await CreateLibraryModeFixtureAsync(cbzPath, ct);

        ImageFilterResult result = await service.ApplyFiltersToChapterAsync(
            cbzPath,
            null,
            [BlockedFilter(blockedBytes)],
            fixture.CreateScope(),
            ct
        );

        Assert.Equal(1, result.FilteredCount);
        Assert.Empty(result.ErrorMessages);
        Assert.DoesNotContain("upscaler.json", ReadEntryNames(cbzPath));
        // The sync pass records the NoMarker outcome against the chapter's rows instead.
        await sync.Received(1).SyncChapterAsync(1, cbzPath, Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task LibraryMode_SyncFailure_ReportsErrorButKeepsTheRemappedMarker()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string cbzPath = Path.Combine(_tempDir, "chapter-syncfail.cbz");
        byte[] blockedBytes = CreateValidImageBytes(variant: 7);
        CreateCbz(
            cbzPath,
            ("page1.jpg", CreateValidImageBytes(variant: 1)),
            ("page2.jpg", blockedBytes)
        );
        WriteMarkerEntry(
            cbzPath,
            """
            {"name":"profile","upscalerMethod":0,"scalingFactor":2,"compressionFormat":0,"quality":90,"schemaVersion":2,"pages":[
              {"pageIndex":0,"modelFileName":"model-a.onnx","outputEntryName":"page1.jpg"},
              {"pageIndex":1,"modelFileName":"model-b.onnx","outputEntryName":"page2.jpg"}
            ]}
            """
        );

        IChapterUpscaleSyncService sync = Substitute.For<IChapterUpscaleSyncService>();
        sync.SyncChapterAsync(Arg.Any<int>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(
                Task.FromException<ChapterUpscaleSyncResult>(
                    new InvalidOperationException("db down")
                )
            );
        ImageFilterService service = CreateService(_markerService, sync, null);
        await using LibraryModeFixture fixture = await CreateLibraryModeFixtureAsync(cbzPath, ct);

        ImageFilterResult result = await service.ApplyFiltersToChapterAsync(
            cbzPath,
            null,
            [BlockedFilter(blockedBytes)],
            fixture.CreateScope(),
            ct
        );

        Assert.Equal(1, result.FilteredCount);
        // The archive rewrite succeeded and the marker was remapped; only the row sync failed.
        Assert.Contains(result.ErrorMessages, message =>
            message.Contains("db down", StringComparison.Ordinal)
        );
        UpscalerMarkerReadResult marker = await ReadMarkerAsync(cbzPath, ct);
        Assert.Single(marker.Document!.Pages!);
        Assert.Equal("page1.jpg", marker.Document.Pages[0].OutputEntryName);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task LibraryMode_MarkerWriteFailure_ClearsRowsInsteadOfLeavingStaleOnes()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string cbzPath = Path.Combine(_tempDir, "chapter-writefail.cbz");
        byte[] blockedBytes = CreateValidImageBytes(variant: 7);
        CreateCbz(
            cbzPath,
            ("page1.jpg", CreateValidImageBytes(variant: 1)),
            ("page2.jpg", blockedBytes)
        );
        WriteMarkerEntry(
            cbzPath,
            """
            {"name":"profile","upscalerMethod":0,"scalingFactor":2,"compressionFormat":0,"quality":90,"schemaVersion":2,"pages":[
              {"pageIndex":0,"outputEntryName":"page1.jpg"},
              {"pageIndex":1,"outputEntryName":"page2.jpg"}
            ]}
            """
        );

        // The read delegates to the real service (a valid marker is found) but every rewrite
        // fails, as a full disk would.
        IUpscalerJsonHandlingService failingMarker = Substitute.For<IUpscalerJsonHandlingService>();
        UpscalerMarkerReadResult read = await _markerService.ReadUpscalerMarkerAsync(cbzPath, ct);
        failingMarker
            .ReadUpscalerMarkerAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(read);
        failingMarker
            .WriteUpscalerJsonToChapterAsync(
                Arg.Any<string>(),
                Arg.Any<MangaIngestWithUpscaling.Shared.Data.LibraryManagement.UpscalerProfile>(),
                Arg.Any<IReadOnlyList<PageUpscaleMetadata>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromException(new IOException("disk full")));

        IChapterUpscaleMetadataService metadata = Substitute.For<IChapterUpscaleMetadataService>();
        IChapterUpscaleSyncService sync = RecordingSyncService();
        ImageFilterService service = CreateService(failingMarker, sync, metadata);
        await using LibraryModeFixture fixture = await CreateLibraryModeFixtureAsync(cbzPath, ct);

        ImageFilterResult result = await service.ApplyFiltersToChapterAsync(
            cbzPath,
            null,
            [BlockedFilter(blockedBytes)],
            fixture.CreateScope(),
            ct
        );

        Assert.Equal(1, result.FilteredCount);
        Assert.Contains(result.ErrorMessages, message =>
            message.Contains("disk full", StringComparison.Ordinal)
        );
        // Stale rows describing the removed page must not survive a failed rewrite, and the
        // sync pass must not run against the un-remapped marker.
        await metadata.Received(1).ClearChapterPageMetadataAsync(1, Arg.Any<CancellationToken>());
        await sync.DidNotReceive()
            .SyncChapterAsync(Arg.Any<int>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ScratchMode_RewritesMarkerWithoutTouchingTheDatabase()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string scratchDir = Path.Combine(_tempDir, "scratch");
        string libraryRoot = Path.Combine(_tempDir, "library-root");
        Directory.CreateDirectory(scratchDir);
        Directory.CreateDirectory(libraryRoot);
        string cbzPath = Path.Combine(scratchDir, "chapter1.cbz");
        byte[] blockedBytes = CreateValidImageBytes(variant: 7);
        CreateCbz(
            cbzPath,
            ("page1.jpg", CreateValidImageBytes(variant: 1)),
            ("page2.jpg", blockedBytes)
        );
        WriteMarkerEntry(
            cbzPath,
            """
            {"name":"profile","upscalerMethod":0,"scalingFactor":2,"compressionFormat":0,"quality":90,"schemaVersion":2,"pages":[
              {"pageIndex":0,"outputEntryName":"page1.jpg"},
              {"pageIndex":1,"outputEntryName":"page2.jpg"}
            ]}
            """
        );

        IChapterUpscaleSyncService sync = RecordingSyncService();
        IChapterUpscaleMetadataService metadata = Substitute.For<IChapterUpscaleMetadataService>();
        ImageFilterService service = CreateService(_markerService, sync, metadata);

        ImageFilterResult result = await service.ApplyFiltersToChapterAsync(
            cbzPath,
            null,
            [BlockedFilter(blockedBytes)],
            new ImageFilterLibraryMutationScope
            {
                Mode = ImageFilterMutationScopeMode.ScratchOutsideLibraryRoots,
                LibraryRoots = [libraryRoot],
            },
            ct
        );

        Assert.Equal(1, result.FilteredCount);
        Assert.Empty(result.ErrorMessages);
        UpscalerMarkerReadResult marker = await ReadMarkerAsync(cbzPath, ct);
        Assert.Single(marker.Document!.Pages!);
        Assert.Equal("page1.jpg", marker.Document.Pages[0].OutputEntryName);
        await sync.DidNotReceive()
            .SyncChapterAsync(Arg.Any<int>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        await metadata
            .DidNotReceive()
            .ClearChapterPageMetadataAsync(Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task LibraryMode_IngestFlowWithNewlyPlacedOriginal_RewritesMarkerWithoutSync()
    {
        // The ingest flow passes the upscaled archive as the original with
        // OriginalIsNewlyPlaced=true: the marker is remapped in place, but the database sync is
        // left to the ingest post-publish pass (the row may not even be persisted yet).
        CancellationToken ct = TestContext.Current.CancellationToken;
        string cbzPath = Path.Combine(_tempDir, "chapter-ingest.cbz");
        byte[] blockedBytes = CreateValidImageBytes(variant: 7);
        CreateCbz(
            cbzPath,
            ("page1.jpg", CreateValidImageBytes(variant: 1)),
            ("page2.jpg", blockedBytes)
        );
        WriteMarkerEntry(
            cbzPath,
            """
            {"name":"profile","upscalerMethod":0,"scalingFactor":2,"compressionFormat":0,"quality":90,"schemaVersion":2,"pages":[
              {"pageIndex":0,"outputEntryName":"page1.jpg"},
              {"pageIndex":1,"outputEntryName":"page2.jpg"}
            ]}
            """
        );

        IChapterUpscaleSyncService sync = RecordingSyncService();
        ImageFilterService service = CreateService(_markerService, sync, null);
        await using LibraryModeFixture fixture = await CreateLibraryModeFixtureAsync(
            cbzPath,
            ct,
            originalIsNewlyPlaced: true
        );

        ImageFilterResult result = await service.ApplyFiltersToChapterAsync(
            cbzPath,
            null,
            [BlockedFilter(blockedBytes)],
            fixture.CreateScope(),
            ct
        );

        Assert.Equal(1, result.FilteredCount);
        Assert.Empty(result.ErrorMessages);
        UpscalerMarkerReadResult marker = await ReadMarkerAsync(cbzPath, ct);
        Assert.Single(marker.Document!.Pages!);
        Assert.Equal("page1.jpg", marker.Document.Pages[0].OutputEntryName);
        await sync.DidNotReceive()
            .SyncChapterAsync(Arg.Any<int>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// A library-mode fixture: the mutation batch the filter shares, the versioned original
    /// snapshot covering the chapter's archive, and the scope built from them.
    /// </summary>
    private sealed class LibraryModeFixture : IAsyncDisposable
    {
        private readonly string[] _roots;
        private readonly OriginalArchiveIndex _index;
        private readonly LibraryMutationBatch _batch;
        private readonly bool _originalIsNewlyPlaced;

        internal LibraryModeFixture(
            string[] roots,
            OriginalArchiveIndex index,
            LibraryMutationBatch batch,
            bool originalIsNewlyPlaced
        )
        {
            _roots = roots;
            _index = index;
            _batch = batch;
            _originalIsNewlyPlaced = originalIsNewlyPlaced;
        }

        internal ImageFilterLibraryMutationScope CreateScope() =>
            new()
            {
                LibraryRoots = _roots,
                OriginalLibraryRoots = _roots,
                Originals = _index,
                HeldLibraryMutationBatch = _batch,
                OwnerChapterId = 1,
                OriginalIsNewlyPlaced = _originalIsNewlyPlaced,
            };

        public ValueTask DisposeAsync()
        {
            _batch.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private async Task<LibraryModeFixture> CreateLibraryModeFixtureAsync(
        string cbzPath,
        CancellationToken ct,
        bool originalIsNewlyPlaced = false
    )
    {
        string[] roots = [_tempDir];
        // A newly placed ingest source is not (yet) a recorded original archive: the index must
        // not contain the candidate, or the not-owning-original evaluation refuses it as a
        // conflict. A distinct recorded path keeps the index complete and realistic.
        string indexedPath = originalIsNewlyPlaced
            ? Path.Combine(_tempDir, "recorded-other-chapter.cbz")
            : cbzPath;
        OriginalArchiveIndex versioned = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(1, indexedPath)],
            isComplete: true,
            libraryRoots: roots
        );
        LibraryMutationBatch batch = await LibraryArchiveMutationGate.AcquireBatchAsync(roots, ct);
        return new LibraryModeFixture(roots, versioned, batch, originalIsNewlyPlaced);
    }

    private ImageFilterService CreateService(
        IUpscalerJsonHandlingService? markerService,
        IChapterUpscaleSyncService? sync = null,
        IChapterUpscaleMetadataService? metadata = null
    ) =>
        new(
            NullLogger<ImageFilterService>.Instance,
            Substitute.For<IStringLocalizer<ImageFilterService>>(),
            new GenericFileSystem(),
            markerService,
            sync,
            metadata
        );

    private static IChapterUpscaleSyncService RecordingSyncService()
    {
        IChapterUpscaleSyncService sync = Substitute.For<IChapterUpscaleSyncService>();
        sync.SyncChapterAsync(Arg.Any<int>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new ChapterUpscaleSyncResult(ChapterUpscaleSyncOutcome.Synced, 1));
        return sync;
    }

    private FilteredImage BlockedFilter(byte[] blockedBytes) =>
        new()
        {
            Library = new Library { Id = 1, Name = "Marker Library" },
            OriginalFileName = "blocked.jpg",
            ContentHash = Convert.ToHexString(MD5.HashData(blockedBytes)).ToLowerInvariant(),
        };

    private static async Task<UpscalerMarkerReadResult> ReadMarkerAsync(
        string cbzPath,
        CancellationToken ct
    )
    {
        UpscalerJsonHandlingService reader = new(
            NullLogger<UpscalerJsonHandlingService>.Instance,
            new GenericFileSystem()
        );
        return await reader.ReadUpscalerMarkerAsync(cbzPath, ct);
    }

    private static void WriteMarkerEntry(string cbzPath, string json)
    {
        using ZipArchive archive = ZipFile.Open(cbzPath, ZipArchiveMode.Update);
        ZipArchiveEntry entry = archive.CreateEntry("upscaler.json");
        using Stream stream = entry.Open();
        using StreamWriter writer = new(stream);
        writer.Write(json);
    }

    private static void CreateCbz(string path, params (string Name, byte[] Data)[] entries)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }
        using ZipArchive archive = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach ((string name, byte[] data) in entries)
        {
            using Stream stream = archive.CreateEntry(name).Open();
            stream.Write(data, 0, data.Length);
        }
    }

    private static List<string> ReadEntryNames(string path)
    {
        using ZipArchive archive = ZipFile.OpenRead(path);
        return archive.Entries.Select(e => e.FullName).ToList();
    }

    private static byte[] CreateValidImageBytes(int variant)
    {
        using Image image = Image.Black(8, 8) + (variant == 0 ? 100 : 180 - variant * 10);
        return image.JpegsaveBuffer();
    }
}
