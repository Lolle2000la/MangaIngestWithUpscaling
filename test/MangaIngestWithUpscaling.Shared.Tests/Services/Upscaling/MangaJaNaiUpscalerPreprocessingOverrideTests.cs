using System.IO.Compression;
using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.ImageProcessing;
using MangaIngestWithUpscaling.Shared.Services.Inference;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace MangaIngestWithUpscaling.Shared.Tests.Services.Upscaling;

/// <summary>
///     The preprocessing-override capability: <see cref="IPreprocessingOverrideUpscaler" /> must
///     apply exactly the options the caller supplies (the shared configuration's preprocessing
///     settings are bypassed, not merged), while the configuration-driven
///     <see cref="IUpscaler.PreprocessAsync" /> keeps resolving them from the configuration.
/// </summary>
public class MangaJaNaiUpscalerPreprocessingOverrideTests : IDisposable
{
    private readonly string _tempDir;
    private readonly IMangaJaNaiWorkerClient _workerClient;
    private readonly IImageResizeService _imageResize;
    private readonly MangaJaNaiUpscaler _upscaler;
    private readonly List<UpscaleJobRequest> _requests = [];
    private readonly List<(string Path, ImagePreprocessingOptions Options)> _preprocessCalls = [];

    public MangaJaNaiUpscalerPreprocessingOverrideTests()
    {
        _tempDir = Directory.CreateTempSubdirectory("upscaler_override").FullName;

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
                return Task.FromResult(new UpscaleJobResult("id", "success", [], 1.0));
            });

        _imageResize = Substitute.For<IImageResizeService>();
        _imageResize
            .CreatePreprocessedTempCbzAsync(
                Arg.Any<string>(),
                Arg.Any<ImagePreprocessingOptions>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
            {
                string input = call.ArgAt<string>(0);
                _preprocessCalls.Add((input, call.ArgAt<ImagePreprocessingOptions>(1)));
                // Point the handle at the input itself: the mocked resize never writes a real
                // temporary file, and CleanupTempFile on dispose is likewise mocked.
                return Task.FromResult(new TempResizedCbz(input, _imageResize));
            });

        var config = new UpscalerConfig
        {
            ModelsDirectory = Path.Combine(_tempDir, "models"),
            UseCPU = true,
            // Deliberately different from what the override tests pass, so the captured options
            // prove which source the upscaler used.
            MaxDimensionBeforeUpscaling = 1000,
            EnableSmartDownscale = true,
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
    public async Task UpscaleWithMetadataAsync_WithOverrideOptions_AppliesExactlyThoseOptions()
    {
        string input = CreateChapterCbz("input.cbz");
        string output = Path.Combine(_tempDir, "output.cbz");
        var profile = new UpscalerProfile
        {
            Name = "repair",
            ScalingFactor = ScaleFactor.TwoX,
            CompressionFormat = CompressionFormat.Webp,
            Quality = 90,
        };
        var overrideOptions = new ImagePreprocessingOptions
        {
            MaxDimension = 2000, // the configuration says 1000
            EnableSmartDownscale = false, // the configuration says true
            // Deliberately different from the configuration's default (12.0): the captured job
            // request must carry the override's threshold, not the configuration's.
            GrayscaleDetectionThreshold = 7.5,
            FormatConversionRules = [],
        };

        await _upscaler.UpscaleWithMetadataAsync(
            input,
            output,
            profile,
            overrideOptions,
            null,
            null,
            TestContext.Current.CancellationToken
        );

        (string preprocessPath, ImagePreprocessingOptions captured) = Assert.Single(
            _preprocessCalls
        );
        Assert.Equal(input, preprocessPath);
        Assert.Equal(2000, captured.MaxDimension);
        Assert.False(captured.EnableSmartDownscale);
        // The run went through the worker with the profile's settings.
        UpscaleJobRequest request = Assert.Single(_requests);
        Assert.Equal(CompressionFormat.Webp, request.Format);
        Assert.Equal(ScaleFactor.TwoX, request.Scale);
        // The override's grayscale threshold reaches the job: the engine must route under it,
        // not under the worker configuration's value.
        Assert.Equal(7.5, request.GrayscaleDetectionThreshold);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task UpscaleWithMetadataAsync_ConfigurationDriven_LeavesTheThresholdToTheEngine()
    {
        // The configuration-driven overload has no caller-supplied options, so the job carries
        // no threshold: a non-null value here would mean the upscaler injected its own
        // configuration's default and overrode the engine's fallback with it.
        string input = CreateChapterCbz("input.cbz");
        string output = Path.Combine(_tempDir, "output.cbz");
        var profile = new UpscalerProfile
        {
            Name = "config",
            ScalingFactor = ScaleFactor.TwoX,
            CompressionFormat = CompressionFormat.Webp,
            Quality = 90,
        };

        await _upscaler.UpscaleWithMetadataAsync(
            input,
            output,
            profile,
            null,
            null,
            TestContext.Current.CancellationToken
        );

        UpscaleJobRequest request = Assert.Single(_requests);
        Assert.Null(request.GrayscaleDetectionThreshold);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task UpscaleWithMetadataAsync_WithDisabledOverrideOptions_PassesThrough()
    {
        string input = CreateChapterCbz("input.cbz");
        string output = Path.Combine(_tempDir, "output.cbz");
        var profile = new UpscalerProfile
        {
            Name = "repair",
            ScalingFactor = ScaleFactor.OneX,
            CompressionFormat = CompressionFormat.Png,
            Quality = 100,
        };
        var overrideOptions = new ImagePreprocessingOptions
        {
            MaxDimension = null,
            EnableSmartDownscale = false,
            FormatConversionRules = [],
        };

        await _upscaler.UpscaleWithMetadataAsync(
            input,
            output,
            profile,
            overrideOptions,
            null,
            null,
            TestContext.Current.CancellationToken
        );

        // Nothing to preprocess: no temporary archive was built, and the worker received the
        // original path.
        Assert.Empty(_preprocessCalls);
        UpscaleJobRequest request = Assert.Single(_requests);
        Assert.Equal(input, request.InputPath);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task PreprocessAsync_StillResolvesOptionsFromTheConfiguration()
    {
        string input = CreateChapterCbz("input.cbz");
        var profile = new UpscalerProfile
        {
            Name = "config",
            ScalingFactor = ScaleFactor.TwoX,
            CompressionFormat = CompressionFormat.Webp,
            Quality = 90,
        };

        using IPreprocessedInput preprocessed = await _upscaler.PreprocessAsync(
            input,
            profile,
            TestContext.Current.CancellationToken
        );

        (string preprocessPath, ImagePreprocessingOptions captured) = Assert.Single(
            _preprocessCalls
        );
        Assert.Equal(input, preprocessPath);
        // The configuration's values, not any override.
        Assert.Equal(1000, captured.MaxDimension);
        Assert.True(captured.EnableSmartDownscale);
        Assert.Equal(input, preprocessed.InputPath);
    }

    private string CreateChapterCbz(string name)
    {
        string path = Path.Combine(_tempDir, name);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        ZipArchiveEntry entry = zip.CreateEntry("001.png");
        using Stream stream = entry.Open();
        // The mocked worker never decodes pages; the entry only needs to exist.
        stream.Write([0x89, 0x50, 0x4E, 0x47]);
        return path;
    }
}
