using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Services.Upscaling.LegacyColorRepair;

namespace MangaIngestWithUpscaling.Data.LibraryManagement;

/// <summary>
/// Durable per-page outcome of the one-time legacy color-routing repair fallback, keyed by the
/// page's zero-based position. One row per repaired (or analyzed) page of a chapter, and the row's
/// lifecycle is the chapter's: deleting a chapter cascade-deletes its repair pages.
/// <para>
/// <see cref="Outcome" /> and <see cref="QualityProvenance" /> are stored as non-null ints
/// (their <c>Unknown</c> member is a meaningful stored value, like
/// <see cref="ChapterLegacyColorRepairState.Status" />), while <see cref="ScaleFactor" /> and
/// <see cref="CompressionFormat" /> follow the <see cref="ChapterPageUpscale" /> rule: DB
/// <c>NULL</c> means unknown. See the tolerant converters in <see cref="ApplicationDbContext" />.
/// </para>
/// <para>
/// No <c>IHas*</c> timestamps: <see cref="UpdatedAtUtc" /> is a semantic timestamp (when the page
/// row last changed), not a row-modification stamp.
/// </para>
/// </summary>
public class ChapterLegacyColorRepairPage
{
    /// <summary>Owning chapter; cascade-deleted with it.</summary>
    public int ChapterId { get; set; }

    public Chapter Chapter { get; set; } = null!;

    /// <summary>Zero-based position of the page within the chapter.</summary>
    public int PageIndex { get; set; }

    /// <summary>
    /// Relative archive entry name of the source page this row describes, or <c>null</c> when
    /// unknown. Normalized like <see cref="ChapterPageUpscale.SourceEntryName" />; no length cap.
    /// </summary>
    public string? SourceEntryName { get; set; }

    /// <summary>
    /// Relative archive entry name of the page the repair produced (or left untouched), or
    /// <c>null</c> when unknown. No length cap.
    /// </summary>
    public string? OutputEntryName { get; set; }

    /// <summary>
    /// What the repair did to this page. Stored as a non-null int: <c>Unknown</c> is a meaningful
    /// stored value; an undefined stored number reads back as <c>Unknown</c>.
    /// </summary>
    public LegacyColorRepairPageOutcome Outcome { get; set; } =
        LegacyColorRepairPageOutcome.Unknown;

    /// <summary>Whether the source page was detected as grayscale, <c>null</c> when unknown.</summary>
    public bool? SourceIsGrayscale { get; set; }

    /// <summary>Grayscale score of the source page, <c>null</c> when not computed.</summary>
    public double? SourceGrayscaleScore { get; set; }

    /// <summary>Whether the output page is grayscale, <c>null</c> when unknown.</summary>
    public bool? OutputIsGrayscale { get; set; }

    /// <summary>Grayscale score of the output page, <c>null</c> when not computed.</summary>
    public double? OutputGrayscaleScore { get; set; }

    /// <summary>
    /// The profile's scale factor when known; <c>null</c> when unknown.
    /// <see cref="ScaleFactor.Unknown" /> (0) is persisted as DB <c>NULL</c>, never as 0 — the same
    /// rule as <see cref="ChapterPageUpscale.ScaleFactor" />.
    /// </summary>
    public ScaleFactor? ScaleFactor { get; set; }

    /// <summary>The configured max dimension when one was selected, else <c>null</c>.</summary>
    public int? MaxDimension { get; set; }

    /// <summary>Whether smart downscale was enabled for the repair, <c>null</c> when unknown.</summary>
    public bool? EnableSmartDownscale { get; set; }

    /// <summary>The smart-downscale threshold used, <c>null</c> when not applied.</summary>
    public double? SmartDownscaleThreshold { get; set; }

    /// <summary>The smart-downscale factor applied, <c>null</c> when none applied.</summary>
    public double? SmartDownscaleFactor { get; set; }

    /// <summary>
    /// Snapshot of the grayscale detection threshold (legacy GUI 0-24 units) the analysis ran
    /// with for this page's routing decision, <c>null</c> when unknown. Crash recovery rebuilds
    /// the forced payload from the persisted rows, so the threshold must survive with them;
    /// without it a reconciliation could only guess the current configuration's value.
    /// </summary>
    public double? GrayscaleDetectionThreshold { get; set; }

    /// <summary>
    /// The compression format the output page was (or will be) encoded with, or <c>null</c> when
    /// unknown. Unlike the enums above this enum has no Unknown member:
    /// <see cref="CompressionFormat.Avif" /> (0) is a defined value and is stored as 0, never as
    /// <c>NULL</c> — see the tolerant converter in <see cref="ApplicationDbContext" />.
    /// </summary>
    public CompressionFormat? CompressionFormat { get; set; }

    /// <summary>
    /// The encoder quality the page was (or will be) encoded with, or <c>null</c> when unknown or
    /// when the format encodes without one.
    /// </summary>
    public int? Quality { get; set; }

    /// <summary>
    /// Where the recorded quality came from. Stored as a non-null int: <c>Unknown</c> is a
    /// meaningful stored value; an undefined stored number reads back as <c>Unknown</c>.
    /// </summary>
    public LegacyColorRepairQualityProvenance QualityProvenance { get; set; } =
        LegacyColorRepairQualityProvenance.Unknown;

    /// <summary>UTC instant the row last changed, in UTC.</summary>
    public DateTime? UpdatedAtUtc { get; set; }

    /// <summary>Why this page's repair failed, when it did.</summary>
    public string? FailureMessage { get; set; }
}
