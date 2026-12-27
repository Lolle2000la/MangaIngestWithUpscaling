using System.IO.Compression;
using MangaIngestWithUpscaling.Shared.Services.ImageProcessing;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using NetVips;
using NSubstitute;
using Xunit;

namespace MangaIngestWithUpscaling.Shared.Tests.Services.ImageProcessing;

/// <summary>
///     The prediction-only geometry helpers must agree with what <see
///     cref="ImageResizeService.ProcessImage" /> actually does: the same options run through
///     <see cref="ImageResizeService.PredictPreprocessedDimensions" /> have to produce the
///     dimensions the real preprocessing pass writes into the page metadata, for the native,
///     max-dimension, smart-downscale (fallback and FFT-triggered) and combined shapes alike.
/// </summary>
public class ImageResizeServiceInferenceGeometryTests : IDisposable
{
    private readonly string _tempDir;
    private readonly ImageResizeService _service;

    public ImageResizeServiceInferenceGeometryTests()
    {
        _tempDir = Directory.CreateTempSubdirectory("inference_geometry").FullName;
        _service = new ImageResizeService(
            Substitute.For<ILogger<ImageResizeService>>(),
            Substitute.For<IStringLocalizer<ImageResizeService>>()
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
    [Trait("Category", "Integration")]
    public async Task Predict_WhenNoPreprocessingRequested_PredictsNativeDimensions()
    {
        byte[] jpeg = CreateSharpImage(640, 480);
        var options = new ImagePreprocessingOptions
        {
            MaxDimension = null,
            EnableSmartDownscale = false,
        };

        var prediction = Predict(jpeg, options, sharpness: 100.0, fftFactor: null);

        Assert.Equal((640, 480, false, (double?)null), prediction);
        await AssertSameAsProcessImageAsync(jpeg, options);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Predict_WhenMaxDimensionExceedsSource_PredictsNativeDimensions()
    {
        byte[] jpeg = CreateSharpImage(640, 480);
        var options = new ImagePreprocessingOptions
        {
            MaxDimension = 1000,
            EnableSmartDownscale = false,
        };

        var prediction = Predict(jpeg, options, sharpness: 100.0, fftFactor: null);

        // The source fits under the constraint, so the max dimension must not resize anything.
        Assert.Equal((640, 480, false, (double?)null), prediction);
        await AssertSameAsProcessImageAsync(jpeg, options);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Predict_WhenMaxDimensionBinds_PredictsResizedDimensionsMatchingProcessImage()
    {
        byte[] jpeg = CreateSharpImage(2000, 1000);
        var options = new ImagePreprocessingOptions
        {
            MaxDimension = 1000,
            EnableSmartDownscale = false,
        };

        var prediction = Predict(jpeg, options, sharpness: 100.0, fftFactor: null);

        Assert.Equal((1000, 500, true, (double?)null), prediction);
        await AssertSameAsProcessImageAsync(jpeg, options);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Predict_WhenSmartDownscaleTriggersWithoutFftCliff_AppliesConfiguredFactor()
    {
        byte[] jpeg = CreateBlurredImage(512, 512);
        var options = new ImagePreprocessingOptions
        {
            MaxDimension = null,
            EnableSmartDownscale = true,
            SmartDownscaleThreshold = 5.0,
            SmartDownscaleFactor = 0.5,
        };

        // The blurred fixture sits far below the threshold; with no FFT cliff the configured
        // factor is the whole story.
        var prediction = Predict(jpeg, options, sharpness: 2.0, fftFactor: null);

        Assert.Equal((256, 256, false, (double?)0.5), prediction);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Predict_WhenSmartDownscaleDoesNotTrigger_IgnoresFactor()
    {
        byte[] jpeg = CreateSharpImage(512, 512);
        var options = new ImagePreprocessingOptions
        {
            MaxDimension = null,
            EnableSmartDownscale = true,
            SmartDownscaleThreshold = 5.0,
            SmartDownscaleFactor = 0.5,
        };

        // Sharpness above the threshold: the smart-downscale candidate never fires.
        var prediction = Predict(jpeg, options, sharpness: 100.0, fftFactor: 0.25);

        Assert.Equal((512, 512, false, (double?)null), prediction);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Predict_WhenMaxDimensionAndSmartDownscaleCombine_TakesTheSmallerScale()
    {
        byte[] jpeg = CreateSharpImage(2000, 1000);
        var options = new ImagePreprocessingOptions
        {
            MaxDimension = 1600, // scale 0.8 — larger than the smart factor, so smart binds
            EnableSmartDownscale = true,
            SmartDownscaleThreshold = 15.0,
            SmartDownscaleFactor = 0.5,
        };

        var prediction = Predict(jpeg, options, sharpness: 2.0, fftFactor: null);

        Assert.Equal((1000, 500, true, (double?)0.5), prediction);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Predict_WhenComparedWithRealProcessImage_MatchesMetadataOnEveryShape()
    {
        // (fixture bytes, options, whether the smart-downscale check can trigger at all)
        var cases = new[]
        {
            (Bytes: CreateSharpImage(2000, 1000), Options: SharpOptionsNoSmart()),
            (Bytes: CreateSharpImage(2000, 1000), Options: MaxDimOptions()),
            (Bytes: CreateBlurredImage(512, 512), Options: SmartOptions()),
            (Bytes: CreateBlurredImage(1024, 1024), Options: CombinedOptions()),
        };

        foreach ((byte[] jpeg, ImagePreprocessingOptions options) in cases)
        {
            using NetVips.Image image = NetVips.Image.NewFromBuffer(jpeg);
            double sharpness = ImageResizeService.ComputeSharpness(image);
            double? fftFactor = ImageResizeService.ComputeFftFactor(
                image,
                TestContext.Current.CancellationToken
            );

            var prediction = ImageResizeService.PredictPreprocessedDimensions(
                image,
                options,
                sharpness,
                fftFactor
            );
            var actual = await RunProcessImageAsync(jpeg, options);

            Assert.Equal(actual.Width, prediction.Width);
            Assert.Equal(actual.Height, prediction.Height);
            Assert.Equal(actual.MaxDimensionApplied, prediction.MaxDimensionApplied);
            Assert.Equal(actual.SmartDownscaleFactor, prediction.AppliedSmartDownscaleFactor);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Predict_WhenFftCliffIsFound_AppliesTheFftFactorLikeProcessImage()
    {
        byte[] jpeg = CreateBlurredImage(512, 512);
        using NetVips.Image image = NetVips.Image.NewFromBuffer(jpeg);
        double sharpness = ImageResizeService.ComputeSharpness(image);
        double? fftFactor = ImageResizeService.ComputeFftFactor(
            image,
            TestContext.Current.CancellationToken
        );

        Assert.True(
            sharpness < 5.0,
            $"blurred fixture should be below the threshold, got {sharpness}"
        );

        var options = new ImagePreprocessingOptions
        {
            MaxDimension = null,
            EnableSmartDownscale = true,
            SmartDownscaleThreshold = 5.0,
            SmartDownscaleFactor = 0.5,
        };

        var prediction = ImageResizeService.PredictPreprocessedDimensions(
            image,
            options,
            sharpness,
            fftFactor
        );
        var actual = await RunProcessImageAsync(jpeg, options);

        // Whatever the FFT decided, the prediction must mirror the real pass exactly.
        Assert.Equal(actual.Width, prediction.Width);
        Assert.Equal(actual.Height, prediction.Height);
        Assert.Equal(actual.MaxDimensionApplied, prediction.MaxDimensionApplied);
        Assert.Equal(actual.SmartDownscaleFactor, prediction.AppliedSmartDownscaleFactor);

        if (fftFactor.HasValue)
        {
            // FFT-triggered: the applied factor is the cliff, not the configured one.
            Assert.Equal(fftFactor.Value, prediction.AppliedSmartDownscaleFactor!.Value);
        }
        else
        {
            // Fallback: no cliff, so the configured factor applied.
            Assert.Equal(0.5, prediction.AppliedSmartDownscaleFactor);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CalculateNewDimensions_PreservesAspectRatioWithinOnePixel()
    {
        // Rounding-heavy shape: the predicted resize must land on the same dimensions the real
        // pass produces, including the half-pixel roundings.
        byte[] jpeg = CreateSharpImage(1001, 999);
        var options = new ImagePreprocessingOptions
        {
            MaxDimension = 500,
            EnableSmartDownscale = false,
        };

        var prediction = Predict(jpeg, options, sharpness: 100.0, fftFactor: null);
        await AssertSameAsProcessImageAsync(jpeg, options);

        // The width (1001) is the longest side, so it binds: 500 wide, the height rounds to 499.
        Assert.Equal(500, prediction.Width);
        Assert.Equal(499, prediction.Height);
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private (
        int Width,
        int Height,
        bool MaxDimensionApplied,
        double? AppliedSmartDownscaleFactor
    ) Predict(byte[] jpeg, ImagePreprocessingOptions options, double sharpness, double? fftFactor)
    {
        using NetVips.Image image = NetVips.Image.NewFromBuffer(jpeg);
        return ImageResizeService.PredictPreprocessedDimensions(
            image,
            options,
            sharpness,
            fftFactor
        );
    }

    /// <summary>
    ///     Runs the real preprocessing pass over the same bytes and asserts the prediction-only
    ///     helpers agree with the metadata it recorded.
    /// </summary>
    private async Task AssertSameAsProcessImageAsync(byte[] jpeg, ImagePreprocessingOptions options)
    {
        var actual = await RunProcessImageAsync(jpeg, options);
        using NetVips.Image image = NetVips.Image.NewFromBuffer(jpeg);
        double sharpness = ImageResizeService.ComputeSharpness(image);
        double? fftFactor = ImageResizeService.ComputeFftFactor(
            image,
            TestContext.Current.CancellationToken
        );

        var prediction = ImageResizeService.PredictPreprocessedDimensions(
            image,
            options,
            sharpness,
            fftFactor
        );

        Assert.Equal(actual.Width, prediction.Width);
        Assert.Equal(actual.Height, prediction.Height);
        Assert.Equal(actual.MaxDimensionApplied, prediction.MaxDimensionApplied);
        Assert.Equal(actual.SmartDownscaleFactor, prediction.AppliedSmartDownscaleFactor);
    }

    private async Task<PreprocessedPageMetadata> RunProcessImageAsync(
        byte[] jpeg,
        ImagePreprocessingOptions options
    )
    {
        string cbzPath = Path.Combine(_tempDir, $"{Guid.NewGuid()}.cbz");
        using (var zip = ZipFile.Open(cbzPath, ZipArchiveMode.Create))
        {
            ZipArchiveEntry entry = zip.CreateEntry("001.jpg");
            using Stream stream = entry.Open();
            stream.Write(jpeg);
        }

        try
        {
            using TempResizedCbz result = await _service.CreatePreprocessedTempCbzAsync(
                cbzPath,
                options,
                TestContext.Current.CancellationToken
            );
            Assert.NotNull(result.PageMetadata);
            return result.PageMetadata!["001.jpg"];
        }
        finally
        {
            File.Delete(cbzPath);
        }
    }

    private static ImagePreprocessingOptions SharpOptionsNoSmart() =>
        new() { MaxDimension = null, EnableSmartDownscale = false };

    private static ImagePreprocessingOptions MaxDimOptions() =>
        new() { MaxDimension = 1000, EnableSmartDownscale = false };

    private static ImagePreprocessingOptions SmartOptions() =>
        new()
        {
            MaxDimension = null,
            EnableSmartDownscale = true,
            SmartDownscaleThreshold = 5.0,
            SmartDownscaleFactor = 0.5,
        };

    private static ImagePreprocessingOptions CombinedOptions() =>
        new()
        {
            MaxDimension = 512,
            EnableSmartDownscale = true,
            SmartDownscaleThreshold = 15.0,
            SmartDownscaleFactor = 0.5,
        };

    /// <summary>Creates a JPEG of alternating black/white pixel columns (very sharp).</summary>
    private static byte[] CreateSharpImage(int width, int height)
    {
        byte[] pixels = Enumerable
            .Range(0, width * height)
            .Select(i => (byte)(i % width % 2 == 0 ? 255 : 0))
            .ToArray();

        using NetVips.Image image = NetVips.Image.NewFromMemory(
            pixels,
            width,
            height,
            1,
            Enums.BandFormat.Uchar
        );
        return image.JpegsaveBuffer(q: 95);
    }

    /// <summary>Creates a JPEG that simulates a cheap upscale (heavy blur, low Laplacian stddev).</summary>
    private static byte[] CreateBlurredImage(int width, int height)
    {
        byte[] pixels = Enumerable
            .Range(0, width * height)
            .Select(i => (byte)(i % width % 2 == 0 ? 255 : 0))
            .ToArray();

        using NetVips.Image sharp = NetVips.Image.NewFromMemory(
            pixels,
            width,
            height,
            1,
            Enums.BandFormat.Uchar
        );
        using NetVips.Image blurred = sharp.Gaussblur(10.0);
        return blurred.JpegsaveBuffer(q: 95);
    }
}
