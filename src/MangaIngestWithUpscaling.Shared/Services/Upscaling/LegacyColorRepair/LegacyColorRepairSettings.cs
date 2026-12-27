using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;

namespace MangaIngestWithUpscaling.Shared.Services.Upscaling.LegacyColorRepair;

/// <summary>
///     The upscaler settings the one-time legacy colour-routing repair attributed to a chapter or
///     page: the scale and encoding the legacy run used, plus the preprocessing geometry that
///     could be derived from the deterministic C# math. Record equality is the grouping key —
///     pages with equal settings belong to one chapter-level repair — so the analyzer canonicalizes
///     equivalent candidates through <see cref="Canonicalize" /> before comparing.
/// </summary>
public sealed record LegacyColorRepairSettings
{
    /// <summary>The upscale factor the legacy run applied (1x..4x).</summary>
    public required ScaleFactor ScaleFactor { get; init; }

    /// <summary>The encoding format the upscaled pages carry.</summary>
    public required CompressionFormat CompressionFormat { get; init; }

    /// <summary>
    ///     The encoder quality, from <see cref="QualityProvenance" /> only — never estimated from
    ///     the encoded bits.
    /// </summary>
    public required int Quality { get; init; }

    /// <summary>The max dimension preprocessing constraint, when one applied.</summary>
    public int? MaxDimension { get; init; }

    /// <summary>Whether smart downscale was part of the legacy preprocessing.</summary>
    public bool EnableSmartDownscale { get; init; }

    /// <summary>
    ///     The smart-downscale sharpness threshold; null when smart downscale is disabled or was
    ///     canonicalized away (see <see cref="Canonicalize" />).
    /// </summary>
    public double? SmartDownscaleThreshold { get; init; }

    /// <summary>
    ///     The smart-downscale factor; null when smart downscale is disabled or was canonicalized
    ///     away (see <see cref="Canonicalize" />).
    /// </summary>
    public double? SmartDownscaleFactor { get; init; }

    /// <summary>
    ///     Snapshot of the grayscale detection threshold the analysis ran with, so a re-run
    ///     reproduces the same routing decisions.
    /// </summary>
    public double GrayscaleDetectionThreshold { get; init; }

    /// <summary>Which authoritative source supplied <see cref="Quality" />.</summary>
    public LegacyColorRepairQualityProvenance QualityProvenance { get; init; }

    /// <summary>
    ///     The canonical form used for grouping: a disabled smart downscale carries no
    ///     threshold/factor (their values cannot have influenced the geometry), so two candidates
    ///     that differ only in those fields collapse to one setting.
    /// </summary>
    public static LegacyColorRepairSettings Canonicalize(LegacyColorRepairSettings settings) =>
        settings.EnableSmartDownscale
            ? settings
            : settings with
            {
                SmartDownscaleThreshold = null,
                SmartDownscaleFactor = null,
            };
}
