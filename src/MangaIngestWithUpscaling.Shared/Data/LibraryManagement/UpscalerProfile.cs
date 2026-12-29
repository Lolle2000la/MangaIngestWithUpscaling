using System.ComponentModel.DataAnnotations;
using MangaIngestWithUpscaling.Shared.Data.Abstractions;

namespace MangaIngestWithUpscaling.Shared.Data.LibraryManagement;

/// <summary>
/// Represents a preconfigured upscaler setting that can be associated with chapters.
/// </summary>
public class UpscalerProfile : IHasCreatedAt, IHasModifiedAt
{
    public int Id { get; set; }
    public required string Name { get; set; } // An identifier for this specific config
    public UpscalerMethod UpscalerMethod { get; set; } = UpscalerMethod.MangaJaNai; // e.g. "mangajanai"
    public required ScaleFactor ScalingFactor { get; set; } // e.g. "1x", "2x"
    public required CompressionFormat CompressionFormat { get; set; } // e.g. "avid", "png", "webp"

    [Range(1, 100)]
    public required int Quality { get; set; } // e.g. 80, 90

    /// <summary>
    /// Whether this profile is deleted. Deleted profiles cannot be selected but might still be referenced by chapters.
    /// </summary>
    public bool Deleted { get; set; } = false;

    /// <summary>Optional override for <c>UpscalerConfig.MaxDimensionBeforeUpscaling</c>. Null inherits server default.</summary>
    public int? MaxDimensionBeforeUpscaling { get; set; }

    /// <summary>Optional override for <c>UpscalerConfig.EnableSmartDownscale</c>. Null inherits server default.</summary>
    public bool? EnableSmartDownscale { get; set; }

    /// <summary>Optional override for <c>UpscalerConfig.SmartDownscaleThreshold</c>. Null inherits server default.</summary>
    public double? SmartDownscaleThreshold { get; set; }

    /// <summary>Optional override for <c>UpscalerConfig.SmartDownscaleFactor</c>. Null inherits server default.</summary>
    public double? SmartDownscaleFactor { get; set; }

    /// <summary>Optional override for <c>UpscalerConfig.GrayscaleDetectionThreshold</c>. Null inherits server default.</summary>
    public double? GrayscaleDetectionThreshold { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime ModifiedAt { get; set; } = DateTime.UtcNow;
}

public record UpscalerProfileJsonDto
{
    public required string Name { get; set; }
    public required UpscalerMethod UpscalerMethod { get; set; }
    public required int ScalingFactor { get; set; }
    public required CompressionFormat CompressionFormat { get; set; }
    public required int Quality { get; set; }
}

public enum UpscalerMethod
{
    MangaJaNai,
}

/// <summary>
/// Possible upscaling factors for chapters.
/// </summary>
public enum ScaleFactor
{
    /// <summary>No scale factor identified (undefined numeric or absent value).</summary>
    Unknown = 0,

    [Display(Name = "1x")]
    OneX = 1,

    [Display(Name = "2x")]
    TwoX = 2,

    [Display(Name = "3x")]
    ThreeX = 3,

    [Display(Name = "4x")]
    FourX = 4,
}

/// <summary>
/// Possible compression formats when a chapter is upscaled. The numeric values are frozen: they
/// are stored as-is in the database and on the wire (shared <c>PageUpscaleMetadata</c> numbering),
/// so existing members keep their exact values. There is deliberately no Unknown member —
/// "unknown" is carried by a null <see cref="CompressionFormat" /> property, not by a member.
/// </summary>
public enum CompressionFormat
{
    [Display(Name = "AVIF")]
    Avif = 0,

    [Display(Name = "PNG")]
    Png = 1,

    [Display(Name = "WebP")]
    Webp = 2,

    [Display(Name = "JPEG")]
    Jpg = 3,
}
