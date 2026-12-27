namespace MangaIngestWithUpscaling.Data.LibraryManagement;

/// <summary>
/// Progress of the one-time legacy color-routing repair fallback for a chapter. One row per
/// chapter (the primary key is the chapter id).
/// </summary>
public enum ChapterLegacyColorRepairStatus
{
    /// <summary>No repair decision recorded yet (also the fallback for undefined stored numbers).</summary>
    Unknown = 0,

    /// <summary>A worker claimed the chapter for repair; see <see cref="ChapterLegacyColorRepairState.ClaimToken" />.</summary>
    Claimed = 1,

    /// <summary>The page-level analysis finished; the repair itself has not run yet.</summary>
    AnalysisComplete = 2,

    /// <summary>The repair ran to completion; see <see cref="ChapterLegacyColorRepairState.CompletedAtUtc" />.</summary>
    Completed = 3,

    /// <summary>The last attempt failed; see <see cref="ChapterLegacyColorRepairState.FailureCount" />.</summary>
    Failed = 4,
}

/// <summary>
/// Records, per chapter, the state of the one-time legacy color-routing repair fallback: which
/// algorithm version and archive the decision was made against, who currently holds the claim,
/// and how repeated attempts behaved. The row's lifecycle is the chapter's: deleting a chapter
/// cascade-deletes its repair state and its <see cref="ChapterLegacyColorRepairPage" /> rows.
/// <para>
/// No <c>IHas*</c> timestamps: <see cref="LastAttemptUtc" /> and friends are semantic timestamps
/// (when the repair last tried / finished this chapter), not row-modification stamps.
/// </para>
/// </summary>
public class ChapterLegacyColorRepairState
{
    /// <summary>Owning chapter; one-to-one, cascade-deleted with it.</summary>
    public int ChapterId { get; set; }

    public Chapter Chapter { get; set; } = null!;

    /// <summary>Version of the repair algorithm that produced the recorded state.</summary>
    public int AlgorithmVersion { get; set; }

    /// <summary>
    /// Fingerprint of the chapter archive the recorded state was read from (for example a hash of
    /// the archive identity), when known. A changed fingerprint invalidates the prior decision.
    /// </summary>
    public string? ArchiveFingerprint { get; set; }

    /// <summary>
    /// Current repair status. Stored as a non-null int: <see cref="ChapterLegacyColorRepairStatus.Unknown" />
    /// is a meaningful stored value here (unlike the nullable per-page enums, whose unknown is DB
    /// <c>NULL</c>).
    /// </summary>
    public ChapterLegacyColorRepairStatus Status { get; set; } =
        ChapterLegacyColorRepairStatus.Unknown;

    /// <summary>
    /// Token held by whoever claimed the chapter (<see cref="ChapterLegacyColorRepairStatus.Claimed" />),
    /// so a stale claim can be recognized and replaced.
    /// </summary>
    public string? ClaimToken { get; set; }

    /// <summary>UTC instant after which the current claim expires, when one is active.</summary>
    public DateTime? ClaimExpiresUtc { get; set; }

    /// <summary>When the repair last attempted this chapter, in UTC.</summary>
    public DateTime? LastAttemptUtc { get; set; }

    /// <summary>When the repair completed this chapter, in UTC, when it did.</summary>
    public DateTime? CompletedAtUtc { get; set; }

    /// <summary>How many consecutive attempts have failed.</summary>
    public int FailureCount { get; set; }

    /// <summary>Why the last attempt failed, when it did.</summary>
    public string? LastFailureMessage { get; set; }

    /// <summary>Human-readable summary of what the completed repair did, when it did.</summary>
    public string? ResultSummary { get; set; }
}
