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

    /// <summary>
    ///     Test seam: invoked by <see cref="Close" /> immediately before its best-effort STATE
    ///     write, inside the try that treats that write as best effort, so a hook throwing
    ///     <see cref="UnauthorizedAccessException" /> proves the close survives a failed STATE
    ///     write (the lock is still released and the handle still ends up closed). Null in
    ///     production.
    /// </summary>
    internal Action? BeforeStateWriteForTests { get; set; }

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
    ///     marks the handle closed. Idempotent: a second call is a no-op. The handle is marked
    ///     closed and its lock reference cleared before any I/O, so the STATE write is best
    ///     effort: an ordinary filesystem failure is ignored and the lock is still released. A
    ///     lock dispose that throws propagates after that cleanup, with the handle already closed
    ///     and its lock reference already cleared.
    /// </summary>
    public void Close(PageSpoolState state)
    {
        lock (CommitGate)
        {
            if (Closed)
            {
                return;
            }

            // Mark the handle closed and record the terminal state before any I/O: a STATE write
            // or lock dispose that fails must still leave a closed handle with no lock reference,
            // so no other owner ever sees a half-closed attempt.
            Closed = true;
            State = state;
            LastTouchedUtc = DateTime.UtcNow;

            PageSpoolAttemptLock? attemptLock = AttemptLock;
            AttemptLock = null;

            try
            {
                BeforeStateWriteForTests?.Invoke();
                PageSpoolFileIo.WriteAllTextAtomic(StatePath, state.ToString());
            }
            catch (Exception ex)
                when (ex
                        is IOException
                            or UnauthorizedAccessException
                            or System.Security.SecurityException
                )
            {
                // The state file is best effort: the lock release below is what other owners key on.
            }
            finally
            {
                // Dispose may throw (e.g. a flush failure); the exception propagates, but the
                // handle is already marked closed and its lock reference already cleared.
                attemptLock?.Dispose();
            }
        }
    }

    /// <summary>
    ///     Releases the attempt lock without recording a state, for callers that only drop the handle
    ///     (the state file keeps whatever the store last wrote). The handle is marked closed and its
    ///     lock reference cleared before the dispose runs, so a dispose that throws still leaves a
    ///     closed handle with no lock reference.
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
            PageSpoolAttemptLock? attemptLock = AttemptLock;
            AttemptLock = null;
            attemptLock?.Dispose();
        }
    }
}
