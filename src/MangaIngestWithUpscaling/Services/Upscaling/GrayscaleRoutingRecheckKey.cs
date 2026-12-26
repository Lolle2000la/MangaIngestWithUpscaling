using System.Globalization;

namespace MangaIngestWithUpscaling.Services.Upscaling;

/// <summary>
/// Builds the check key that identifies a grayscale-routing recheck strategy. A chapter's stamp is
/// only reusable while its stored <c>CheckKey</c> matches the current one, so changing the key
/// re-arms every chapter for a fresh scan.
/// </summary>
public static class GrayscaleRoutingRecheckKey
{
    /// <summary>
    /// Version of the detection strategy encoded in the key. Bump this whenever the detection
    /// strategy changes — including the old-vs-fixed fallback used for WebP/AVIF headers — so every
    /// chapter is re-armed: a stamp written under the old strategy must not suppress a recheck that
    /// could now reach a different conclusion.
    /// </summary>
    public const int AlgorithmVersion = 1;

    /// <summary>
    /// Builds the check key for the given grayscale detection threshold. The threshold is part of the
    /// key because it changes the classification: a page that is grayscale under one threshold may be
    /// colour under another, so a stamp produced under a different threshold must not be reused. The
    /// threshold is rendered with the round-trip ("R") format and the invariant culture so the
    /// configuration representation cannot drift — a locale-specific decimal separator would otherwise
    /// produce different keys for the same value.
    /// </summary>
    public static string Build(double threshold) =>
        $"grayscale-routing:v{AlgorithmVersion}:t{threshold.ToString("R", CultureInfo.InvariantCulture)}";
}
