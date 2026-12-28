using System.IO.Compression;
using System.Text.Json;
using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling.Spool;
using MangaIngestWithUpscaling.Shared.Tests.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace MangaIngestWithUpscaling.Shared.Tests.Services.Upscaling;

/// <summary>
///     The strict <c>upscaler.json</c> marker contract: schema 1 (five legacy root profile fields)
///     and schema 2 (strict nested per-page metadata with <c>modelsUsed</c> and ordered
///     <c>pages</c>), the read/merge/write behaviour of every write overload, and the raw
///     version-preserving profile-only write path.
/// </summary>
public class UpscalerMarkerJsonTests : IDisposable
{
    private readonly string _chapterDir;
    private readonly string _chapterPath;
    private readonly RecordingFileSystem _fileSystem = new();
    private readonly UpscalerJsonHandlingService _service;

    private const string LegacyMarker =
        """{"name":"Legacy","upscalerMethod":0,"scalingFactor":2,"compressionFormat":1,"quality":90}""";

    private const string ValidV2SinglePageMarker = """
        {
          "name": "V2",
          "upscalerMethod": 0,
          "scalingFactor": 2,
          "compressionFormat": 1,
          "quality": 90,
          "schemaVersion": 2,
          "grayscaleDetectionThreshold": 12.5,
          "modelsUsed": {
            "1": { "fileName": "2x_MangaJaNai_1200p_V1_ESRGAN_70k.onnx", "futureModelField": "keep" }
          },
          "pages": [
            {
              "fileName": "page001",
              "rawSourceFileName": "src/page001.jpg",
              "upscalerConfig": {
                "upscalerVersion": "1.2.3",
                "executionSide": "Worker",
                "model": 1,
                "scalingFactor": 4
              },
              "preprocessing": {
                "maxDimension": 2000,
                "maxDimensionApplied": true,
                "smartDownscale": 0.75
              },
              "dimensions": {
                "original": { "width": 100, "height": 200 },
                "preprocessed": { "width": 90, "height": 180 },
                "final": { "width": 360, "height": 720 }
              },
              "upscaledAt": "2026-01-02T03:04:05Z",
              "encoding": { "compressionFormat": 0, "quality": 80 },
              "isColor": false,
              "futurePageField": { "kept": true }
            }
          ],
          "futureRootField": "root-keep"
        }
        """;

    public UpscalerMarkerJsonTests()
    {
        _chapterDir = Path.Combine(
            Path.GetTempPath(),
            "upscaler_marker_test_" + Guid.NewGuid().ToString("N")[..8]
        );
        Directory.CreateDirectory(_chapterDir);
        _chapterPath = Path.Combine(_chapterDir, "Chapter 1.cbz");
        _service = new UpscalerJsonHandlingService(
            NullLogger<UpscalerJsonHandlingService>.Instance,
            _fileSystem
        );
    }

    public void Dispose()
    {
        if (Directory.Exists(_chapterDir))
        {
            Directory.Delete(_chapterDir, true);
        }
    }

    // ---------- reads: schema 1 ----------

    [Fact]
    public async Task ReadUpscalerMarkerAsync_LegacyMarker_IsFoundWithNullPages()
    {
        CreateChapter();
        WriteMarker(LegacyMarker);

        UpscalerMarkerReadResult result = await _service.ReadUpscalerMarkerAsync(
            _chapterPath,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(UpscalerMarkerReadStatus.Found, result.Status);
        Assert.NotNull(result.Document);
        Assert.Null(result.Document!.Pages);
        Assert.Null(result.Document.ModelsUsed);
        Assert.Null(result.Document.GrayscaleDetectionThreshold);
        Assert.Null(result.Document.SchemaVersion);
        Assert.Equal("Legacy", result.Document.Name);
        Assert.Equal(UpscalerMethod.MangaJaNai, result.Document.UpscalerMethod);
        Assert.Equal(2, result.Document.ScalingFactor);
        Assert.Equal(CompressionFormat.Png, result.Document.CompressionFormat);
        Assert.Equal(90, result.Document.Quality);
    }

    [Fact]
    public async Task ReadUpscalerMarkerAsync_ExplicitSchemaVersionOne_IsAcceptedAsV1()
    {
        CreateChapter();
        WriteMarker(
            """{"name":"V1","upscalerMethod":0,"scalingFactor":5,"compressionFormat":1,"quality":90,"schemaVersion":1,"unknownRoot":true}"""
        );

        UpscalerMarkerReadResult result = await _service.ReadUpscalerMarkerAsync(
            _chapterPath,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(UpscalerMarkerReadStatus.Found, result.Status);
        Assert.Equal(1, result.Document!.SchemaVersion);
        Assert.Equal(5, result.Document.ScalingFactor);
        Assert.Null(result.Document.Pages);
        Assert.True(result.Document.ExtensionData!.ContainsKey("unknownRoot"));
    }

    [Theory]
    [InlineData(
        """{"name":"P","upscalerMethod":0,"scalingFactor":2,"compressionFormat":1,"quality":90,"pages":[]}"""
    )]
    [InlineData(
        """{"name":"P","upscalerMethod":0,"scalingFactor":2,"compressionFormat":1,"quality":90,"pages":null}"""
    )]
    [InlineData(
        """{"name":"P","upscalerMethod":0,"scalingFactor":2,"compressionFormat":1,"quality":90,"modelsUsed":{}}"""
    )]
    [InlineData(
        """{"name":"P","upscalerMethod":0,"scalingFactor":2,"compressionFormat":1,"quality":90,"grayscaleDetectionThreshold":12}"""
    )]
    [InlineData(
        """{"name":"P","upscalerMethod":0,"scalingFactor":2,"compressionFormat":1,"quality":90,"schemaVersion":1,"pages":[]}"""
    )]
    public async Task ReadUpscalerMarkerAsync_V1WithAnyV2Field_IsUnreadable(string marker)
    {
        CreateChapter();
        WriteMarker(marker);

        UpscalerMarkerReadResult result = await _service.ReadUpscalerMarkerAsync(
            _chapterPath,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(UpscalerMarkerReadStatus.Unreadable, result.Status);
        Assert.Null(result.Document);
        Assert.False(string.IsNullOrEmpty(result.ErrorMessage));
    }

    [Theory]
    [InlineData(3)]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task ReadUpscalerMarkerAsync_UnsupportedSchemaVersion_IsUnreadable(
        int schemaVersion
    )
    {
        CreateChapter();
        WriteMarker(
            $$"""{"name":"P","upscalerMethod":0,"scalingFactor":2,"compressionFormat":1,"quality":90,"schemaVersion":{{schemaVersion}}}"""
        );

        UpscalerMarkerReadResult result = await _service.ReadUpscalerMarkerAsync(
            _chapterPath,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(UpscalerMarkerReadStatus.Unreadable, result.Status);
        Assert.Contains("unsupported schemaVersion", result.ErrorMessage);
    }

    [Theory]
    [InlineData(LegacyMarker)]
    [InlineData(ValidV2SinglePageMarker)]
    [InlineData(
        """{"name":"","upscalerMethod":0,"scalingFactor":2,"compressionFormat":1,"quality":90}"""
    )]
    [InlineData(
        """{"name":"X","upscalerMethod":0,"scalingFactor":2,"compressionFormat":1,"quality":90,"schemaVersion":3}"""
    )]
    public async Task ReadUpscalerMarker_SynchronousTwin_MatchesTheAsyncReader(string markerJson)
    {
        CreateChapter();
        WriteMarker(markerJson);
        CancellationToken ct = TestContext.Current.CancellationToken;

        UpscalerMarkerReadResult syncResult = _service.ReadUpscalerMarker(_chapterPath, ct);
        UpscalerMarkerReadResult asyncResult = await _service.ReadUpscalerMarkerAsync(
            _chapterPath,
            ct
        );

        Assert.Equal(asyncResult.Status, syncResult.Status);
        Assert.Equal(asyncResult.ErrorMessage, syncResult.ErrorMessage);
        if (asyncResult.Document is null)
        {
            Assert.Null(syncResult.Document);
            return;
        }

        Assert.Equal(asyncResult.Document.Name, syncResult.Document!.Name);
        Assert.Equal(asyncResult.Document.ScalingFactor, syncResult.Document.ScalingFactor);
        Assert.Equal(asyncResult.Document.SchemaVersion, syncResult.Document.SchemaVersion);
        Assert.Equal(asyncResult.Document.Pages?.Count, syncResult.Document.Pages?.Count);
        if (asyncResult.Document.Pages is not null && syncResult.Document.Pages is not null)
        {
            Assert.Equal(
                asyncResult.Document.Pages[0].FileName,
                syncResult.Document.Pages[0].FileName
            );
        }
    }

    [Fact]
    public void ReadUpscalerMarker_MissingFileAndNonCbzPath_MatchTheAsyncReader()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        string missing = Path.Combine(_chapterDir, "missing.cbz");
        Assert.Equal(
            UpscalerMarkerReadStatus.NotFound,
            _service.ReadUpscalerMarker(missing, ct).Status
        );

        string notCbz = Path.Combine(_chapterDir, "notes.txt");
        File.WriteAllText(notCbz, "not an archive");
        Assert.Equal(
            UpscalerMarkerReadStatus.NotFound,
            _service.ReadUpscalerMarker(notCbz, ct).Status
        );
    }

    [Theory]
    [InlineData(
        """{"name":"P","upscalerMethod":"MangaJaNai","scalingFactor":2,"compressionFormat":"Png","quality":90}"""
    )]
    [InlineData(
        """{"name":"P","upscalerMethod":"mangajanai","scalingFactor":2,"compressionFormat":"png","quality":90}"""
    )]
    public async Task ReadUpscalerMarkerAsync_StringEnumSpellings_AreAcceptedOnV1Root(string marker)
    {
        CreateChapter();
        WriteMarker(marker);

        UpscalerMarkerReadResult result = await _service.ReadUpscalerMarkerAsync(
            _chapterPath,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(UpscalerMarkerReadStatus.Found, result.Status);
        Assert.Equal(UpscalerMethod.MangaJaNai, result.Document!.UpscalerMethod);
        Assert.Equal(CompressionFormat.Png, result.Document.CompressionFormat);
    }

    // ---------- reads: schema 2 ----------

    [Fact]
    public async Task ReadUpscalerMarkerAsync_V2_NestedDocumentAndMappingOverrides()
    {
        CreateChapter();
        WriteMarker(ValidV2SinglePageMarker);

        UpscalerMarkerReadResult result = await _service.ReadUpscalerMarkerAsync(
            _chapterPath,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(UpscalerMarkerReadStatus.Found, result.Status);
        UpscalerJsonDocumentDto document = result.Document!;
        Assert.Equal(2, document.SchemaVersion);
        Assert.Equal(12.5, document.GrayscaleDetectionThreshold);
        Assert.Equal("Png", document.CompressionFormat.ToString());
        UpscalerMarkerPageJsonDto page = Assert.Single(document.Pages!);
        Assert.Equal("page001", page.FileName);
        Assert.Equal("src/page001.jpg", page.RawSourceFileName);
        Assert.Equal("Worker", page.UpscalerConfig.ExecutionSide);
        Assert.Equal(1, page.UpscalerConfig.Model);
        Assert.Equal(4, page.UpscalerConfig.ScalingFactor);
        Assert.Equal(2000, page.Preprocessing!.MaxDimension);
        Assert.True(page.Preprocessing.MaxDimensionApplied);
        Assert.Equal(0.75, page.Preprocessing.SmartDownscale);
        Assert.Equal("root-keep", document.ExtensionData!["futureRootField"].GetString());
        Assert.True(page.ExtensionData!.ContainsKey("futurePageField"));
        Assert.True(document.ModelsUsed!["1"].ExtensionData!.ContainsKey("futureModelField"));

        PageUpscaleMetadata mapped = UpscalerMarkerMetadataMapping.FromMarkerPage(
            document,
            0,
            "page001.jpg"
        );

        Assert.Equal(0, mapped.PageIndex);
        Assert.Equal(UpscaleModel.MangaJaNai2x1200pV1Esrgan70k, mapped.Model);
        Assert.Equal("2x_MangaJaNai_1200p_V1_ESRGAN_70k.onnx", mapped.ModelFileName);
        Assert.Equal("1.2.3", mapped.UpscalerVersion);
        Assert.Equal(UpscaleExecutionSide.Worker, mapped.ExecutionSide);
        Assert.Equal(new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc), mapped.UpscaledAtUtc);
        Assert.Equal(100, mapped.OriginalWidth);
        Assert.Equal(200, mapped.OriginalHeight);
        Assert.Equal(90, mapped.PreprocessedWidth);
        Assert.Equal(180, mapped.PreprocessedHeight);
        Assert.Equal(360, mapped.UpscaledWidth);
        Assert.Equal(720, mapped.UpscaledHeight);
        // The page's scalingFactor override wins over the root scale.
        Assert.Equal(ScaleFactor.FourX, mapped.ScaleFactor);
        Assert.Equal(2000, mapped.MaxDimension);
        Assert.True(mapped.MaxDimensionSelected);
        Assert.True(mapped.MaxDimensionApplied);
        Assert.Equal(0.75, mapped.SmartDownscaleFactor);
        // isColor=false means grayscale.
        Assert.True(mapped.IsGrayscale);
        Assert.Equal("src/page001.jpg", mapped.SourceEntryName);
        // The archive's actual entry name (with extension) is authoritative when aligned.
        Assert.Equal("page001.jpg", mapped.OutputEntryName);
        // The page encoding snapshot overrides the root profile encoding.
        Assert.Equal(CompressionFormat.Avif, mapped.CompressionFormat);
        Assert.Equal(80, mapped.Quality);
        Assert.True(mapped.ExtensionData!["futurePageField"].GetProperty("kept").GetBoolean());

        // Standalone fallback: output is the extension-less fileName, source falls back to
        // rawSourceFileName when present.
        PageUpscaleMetadata standalone = UpscalerMarkerMetadataMapping.FromMarkerPage(document, 0);
        Assert.Equal("page001", standalone.OutputEntryName);
        Assert.Equal("src/page001.jpg", standalone.SourceEntryName);
    }

    [Fact]
    public async Task ReadUpscalerMarkerAsync_V2_DefaultsRootInheritanceAndPreprocessingAbsence()
    {
        CreateChapter();
        WriteMarker(
            """
            {
              "name": "Inherit",
              "upscalerMethod": 0,
              "scalingFactor": 2,
              "compressionFormat": 1,
              "quality": 90,
              "schemaVersion": 2,
              "grayscaleDetectionThreshold": 12,
              "modelsUsed": { "1500000": { "fileName": "custom.onnx" } },
              "pages": [
                {
                  "fileName": "page001",
                  "upscalerConfig": { "upscalerVersion": "1.0", "executionSide": "server", "model": 1500000 },
                  "dimensions": { "original": { "width": 10, "height": 20 }, "final": { "width": 20, "height": 40 } },
                  "upscaledAt": "2026-01-02T03:04:05+00:00",
                  "isColor": true
                }
              ]
            }
            """
        );

        UpscalerMarkerReadResult result = await _service.ReadUpscalerMarkerAsync(
            _chapterPath,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(UpscalerMarkerReadStatus.Found, result.Status);
        PageUpscaleMetadata mapped = UpscalerMarkerMetadataMapping.FromMarkerPage(
            result.Document!,
            0,
            "page001.jpg"
        );
        Assert.Equal(UpscaleModel.Unknown, mapped.Model);
        Assert.Equal("custom.onnx", mapped.ModelFileName);
        Assert.Equal(UpscaleExecutionSide.Server, mapped.ExecutionSide);
        Assert.Equal(ScaleFactor.TwoX, mapped.ScaleFactor);
        Assert.Equal(CompressionFormat.Png, mapped.CompressionFormat);
        Assert.Equal(90, mapped.Quality);
        Assert.Null(mapped.MaxDimension);
        Assert.False(mapped.MaxDimensionSelected);
        Assert.False(mapped.MaxDimensionApplied);
        Assert.Null(mapped.SmartDownscaleFactor);
        Assert.False(mapped.IsGrayscale);
        Assert.Equal(10, mapped.PreprocessedWidth);
        Assert.Equal(20, mapped.PreprocessedHeight);
        Assert.Equal("page001.jpg", mapped.SourceEntryName);
        Assert.Equal("page001.jpg", mapped.OutputEntryName);
    }

    [Fact]
    public async Task ReadUpscalerMarkerAsync_V2_CaseInsensitiveExecutionSide()
    {
        CreateChapter();
        WriteMarker(ValidV2SinglePageMarker.Replace("\"Worker\"", "\"wOrKeR\""));
        UpscalerMarkerReadResult result = await _service.ReadUpscalerMarkerAsync(
            _chapterPath,
            TestContext.Current.CancellationToken
        );
        Assert.Equal(UpscalerMarkerReadStatus.Found, result.Status);
        Assert.Equal(
            UpscaleExecutionSide.Worker,
            UpscalerMarkerMetadataMapping
                .FromMarkerPage(result.Document!, 0, "page001.jpg")
                .ExecutionSide
        );
    }

    [Theory]
    [InlineData(
        """{"name":"P","upscalerMethod":0,"scalingFactor":2,"compressionFormat":1,"quality":90,"schemaVersion":2,"pages":[]}"""
    )] // missing threshold and modelsUsed
    [InlineData(
        """{"name":"P","upscalerMethod":0,"scalingFactor":2,"compressionFormat":1,"quality":90,"schemaVersion":2,"grayscaleDetectionThreshold":12,"modelsUsed":{}}"""
    )] // missing pages
    [InlineData(
        """{"name":"P","upscalerMethod":0,"scalingFactor":5,"compressionFormat":1,"quality":90,"schemaVersion":2,"grayscaleDetectionThreshold":12,"modelsUsed":{},"pages":[]}"""
    )] // v2 root scale out of range
    [InlineData(
        """{"name":"P","upscalerMethod":0,"scalingFactor":2,"compressionFormat":1,"quality":90,"schemaVersion":2,"grayscaleDetectionThreshold":"12","modelsUsed":{},"pages":[]}"""
    )] // non-numeric threshold
    [InlineData(
        """{"name":"P","upscalerMethod":0,"scalingFactor":2,"compressionFormat":1,"quality":90,"schemaVersion":2,"grayscaleDetectionThreshold":12,"modelsUsed":[],"pages":[]}"""
    )] // modelsUsed not object
    [InlineData(
        """{"name":"P","upscalerMethod":0,"scalingFactor":2,"compressionFormat":1,"quality":90,"schemaVersion":2,"grayscaleDetectionThreshold":12,"modelsUsed":{},"pages":{}}"""
    )] // pages not array
    public async Task ReadUpscalerMarkerAsync_V2MissingOrMalformedRoot_IsUnreadable(string marker)
    {
        CreateChapter();
        WriteMarker(marker);

        UpscalerMarkerReadResult result = await _service.ReadUpscalerMarkerAsync(
            _chapterPath,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(UpscalerMarkerReadStatus.Unreadable, result.Status);
        Assert.Null(result.Document);
        Assert.False(string.IsNullOrEmpty(result.ErrorMessage));
    }

    [Theory]
    [InlineData(
        """
        {"name":"P","upscalerMethod":0,"scalingFactor":2,"compressionFormat":1,"quality":90,
         "schemaVersion":2,"grayscaleDetectionThreshold":12,
         "modelsUsed":{"1":{"fileName":"2x_MangaJaNai_1200p_V1_ESRGAN_70k.onnx"}},
         "pages":[{"fileName":"page001","upscalerConfig":{"upscalerVersion":"1","executionSide":"worker","model":1},"dimensions":{"original":{"width":10,"height":20},"final":{"width":20,"height":40}},"upscaledAt":"2026-01-02T03:04:05Z"}]}
        """
    )] // missing isColor
    [InlineData(
        """
        {"name":"P","upscalerMethod":0,"scalingFactor":2,"compressionFormat":1,"quality":90,
         "schemaVersion":2,"grayscaleDetectionThreshold":12,
         "modelsUsed":{"1":{"fileName":"2x_MangaJaNai_1200p_V1_ESRGAN_70k.onnx"}},
         "pages":[{"fileName":"page001","upscalerConfig":{"upscalerVersion":"","executionSide":"worker","model":1},"dimensions":{"original":{"width":10,"height":20},"final":{"width":20,"height":40}},"upscaledAt":"2026-01-02T03:04:05Z","isColor":true}]}
        """
    )] // blank upscalerVersion
    [InlineData(
        """
        {"name":"P","upscalerMethod":0,"scalingFactor":2,"compressionFormat":1,"quality":90,
         "schemaVersion":2,"grayscaleDetectionThreshold":12,
         "modelsUsed":{"1":{"fileName":"2x_MangaJaNai_1200p_V1_ESRGAN_70k.onnx"}},
         "pages":[{"fileName":"page001","upscalerConfig":{"upscalerVersion":"1","executionSide":"elsewhere","model":1},"dimensions":{"original":{"width":10,"height":20},"final":{"width":20,"height":40}},"upscaledAt":"2026-01-02T03:04:05Z","isColor":true}]}
        """
    )] // bad executionSide
    [InlineData(
        """
        {"name":"P","upscalerMethod":0,"scalingFactor":2,"compressionFormat":1,"quality":90,
         "schemaVersion":2,"grayscaleDetectionThreshold":12,
         "modelsUsed":{"1":{"fileName":"2x_MangaJaNai_1200p_V1_ESRGAN_70k.onnx"}},
         "pages":[{"fileName":"page001","upscalerConfig":{"upscalerVersion":"1","executionSide":"worker","model":2},"dimensions":{"original":{"width":10,"height":20},"final":{"width":20,"height":40}},"upscaledAt":"2026-01-02T03:04:05Z","isColor":true}]}
        """
    )] // page model absent from modelsUsed
    [InlineData(
        """
        {"name":"P","upscalerMethod":0,"scalingFactor":2,"compressionFormat":1,"quality":90,
         "schemaVersion":2,"grayscaleDetectionThreshold":12,
         "modelsUsed":{"1":{"fileName":"2x_MangaJaNai_1200p_V1_ESRGAN_70k.onnx"}},
         "pages":[{"fileName":"page001","upscalerConfig":{"upscalerVersion":"1","executionSide":"worker","model":1},"dimensions":{"original":{"width":0,"height":20},"final":{"width":20,"height":40}},"upscaledAt":"2026-01-02T03:04:05Z","isColor":true}]}
        """
    )] // non-positive original dimension
    [InlineData(
        """
        {"name":"P","upscalerMethod":0,"scalingFactor":2,"compressionFormat":1,"quality":90,
         "schemaVersion":2,"grayscaleDetectionThreshold":12,
         "modelsUsed":{"1":{"fileName":"2x_MangaJaNai_1200p_V1_ESRGAN_70k.onnx"}},
         "pages":[{"fileName":"page001","upscalerConfig":{"upscalerVersion":"1","executionSide":"worker","model":1},"dimensions":{"original":{"width":10,"height":20},"final":{"width":20,"height":40}},"upscaledAt":"not-a-date","isColor":true}]}
        """
    )] // bad timestamp
    [InlineData(
        """
        {"name":"P","upscalerMethod":0,"scalingFactor":2,"compressionFormat":1,"quality":90,
         "schemaVersion":2,"grayscaleDetectionThreshold":12,
         "modelsUsed":{"1":{"fileName":"2x_MangaJaNai_1200p_V1_ESRGAN_70k.onnx"}},
         "pages":[{"fileName":"page001","upscalerConfig":{"upscalerVersion":"1","executionSide":"worker","model":1},"dimensions":{"original":{"width":10,"height":20},"final":{"width":20,"height":40}},"upscaledAt":"2026-01-02T03:04:05Z","isColor":true,"encoding":{"compressionFormat":0}}]}
        """
    )] // incomplete encoding (missing quality)
    [InlineData(
        """
        {"name":"P","upscalerMethod":0,"scalingFactor":2,"compressionFormat":1,"quality":90,
         "schemaVersion":2,"grayscaleDetectionThreshold":12,
         "modelsUsed":{"1":{"fileName":"2x_MangaJaNai_1200p_V1_ESRGAN_70k.onnx"}},
         "pages":[{"fileName":"page001","upscalerConfig":{"upscalerVersion":"1","executionSide":"worker","model":1},"preprocessing":{},"dimensions":{"original":{"width":10,"height":20},"final":{"width":20,"height":40}},"upscaledAt":"2026-01-02T03:04:05Z","isColor":true}]}
        """
    )] // empty preprocessing object
    [InlineData(
        """
        {"name":"P","upscalerMethod":0,"scalingFactor":2,"compressionFormat":1,"quality":90,
         "schemaVersion":2,"grayscaleDetectionThreshold":12,
         "modelsUsed":{"1":{"fileName":"2x_MangaJaNai_1200p_V1_ESRGAN_70k.onnx"}},
         "pages":[{"fileName":"page001","upscalerConfig":{"upscalerVersion":"1","executionSide":"worker","model":1},"preprocessing":{"maxDimensionApplied":true},"dimensions":{"original":{"width":10,"height":20},"final":{"width":20,"height":40}},"upscaledAt":"2026-01-02T03:04:05Z","isColor":true}]}
        """
    )] // maxDimensionApplied true without maxDimension
    [InlineData(
        """
        {"name":"P","upscalerMethod":0,"scalingFactor":2,"compressionFormat":1,"quality":90,
         "schemaVersion":2,"grayscaleDetectionThreshold":12,
         "modelsUsed":{"1":{"fileName":"2x_MangaJaNai_1200p_V1_ESRGAN_70k.onnx"}},
         "pages":[{"fileName":"page001","upscalerConfig":{"upscalerVersion":"1","executionSide":"worker","model":1},"preprocessing":{"smartDownscale":1.0},"dimensions":{"original":{"width":10,"height":20},"final":{"width":20,"height":40}},"upscaledAt":"2026-01-02T03:04:05Z","isColor":true}]}
        """
    )] // smartDownscale out of range
    [InlineData(
        """
        {"name":"P","upscalerMethod":0,"scalingFactor":2,"compressionFormat":1,"quality":90,
         "schemaVersion":2,"grayscaleDetectionThreshold":12,
         "modelsUsed":{"1":{"fileName":"2x_MangaJaNai_1200p_V1_ESRGAN_70k.onnx"}},
         "pages":[{"fileName":"./page001","upscalerConfig":{"upscalerVersion":"1","executionSide":"worker","model":1},"dimensions":{"original":{"width":10,"height":20},"final":{"width":20,"height":40}},"upscaledAt":"2026-01-02T03:04:05Z","isColor":true}]}
        """
    )] // noncanonical fileName leading ./
    [InlineData(
        """
        {"name":"P","upscalerMethod":0,"scalingFactor":2,"compressionFormat":1,"quality":90,
         "schemaVersion":2,"grayscaleDetectionThreshold":12,
         "modelsUsed":{"1":{"fileName":"2x_MangaJaNai_1200p_V1_ESRGAN_70k.onnx"}},
         "pages":[{"fileName":"page001\\page001","upscalerConfig":{"upscalerVersion":"1","executionSide":"worker","model":1},"dimensions":{"original":{"width":10,"height":20},"final":{"width":20,"height":40}},"upscaledAt":"2026-01-02T03:04:05Z","isColor":true}]}
        """
    )] // backslash in fileName
    public async Task ReadUpscalerMarkerAsync_V2MalformedPage_IsUnreadableWithoutDropping(
        string marker
    )
    {
        CreateChapter();
        WriteMarker(marker);

        UpscalerMarkerReadResult result = await _service.ReadUpscalerMarkerAsync(
            _chapterPath,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(UpscalerMarkerReadStatus.Unreadable, result.Status);
        Assert.Null(result.Document);
        Assert.False(string.IsNullOrEmpty(result.ErrorMessage));
    }

    [Theory]
    [InlineData("""{"01":{"fileName":"2x_MangaJaNai_1200p_V1_ESRGAN_70k.onnx"}}""")] // noncanonical key
    [InlineData("""{"1":{"fileName":"wrong.onnx"}}""")] // canonical shipped name mismatch
    [InlineData("""{"65":{"fileName":"custom.onnx"}}""")] // reserved id
    [InlineData("""{"999999":{"fileName":"custom.onnx"}}""")] // reserved id below custom minimum
    [InlineData("""{"1000000":{"fileName":"2x_MangaJaNai_1200p_V1_ESRGAN_70k.onnx"}}""")] // custom id maps shipped file
    [InlineData("""{"1000000":{"fileName":"  "}}""")] // blank fileName
    [InlineData("""{"1000000":{"fileName":"dir/custom.onnx"}}""")] // not base fileName
    [InlineData(
        """{"1":{"fileName":"2x_MangaJaNai_1200p_V1_ESRGAN_70k.onnx"},"1":{"fileName":"2x_MangaJaNai_1200p_V1_ESRGAN_70k.onnx"}}"""
    )] // duplicate key
    [InlineData("""{"0":{"fileName":"x.onnx"}}""")] // zero id invalid
    public async Task ReadUpscalerMarkerAsync_V2BadModelsUsed_IsUnreadable(string modelsUsed)
    {
        string marker = """
            {
              "name":"P","upscalerMethod":0,"scalingFactor":2,"compressionFormat":1,"quality":90,
              "schemaVersion":2,"grayscaleDetectionThreshold":12,
              "modelsUsed":__MODELS_USED__,
              "pages":[{"fileName":"page001","upscalerConfig":{"upscalerVersion":"1","executionSide":"worker","model":1},"dimensions":{"original":{"width":10,"height":20},"final":{"width":40,"height":80}},"upscaledAt":"2026-01-02T03:04:05Z","isColor":true}]
            }
            """.Replace("__MODELS_USED__", modelsUsed, StringComparison.Ordinal);
        CreateChapter();
        WriteMarker(marker);

        UpscalerMarkerReadResult result = await _service.ReadUpscalerMarkerAsync(
            _chapterPath,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(UpscalerMarkerReadStatus.Unreadable, result.Status);
    }

    [Fact]
    public async Task ReadUpscalerMarkerAsync_V2ArchiveCountMismatch_IsUnreadable()
    {
        CreateChapterWithImages(
            """
            {
              "name":"P","upscalerMethod":0,"scalingFactor":2,"compressionFormat":1,"quality":90,
              "schemaVersion":2,"grayscaleDetectionThreshold":12,
              "modelsUsed":{"1":{"fileName":"2x_MangaJaNai_1200p_V1_ESRGAN_70k.onnx"}},
              "pages":[{"fileName":"page001","upscalerConfig":{"upscalerVersion":"1","executionSide":"worker","model":1},"dimensions":{"original":{"width":10,"height":20},"final":{"width":40,"height":80}},"upscaledAt":"2026-01-02T03:04:05Z","isColor":true}]
            }
            """,
            "page001.jpg",
            "page002.jpg"
        );

        UpscalerMarkerReadResult result = await _service.ReadUpscalerMarkerAsync(
            _chapterPath,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(UpscalerMarkerReadStatus.Unreadable, result.Status);
        Assert.Contains("pages", result.ErrorMessage);
    }

    [Fact]
    public async Task ReadUpscalerMarkerAsync_V2ArchiveStemMismatch_IsUnreadable()
    {
        CreateChapterWithImages(
            """
            {
              "name":"P","upscalerMethod":0,"scalingFactor":2,"compressionFormat":1,"quality":90,
              "schemaVersion":2,"grayscaleDetectionThreshold":12,
              "modelsUsed":{"1":{"fileName":"2x_MangaJaNai_1200p_V1_ESRGAN_70k.onnx"}},
              "pages":[{"fileName":"page001","upscalerConfig":{"upscalerVersion":"1","executionSide":"worker","model":1},"dimensions":{"original":{"width":10,"height":20},"final":{"width":40,"height":80}},"upscaledAt":"2026-01-02T03:04:05Z","isColor":true}]
            }
            """,
            "other001.jpg"
        );

        UpscalerMarkerReadResult result = await _service.ReadUpscalerMarkerAsync(
            _chapterPath,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(UpscalerMarkerReadStatus.Unreadable, result.Status);
    }

    [Fact]
    public async Task ReadUpscalerMarkerAsync_V2DuplicatePageFileName_IsUnreadable()
    {
        CreateChapterWithImages(
            """
            {
              "name":"P","upscalerMethod":0,"scalingFactor":2,"compressionFormat":1,"quality":90,
              "schemaVersion":2,"grayscaleDetectionThreshold":12,
              "modelsUsed":{"1":{"fileName":"2x_MangaJaNai_1200p_V1_ESRGAN_70k.onnx"}},
              "pages":[
                {"fileName":"page001","upscalerConfig":{"upscalerVersion":"1","executionSide":"worker","model":1},"dimensions":{"original":{"width":10,"height":20},"final":{"width":40,"height":80}},"upscaledAt":"2026-01-02T03:04:05Z","isColor":true},
                {"fileName":"page001","upscalerConfig":{"upscalerVersion":"1","executionSide":"worker","model":1},"dimensions":{"original":{"width":10,"height":20},"final":{"width":40,"height":80}},"upscaledAt":"2026-01-02T03:04:05Z","isColor":true}
              ]
            }
            """,
            "page001.jpg",
            "page001.png"
        );

        UpscalerMarkerReadResult result = await _service.ReadUpscalerMarkerAsync(
            _chapterPath,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(UpscalerMarkerReadStatus.Unreadable, result.Status);
    }

    [Fact]
    public async Task ReadUpscalerMarkerAsync_V2UnknownRootPageAndNestedFields_AreTolerated()
    {
        CreateChapter();
        WriteMarker(ValidV2SinglePageMarker);

        UpscalerMarkerReadResult result = await _service.ReadUpscalerMarkerAsync(
            _chapterPath,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(UpscalerMarkerReadStatus.Found, result.Status);
        Assert.True(result.Document!.ExtensionData!.ContainsKey("futureRootField"));
        Assert.True(result.Document.Pages![0].ExtensionData!.ContainsKey("futurePageField"));
        Assert.True(
            result.Document.ModelsUsed!["1"].ExtensionData!.ContainsKey("futureModelField")
        );
    }

    [Theory]
    [InlineData("{")] // malformed JSON
    [InlineData("[]")] // root not object
    [InlineData("""{"upscalerMethod":0,"scalingFactor":2,"compressionFormat":1,"quality":90}""")] // no name
    [InlineData(
        """{"name":"  ","upscalerMethod":0,"scalingFactor":2,"compressionFormat":1,"quality":90}"""
    )] // blank name
    [InlineData("""{"name":"P","scalingFactor":2,"compressionFormat":1,"quality":90}""")] // no method
    [InlineData(
        """{"name":"P","upscalerMethod":99,"scalingFactor":2,"compressionFormat":1,"quality":90}"""
    )] // undefined method
    [InlineData("""{"name":"P","upscalerMethod":0,"compressionFormat":1,"quality":90}""")] // no scaling factor
    [InlineData(
        """{"name":"P","upscalerMethod":0,"scalingFactor":0,"compressionFormat":1,"quality":90}"""
    )] // non-positive factor
    [InlineData("""{"name":"P","upscalerMethod":0,"scalingFactor":2,"quality":90}""")] // no format
    [InlineData(
        """{"name":"P","upscalerMethod":0,"scalingFactor":2,"compressionFormat":9,"quality":90}"""
    )] // undefined format
    [InlineData("""{"name":"P","upscalerMethod":0,"scalingFactor":2,"compressionFormat":1}""")] // no quality
    [InlineData(
        """{"name":"P","upscalerMethod":0,"scalingFactor":2,"compressionFormat":1,"quality":-1}"""
    )] // negative quality
    [InlineData(
        """{"name":"P","upscalerMethod":0,"scalingFactor":2,"compressionFormat":1,"quality":90,"schemaVersion":"2"}"""
    )] // string schema version
    [InlineData(
        """{"name":"P","upscalerMethod":0,"scalingFactor":2,"compressionFormat":1,"quality":90,"schemaVersion":2.5}"""
    )] // fractional schema version
    public async Task ReadUpscalerMarkerAsync_InvalidRoot_IsUnreadable(string marker)
    {
        CreateChapter();
        WriteMarker(marker);

        UpscalerMarkerReadResult result = await _service.ReadUpscalerMarkerAsync(
            _chapterPath,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(UpscalerMarkerReadStatus.Unreadable, result.Status);
        Assert.Null(result.Document);
        Assert.False(string.IsNullOrEmpty(result.ErrorMessage));
    }

    [Fact]
    public async Task ReadUpscalerMarkerAsync_MissingEntryOrFile_IsNotFound()
    {
        CreateChapter();

        Assert.Equal(
            UpscalerMarkerReadStatus.NotFound,
            (
                await _service.ReadUpscalerMarkerAsync(
                    _chapterPath,
                    TestContext.Current.CancellationToken
                )
            ).Status
        );
        Assert.Equal(
            UpscalerMarkerReadStatus.NotFound,
            (
                await _service.ReadUpscalerMarkerAsync(
                    Path.Combine(_chapterDir, "missing.cbz"),
                    TestContext.Current.CancellationToken
                )
            ).Status
        );
        Assert.Equal(
            UpscalerMarkerReadStatus.NotFound,
            (
                await _service.ReadUpscalerMarkerAsync(
                    Path.Combine(_chapterDir, "not-an-archive.zip"),
                    TestContext.Current.CancellationToken
                )
            ).Status
        );
    }

    [Fact]
    public async Task ReadUpscalerMarkerAsync_CorruptZip_IsUnreadable()
    {
        CreateChapter();
        File.Delete(_chapterPath);
        await File.WriteAllTextAsync(
            _chapterPath,
            "this is not a zip archive",
            TestContext.Current.CancellationToken
        );

        UpscalerMarkerReadResult result = await _service.ReadUpscalerMarkerAsync(
            _chapterPath,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(UpscalerMarkerReadStatus.Unreadable, result.Status);
        Assert.False(string.IsNullOrEmpty(result.ErrorMessage));
    }

    [Fact]
    public async Task ReadUpscalerMarkerAsync_DuplicateMarkerEntries_IsUnreadable()
    {
        CreateChapter(("upscaler.json", LegacyMarkerUtf8), ("upscaler.json", LegacyMarkerUtf8));

        UpscalerMarkerReadResult result = await _service.ReadUpscalerMarkerAsync(
            _chapterPath,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(UpscalerMarkerReadStatus.Unreadable, result.Status);
    }

    [Fact]
    public async Task ReadUpscalerJsonAsync_NewMarker_StillReadsTheLegacyProfile()
    {
        CreateChapter();
        WriteMarker(ValidV2SinglePageMarker);

        UpscalerProfileJsonDto? profile = await _service.ReadUpscalerJsonAsync(
            _chapterPath,
            TestContext.Current.CancellationToken
        );

        Assert.NotNull(profile);
        Assert.Equal("V2", profile!.Name);
        Assert.Equal(2, profile.ScalingFactor);
    }

    // ---------- writes: full v2 ----------

    [Fact]
    public async Task WriteUpscalerJsonToChapterAsync_FullWrite_EmitsCanonicalNestedV2Document()
    {
        CreateChapterWithImages(string.Empty, "pages/001.avif", "pages/002.webp");
        var lookup = new TestModelFileLookup();
        lookup.Ids["custom.onnx"] = 1_500_000;
        UpscalerJsonHandlingService service = CreateService(threshold: 15.0, lookup: lookup);

        var profile = CreateProfile("Full", ScaleFactor.TwoX, CompressionFormat.Png, 90);
        var pages = new List<PageUpscaleMetadata>
        {
            new()
            {
                PageIndex = 0,
                Model = UpscaleModel.MangaJaNai2x1200pV1Esrgan70k,
                ModelFileName = "ignored-for-known.onnx",
                UpscalerVersion = "1.2.3",
                ExecutionSide = UpscaleExecutionSide.Server,
                UpscaledAtUtc = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc),
                OriginalWidth = 1000,
                OriginalHeight = 1400,
                PreprocessedWidth = 1000,
                PreprocessedHeight = 1400,
                UpscaledWidth = 2000,
                UpscaledHeight = 2800,
                ScaleFactor = ScaleFactor.TwoX,
                MaxDimension = 2000,
                MaxDimensionSelected = true,
                MaxDimensionApplied = true,
                IsGrayscale = false,
                SourceEntryName = "pages/001.jpg",
                OutputEntryName = "pages/001.avif",
                CompressionFormat = CompressionFormat.Png,
                Quality = 90,
                ExtensionData = ExtensionData("futurePageField", "keep-me"),
            },
            new()
            {
                PageIndex = 1,
                Model = UpscaleModel.Unknown,
                ModelFileName = "custom.onnx",
                UpscalerVersion = "1.2.3",
                ExecutionSide = UpscaleExecutionSide.Worker,
                UpscaledAtUtc = new DateTime(2026, 1, 2, 3, 4, 6, DateTimeKind.Utc),
                OriginalWidth = 100,
                OriginalHeight = 200,
                PreprocessedWidth = 50,
                PreprocessedHeight = 100,
                UpscaledWidth = 400,
                UpscaledHeight = 800,
                ScaleFactor = ScaleFactor.FourX,
                SmartDownscaleFactor = 0.75,
                IsGrayscale = true,
                SourceEntryName = "src/002.png",
                OutputEntryName = "pages/002.webp",
                CompressionFormat = CompressionFormat.Webp,
                Quality = 80,
            },
        };

        await service.WriteUpscalerJsonToChapterAsync(
            _chapterPath,
            profile,
            pages,
            TestContext.Current.CancellationToken
        );

        using JsonDocument document = JsonDocument.Parse(await ReadMarkerTextAsync());
        JsonElement root = document.RootElement;
        Assert.Equal(2, root.GetProperty("schemaVersion").GetInt32());
        Assert.Equal(15.0, root.GetProperty("grayscaleDetectionThreshold").GetDouble());
        Assert.Equal("Full", root.GetProperty("name").GetString());
        Assert.Equal(JsonValueKind.Number, root.GetProperty("upscalerMethod").ValueKind);
        Assert.Equal(0, root.GetProperty("upscalerMethod").GetInt32());
        Assert.Equal(2, root.GetProperty("scalingFactor").GetInt32());
        Assert.Equal(1, root.GetProperty("compressionFormat").GetInt32());
        Assert.Equal(90, root.GetProperty("quality").GetInt32());

        // modelsUsed keys are sorted numerically and carry canonical/known and custom file names.
        string[] modelKeys = root.GetProperty("modelsUsed")
            .EnumerateObject()
            .Select(p => p.Name)
            .ToArray();
        Assert.Equal(["1", "1500000"], modelKeys);
        Assert.Equal(
            "2x_MangaJaNai_1200p_V1_ESRGAN_70k.onnx",
            root.GetProperty("modelsUsed").GetProperty("1").GetProperty("fileName").GetString()
        );
        Assert.Equal(
            "custom.onnx",
            root.GetProperty("modelsUsed")
                .GetProperty("1500000")
                .GetProperty("fileName")
                .GetString()
        );

        JsonElement pagesElement = root.GetProperty("pages");
        Assert.Equal(2, pagesElement.GetArrayLength());
        JsonElement first = pagesElement[0];
        Assert.Equal("pages/001", first.GetProperty("fileName").GetString());
        // Mixed source extensions across the chapter: rawSourceFileName is emitted even when the
        // stem matches.
        Assert.Equal("pages/001.jpg", first.GetProperty("rawSourceFileName").GetString());
        Assert.Equal(1, first.GetProperty("upscalerConfig").GetProperty("model").GetInt32());
        Assert.Equal(
            "server",
            first.GetProperty("upscalerConfig").GetProperty("executionSide").GetString()
        );
        Assert.False(first.GetProperty("upscalerConfig").TryGetProperty("scalingFactor", out _));
        // Root encoding equals the page encoding: no encoding object.
        Assert.False(first.TryGetProperty("encoding", out _));
        Assert.Equal(
            2000,
            first.GetProperty("preprocessing").GetProperty("maxDimension").GetInt32()
        );
        Assert.True(
            first.GetProperty("preprocessing").GetProperty("maxDimensionApplied").GetBoolean()
        );
        Assert.False(first.GetProperty("preprocessing").TryGetProperty("smartDownscale", out _));
        Assert.Equal(
            1000,
            first.GetProperty("dimensions").GetProperty("original").GetProperty("width").GetInt32()
        );
        Assert.False(first.GetProperty("dimensions").TryGetProperty("preprocessed", out _));
        Assert.True(first.GetProperty("isColor").GetBoolean());
        Assert.Equal("keep-me", first.GetProperty("futurePageField").GetString());

        JsonElement second = pagesElement[1];
        Assert.Equal("pages/002", second.GetProperty("fileName").GetString());
        Assert.Equal("src/002.png", second.GetProperty("rawSourceFileName").GetString());
        Assert.Equal(1500000, second.GetProperty("upscalerConfig").GetProperty("model").GetInt32());
        Assert.Equal(
            "worker",
            second.GetProperty("upscalerConfig").GetProperty("executionSide").GetString()
        );
        Assert.Equal(
            4,
            second.GetProperty("upscalerConfig").GetProperty("scalingFactor").GetInt32()
        );
        Assert.False(second.GetProperty("upscalerConfig").TryGetProperty("upscalerMethod", out _));
        Assert.Equal(
            0.75,
            second.GetProperty("preprocessing").GetProperty("smartDownscale").GetDouble()
        );
        Assert.False(second.GetProperty("preprocessing").TryGetProperty("maxDimension", out _));
        Assert.Equal(
            50,
            second
                .GetProperty("dimensions")
                .GetProperty("preprocessed")
                .GetProperty("width")
                .GetInt32()
        );
        Assert.Equal(2, second.GetProperty("encoding").GetProperty("compressionFormat").GetInt32());
        Assert.Equal(80, second.GetProperty("encoding").GetProperty("quality").GetInt32());
        Assert.False(second.GetProperty("isColor").GetBoolean());

        // Reading it back maps to the same metadata values (archive entries aligned).
        UpscalerMarkerReadResult read = await service.ReadUpscalerMarkerAsync(
            _chapterPath,
            TestContext.Current.CancellationToken
        );
        Assert.Equal(UpscalerMarkerReadStatus.Found, read.Status);
        using ZipArchive archive = ZipFile.OpenRead(_chapterPath);
        List<string> archiveEntries = ArchivePageEnumerator
            .SelectOrderedImageEntries(archive)
            .Select(e => e.FullName)
            .ToList();
        IReadOnlyList<PageUpscaleMetadata> mapped =
            UpscalerMarkerMetadataMapping.FromMarkerDocument(read.Document!, archiveEntries);
        Assert.Equal(2, mapped.Count);
        Assert.Equal(0, mapped[0].PageIndex);
        Assert.Equal(UpscaleModel.MangaJaNai2x1200pV1Esrgan70k, mapped[0].Model);
        Assert.Equal("pages/001.avif", mapped[0].OutputEntryName);
        Assert.Equal("pages/001.jpg", mapped[0].SourceEntryName);
        Assert.Equal(ScaleFactor.TwoX, mapped[0].ScaleFactor);
        Assert.Equal(2000, mapped[0].MaxDimension);
        Assert.True(mapped[0].MaxDimensionApplied);
        Assert.Equal(CompressionFormat.Png, mapped[0].CompressionFormat);
        Assert.Equal(90, mapped[0].Quality);
        Assert.Equal("keep-me", mapped[0].ExtensionData!["futurePageField"].GetString());

        Assert.Equal(1, mapped[1].PageIndex);
        Assert.Equal(UpscaleModel.Unknown, mapped[1].Model);
        Assert.Equal("custom.onnx", mapped[1].ModelFileName);
        Assert.Equal("pages/002.webp", mapped[1].OutputEntryName);
        Assert.Equal("src/002.png", mapped[1].SourceEntryName);
        Assert.Equal(ScaleFactor.FourX, mapped[1].ScaleFactor);
        Assert.Equal(0.75, mapped[1].SmartDownscaleFactor);
        Assert.Equal(CompressionFormat.Webp, mapped[1].CompressionFormat);
        Assert.Equal(80, mapped[1].Quality);
        Assert.True(mapped[1].IsGrayscale);
    }

    [Fact]
    public async Task WriteUpscalerJsonToChapterAsync_FullWrite_EmitsRawSourceOnlyWhenSourceCannotBeReconstructed()
    {
        CreateChapterWithImages(string.Empty, "pages/001.jpg", "pages/002.jpg");
        var profile = CreateProfile("Sources");
        static PageUpscaleMetadata Page(int index, string source, string output) =>
            new()
            {
                PageIndex = index,
                Model = UpscaleModel.MangaJaNai2x1200pV1Esrgan70k,
                ModelFileName = "2x_MangaJaNai_1200p_V1_ESRGAN_70k.onnx",
                UpscalerVersion = "1.0",
                ExecutionSide = UpscaleExecutionSide.Server,
                UpscaledAtUtc = DateTime.UtcNow,
                OriginalWidth = 10,
                OriginalHeight = 10,
                PreprocessedWidth = 10,
                PreprocessedHeight = 10,
                UpscaledWidth = 20,
                UpscaledHeight = 20,
                ScaleFactor = ScaleFactor.TwoX,
                IsGrayscale = false,
                SourceEntryName = source,
                OutputEntryName = output,
                CompressionFormat = CompressionFormat.Png,
                Quality = 90,
            };

        // Exact same source and output path with uniform source extensions: rawSourceFileName is
        // omitted because the source can be reconstructed from the output entry name.
        CreateChapterWithImages(string.Empty, "pages/001.jpg", "pages/002.jpg");
        await _service.WriteUpscalerJsonToChapterAsync(
            _chapterPath,
            profile,
            [Page(0, "pages/001.jpg", "pages/001.jpg"), Page(1, "pages/002.jpg", "pages/002.jpg")],
            TestContext.Current.CancellationToken
        );

        using JsonDocument samePath = JsonDocument.Parse(await ReadMarkerTextAsync());
        JsonElement samePages = samePath.RootElement.GetProperty("pages");
        Assert.False(samePages[0].TryGetProperty("rawSourceFileName", out _));
        Assert.False(samePages[1].TryGetProperty("rawSourceFileName", out _));

        // A format conversion changes the extension: the source path must be recorded so the
        // reader round-trip keeps the source extension instead of falling back to the output one.
        CreateChapterWithImages(string.Empty, "pages/001.webp", "pages/002.webp");
        await _service.WriteUpscalerJsonToChapterAsync(
            _chapterPath,
            profile,
            [
                Page(0, "pages/001.jpg", "pages/001.webp"),
                Page(1, "pages/002.jpg", "pages/002.webp"),
            ],
            TestContext.Current.CancellationToken
        );

        using JsonDocument converted = JsonDocument.Parse(await ReadMarkerTextAsync());
        JsonElement convertedPages = converted.RootElement.GetProperty("pages");
        Assert.Equal(
            "pages/001.jpg",
            convertedPages[0].GetProperty("rawSourceFileName").GetString()
        );
        Assert.Equal(
            "pages/002.jpg",
            convertedPages[1].GetProperty("rawSourceFileName").GetString()
        );

        UpscalerMarkerReadResult convertedRead = await _service.ReadUpscalerMarkerAsync(
            _chapterPath,
            TestContext.Current.CancellationToken
        );
        Assert.Equal(UpscalerMarkerReadStatus.Found, convertedRead.Status);
        using (ZipArchive archive = ZipFile.OpenRead(_chapterPath))
        {
            List<string> archiveEntries = ArchivePageEnumerator
                .SelectOrderedImageEntries(archive)
                .Select(entry => entry.FullName)
                .ToList();
            IReadOnlyList<PageUpscaleMetadata> mapped =
                UpscalerMarkerMetadataMapping.FromMarkerDocument(
                    convertedRead.Document!,
                    archiveEntries
                );
            Assert.Equal("pages/001.jpg", mapped[0].SourceEntryName);
            Assert.Equal("pages/001.webp", mapped[0].OutputEntryName);
            Assert.Equal("pages/002.jpg", mapped[1].SourceEntryName);
            Assert.Equal("pages/002.webp", mapped[1].OutputEntryName);
        }

        // Mixed source extensions across the chapter: both sources are emitted even when source
        // and output paths are identical.
        CreateChapterWithImages(string.Empty, "pages/001.jpg", "pages/002.png");
        await _service.WriteUpscalerJsonToChapterAsync(
            _chapterPath,
            profile,
            [Page(0, "pages/001.jpg", "pages/001.jpg"), Page(1, "pages/002.png", "pages/002.png")],
            TestContext.Current.CancellationToken
        );

        using JsonDocument mixedExtensions = JsonDocument.Parse(await ReadMarkerTextAsync());
        JsonElement mixedPages = mixedExtensions.RootElement.GetProperty("pages");
        Assert.Equal("pages/001.jpg", mixedPages[0].GetProperty("rawSourceFileName").GetString());
        Assert.Equal("pages/002.png", mixedPages[1].GetProperty("rawSourceFileName").GetString());

        // Uniform extension but a different source folder: only that page emits rawSourceFileName.
        CreateChapterWithImages(string.Empty, "pages/001.jpg", "pages/002.jpg");
        await _service.WriteUpscalerJsonToChapterAsync(
            _chapterPath,
            profile,
            [Page(0, "pages/001.jpg", "pages/001.jpg"), Page(1, "other/002.jpg", "pages/002.jpg")],
            TestContext.Current.CancellationToken
        );

        using JsonDocument differingStem = JsonDocument.Parse(await ReadMarkerTextAsync());
        JsonElement differingPages = differingStem.RootElement.GetProperty("pages");
        Assert.False(differingPages[0].TryGetProperty("rawSourceFileName", out _));
        Assert.Equal(
            "other/002.jpg",
            differingPages[1].GetProperty("rawSourceFileName").GetString()
        );
    }

    [Fact]
    public async Task WriteUpscalerJsonToChapterAsync_CustomModelWithoutLookup_FailsBeforeModifyingMarker()
    {
        CreateChapter();
        WriteMarker(LegacyMarker);
        var profile = CreateProfile("Custom");
        byte[] before = ReadMarkerBytes();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.WriteUpscalerJsonToChapterAsync(
                _chapterPath,
                profile,
                [
                    CompletePage(0) with
                    {
                        Model = UpscaleModel.Unknown,
                        ModelFileName = "custom.onnx",
                    },
                ],
                TestContext.Current.CancellationToken
            )
        );
        Assert.Equal(before, ReadMarkerBytes());

        // A resolved id below the custom minimum is also rejected and leaves the marker alone.
        var lowLookup = new TestModelFileLookup();
        lowLookup.Ids["custom.onnx"] = 64;
        UpscalerJsonHandlingService lowService = CreateService(lookup: lowLookup);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            lowService.WriteUpscalerJsonToChapterAsync(
                _chapterPath,
                profile,
                [
                    CompletePage(0) with
                    {
                        Model = UpscaleModel.Unknown,
                        ModelFileName = "custom.onnx",
                    },
                ],
                TestContext.Current.CancellationToken
            )
        );
        Assert.Equal(before, ReadMarkerBytes());
    }

    [Fact]
    public async Task WriteUpscalerJsonToChapterAsync_FullWriteWithNoPagesOnNonEmptyArchive_WritesLegacyV1()
    {
        CreateChapterWithImages(string.Empty, "page001.jpg");

        await _service.WriteUpscalerJsonToChapterAsync(
            _chapterPath,
            CreateProfile("Empty"),
            [],
            TestContext.Current.CancellationToken
        );

        using JsonDocument document = JsonDocument.Parse(await ReadMarkerTextAsync());
        string[] keys = document
            .RootElement.EnumerateObject()
            .Select(property => property.Name)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(
            ["compressionFormat", "name", "quality", "scalingFactor", "upscalerMethod"],
            keys
        );
    }

    [Fact]
    public async Task WriteUpscalerJsonToChapterAsync_FullWriteWithNoPagesOnEmptyArchive_EmitsEmptyV2Arrays()
    {
        CreateChapterWithImages(string.Empty);

        await _service.WriteUpscalerJsonToChapterAsync(
            _chapterPath,
            CreateProfile("Empty"),
            [],
            TestContext.Current.CancellationToken
        );

        using JsonDocument document = JsonDocument.Parse(await ReadMarkerTextAsync());
        JsonElement root = document.RootElement;
        Assert.Equal(2, root.GetProperty("schemaVersion").GetInt32());
        Assert.Equal(12.0, root.GetProperty("grayscaleDetectionThreshold").GetDouble());
        Assert.Equal(0, root.GetProperty("pages").GetArrayLength());
        Assert.Empty(root.GetProperty("modelsUsed").EnumerateObject());
    }

    [Fact]
    public async Task WriteUpscalerJsonToChapterAsync_FullWritePageCountMismatch_WritesLegacyV1()
    {
        CreateChapterWithImages(string.Empty, "page001.jpg", "page002.jpg");

        await _service.WriteUpscalerJsonToChapterAsync(
            _chapterPath,
            CreateProfile("CountMismatch"),
            [CompletePage(0) with { OutputEntryName = "page001.jpg" }],
            TestContext.Current.CancellationToken
        );

        using JsonDocument document = JsonDocument.Parse(await ReadMarkerTextAsync());
        Assert.Equal(
            ["compressionFormat", "name", "quality", "scalingFactor", "upscalerMethod"],
            document
                .RootElement.EnumerateObject()
                .Select(property => property.Name)
                .OrderBy(name => name, StringComparer.Ordinal)
                .ToArray()
        );
        Assert.False(document.RootElement.TryGetProperty("schemaVersion", out _));
    }

    [Fact]
    public async Task WriteUpscalerJsonToChapterAsync_FullWriteStemOrOrderMismatch_WritesLegacyV1()
    {
        CreateChapterWithImages(string.Empty, "page001.jpg", "page002.jpg");

        await _service.WriteUpscalerJsonToChapterAsync(
            _chapterPath,
            CreateProfile("StemMismatch"),
            [
                CompletePage(0) with
                {
                    OutputEntryName = "page001.jpg",
                },
                CompletePage(1) with
                {
                    OutputEntryName = "page999.jpg",
                },
            ],
            TestContext.Current.CancellationToken
        );

        using (JsonDocument document = JsonDocument.Parse(await ReadMarkerTextAsync()))
        {
            Assert.False(document.RootElement.TryGetProperty("schemaVersion", out _));
            Assert.False(document.RootElement.TryGetProperty("pages", out _));
        }

        // Pages aligned in the wrong order are also rejected (page count matches, stems do not).
        await _service.WriteUpscalerJsonToChapterAsync(
            _chapterPath,
            CreateProfile("OrderMismatch"),
            [
                CompletePage(0) with
                {
                    OutputEntryName = "page002.jpg",
                },
                CompletePage(1) with
                {
                    OutputEntryName = "page001.jpg",
                },
            ],
            TestContext.Current.CancellationToken
        );

        using JsonDocument ordered = JsonDocument.Parse(await ReadMarkerTextAsync());
        Assert.False(ordered.RootElement.TryGetProperty("schemaVersion", out _));
        Assert.False(ordered.RootElement.TryGetProperty("pages", out _));
    }

    [Fact]
    public async Task WriteUpscalerJsonToChapterAsync_FullWrite_AlignedPagesStillEmitSchemaV2()
    {
        CreateChapterWithImages(string.Empty, "page001.jpg", "page002.jpg");

        await _service.WriteUpscalerJsonToChapterAsync(
            _chapterPath,
            CreateProfile("Aligned"),
            [
                CompletePage(0) with
                {
                    OutputEntryName = "page001.jpg",
                },
                CompletePage(1) with
                {
                    OutputEntryName = "page002.jpg",
                },
            ],
            TestContext.Current.CancellationToken
        );

        using JsonDocument document = JsonDocument.Parse(await ReadMarkerTextAsync());
        JsonElement root = document.RootElement;
        Assert.Equal(2, root.GetProperty("schemaVersion").GetInt32());
        Assert.Equal(2, root.GetProperty("pages").GetArrayLength());
        Assert.Equal("page001", root.GetProperty("pages")[0].GetProperty("fileName").GetString());
        Assert.Equal("page002", root.GetProperty("pages")[1].GetProperty("fileName").GetString());
    }

    [Fact]
    public async Task WriteUpscalerJsonToChapterAsync_FullWriteIncompletePages_WritesLegacyV1AndNeverPartialV2()
    {
        CreateChapterWithImages(string.Empty, "page001.jpg");
        // Sparse/degraded metadata (no dimensions, no version, etc.) must not produce v2.
        var pages = new List<PageUpscaleMetadata>
        {
            new()
            {
                PageIndex = 0,
                Model = UpscaleModel.MangaJaNai2x1200pV1Esrgan70k,
                OutputEntryName = "page001.jpg",
            },
        };

        await _service.WriteUpscalerJsonToChapterAsync(
            _chapterPath,
            CreateProfile("Degraded"),
            pages,
            TestContext.Current.CancellationToken
        );

        using JsonDocument document = JsonDocument.Parse(await ReadMarkerTextAsync());
        string[] keys = document
            .RootElement.EnumerateObject()
            .Select(property => property.Name)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(
            ["compressionFormat", "name", "quality", "scalingFactor", "upscalerMethod"],
            keys
        );

        // A non-contiguous page list is likewise not metadata-complete: page index 1 alone is
        // incomplete and falls back to the legacy v1 profile-only marker.
        PageUpscaleMetadata gapped = CompletePage(1) with { OutputEntryName = "page001.jpg" };
        await _service.WriteUpscalerJsonToChapterAsync(
            _chapterPath,
            CreateProfile("Gap"),
            [gapped],
            TestContext.Current.CancellationToken
        );
        using JsonDocument gapDocument = JsonDocument.Parse(await ReadMarkerTextAsync());
        Assert.False(gapDocument.RootElement.TryGetProperty("schemaVersion", out _));
        Assert.False(gapDocument.RootElement.TryGetProperty("pages", out _));
    }

    [Fact]
    public async Task WriteUpscalerJsonToChapterAsync_FullWriteIncompletePagesOnValidV1Marker_LeavesMarkerUntouched()
    {
        CreateChapter();
        WriteMarker(LegacyMarker);
        byte[] before = ReadMarkerBytes();

        await _service.WriteUpscalerJsonToChapterAsync(
            _chapterPath,
            CreateProfile("ShouldNotApply"),
            [new PageUpscaleMetadata { PageIndex = 0, OutputEntryName = "page001.jpg" }],
            TestContext.Current.CancellationToken
        );

        Assert.Equal(before, ReadMarkerBytes());
    }

    [Fact]
    public async Task WriteUpscalerJsonToChapterAsync_FullWriteIncompletePagesOnExistingV2_WritesLegacyV1()
    {
        CreateChapter();
        WriteMarker(ValidV2SinglePageMarker);

        await _service.WriteUpscalerJsonToChapterAsync(
            _chapterPath,
            CreateProfile("RewriteIncomplete"),
            [new PageUpscaleMetadata { PageIndex = 0, OutputEntryName = "page001.jpg" }],
            TestContext.Current.CancellationToken
        );

        using JsonDocument document = JsonDocument.Parse(await ReadMarkerTextAsync());
        string[] keys = document
            .RootElement.EnumerateObject()
            .Select(property => property.Name)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(
            ["compressionFormat", "name", "quality", "scalingFactor", "upscalerMethod"],
            keys
        );
        Assert.Equal("RewriteIncomplete", document.RootElement.GetProperty("name").GetString());
    }

    [Fact]
    public async Task WriteUpscalerJsonToChapterAsync_FullWriteOnValidExistingMarker_PreservesRootUnknowns()
    {
        CreateChapter();
        WriteMarker(ValidV2SinglePageMarker);

        await _service.WriteUpscalerJsonToChapterAsync(
            _chapterPath,
            CreateProfile("Full", ScaleFactor.TwoX, CompressionFormat.Png, 90),
            [CompletePage(0) with { OutputEntryName = "page001.jpg" }],
            TestContext.Current.CancellationToken
        );

        using JsonDocument document = JsonDocument.Parse(await ReadMarkerTextAsync());
        JsonElement root = document.RootElement;
        Assert.Equal(2, root.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("root-keep", root.GetProperty("futureRootField").GetString());
    }

    [Fact]
    public async Task WriteUpscalerJsonToChapterAsync_FullWrite_StaleExistingV2Pages_PreservesRootUnknowns()
    {
        // The existing v2 marker describes one page, but the archive now has two images, so the
        // strict reader rejects its pages as unaligned; a full rewrite still carries the unknown
        // root field forward.
        CreateChapterWithImages(ValidV2SinglePageMarker, "page001.jpg", "page002.jpg");

        await _service.WriteUpscalerJsonToChapterAsync(
            _chapterPath,
            CreateProfile("Rewritten", ScaleFactor.TwoX, CompressionFormat.Png, 90),
            [
                CompletePage(0) with
                {
                    OutputEntryName = "page001.jpg",
                },
                CompletePage(1) with
                {
                    OutputEntryName = "page002.jpg",
                },
            ],
            TestContext.Current.CancellationToken
        );

        using JsonDocument document = JsonDocument.Parse(await ReadMarkerTextAsync());
        JsonElement root = document.RootElement;
        Assert.Equal(2, root.GetProperty("schemaVersion").GetInt32());
        Assert.Equal(2, root.GetProperty("pages").GetArrayLength());
        Assert.Equal("root-keep", root.GetProperty("futureRootField").GetString());

        // Known root fields must not be duplicated into root extension data. Enumerating the raw
        // JSON catches duplicate keys (which JsonDocument preserves) that a strict JSON reader
        // would otherwise silently resolve to the last occurrence.
        string[] rootNames = root.EnumerateObject().Select(property => property.Name).ToArray();
        Assert.Equal(
            rootNames.Length,
            rootNames.Distinct(StringComparer.OrdinalIgnoreCase).Count()
        );
        Assert.Equal(
            [
                "compressionFormat",
                "futureRootField",
                "grayscaleDetectionThreshold",
                "modelsUsed",
                "name",
                "pages",
                "quality",
                "scalingFactor",
                "schemaVersion",
                "upscalerMethod",
            ],
            rootNames.OrderBy(name => name, StringComparer.Ordinal).ToArray()
        );
        foreach (
            string knownRootName in new[]
            {
                "name",
                "upscalerMethod",
                "scalingFactor",
                "compressionFormat",
                "quality",
                "schemaVersion",
                "grayscaleDetectionThreshold",
                "modelsUsed",
                "pages",
            }
        )
        {
            Assert.Equal(
                1,
                rootNames.Count(name =>
                    string.Equals(name, knownRootName, StringComparison.OrdinalIgnoreCase)
                )
            );
        }
    }

    [Fact]
    public async Task WriteUpscalerJsonToChapterAsync_FullWrite_ExistingV1MarkerWithCompleteAlignedPages_EmitsSchemaV2()
    {
        CreateChapter();
        WriteMarker(LegacyMarker);

        await _service.WriteUpscalerJsonToChapterAsync(
            _chapterPath,
            CreateProfile("Upgraded", ScaleFactor.TwoX, CompressionFormat.Png, 90),
            [CompletePage(0) with { OutputEntryName = "page001.jpg" }],
            TestContext.Current.CancellationToken
        );

        using JsonDocument document = JsonDocument.Parse(await ReadMarkerTextAsync());
        JsonElement root = document.RootElement;
        Assert.Equal(2, root.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("Upgraded", root.GetProperty("name").GetString());
        JsonElement pages = root.GetProperty("pages");
        Assert.Equal(1, pages.GetArrayLength());
        Assert.Equal("page001", pages[0].GetProperty("fileName").GetString());
    }

    // ---------- writes: profile-only ----------

    [Fact]
    public async Task WriteUpscalerJsonToChapterAsync_ProfileOnlyWithoutMarker_WritesLegacyShape()
    {
        CreateChapter();

        await _service.WriteUpscalerJsonToChapterAsync(
            _chapterPath,
            CreateProfile("Legacy Shape"),
            TestContext.Current.CancellationToken
        );

        using JsonDocument document = JsonDocument.Parse(await ReadMarkerTextAsync());
        string[] keys = document
            .RootElement.EnumerateObject()
            .Select(property => property.Name)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(
            ["compressionFormat", "name", "quality", "scalingFactor", "upscalerMethod"],
            keys
        );
    }

    [Fact]
    public async Task WriteUpscalerJsonToChapterAsync_ProfileOnlyOnLegacyMarker_DoesNotUpgrade()
    {
        CreateChapter();
        WriteMarker(LegacyMarker);

        await _service.WriteUpscalerJsonToChapterAsync(
            _chapterPath,
            CreateProfile("Updated"),
            TestContext.Current.CancellationToken
        );

        using JsonDocument document = JsonDocument.Parse(await ReadMarkerTextAsync());
        Assert.Equal("Updated", document.RootElement.GetProperty("name").GetString());
        Assert.False(document.RootElement.TryGetProperty("schemaVersion", out _));
        Assert.False(document.RootElement.TryGetProperty("pages", out _));
        Assert.False(document.RootElement.TryGetProperty("modelsUsed", out _));
        Assert.False(document.RootElement.TryGetProperty("grayscaleDetectionThreshold", out _));
    }

    [Fact]
    public async Task WriteUpscalerJsonToChapterAsync_ProfileOnlyOnV1WithExplicitVersion_PreservesVersionAndUnknowns()
    {
        CreateChapter();
        WriteMarker(
            """
            {"name":"Old","upscalerMethod":0,"scalingFactor":1,"compressionFormat":0,"quality":50,
             "schemaVersion":1,"futureRootField":{"nested":[1,2,3]}}
            """
        );

        await _service.WriteUpscalerJsonToChapterAsync(
            _chapterPath,
            CreateProfile("New", ScaleFactor.TwoX, CompressionFormat.Png, 90),
            TestContext.Current.CancellationToken
        );

        using JsonDocument document = JsonDocument.Parse(await ReadMarkerTextAsync());
        JsonElement root = document.RootElement;
        Assert.Equal("New", root.GetProperty("name").GetString());
        Assert.Equal(2, root.GetProperty("scalingFactor").GetInt32());
        Assert.Equal(1, root.GetProperty("compressionFormat").GetInt32());
        Assert.Equal(90, root.GetProperty("quality").GetInt32());
        Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
        Assert.Equal(3, root.GetProperty("futureRootField").GetProperty("nested").GetArrayLength());
        Assert.False(root.TryGetProperty("pages", out _));
    }

    [Fact]
    public async Task WriteUpscalerJsonToChapterAsync_ProfileOnlyOnV2_PreservesPagesModelsThresholdAndUnknowns()
    {
        CreateChapter();
        WriteMarker(ValidV2SinglePageMarker);

        await _service.WriteUpscalerJsonToChapterAsync(
            _chapterPath,
            CreateProfile("Patched", ScaleFactor.FourX, CompressionFormat.Avif, 70),
            TestContext.Current.CancellationToken
        );

        using JsonDocument document = JsonDocument.Parse(await ReadMarkerTextAsync());
        JsonElement root = document.RootElement;

        Assert.Equal("Patched", root.GetProperty("name").GetString());
        Assert.Equal(4, root.GetProperty("scalingFactor").GetInt32());
        Assert.Equal(0, root.GetProperty("compressionFormat").GetInt32());
        Assert.Equal(70, root.GetProperty("quality").GetInt32());

        // Everything beyond the five root fields survives semantically.
        Assert.Equal(2, root.GetProperty("schemaVersion").GetInt32());
        Assert.Equal(12.5, root.GetProperty("grayscaleDetectionThreshold").GetDouble());
        Assert.Equal("root-keep", root.GetProperty("futureRootField").GetString());
        Assert.Equal(
            "2x_MangaJaNai_1200p_V1_ESRGAN_70k.onnx",
            root.GetProperty("modelsUsed").GetProperty("1").GetProperty("fileName").GetString()
        );
        Assert.Equal(
            "keep",
            root.GetProperty("modelsUsed")
                .GetProperty("1")
                .GetProperty("futureModelField")
                .GetString()
        );
        JsonElement page = Assert.Single(root.GetProperty("pages").EnumerateArray());
        Assert.Equal("page001", page.GetProperty("fileName").GetString());
        Assert.Equal("src/page001.jpg", page.GetProperty("rawSourceFileName").GetString());
        Assert.Equal(4, page.GetProperty("upscalerConfig").GetProperty("scalingFactor").GetInt32());
        Assert.True(page.GetProperty("futurePageField").GetProperty("kept").GetBoolean());
    }

    [Fact]
    public async Task WriteUpscalerJsonToChapterAsync_ProfileOnlyOnFutureV3_PreservesVersionAndEverythingElse()
    {
        CreateChapter();
        WriteMarker(
            """
            {
              "name":"Future","upscalerMethod":0,"scalingFactor":1,"compressionFormat":0,"quality":50,
              "schemaVersion":3,
              "grayscaleDetectionThreshold":7.5,
              "modelsUsed":{"1":{"fileName":"future.onnx"}},
              "pages":[{"fileName":"page001","futureShape":{"x":1}}],
              "futureRootField":"keep"
            }
            """
        );

        await _service.WriteUpscalerJsonToChapterAsync(
            _chapterPath,
            CreateProfile("Now", ScaleFactor.ThreeX, CompressionFormat.Webp, 88),
            TestContext.Current.CancellationToken
        );

        using JsonDocument document = JsonDocument.Parse(await ReadMarkerTextAsync());
        JsonElement root = document.RootElement;
        Assert.Equal("Now", root.GetProperty("name").GetString());
        Assert.Equal(3, root.GetProperty("scalingFactor").GetInt32());
        Assert.Equal(2, root.GetProperty("compressionFormat").GetInt32());
        Assert.Equal(88, root.GetProperty("quality").GetInt32());
        Assert.Equal(3, root.GetProperty("schemaVersion").GetInt32());
        Assert.Equal(7.5, root.GetProperty("grayscaleDetectionThreshold").GetDouble());
        Assert.Equal(
            "future.onnx",
            root.GetProperty("modelsUsed").GetProperty("1").GetProperty("fileName").GetString()
        );
        Assert.Equal(
            1,
            root.GetProperty("pages")[0].GetProperty("futureShape").GetProperty("x").GetInt32()
        );
        Assert.Equal("keep", root.GetProperty("futureRootField").GetString());

        // Reads still reject the unsupported version.
        UpscalerMarkerReadResult read = await _service.ReadUpscalerMarkerAsync(
            _chapterPath,
            TestContext.Current.CancellationToken
        );
        Assert.Equal(UpscalerMarkerReadStatus.Unreadable, read.Status);
        Assert.Contains("unsupported schemaVersion", read.ErrorMessage);
    }

    [Fact]
    public async Task WriteUpscalerJsonToChapterAsync_ProfileOnlyOnMalformedMarker_WritesLegacyShape()
    {
        CreateChapter(("upscaler.json", """{"Name":"Old"}"""u8.ToArray()));

        await _service.WriteUpscalerJsonToChapterAsync(
            _chapterPath,
            CreateProfile("Recovered"),
            TestContext.Current.CancellationToken
        );

        using JsonDocument document = JsonDocument.Parse(await ReadMarkerTextAsync());
        Assert.Equal("Recovered", document.RootElement.GetProperty("name").GetString());
        Assert.False(document.RootElement.TryGetProperty("pages", out _));
        Assert.Equal(
            UpscalerMarkerReadStatus.Found,
            (
                await _service.ReadUpscalerMarkerAsync(
                    _chapterPath,
                    TestContext.Current.CancellationToken
                )
            ).Status
        );
    }

    [Fact]
    public async Task WriteUpscalerJsonToChapterAsync_DuplicateMarkerEntries_LeavesExactlyOne()
    {
        CreateChapter(("upscaler.json", LegacyMarkerUtf8), ("upscaler.json", LegacyMarkerUtf8));

        await _service.WriteUpscalerJsonToChapterAsync(
            _chapterPath,
            CreateProfile("Deduped"),
            TestContext.Current.CancellationToken
        );

        using (ZipArchive archive = ZipFile.OpenRead(_chapterPath))
        {
            Assert.Equal(1, archive.Entries.Count(entry => entry.FullName == "upscaler.json"));
        }
        Assert.Equal(
            UpscalerMarkerReadStatus.Found,
            (
                await _service.ReadUpscalerMarkerAsync(
                    _chapterPath,
                    TestContext.Current.CancellationToken
                )
            ).Status
        );
    }

    [Fact]
    public async Task WriteUpscalerJsonToStagingFileAsync_FullWrite_WritesSchemaVersionAndPages()
    {
        string stagingPath = Path.Combine(_chapterDir, ".Chapter 1.upscaled.abc123.cbz.tmp");
        using (ZipArchive archive = ZipFile.Open(stagingPath, ZipArchiveMode.Create))
        using (Stream page = archive.CreateEntry("page001.jpg").Open())
        {
            page.Write([0xFF, 0xD8]);
        }

        await _service.WriteUpscalerJsonToStagingFileAsync(
            stagingPath,
            CreateProfile("Staged"),
            [CompletePage(0) with { OutputEntryName = "page001.jpg" }],
            TestContext.Current.CancellationToken
        );

        using ZipArchive written = ZipFile.OpenRead(stagingPath);
        Assert.Equal(
            ["page001.jpg", "upscaler.json"],
            written.Entries.Select(entry => entry.FullName)
        );
        using (Stream json = written.GetEntry("upscaler.json")!.Open())
        using (JsonDocument document = JsonDocument.Parse(json))
        {
            Assert.Equal(2, document.RootElement.GetProperty("schemaVersion").GetInt32());
            Assert.Equal(1, document.RootElement.GetProperty("pages").GetArrayLength());
        }
    }

    // ---------- mapping helper (journal flat shape kept intact) ----------

    [Fact]
    public void JournalMapping_ToJsonList_SortsDedupesAndNormalizes()
    {
        var pages = new List<PageUpscaleMetadata>
        {
            new()
            {
                PageIndex = 5,
                Model = (UpscaleModel)999,
                ModelFileName = @"C:\models\2x_MangaJaNai_1200p_V1_ESRGAN_70k.onnx",
                ScaleFactor = (ScaleFactor)42,
                ExecutionSide = (UpscaleExecutionSide)7,
                UpscaledAtUtc = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Local),
            },
            new() { PageIndex = 1, ModelFileName = "/nested/dir/model.onnx" },
            new() { PageIndex = 5, ModelFileName = "duplicate.onnx" },
        };

        List<PageUpscaleJsonDto> json = PageUpscaleMetadataJsonMapping.ToJsonList(pages);

        Assert.Equal(2, json.Count);
        Assert.Equal(1, json[0].PageIndex);
        Assert.Equal("model.onnx", json[0].ModelFileName);
        Assert.Equal(5, json[1].PageIndex);
        Assert.Equal("2x_MangaJaNai_1200p_V1_ESRGAN_70k.onnx", json[1].ModelFileName);
        Assert.Equal(UpscaleModel.Unknown, json[1].Model);
        Assert.Equal(ScaleFactor.Unknown, json[1].ScaleFactor);
        Assert.Equal(UpscaleExecutionSide.Unknown, json[1].ExecutionSide);
        Assert.Equal(DateTimeKind.Utc, json[1].UpscaledAtUtc!.Value.Kind);
    }

    [Fact]
    public void JournalMapping_FromJson_RoundTripsAMetadataRecord()
    {
        var metadata = new PageUpscaleMetadata
        {
            PageIndex = 3,
            Model = UpscaleModel.IllustrationJaNai2xV3DenoiseSpanS30kFp32,
            ModelFileName = "span.onnx",
            UpscalerVersion = "9.9",
            ExecutionSide = UpscaleExecutionSide.Server,
            UpscaledAtUtc = new DateTime(2026, 6, 7, 8, 9, 10, DateTimeKind.Utc),
            OriginalWidth = 100,
            OriginalHeight = 200,
            PreprocessedWidth = 90,
            PreprocessedHeight = 180,
            UpscaledWidth = 360,
            UpscaledHeight = 720,
            ScaleFactor = ScaleFactor.FourX,
            MaxDimension = 500,
            MaxDimensionSelected = true,
            MaxDimensionApplied = false,
            SmartDownscaleFactor = 0.75,
            IsGrayscale = true,
            SourceEntryName = "volume 01/001.jpg",
            OutputEntryName = "volume 01/001.avif",
            CompressionFormat = CompressionFormat.Avif,
            Quality = 90,
        };

        PageUpscaleMetadata roundTripped = PageUpscaleMetadataJsonMapping.FromJson(
            PageUpscaleMetadataJsonMapping.ToJson(metadata)
        );

        Assert.Equal(metadata, roundTripped);
    }

    [Fact]
    public void JournalMapping_RoundTripsUnknownPageFields_ThroughTheRecordCarrier()
    {
        PageUpscaleMetadata roundTripped;
        using (
            JsonDocument carrier = JsonDocument.Parse(
                """{"futureField":{"kept":true},"label":"x"}"""
            )
        )
        {
            var metadata = new PageUpscaleMetadata
            {
                PageIndex = 0,
                ExtensionData = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
                {
                    ["futureField"] = carrier.RootElement.GetProperty("futureField"),
                    ["label"] = carrier.RootElement.GetProperty("label"),
                },
            };

            roundTripped = PageUpscaleMetadataJsonMapping.FromJson(
                PageUpscaleMetadataJsonMapping.ToJson(metadata)
            );
        }

        Assert.NotNull(roundTripped.ExtensionData);
        Assert.Equal(2, roundTripped.ExtensionData!.Count);
        Assert.True(roundTripped.ExtensionData["futureField"].GetProperty("kept").GetBoolean());
        Assert.Equal("x", roundTripped.ExtensionData["label"].GetString());
    }

    [Fact]
    public async Task StrictValidatorDeserialization_AcceptsNewMarkerWithSchemaVersionAndPages()
    {
        CreateChapter();
        WriteMarker(ValidV2SinglePageMarker);

        using ZipArchive archive = ZipFile.OpenRead(_chapterPath);
        using Stream stream = archive.GetEntry("upscaler.json")!.Open();
        UpscalerProfileJsonDto? dto = JsonSerializer.Deserialize<UpscalerProfileJsonDto>(
            stream,
            new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
            }
        );

        Assert.NotNull(dto);
        Assert.Equal("V2", dto!.Name);
        Assert.Equal(UpscalerMethod.MangaJaNai, dto.UpscalerMethod);
        Assert.Equal(2, dto.ScalingFactor);
        Assert.Equal(CompressionFormat.Png, dto.CompressionFormat);
        Assert.Equal(90, dto.Quality);
    }

    // ---------- helpers ----------

    private static readonly byte[] LegacyMarkerUtf8 = System.Text.Encoding.UTF8.GetBytes(
        LegacyMarker
    );

    private UpscalerJsonHandlingService CreateService(
        double threshold = 12.0,
        IUpscaleModelFileLookup? lookup = null
    ) =>
        new(
            NullLogger<UpscalerJsonHandlingService>.Instance,
            _fileSystem,
            Options.Create(new UpscalerConfig { GrayscaleDetectionThreshold = threshold }),
            lookup
        );

    private static PageUpscaleMetadata CompletePage(int index) =>
        new()
        {
            PageIndex = index,
            Model = UpscaleModel.MangaJaNai2x1200pV1Esrgan70k,
            ModelFileName = "2x_MangaJaNai_1200p_V1_ESRGAN_70k.onnx",
            UpscalerVersion = "1.0",
            ExecutionSide = UpscaleExecutionSide.Server,
            UpscaledAtUtc = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc),
            OriginalWidth = 100,
            OriginalHeight = 140,
            PreprocessedWidth = 100,
            PreprocessedHeight = 140,
            UpscaledWidth = 200,
            UpscaledHeight = 280,
            ScaleFactor = ScaleFactor.TwoX,
            IsGrayscale = false,
            OutputEntryName = "page001.jpg",
            CompressionFormat = CompressionFormat.Png,
            Quality = 90,
        };

    private static Dictionary<string, JsonElement> ExtensionData(string name, string value)
    {
        using JsonDocument doc = JsonDocument.Parse($"\"{value}\"");
        return new Dictionary<string, JsonElement>(StringComparer.Ordinal)
        {
            [name] = doc.RootElement.Clone(),
        };
    }

    private void CreateChapter(params (string Name, byte[] Data)[] extraEntries) =>
        CreateChapterWithImages(null, ["page001.jpg"], extraEntries);

    private void CreateChapterWithImages(string? markerJson, params string[] imageEntries) =>
        CreateChapterWithImages(markerJson, imageEntries, []);

    private void CreateChapterWithImages(
        string? markerJson,
        string[] imageEntries,
        (string Name, byte[] Data)[] extraEntries
    )
    {
        if (File.Exists(_chapterPath))
        {
            File.Delete(_chapterPath);
        }

        using ZipArchive archive = ZipFile.Open(_chapterPath, ZipArchiveMode.Create);
        foreach (string imageEntry in imageEntries)
        {
            using Stream page = archive.CreateEntry(imageEntry).Open();
            page.Write([0xFF, 0xD8, 0xFF, 0xE0]);
        }

        foreach ((string name, byte[] data) in extraEntries)
        {
            using Stream stream = archive.CreateEntry(name).Open();
            stream.Write(data);
        }

        if (!string.IsNullOrEmpty(markerJson))
        {
            using Stream marker = archive.CreateEntry("upscaler.json").Open();
            using var writer = new StreamWriter(marker);
            writer.Write(markerJson);
        }
    }

    private void WriteMarker(string json)
    {
        if (File.Exists(_chapterPath))
        {
            File.Delete(_chapterPath);
        }

        using ZipArchive archive = ZipFile.Open(_chapterPath, ZipArchiveMode.Create);
        using (Stream page = archive.CreateEntry("page001.jpg").Open())
        {
            page.Write([0xFF, 0xD8, 0xFF, 0xE0]);
        }

        using (Stream marker = archive.CreateEntry("upscaler.json").Open())
        using (var writer = new StreamWriter(marker))
        {
            writer.Write(json);
        }
    }

    private async Task<string> ReadMarkerTextAsync()
    {
        using ZipArchive archive = ZipFile.OpenRead(_chapterPath);
        using Stream stream = archive.GetEntry("upscaler.json")!.Open();
        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync(TestContext.Current.CancellationToken);
    }

    private byte[] ReadMarkerBytes()
    {
        using ZipArchive archive = ZipFile.OpenRead(_chapterPath);
        using Stream stream = archive.GetEntry("upscaler.json")!.Open();
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    private static UpscalerProfile CreateProfile(
        string name,
        ScaleFactor scaleFactor = ScaleFactor.TwoX,
        CompressionFormat compressionFormat = CompressionFormat.Png,
        int quality = 90
    ) =>
        new()
        {
            Name = name,
            UpscalerMethod = UpscalerMethod.MangaJaNai,
            ScalingFactor = scaleFactor,
            CompressionFormat = compressionFormat,
            Quality = quality,
        };

    private sealed class TestModelFileLookup : IUpscaleModelFileLookup
    {
        public Dictionary<string, int> Ids { get; } = new(StringComparer.Ordinal);

        public Task<IReadOnlyDictionary<string, int>> ResolveAsync(
            IReadOnlyCollection<string> customFileNames,
            CancellationToken cancellationToken = default
        ) =>
            Task.FromResult<IReadOnlyDictionary<string, int>>(
                Ids.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal)
            );
    }
}
