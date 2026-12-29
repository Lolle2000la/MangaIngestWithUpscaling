namespace MangaIngestWithUpscaling.Data.BackgroundTaskQueue;

/// <summary>
///     Parent unit of work grouping one or more <see cref="PersistedTask" /> steps (including
///     small multi-step DAGs such as <c>PrepareRepair -&gt; UpscalePages -&gt; CommitRepair</c> or
///     <c>DetectSplitCandidates -&gt; ApplySplits -&gt; Upscale</c>).
/// </summary>
public class TaskJob
{
    public int Id { get; set; }

    /// <summary>Logical workflow kind (e.g. <c>Upscale</c>, <c>RepairUpscale</c>, <c>RenameManga</c>).</summary>
    public string Kind { get; set; } = string.Empty;

    public TaskJobStatus Status { get; set; } = TaskJobStatus.Pending;

    /// <summary>Origin label (<c>Manual</c>, <c>LibrariesUI</c>, <c>ChapterListUI</c>, <c>MangasUI</c>, <c>Watcher</c>, <c>Periodic</c>, <c>Recovery</c>, <c>Internal</c>).</summary>
    public string Origin { get; set; } = "Manual";

    /// <summary>
    ///     Returns whether the origin represents a direct user action from the UI (including
    ///     specific UI caller labels such as <c>LibrariesUI</c>, <c>ChapterListUI</c>, and
    ///     <c>MangasUI</c>).
    /// </summary>
    public static bool IsManualOrigin(string? origin) =>
        string.Equals(origin, "Manual", StringComparison.OrdinalIgnoreCase)
        || string.Equals(origin, "LibrariesUI", StringComparison.OrdinalIgnoreCase)
        || string.Equals(origin, "ChapterListUI", StringComparison.OrdinalIgnoreCase)
        || string.Equals(origin, "MangasUI", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    ///     Durable staging key (for example <c>job-42</c>) shared across steps of this job. While
    ///     the job is non-terminal, spool attempts under this key are pinned and protected from
    ///     soft-limit LRU eviction.
    /// </summary>
    public string? StagingKey { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public DateTime? FinishedAt { get; set; }

    public string? ErrorSummary { get; set; }

    public ICollection<PersistedTask> Tasks { get; set; } = new List<PersistedTask>();
}
