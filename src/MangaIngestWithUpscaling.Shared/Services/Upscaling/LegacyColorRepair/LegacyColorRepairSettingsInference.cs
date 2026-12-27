using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Services.ImageProcessing;
using NetVips;

namespace MangaIngestWithUpscaling.Shared.Services.Upscaling.LegacyColorRepair;

/// <summary>
///     The three root profile fields a legacy (pages-less) <c>upscaler.json</c> marker can supply
///     to the settings inference.
/// </summary>
/// <param name="Scale">The marker root's stored scale integer; validity is the caller's decision.</param>
/// <param name="CompressionFormat">The marker root's compression format.</param>
/// <param name="Quality">The marker root's quality; never estimated from encoded bits.</param>
internal sealed record LegacyColorRepairMarkerRoot(
    int Scale,
    CompressionFormat CompressionFormat,
    int Quality
);

/// <summary>
///     Re-derives the upscaler settings a legacy run applied to one suspect page, or refuses: the
///     inference only ever confirms a setting when exactly one canonical candidate explains the
///     observed output geometry, and reports an ambiguity instead of picking a winner. The
///     geometry math is the shipped C# preprocessing math
///     (<see cref="ImageResizeService.ProcessImage" /> via
///     <see cref="ImageResizeService.PredictPreprocessedDimensions" />); the legacy Python
///     converter's checkout is not available here, so smart downscale and max dimension are C#
///     feature candidates, not verified claims about the legacy tool.
/// </summary>
internal static class LegacyColorRepairSettingsInference
{
    // The legacy defaults the canonicalization falls back to: the GUI's stock smart-downscale
    // threshold and factor.
    private const double DefaultSmartDownscaleThreshold = 15.0;
    private const double DefaultSmartDownscaleFactor = 0.75;

    /// <summary>
    ///     Infers the settings for one suspect page: the source and the already-decoded upscaled
    ///     output, the output's encoding format, the scale candidates to consider (the marker root
    ///     scale when the marker is valid, otherwise 1x..4x), the optional marker root and chapter
    ///     profile the quality may come from, and the configuration whose smart-downscale values
    ///     join the candidate sets and whose grayscale threshold is snapshotted.
    /// </summary>
    /// <returns>
    ///     The single canonical setting when exactly one candidate explained the geometry,
    ///     otherwise null plus a machine-readable reason code.
    /// </returns>
    internal static (LegacyColorRepairSettings? Settings, string? Detail) InferSettings(
        Image sourceImage,
        Image outputImage,
        CompressionFormat outputFormat,
        int[] scaleCandidates,
        LegacyColorRepairMarkerRoot? markerRoot,
        UpscalerProfile? chapterProfile,
        UpscalerConfig config,
        CancellationToken cancellationToken
    )
    {
        int outputWidth = outputImage.Width;
        int outputHeight = outputImage.Height;

        // Sharpness and the FFT cliff are properties of the source page, not of any candidate
        // option set: measure each once. The FFT only matters when at least one candidate
        // threshold could trigger on this page — a threshold that does not trigger cannot
        // explain any downscale geometry — i.e. when the sharpness is below the largest
        // candidate threshold.
        double sharpness = ImageResizeService.ComputeSharpness(sourceImage);
        double? fftFactor =
            sharpness < MaxCandidateThreshold(config)
                ? ImageResizeService.ComputeFftFactor(sourceImage, cancellationToken)
                : null;

        var matched = new List<MatchedCandidate>();
        foreach (int scale in scaleCandidates)
        {
            foreach (
                (bool smartEnabled, double? threshold, double? factor) in SmartDownscaleCandidates(
                    config,
                    sharpness
                )
            )
            {
                // The unconstrained prediction is computed once per (scale, smart) pair: it is a
                // candidate in its own right and the reference a constrained candidate has to
                // differ from to be worth keeping.
                var unconstrained = Predict(
                    sourceImage,
                    null,
                    smartEnabled,
                    threshold,
                    factor,
                    sharpness,
                    fftFactor
                );

                bool unconstrainedMatched = MatchesOutput(
                    unconstrained,
                    scale,
                    outputWidth,
                    outputHeight
                );
                if (unconstrainedMatched)
                {
                    matched.Add(
                        new MatchedCandidate(
                            scale,
                            null,
                            smartEnabled,
                            threshold,
                            factor,
                            unconstrained.AppliedSmartFactor
                        )
                    );
                }

                foreach (
                    int maxDimension in MaxDimensionCandidates(sourceImage, outputImage, scale)
                )
                {
                    var prediction = Predict(
                        sourceImage,
                        maxDimension,
                        smartEnabled,
                        threshold,
                        factor,
                        sharpness,
                        fftFactor
                    );
                    if (!MatchesOutput(prediction, scale, outputWidth, outputHeight))
                    {
                        continue;
                    }

                    // A constrained candidate whose prediction lands within the match tolerance
                    // of the unconstrained one explains the geometry no differently — but only
                    // while the unconstrained one actually matches the output: then the
                    // unconstrained setting already accounts for it and the neighbour is dropped
                    // instead of manufacturing a second, spurious explanation (a 1px neighbour
                    // of the source size cannot make a unique inference ambiguous). When the
                    // unconstrained prediction misses the output, the constrained candidate is
                    // the geometry's only explanation and must be kept.
                    if (
                        unconstrainedMatched
                        && Math.Abs(prediction.Width - unconstrained.Width) <= 1
                        && Math.Abs(prediction.Height - unconstrained.Height) <= 1
                    )
                    {
                        continue;
                    }

                    matched.Add(
                        new MatchedCandidate(
                            scale,
                            maxDimension,
                            smartEnabled,
                            threshold,
                            factor,
                            prediction.AppliedSmartFactor
                        )
                    );
                }
            }
        }

        if (matched.Count == 0)
        {
            return (null, LegacyColorRepairDetailCodes.NoSettingsCandidate);
        }

        var (quality, provenance) = InferQuality(outputFormat, markerRoot, chapterProfile);

        // Candidates that differ only in values the geometry cannot distinguish collapse onto
        // one canonical setting; anything else stays distinct, and more than one distinct
        // setting is an ambiguity the analyzer must not resolve by guessing.
        List<LegacyColorRepairSettings> distinct =
        [
            .. matched
                .Select(candidate =>
                    Canonicalize(
                        candidate,
                        sourceImage,
                        config,
                        sharpness,
                        fftFactor,
                        outputFormat,
                        quality,
                        provenance
                    )
                )
                .Distinct(),
        ];

        return distinct.Count == 1
            ? (distinct[0], null)
            : (null, LegacyColorRepairDetailCodes.MultipleSettingsCandidates);
    }

    /// <summary>
    ///     The constrained max-dimension candidates for one scale: the integers around the
    ///     preprocessed longest side the output implies — the legacy constraint must be an
    ///     integer, and the division that recovers it rounds, so the neighbour band is searched.
    ///     A constraint is only a candidate when the source actually exceeds it: one the source
    ///     already satisfies is indistinguishable from no constraint. The unconstrained option
    ///     is not part of this set — the caller predicts it once per (scale, smart) pair.
    /// </summary>
    private static List<int> MaxDimensionCandidates(Image sourceImage, Image outputImage, int scale)
    {
        var candidates = new List<int>();

        int sourceLongestSide = Math.Max(sourceImage.Width, sourceImage.Height);
        double preprocessedLongestSide =
            Math.Max(outputImage.Width, outputImage.Height) / (double)scale;
        int centre = (int)Math.Round(preprocessedLongestSide);

        foreach (int candidate in new[] { centre - 1, centre, centre + 1 })
        {
            if (candidate > 0 && sourceLongestSide > candidate)
            {
                candidates.Add(candidate);
            }
        }

        return candidates;
    }

    /// <summary>
    ///     The predicted preprocessing geometry for one candidate option set, through the same
    ///     <see cref="ImageResizeService.PredictPreprocessedDimensions" /> math the shipped
    ///     preprocessing runs.
    /// </summary>
    private static (int Width, int Height, double? AppliedSmartFactor) Predict(
        Image sourceImage,
        int? maxDimension,
        bool smartEnabled,
        double? threshold,
        double? factor,
        double sharpness,
        double? fftFactor
    )
    {
        var prediction = ImageResizeService.PredictPreprocessedDimensions(
            sourceImage,
            new ImagePreprocessingOptions
            {
                MaxDimension = maxDimension,
                EnableSmartDownscale = smartEnabled,
                SmartDownscaleThreshold = threshold ?? 0.0,
                SmartDownscaleFactor = factor ?? 0.0,
            },
            sharpness,
            fftFactor
        );

        return (prediction.Width, prediction.Height, prediction.AppliedSmartDownscaleFactor);
    }

    /// <summary>
    ///     Whether a predicted preprocessing geometry explains the observed output: the legacy
    ///     output dimensions are the prediction multiplied by the upscale factor, rounded by the
    ///     encoder, so a candidate matches within one pixel per axis.
    /// </summary>
    private static bool MatchesOutput(
        (int Width, int Height, double? AppliedSmartFactor) prediction,
        int scale,
        int outputWidth,
        int outputHeight
    ) =>
        Math.Abs(prediction.Width * scale - outputWidth) <= 1
        && Math.Abs(prediction.Height * scale - outputHeight) <= 1;

    /// <summary>
    ///     The smart-downscale candidates: disabled, plus enabled for every threshold that
    ///     triggers on this page crossed with the usable factors. A threshold that does not
    ///     trigger cannot explain any geometry this page shows, and an enabled setting whose
    ///     threshold never triggers is geometrically indistinguishable from the disabled one —
    ///     so only triggering thresholds join the candidate set.
    /// </summary>
    private static IEnumerable<(
        bool Enabled,
        double? Threshold,
        double? Factor
    )> SmartDownscaleCandidates(UpscalerConfig config, double sharpness)
    {
        yield return (false, null, null);

        foreach (double threshold in CandidateThresholds(config))
        {
            if (sharpness >= threshold)
            {
                continue;
            }

            foreach (double factor in CandidateFactors(config))
            {
                yield return (true, threshold, factor);
            }
        }
    }

    /// <summary>
    ///     The distinct candidate thresholds: the legacy GUI's known thresholds plus the
    ///     configured one, finite and positive, deduplicated (the stock default usually is).
    /// </summary>
    private static List<double> CandidateThresholds(UpscalerConfig config)
    {
        var values = new List<double>();
        foreach (double candidate in new[] { 15.0, config.SmartDownscaleThreshold, 5.0, 30.0 })
        {
            if (double.IsFinite(candidate) && candidate > 0 && !values.Contains(candidate))
            {
                values.Add(candidate);
            }
        }

        return values;
    }

    private static double MaxCandidateThreshold(UpscalerConfig config) =>
        CandidateThresholds(config).Max();

    /// <summary>The distinct usable candidate factors: finite and strictly inside (0, 1).</summary>
    private static List<double> CandidateFactors(UpscalerConfig config)
    {
        var values = new List<double>();
        foreach (double candidate in new[] { 0.75, config.SmartDownscaleFactor, 0.5 })
        {
            if (IsValidFactor(candidate) && !values.Contains(candidate))
            {
                values.Add(candidate);
            }
        }

        return values;
    }

    private static bool IsValidFactor(double factor) =>
        double.IsFinite(factor) && factor > 0 && factor < 1;

    /// <summary>
    ///     The quality and its provenance, in the authoritative order: the marker root when it
    ///     carries a usable quality for this format, else the chapter profile's, else the
    ///     format's default. Never estimated from the encoded bits.
    /// </summary>
    private static (int Quality, LegacyColorRepairQualityProvenance Provenance) InferQuality(
        CompressionFormat outputFormat,
        LegacyColorRepairMarkerRoot? markerRoot,
        UpscalerProfile? chapterProfile
    )
    {
        if (
            markerRoot is not null
            && markerRoot.Quality is >= 1 and <= 100
            && markerRoot.CompressionFormat == outputFormat
        )
        {
            return (markerRoot.Quality, LegacyColorRepairQualityProvenance.MarkerRoot);
        }

        if (
            chapterProfile is not null
            && chapterProfile.Quality is >= 1 and <= 100
            && chapterProfile.CompressionFormat == outputFormat
        )
        {
            return (chapterProfile.Quality, LegacyColorRepairQualityProvenance.ChapterProfile);
        }

        return (
            outputFormat == CompressionFormat.Png ? 100 : 95,
            LegacyColorRepairQualityProvenance.FormatDefault
        );
    }

    /// <summary>
    ///     The canonical form of one matched candidate: values the geometry cannot distinguish
    ///     are replaced by the representative a re-run would use.
    /// </summary>
    private static LegacyColorRepairSettings Canonicalize(
        MatchedCandidate candidate,
        Image sourceImage,
        UpscalerConfig config,
        double sharpness,
        double? fftFactor,
        CompressionFormat outputFormat,
        int quality,
        LegacyColorRepairQualityProvenance provenance
    )
    {
        int? maxDimension = candidate.MaxDimension;
        double? threshold = candidate.SmartThreshold;
        double? factor = candidate.SmartFactor;

        bool triggered =
            candidate.SmartEnabled && candidate.SmartThreshold is double t && sharpness < t;

        if (triggered)
        {
            // Once it triggers, the threshold value only enters the geometry as a boolean, so
            // every matching threshold represents the same decision: collapse them onto the
            // configured value when it would also trigger on this page, the legacy default
            // otherwise. A re-run with the canonical setting reaches the same trigger.
            double configThreshold = config.SmartDownscaleThreshold;
            threshold =
                double.IsFinite(configThreshold)
                && configThreshold > 0
                && sharpness < configThreshold
                    ? configThreshold
                    : DefaultSmartDownscaleThreshold;

            // When the FFT cliff supplied the applied factor, the candidate's own factor was
            // overridden and carries no information; collapse onto the configured value when
            // it is a usable factor, the legacy default otherwise. The re-run recomputes the
            // same FFT cliff from the same source page.
            if (fftFactor.HasValue)
            {
                factor = IsValidFactor(config.SmartDownscaleFactor)
                    ? config.SmartDownscaleFactor
                    : DefaultSmartDownscaleFactor;
            }

            // A max dimension that does not bind beyond the applied smart-downscale factor is
            // indistinguishable from no constraint at all.
            if (
                candidate.MaxDimension is int appliedMaxDimension
                && candidate.AppliedSmartFactor is double appliedSmart
                && MaxDimensionScale(sourceImage, appliedMaxDimension) >= appliedSmart
            )
            {
                maxDimension = null;
            }
        }

        return new LegacyColorRepairSettings
        {
            ScaleFactor = (ScaleFactor)candidate.Scale,
            CompressionFormat = outputFormat,
            Quality = quality,
            MaxDimension = maxDimension,
            EnableSmartDownscale = candidate.SmartEnabled,
            SmartDownscaleThreshold = candidate.SmartEnabled ? threshold : null,
            SmartDownscaleFactor = candidate.SmartEnabled ? factor : null,
            GrayscaleDetectionThreshold = config.GrayscaleDetectionThreshold,
            QualityProvenance = provenance,
        };
    }

    /// <summary>
    ///     The scale factor a max dimension of <paramref name="maxDimension" /> alone would
    ///     apply to <paramref name="sourceImage" /> — the same
    ///     <see cref="ImageResizeService.CalculateNewDimensions" /> math
    ///     <see cref="ImageResizeService.ProcessImage" /> uses.
    /// </summary>
    private static double MaxDimensionScale(Image sourceImage, int maxDimension)
    {
        if (sourceImage.Width <= maxDimension && sourceImage.Height <= maxDimension)
        {
            return 1.0;
        }

        var (newWidth, _) = ImageResizeService.CalculateNewDimensions(
            sourceImage.Width,
            sourceImage.Height,
            maxDimension
        );
        return (double)newWidth / sourceImage.Width;
    }

    /// <summary>One candidate option set whose predicted geometry matched the observed output.</summary>
    /// <param name="Scale">The upscale factor this candidate assumes.</param>
    /// <param name="MaxDimension">The max-dimension constraint, null for none.</param>
    /// <param name="SmartEnabled">Whether smart downscale was enabled for this candidate.</param>
    /// <param name="SmartThreshold">The candidate threshold, null when disabled.</param>
    /// <param name="SmartFactor">The candidate factor, null when disabled.</param>
    /// <param name="AppliedSmartFactor">
    ///     The smart-downscale factor the geometry prediction applied, null when smart
    ///     downscale did not trigger.
    /// </param>
    private sealed record MatchedCandidate(
        int Scale,
        int? MaxDimension,
        bool SmartEnabled,
        double? SmartThreshold,
        double? SmartFactor,
        double? AppliedSmartFactor
    );
}
