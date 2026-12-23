using System.IO.Compression;
using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.ImageProcessing;
using MangaIngestWithUpscaling.Shared.Services.Inference;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace MangaIngestWithUpscaling.Shared.Tests.Services.Upscaling;

/// <summary>
/// Preprocessing metadata flows from the preprocessed input through MangaJaNaiUpscaler into the
/// engine's spool context, and is reused for the scaled timeout instead of a second full decode.
/// </summary>
public class MangaJaNaiUpscalerMetadataTests : IDisposable
{
    private readonly string _tempDir;
    private readonly IMangaJaNaiWorkerClient _workerClient;
    private readonly IImageResizeService _imageResize;
    private readonly MangaJaNaiUpscaler _upscaler;
    private readonly List<UpscaleJobRequest> _requests = [];
    private readonly List<TimeSpan?> _timeouts = [];

    public MangaJaNaiUpscalerMetadataTests()
    {
        _tempDir = Directory.CreateTempSubdirectory("upscaler_metadata").FullName;
        _workerClient = Substitute.For<IMangaJaNaiWorkerClient>();
        _workerClient
            .RunJobAsync(
                Arg.Any<UpscaleJobRequest>(),
                Arg.Any<IProgress<UpscaleProgress>?>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<TimeSpan?>()
            )
            .Returns(call =>
            {
                _requests.Add(call.ArgAt<UpscaleJobRequest>(0));
                _timeouts.Add(call.ArgAt<TimeSpan?>(3));
                return Task.FromResult(new UpscaleJobResult("id", "success", [], 1.0));
            });

        _imageResize = Substitute.For<IImageResizeService>();
        var config = new UpscalerConfig
        {
            ModelsDirectory = Path.Combine(_tempDir, "models"),
            UseCPU = true,
            MaxDimensionBeforeUpscaling = 1000,
            EnableSmartDownscale = false,
            ImageFormatConversionRules = [],
            UpscaleTimeout = TimeSpan.FromMinutes(1),
        };
        _upscaler = new MangaJaNaiUpscaler(
            _workerClient,
            Substitute.For<IOnnxSessionFactory>(),
            NullLogger<MangaJaNaiUpscaler>.Instance,
            Options.Create(config),
            Substitute.For<IFileSystem>(),
            Substitute.For<IMetadataHandlingService>(),
            Substitute.For<IUpscalerJsonHandlingService>(),
            _imageResize,
            Substitute.For<IStringLocalizer<MangaJaNaiUpscaler>>()
        );
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task UpscalePreprocessedAsync_WithMetadata_AttachesToSpoolContextAndSkipsTimeoutScan()
    {
        string cbz = CreateZip("preprocessed.cbz", "1.png");
        var metadata = new Dictionary<string, PreprocessedPageMetadata>(StringComparer.Ordinal)
        {
            ["1.png"] = new("1.png", 1000, 2000, true, HasConfidence: true),
        };
        using var preprocessed = new FakePrivatePreprocessedInput(cbz, metadata);
        string outputPath = Path.Combine(_tempDir, "out.cbz");
        var profile = new UpscalerProfile
        {
            Name = "Test",
            ScalingFactor = ScaleFactor.TwoX,
            CompressionFormat = CompressionFormat.Webp,
            Quality = 80,
        };

        await _upscaler.UpscalePreprocessedAsync(
            preprocessed,
            outputPath,
            profile,
            null,
            spoolContext: null,
            TestContext.Current.CancellationToken
        );

        UpscaleJobRequest request = Assert.Single(_requests);
        Assert.NotNull(request.SpoolContext);
        PreprocessedPageMetadata attached = Assert.Single(
            request.SpoolContext!.PageMetadata!.Values
        );
        Assert.Equal("1.png", attached.EntryName);
        Assert.Equal(2000, attached.Height);
        Assert.Equal(TimeSpan.FromMinutes(2), Assert.Single(_timeouts));
        await _imageResize
            .DidNotReceive()
            .GetMaxPixelCountFromCbzAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task UpscalePreprocessedAsync_ExistingContext_MergesMetadataPreferringPreprocessed()
    {
        string cbz = CreateZip("merged.cbz", "1.png", "2.png");
        var preprocessedMetadata = new Dictionary<string, PreprocessedPageMetadata>(
            StringComparer.Ordinal
        )
        {
            ["1.png"] = new("1.png", 100, 200, false, HasConfidence: true),
            ["2.png"] = new("2.png", 300, 400, true, HasConfidence: true),
        };
        using var preprocessed = new FakePrivatePreprocessedInput(cbz, preprocessedMetadata);
        string outputPath = Path.Combine(_tempDir, "merged-out.cbz");
        var profile = new UpscalerProfile
        {
            Name = "Test",
            ScalingFactor = ScaleFactor.TwoX,
            CompressionFormat = CompressionFormat.Webp,
            Quality = 80,
        };
        var context = new PageUpscaleSpoolContext(
            "chapter-88",
            "source-fp",
            DestinationIdentity: "/final/merged.cbz",
            PageMetadata: new Dictionary<string, PreprocessedPageMetadata>
            {
                ["1.png"] = new("1.png", 1, 1, true, HasConfidence: false),
                ["stale.png"] = new("stale.png", 5, 5, true, HasConfidence: true),
            }
        );

        await _upscaler.UpscalePreprocessedAsync(
            preprocessed,
            outputPath,
            profile,
            null,
            context,
            TestContext.Current.CancellationToken
        );

        UpscaleJobRequest request = Assert.Single(_requests);
        PageUpscaleSpoolContext effective = Assert.IsType<PageUpscaleSpoolContext>(
            request.SpoolContext
        );
        Assert.Equal("chapter-88", effective.TaskKey);
        Assert.Equal("source-fp", effective.SourceFingerprint);
        Assert.Equal("/final/merged.cbz", effective.DestinationIdentity);
        Assert.Equal(100, effective.PageMetadata!["1.png"].Width);
        Assert.Equal(300, effective.PageMetadata!["2.png"].Width);
        Assert.True(effective.PageMetadata!.ContainsKey("stale.png"));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task PreprocessAsync_ExposesMetadataThroughPrivatePreprocessedInput()
    {
        string input = Path.Combine(_tempDir, "input.cbz");
        await File.WriteAllBytesAsync(input, [1, 2, 3], TestContext.Current.CancellationToken);
        string tempPath = Path.Combine(_tempDir, "preprocessed-temp.cbz");
        var metadata = new Dictionary<string, PreprocessedPageMetadata>(StringComparer.Ordinal)
        {
            ["1.png"] = new("1.png", 50, 60, true, HasConfidence: true),
        };
        _imageResize
            .CreatePreprocessedTempCbzAsync(
                input,
                Arg.Any<ImagePreprocessingOptions>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult(new TempResizedCbz(tempPath, _imageResize, metadata)));

        using IPreprocessedInput preprocessed = await _upscaler.PreprocessAsync(
            input,
            new UpscalerProfile
            {
                Name = "Test",
                ScalingFactor = ScaleFactor.TwoX,
                CompressionFormat = CompressionFormat.Webp,
                Quality = 80,
            },
            TestContext.Current.CancellationToken
        );

        Assert.IsAssignableFrom<IPrivatePreprocessedInput>(preprocessed);
        Assert.Equal(tempPath, preprocessed.InputPath);
        Assert.Same(metadata, preprocessed.PageMetadata);
    }

    private string CreateZip(string fileName, params string[] entryNames)
    {
        string path = Path.Combine(_tempDir, fileName);
        using ZipArchive archive = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (string name in entryNames)
        {
            ZipArchiveEntry entry = archive.CreateEntry(name, CompressionLevel.Optimal);
            using Stream stream = entry.Open();
            stream.Write([1, 2, 3]);
        }

        return path;
    }

    private sealed class FakePrivatePreprocessedInput(
        string inputPath,
        IReadOnlyDictionary<string, PreprocessedPageMetadata> metadata
    ) : IPrivatePreprocessedInput
    {
        public string InputPath { get; } = inputPath;

        public IReadOnlyDictionary<string, PreprocessedPageMetadata>? PageMetadata => metadata;

        public void Dispose() { }
    }
}
