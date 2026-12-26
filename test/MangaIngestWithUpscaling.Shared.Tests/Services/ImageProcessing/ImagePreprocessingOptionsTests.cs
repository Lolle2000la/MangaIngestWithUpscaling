using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Services.ImageProcessing;
using Xunit;

namespace MangaIngestWithUpscaling.Shared.Tests.Services.ImageProcessing;

/// <summary>
/// Pins what <see cref="ImagePreprocessingOptions.FromConfig"/> carries from the configuration.
/// The grayscale/colour detector's deadband is part of the preprocessing identity, so a dropped
/// copy would preprocess (and route) pages under a threshold the configuration does not name.
/// </summary>
public class ImagePreprocessingOptionsTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public void FromConfig_CopiesTheGrayscaleDetectionThreshold()
    {
        ImagePreprocessingOptions options = ImagePreprocessingOptions.FromConfig(
            new UpscalerConfig { GrayscaleDetectionThreshold = 8.5 }
        );

        Assert.Equal(8.5, options.GrayscaleDetectionThreshold);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void GrayscaleDetectionThreshold_DefaultsToTwelve()
    {
        // The options default must match the configuration default: a worker that preprocesses
        // without a manifest (local fallback) has to route pages under the same deadband.
        Assert.Equal(12.0, new ImagePreprocessingOptions().GrayscaleDetectionThreshold);
    }
}
