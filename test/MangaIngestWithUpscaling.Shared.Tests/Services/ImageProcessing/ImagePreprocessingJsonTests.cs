using System.Text.Json;
using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Services.ImageProcessing;
using Xunit;

namespace MangaIngestWithUpscaling.Shared.Tests.Services.ImageProcessing;

/// <summary>
/// Pins the JSON shape of <see cref="ImagePreprocessingOptions"/> shared between the server and the
/// worker through <see cref="SharedJsonContext"/>, so a property rename or serializer option change
/// cannot silently break the manifest contract.
/// </summary>
public class ImagePreprocessingJsonTests
{
    private const string GoldenJson =
        "{\"MaxDimension\":1600,\"FormatConversionRules\":[{\"FromFormat\":\".png\",\"ToFormat\":\".webp\",\"Quality\":80}],\"EnableSmartDownscale\":true,\"SmartDownscaleThreshold\":22.5,\"SmartDownscaleFactor\":0.5,\"GrayscaleDetectionThreshold\":8.5}";

    [Fact]
    [Trait("Category", "Unit")]
    public void SharedJsonContext_SerializesTheGoldenShape()
    {
        ImagePreprocessingOptions options = Options();

        string json = JsonSerializer.Serialize(
            options,
            SharedJsonContext.Default.ImagePreprocessingOptions
        );

        Assert.Equal(GoldenJson, json);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void SharedJsonContext_DeserializesTheGoldenShape()
    {
        ImagePreprocessingOptions options = Assert.IsType<ImagePreprocessingOptions>(
            JsonSerializer.Deserialize(
                GoldenJson,
                SharedJsonContext.Default.ImagePreprocessingOptions
            )
        );

        AssertOptions(options);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ReflectionDeserialization_AgreesWithTheGoldenShape()
    {
        ImagePreprocessingOptions options = Assert.IsType<ImagePreprocessingOptions>(
            JsonSerializer.Deserialize<ImagePreprocessingOptions>(GoldenJson)
        );

        AssertOptions(options);
    }

    private static ImagePreprocessingOptions Options() =>
        new()
        {
            MaxDimension = 1600,
            FormatConversionRules =
            [
                new ImageFormatConversionRule
                {
                    FromFormat = ".png",
                    ToFormat = ".webp",
                    Quality = 80,
                },
            ],
            EnableSmartDownscale = true,
            SmartDownscaleThreshold = 22.5,
            SmartDownscaleFactor = 0.5,
            GrayscaleDetectionThreshold = 8.5,
        };

    private static void AssertOptions(ImagePreprocessingOptions options)
    {
        Assert.Equal(1600, options.MaxDimension);
        Assert.Single(options.FormatConversionRules);
        Assert.Equal(".png", options.FormatConversionRules[0].FromFormat);
        Assert.Equal(".webp", options.FormatConversionRules[0].ToFormat);
        Assert.Equal(80, options.FormatConversionRules[0].Quality);
        Assert.True(options.EnableSmartDownscale);
        Assert.Equal(22.5, options.SmartDownscaleThreshold);
        Assert.Equal(0.5, options.SmartDownscaleFactor);
        Assert.Equal(8.5, options.GrayscaleDetectionThreshold);
    }
}
