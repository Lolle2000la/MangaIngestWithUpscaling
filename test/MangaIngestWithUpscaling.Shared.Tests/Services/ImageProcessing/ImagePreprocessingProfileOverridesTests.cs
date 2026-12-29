using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Services.ImageProcessing;
using Xunit;

namespace MangaIngestWithUpscaling.Shared.Tests.Services.ImageProcessing;

public class ImagePreprocessingProfileOverridesTests
{
    private static UpscalerProfile MakeProfile(string name = "Test") =>
        new()
        {
            Name = name,
            ScalingFactor = ScaleFactor.TwoX,
            CompressionFormat = CompressionFormat.Webp,
            Quality = 80,
        };

    [Fact]
    public void FromConfigAndProfile_InheritsConfigDefaultsWhenOverridesAreNull()
    {
        var config = new UpscalerConfig
        {
            MaxDimensionBeforeUpscaling = 2048,
            EnableSmartDownscale = true,
            SmartDownscaleThreshold = 14.5,
            SmartDownscaleFactor = 0.65,
            GrayscaleDetectionThreshold = 9.0,
        };
        UpscalerProfile profile = MakeProfile("Default");

        var options = ImagePreprocessingOptions.FromConfigAndProfile(config, profile);

        Assert.Equal(2048, options.MaxDimension);
        Assert.True(options.EnableSmartDownscale);
        Assert.Equal(14.5, options.SmartDownscaleThreshold);
        Assert.Equal(0.65, options.SmartDownscaleFactor);
        Assert.Equal(9.0, options.GrayscaleDetectionThreshold);
    }

    [Fact]
    public void FromConfigAndProfile_OverridesEachFieldWhenNonNull()
    {
        var config = new UpscalerConfig
        {
            MaxDimensionBeforeUpscaling = 2048,
            EnableSmartDownscale = true,
            SmartDownscaleThreshold = 14.5,
            SmartDownscaleFactor = 0.65,
            GrayscaleDetectionThreshold = 9.0,
        };
        UpscalerProfile profile = new()
        {
            Name = "Custom",
            ScalingFactor = ScaleFactor.TwoX,
            CompressionFormat = CompressionFormat.Webp,
            Quality = 80,
            MaxDimensionBeforeUpscaling = 1600,
            EnableSmartDownscale = false,
            SmartDownscaleThreshold = 20.0,
            SmartDownscaleFactor = 0.5,
            GrayscaleDetectionThreshold = 16.0,
        };

        var options = ImagePreprocessingOptions.FromConfigAndProfile(config, profile);

        Assert.Equal(1600, options.MaxDimension);
        Assert.False(options.EnableSmartDownscale);
        Assert.Equal(20.0, options.SmartDownscaleThreshold);
        Assert.Equal(0.5, options.SmartDownscaleFactor);
        Assert.Equal(16.0, options.GrayscaleDetectionThreshold);
    }

    [Fact]
    public void Fingerprint_ChangesWhenAnyProfileOverrideChanges()
    {
        var config = new UpscalerConfig
        {
            MaxDimensionBeforeUpscaling = 2048,
            EnableSmartDownscale = true,
            SmartDownscaleThreshold = 15.0,
            SmartDownscaleFactor = 0.75,
            GrayscaleDetectionThreshold = 12.0,
        };

        string baseline = ImagePreprocessingFingerprint.Compute(
            ImagePreprocessingOptions.FromConfigAndProfile(config, MakeProfile())
        );

        UpscalerProfile maxDimProfile = MakeProfile();
        maxDimProfile.MaxDimensionBeforeUpscaling = 1024;
        string maxDim = ImagePreprocessingFingerprint.Compute(
            ImagePreprocessingOptions.FromConfigAndProfile(config, maxDimProfile)
        );
        UpscalerProfile smartDisabledProfile = MakeProfile();
        smartDisabledProfile.EnableSmartDownscale = false;
        string smartDisabled = ImagePreprocessingFingerprint.Compute(
            ImagePreprocessingOptions.FromConfigAndProfile(config, smartDisabledProfile)
        );
        UpscalerProfile thresholdProfile = MakeProfile();
        thresholdProfile.SmartDownscaleThreshold = 22.0;
        string threshold = ImagePreprocessingFingerprint.Compute(
            ImagePreprocessingOptions.FromConfigAndProfile(config, thresholdProfile)
        );
        UpscalerProfile factorProfile = MakeProfile();
        factorProfile.SmartDownscaleFactor = 0.5;
        string factor = ImagePreprocessingFingerprint.Compute(
            ImagePreprocessingOptions.FromConfigAndProfile(config, factorProfile)
        );
        UpscalerProfile grayscaleProfile = MakeProfile();
        grayscaleProfile.GrayscaleDetectionThreshold = 18.0;
        string grayscale = ImagePreprocessingFingerprint.Compute(
            ImagePreprocessingOptions.FromConfigAndProfile(config, grayscaleProfile)
        );

        Assert.NotEqual(baseline, maxDim);
        Assert.NotEqual(baseline, smartDisabled);
        Assert.NotEqual(baseline, threshold);
        Assert.NotEqual(baseline, factor);
        Assert.NotEqual(baseline, grayscale);
    }
}
