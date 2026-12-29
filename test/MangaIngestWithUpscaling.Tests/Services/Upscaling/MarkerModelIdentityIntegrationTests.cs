using System.Globalization;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.Upscaling;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace MangaIngestWithUpscaling.Tests.Services.Upscaling;

/// <summary>
/// Marker schema-2 model identity integration in the main application: a known model maps to its
/// deterministic enum id/canonical file name, a custom model requires the lookup resolver and its
/// resolved id agrees with the stored lookup row, and an unresolved custom model fails before the
/// marker is mutated.
/// </summary>
public sealed class MarkerModelIdentityIntegrationTests : IAsyncDisposable
{
    private readonly TestDatabaseHelper.TestDbContext _testDb;
    private readonly ApplicationDbContext _context;
    private readonly string _root;

    public MarkerModelIdentityIntegrationTests()
    {
        _testDb = TestDatabaseHelper.CreateDatabase();
        _context = _testDb.Context;
        _root = Path.Combine(Path.GetTempPath(), $"miwu-model-identity-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
    }

    public async ValueTask DisposeAsync()
    {
        await _testDb.DisposeAsync();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task WriteFullMarker_CustomModelWithoutResolver_FailsBeforeEditingTheMarker()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string archivePath = Path.Combine(_root, "chapter.cbz");
        ChapterUpscaleTestSupport.WriteCbz(
            archivePath,
            ("001.jpg", ChapterUpscaleTestSupport.ImageBytes("001")),
            (
                "upscaler.json",
                System.Text.Encoding.UTF8.GetBytes(ChapterUpscaleTestSupport.LegacyMarkerJson())
            )
        );
        byte[] before = await File.ReadAllBytesAsync(archivePath, ct);
        UpscalerJsonHandlingService markerService = new(
            NullLogger<UpscalerJsonHandlingService>.Instance,
            new GenericFileSystem()
        );

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            markerService.WriteUpscalerJsonToChapterAsync(
                archivePath,
                Profile(),
                [CompletePage(0, "001.jpg", UpscaleModel.Unknown, "custom.onnx")],
                ct
            )
        );

        Assert.Equal(before, await File.ReadAllBytesAsync(archivePath, ct));
        Assert.Equal(0, await _context.UpscaleModelFiles.CountAsync(ct));
    }

    [Fact]
    public async Task WriteFullMarker_WithResolver_EmitsKnownAndCustomIdsThatSyncRowsReuse()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Chapter chapter = await ChapterUpscaleTestSupport.SeedChapterAsync(
            _context,
            upscaledLibraryPath: _root,
            isUpscaled: true
        );
        string archivePath = ChapterUpscaleTestSupport.CreateArchiveFile(
            _root,
            chapter,
            ("001.jpg", ChapterUpscaleTestSupport.ImageBytes("001")),
            ("002.png", ChapterUpscaleTestSupport.ImageBytes("002"))
        );
        var markerService = new UpscalerJsonHandlingService(
            NullLogger<UpscalerJsonHandlingService>.Instance,
            new GenericFileSystem(),
            modelFileLookup: new UpscaleModelFileLookupService(_context)
        );
        const UpscaleModel known = UpscaleModel.MangaJaNai2x1200pV1Esrgan70k;

        await markerService.WriteUpscalerJsonToChapterAsync(
            archivePath,
            Profile(),
            [
                CompletePage(0, "001.jpg", known, null),
                CompletePage(1, "002.png", UpscaleModel.Unknown, "custom.onnx"),
            ],
            ct
        );

        UpscalerMarkerReadResult read = await markerService.ReadUpscalerMarkerAsync(
            archivePath,
            ct
        );
        Assert.Equal(UpscalerMarkerReadStatus.Found, read.Status);
        Dictionary<string, UpscalerMarkerModelInfoJsonDto> modelsUsed = read.Document!.ModelsUsed!;
        string knownKey = ((int)known).ToString(CultureInfo.InvariantCulture);
        Assert.Equal(UpscaleModelMapping.GetFileName(known), modelsUsed[knownKey].FileName);
        string customKey = Assert.Single(modelsUsed.Keys, key => key != knownKey);
        int customId = int.Parse(customKey, CultureInfo.InvariantCulture);
        Assert.True(customId >= UpscalerMarkerSchemaLimits.CustomModelIdMinimum);
        Assert.Equal("custom.onnx", modelsUsed[customKey].FileName);

        // The writer's resolver allocated the custom lookup row (the known model is static until a
        // row persists it).
        UpscaleModelFile customRowBeforeSync = Assert.Single(
            await _context.UpscaleModelFiles.AsNoTracking().ToListAsync(ct)
        );
        Assert.Equal(customId, customRowBeforeSync.Id);
        Assert.Null(customRowBeforeSync.Model);
        Assert.Equal("custom.onnx", customRowBeforeSync.FileName);

        ChapterUpscaleSyncService sync = new(
            _context,
            markerService,
            NullLogger<ChapterUpscaleSyncService>.Instance
        );
        ChapterUpscaleSyncResult result = await sync.SyncChapterAsync(chapter.Id, archivePath, ct);
        Assert.Equal(ChapterUpscaleSyncOutcome.Synced, result.Outcome);
        List<ChapterPageUpscale> rows = await _context
            .ChapterPageUpscales.AsNoTracking()
            .Include(p => p.ChapterPage)
            .Include(p => p.ModelFile)
            .Where(p => p.ChapterPage.ChapterId == chapter.Id)
            .OrderBy(p => p.ChapterPage.PageIndex)
            .ToListAsync(ct);
        Assert.Equal(2, rows.Count);
        Assert.Equal(known, rows[0].Model);
        Assert.Equal((int?)known, rows[0].ModelFileId);
        Assert.Null(rows[1].Model);
        Assert.Equal((int?)customId, rows[1].ModelFileId);
        Assert.Equal("custom.onnx", rows[1].ModelFile!.FileName);

        List<UpscaleModelFile> lookupRows = await _context
            .UpscaleModelFiles.AsNoTracking()
            .OrderBy(f => f.Id)
            .ToListAsync(ct);
        Assert.Equal(2, lookupRows.Count);
        UpscaleModelFile knownRow = lookupRows.Single(f => f.Id == (int)known);
        Assert.Equal(known, knownRow.Model);
        Assert.Equal(UpscaleModelMapping.GetFileName(known), knownRow.FileName);
        UpscaleModelFile customRow = lookupRows.Single(f => f.Id == customId);
        Assert.Null(customRow.Model);
        Assert.Equal("custom.onnx", customRow.FileName);
    }

    [Fact]
    public async Task FullRewrite_PreservesUnknownRootFieldAndPageExtensionData()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string archivePath = Path.Combine(_root, "preserve.cbz");
        string markerJson = ChapterUpscaleTestSupport.MarkerWithPagesJson(
            ChapterUpscaleTestSupport.V2PageJson("001"),
            ChapterUpscaleTestSupport.ModelsUsedJson(1),
            rootExtra: "\"futureRoot\":{\"kept\":true}"
        );
        ChapterUpscaleTestSupport.WriteCbz(
            archivePath,
            ("001.jpg", ChapterUpscaleTestSupport.ImageBytes("001")),
            ("upscaler.json", System.Text.Encoding.UTF8.GetBytes(markerJson))
        );
        UpscalerJsonHandlingService markerService = new(
            NullLogger<UpscalerJsonHandlingService>.Instance,
            new GenericFileSystem()
        );
        Dictionary<string, System.Text.Json.JsonElement> pageExtension = new()
        {
            ["futurePage"] = System.Text.Json.JsonDocument.Parse("\"keep\"").RootElement.Clone(),
        };

        await markerService.WriteUpscalerJsonToChapterAsync(
            archivePath,
            Profile(),
            [
                CompletePage(0, "001.jpg", UpscaleModel.MangaJaNai2x1200pV1Esrgan70k, null) with
                {
                    ExtensionData = pageExtension,
                },
            ],
            ct
        );

        UpscalerMarkerReadResult read = await markerService.ReadUpscalerMarkerAsync(
            archivePath,
            ct
        );
        Assert.Equal(UpscalerMarkerReadStatus.Found, read.Status);
        Assert.True(read.Document!.ExtensionData!["futureRoot"].GetProperty("kept").GetBoolean());
        Assert.Equal("keep", read.Document.Pages![0].ExtensionData!["futurePage"].GetString());
    }

    [Fact]
    public async Task LookupService_WithFactory_DoesNotSaveCallerContextPendingChanges()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext callerContext = _testDb.CreateContext();
        var pending = new UpscaleModelFile
        {
            Id = UpscalerMarkerSchemaLimits.CustomModelIdMinimum + 41,
            FileName = "unrelated-pending.onnx",
            Model = null,
        };
        callerContext.UpscaleModelFiles.Add(pending);
        Assert.Equal(EntityState.Added, callerContext.Entry(pending).State);

        var lookupService = new UpscaleModelFileLookupService(
            callerContext,
            _testDb.CreateFactory()
        );
        IReadOnlyDictionary<string, int> resolved = await lookupService.ResolveAsync(
            ["factory-resolved.onnx"],
            ct
        );
        int resolvedId = resolved["factory-resolved.onnx"];
        Assert.True(resolvedId >= UpscalerMarkerSchemaLimits.CustomModelIdMinimum);

        // The caller's pending tracked change was neither saved nor detached by the lookup.
        Assert.Equal(EntityState.Added, callerContext.Entry(pending).State);
        await using ApplicationDbContext verify = _testDb.CreateContext();
        Assert.False(
            await verify.UpscaleModelFiles.AnyAsync(f => f.FileName == "unrelated-pending.onnx", ct)
        );
        UpscaleModelFile persisted = await verify
            .UpscaleModelFiles.AsNoTracking()
            .SingleAsync(f => f.FileName == "factory-resolved.onnx", ct);
        Assert.Equal(resolvedId, persisted.Id);
    }

    private static UpscalerProfile Profile() =>
        new()
        {
            Name = "Identity Profile",
            UpscalerMethod = UpscalerMethod.MangaJaNai,
            ScalingFactor = ScaleFactor.TwoX,
            CompressionFormat = CompressionFormat.Png,
            Quality = 90,
        };

    private static PageUpscaleMetadata CompletePage(
        int pageIndex,
        string entryName,
        UpscaleModel model,
        string? modelFileName
    ) =>
        new()
        {
            PageIndex = pageIndex,
            Model = model,
            ModelFileName = modelFileName,
            UpscalerVersion = "v1",
            ExecutionSide = UpscaleExecutionSide.Server,
            UpscaledAtUtc = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc),
            OriginalWidth = 100,
            OriginalHeight = 200,
            UpscaledWidth = 400,
            UpscaledHeight = 800,
            ScaleFactor = ScaleFactor.TwoX,
            IsGrayscale = false,
            SourceEntryName = entryName,
            OutputEntryName = entryName,
            CompressionFormat = CompressionFormat.Png,
            Quality = 90,
        };
}
