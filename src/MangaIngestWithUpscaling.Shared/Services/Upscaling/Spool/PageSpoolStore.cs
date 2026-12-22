using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MangaIngestWithUpscaling.Shared.Services.Upscaling.Spool;

/// <summary>Outcome of one <see cref="PageSpoolStore.Sweep"/> pass.</summary>
/// <param name="DeletedCount">
/// How many attempt/quarantine directories were reclaimed (stale, quarantined or evicted).
/// </param>
/// <param name="DeletedBytes">Bytes those attempts held when they were reclaimed.</param>
/// <param name="RemainingBytes">Total spool bytes left after the sweep.</param>
/// <param name="ActiveBytes">Bytes held by attempts another owner has locked; never deleted.</param>
/// <param name="OverTarget">True when the soft limit is enabled and the spool is still over it.</param>
public sealed record PageSpoolSweepResult(
    int DeletedCount,
    long DeletedBytes,
    long RemainingBytes,
    long ActiveBytes,
    bool OverTarget
);

/// <summary>
///     The semi-durable page spool: one directory per task key, one attempt directory per open
///     chapter run, pages committed atomically through a temp file plus an append-only journal, and
///     a lazy sweep that reclaims stale or idle attempts under a soft byte limit.
///     <para>
///     Durability comes in layers: a page is only trusted once its journal record validates against
///     the page file it names, a crash mid-write leaves at most a temp file or a torn journal tail
///     (both reclaimed on the next adoption or sweep), and an attempt another owner holds a lock on
///     is never deleted, quarantined or competed against — contention is surfaced, not worked around.
///     </para>
/// </summary>
public sealed class PageSpoolStore
{
    private readonly ILogger<PageSpoolStore> _logger;

    /// <summary>Attempts this store instance holds open, keyed by attempt directory.</summary>
    private readonly ConcurrentDictionary<string, PageSpoolAttempt> _openAttempts = new(
        StringComparer.Ordinal
    );

    private readonly object _reconcileGate = new();
    private long _approxTotalBytes;
    private int _reconciled;
    private volatile bool _shutDown;

    public PageSpoolStore(IOptions<UpscalerConfig> config, ILogger<PageSpoolStore> logger)
    {
        _logger = logger;
        SpoolParent = string.IsNullOrWhiteSpace(config.Value.SpoolDirectory)
            ? Path.Combine(Path.GetTempPath(), "mangaingestwithupscaling", "page_spool")
            : Path.GetFullPath(config.Value.SpoolDirectory);
        SoftLimitBytes = config.Value.ResolvedSpoolSoftLimitBytes;
        SoftLimitEnabled = SoftLimitBytes > 0;
    }

    /// <summary>The directory every spool task directory lives under.</summary>
    public string SpoolParent { get; }

    /// <summary>The configured soft limit in bytes; 0 disables soft-limit cleanup.</summary>
    public long SoftLimitBytes { get; }

    public bool SoftLimitEnabled { get; }

    /// <summary>Approximate bytes spooled across all attempts, reconciled by sweeps and commits.</summary>
    public long ApproxTotalBytes => Volatile.Read(ref _approxTotalBytes);

    public bool IsShutDown => _shutDown;

    public int OpenAttemptCount => _openAttempts.Count;

    /// <summary>
    ///     Returns the attempt serving <paramref name="request"/>: an existing on-disk attempt whose
    ///     manifest matches is adopted (its journal revalidated), a matching attempt this store
    ///     already holds is reused, and anything else gets a fresh attempt. Attempts locked by
    ///     another owner raise <see cref="PageSpoolContentionException"/>; an over-limit spool whose
    ///     sweep cannot reclaim enough raises <see cref="PageSpoolCapacityException"/>.
    /// </summary>
    public PageSpoolAttempt OpenOrAdopt(PageSpoolOpenRequest request)
    {
        if (_shutDown)
        {
            throw new PageSpoolException(
                "The page spool is shutting down; no new attempts are opened."
            );
        }

        string safeKey = SanitizeTaskKey(request.TaskKey);
        string taskDir = Path.Combine(SpoolParent, safeKey);

        // An attempt this store already holds short-circuits the disk scan: its lock is held by us,
        // so the scan below would otherwise read our own lock as contention.
        PageSpoolAttempt? held = FindHeldAttempt(taskDir, request);
        if (held is not null)
        {
            return held;
        }

        EnsureReconciled();

        using (PageSpoolRootLock.Acquire(SpoolParent))
        {
            var candidates = new List<(string Directory, PageSpoolManifest Manifest)>();

            if (Directory.Exists(taskDir))
            {
                foreach (string attemptDir in Directory.EnumerateDirectories(taskDir))
                {
                    string name = Path.GetFileName(attemptDir);
                    if (!name.StartsWith("attempt-", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    (PageSpoolManifest? manifest, bool newerSchema) = ReadManifest(attemptDir);
                    if (manifest is null || newerSchema)
                    {
                        // Corrupt or from the future: unusable, and never adoptable. Quarantine it so
                        // the task key can be opened cleanly.
                        QuarantineAttempt(taskDir, attemptDir);
                        continue;
                    }

                    PageSpoolState state = ReadState(attemptDir);
                    if (IsTerminalAdoptionState(state))
                    {
                        continue;
                    }

                    if (!ManifestMatchesRequest(manifest, request))
                    {
                        MarkAbandonedIfUnlocked(attemptDir);
                        continue;
                    }

                    // A matching attempt locked by another owner means busy, not broken: surface the
                    // contention instead of creating a competing attempt beside it. But the lock may
                    // be this very store's — a concurrent open on the same instance can register the
                    // attempt between the pre-scan check and here, so re-check the held set first.
                    BeforeAttemptProbeForTests?.Invoke(attemptDir);
                    PageSpoolAttemptLock? probe = PageSpoolAttemptLock.TryAcquire(attemptDir);
                    if (probe is null)
                    {
                        PageSpoolAttempt? heldByThisStore = FindHeldAttempt(taskDir, request);
                        if (heldByThisStore is not null)
                        {
                            return heldByThisStore;
                        }

                        // The attempt may have been a held handle this store was closing for a
                        // concurrent request: its lock is released while the handle leaves the held
                        // set, so the re-check above can miss it just before the lock is free. Probe
                        // once more before reporting contention — a genuine other owner still holds
                        // the lock and still raises.
                        probe = PageSpoolAttemptLock.TryAcquire(attemptDir);
                        if (probe is null)
                        {
                            throw new PageSpoolContentionException(
                                $"Attempt '{name}' for task key '{safeKey}' is locked by another owner."
                            );
                        }
                    }

                    // An owner that closed the attempt writes STATE (Published/Abandoned/Quarantined)
                    // before releasing its lock, so a close that raced the ReadState above can only be
                    // observed now. Re-read while holding the probe: the attempt must not be adopted
                    // (and its terminal state overwritten with Active) once it was sealed.
                    bool adoptable;
                    try
                    {
                        adoptable = !IsTerminalAdoptionState(ReadState(attemptDir));
                    }
                    finally
                    {
                        probe.Dispose();
                    }

                    if (!adoptable)
                    {
                        continue;
                    }

                    candidates.Add((attemptDir, manifest));
                }
            }

            if (candidates.Count > 0)
            {
                // Prefer the newest matching attempt; older matches are superseded once one is
                // actually adopted. An attempt that went terminal between the probe and here is
                // skipped rather than revived, so the next candidate is tried.
                var ordered = candidates
                    .OrderByDescending(c => c.Manifest.CreatedUtc)
                    .ThenByDescending(c => c.Directory, StringComparer.Ordinal)
                    .ToList();

                for (int i = 0; i < ordered.Count; i++)
                {
                    PageSpoolAttempt? adopted = AdoptAttempt(
                        ordered[i].Directory,
                        ordered[i].Manifest,
                        request
                    );
                    if (adopted is null)
                    {
                        continue;
                    }

                    for (int j = i + 1; j < ordered.Count; j++)
                    {
                        MarkAbandonedIfUnlocked(ordered[j].Directory);
                    }

                    return adopted;
                }
            }

            // No matching attempt: create the fresh one under the same root lock, so a concurrent
            // opener can never create a competing attempt beside it.
            return CreateNewAttempt(taskDir, safeKey, request);
        }
    }

    /// <summary>
    ///     Opens a unique temp file for one page so the caller can stream bytes straight to disk.
    ///     The page is only durable once <see cref="CommitPage"/> moves the temp into place.
    /// </summary>
    public FileStream BeginPageWrite(PageSpoolAttempt attempt, int pageIndex, out string tempPath)
    {
        lock (attempt.CommitGate)
        {
            if (attempt.Closed || attempt.State != PageSpoolState.Active)
            {
                tempPath = string.Empty;
                throw new PageSpoolException(
                    $"Spool attempt '{attempt.AttemptId}' is not active (state {attempt.State}); page {pageIndex} was not opened."
                );
            }

            if (!attempt.Manifest.Pages.Any(page => page.Index == pageIndex))
            {
                tempPath = string.Empty;
                throw new PageSpoolException(
                    $"Page {pageIndex} is not part of spool attempt '{attempt.AttemptId}'."
                );
            }

            // Owner-only at creation: the pages directory holds private chapter bytes, and
            // Directory.CreateDirectory would honour the process umask (typically 022).
            DirectoryPermissions.CreateDirectoryRestricted(attempt.PagesDirectory, _logger);
            tempPath = attempt.TempPagePath(pageIndex);
            return new FileStream(
                tempPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                81920,
                FileOptions.Asynchronous
            );
        }
    }

    /// <summary>
    ///     Moves a written temp file into place, journals it and updates the accounting, all under the
    ///     attempt commit gate. Re-committing identical bytes yields
    ///     <see cref="PageSpoolCommitResult.Duplicate"/> and removes the temp (the page already holds
    ///     those bytes); changed bytes replace the page and the journal keeps the last record per
    ///     index.
    /// </summary>
    public PageSpoolCommitResult CommitPage(
        PageSpoolAttempt attempt,
        int pageIndex,
        string tempPath,
        long maxBytes
    )
    {
        lock (attempt.CommitGate)
        {
            if (attempt.Closed || attempt.State != PageSpoolState.Active)
            {
                return PageSpoolCommitResult.AttemptClosed;
            }

            if (!attempt.Manifest.Pages.Any(page => page.Index == pageIndex))
            {
                return PageSpoolCommitResult.IdentityMismatch;
            }

            if (!File.Exists(tempPath))
            {
                return PageSpoolCommitResult.IdentityMismatch;
            }

            long length;
            string sha256;
            try
            {
                // Flush the writer's bytes to disk before trusting the length: the journal records
                // what is actually on disk, not what the caller believes it wrote.
                using (
                    FileStream flush = new(
                        tempPath,
                        FileMode.Open,
                        FileAccess.ReadWrite,
                        FileShare.None
                    )
                )
                {
                    flush.Flush(flushToDisk: true);
                    length = flush.Length;
                }

                sha256 = PageSpoolJournal.ComputeSha256(tempPath);
            }
            catch (IOException)
            {
                return PageSpoolCommitResult.IdentityMismatch;
            }

            long effectiveLimit =
                maxBytes > 0 ? Math.Min(attempt.MaxTaskBytes, maxBytes) : attempt.MaxTaskBytes;
            long previous = attempt.PageSizes.GetValueOrDefault(pageIndex);
            if (attempt.TotalBytes - previous + length > effectiveLimit)
            {
                // Over budget: leave the temp file for the caller to delete.
                return PageSpoolCommitResult.OverBudget;
            }

            string pagePath = attempt.PagePath(pageIndex);
            if (File.Exists(pagePath))
            {
                string existingHash = PageSpoolJournal.ComputeSha256(pagePath);
                if (
                    string.Equals(existingHash, sha256, StringComparison.Ordinal)
                    && new FileInfo(pagePath).Length == length
                )
                {
                    // The temp holds bytes the page already has: neither the duplicate return nor
                    // the unjournaled-page repair below consumes it, so drop it instead of leaking it.
                    PageSpoolFileIo.TryDelete(tempPath);
                    if (attempt.Completed.Contains(pageIndex))
                    {
                        return PageSpoolCommitResult.Duplicate;
                    }

                    // The page file is on disk but was never journaled (a crash between the move and
                    // the append): repair the journal instead of dropping a durable page.
                    PageSpoolJournal.Append(attempt, pageIndex, length, sha256);
                    attempt.Completed.Add(pageIndex);
                    attempt.PageSizes[pageIndex] = length;
                    attempt.TotalBytes += length - previous;
                    Touch(attempt);
                    Interlocked.Add(ref _approxTotalBytes, length - previous);
                    return PageSpoolCommitResult.Committed;
                }
            }

            File.Move(tempPath, pagePath, overwrite: true);
            PageSpoolJournal.Append(attempt, pageIndex, length, sha256);

            attempt.Completed.Add(pageIndex);
            attempt.PageSizes[pageIndex] = length;
            attempt.TotalBytes += length - previous;
            Touch(attempt);
            Interlocked.Add(ref _approxTotalBytes, length - previous);
            return PageSpoolCommitResult.Committed;
        }
    }

    /// <summary>
    ///     Brings a page that was produced outside the spool (a local-engine output file) into the
    ///     spool: the source is copied — or moved when that lands on the same volume — into a unique
    ///     temp under the pages directory, flushed, then committed. The source is only deleted on a
    ///     successful commit, and a failed commit restores a moved source, so a failure never costs
    ///     the caller its file.
    /// </summary>
    public async Task<PageSpoolCommitResult> ImportPageAsync(
        PageSpoolAttempt attempt,
        int pageIndex,
        string sourceFilePath,
        bool deleteSource,
        long maxBytes,
        CancellationToken cancellationToken
    )
    {
        if (attempt.Closed || attempt.State != PageSpoolState.Active)
        {
            return PageSpoolCommitResult.AttemptClosed;
        }

        if (!attempt.Manifest.Pages.Any(page => page.Index == pageIndex))
        {
            return PageSpoolCommitResult.IdentityMismatch;
        }

        if (!File.Exists(sourceFilePath))
        {
            return PageSpoolCommitResult.IdentityMismatch;
        }

        DirectoryPermissions.CreateDirectoryRestricted(attempt.PagesDirectory, _logger);
        string tempPath = attempt.TempPagePath(pageIndex);
        bool movedSource = false;

        try
        {
            // The move path is only safe when the caller may lose the source anyway: a failed
            // commit would have to put it back, and a cross-volume move fails anyway. Otherwise
            // copy, so the source is never at risk.
            if (deleteSource)
            {
                try
                {
                    File.Move(sourceFilePath, tempPath);
                    movedSource = true;
                }
                catch (IOException)
                {
                    // Cross-volume (or a destination clash): fall through to the copy.
                }
            }

            if (!movedSource)
            {
                using FileStream source = new(
                    sourceFilePath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read
                );
                using FileStream destination = new(
                    tempPath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    81920,
                    FileOptions.Asynchronous
                );
                await source.CopyToAsync(destination, 81920, cancellationToken);
                destination.Flush(flushToDisk: true);
            }

            cancellationToken.ThrowIfCancellationRequested();

            PageSpoolCommitResult result = CommitPage(attempt, pageIndex, tempPath, maxBytes);
            if (result is PageSpoolCommitResult.Committed or PageSpoolCommitResult.Duplicate)
            {
                // A moved commit consumes the temp, and CommitPage already drops it on a duplicate
                // or journal-repair commit; delete defensively since this call owns the temp. The
                // original source is only deleted when it was not moved into the temp.
                PageSpoolFileIo.TryDelete(tempPath);
                if (deleteSource && !movedSource)
                {
                    PageSpoolFileIo.TryDelete(sourceFilePath);
                }

                return result;
            }

            // Failed commit: restore the source if this call had moved it away, and drop the temp.
            if (movedSource)
            {
                try
                {
                    File.Move(tempPath, sourceFilePath, overwrite: true);
                }
                catch (IOException ex)
                {
                    _logger.LogWarning(
                        ex,
                        "Failed to restore spool source '{Source}' after a rejected import.",
                        sourceFilePath
                    );
                }
            }
            else
            {
                PageSpoolFileIo.TryDelete(tempPath);
            }

            return result;
        }
        catch (OperationCanceledException)
        {
            if (movedSource)
            {
                try
                {
                    File.Move(tempPath, sourceFilePath, overwrite: true);
                }
                catch (IOException)
                {
                    // Best effort; the temp is reclaimed by the next sweep.
                }
            }
            else
            {
                PageSpoolFileIo.TryDelete(tempPath);
            }

            throw;
        }
    }

    /// <summary>
    ///     Records <paramref name="state"/> in the attempt's STATE file without releasing the attempt
    ///     lock; only <see cref="CloseAttempt"/> lets go of it.
    /// </summary>
    public void MarkState(PageSpoolAttempt attempt, PageSpoolState state)
    {
        lock (attempt.CommitGate)
        {
            if (attempt.Closed)
            {
                return;
            }

            attempt.State = state;
            try
            {
                PageSpoolFileIo.WriteAllTextAtomic(attempt.StatePath, state.ToString());
            }
            catch (IOException ex)
            {
                _logger.LogWarning(
                    ex,
                    "Failed to write the state file of spool attempt '{Attempt}'.",
                    attempt.AttemptId
                );
            }

            Touch(attempt);
        }
    }

    /// <summary>
    ///     Marks the attempt's state, releases its lock and detaches it from this store. Idempotent;
    ///     the directory is left on disk for the sweep. The store stops handing out the handle before
    ///     the lock is released, so a concurrent open cannot wrap an attempt that is being closed.
    /// </summary>
    public void CloseAttempt(PageSpoolAttempt attempt, PageSpoolState state)
    {
        DetachAttempt(attempt);
        attempt.Close(state);
    }

    /// <summary>
    ///     Removes a held attempt from this store's open set without closing it. Used by a spool that
    ///     finalizes a session under its own gate and then releases the attempt lock off that gate:
    ///     once detached, a concurrent opener cannot pick up the held handle and wrap it while the
    ///     close is about to happen; it either sees the still-held lock as contention or adopts /
    ///     creates a fresh attempt after the terminal state is written.
    /// </summary>
    public void DetachAttempt(PageSpoolAttempt attempt)
    {
        _openAttempts.TryRemove(
            new KeyValuePair<string, PageSpoolAttempt>(attempt.Directory, attempt)
        );
    }

    /// <summary>
    ///     Marks every open attempt Interrupted and releases its locks so a later store instance can
    ///     adopt the completed pages. No directory is deleted. Idempotent; new opens raise
    ///     <see cref="PageSpoolException"/> afterwards.
    /// </summary>
    public void ShutdownGracefully()
    {
        _shutDown = true;
        foreach (PageSpoolAttempt attempt in _openAttempts.Values.ToArray())
        {
            try
            {
                CloseAttempt(attempt, PageSpoolState.Interrupted);
            }
            catch (IOException ex)
            {
                _logger.LogWarning(
                    ex,
                    "Failed to interrupt spool attempt '{Attempt}' during shutdown.",
                    attempt.AttemptId
                );
            }
        }

        _openAttempts.Clear();
    }

    /// <summary>
    ///     Reconciles the spool: reclaims stale idle attempts (Interrupted, Abandoned, Committed,
    ///     Published, quarantined leftovers; an unlocked Active attempt is a crash leftover and
    ///     counts as Interrupted), cleans orphan temp files, and — when the soft limit is enabled
    ///     and the spool is over it — evicts idle attempts oldest-touch first down to 80% of the
    ///     limit. Active (locked) attempts are never deleted. Recursive deletes run outside the root
    ///     lock, which is only held for the renames.
    /// </summary>
    public PageSpoolSweepResult Sweep(TimeSpan retention, TimeSpan? staleAttemptRetention = null)
    {
        TimeSpan stale = staleAttemptRetention ?? retention;
        DateTime staleCutoff = DateTime.UtcNow - stale;
        DateTime retentionCutoff = DateTime.UtcNow - retention;

        long activeBytes = 0;
        long totalBytes = 0;
        int deletedCount = 0;
        long deletedBytes = 0;
        var renamedForDeletion = new List<string>();
        var idle = new List<(string Directory, long Bytes, DateTime Touched)>();
        var staleDeletes = new List<(string Directory, long Bytes)>();

        using (PageSpoolRootLock.Acquire(SpoolParent))
        {
            if (Directory.Exists(SpoolParent))
            {
                foreach (string taskDir in Directory.EnumerateDirectories(SpoolParent))
                {
                    string taskName = Path.GetFileName(taskDir);
                    if (
                        taskName.StartsWith('.')
                        || taskName.StartsWith("deleting-", StringComparison.Ordinal)
                    )
                    {
                        continue;
                    }

                    foreach (string attemptDir in Directory.EnumerateDirectories(taskDir))
                    {
                        string name = Path.GetFileName(attemptDir);
                        if (name.StartsWith("attempt-", StringComparison.Ordinal))
                        {
                            PageSpoolAttemptLock? probe = PageSpoolAttemptLock.TryAcquire(
                                attemptDir
                            );
                            if (probe is null)
                            {
                                // Locked means another owner is active: protected, never deleted.
                                long active = DirectoryBytes(attemptDir);
                                activeBytes += active;
                                totalBytes += active;
                                continue;
                            }

                            try
                            {
                                PageSpoolState state = ReadState(attemptDir);
                                DateTime touched = LatestWriteUtc(attemptDir);
                                long bytes = DirectoryBytes(attemptDir);
                                totalBytes += bytes;
                                PageSpoolFileIo.DeleteOrphanTempFiles(
                                    Path.Combine(attemptDir, "pages")
                                );

                                // An unlocked Active attempt is a crash leftover: treat it as
                                // Interrupted so staleness and LRU eviction can reclaim it.
                                PageSpoolState effective =
                                    state == PageSpoolState.Active
                                        ? PageSpoolState.Interrupted
                                        : state;

                                if (
                                    effective
                                        is PageSpoolState.Interrupted
                                            or PageSpoolState.Abandoned
                                            or PageSpoolState.Committed
                                            or PageSpoolState.Published
                                            or PageSpoolState.Quarantined
                                    && touched < staleCutoff
                                )
                                {
                                    staleDeletes.Add((attemptDir, bytes));
                                }
                                else if (effective != PageSpoolState.Quarantined)
                                {
                                    idle.Add((attemptDir, bytes, touched));
                                }
                            }
                            finally
                            {
                                probe.Dispose();
                            }
                        }
                        else if (name.StartsWith("deleting-", StringComparison.Ordinal))
                        {
                            // Leftover from a sweep that died mid-delete: reclaim it once it is old.
                            try
                            {
                                if (Directory.GetLastWriteTimeUtc(attemptDir) < retentionCutoff)
                                {
                                    renamedForDeletion.Add(attemptDir);
                                }
                            }
                            catch (IOException)
                            {
                                // Vanished between enumeration and stat: nothing to do.
                            }
                        }
                        else if (name.StartsWith("quarantine-", StringComparison.Ordinal))
                        {
                            // A corrupt/newer-schema attempt renamed aside by OpenOrAdopt. It is a
                            // closed attempt, so once it is older than the retention it can be
                            // reclaimed like a stale attempt; a locked one is still protected.
                            long bytes = DirectoryBytes(attemptDir);
                            totalBytes += bytes;
                            DateTime quarantineTouched;
                            try
                            {
                                quarantineTouched = Directory.GetLastWriteTimeUtc(attemptDir);
                            }
                            catch (IOException)
                            {
                                continue;
                            }

                            PageSpoolAttemptLock? probe = PageSpoolAttemptLock.TryAcquire(
                                attemptDir
                            );
                            if (probe is null)
                            {
                                activeBytes += bytes;
                                continue;
                            }

                            try
                            {
                                if (quarantineTouched < retentionCutoff)
                                {
                                    staleDeletes.Add((attemptDir, bytes));
                                }
                            }
                            finally
                            {
                                probe.Dispose();
                            }
                        }
                    }
                }
            }

            // Stale cleanup happens regardless of the soft limit.
            foreach ((string directory, long bytes) in staleDeletes)
            {
                if (TryRenameForDeletion(directory, renamedForDeletion))
                {
                    deletedCount++;
                    deletedBytes += bytes;
                    totalBytes -= bytes;
                    idle.RemoveAll(entry =>
                        string.Equals(entry.Directory, directory, StringComparison.Ordinal)
                    );
                }
            }

            // Soft-limit eviction: oldest-touched idle attempts first, down to the low water mark.
            if (SoftLimitEnabled && totalBytes > SoftLimitBytes)
            {
                long lowWater = SoftLimitBytes - (SoftLimitBytes / 5);
                bool warnedRenameFailure = false;
                foreach (
                    (string directory, long bytes, DateTime _) in idle.OrderBy(entry =>
                            entry.Touched
                        )
                        .ThenBy(entry => entry.Directory, StringComparer.Ordinal)
                )
                {
                    if (totalBytes <= lowWater)
                    {
                        break;
                    }

                    if (!TryRenameForDeletion(directory, renamedForDeletion))
                    {
                        // One undeletable candidate must not stop evicting the remaining idle
                        // attempts; log the failure once per sweep and keep going.
                        if (!warnedRenameFailure)
                        {
                            warnedRenameFailure = true;
                            _logger.LogWarning(
                                "Failed to rename spool attempt directory {Directory} for eviction; leaving it in place and continuing with other idle attempts.",
                                directory
                            );
                        }

                        continue;
                    }

                    totalBytes -= bytes;
                    deletedCount++;
                    deletedBytes += bytes;
                }
            }
        }

        // Recursive deletes run outside the root lock: they can be many gigabytes and must not wedge
        // openers behind the sweep.
        foreach (string directory in renamedForDeletion)
        {
            try
            {
                if (Directory.Exists(directory))
                {
                    Directory.Delete(directory, recursive: true);
                }
            }
            catch (IOException ex)
            {
                _logger.LogWarning(ex, "Failed to delete spool directory {Directory}.", directory);
            }
        }

        // Reclaim task-key directories this sweep emptied. This runs after the renames were
        // deleted (outside the root lock, like the renames themselves): inside the lock the task
        // directory still holds its `deleting-*` child, so it would never look empty. A concurrent
        // opener racing here is harmless — its CreateDirectory simply recreates the path.
        if (Directory.Exists(SpoolParent))
        {
            foreach (string taskDir in Directory.EnumerateDirectories(SpoolParent))
            {
                string taskName = Path.GetFileName(taskDir);
                if (
                    taskName.StartsWith('.')
                    || taskName.StartsWith("deleting-", StringComparison.Ordinal)
                )
                {
                    continue;
                }

                try
                {
                    if (!Directory.EnumerateFileSystemEntries(taskDir).Any())
                    {
                        Directory.Delete(taskDir);
                    }
                }
                catch (IOException)
                {
                    // A concurrent opener may have just added an attempt; leave it alone.
                }
            }
        }

        Volatile.Write(ref _approxTotalBytes, totalBytes);

        bool overTarget = SoftLimitEnabled && totalBytes > SoftLimitBytes;
        if (overTarget)
        {
            _logger.LogWarning(
                "Page spool is at {Remaining} bytes over the {Limit} byte soft limit after a sweep reclaimed {Count} attempt(s); every remaining attempt is active and protected.",
                totalBytes,
                SoftLimitBytes,
                deletedCount
            );
        }

        return new PageSpoolSweepResult(
            deletedCount,
            deletedBytes,
            totalBytes,
            activeBytes,
            overTarget
        );
    }

    /// <summary>
    ///     Sweeps lazily on first use (or whenever the spool is over the soft limit), then stops
    ///     admitting work when the sweep cannot bring the spool back under the limit: an over-limit
    ///     spool whose remainder is all active must not grow further.
    /// </summary>
    private void EnsureReconciled()
    {
        lock (_reconcileGate)
        {
            long approx = Volatile.Read(ref _approxTotalBytes);
            if (
                Volatile.Read(ref _reconciled) == 1
                && (!SoftLimitEnabled || approx <= SoftLimitBytes)
            )
            {
                return;
            }

            Sweep(TimeSpan.FromHours(24));
            Volatile.Write(ref _reconciled, 1);
        }

        long current = Volatile.Read(ref _approxTotalBytes);
        if (SoftLimitEnabled && current > SoftLimitBytes)
        {
            _logger.LogWarning(
                "Refusing to admit a new spool attempt: {Bytes} bytes are spooled over the {Limit} byte soft limit.",
                current,
                SoftLimitBytes
            );
            throw new PageSpoolCapacityException(
                $"The page spool is over its {SoftLimitBytes} byte soft limit ({current} bytes spooled) and every remaining attempt is active."
            );
        }
    }

    private PageSpoolAttempt? FindHeldAttempt(string taskDir, PageSpoolOpenRequest request)
    {
        string prefix = taskDir + Path.DirectorySeparatorChar;
        foreach (PageSpoolAttempt attempt in _openAttempts.Values.ToArray())
        {
            if (!attempt.Directory.StartsWith(prefix, StringComparison.Ordinal))
            {
                continue;
            }

            lock (attempt.CommitGate)
            {
                if (attempt.Closed)
                {
                    _openAttempts.TryRemove(
                        new KeyValuePair<string, PageSpoolAttempt>(attempt.Directory, attempt)
                    );
                    continue;
                }

                if (ManifestMatchesRequest(attempt.Manifest, request))
                {
                    attempt.LastTouchedUtc = DateTime.UtcNow;
                    return attempt;
                }

                // Our own handle no longer matches the request: abandon it so the scan below creates
                // a fresh attempt beside it.
                attempt.Close(PageSpoolState.Abandoned);
                _openAttempts.TryRemove(
                    new KeyValuePair<string, PageSpoolAttempt>(attempt.Directory, attempt)
                );
            }
        }

        return null;
    }

    private PageSpoolAttempt? AdoptAttempt(
        string attemptDir,
        PageSpoolManifest manifest,
        PageSpoolOpenRequest request
    )
    {
        BeforeAdoptAttemptLockForTests?.Invoke(attemptDir);
        PageSpoolAttemptLock attemptLock = PageSpoolAttemptLock.Acquire(attemptDir);
        try
        {
            // Re-check the state under the lock: an owner that sealed/abandoned the attempt may
            // have written its terminal STATE after this candidate was probed. Reviving it here
            // would wrap a closed attempt and overwrite the terminal state with Active.
            if (IsTerminalAdoptionState(ReadState(attemptDir)))
            {
                attemptLock.Dispose();
                return null;
            }

            PageSpoolJournalValidation validation = PageSpoolJournal
                .LoadAndValidateAsync(attemptDir, manifest, request.MaxTaskBytes)
                .GetAwaiter()
                .GetResult();

            var attempt = new PageSpoolAttempt(
                manifest.TaskKey,
                manifest.AttemptId,
                attemptDir,
                manifest,
                request.MaxTaskBytes,
                attemptLock,
                adopted: true
            );

            foreach ((int index, PageSpoolJournal entry) in validation.Pages)
            {
                attempt.Completed.Add(index);
                attempt.PageSizes[index] = entry.Length;
                attempt.TotalBytes += entry.Length;
            }

            attempt.State = PageSpoolState.Active;
            attempt.LastTouchedUtc = DateTime.UtcNow;
            try
            {
                PageSpoolFileIo.WriteAllTextAtomic(
                    attempt.StatePath,
                    PageSpoolState.Active.ToString()
                );
            }
            catch (IOException ex)
            {
                _logger.LogWarning(
                    ex,
                    "Failed to mark adopted spool attempt '{Attempt}' active.",
                    attempt.AttemptId
                );
            }

            Interlocked.Add(ref _approxTotalBytes, attempt.TotalBytes);
            _openAttempts[attemptDir] = attempt;
            return attempt;
        }
        catch
        {
            attemptLock.Dispose();
            throw;
        }
    }

    private PageSpoolAttempt CreateNewAttempt(
        string taskDir,
        string safeKey,
        PageSpoolOpenRequest request
    )
    {
        string attemptId = $"attempt-{DateTime.UtcNow.Ticks}-{Guid.NewGuid():N}";
        string attemptDir = Path.Combine(taskDir, attemptId);

        DirectoryPermissions.CreateDirectoryRestricted(taskDir, _logger);
        DirectoryPermissions.CreateDirectoryRestricted(attemptDir, _logger);
        DirectoryPermissions.CreateDirectoryRestricted(Path.Combine(attemptDir, "pages"), _logger);

        var manifest = new PageSpoolManifest
        {
            SchemaVersion = PageSpoolManifest.CurrentSchemaVersion,
            TaskKey = request.TaskKey,
            TaskId = request.TaskId,
            AttemptId = attemptId,
            CreatedUtc = DateTime.UtcNow,
            Identity = request.Identity,
            EngineIdentity = request.EngineIdentity,
            PipelineFingerprint = request.PipelineFingerprint,
            SourceFingerprint = request.SourceFingerprint,
            DestinationIdentity = request.DestinationIdentity,
            SourcePath = request.SourcePath,
            Pages = [.. request.Pages],
        };

        PageSpoolFileIo.WriteAllTextAtomic(
            Path.Combine(attemptDir, "manifest.json"),
            JsonSerializer.Serialize(manifest, PageSpoolJsonContext.Default.PageSpoolManifest)
        );
        PageSpoolFileIo.WriteAllTextAtomic(
            Path.Combine(attemptDir, "STATE"),
            PageSpoolState.Active.ToString()
        );

        PageSpoolAttemptLock attemptLock = PageSpoolAttemptLock.Acquire(attemptDir);
        var attempt = new PageSpoolAttempt(
            safeKey,
            attemptId,
            attemptDir,
            manifest,
            request.MaxTaskBytes,
            attemptLock,
            adopted: false
        );
        attempt.LastTouchedUtc = DateTime.UtcNow;
        _openAttempts[attemptDir] = attempt;
        return attempt;
    }

    private void QuarantineAttempt(string taskDir, string attemptDir)
    {
        PageSpoolAttemptLock? probe = PageSpoolAttemptLock.TryAcquire(attemptDir);
        if (probe is null)
        {
            // Busy: renaming a directory out from under a live writer is worse than waiting.
            return;
        }

        try
        {
            string name = Path.GetFileName(attemptDir);
            string quarantineDir = Path.Combine(taskDir, $"quarantine-{name}-{Guid.NewGuid():N}");
            Directory.Move(attemptDir, quarantineDir);
            try
            {
                PageSpoolFileIo.WriteAllTextAtomic(
                    Path.Combine(quarantineDir, "STATE"),
                    PageSpoolState.Quarantined.ToString()
                );
            }
            catch (IOException ex)
            {
                _logger.LogWarning(
                    ex,
                    "Failed to mark quarantined spool attempt '{Attempt}' as Quarantined.",
                    quarantineDir
                );
            }

            _logger.LogWarning(
                "Quarantined spool attempt '{Attempt}' (unusable manifest); it will not be adopted.",
                attemptDir
            );
        }
        catch (IOException ex)
        {
            _logger.LogWarning(ex, "Failed to quarantine spool attempt '{Attempt}'.", attemptDir);
        }
        finally
        {
            probe.Dispose();
        }
    }

    private void MarkAbandonedIfUnlocked(string attemptDir)
    {
        PageSpoolAttemptLock? probe = PageSpoolAttemptLock.TryAcquire(attemptDir);
        if (probe is null)
        {
            return;
        }

        try
        {
            // Closing an attempt writes its terminal state before releasing the lock, so a state
            // observed under the probe is authoritative: do not overwrite Published/Quarantined
            // with Abandoned when the caller's earlier read raced that close.
            if (IsTerminalAdoptionState(ReadState(attemptDir)))
            {
                return;
            }

            PageSpoolFileIo.WriteAllTextAtomic(
                Path.Combine(attemptDir, "STATE"),
                PageSpoolState.Abandoned.ToString()
            );
        }
        catch (IOException ex)
        {
            _logger.LogDebug(ex, "Failed to mark spool attempt '{Attempt}' abandoned.", attemptDir);
        }
        finally
        {
            probe.Dispose();
        }
    }

    private static bool IsTerminalAdoptionState(PageSpoolState state) =>
        state is PageSpoolState.Abandoned or PageSpoolState.Published or PageSpoolState.Quarantined;

    private static (PageSpoolManifest? Manifest, bool NewerSchema) ReadManifest(string attemptDir)
    {
        try
        {
            string path = Path.Combine(attemptDir, "manifest.json");
            if (!File.Exists(path))
            {
                return (null, false);
            }

            PageSpoolManifest? manifest = JsonSerializer.Deserialize(
                File.ReadAllText(path),
                PageSpoolJsonContext.Default.PageSpoolManifest
            );
            if (manifest is null)
            {
                return (null, false);
            }

            return (manifest, manifest.SchemaVersion > PageSpoolManifest.CurrentSchemaVersion);
        }
        catch (Exception ex)
            when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return (null, false);
        }
    }

    private static PageSpoolState ReadState(string attemptDir)
    {
        try
        {
            string path = Path.Combine(attemptDir, "STATE");
            if (!File.Exists(path))
            {
                return PageSpoolState.Active;
            }

            return Enum.TryParse<PageSpoolState>(
                File.ReadAllText(path).Trim(),
                out PageSpoolState state
            )
                ? state
                : PageSpoolState.Active;
        }
        catch (IOException)
        {
            return PageSpoolState.Active;
        }
    }

    private static bool ManifestMatchesRequest(
        PageSpoolManifest manifest,
        PageSpoolOpenRequest request
    ) =>
        string.Equals(manifest.TaskKey, request.TaskKey, StringComparison.Ordinal)
        && string.Equals(manifest.Identity, request.Identity, StringComparison.Ordinal)
        && string.Equals(manifest.EngineIdentity, request.EngineIdentity, StringComparison.Ordinal)
        && string.Equals(
            manifest.PipelineFingerprint,
            request.PipelineFingerprint,
            StringComparison.Ordinal
        )
        && string.Equals(
            manifest.SourceFingerprint,
            request.SourceFingerprint,
            StringComparison.Ordinal
        )
        && string.Equals(
            manifest.DestinationIdentity,
            request.DestinationIdentity,
            StringComparison.Ordinal
        )
        && DescriptorsEqual(manifest.Pages, request.Pages);

    private static bool DescriptorsEqual(
        IReadOnlyList<PageSpoolPageDescriptor> manifestPages,
        IReadOnlyList<PageSpoolPageDescriptor> requestPages
    )
    {
        if (manifestPages.Count != requestPages.Count)
        {
            return false;
        }

        for (int i = 0; i < manifestPages.Count; i++)
        {
            if (
                manifestPages[i].Index != requestPages[i].Index
                || !string.Equals(
                    manifestPages[i].SourceName,
                    requestPages[i].SourceName,
                    StringComparison.Ordinal
                )
                || !string.Equals(
                    manifestPages[i].OutputName,
                    requestPages[i].OutputName,
                    StringComparison.Ordinal
                )
            )
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    ///     Maps a task key to a safe single path component. Safe keys get a <c>k-</c> prefix and
    ///     anything unsafe collapses to an <c>h-</c>-prefixed SHA-256 hex. The prefixes keep both
    ///     forms away from the sweep's reserved names (leading <c>.</c>, <c>deleting-</c>,
    ///     <c>quarantine-</c>, <c>attempt-</c>) and prevent a hashed key from ever colliding with a
    ///     literal key (which is always <c>k-</c>-prefixed), so two distinct keys can never map to
    ///     the same directory or escape the spool parent.
    /// </summary>
    internal static string SanitizeTaskKey(string taskKey)
    {
        if (string.IsNullOrWhiteSpace(taskKey) || taskKey is "." or "..")
        {
            return HashedTaskKey(taskKey);
        }

        foreach (char c in taskKey)
        {
            if (!char.IsLetterOrDigit(c) && c is not ('-' or '_' or '.'))
            {
                return HashedTaskKey(taskKey);
            }
        }

        return "k-" + taskKey;
    }

    private static string HashedTaskKey(string value) =>
        "h-"
        + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static void Touch(PageSpoolAttempt attempt)
    {
        attempt.LastTouchedUtc = DateTime.UtcNow;
        try
        {
            if (File.Exists(attempt.StatePath))
            {
                File.SetLastWriteTimeUtc(attempt.StatePath, DateTime.UtcNow);
            }
        }
        catch (IOException)
        {
            // mtime touching is a hint for the sweep, not a durability requirement.
        }
    }

    /// <summary>
    ///     Test seam: makes the named directory's rename-for-deletion fail deterministically so a
    ///     sweep test can prove one unrenamable idle candidate does not block evicting later ones.
    ///     Null outside tests: production never blocks a rename.
    /// </summary>
    internal Func<string, bool>? RenameForDeletionBlockerForTests { get; set; }

    /// <summary>
    ///     Test seam: invoked for a candidate attempt after its initial STATE read and before the
    ///     probe acquires its lock, so a test can close the attempt in that window and prove a
    ///     concurrent seal is never adopted. Null outside tests.
    /// </summary>
    internal Action<string>? BeforeAttemptProbeForTests { get; set; }

    /// <summary>
    ///     Test seam: invoked just before adoption acquires the candidate lock, so a test can make
    ///     the attempt terminal between candidate selection and adoption. Null outside tests.
    /// </summary>
    internal Action<string>? BeforeAdoptAttemptLockForTests { get; set; }

    private bool TryRenameForDeletion(string directory, List<string> renamed)
    {
        if (RenameForDeletionBlockerForTests?.Invoke(directory) == true)
        {
            return false;
        }

        string? parent = Path.GetDirectoryName(directory);
        if (parent is null)
        {
            return false;
        }

        try
        {
            string target = Path.Combine(parent, $"deleting-{Guid.NewGuid():N}");
            Directory.Move(directory, target);
            renamed.Add(target);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static long DirectoryBytes(string attemptDir)
    {
        long bytes = 0;
        try
        {
            string pagesDir = Path.Combine(attemptDir, "pages");
            if (!Directory.Exists(pagesDir))
            {
                return 0;
            }

            foreach (string file in Directory.EnumerateFiles(pagesDir))
            {
                if (Path.GetFileName(file).Contains(".tmp", StringComparison.Ordinal))
                {
                    continue;
                }

                try
                {
                    bytes += new FileInfo(file).Length;
                }
                catch (IOException)
                {
                    // A file that vanished mid-sweep simply does not count.
                }
            }
        }
        catch (IOException)
        {
            // Best effort; the sweep must not fail over one unreadable directory.
        }

        return bytes;
    }

    private static DateTime LatestWriteUtc(string attemptDir)
    {
        // The attempt directory's own mtime is deliberately NOT consulted: acquiring attempt.lock
        // creates a file inside it and would stamp the directory "touched" on every sweep, making
        // every stale attempt look fresh. STATE, journal, the pages directory and the page files
        // are what real activity moves.
        DateTime latest = SafeLastWrite(Path.Combine(attemptDir, "STATE"));
        latest = Max(latest, SafeLastWrite(Path.Combine(attemptDir, "journal.jsonl")));
        latest = Max(latest, SafeLastWrite(Path.Combine(attemptDir, "pages")));

        try
        {
            string pagesDir = Path.Combine(attemptDir, "pages");
            if (Directory.Exists(pagesDir))
            {
                foreach (string file in Directory.EnumerateFiles(pagesDir))
                {
                    latest = Max(latest, SafeLastWrite(file));
                }
            }
        }
        catch (IOException)
        {
            // Fall back to what was readable.
        }

        return latest;
    }

    private static DateTime SafeLastWrite(string path)
    {
        try
        {
            return File.Exists(path) ? File.GetLastWriteTimeUtc(path)
                : Directory.Exists(path) ? Directory.GetLastWriteTimeUtc(path)
                : DateTime.UnixEpoch;
        }
        catch (IOException)
        {
            return DateTime.UnixEpoch;
        }
    }

    private static DateTime Max(DateTime a, DateTime b) => a > b ? a : b;
}
