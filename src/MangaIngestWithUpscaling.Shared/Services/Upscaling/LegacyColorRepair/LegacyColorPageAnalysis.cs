namespace MangaIngestWithUpscaling.Shared.Services.Upscaling.LegacyColorRepair;

/// <summary>
///     The analysis of one paired page: the grayscale verdicts on both sides of the pair, the
///     inferred settings when the page is suspect and the inference pinned them down uniquely,
///     and a machine-readable reason otherwise.
/// </summary>
public sealed record LegacyColorPageAnalysis
{
    /// <summary>Zero-based position of the page within the chapter.</summary>
    public int PageIndex { get; init; }

    /// <summary>The source archive entry the page was paired with.</summary>
    public string SourceEntryName { get; init; } = string.Empty;

    /// <summary>The upscaled archive entry the page was paired with.</summary>
    public string OutputEntryName { get; init; } = string.Empty;

    /// <summary>The verdict for this page.</summary>
    public LegacyColorRepairPageOutcome Outcome { get; init; }

    /// <summary>
    ///     The source page's grayscale verdict, or null when the source was not decoded (never —
    ///     every paired page is decoded; the field exists for forward compatibility).
    /// </summary>
    public bool? SourceIsGrayscale { get; init; }

    /// <summary>The source page's area-averaged channel-divergence score.</summary>
    public double? SourceGrayscaleScore { get; init; }

    /// <summary>
    ///     The upscaled page's grayscale verdict, or null when the output was not decoded (a
    ///     colour source resolves to <see cref="LegacyColorRepairPageOutcome.Clean" /> without
    ///     decoding the output).
    /// </summary>
    public bool? OutputIsGrayscale { get; init; }

    /// <summary>The upscaled page's area-averaged channel-divergence score.</summary>
    public double? OutputGrayscaleScore { get; init; }

    /// <summary>
    ///     The settings inferred for a suspect page, set only when exactly one distinct candidate
    ///     explained the observed geometry.
    /// </summary>
    public LegacyColorRepairSettings? InferredSettings { get; init; }

    /// <summary>
    ///     A machine-readable reason code for non-clean outcomes (e.g. "source grayscale
    ///     borderline", "multiple settings candidate matches"), null otherwise.
    /// </summary>
    public string? Detail { get; init; }
}

/// <summary>
///     The whole-chapter result of the one-time legacy colour-routing repair analysis.
/// </summary>
public sealed record LegacyColorRepairAnalysisResult
{
    /// <summary>
    ///     True when the upscaled archive already carries per-page metadata (a v2 marker): the
    ///     one-time repair has nothing to analyse and the caller skips it.
    /// </summary>
    public bool AlreadyHasPageMetadata { get; init; }

    /// <summary>
    ///     True when the source and upscaled archives could not be paired safely;
    ///     <see cref="Pages" /> is then empty and <see cref="PairingFailureReason" /> explains.
    /// </summary>
    public bool PairingFailed { get; init; }

    /// <summary>The reason the pairing was rejected, when <see cref="PairingFailed" />.</summary>
    public string? PairingFailureReason { get; init; }

    /// <summary>One entry per paired page, in page-index order.</summary>
    public IReadOnlyList<LegacyColorPageAnalysis> Pages { get; init; } = [];

    /// <summary>
    ///     The single distinct settings value shared by every <see cref="LegacyColorRepairPageOutcome.SuspectSettingsInferred" />
    ///     page, or null when there are none or the inferred pages disagree (in which case those
    ///     pages were downgraded to <see cref="LegacyColorRepairPageOutcome.SuspectSettingsUnknown" />).
    /// </summary>
    public LegacyColorRepairSettings? ChapterSettings { get; init; }

    /// <summary>
    ///     The pages a repair run should consider: every suspect page, whether its settings were
    ///     inferred or not (an unknown-settings page still needs re-running, just not with
    ///     inferred settings).
    /// </summary>
    public IReadOnlyList<LegacyColorPageAnalysis> SuspectPages =>
        [
            .. Pages.Where(page =>
                page.Outcome
                    is LegacyColorRepairPageOutcome.SuspectSettingsInferred
                        or LegacyColorRepairPageOutcome.SuspectSettingsUnknown
            ),
        ];
}
