using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Services.ImageProcessing;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using NetVips;
using NSubstitute;

namespace MangaIngestWithUpscaling.Shared.Tests.Services.ImageProcessing;

/// <summary>
///     Pins the per-page preprocessing decisions the resize service records next to its dimensions:
///     the original decoded size, the max-dimension selection/application and the smart-downscale
///     factor, on the no-op, resized, smart-downscaled and format-conversion-only paths.
/// </summary>
public class PreprocessDecisionMetadataTests
{
    private readonly ImageResizeService _service;

    public PreprocessDecisionMetadataTests()
    {
        _service = new ImageResizeService(
            Substitute.For<ILogger<ImageResizeService>>(),
            Substitute.For<IStringLocalizer<ImageResizeService>>()
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task NoOpImage_ReportsOriginalDimensionsAndNoDecisions()
    {
        // A page inside every limit and with no conversion rule takes the skip path; the metadata
        // must still say which side of every decision it landed on, or the marker cannot tell
        // "nothing applied" from "nothing recorded".
        string directory = Directory.CreateTempSubdirectory("preprocess_meta_noop").FullName;
        try
        {
            string path = Path.Combine(directory, "page.png");
            using (Image image = Image.Black(8, 8))
            {
                image.WriteToFile(path);
            }

            PreprocessedImageResult result = await _service.PreprocessImageInPlaceWithMetadataAsync(
                path,
                new ImagePreprocessingOptions { EnableSmartDownscale = false },
                TestContext.Current.CancellationToken
            );

            PreprocessedPageMetadata? metadata = result.Metadata;
            Assert.NotNull(metadata);
            Assert.Equal("page.png", metadata!.EntryName);
            Assert.Equal(8, metadata.Width);
            Assert.Equal(8, metadata.Height);
            Assert.Equal(8, metadata.OriginalWidth);
            Assert.Equal(8, metadata.OriginalHeight);
            Assert.Null(metadata.MaxDimension);
            Assert.False(metadata.MaxDimensionSelected);
            Assert.False(metadata.MaxDimensionApplied);
            Assert.Null(metadata.SmartDownscaleFactor);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ResizedImage_ReportsOriginalAndFinalDimensionsAndAppliedDecision()
    {
        string directory = Directory.CreateTempSubdirectory("preprocess_meta_resize").FullName;
        try
        {
            string path = Path.Combine(directory, "page.png");
            using (Image image = Image.Black(64, 64))
            {
                image.WriteToFile(path);
            }

            PreprocessedImageResult result = await _service.PreprocessImageInPlaceWithMetadataAsync(
                path,
                new ImagePreprocessingOptions { EnableSmartDownscale = false, MaxDimension = 32 },
                TestContext.Current.CancellationToken
            );

            PreprocessedPageMetadata? metadata = result.Metadata;
            Assert.NotNull(metadata);
            Assert.Equal(64, metadata!.OriginalWidth);
            Assert.Equal(64, metadata.OriginalHeight);
            Assert.Equal(32, metadata.Width);
            Assert.Equal(32, metadata.Height);
            Assert.Equal(32, metadata.MaxDimension);
            Assert.True(metadata.MaxDimensionSelected);
            Assert.True(metadata.MaxDimensionApplied);
            Assert.Null(metadata.SmartDownscaleFactor);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ZeroMaxDimension_IsNotSelectedAndDoesNotApply()
    {
        // MaxDimension = 0 is "off", not "resize to nothing": the metadata must not claim a
        // selection the options never made.
        string directory = Directory.CreateTempSubdirectory("preprocess_meta_zero").FullName;
        try
        {
            string path = Path.Combine(directory, "page.png");
            using (Image image = Image.Black(64, 64))
            {
                image.WriteToFile(path);
            }

            PreprocessedImageResult result = await _service.PreprocessImageInPlaceWithMetadataAsync(
                path,
                new ImagePreprocessingOptions { EnableSmartDownscale = false, MaxDimension = 0 },
                TestContext.Current.CancellationToken
            );

            PreprocessedPageMetadata? metadata = result.Metadata;
            Assert.NotNull(metadata);
            Assert.Equal(64, metadata!.OriginalWidth);
            Assert.Equal(64, metadata.Width);
            Assert.Null(metadata.MaxDimension);
            Assert.False(metadata.MaxDimensionSelected);
            Assert.False(metadata.MaxDimensionApplied);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task SmartDownscaledImage_ReportsTheFactorAndNoMaxDimensionDecision()
    {
        // A uniform black page is maximally "soft": the Laplacian check triggers the smart
        // downscale, so the recorded factor must be present while the (unselected) max dimension
        // stays null/false. The exact factor depends on the FFT cliff detector, so only its
        // contract (a real downscale in (0,1)) is pinned, not the value.
        string directory = Directory.CreateTempSubdirectory("preprocess_meta_smart").FullName;
        try
        {
            string path = Path.Combine(directory, "page.png");
            using (Image image = Image.Black(64, 64))
            {
                image.WriteToFile(path);
            }

            PreprocessedImageResult result = await _service.PreprocessImageInPlaceWithMetadataAsync(
                path,
                new ImagePreprocessingOptions { EnableSmartDownscale = true },
                TestContext.Current.CancellationToken
            );

            PreprocessedPageMetadata? metadata = result.Metadata;
            Assert.NotNull(metadata);
            Assert.Equal(64, metadata!.OriginalWidth);
            Assert.Equal(64, metadata.OriginalHeight);
            Assert.NotNull(metadata.SmartDownscaleFactor);
            Assert.InRange(metadata.SmartDownscaleFactor!.Value, 0.0, 1.0);
            Assert.True(metadata.Width < 64, "the smart downscale must shrink the page");
            Assert.Null(metadata.MaxDimension);
            Assert.False(metadata.MaxDimensionSelected);
            Assert.False(metadata.MaxDimensionApplied);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task SmartDownscaleDisabled_ReportsNullFactorEvenOnASoftPage()
    {
        string directory = Directory.CreateTempSubdirectory("preprocess_meta_smart_off").FullName;
        try
        {
            string path = Path.Combine(directory, "page.png");
            using (Image image = Image.Black(64, 64))
            {
                image.WriteToFile(path);
            }

            PreprocessedImageResult result = await _service.PreprocessImageInPlaceWithMetadataAsync(
                path,
                new ImagePreprocessingOptions { EnableSmartDownscale = false },
                TestContext.Current.CancellationToken
            );

            PreprocessedPageMetadata? metadata = result.Metadata;
            Assert.NotNull(metadata);
            Assert.Null(metadata!.SmartDownscaleFactor);
            Assert.Equal(64, metadata.Width);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task FormatConversionOnly_KeepsOriginalDimensionsAndReportsNoResize()
    {
        // Conversion-only passes leave the pixels at their decoded size: original == final, the
        // resize decision is false and no smart factor is recorded.
        string directory = Directory.CreateTempSubdirectory("preprocess_meta_convert").FullName;
        try
        {
            string path = Path.Combine(directory, "page.png");
            using (Image image = Image.Black(8, 8))
            {
                image.WriteToFile(path);
            }

            PreprocessedImageResult result = await _service.PreprocessImageInPlaceWithMetadataAsync(
                path,
                new ImagePreprocessingOptions
                {
                    EnableSmartDownscale = false,
                    FormatConversionRules =
                    [
                        new ImageFormatConversionRule
                        {
                            FromFormat = ".png",
                            ToFormat = ".jpg",
                            Quality = 90,
                        },
                    ],
                },
                TestContext.Current.CancellationToken
            );

            PreprocessedPageMetadata? metadata = result.Metadata;
            Assert.NotNull(metadata);
            Assert.Equal("page.jpg", metadata!.EntryName);
            Assert.Equal(8, metadata.OriginalWidth);
            Assert.Equal(8, metadata.OriginalHeight);
            Assert.Equal(8, metadata.Width);
            Assert.Equal(8, metadata.Height);
            Assert.False(metadata.MaxDimensionSelected);
            Assert.False(metadata.MaxDimensionApplied);
            Assert.Null(metadata.SmartDownscaleFactor);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }
}
