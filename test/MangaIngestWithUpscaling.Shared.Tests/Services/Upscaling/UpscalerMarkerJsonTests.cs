using System.IO.Compression;
using System.Text.Json;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using MangaIngestWithUpscaling.Shared.Tests.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;

namespace MangaIngestWithUpscaling.Shared.Tests.Services.Upscaling;

/// <summary>
///     The <c>upscaler.json</c> marker contract: tolerant reads (unknown tokens normalize, malformed
///     page entries are dropped, unknown root/page fields survive), the strict root rules, and the
///     read/merge/write behaviour of every write overload.
/// </summary>
public class UpscalerMarkerJsonTests : IDisposable
{
    private readonly string _chapterDir;
    private readonly string _chapterPath;
    private readonly RecordingFileSystem _fileSystem = new();
    private readonly UpscalerJsonHandlingService _service;

    private const string LegacyMarker =
        """{"name":"Legacy","upscalerMethod":0,"scalingFactor":2,"compressionFormat":1,"quality":90}""";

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

    // ---------- reads ----------

    [Fact]
    [Trait("Category", "Unit")]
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
        Assert.Null(result.Document.SchemaVersion);
        Assert.Equal("Legacy", result.Document.Name);
        Assert.Equal(UpscalerMethod.MangaJaNai, result.Document.UpscalerMethod);
        Assert.Equal(2, result.Document.ScalingFactor);
        Assert.Equal(CompressionFormat.Png, result.Document.CompressionFormat);
        Assert.Equal(90, result.Document.Quality);
    }

    private const string FullMarker =
        """{"name":"Full","upscalerMethod":0,"scalingFactor":3,"compressionFormat":1,"quality":80,"schemaVersion":2,"pages":[{"pageIndex":0,"outputEntryName":"0001.png","futureField":{"kept":true}}]}""";

    [Theory]
    [InlineData(LegacyMarker)]
    [InlineData(FullMarker)]
    // A blank name fails the strict root rules: both readers must report Unreadable the same way.
    [InlineData(
        """{"name":"","upscalerMethod":0,"scalingFactor":2,"compressionFormat":1,"quality":90}"""
    )]
    // A present-but-null pages is an error like any other non-array: only absence means legacy.
    [InlineData(
        """{"name":"X","upscalerMethod":0,"scalingFactor":2,"compressionFormat":1,"quality":90,"pages":null}"""
    )]
    [Trait("Category", "Unit")]
    public async Task ReadUpscalerMarker_SynchronousTwin_MatchesTheAsyncReader(string markerJson)
    {
        // The synchronous reader serves staging callers that run on a captured
        // SynchronizationContext and must not block on the async one; it shares the async
        // reader's validation, so its outcome must match on every documented branch.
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

        Assert.NotNull(syncResult.Document);
        Assert.Equal(asyncResult.Document.Name, syncResult.Document.Name);
        Assert.Equal(asyncResult.Document.ScalingFactor, syncResult.Document.ScalingFactor);
        Assert.Equal(asyncResult.Document.SchemaVersion, syncResult.Document.SchemaVersion);
        Assert.Equal(asyncResult.Document.Pages?.Count, syncResult.Document.Pages?.Count);
        if (asyncResult.Document.Pages is not null && syncResult.Document.Pages is not null)
        {
            for (int i = 0; i < asyncResult.Document.Pages.Count; i++)
            {
                Assert.Equal(
                    asyncResult.Document.Pages[i].OutputEntryName,
                    syncResult.Document.Pages[i].OutputEntryName
                );
                Assert.Equal(
                    asyncResult.Document.Pages[i].ExtensionData?["futureField"].ToString(),
                    syncResult.Document.Pages[i].ExtensionData?["futureField"].ToString()
                );
            }
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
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
    [Trait("Category", "Unit")]
    public async Task ReadUpscalerMarkerAsync_StringEnumSpellings_AreAccepted(string marker)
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

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ReadUpscalerMarkerAsync_FutureSchemaVersionAndUnknownEnums_NormalizeWithoutThrowing()
    {
        CreateChapter();
        WriteMarker(
            """
            {
              "name": "Future",
              "upscalerMethod": 0,
              "scalingFactor": 2,
              "compressionFormat": 1,
              "quality": 90,
              "schemaVersion": 3,
              "pages": [
                { "pageIndex": 0, "model": 9999, "executionSide": 77, "scaleFactor": 42 }
              ]
            }
            """
        );

        UpscalerMarkerReadResult result = await _service.ReadUpscalerMarkerAsync(
            _chapterPath,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(UpscalerMarkerReadStatus.Found, result.Status);
        Assert.Equal(3, result.Document!.SchemaVersion);
        PageUpscaleJsonDto page = Assert.Single(result.Document.Pages!);
        Assert.Equal(UpscaleModel.Unknown, page.Model);
        Assert.Equal(UpscaleExecutionSide.Unknown, page.ExecutionSide);
        Assert.Equal(ScaleFactor.Unknown, page.ScaleFactor);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ReadUpscalerMarkerAsync_UnknownStringTokens_NormalizeToUnknown()
    {
        CreateChapter();
        WriteMarker(
            """
            {
              "name": "P",
              "upscalerMethod": 0,
              "scalingFactor": 2,
              "compressionFormat": 1,
              "quality": 90,
              "pages": [
                { "pageIndex": 0, "model": "totally-unknown-model", "executionSide": "somewhere", "scaleFactor": "9x" }
              ]
            }
            """
        );

        UpscalerMarkerReadResult result = await _service.ReadUpscalerMarkerAsync(
            _chapterPath,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(UpscalerMarkerReadStatus.Found, result.Status);
        PageUpscaleJsonDto page = Assert.Single(result.Document!.Pages!);
        Assert.Equal(UpscaleModel.Unknown, page.Model);
        Assert.Equal(UpscaleExecutionSide.Unknown, page.ExecutionSide);
        Assert.Equal(ScaleFactor.Unknown, page.ScaleFactor);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ReadUpscalerMarkerAsync_PageIdentityAndEncoding_AreTolerantOnRead()
    {
        CreateChapter();
        WriteMarker(
            """
            {
              "name": "P",
              "upscalerMethod": 0,
              "scalingFactor": 2,
              "compressionFormat": 1,
              "quality": 90,
              "pages": [
                { "pageIndex": 0, "sourceEntryName": "", "outputEntryName": "   ", "compressionFormat": "totally-unknown" },
                { "pageIndex": 1, "compressionFormat": 99 },
                { "pageIndex": 2, "compressionFormat": 2.5 },
                { "pageIndex": 3, "sourceEntryName": ".\\pages\\001.jpg", "outputEntryName": "/pages/001.avif", "compressionFormat": "avif", "quality": 90 },
                { "pageIndex": 4, "compressionFormat": "2" },
                { "pageIndex": 5, "compressionFormat": "WebP" }
              ]
            }
            """
        );

        UpscalerMarkerReadResult result = await _service.ReadUpscalerMarkerAsync(
            _chapterPath,
            TestContext.Current.CancellationToken
        );

        // An unparseable page entry never fails the marker: every bad field degrades to null.
        Assert.Equal(UpscalerMarkerReadStatus.Found, result.Status);

        // The consumer's view: the mapping normalizes entry names to the archive form (empty or
        // whitespace-only becomes null) on top of the converter's tolerant format resolution.
        IReadOnlyList<PageUpscaleMetadata> pages = PageUpscaleMetadataJsonMapping.FromJsonList(
            result.Document!.Pages!
        );
        Assert.Equal(6, pages.Count);

        // Empty/whitespace entry names normalize to null.
        Assert.Null(pages[0].SourceEntryName);
        Assert.Null(pages[0].OutputEntryName);
        // Unknown tokens, out-of-range numbers and non-integral numbers all read as null.
        Assert.Null(pages[0].CompressionFormat);
        Assert.Null(pages[1].CompressionFormat);
        Assert.Null(pages[2].CompressionFormat);

        // Entry names normalize to the archive form; the display spelling "avif" resolves.
        Assert.Equal("pages/001.jpg", pages[3].SourceEntryName);
        Assert.Equal("pages/001.avif", pages[3].OutputEntryName);
        Assert.Equal(CompressionFormat.Avif, pages[3].CompressionFormat);
        Assert.Equal(90, pages[3].Quality);

        // Numeric strings and case-insensitive display spellings resolve too.
        Assert.Equal(CompressionFormat.Webp, pages[4].CompressionFormat);
        Assert.Equal(CompressionFormat.Webp, pages[5].CompressionFormat);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ReadUpscalerMarkerAsync_MalformedAndDuplicatePageEntries_AreDroppedKeepingFirst()
    {
        CreateChapter();
        WriteMarker(
            """
            {
              "name": "P",
              "upscalerMethod": 0,
              "scalingFactor": 2,
              "compressionFormat": 1,
              "quality": 90,
              "pages": [
                { "pageIndex": 0, "modelFileName": "first.onnx" },
                42,
                { "model": 1 },
                { "pageIndex": -1 },
                { "pageIndex": "abc" },
                { "pageIndex": 1.5 },
                { "pageIndex": 0, "modelFileName": "second.onnx" },
                { "pageIndex": 2, "modelFileName": "third.onnx" }
              ]
            }
            """
        );

        UpscalerMarkerReadResult result = await _service.ReadUpscalerMarkerAsync(
            _chapterPath,
            TestContext.Current.CancellationToken
        );

        // The marker stays readable: only the two valid, distinct pages survive, sorted.
        Assert.Equal(UpscalerMarkerReadStatus.Found, result.Status);
        List<PageUpscaleJsonDto> pages = result.Document!.Pages!;
        Assert.Equal(2, pages.Count);
        Assert.Equal(0, pages[0].PageIndex);
        Assert.Equal("first.onnx", pages[0].ModelFileName);
        Assert.Equal(2, pages[1].PageIndex);
        Assert.Equal("third.onnx", pages[1].ModelFileName);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ReadUpscalerMarkerAsync_MalformedEntryDoesNotClaimItsPageIndex()
    {
        CreateChapter();
        WriteMarker(
            """
            {
              "name": "P",
              "upscalerMethod": 0,
              "scalingFactor": 2,
              "compressionFormat": 1,
              "quality": 90,
              "pages": [
                { "pageIndex": 0, "modelFileName": { "not": "a string" } },
                { "pageIndex": 0, "modelFileName": "valid.onnx" }
              ]
            }
            """
        );

        UpscalerMarkerReadResult result = await _service.ReadUpscalerMarkerAsync(
            _chapterPath,
            TestContext.Current.CancellationToken
        );

        // The malformed entry is dropped, but a dropped entry never parsed successfully, so it
        // must not claim its pageIndex: the later valid entry carrying the same index survives
        // ("a repeated pageIndex keeps its first VALID occurrence").
        Assert.Equal(UpscalerMarkerReadStatus.Found, result.Status);
        PageUpscaleJsonDto page = Assert.Single(result.Document!.Pages!);
        Assert.Equal(0, page.PageIndex);
        Assert.Equal("valid.onnx", page.ModelFileName);
    }

    [Theory]
    [InlineData(
        """{"name":"P","upscalerMethod":0,"scalingFactor":2,"compressionFormat":1,"quality":90,"pages":{}}"""
    )]
    [InlineData(
        """{"name":"P","upscalerMethod":0,"scalingFactor":2,"compressionFormat":1,"quality":90,"pages":"x"}"""
    )]
    [InlineData(
        """{"name":"P","upscalerMethod":0,"scalingFactor":2,"compressionFormat":1,"quality":90,"pages":null}"""
    )] // present-but-null is an error like any other non-array; only an ABSENT property is legacy
    [Trait("Category", "Unit")]
    public async Task ReadUpscalerMarkerAsync_PagesNotAnArray_IsUnreadable(string marker)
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
    [InlineData("{")] // malformed JSON
    [InlineData("[]")] // root is not an object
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
    [InlineData("""{"name":"P","upscalerMethod":0,"scalingFactor":2,"quality":90}""")] // no compression format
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
    [Trait("Category", "Unit")]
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
    [Trait("Category", "Unit")]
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
    [Trait("Category", "Unit")]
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
    [Trait("Category", "Unit")]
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
    [Trait("Category", "Unit")]
    public async Task ReadUpscalerMarkerAsync_UnknownRootAndPageFields_SurviveReadAndSerializeRoundTrip()
    {
        CreateChapter();
        WriteMarker(
            """
            {
              "name": "P",
              "upscalerMethod": 0,
              "scalingFactor": 2,
              "compressionFormat": 1,
              "quality": 90,
              "futureRootField": { "nested": [1, 2, 3] },
              "pages": [
                { "pageIndex": 0, "futurePageField": "keep-me", "model": 1 }
              ]
            }
            """
        );

        UpscalerMarkerReadResult result = await _service.ReadUpscalerMarkerAsync(
            _chapterPath,
            TestContext.Current.CancellationToken
        );
        Assert.Equal(UpscalerMarkerReadStatus.Found, result.Status);
        Assert.NotNull(result.Document!.ExtensionData);
        Assert.True(result.Document.ExtensionData!.ContainsKey("futureRootField"));

        PageUpscaleJsonDto page = Assert.Single(result.Document.Pages!);
        Assert.NotNull(page.ExtensionData);
        Assert.True(page.ExtensionData!.ContainsKey("futurePageField"));

        // Serializing the read document back must re-emit both unknown fields.
        string reserialized = JsonSerializer.Serialize(
            result.Document,
            UpscalerJsonContext.Default.UpscalerJsonDocumentDto
        );
        using JsonDocument reparsed = JsonDocument.Parse(reserialized);
        Assert.True(
            reparsed.RootElement.TryGetProperty("futureRootField", out JsonElement futureRoot)
        );
        Assert.Equal(3, futureRoot.GetProperty("nested").GetArrayLength());
        using (JsonDocument pagesDocument = JsonDocument.Parse(reserialized))
        {
            JsonElement reserializedPage = pagesDocument.RootElement.GetProperty("pages")[0];
            Assert.Equal("keep-me", reserializedPage.GetProperty("futurePageField").GetString());
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ReadUpscalerJsonAsync_NewMarker_StillReadsTheLegacyProfile()
    {
        CreateChapter();
        WriteMarker(
            """
            {
              "name": "P",
              "upscalerMethod": 0,
              "scalingFactor": 2,
              "compressionFormat": 1,
              "quality": 90,
              "schemaVersion": 2,
              "pages": [{ "pageIndex": 0 }]
            }
            """
        );

        UpscalerProfileJsonDto? profile = await _service.ReadUpscalerJsonAsync(
            _chapterPath,
            TestContext.Current.CancellationToken
        );

        Assert.NotNull(profile);
        Assert.Equal("P", profile!.Name);
        Assert.Equal(2, profile.ScalingFactor);
    }

    // ---------- writes ----------

    [Fact]
    [Trait("Category", "Unit")]
    public async Task WriteUpscalerJsonToChapterAsync_FullWrite_SchemaVersionSortedPagesAndCamelCaseShape()
    {
        CreateChapter();
        var profile = CreateProfile("Full");
        var pages = new List<PageUpscaleMetadata>
        {
            new()
            {
                PageIndex = 1,
                Model = UpscaleModel.MangaJaNai2x1200pV1Esrgan70k,
                ModelFileName = "2x_MangaJaNai_1200p_V1_ESRGAN_70k.onnx",
                UpscalerVersion = "1.2.3",
                ExecutionSide = UpscaleExecutionSide.Worker,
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
                MaxDimensionApplied = false,
                SmartDownscaleFactor = null,
                IsGrayscale = false,
                SourceEntryName = "pages/001.jpg",
                OutputEntryName = "pages/001.avif",
                // Avif is the defined value 0: it must serialize as the number 0, never as null.
                CompressionFormat = CompressionFormat.Avif,
                Quality = 90,
            },
            new() { PageIndex = 0 },
        };

        await _service.WriteUpscalerJsonToChapterAsync(
            _chapterPath,
            profile,
            pages,
            TestContext.Current.CancellationToken
        );

        string text = await ReadMarkerTextAsync();
        using JsonDocument document = JsonDocument.Parse(text);
        JsonElement root = document.RootElement;

        Assert.Equal(2, root.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("Full", root.GetProperty("name").GetString());
        Assert.Equal(JsonValueKind.Number, root.GetProperty("upscalerMethod").ValueKind);
        Assert.Equal(0, root.GetProperty("upscalerMethod").GetInt32());
        Assert.Equal(2, root.GetProperty("scalingFactor").GetInt32());
        Assert.Equal(JsonValueKind.Number, root.GetProperty("compressionFormat").ValueKind);
        Assert.Equal(1, root.GetProperty("compressionFormat").GetInt32());
        Assert.Equal(90, root.GetProperty("quality").GetInt32());

        // Unsorted input comes out sorted, and the sparse page still carries every camelCase key
        // with numeric enums and explicit nulls.
        JsonElement pagesElement = root.GetProperty("pages");
        Assert.Equal(JsonValueKind.Array, pagesElement.ValueKind);
        Assert.Equal(2, pagesElement.GetArrayLength());

        JsonElement first = pagesElement[0];
        Assert.Equal(0, first.GetProperty("pageIndex").GetInt32());
        foreach (
            string key in new[]
            {
                "pageIndex",
                "model",
                "modelFileName",
                "upscalerVersion",
                "executionSide",
                "upscaledAt",
                "originalWidth",
                "originalHeight",
                "preprocessedWidth",
                "preprocessedHeight",
                "upscaledWidth",
                "upscaledHeight",
                "scaleFactor",
                "maxDimension",
                "maxDimensionSelected",
                "maxDimensionApplied",
                "smartDownscaleFactor",
                "isGrayscale",
                "sourceEntryName",
                "outputEntryName",
                "compressionFormat",
                "quality",
            }
        )
        {
            Assert.True(first.TryGetProperty(key, out _), $"page entry is missing '{key}'");
        }
        Assert.Equal(JsonValueKind.Number, first.GetProperty("model").ValueKind);
        Assert.Equal((int)UpscaleModel.Unknown, first.GetProperty("model").GetInt32());
        Assert.Equal(JsonValueKind.Null, first.GetProperty("modelFileName").ValueKind);
        Assert.Equal(JsonValueKind.Null, first.GetProperty("upscaledAt").ValueKind);
        Assert.Equal(JsonValueKind.Null, first.GetProperty("smartDownscaleFactor").ValueKind);
        // The sparse page recorded none of the new fields: they serialize as explicit nulls.
        Assert.Equal(JsonValueKind.Null, first.GetProperty("sourceEntryName").ValueKind);
        Assert.Equal(JsonValueKind.Null, first.GetProperty("outputEntryName").ValueKind);
        Assert.Equal(JsonValueKind.Null, first.GetProperty("compressionFormat").ValueKind);
        Assert.Equal(JsonValueKind.Null, first.GetProperty("quality").ValueKind);

        JsonElement second = pagesElement[1];
        Assert.Equal(1, second.GetProperty("pageIndex").GetInt32());
        Assert.Equal(
            (int)UpscaleModel.MangaJaNai2x1200pV1Esrgan70k,
            second.GetProperty("model").GetInt32()
        );
        Assert.Equal(
            "2x_MangaJaNai_1200p_V1_ESRGAN_70k.onnx",
            second.GetProperty("modelFileName").GetString()
        );
        Assert.Equal(
            (int)UpscaleExecutionSide.Worker,
            second.GetProperty("executionSide").GetInt32()
        );
        Assert.Equal("2026-01-02T03:04:05Z", second.GetProperty("upscaledAt").GetString());
        Assert.Equal(1000, second.GetProperty("originalWidth").GetInt32());
        Assert.Equal(2800, second.GetProperty("upscaledHeight").GetInt32());
        Assert.Equal((int)ScaleFactor.TwoX, second.GetProperty("scaleFactor").GetInt32());
        Assert.True(second.GetProperty("maxDimensionSelected").GetBoolean());
        Assert.False(second.GetProperty("maxDimensionApplied").GetBoolean());
        Assert.False(second.GetProperty("isGrayscale").GetBoolean());
        Assert.Equal("pages/001.jpg", second.GetProperty("sourceEntryName").GetString());
        Assert.Equal("pages/001.avif", second.GetProperty("outputEntryName").GetString());
        // Avif's defined 0 serializes as the number 0 — distinct from the sparse page's null.
        Assert.Equal(JsonValueKind.Number, second.GetProperty("compressionFormat").ValueKind);
        Assert.Equal(
            (int)CompressionFormat.Avif,
            second.GetProperty("compressionFormat").GetInt32()
        );
        Assert.Equal(90, second.GetProperty("quality").GetInt32());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task WriteUpscalerJsonToChapterAsync_FullWriteWithNoPages_EmitsEmptyArray()
    {
        CreateChapter();

        await _service.WriteUpscalerJsonToChapterAsync(
            _chapterPath,
            CreateProfile("Empty"),
            [],
            TestContext.Current.CancellationToken
        );

        using JsonDocument document = JsonDocument.Parse(await ReadMarkerTextAsync());
        JsonElement pages = document.RootElement.GetProperty("pages");
        Assert.Equal(JsonValueKind.Array, pages.ValueKind);
        Assert.Equal(0, pages.GetArrayLength());
        Assert.Equal(2, document.RootElement.GetProperty("schemaVersion").GetInt32());
    }

    [Fact]
    [Trait("Category", "Unit")]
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
        Assert.Equal(
            JsonValueKind.Number,
            document.RootElement.GetProperty("upscalerMethod").ValueKind
        );
        Assert.Equal(
            JsonValueKind.Number,
            document.RootElement.GetProperty("compressionFormat").ValueKind
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task WriteUpscalerJsonToChapterAsync_ProfileOnlyOnExistingNewMarker_PreservesPagesSchemaVersionAndUnknowns()
    {
        CreateChapter();
        WriteMarker(
            """
            {
              "name": "Old",
              "upscalerMethod": 0,
              "scalingFactor": 1,
              "compressionFormat": 0,
              "quality": 50,
              "schemaVersion": 2,
              "futureRootField": "root-keep",
              "pages": [
                { "pageIndex": 0, "model": 3, "futurePageField": "page-keep" }
              ]
            }
            """
        );

        await _service.WriteUpscalerJsonToChapterAsync(
            _chapterPath,
            CreateProfile("New", ScaleFactor.TwoX, CompressionFormat.Png, 90),
            TestContext.Current.CancellationToken
        );

        using JsonDocument document = JsonDocument.Parse(await ReadMarkerTextAsync());
        JsonElement root = document.RootElement;

        // Only the five root profile fields changed.
        Assert.Equal("New", root.GetProperty("name").GetString());
        Assert.Equal(2, root.GetProperty("scalingFactor").GetInt32());
        Assert.Equal(1, root.GetProperty("compressionFormat").GetInt32());
        Assert.Equal(90, root.GetProperty("quality").GetInt32());

        // Everything else survived.
        Assert.Equal(2, root.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("root-keep", root.GetProperty("futureRootField").GetString());
        JsonElement page = Assert.Single(root.GetProperty("pages").EnumerateArray());
        Assert.Equal(0, page.GetProperty("pageIndex").GetInt32());
        Assert.Equal(3, page.GetProperty("model").GetInt32());
        Assert.Equal("page-keep", page.GetProperty("futurePageField").GetString());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task WriteUpscalerJsonToChapterAsync_ProfileOnlyOnLegacyMarker_DoesNotAddSchemaVersionOrPages()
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
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task WriteUpscalerJsonToChapterAsync_FullWriteOnExistingMarker_ReplacesPagesAndKeepsRootUnknowns()
    {
        CreateChapter();
        WriteMarker(
            """
            {
              "name": "Old",
              "upscalerMethod": 0,
              "scalingFactor": 1,
              "compressionFormat": 0,
              "quality": 50,
              "schemaVersion": 3,
              "futureRootField": "root-keep",
              "pages": [
                { "pageIndex": 0, "futurePageField": "page-dropped" }
              ]
            }
            """
        );

        await _service.WriteUpscalerJsonToChapterAsync(
            _chapterPath,
            CreateProfile("Full"),
            [
                new PageUpscaleMetadata
                {
                    PageIndex = 0,
                    Model = UpscaleModel.IllustrationJaNai4xV1Esrgan135k,
                },
            ],
            TestContext.Current.CancellationToken
        );

        using JsonDocument document = JsonDocument.Parse(await ReadMarkerTextAsync());
        JsonElement root = document.RootElement;

        Assert.Equal(2, root.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("Full", root.GetProperty("name").GetString());
        Assert.Equal("root-keep", root.GetProperty("futureRootField").GetString());

        // The old page list is replaced wholesale.
        JsonElement page = Assert.Single(root.GetProperty("pages").EnumerateArray());
        Assert.Equal(0, page.GetProperty("pageIndex").GetInt32());
        Assert.Equal(
            (int)UpscaleModel.IllustrationJaNai4xV1Esrgan135k,
            page.GetProperty("model").GetInt32()
        );
        Assert.False(page.TryGetProperty("futurePageField", out _));
    }

    [Fact]
    [Trait("Category", "Unit")]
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
    [Trait("Category", "Unit")]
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
    [Trait("Category", "Unit")]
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
            [new PageUpscaleMetadata { PageIndex = 0 }],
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

    // ---------- mapping helper ----------

    [Fact]
    [Trait("Category", "Unit")]
    public void ToJsonList_SortsDedupesAndNormalizes()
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
        // The first occurrence of the duplicate index wins.
        Assert.Equal("2x_MangaJaNai_1200p_V1_ESRGAN_70k.onnx", json[1].ModelFileName);
        Assert.Equal(UpscaleModel.Unknown, json[1].Model);
        Assert.Equal(ScaleFactor.Unknown, json[1].ScaleFactor);
        Assert.Equal(UpscaleExecutionSide.Unknown, json[1].ExecutionSide);
        Assert.NotNull(json[1].UpscaledAtUtc);
        Assert.Equal(DateTimeKind.Utc, json[1].UpscaledAtUtc!.Value.Kind);
        Assert.Equal(
            new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Local).ToUniversalTime(),
            json[1].UpscaledAtUtc!.Value
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void FromJson_RoundTripsAMetadataRecord()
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

        Assert.Equal(metadata.PageIndex, roundTripped.PageIndex);
        Assert.Equal(metadata.Model, roundTripped.Model);
        Assert.Equal(metadata.ModelFileName, roundTripped.ModelFileName);
        Assert.Equal(metadata.UpscalerVersion, roundTripped.UpscalerVersion);
        Assert.Equal(metadata.ExecutionSide, roundTripped.ExecutionSide);
        Assert.Equal(metadata.UpscaledAtUtc, roundTripped.UpscaledAtUtc);
        Assert.Equal(metadata.OriginalWidth, roundTripped.OriginalWidth);
        Assert.Equal(metadata.OriginalHeight, roundTripped.OriginalHeight);
        Assert.Equal(metadata.PreprocessedWidth, roundTripped.PreprocessedWidth);
        Assert.Equal(metadata.PreprocessedHeight, roundTripped.PreprocessedHeight);
        Assert.Equal(metadata.UpscaledWidth, roundTripped.UpscaledWidth);
        Assert.Equal(metadata.UpscaledHeight, roundTripped.UpscaledHeight);
        Assert.Equal(metadata.ScaleFactor, roundTripped.ScaleFactor);
        Assert.Equal(metadata.MaxDimension, roundTripped.MaxDimension);
        Assert.Equal(metadata.MaxDimensionSelected, roundTripped.MaxDimensionSelected);
        Assert.Equal(metadata.MaxDimensionApplied, roundTripped.MaxDimensionApplied);
        Assert.Equal(metadata.SmartDownscaleFactor, roundTripped.SmartDownscaleFactor);
        Assert.Equal(metadata.IsGrayscale, roundTripped.IsGrayscale);
        Assert.Equal(metadata.SourceEntryName, roundTripped.SourceEntryName);
        Assert.Equal(metadata.OutputEntryName, roundTripped.OutputEntryName);
        // Avif's defined 0 survives the round trip as Avif, not as null.
        Assert.Equal(CompressionFormat.Avif, roundTripped.CompressionFormat);
        Assert.Equal(metadata.Quality, roundTripped.Quality);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Mapping_RoundTripsUnknownPageFields_ThroughTheRecordCarrier()
    {
        // Unknown per-page fields ride in the record's extension-data carrier, so a marker
        // round-trip through the shared record (spool journal, merged marker, repair work
        // archive) never drops them. The carrier elements anchor to the source document while it
        // lives; the mapping must deep-copy them so the record outlives that document.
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

        // Read after the source document is disposed: the values survive because both mapping
        // directions deep-copied the carrier instead of holding live elements.
        Assert.NotNull(roundTripped.ExtensionData);
        Assert.Equal(2, roundTripped.ExtensionData!.Count);
        Assert.Equal(JsonValueKind.Object, roundTripped.ExtensionData["futureField"].ValueKind);
        Assert.True(roundTripped.ExtensionData["futureField"].GetProperty("kept").GetBoolean());
        Assert.Equal("x", roundTripped.ExtensionData["label"].GetString());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task StrictValidatorDeserialization_AcceptsNewMarkerWithSchemaVersionAndPages()
    {
        // UpscaledChapterFileHelper.TryReadUpscalerProfileMarker (owned by another slice) reads the
        // marker through UpscalerProfileJsonDto with a JsonStringEnumConverter; a new-format marker
        // must keep passing those strict rules. Replicate exactly that deserialization here.
        CreateChapter();
        WriteMarker(
            """
            {
              "name": "Strict",
              "upscalerMethod": 0,
              "scalingFactor": 2,
              "compressionFormat": 1,
              "quality": 90,
              "schemaVersion": 2,
              "pages": [
                { "pageIndex": 0, "model": 1, "unknownPageField": 1 }
              ]
            }
            """
        );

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
        Assert.Equal("Strict", dto!.Name);
        Assert.Equal(UpscalerMethod.MangaJaNai, dto.UpscalerMethod);
        Assert.Equal(2, dto.ScalingFactor);
        Assert.Equal(CompressionFormat.Png, dto.CompressionFormat);
        Assert.Equal(90, dto.Quality);
    }

    // ---------- helpers ----------

    private static readonly byte[] LegacyMarkerUtf8 = System.Text.Encoding.UTF8.GetBytes(
        LegacyMarker
    );

    private void CreateChapter(params (string Name, byte[] Data)[] extraEntries)
    {
        using ZipArchive archive = ZipFile.Open(_chapterPath, ZipArchiveMode.Create);
        using (Stream page = archive.CreateEntry("page001.jpg").Open())
        {
            page.Write([0xFF, 0xD8, 0xFF, 0xE0]);
        }

        foreach ((string name, byte[] data) in extraEntries)
        {
            using Stream stream = archive.CreateEntry(name).Open();
            stream.Write(data);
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
}
