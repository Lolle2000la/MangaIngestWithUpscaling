using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Services.ImageProcessing;
using Xunit;

namespace MangaIngestWithUpscaling.Shared.Tests.Services.ImageProcessing;

/// <summary>
/// Pins the preprocessing fingerprint material used in both streamed and local content identities.
/// It is persisted inside spools, so an accidental change to its shape must fail here.
/// </summary>
public class ImagePreprocessingFingerprintTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public void Compute_MatchesTheGoldenMaterial()
    {
        var options = new ImagePreprocessingOptions
        {
            MaxDimension = 1600,
            EnableSmartDownscale = true,
            SmartDownscaleThreshold = 1.5,
            SmartDownscaleFactor = 0.5,
            FormatConversionRules =
            [
                new ImageFormatConversionRule
                {
                    FromFormat = ".png",
                    ToFormat = ".webp",
                    Quality = 80,
                },
                new ImageFormatConversionRule
                {
                    FromFormat = ".jpg",
                    ToFormat = ".avif",
                    Quality = null,
                },
            ],
        };

        Assert.Equal(
            "1600|True|1.5|0.5|.png>.webp@80,.jpg>.avif@-,|grayscale=12",
            ImagePreprocessingFingerprint.Compute(options)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Compute_IsDeterministicAndTreatsNullAndZeroMaxDimensionAlike()
    {
        var options = new ImagePreprocessingOptions
        {
            MaxDimension = null,
            EnableSmartDownscale = false,
            FormatConversionRules = [],
        };
        var zero = new ImagePreprocessingOptions
        {
            MaxDimension = 0,
            EnableSmartDownscale = false,
            FormatConversionRules = [],
        };

        Assert.Equal("-|False||grayscale=12", ImagePreprocessingFingerprint.Compute(options));
        Assert.Equal(
            ImagePreprocessingFingerprint.Compute(options),
            ImagePreprocessingFingerprint.Compute(options)
        );
        Assert.Equal(
            ImagePreprocessingFingerprint.Compute(options),
            ImagePreprocessingFingerprint.Compute(zero)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Compute_ChangesWithEachPreprocessingOption()
    {
        string baseline = ImagePreprocessingFingerprint.Compute(Options());
        string resized = ImagePreprocessingFingerprint.Compute(
            new ImagePreprocessingOptions
            {
                MaxDimension = 1200,
                EnableSmartDownscale = true,
                SmartDownscaleThreshold = 15.0,
                SmartDownscaleFactor = 0.75,
            }
        );
        string noSmartDownscale = ImagePreprocessingFingerprint.Compute(
            new ImagePreprocessingOptions
            {
                MaxDimension = 1600,
                EnableSmartDownscale = false,
                SmartDownscaleThreshold = 15.0,
                SmartDownscaleFactor = 0.75,
            }
        );
        string threshold = ImagePreprocessingFingerprint.Compute(
            new ImagePreprocessingOptions
            {
                MaxDimension = 1600,
                EnableSmartDownscale = true,
                SmartDownscaleThreshold = 20.0,
                SmartDownscaleFactor = 0.75,
            }
        );
        string factor = ImagePreprocessingFingerprint.Compute(
            new ImagePreprocessingOptions
            {
                MaxDimension = 1600,
                EnableSmartDownscale = true,
                SmartDownscaleThreshold = 15.0,
                SmartDownscaleFactor = 0.5,
            }
        );
        string rule = ImagePreprocessingFingerprint.Compute(
            new ImagePreprocessingOptions
            {
                MaxDimension = 1600,
                EnableSmartDownscale = true,
                SmartDownscaleThreshold = 15.0,
                SmartDownscaleFactor = 0.75,
                FormatConversionRules =
                [
                    new ImageFormatConversionRule
                    {
                        FromFormat = ".png",
                        ToFormat = ".webp",
                        Quality = 90,
                    },
                ],
            }
        );
        string grayscaleThreshold = ImagePreprocessingFingerprint.Compute(
            new ImagePreprocessingOptions
            {
                MaxDimension = 1600,
                EnableSmartDownscale = true,
                SmartDownscaleThreshold = 15.0,
                SmartDownscaleFactor = 0.75,
                GrayscaleDetectionThreshold = 20.0,
            }
        );

        Assert.NotEqual(baseline, resized);
        Assert.NotEqual(baseline, noSmartDownscale);
        Assert.NotEqual(baseline, threshold);
        Assert.NotEqual(baseline, factor);
        Assert.NotEqual(baseline, rule);
        Assert.NotEqual(baseline, grayscaleThreshold);
    }

    private static ImagePreprocessingOptions Options() =>
        new()
        {
            MaxDimension = 1600,
            EnableSmartDownscale = true,
            SmartDownscaleThreshold = 15.0,
            SmartDownscaleFactor = 0.75,
        };
}
