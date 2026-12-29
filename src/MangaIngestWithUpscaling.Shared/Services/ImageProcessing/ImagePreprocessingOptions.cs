using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;

namespace MangaIngestWithUpscaling.Shared.Services.ImageProcessing;

/// <summary>
/// Options for preprocessing images before upscaling
/// </summary>
public class ImagePreprocessingOptions
{
    /// <summary>
    /// Maximum dimension (width or height) for resizing. Null means no resizing.
    /// </summary>
    public int? MaxDimension { get; set; }

    /// <summary>
    /// Image format conversion rules to apply
    /// </summary>
    public List<ImageFormatConversionRule> FormatConversionRules { get; set; } = [];

    /// <summary>
    /// When true, images that appear to have been cheaply upscaled are detected via a
    /// Laplacian-variance sharpness check and conditionally downscaled before AI upscaling.
    /// </summary>
    public bool EnableSmartDownscale { get; set; } = true;

    /// <summary>
    /// Laplacian standard-deviation threshold below which an image is considered cheaply upscaled.
    /// </summary>
    public double SmartDownscaleThreshold { get; set; } = 15.0;

    /// <summary>
    /// Scale factor applied when a cheap upscale is detected. Must be in (0, 1).
    /// </summary>
    public double SmartDownscaleFactor { get; set; } = 0.75;

    /// <summary>
    /// Deadband the grayscale/colour detector applies to per-pixel channel differences, in the
    /// legacy GUI's 0-24 units. See <see cref="UpscalerConfig.GrayscaleDetectionThreshold"/>.
    /// </summary>
    public double GrayscaleDetectionThreshold { get; set; } = 12.0;

    /// <summary>
    /// True when the configuration requests any per-image preprocessing (resize, format conversion
    /// or smart downscale).
    /// </summary>
    public static bool IsEnabled(UpscalerConfig config) => IsEnabled(FromConfig(config));

    /// <summary>
    /// True when these options request any per-image preprocessing (resize, format conversion or
    /// smart downscale).
    /// </summary>
    public static bool IsEnabled(ImagePreprocessingOptions options) =>
        options.MaxDimension is > 0
        || options.FormatConversionRules is { Count: > 0 }
        || options.EnableSmartDownscale;

    /// <summary>
    /// Builds the options the upscaler applies before invoking the worker. Shared by the whole-CBZ
    /// path and the page-streaming path so both preprocess identically.
    /// </summary>
    public static ImagePreprocessingOptions FromConfig(UpscalerConfig config) =>
        FromConfigAndProfile(config, null);

    /// <summary>
    /// Builds the options the upscaler applies before invoking the worker, applying any non-null
    /// per-profile overrides on top of the server <paramref name="config"/> defaults.
    /// </summary>
    public static ImagePreprocessingOptions FromConfigAndProfile(
        UpscalerConfig config,
        UpscalerProfile? profile
    ) =>
        new()
        {
            MaxDimension = profile?.MaxDimensionBeforeUpscaling
                ?? config.MaxDimensionBeforeUpscaling,
            FormatConversionRules = config.EffectiveImageFormatConversionRules.ToList(),
            EnableSmartDownscale = profile?.EnableSmartDownscale ?? config.EnableSmartDownscale,
            SmartDownscaleThreshold = profile?.SmartDownscaleThreshold
                ?? config.SmartDownscaleThreshold,
            SmartDownscaleFactor = profile?.SmartDownscaleFactor ?? config.SmartDownscaleFactor,
            GrayscaleDetectionThreshold = profile?.GrayscaleDetectionThreshold
                ?? config.GrayscaleDetectionThreshold,
        };
}
