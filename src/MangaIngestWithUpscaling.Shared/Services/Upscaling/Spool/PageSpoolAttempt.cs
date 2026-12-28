namespace MangaIngestWithUpscaling.Shared.Services.Upscaling.Spool;

/// <summary>
///     A live handle on one spool attempt: the manifest it was opened under, the pages committed to
///     it so far, and the attempt lock that marks it busy for every other owner. Disposing the handle
///     releases the lock; <see cref="Close"/> additionally records a terminal state first.
/// </summary>
public sealed class PageSpoolAttempt : IDisposable
{
    internal PageSpoolAttempt(
        string taskKey,
        string attemptId,
        string directory,
        PageSpoolManifest manifest,
        long maxTaskBytes,
        PageSpoolAttemptLock attemptLock,
        bool adopted
    )
    {
        TaskKey = taskKey;
        AttemptId = attemptId;
        Directory = directory;
        Manifest = manifest;
        MaxTaskBytes = maxTaskBytes;
        AttemptLock = attemptLock;
        Adopted = adopted;
    }

    /// <summary>The sanitized path component this attempt's task key maps to.</summary>
    public string TaskKey { get; }

    public string AttemptId { get; }

    public string Directory { get; }

    public PageSpoolManifest Manifest { get; }

    /// <summary>True when the attempt was adopted from disk rather than freshly created.</summary>
    public bool Adopted { get; }

    /// <summary>
    ///     Serializes commit/journal/state mutations for this attempt. Rename, journal append and
    ///     accounting all happen under it, so concurrent committers cannot interleave a half-written
    ///     journal line or double-count a page.
    /// </summary>
    public object CommitGate { get; } = new();

    public HashSet<int> Completed { get; } = new();

    /// <summary>Committed byte count per page index, so a replacement replaces rather than adds.</summary>
    public Dictionary<int, long> PageSizes { get; } = new();

    /// <summary>
    ///     Per-page execution metadata committed to this attempt, parallel to <see cref="Completed" />
    ///     and <see cref="PageSizes" />: populated on every successful commit that carried metadata
    ///     and on adoption from the journal records that hold it. A page whose journal record carries
    ///     no metadata (an older spool, or a commit without metadata) simply has no entry here.
    ///     Mutated only under <see cref="CommitGate" />; readers assembling a marker copy the entries
    ///     they need.
    /// </summary>
    public Dictionary<int, PageUpscaleMetadata> PageMetadata { get; } = new();

    public long TotalBytes { get; internal set; }

    public long MaxTaskBytes { get; }

    /// <summary>
    ///     Recomputes <see cref="TotalBytes" /> from <see cref="PageSizes" />. A caller that
    ///     reconciles the completed set (for example forgetting pages whose files vanished) uses this
    ///     so the committed total always equals the sum of the pages it believes are durable, instead
    ///     of carrying a stale count that would over-state the budget.
    /// </summary>
    public void RecalculateTotalBytes()
    {
        lock (CommitGate)
        {
            long total = 0;
            foreach (long size in PageSizes.Values)
            {
                total += size;
            }

            TotalBytes = total;
        }
    }

    public DateTime LastTouchedUtc { get; set; } = DateTime.UtcNow;

    public PageSpoolState State { get; internal set; } = PageSpoolState.Active;

    internal PageSpoolAttemptLock? AttemptLock { get; set; }

    internal bool Closed { get; set; }

    public string PagesDirectory => Path.Combine(Directory, "pages");

    public string JournalPath => Path.Combine(Directory, "journal.jsonl");

    public string StatePath => Path.Combine(Directory, "STATE");

    public string PagePath(int pageIndex) =>
        Path.Combine(PagesDirectory, $"page_{pageIndex:D8}.bin");

    /// <summary>
    ///     A unique temp path under the pages directory for one page write, so two writers racing on
    ///     the same page cannot corrupt each other's temp file.
    /// </summary>
    public string TempPagePath(int pageIndex) =>
        Path.Combine(PagesDirectory, $"page_{pageIndex:D8}.{Guid.NewGuid():N}.tmp");

    /// <summary>
    ///     Records <paramref name="state"/> in the STATE file, then releases the attempt lock and
    ///     marks the handle closed. Idempotent: a second call is a no-op.
    /// </summary>
    public void Close(PageSpoolState state)
    {
        lock (CommitGate)
        {
            if (Closed)
            {
                return;
            }

            State = state;
            try
            {
                PageSpoolFileIo.WriteAllTextAtomic(StatePath, state.ToString());
            }
            catch (IOException)
            {
                // The state file is best effort: the lock release below is what other owners key on.
            }

            Closed = true;
            AttemptLock?.Dispose();
            AttemptLock = null;
            LastTouchedUtc = DateTime.UtcNow;
        }
    }

    /// <summary>
    ///     Releases the attempt lock without recording a state, for callers that only drop the handle
    ///     (the state file keeps whatever the store last wrote).
    /// </summary>
    public void Dispose()
    {
        lock (CommitGate)
        {
            if (Closed)
            {
                return;
            }

            Closed = true;
            AttemptLock?.Dispose();
            AttemptLock = null;
        }
    }
}
