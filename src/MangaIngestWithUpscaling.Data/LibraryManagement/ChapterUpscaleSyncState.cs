namespace MangaIngestWithUpscaling.Data.LibraryManagement;

/// <summary>
/// Per-chapter sync state of the legacy <c>upscaler.json</c> marker backfill. One row per chapter
/// (the primary key is the chapter id), tracking whether the chapter's marker has been read into
/// per-page rows and how repeated attempts behaved.
/// </summary>
public enum ChapterUpscaleSyncStatus
{
    /// <summary>No sync decision recorded yet (also the fallback for undefined stored numbers).</summary>
    Unknown = 0,

    /// <summary>The marker was read and its pages written to <see cref="ChapterPageUpscale" />.</summary>
    Synced = 1,

    /// <summary>The marker is a legacy-format marker; its data was migrated into per-page rows.</summary>
    LegacyMarker = 2,

    /// <summary>The chapter has no marker file, so there is nothing to backfill.</summary>
    NoMarker = 3,

    /// <summary>The marker could not be read; see <see cref="ChapterUpscaleSyncState.FailureCount" />.</summary>
    Unreadable = 4,
}

/// <summary>
/// Records, per chapter, the state of syncing its legacy upscaler marker into per-page upscale
/// rows. The row's lifecycle is the chapter's: deleting a chapter cascade-deletes its sync state,
/// while the shared <see cref="UpscaleModelFile" /> lookup outlives it.
/// <para>
/// No <c>IHas*</c> timestamps: <see cref="LastAttemptUtc" /> is a semantic timestamp (when the
/// backfill last tried this chapter), not a row-modification stamp.
/// </para>
/// </summary>
public class ChapterUpscaleSyncState
{
    /// <summary>Owning chapter; one-to-one, cascade-deleted with it.</summary>
    public int ChapterId { get; set; }

    public Chapter Chapter { get; set; } = null!;

    /// <summary>Length of the chapter archive the recorded state was read from, when known.</summary>
    public long? ArchiveLength { get; set; }

    /// <summary>Last-write time of that archive in UTC, when known.</summary>
    public DateTime? ArchiveLastWriteUtc { get; set; }

    /// <summary>
    /// Current sync status. Stored as a non-null int: <see cref="ChapterUpscaleSyncStatus.Unknown" />
    /// is a meaningful stored value here (unlike the nullable per-page enums, whose unknown is DB
    /// <c>NULL</c>).
    /// </summary>
    public ChapterUpscaleSyncStatus Status { get; set; } = ChapterUpscaleSyncStatus.Unknown;

    /// <summary>When the backfill last attempted this chapter, in UTC.</summary>
    public DateTime? LastAttemptUtc { get; set; }

    /// <summary>How many consecutive attempts have failed.</summary>
    public int FailureCount { get; set; }

    /// <summary>Why the last attempt failed, when it did.</summary>
    public string? LastFailureMessage { get; set; }
}
