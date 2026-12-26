using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using MangaIngestWithUpscaling.Data.LibraryManagement;

namespace MangaIngestWithUpscaling.Data.Analysis;

/// <summary>
/// Terminal or in-progress state of the per-chapter grayscale-routing recheck, recorded so a
/// completed recheck is not repeated until its <c>CheckKey</c> changes.
/// </summary>
public enum GrayscaleRoutingRecheckOutcome
{
    /// <summary>
    /// In-progress claim written while a recheck scans the chapter and claims the current key; a
    /// stale claim means a previous recheck died mid-run.
    /// </summary>
    Claimed = 0,

    /// <summary>
    /// The fixed classifier found no wrongly color-routed page.
    /// </summary>
    Clean = 1,

    /// <summary>
    /// A forced <c>RepairUpscaleTask</c> was enqueued to re-route the affected pages.
    /// </summary>
    RepairScheduled = 2,

    /// <summary>
    /// No usable upscaler profile, so no repair could be scheduled; the scan is still stamped to
    /// avoid repeated expensive scans while the profile situation is unchanged.
    /// </summary>
    SkippedNoProfile = 3,
}

/// <summary>
/// Durable stamp of the last grayscale-routing recheck for one chapter. One row per chapter: the
/// <see cref="ChapterId"/> key doubles as both the primary key and the foreign key, so writing a
/// stamp is a single upsert on the chapter key.
/// </summary>
public class ChapterGrayscaleRoutingRecheck
{
    /// <summary>
    /// Upper bound for <see cref="CheckKey"/>: it is a short classifier/strategy fingerprint, so a
    /// modest cap keeps the index on <see cref="CheckKey"/> small.
    /// </summary>
    public const int MaxCheckKeyLength = 128;

    /// <summary>
    /// Upper bound for <see cref="Message"/>: a human-readable recheck summary, not a full error
    /// dump, so the row stays small.
    /// </summary>
    public const int MaxMessageLength = 500;

    /// <summary>
    /// The rechecked chapter. Both the primary key and the foreign key, assigned by the application
    /// (one stamp per chapter), so the key is <c>ValueGeneratedNever</c> via fluent mapping.
    /// </summary>
    [Key]
    public int ChapterId { get; set; }

    [ForeignKey(nameof(ChapterId))]
    public Chapter Chapter { get; set; } = null!;

    /// <summary>
    /// Identity of the recheck that produced this stamp (classifier version and strategy inputs).
    /// A stamp is only reusable while the key matches.
    /// </summary>
    [MaxLength(MaxCheckKeyLength)]
    public string CheckKey { get; set; } = string.Empty;

    /// <summary>
    /// Human-readable summary of the recheck result, truncated to <see cref="MaxMessageLength"/>.
    /// </summary>
    [MaxLength(MaxMessageLength)]
    public string? Message { get; set; }

    public GrayscaleRoutingRecheckOutcome Outcome { get; set; }

    /// <summary>
    /// When this stamp was written (UTC). Set manually, never auto-managed: <see cref="CheckedAt"/>
    /// is part of the claim/staleness protocol (a stale <see cref="GrayscaleRoutingRecheckOutcome.Claimed"/>
    /// claim is detected by comparing against it), so every transition writes it explicitly rather
    /// than letting timestamp plumbing overwrite it.
    /// </summary>
    public DateTime CheckedAt { get; set; }
}
