namespace MangaIngestWithUpscaling.Shared.Services.Upscaling.LegacyColorRepair;

/// <summary>
///     The per-page outcome of the one-time legacy colour-routing repair analysis (and of the
///     repair run that may later act on it). The numeric values are part of the persisted
///     repair-state shape the Data project stores, so they are frozen: existing members keep
///     their exact values.
/// </summary>
public enum LegacyColorRepairPageOutcome
{
    /// <summary>The analysis has not produced a verdict for this page yet.</summary>
    Unknown = 0,

    /// <summary>
    ///     The page's routing is correct: a colour source, or a grayscale source whose upscaled
    ///     page is still grayscale (compression noise inside the detection deadband included).
    /// </summary>
    Clean = 1,

    /// <summary>
    ///     The page is suspect (a confidently grayscale source whose output carries real chroma)
    ///     and the settings that produced it were inferred uniquely from the legacy marker, the
    ///     chapter profile and the deterministic preprocessing geometry.
    /// </summary>
    SuspectSettingsInferred = 2,

    /// <summary>
    ///     The page is suspect but the settings could not be pinned down: no candidate, more than
    ///     one distinct candidate, or a marker conflict. <see cref="LegacyColorPageAnalysis.Detail" />
    ///     carries the reason code.
    /// </summary>
    SuspectSettingsUnknown = 3,

    /// <summary>The page has been queued for re-upscaling with the repaired settings.</summary>
    Queued = 4,

    /// <summary>The page has been re-upscaled successfully.</summary>
    Repaired = 5,

    /// <summary>The repair of this page failed.</summary>
    Failed = 6,
}

/// <summary>
///     Where the quality value of an inferred legacy setting came from. Never estimated from the
///     encoded bits: only the three authoritative sources below can supply a quality.
/// </summary>
public enum LegacyColorRepairQualityProvenance
{
    /// <summary>No quality could be attributed.</summary>
    Unknown = 0,

    /// <summary>The legacy marker's root profile supplied the quality.</summary>
    MarkerRoot = 1,

    /// <summary>The chapter's upscaler profile supplied the quality.</summary>
    ChapterProfile = 2,

    /// <summary>
    ///     The format's default quality applied (Jpg/Webp/Avif 95, Png 100) because neither the
    ///     marker root nor the chapter profile could supply one for the output format.
    /// </summary>
    FormatDefault = 3,
}

/// <summary>
///     The machine-readable reason codes <see cref="LegacyColorPageAnalysis.Detail" /> and
///     <see cref="LegacyColorRepairAnalysisResult.PairingFailureReason" /> carry. The strings
///     are part of the persisted repair-state shape, so they are frozen constants rather than
///     inline literals.
/// </summary>
public static class LegacyColorRepairDetailCodes
{
    /// <summary>
    ///     The source page's grayscale score sits too close to the decision boundary — a
    ///     grayscale score within the margin below it, or a colour score within the margin above
    ///     it — so neither routing direction is a trustworthy verdict.
    /// </summary>
    public const string SourceGrayscaleBorderline = "source grayscale borderline";

    /// <summary>The upscaled page carries chroma, but too little of it to be confident.</summary>
    public const string OutputChromaBorderline = "output chroma borderline";

    /// <summary>No candidate setting explained the observed output geometry.</summary>
    public const string NoSettingsCandidate = "no settings candidate matched";

    /// <summary>More than one distinct candidate setting explained the observed output geometry.</summary>
    public const string MultipleSettingsCandidates = "multiple settings candidate matches";

    /// <summary>The legacy marker's root scale is outside the valid 1x..4x range.</summary>
    public const string MarkerScaleInvalid = "marker scale invalid";

    /// <summary>The legacy marker's root format contradicts the output pages' format.</summary>
    public const string MarkerFormatConflict = "marker format conflict";

    /// <summary>The output pages' extension does not map to a known compression format.</summary>
    public const string OutputFormatUnknown = "output format unknown";

    /// <summary>Suspect pages inferred different settings, so no chapter-level repair can be derived.</summary>
    public const string MixedInferredSettings = "mixed inferred settings across pages";
}
