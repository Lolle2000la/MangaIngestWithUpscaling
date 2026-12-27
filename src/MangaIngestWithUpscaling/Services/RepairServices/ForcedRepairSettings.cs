using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Services.ImageProcessing;
using MangaIngestWithUpscaling.Shared.Services.Upscaling.LegacyColorRepair;

namespace MangaIngestWithUpscaling.Services.RepairServices;

/// <summary>
///     One page a forced repair must re-run, identified by its archive entry names. The source
///     entry pairs the page with the original archive; the output entry is the key the repair
///     merges the re-upscaled page back under. Plain mutable properties so the payload survives
///     the <see cref="System.Text.Json" /> round trip of the persisted task queue unchanged.
/// </summary>
public sealed class ForcedRepairPage
{
    /// <summary>Relative archive entry name of the source page.</summary>
    public string SourceEntryName { get; set; } = string.Empty;

    /// <summary>Relative archive entry name of the upscaled page the repair replaces.</summary>
    public string OutputEntryName { get; set; } = string.Empty;
}

/// <summary>
///     The upscaler settings a forced legacy colour-route repair runs with, plus the identity of
///     the page it was inferred for. Mirrors the shared <see cref="LegacyColorRepairSettings" />
///     record as plain mutable properties (the persisted task payload is JSON-serialized), and
///     converts back and forth between the shared form, a transient <see cref="UpscalerProfile" />
///     and <see cref="ImagePreprocessingOptions" />. Never persisted: the profile built by
///     <see cref="ToProfile" /> is a detached object with <see cref="UpscalerProfile.Id" /> 0 that
///     must not be saved.
/// </summary>
public sealed class ForcedRepairSettings
{
    /// <summary>The upscale factor the repaired pages must be produced with (1x..4x).</summary>
    public ScaleFactor ScaleFactor { get; set; }

    /// <summary>The encoding format the repaired pages must be produced with.</summary>
    public CompressionFormat CompressionFormat { get; set; }

    /// <summary>The encoder quality the repaired pages must be produced with (1..100).</summary>
    public int Quality { get; set; }

    /// <summary>The max dimension preprocessing constraint, when one applies.</summary>
    public int? MaxDimension { get; set; }

    /// <summary>Whether smart downscale is part of the repaired preprocessing.</summary>
    public bool EnableSmartDownscale { get; set; }

    /// <summary>
    ///     The smart-downscale sharpness threshold; null when smart downscale is disabled or was
    ///     not inferred.
    /// </summary>
    public double? SmartDownscaleThreshold { get; set; }

    /// <summary>
    ///     The smart-downscale factor; null when smart downscale is disabled or was not inferred.
    /// </summary>
    public double? SmartDownscaleFactor { get; set; }

    /// <summary>
    ///     Snapshot of the grayscale detection threshold the analysis ran with, so the repair
    ///     re-measures with the same routing decisions.
    /// </summary>
    public double GrayscaleDetectionThreshold { get; set; }

    /// <summary>Which authoritative source supplied <see cref="Quality" />.</summary>
    public LegacyColorRepairQualityProvenance QualityProvenance { get; set; }

    /// <summary>
    ///     The pair fingerprint the settings were inferred for; a repair whose fingerprint no
    ///     longer matches acts on stale pages.
    /// </summary>
    public string? ArchiveFingerprint { get; set; }

    /// <summary>Adapts the shared analysis record to the task payload shape.</summary>
    public static ForcedRepairSettings FromLegacy(
        LegacyColorRepairSettings legacy,
        string? archiveFingerprint
    ) =>
        new()
        {
            ScaleFactor = legacy.ScaleFactor,
            CompressionFormat = legacy.CompressionFormat,
            Quality = legacy.Quality,
            MaxDimension = legacy.MaxDimension,
            EnableSmartDownscale = legacy.EnableSmartDownscale,
            SmartDownscaleThreshold = legacy.SmartDownscaleThreshold,
            SmartDownscaleFactor = legacy.SmartDownscaleFactor,
            GrayscaleDetectionThreshold = legacy.GrayscaleDetectionThreshold,
            QualityProvenance = legacy.QualityProvenance,
            ArchiveFingerprint = archiveFingerprint,
        };

    /// <summary>Adapts the task payload back to the shared analysis record.</summary>
    public LegacyColorRepairSettings ToLegacy() =>
        new()
        {
            ScaleFactor = ScaleFactor,
            CompressionFormat = CompressionFormat,
            Quality = Quality,
            MaxDimension = MaxDimension,
            EnableSmartDownscale = EnableSmartDownscale,
            SmartDownscaleThreshold = SmartDownscaleThreshold,
            SmartDownscaleFactor = SmartDownscaleFactor,
            GrayscaleDetectionThreshold = GrayscaleDetectionThreshold,
            QualityProvenance = QualityProvenance,
        };

    /// <summary>
    ///     Builds the detached, transient profile the forced repair upscales with. Id 0 and the
    ///     fixed name mark it as never-persisted; saving it would corrupt the profile table.
    /// </summary>
    public UpscalerProfile ToProfile() =>
        new()
        {
            Id = 0,
            Name = "Legacy color-route repair",
            UpscalerMethod = UpscalerMethod.MangaJaNai,
            ScalingFactor = ScaleFactor,
            CompressionFormat = CompressionFormat,
            Quality = Quality,
        };

    /// <summary>
    ///     Builds the preprocessing options the forced repair's upscaler run applies. The
    ///     conversion rules are deliberately empty: the repair must reproduce the legacy encoding
    ///     of each page, not convert formats before upscaling.
    /// </summary>
    public ImagePreprocessingOptions ToPreprocessingOptions() =>
        new()
        {
            MaxDimension = MaxDimension,
            FormatConversionRules = [],
            EnableSmartDownscale = EnableSmartDownscale,
            SmartDownscaleThreshold = SmartDownscaleThreshold ?? 15.0,
            SmartDownscaleFactor = SmartDownscaleFactor ?? 0.75,
            GrayscaleDetectionThreshold = GrayscaleDetectionThreshold,
        };

    /// <summary>
    ///     Validates every field against the ranges the repair pipeline enforces, so a corrupted
    ///     or hand-edited payload fails before any archive is touched.
    /// </summary>
    /// <param name="error">The first violation, or null when the settings are valid.</param>
    /// <returns>True when every field is within its valid range.</returns>
    public bool TryValidate(out string? error)
    {
        if (ScaleFactor is < ScaleFactor.OneX or > ScaleFactor.FourX)
        {
            error = $"scale factor {ScaleFactor} is outside the valid 1x..4x range";
            return false;
        }

        if (!Enum.IsDefined(CompressionFormat))
        {
            error = $"compression format {(int)CompressionFormat} is not a defined format";
            return false;
        }

        if (Quality is < 1 or > 100)
        {
            error = $"quality {Quality} is outside the valid 1..100 range";
            return false;
        }

        if (EnableSmartDownscale)
        {
            if (
                SmartDownscaleThreshold is not double threshold
                || !double.IsFinite(threshold)
                || threshold <= 0
            )
            {
                error =
                    "smart downscale is enabled but the threshold is missing, non-finite or not positive";
                return false;
            }

            if (
                SmartDownscaleFactor is not double factor
                || !double.IsFinite(factor)
                || factor is <= 0 or >= 1
            )
            {
                error =
                    "smart downscale is enabled but the factor is missing, non-finite or outside (0, 1)";
                return false;
            }
        }

        if (
            !double.IsFinite(GrayscaleDetectionThreshold)
            || GrayscaleDetectionThreshold < UpscalerConfig.MinGrayscaleDetectionThreshold
            || GrayscaleDetectionThreshold > UpscalerConfig.MaxGrayscaleDetectionThreshold
        )
        {
            error =
                $"grayscale detection threshold {GrayscaleDetectionThreshold} is outside the valid "
                + $"{UpscalerConfig.MinGrayscaleDetectionThreshold}..{UpscalerConfig.MaxGrayscaleDetectionThreshold} range";
            return false;
        }

        if (string.IsNullOrWhiteSpace(ArchiveFingerprint))
        {
            error = "the archive fingerprint is missing";
            return false;
        }

        error = null;
        return true;
    }
}
