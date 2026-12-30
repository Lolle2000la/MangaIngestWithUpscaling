using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Helpers;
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

    /// <summary>
    ///     How many terminal (<see cref="PageSpoolState.Abandoned"/>, <see cref="PageSpoolState.Published"/>
    ///     or <see cref="PageSpoolState.Quarantined"/>) attempts a task key keeps before a fresh attempt
    ///     prunes the oldest unlocked ones. Keeping a small tail lets diagnostics and tests observe the
    ///     most recent transitions while bounding a task key whose identity churns indefinitely.
    /// </summary>
    internal const int RetainedTerminalAttemptsPerTask = 8;

    /// <summary>
    ///     Upper bound on terminal attempts renamed by one fresh open, so a large pre-existing backlog
    ///     cannot pin the global spool root lock for long; the next open or the sweep finishes the
    ///     rest. Only a handful of cheap probes/renames per selected attempt run under the lock.
    /// </summary>
    internal const int MaxPrunedTerminalAttemptsPerOpen = 16;

    private readonly object _reconcileGate = new();
    private readonly object _accountingGate = new();
    private readonly object _sweepGate = new();
    private long _approxTotalBytes;
    private long _accountingVersion;
    private int _reconciled;
    private volatile bool _shutDown;
    private volatile Func<string, bool>? _pinnedKeyPredicate;

    /// <summary>
    ///     Registers a predicate identifying task/staging keys owned by non-terminal jobs. Pinned
    ///     attempts are counted toward <c>ActiveBytes</c> and never reclaimed by staleness or
    ///     soft-limit LRU eviction during <see cref="Sweep" />.
    /// </summary>
    public void SetPinnedKeyPredicate(Func<string, bool>? predicate) =>
        _pinnedKeyPredicate = predicate;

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
    ///     Runs the global lazy reconcile once outside any per-task spool lock; equivalent to
    ///     <see cref="PrepareForOpen(CancellationToken)"/> with <see cref="CancellationToken.None"/>
    ///     (see that overload for the full contract).
    /// </summary>
    public void PrepareForOpen() => PrepareForOpen(CancellationToken.None);

    /// <summary>
    ///     Runs the store's global lazy reconcile (the first-use sweep and the capacity check that
    ///     follows it) once, outside any per-task spool lock, so a caller about to open several
    ///     attempts can pay for it up front instead of under each open's locks. Run it only when a
    ///     new, adopted or fresh attempt is actually needed — held-attempt reuse short-circuits
    ///     before any reconcile (see <see cref="FindReusableHeldAttempt"/> and
    ///     <see cref="TryReuseHeldAttempt"/>) and must not pay for the sweep or the capacity check.
    ///     <paramref name="cancellationToken"/> aborts the sweep and the root-lock waits it takes.
    ///     Throws <see cref="PageSpoolException"/> after shutdown and
    ///     <see cref="PageSpoolCapacityException"/> when the spool stays over its soft limit.
    /// </summary>
    public void PrepareForOpen(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_shutDown)
        {
            throw new PageSpoolException(
                "The page spool is shutting down; no new attempts are opened."
            );
        }

        EnsureReconciled(cancellationToken);
    }

    /// <summary>
    ///     Tests whether <paramref name="attempt"/> is still this store's held, active attempt and
    ///     its manifest matches <paramref name="request"/>; when it does, the attempt is touched so
    ///     a sweep treats it as live. This is the same short-circuit
    ///     <see cref="OpenOrAdopt(PageSpoolOpenRequest, CancellationToken, bool)"/> applies to a
    ///     held attempt — before the global reconcile and the soft-limit check — so a caller
    ///     reusing a held session never runs a global sweep under its own locks and is never
    ///     refused by the soft limit. Returns <see langword="false"/> after shutdown (and for a
    ///     closed, non-active, unheld or mismatched attempt) instead of throwing, so the caller
    ///     falls through to <see cref="PrepareForOpen(CancellationToken)"/> and the open, which
    ///     then rejects with <see cref="PageSpoolException"/>.
    /// </summary>
    public bool TryReuseHeldAttempt(PageSpoolAttempt attempt, PageSpoolOpenRequest request)
    {
        if (_shutDown)
        {
            return false;
        }

        lock (attempt.CommitGate)
        {
            if (attempt.Closed || attempt.State != PageSpoolState.Active)
            {
                return false;
            }

            if (
                !_openAttempts.TryGetValue(attempt.Directory, out PageSpoolAttempt? held)
                || !ReferenceEquals(held, attempt)
            )
            {
                return false;
            }

            if (!ManifestMatchesRequest(attempt.Manifest, request))
            {
                return false;
            }

            attempt.LastTouchedUtc = DateTime.UtcNow;
            return true;
        }
    }

    /// <summary>
    ///     Finds an attempt this store already holds that is active and whose manifest matches
    ///     <paramref name="request"/>, without running the reconcile or scanning disk: the same
    ///     held-attempt short-circuit <see cref="OpenOrAdopt(PageSpoolOpenRequest, CancellationToken, bool)"/>
    ///     applies before its global reconcile and soft-limit check. <c>PageStreamSpool</c> uses it
    ///     so a held-session reuse neither runs a reconcile under its session lease nor is refused
    ///     by the soft limit; <see langword="null"/> means the caller must run
    ///     <see cref="PrepareForOpen(CancellationToken)"/> and
    ///     <see cref="OpenOrAdopt(PageSpoolOpenRequest, CancellationToken, bool)"/> instead.
    ///     Mismatched held attempts are left alone here (never closed by this check), and closed
    ///     handles encountered on the way are dropped from the held set. Returns
    ///     <see langword="null"/> after shutdown.
    /// </summary>
    public PageSpoolAttempt? FindReusableHeldAttempt(PageSpoolOpenRequest request)
    {
        if (_shutDown)
        {
            return null;
        }

        string safeKey = SanitizeTaskKey(request.TaskKey);
        string taskDir = Path.Combine(SpoolParent, safeKey);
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

                if (
                    attempt.State == PageSpoolState.Active
                    && ManifestMatchesRequest(attempt.Manifest, request)
                )
                {
                    attempt.LastTouchedUtc = DateTime.UtcNow;
                    return attempt;
                }
            }
        }

        return null;
    }

    /// <summary>
    ///     Returns the attempt serving <paramref name="request"/>; equivalent to
    ///     <see cref="OpenOrAdopt(PageSpoolOpenRequest, CancellationToken, bool)"/> with
    ///     <see cref="CancellationToken.None"/> and no reconcile skip (see that overload for the
    ///     full contract).
    /// </summary>
    public PageSpoolAttempt OpenOrAdopt(PageSpoolOpenRequest request) =>
        OpenOrAdopt(request, CancellationToken.None);

    /// <summary>
    ///     Returns the attempt serving <paramref name="request"/>: an existing on-disk attempt whose
    ///     manifest matches is adopted (its journal revalidated), a matching attempt this store
    ///     already holds is reused, and anything else gets a fresh attempt. Attempts already in a
    ///     terminal STATE (Abandoned, Published or Quarantined) are skipped on STATE alone before
    ///     their manifest is parsed or their lock is probed; a non-terminal attempt with a corrupt or
    ///     newer-schema manifest is quarantined. Opening pre-scans the task directory's STATE outside
    ///     the root lock (the locked scan reuses it), and creating a fresh attempt prunes excess
    ///     unlocked terminal attempts for the task key down to
    ///     <see cref="RetainedTerminalAttemptsPerTask"/> in batches of at most
    ///     <see cref="MaxPrunedTerminalAttemptsPerOpen"/> oldest excess per open (preselected and
    ///     measured outside the lock, revalidated/renamed/accounted under it; a very large backlog
    ///     therefore needs repeated opens and the sweep finishes the rest). An attempt actively
    ///     locked by another owner that is not closing raises
    ///     <see cref="PageSpoolContentionException"/>; an attempt observed terminal — even if still
    ///     briefly locked by an owner closing it — is skipped and a fresh attempt may be created
    ///     beside it; an over-limit spool whose sweep cannot reclaim enough raises
    ///     <see cref="PageSpoolCapacityException"/>. The global lazy reconcile runs here unless
    ///     <paramref name="skipReconcile"/> is set (callers that already ran
    ///     <see cref="PrepareForOpen"/> outside their per-task locks set it);
    ///     <paramref name="cancellationToken"/> aborts the reconcile and the root-lock wait.
    /// </summary>
    public PageSpoolAttempt OpenOrAdopt(
        PageSpoolOpenRequest request,
        CancellationToken cancellationToken,
        bool skipReconcile = false
    )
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

        if (!skipReconcile)
        {
            EnsureReconciled(cancellationToken);
        }

        // Outside the root lock: read every attempt's STATE once (reused by the scan below) and, only
        // when the task key has excess terminal attempts, select the bounded prune batch and compute
        // its page bytes while no lock is held. Terminal attempts are sealed and immutable, so the
        // selected byte counts stay valid; the locked pass below revalidates their sentinels before
        // renaming and subtracting atomically.
        TaskDirPreScan preScan = PreScanTaskDir(taskDir);

        var renamedForDeletion = new List<string>();
        try
        {
            using (
                PageSpoolRootLock.Acquire(
                    SpoolParent,
                    timeout: null,
                    cancellationToken: cancellationToken
                )
            )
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

                        // A terminal attempt is already dead to adoption, so skip it before parsing a
                        // manifest that may be corrupt or from the future — and without quarantining
                        // or locking it. Leftovers are pruned below or swept.
                        PageSpoolState state = preScan.States.TryGetValue(
                            attemptDir,
                            out PageSpoolState preScannedState
                        )
                            ? preScannedState
                            : ReadState(attemptDir);
                        if (IsTerminalAdoptionState(state))
                        {
                            continue;
                        }

                        BeforeManifestReadForTests?.Invoke(attemptDir);
                        (PageSpoolManifest? manifest, bool newerSchema) = ReadManifest(attemptDir);
                        if (manifest is null || newerSchema)
                        {
                            // Corrupt or from the future: unusable, and never adoptable. Quarantine
                            // it so the task key can be opened cleanly.
                            QuarantineAttempt(taskDir, attemptDir);
                            continue;
                        }

                        if (!ManifestMatchesRequest(manifest, request))
                        {
                            MarkAbandonedIfUnlocked(attemptDir);
                            continue;
                        }

                        // A matching attempt locked by another owner means busy, not broken: surface
                        // the contention instead of creating a competing attempt beside it. But the
                        // lock may be this very store's — a concurrent open on the same instance can
                        // register the attempt between the pre-scan check and here, so re-check the
                        // held set first.
                        BeforeAttemptProbeForTests?.Invoke(attemptDir);
                        if (
                            !PageSpoolAttemptLock.TryProbe(
                                attemptDir,
                                out PageSpoolAttemptLock? probe
                            )
                        )
                        {
                            PageSpoolAttempt? heldByThisStore = FindHeldAttempt(taskDir, request);
                            if (heldByThisStore is not null)
                            {
                                return heldByThisStore;
                            }

                            // The attempt may have been a held handle this store was closing for a
                            // concurrent request: its lock is released while the handle leaves the
                            // held set, so the re-check above can miss it just before the lock is
                            // free. Probe once more before reporting contention — a genuine other
                            // owner still holds the lock and still raises. An owner that went
                            // terminal and released the lock in between makes this second probe
                            // succeed, and the adoptability re-read under the probe then skips the
                            // sealed candidate; a still-locked attempt takes the single STATE read
                            // below instead.
                            if (
                                !PageSpoolAttemptLock.TryProbe(
                                    attemptDir,
                                    out PageSpoolAttemptLock? secondProbe
                                )
                            )
                            {
                                // Still locked after the re-probe: this is the only STATE read on
                                // the locked path. An owner closing the attempt writes the terminal
                                // STATE before releasing the lock, so a terminal STATE observed
                                // here is a close in progress — the candidate is skipped instead
                                // of surfacing retryable contention.
                                if (IsTerminalAdoptionState(ReadState(attemptDir)))
                                {
                                    continue;
                                }

                                throw new PageSpoolContentionException(
                                    $"Attempt '{name}' for task key '{safeKey}' is locked by another owner."
                                );
                            }

                            probe = secondProbe;
                        }

                        // An owner that closed the attempt writes STATE
                        // (Published/Abandoned/Quarantined) before releasing its lock, so a close
                        // that raced the STATE reads and probes above can only be observed now.
                        // Re-read while holding the probe: the attempt must not be adopted (and its
                        // terminal state overwritten with Active) once it was sealed.
                        bool adoptable;
                        try
                        {
                            adoptable = !IsTerminalAdoptionState(ReadState(attemptDir));
                        }
                        finally
                        {
                            probe?.Dispose();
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

                // No matching attempt: prune excess unlocked terminal attempts before adding the
                // fresh one, so repeated identity churn cannot grow a task directory without bound.
                PruneTerminalAttempts(preScan.PruneCandidates, renamedForDeletion);

                // Test seam: runs while the root lock is still held, after the prune renamed its
                // candidates and subtracted their bytes atomically, so a test can prove the
                // subtraction happens under the lock rather than after it is released.
                AfterPruneAccountingForTests?.Invoke();

                // Create the fresh one under the same root lock, so a concurrent opener can never
                // create a competing attempt beside it.
                return CreateNewAttempt(taskDir, safeKey, request);
            }
        }
        finally
        {
            if (renamedForDeletion.Count > 0)
            {
                // Subtracting the pruned bytes already happened atomically with the rename under the
                // root lock; only the recursive deletes run outside it here.
                BeforePruneCleanupForTests?.Invoke();
                DeletePrunedDirectories(renamedForDeletion);
            }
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
    /// <param name="pageMetadata">
    ///     Per-page execution metadata to journal with the page and record on the attempt. A
    ///     replacement commit replaces the previous entry for the index (and drops it when null,
    ///     since the old metadata described the old bytes). On <see cref="PageSpoolCommitResult.Duplicate"/>
    ///     the existing record is kept when the attempt already holds metadata for the index, but
    ///     supplied metadata is never discarded: when the attempt holds none, an updated record
    ///     (same bytes, plus the metadata) is appended — the last structurally valid record per
    ///     index is the authoritative one, and the superseded record forces a clean journal rewrite
    ///     on the next load.
    /// </param>
    public PageSpoolCommitResult CommitPage(
        PageSpoolAttempt attempt,
        int pageIndex,
        string tempPath,
        long maxBytes,
        PageUpscaleMetadata? pageMetadata = null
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
                        // The page keeps its bytes, but a re-commit may still carry metadata the
                        // attempt does not hold for the index (e.g. the first commit crashed before
                        // journalling it, or the metadata arrived on a later retry): journal the
                        // updated record instead of dropping it. The last structurally valid record
                        // per index wins on load, so the superseded record is harmless and forces
                        // the clean rewrite the journal performs on the next load.
                        if (
                            pageMetadata is not null
                            && !attempt.PageMetadata.ContainsKey(pageIndex)
                        )
                        {
                            PageSpoolJournal.Append(
                                attempt,
                                pageIndex,
                                length,
                                sha256,
                                pageMetadata
                            );
                            RecordPageMetadata(attempt, pageIndex, pageMetadata);
                            Touch(attempt);
                        }

                        return PageSpoolCommitResult.Duplicate;
                    }

                    // The page file is on disk but was never journaled (a crash between the move and
                    // the append): repair the journal instead of dropping a durable page.
                    PageSpoolJournal.Append(attempt, pageIndex, length, sha256, pageMetadata);
                    attempt.Completed.Add(pageIndex);
                    attempt.PageSizes[pageIndex] = length;
                    RecordPageMetadata(attempt, pageIndex, pageMetadata);
                    attempt.TotalBytes += length - previous;
                    Touch(attempt);
                    AddApproxBytes(length - previous);
                    return PageSpoolCommitResult.Committed;
                }
            }

            File.Move(tempPath, pagePath, overwrite: true);
            PageSpoolJournal.Append(attempt, pageIndex, length, sha256, pageMetadata);

            attempt.Completed.Add(pageIndex);
            attempt.PageSizes[pageIndex] = length;
            RecordPageMetadata(attempt, pageIndex, pageMetadata);
            attempt.TotalBytes += length - previous;
            Touch(attempt);
            AddApproxBytes(length - previous);
            return PageSpoolCommitResult.Committed;
        }
    }

    /// <summary>
    ///     Records the committed metadata for one page on the attempt, replacing any earlier entry:
    ///     a re-commit describes new bytes, so the metadata of the bytes it replaced must not survive
    ///     it. Null metadata drops the entry rather than leaving stale data behind. Callers hold the
    ///     attempt commit gate.
    /// </summary>
    private static void RecordPageMetadata(
        PageSpoolAttempt attempt,
        int pageIndex,
        PageUpscaleMetadata? pageMetadata
    )
    {
        if (pageMetadata is not null)
        {
            attempt.PageMetadata[pageIndex] = pageMetadata;
        }
        else
        {
            attempt.PageMetadata.Remove(pageIndex);
        }
    }

    /// <summary>
    ///     Brings a page that was produced outside the spool (a local-engine output file) into the
    ///     spool: the source is copied — or moved when that lands on the same volume — into a unique
    ///     temp under the pages directory, flushed, then committed. The source is only deleted on a
    ///     successful commit, and a failed commit restores a moved source, so a failure never costs
    ///     the caller its file.
    /// </summary>
    /// <param name="pageMetadata">
    ///     Per-page execution metadata journaled with the page; see
    ///     <see cref="CommitPage(PageSpoolAttempt, int, string, long, PageUpscaleMetadata)" /> for the
    ///     duplicate semantics.
    /// </param>
    public async Task<PageSpoolCommitResult> ImportPageAsync(
        PageSpoolAttempt attempt,
        int pageIndex,
        string sourceFilePath,
        bool deleteSource,
        long maxBytes,
        CancellationToken cancellationToken,
        PageUpscaleMetadata? pageMetadata = null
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
            // The move path is only safe when the caller may lose the source anyway and both
            // paths share a device: a failed commit would have to put it back, and .NET's
            // File.Move swallows EXDEV and silently copies onto tempPath. Otherwise copy directly
            // with fsync, so the source is never at risk.
            if (deleteSource && SafeFileMove.AreSameDevice(sourceFilePath, tempPath))
            {
                try
                {
                    File.Move(sourceFilePath, tempPath);
                    movedSource = true;
                }
                catch (IOException)
                {
                    // Remove any partial temp left behind so FileMode.CreateNew below succeeds.
                    PageSpoolFileIo.TryDelete(tempPath);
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

            PageSpoolCommitResult result = CommitPage(
                attempt,
                pageIndex,
                tempPath,
                maxBytes,
                pageMetadata
            );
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
                    SafeFileMove.Move(tempPath, sourceFilePath, overwrite: true, tempTag: "spool");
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
                    SafeFileMove.Move(tempPath, sourceFilePath, overwrite: true, tempTag: "spool");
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
    ///     Marks the attempt's state, releases its lock and detaches it from this store, in that
    ///     order: the store stops handing out the handle only after the close has run. The
    ///     close-before-detach sequence is exception-safe — the detach runs even if the
    ///     best-effort STATE write or the lock dispose throws — but the terminal STATE is not
    ///     guaranteed to be on disk, because that write is best effort. The directory is left on
    ///     disk for the sweep.
    /// </summary>
    public void CloseAttempt(PageSpoolAttempt attempt, PageSpoolState state)
    {
        try
        {
            attempt.Close(state);
        }
        finally
        {
            DetachAttempt(attempt);
        }
    }

    /// <summary>
    ///     Removes a held attempt from this store's open set without closing it: the attempt keeps
    ///     its lock and STATE until a caller closes it. A concurrent opener cannot pick up the
    ///     detached handle and wrap it; it either sees the still-held lock as contention or observes
    ///     the terminal STATE once the close writes it.
    /// </summary>
    public void DetachAttempt(PageSpoolAttempt attempt)
    {
        _openAttempts.TryRemove(
            new KeyValuePair<string, PageSpoolAttempt>(attempt.Directory, attempt)
        );
    }

    /// <summary>
    ///     Reclaims a detached attempt directory with the same root-lock protocol the sweep and
    ///     prune use; equivalent to <see cref="DeleteAttemptDirectory(string, CancellationToken)"/>
    ///     with <see cref="CancellationToken.None"/> (see that overload for the full contract).
    /// </summary>
    public void DeleteAttemptDirectory(string directory) =>
        DeleteAttemptDirectory(directory, CancellationToken.None);

    /// <summary>
    ///     Reclaims a detached attempt directory with the same root-lock protocol the sweep and
    ///     prune use: under the spool root lock the directory is renamed to a unique
    ///     <c>deleting-*</c> sibling, and the recursive delete runs outside the lock. Renaming
    ///     under the lock is what keeps a concurrent open scan (which also holds the root lock)
    ///     from ever observing a half-deleted attempt: it sees either the terminal attempt
    ///     (skipped) or the <c>deleting-*</c> entry (ignored by open scans). A crash between the
    ///     rename and the delete leaves a <c>deleting-*</c> directory for the sweep to reclaim.
    ///     <paramref name="cancellationToken"/> aborts the root-lock wait.
    ///     Best-effort: a rename that fails leaves the directory for the sweep.
    /// </summary>
    public void DeleteAttemptDirectory(string directory, CancellationToken cancellationToken)
    {
        if (Path.GetDirectoryName(directory) is null)
        {
            return;
        }

        var renamedForDeletion = new List<string>();
        using (
            PageSpoolRootLock.Acquire(
                SpoolParent,
                timeout: null,
                RootLockContendedForTests,
                cancellationToken
            )
        )
        {
            if (!Directory.Exists(directory))
            {
                return;
            }

            if (!TryRenameForDeletion(directory, renamedForDeletion))
            {
                _logger.LogDebug(
                    "Failed to rename spool attempt directory {Directory} for deletion; leaving it for the sweep.",
                    directory
                );
                return;
            }
        }

        DeleteRenamedDirectories(renamedForDeletion);
    }

    /// <summary>
    ///     Marks every open attempt Interrupted and releases its locks so a later store instance can
    ///     adopt the completed pages. No directory is deleted. Idempotent; new opens raise
    ///     <see cref="PageSpoolException"/> afterwards.
    /// </summary>
    public void ShutdownGracefully()
    {
        _shutDown = true;
        try
        {
            foreach (PageSpoolAttempt attempt in _openAttempts.Values.ToArray())
            {
                try
                {
                    CloseAttempt(attempt, PageSpoolState.Interrupted);
                }
                catch (Exception ex)
                {
                    // One throwing close must not abort the rest: every held handle still gets its
                    // turn, and the open set is cleared below regardless.
                    _logger.LogWarning(
                        ex,
                        "Failed to interrupt spool attempt '{Attempt}' during shutdown.",
                        attempt.AttemptId
                    );
                }
            }
        }
        finally
        {
            _openAttempts.Clear();
        }
    }

    /// <summary>
    ///     Sweeps with the given retention and stale-attempt window, without cancellation; see
    ///     <see cref="Sweep(TimeSpan, TimeSpan?, CancellationToken)"/> for the full contract.
    /// </summary>
    public PageSpoolSweepResult Sweep(TimeSpan retention, TimeSpan? staleAttemptRetention = null) =>
        Sweep(retention, staleAttemptRetention, CancellationToken.None);

    /// <summary>
    ///     Sweeps with the given retention and the default stale-attempt window; see
    ///     <see cref="Sweep(TimeSpan, TimeSpan?, CancellationToken)"/> for the full contract.
    /// </summary>
    public PageSpoolSweepResult Sweep(TimeSpan retention, CancellationToken cancellationToken) =>
        Sweep(retention, null, cancellationToken);

    /// <summary>
    ///     Reconciles the spool: reclaims stale idle attempts (Interrupted, Abandoned, Committed,
    ///     Published, quarantined leftovers; an unlocked Active attempt is a crash leftover and
    ///     counts as Interrupted), cleans orphan temp files, and — when the soft limit is enabled
    ///     and the spool is over it — evicts idle attempts oldest-touch first down to 80% of the
    ///     limit. Active (locked) attempts are never deleted.
    ///     <para>
    ///     The global spool root lock is held only for short structural work. It snapshots the task
    ///     and attempt directories, then the expensive read-only inspection (page-directory byte
    ///     totals, latest-write times, orphan temp path discovery, quarantine/deleting stats) runs
    ///     outside it. A second short locked pass probes each attempt lock without writing
    ///     (<see cref="PageSpoolAttemptLock.TryProbe"/>), revalidates the cheap STATE/journal/pages
    ///     mtime sentinels captured while inspecting to skip attempts mutated or adopted concurrently,
    ///     deletes orphan temps while the probe is held, disposes the probe before any directory
    ///     rename, and performs the stale/LRU/quarantine/deleting renames. Recursive deletes run
    ///     outside the root lock; a final short locked pass removes task-key directories this sweep
    ///     emptied. In-process sweeps are serialized; the reconciled byte total is only written when
    ///     no concurrent accounting change happened, otherwise the sweep applies its own deletion
    ///     delta so concurrent commits/adoptions are never overwritten.
    ///     </para>
    ///     The non-cancelling overloads
    ///     <see cref="Sweep(TimeSpan, TimeSpan?)"/> and
    ///     <see cref="Sweep(TimeSpan, CancellationToken)"/> forward here with
    ///     <see cref="CancellationToken.None"/>; the latter uses the default stale-attempt window.
    /// </summary>
    public PageSpoolSweepResult Sweep(
        TimeSpan retention,
        TimeSpan? staleAttemptRetention,
        CancellationToken cancellationToken
    ) => Sweep(retention, staleAttemptRetention, null, null, cancellationToken);

    /// <summary>
    ///     Sweeps the spool using optional soft-limit eviction overrides so callers with an
    ///     admission controller can trigger eviction at their high-water mark and reclaim down
    ///     below their low-water hysteresis threshold.
    /// </summary>
    public PageSpoolSweepResult Sweep(
        TimeSpan retention,
        TimeSpan? staleAttemptRetention,
        long? evictAboveBytes,
        long? evictToBytes,
        CancellationToken cancellationToken = default
    ) =>
        Sweep(
            retention,
            staleAttemptRetention,
            evictAboveBytes,
            evictToBytes,
            terminalRetention: null,
            cancellationToken
        );

    /// <summary>
    ///     Sweeps the spool using optional soft-limit eviction overrides and an optional shorter
    ///     retention window for terminal (<see cref="PageSpoolState.Published"/> /
    ///     <see cref="PageSpoolState.Abandoned"/>) attempts that are never resumable.
    /// </summary>
    public PageSpoolSweepResult Sweep(
        TimeSpan retention,
        TimeSpan? staleAttemptRetention,
        long? evictAboveBytes,
        long? evictToBytes,
        TimeSpan? terminalRetention,
        CancellationToken cancellationToken = default
    )
    {
        lock (_sweepGate)
        {
            return SweepCore(
                retention,
                staleAttemptRetention,
                evictAboveBytes,
                evictToBytes,
                terminalRetention,
                cancellationToken
            );
        }
    }

    private PageSpoolSweepResult SweepCore(
        TimeSpan retention,
        TimeSpan? staleAttemptRetention,
        long? evictAboveBytes,
        long? evictToBytes,
        TimeSpan? terminalRetention,
        CancellationToken cancellationToken
    )
    {
        TimeSpan stale = staleAttemptRetention ?? retention;
        DateTime staleCutoff = DateTime.UtcNow - stale;
        DateTime terminalCutoff = DateTime.UtcNow - (terminalRetention ?? stale);
        DateTime retentionCutoff = DateTime.UtcNow - retention;

        // Phase 1: snapshot the directory layout under the root lock. Cheap: names only, no page
        // enumeration and no stats.
        var attemptDirs = new List<string>();
        var quarantineDirs = new List<string>();
        var deletingDirs = new List<string>();
        long accountingVersionAtInspection;
        using (
            PageSpoolRootLock.Acquire(
                SpoolParent,
                timeout: null,
                cancellationToken: cancellationToken
            )
        )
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

                    foreach (string entry in Directory.EnumerateDirectories(taskDir))
                    {
                        string name = Path.GetFileName(entry);
                        if (name.StartsWith("attempt-", StringComparison.Ordinal))
                        {
                            attemptDirs.Add(entry);
                        }
                        else if (name.StartsWith("deleting-", StringComparison.Ordinal))
                        {
                            deletingDirs.Add(entry);
                        }
                        else if (name.StartsWith("quarantine-", StringComparison.Ordinal))
                        {
                            quarantineDirs.Add(entry);
                        }
                    }
                }
            }

            // Must be captured while the snapshot lock is still held: any attempt created or
            // committed after the snapshot is missing from `attemptDirs` but increments the version,
            // so capturing it later would bake that change into the baseline and let the final
            // reconcile overwrite the new bytes with a snapshot total that never saw them.
            lock (_accountingGate)
            {
                accountingVersionAtInspection = _accountingVersion;
            }

            // Test seam: runs inside the snapshot lock immediately after the baseline capture. A
            // test injects an accounting delta here; moving the baseline capture outside the lock
            // (after this hook) would include the delta in the baseline and fail the assertion.
            AfterSweepBaselineForTests?.Invoke();
        }

        // Test seam: runs after the Phase 1 snapshot lock is released and after the accounting
        // baseline was captured, before the expensive inspection starts. A test can create and
        // commit a new attempt here to prove the sweep does not overwrite those bytes.
        AfterSweepSnapshotForTests?.Invoke();

        // Phase 2: expensive read-only inspection, outside the root lock so openers, adopters and
        // committers are not blocked behind page-directory walks.
        var attemptInspections = new List<AttemptInspection>(attemptDirs.Count);
        foreach (string attemptDir in attemptDirs)
        {
            AttemptSentinels sentinels = CaptureSentinels(attemptDir);
            DateTime touched = LatestWriteUtc(attemptDir);
            long bytes = DirectoryBytes(attemptDir);
            List<string> orphanTemps = FindOrphanTempFiles(attemptDir);
            attemptInspections.Add(
                new AttemptInspection(attemptDir, sentinels, touched, bytes, orphanTemps)
            );
        }

        var quarantineInspections = new List<EntryInspection>(quarantineDirs.Count);
        foreach (string quarantineDir in quarantineDirs)
        {
            long bytes = DirectoryBytes(quarantineDir);
            DateTime touched;
            try
            {
                touched = Directory.GetLastWriteTimeUtc(quarantineDir);
            }
            catch (IOException)
            {
                // Vanished between the snapshot and the stat: nothing to do.
                continue;
            }

            quarantineInspections.Add(new EntryInspection(quarantineDir, bytes, touched));
        }

        var deletingInspections = new List<EntryInspection>(deletingDirs.Count);
        foreach (string deletingDir in deletingDirs)
        {
            DateTime touched;
            try
            {
                touched = Directory.GetLastWriteTimeUtc(deletingDir);
            }
            catch (IOException)
            {
                // Vanished between the snapshot and the stat: nothing to do.
                continue;
            }

            deletingInspections.Add(new EntryInspection(deletingDir, 0, touched));
        }

        // Test seam: runs after the expensive inspection and before the root lock is re-taken, so a
        // test can prove a concurrent open/adopt/commit proceeds while the sweep is paused here.
        AfterSweepInspectionForTests?.Invoke();

        long activeBytes = 0;
        long totalBytes = 0;
        int deletedCount = 0;
        long deletedBytes = 0;
        var renamedForDeletion = new List<string>();
        var idle = new List<(string Directory, long Bytes, DateTime Touched, bool IsTerminal)>();
        var staleDeletes = new List<(string Directory, long Bytes)>();

        // Phase 3: short validation and structural mutation under the root lock. Every probe here is
        // a non-writing one and is disposed before any rename.
        using (
            PageSpoolRootLock.Acquire(
                SpoolParent,
                timeout: null,
                cancellationToken: cancellationToken
            )
        )
        {
            foreach (AttemptInspection inspection in attemptInspections)
            {
                string attemptDir = inspection.Directory;
                if (!PageSpoolAttemptLock.TryProbe(attemptDir, out PageSpoolAttemptLock? probe))
                {
                    // Locked means another owner is active: protected, never deleted.
                    if (Directory.Exists(attemptDir))
                    {
                        activeBytes += inspection.Bytes;
                        totalBytes += inspection.Bytes;
                    }

                    continue;
                }

                try
                {
                    if (!Directory.Exists(attemptDir))
                    {
                        // Pruned between the snapshot and here.
                        continue;
                    }

                    if (CaptureSentinels(attemptDir) != inspection.Sentinels)
                    {
                        // Mutated or adopted concurrently: leave it untouched and only account for
                        // what is still there (conservatively using the inspected bytes).
                        totalBytes += inspection.Bytes;
                        continue;
                    }

                    // Orphan temps belong to a write that died before committing; the probe proves
                    // no live writer owns them, so they can be removed while the probe is held.
                    foreach (string orphanTemp in inspection.OrphanTemps)
                    {
                        PageSpoolFileIo.TryDelete(orphanTemp);
                    }

                    totalBytes += inspection.Bytes;

                    // An unlocked Active attempt is a crash leftover: treat it as Interrupted so
                    // staleness and LRU eviction can reclaim it.
                    PageSpoolState state = inspection.Sentinels.State;
                    PageSpoolState effective =
                        state == PageSpoolState.Active ? PageSpoolState.Interrupted : state;
                    bool isTerminal =
                        effective is PageSpoolState.Published or PageSpoolState.Abandoned;

                    // Non-terminal attempts owned by a non-terminal job (e.g. sitting unlocked
                    // between UpscalePages and FinalizeUpscale) are pinned so the sweep never
                    // evicts them. Terminal attempts (Published/Abandoned) can never be resumed,
                    // so a later job for the same chapter must not pin old finished output.
                    string? parentTaskKey = Path.GetFileName(Path.GetDirectoryName(attemptDir));
                    if (
                        !isTerminal
                        && parentTaskKey is not null
                        && _pinnedKeyPredicate is { } pinned
                        && pinned(parentTaskKey)
                    )
                    {
                        activeBytes += inspection.Bytes;
                        continue;
                    }

                    DateTime attemptCutoff = isTerminal ? terminalCutoff : staleCutoff;
                    if (IsSweepReclaimable(effective) && inspection.TouchedUtc < attemptCutoff)
                    {
                        staleDeletes.Add((attemptDir, inspection.Bytes));
                    }
                    else if (effective != PageSpoolState.Quarantined)
                    {
                        idle.Add((attemptDir, inspection.Bytes, inspection.TouchedUtc, isTerminal));
                    }
                }
                finally
                {
                    probe?.Dispose();
                }
            }

            foreach (EntryInspection quarantine in quarantineInspections)
            {
                string quarantineDir = quarantine.Directory;
                if (!Directory.Exists(quarantineDir))
                {
                    continue;
                }

                // Read the sentinel before probing to narrow the race window.
                DateTime touched;
                try
                {
                    touched = Directory.GetLastWriteTimeUtc(quarantineDir);
                }
                catch (IOException)
                {
                    continue;
                }

                totalBytes += quarantine.Bytes;
                if (!PageSpoolAttemptLock.TryProbe(quarantineDir, out PageSpoolAttemptLock? probe))
                {
                    activeBytes += quarantine.Bytes;
                    continue;
                }

                try
                {
                    if (touched == quarantine.TouchedUtc && touched < retentionCutoff)
                    {
                        staleDeletes.Add((quarantineDir, quarantine.Bytes));
                    }
                }
                finally
                {
                    probe?.Dispose();
                }
            }

            foreach (EntryInspection deleting in deletingInspections)
            {
                string deletingDir = deleting.Directory;
                if (!Directory.Exists(deletingDir))
                {
                    continue;
                }

                try
                {
                    DateTime touched = Directory.GetLastWriteTimeUtc(deletingDir);
                    if (touched == deleting.TouchedUtc && touched < retentionCutoff)
                    {
                        // Leftover from a sweep that died mid-delete: reclaim it once it is old.
                        renamedForDeletion.Add(deletingDir);
                    }
                }
                catch (IOException)
                {
                    // Vanished between the snapshot and here: nothing to do.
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

            // Soft-limit eviction: evict terminal attempts (Published/Abandoned) before resumable
            // ones, then oldest-touched first, down to the low water mark.
            long triggerBytes = evictAboveBytes ?? SoftLimitBytes;
            if (SoftLimitEnabled && totalBytes > triggerBytes)
            {
                long lowWater = evictToBytes ?? (SoftLimitBytes - (SoftLimitBytes / 5));
                bool warnedRenameFailure = false;
                foreach (
                    (string directory, long bytes, DateTime _, bool _) in idle.OrderBy(entry =>
                            entry.IsTerminal ? 0 : 1
                        )
                        .ThenBy(entry => entry.Touched)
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

        // Phase 4: recursive deletes run outside the root lock: they can be many gigabytes and must
        // not wedge openers behind the sweep.
        DeleteRenamedDirectories(renamedForDeletion);

        // Phase 5: reclaim task-key directories this sweep emptied, under a short root lock so an
        // opener cannot add an attempt between the emptiness check and the delete. It runs after the
        // recursive deletes: inside Phase 3 the task directory still holds its `deleting-*` child.
        using (
            PageSpoolRootLock.Acquire(
                SpoolParent,
                timeout: null,
                cancellationToken: cancellationToken
            )
        )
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
        }

        // Reconcile the approximation only when no concurrent accounting change happened since the
        // inspection snapshot; otherwise apply this sweep's own deletion delta to the live value so
        // concurrent commits/adoptions are not overwritten.
        lock (_accountingGate)
        {
            if (_accountingVersion == accountingVersionAtInspection)
            {
                Volatile.Write(ref _approxTotalBytes, totalBytes);
            }
            else
            {
                Volatile.Write(
                    ref _approxTotalBytes,
                    Math.Max(0, Volatile.Read(ref _approxTotalBytes) - deletedBytes)
                );
            }

            _accountingVersion++;
        }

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
    private void EnsureReconciled(CancellationToken cancellationToken)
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

            Sweep(TimeSpan.FromHours(24), cancellationToken);
            Volatile.Write(ref _reconciled, 1);
        }

        long current = Volatile.Read(ref _approxTotalBytes);
        if (SoftLimitEnabled && current > SoftLimitBytes)
        {
            // The soft limit is eviction-only for unpinned/terminal attempts; never block a
            // scheduled task just because remaining active/pinned attempts exceed it.
            _logger.LogWarning(
                "Admitting new spool attempt while over soft limit: {Bytes} bytes spooled vs {Limit} byte soft limit (remaining attempts are active or pinned).",
                current,
                SoftLimitBytes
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
                // a fresh attempt beside it. Close leaves the handle closed and its lock reference
                // cleared even when it throws (e.g. its lock dispose fails), so the detach runs
                // regardless: a throwing close must still leave the held set without the handle.
                try
                {
                    attempt.Close(PageSpoolState.Abandoned);
                }
                finally
                {
                    _openAttempts.TryRemove(
                        new KeyValuePair<string, PageSpoolAttempt>(attempt.Directory, attempt)
                    );
                }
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
        PageSpoolAttemptLock? acquired = PageSpoolAttemptLock.TryAcquire(attemptDir);
        if (acquired is null)
        {
            // A candidate can vanish between the scan and acquisition (e.g. concurrent reclaim) and
            // TryAcquire reports any IO failure as null; skip a vanished directory like any other
            // unusable candidate instead of surfacing contention for a path that no longer exists.
            if (!Directory.Exists(attemptDir))
            {
                return null;
            }

            // The lock may be held by an owner that already wrote its terminal STATE and is
            // releasing it: another owner closed the attempt, so skip it instead of raising
            // retryable contention for a candidate that is already dead to adoption.
            if (IsTerminalAdoptionState(ReadState(attemptDir)))
            {
                return null;
            }

            throw new PageSpoolContentionException(
                $"Attempt '{attemptDir}' is locked by another owner."
            );
        }

        PageSpoolAttemptLock attemptLock = acquired;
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
                if (entry.PageUpscaleMetadata is not null)
                {
                    attempt.PageMetadata[index] = PageUpscaleMetadataJsonMapping.FromJson(
                        entry.PageUpscaleMetadata
                    );
                }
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

            AddApproxBytes(attempt.TotalBytes);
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
        if (!PageSpoolAttemptLock.TryProbe(attemptDir, out PageSpoolAttemptLock? probe))
        {
            // Busy: renaming a directory out from under a live writer is worse than waiting.
            return;
        }

        bool shouldQuarantine;
        try
        {
            // An attempt that became terminal between the initial scan and here (for example
            // Published by an owner that closed it) must be left as it is: never overwrite its
            // terminal state with Quarantined.
            shouldQuarantine = !IsTerminalAdoptionState(ReadState(attemptDir));
        }
        finally
        {
            // Dispose before the rename: Windows refuses to rename a directory with an open file
            // inside it. The caller holds the root lock, so no opener can acquire the attempt in
            // the gap.
            probe?.Dispose();
        }

        if (!shouldQuarantine)
        {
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
    }

    /// <summary>
    ///     Marks an unlocked non-terminal attempt <see cref="PageSpoolState.Abandoned"/> and returns
    ///     whether it actually wrote that state. The probe does not create <c>attempt.lock</c>, so a
    ///     hand-built/crashed attempt without a lock file is still marked without gaining one.
    /// </summary>
    private bool MarkAbandonedIfUnlocked(string attemptDir)
    {
        if (!PageSpoolAttemptLock.TryProbe(attemptDir, out PageSpoolAttemptLock? probe))
        {
            return false;
        }

        try
        {
            // Closing an attempt writes its terminal state before releasing the lock, so a state
            // observed under the probe is authoritative: do not overwrite Published/Quarantined
            // with Abandoned when the caller's earlier read raced that close.
            if (IsTerminalAdoptionState(ReadState(attemptDir)))
            {
                return false;
            }

            PageSpoolFileIo.WriteAllTextAtomic(
                Path.Combine(attemptDir, "STATE"),
                PageSpoolState.Abandoned.ToString()
            );
            return true;
        }
        catch (IOException ex)
        {
            _logger.LogDebug(ex, "Failed to mark spool attempt '{Attempt}' abandoned.", attemptDir);
            return false;
        }
        finally
        {
            probe?.Dispose();
        }
    }

    private static bool IsTerminalAdoptionState(PageSpoolState state) =>
        state is PageSpoolState.Abandoned or PageSpoolState.Published or PageSpoolState.Quarantined;

    private static bool IsSweepReclaimable(PageSpoolState state) =>
        state
            is PageSpoolState.Interrupted
                or PageSpoolState.Abandoned
                or PageSpoolState.Committed
                or PageSpoolState.Published
                or PageSpoolState.Quarantined;

    /// <summary>
    ///     Pre-scans the task directory outside the root lock: reads every attempt's STATE once (the
    ///     locked open scan reuses these states for directories it already saw) and, only when the
    ///     task key holds excess terminal attempts beyond <see cref="RetainedTerminalAttemptsPerTask"/>,
    ///     selects at most <see cref="MaxPrunedTerminalAttemptsPerOpen"/> of the oldest excess and
    ///     computes their page bytes. Terminal attempts are sealed and immutable, so those byte counts
    ///     remain valid until the locked pass revalidates each candidate's sentinels.
    /// </summary>
    private TaskDirPreScan PreScanTaskDir(string taskDir)
    {
        var states = new Dictionary<string, PageSpoolState>(StringComparer.Ordinal);
        var terminal = new List<string>();
        if (Directory.Exists(taskDir))
        {
            try
            {
                foreach (string attemptDir in Directory.EnumerateDirectories(taskDir))
                {
                    if (
                        !Path.GetFileName(attemptDir)
                            .StartsWith("attempt-", StringComparison.Ordinal)
                    )
                    {
                        continue;
                    }

                    PageSpoolState state = ReadState(attemptDir);
                    states[attemptDir] = state;
                    if (IsTerminalAdoptionState(state))
                    {
                        terminal.Add(attemptDir);
                    }
                }
            }
            catch (IOException)
            {
                // Best effort: the locked scan below falls back to reading STATE for what it finds.
                return new TaskDirPreScan(states, []);
            }
        }

        var pruneCandidates = new List<PruneCandidate>();
        if (terminal.Count > RetainedTerminalAttemptsPerTask)
        {
            terminal.Sort(CompareAttemptRecencyDescending);
            int pruneStart = Math.Max(
                RetainedTerminalAttemptsPerTask,
                terminal.Count - MaxPrunedTerminalAttemptsPerOpen
            );

            // Test seam: byte enumeration must stay outside the root lock. A test pauses here and
            // proves another owner can take the root lock and that no accounting happened yet.
            BeforePruneByteInspectionForTests?.Invoke();

            for (int i = pruneStart; i < terminal.Count; i++)
            {
                string attemptDir = terminal[i];
                AttemptSentinels sentinels = CaptureSentinels(attemptDir);
                if (!IsTerminalAdoptionState(sentinels.State))
                {
                    continue;
                }

                long bytes = DirectoryBytes(attemptDir);
                pruneCandidates.Add(new PruneCandidate(attemptDir, bytes, sentinels));
            }
        }

        return new TaskDirPreScan(states, pruneCandidates);
    }

    /// <summary>Test helper exposing the pre-scan's selected prune plan for a task directory.</summary>
    internal List<PruneCandidate> PreparePruneCandidates(string taskDir) =>
        PreScanTaskDir(taskDir).PruneCandidates;

    /// <summary>
    ///     Prunes the selected unlocked terminal attempts (<paramref name="candidates"/> were selected
    ///     by <see cref="PreScanTaskDir"/> outside the root lock, with page bytes already computed).
    ///     Runs under the root lock and does only cheap work per candidate: name guard, a non-writing
    ///     probe (which never creates <c>attempt.lock</c>), sentinel/STATE revalidation under the probe,
    ///     probe disposal, then the rename and an atomic, clamped accounting subtraction before the
    ///     root lock is released. Non-attempt names, non-terminal attempts, missing/unreadable STATE
    ///     (reads Active), locked attempts and attempts changed or removed since the pre-scan are
    ///     skipped untouched. Recursive deletion of the renamed <c>deleting-*</c> directories happens
    ///     outside the root lock and does not adjust accounting again.
    /// </summary>
    internal void PruneTerminalAttempts(
        IReadOnlyList<PruneCandidate> candidates,
        List<string> renamedForDeletion
    )
    {
        foreach (PruneCandidate candidate in candidates)
        {
            string attemptDir = candidate.Directory;
            if (!Path.GetFileName(attemptDir).StartsWith("attempt-", StringComparison.Ordinal))
            {
                continue;
            }

            bool prune = false;
            if (!PageSpoolAttemptLock.TryProbe(attemptDir, out PageSpoolAttemptLock? probe))
            {
                // Locked terminal attempt: another owner is still closing/using it; keep it.
                continue;
            }

            try
            {
                if (
                    Directory.Exists(attemptDir)
                    && CaptureSentinels(attemptDir) == candidate.Sentinels
                    && IsTerminalAdoptionState(candidate.Sentinels.State)
                )
                {
                    prune = true;
                }
            }
            finally
            {
                // Dispose before the rename (Windows refuses to rename a directory with an open
                // file inside it); the root lock held by the caller keeps openers out of the gap.
                probe?.Dispose();
            }

            if (prune && TryRenameForDeletion(attemptDir, renamedForDeletion))
            {
                // Atomic with the rename under the root lock (and before any sweep can reconcile the
                // new snapshot); clamped so a store that never counted these bytes cannot go negative.
                AddApproxBytes(-candidate.Bytes);
            }
        }
    }

    /// <summary>
    ///     Orders attempt directories newest-first as a strict total order: numeric
    ///     <c>attempt-{sequence}...</c> names sort ahead of non-numeric names (and by descending
    ///     sequence among themselves), then remaining ties and non-numeric names sort by descending
    ///     ordinal name. Splitting categories first keeps the relation transitive even when numeric
    ///     and non-numeric attempt names are mixed.
    /// </summary>
    private static int CompareAttemptRecencyDescending(string leftDirectory, string rightDirectory)
    {
        string leftName = Path.GetFileName(leftDirectory);
        string rightName = Path.GetFileName(rightDirectory);
        long? leftSequence = TryParseAttemptSequence(leftName);
        long? rightSequence = TryParseAttemptSequence(rightName);

        if (leftSequence.HasValue != rightSequence.HasValue)
        {
            return leftSequence.HasValue ? -1 : 1;
        }

        if (leftSequence.HasValue && rightSequence.HasValue)
        {
            int bySequence = rightSequence.Value.CompareTo(leftSequence.Value);
            if (bySequence != 0)
            {
                return bySequence;
            }
        }

        return string.CompareOrdinal(rightName, leftName);
    }

    private static long? TryParseAttemptSequence(string attemptName)
    {
        const string Prefix = "attempt-";
        if (!attemptName.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return null;
        }

        string rest = attemptName[Prefix.Length..];
        int separator = rest.IndexOf('-');
        string numeric = separator >= 0 ? rest[..separator] : rest;
        return long.TryParse(numeric, out long sequence) ? sequence : null;
    }

    private void AddApproxBytes(long delta)
    {
        lock (_accountingGate)
        {
            long current = Volatile.Read(ref _approxTotalBytes);
            long next = delta >= 0 ? current + delta : Math.Max(0, current + delta);
            Volatile.Write(ref _approxTotalBytes, next);
            _accountingVersion++;
        }
    }

    private void DeleteRenamedDirectories(List<string> renamedForDeletion)
    {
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
    }

    /// <summary>
    ///     Deletes directories renamed by <see cref="PruneTerminalAttempts"/> outside the root lock.
    ///     Accounting was already adjusted atomically with each rename; a crash before this delete
    ///     leaves a <c>deleting-*</c> directory for the sweep to reclaim later.
    /// </summary>
    private void DeletePrunedDirectories(List<string> renamedForDeletion)
    {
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
                _logger.LogWarning(
                    ex,
                    "Failed to delete pruned spool directory {Directory}.",
                    directory
                );
            }
        }
    }

    internal static AttemptSentinels CaptureSentinels(string attemptDir)
    {
        string statePath = Path.Combine(attemptDir, "STATE");
        string journalPath = Path.Combine(attemptDir, "journal.jsonl");
        string pagesDir = Path.Combine(attemptDir, "pages");
        return new AttemptSentinels(
            ReadState(attemptDir),
            SafeLastWrite(statePath),
            SafeLength(statePath),
            SafeLastWrite(journalPath),
            SafeLength(journalPath),
            SafeLastWrite(pagesDir)
        );
    }

    private static List<string> FindOrphanTempFiles(string attemptDir)
    {
        var orphans = new List<string>();
        try
        {
            string pagesDir = Path.Combine(attemptDir, "pages");
            if (!Directory.Exists(pagesDir))
            {
                return orphans;
            }

            orphans.AddRange(Directory.EnumerateFiles(pagesDir, "*.tmp*"));
        }
        catch (IOException)
        {
            // Best effort; a directory that vanished has no temps to clean.
        }

        return orphans;
    }

    private static (PageSpoolManifest? Manifest, bool NewerSchema) ReadManifest(string attemptDir)
    {
        try
        {
            string path = Path.Combine(attemptDir, "manifest.json");
            string? text = TryReadAllTextShared(path);
            if (text is null)
            {
                return (null, false);
            }

            PageSpoolManifest? manifest = JsonSerializer.Deserialize(
                text,
                PageSpoolJsonContext.Default.PageSpoolManifest
            );
            if (manifest is null)
            {
                return (null, false);
            }

            return (manifest, manifest.SchemaVersion > PageSpoolManifest.CurrentSchemaVersion);
        }
        catch (JsonException)
        {
            return (null, false);
        }
    }

    private static PageSpoolState ReadState(string attemptDir)
    {
        string? text = TryReadAllTextShared(Path.Combine(attemptDir, "STATE"));
        if (text is null)
        {
            return PageSpoolState.Active;
        }

        return Enum.TryParse<PageSpoolState>(text.Trim(), out PageSpoolState state)
            ? state
            : PageSpoolState.Active;
    }

    /// <summary>
    ///     Reads a small spool file with <see cref="FileShare.ReadWrite"/> and
    ///     <see cref="FileShare.Delete"/>. The sweep reads STATE outside the root lock in its
    ///     inspection phase while another sweep/open may rename or replace the file under the lock on
    ///     Windows, where a reader that does not share delete blocks the rename/move; sharing both
    ///     keeps those transient renames working. Missing, unreadable or denied files return
    ///     <see langword="null"/> so callers can apply their conservative default.
    /// </summary>
    private static string? TryReadAllTextShared(string path)
    {
        try
        {
            using FileStream stream = new(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete
            );
            using StreamReader reader = new(stream);
            return reader.ReadToEnd();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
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
    /// <summary>Returns the on-disk directory name produced for <paramref name="taskKey" />.</summary>
    public static string GetSanitizedTaskKey(string taskKey) => SanitizeTaskKey(taskKey);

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
    ///     Test seam: invoked by <see cref="DeleteAttemptDirectory"/> each time its attempt to take
    ///     the spool root lock fails, before the retry delay, so a test can deterministically prove
    ///     the delete waits on the root lock instead of observing a timed negative wait. Null in
    ///     production.
    /// </summary>
    internal Action? RootLockContendedForTests { get; set; }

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

    /// <summary>
    ///     Test seam: invoked for an attempt directory just before its manifest is parsed. Lets a
    ///     test prove that a terminal attempt is skipped on STATE alone without touching its manifest.
    ///     Null outside tests.
    /// </summary>
    internal Action<string>? BeforeManifestReadForTests { get; set; }

    /// <summary>
    ///     Test seam: invoked after a sweep's expensive inspection phase and before it re-acquires the
    ///     root lock, so a test can prove a concurrent open/adopt/commit proceeds while the sweep is
    ///     paused there and that the sweep revalidates instead of deleting the changed attempt.
    /// </summary>
    internal Action? AfterSweepInspectionForTests { get; set; }

    /// <summary>
    ///     Test seam: invoked while the sweep's Phase 1 snapshot root lock is still held, immediately
    ///     after the accounting-version baseline is captured. A test injects accounting work here to
    ///     prove the baseline really was captured under the lock (moving it after lock release would
    ///     include the injected change and let the final reconcile overwrite it).
    /// </summary>
    internal Action? AfterSweepBaselineForTests { get; set; }

    /// <summary>
    ///     Test seam: invoked after a sweep releases the root lock following its Phase 1 snapshot
    ///     (with the accounting-version baseline already captured) and before Phase 2 inspection, so a
    ///     test can create/commit a new attempt in that window and prove the sweep does not overwrite
    ///     those bytes with its stale snapshot total.
    /// </summary>
    internal Action? AfterSweepSnapshotForTests { get; set; }

    /// <summary>
    ///     Test seam: adds an accounting delta the way a concurrent commit on an attempt created after
    ///     the snapshot would, without touching the filesystem.
    /// </summary>
    internal void InjectAccountingDeltaForTests(long delta) => AddApproxBytes(delta);

    /// <summary>
    ///     Test seam: invoked by a fresh open after it has released the root lock and before it
    ///     recursively deletes the terminal attempts it pruned, so a test can prove the delete runs
    ///     outside the root lock and that accounting was already adjusted atomically with the rename.
    /// </summary>
    internal Action? BeforePruneCleanupForTests { get; set; }

    /// <summary>
    ///     Test seam: invoked by the pre-scan just before it enumerates page bytes for the selected
    ///     prune batch, outside the root lock, so a test can prove neither page enumeration nor
    ///     accounting happens under the lock.
    /// </summary>
    internal Action? BeforePruneByteInspectionForTests { get; set; }

    /// <summary>
    ///     Test seam: invoked inside the fresh open's root-lock section immediately after the prune
    ///     has renamed and accounted its batch, so a test can prove the byte subtraction is already
    ///     applied while the lock is still held (moving it outside the lock leaves the stale total
    ///     observable here and fails the test). Null outside tests.
    /// </summary>
    internal Action? AfterPruneAccountingForTests { get; set; }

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
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return DateTime.UnixEpoch;
        }
    }

    private static long SafeLength(string path)
    {
        try
        {
            return File.Exists(path) ? new FileInfo(path).Length : 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    private static DateTime Max(DateTime a, DateTime b) => a > b ? a : b;

    /// <summary>
    ///     Cheap identity of one attempt's durable activity, captured in the sweep's inspection phase
    ///     (and in the prune pre-scan) and re-read under the probe before mutation. Any adoption, commit
    ///     or close rewrites STATE and/or moves the journal/pages mtimes, so a mismatch means the
    ///     attempt changed concurrently and must be left alone.
    /// </summary>
    internal readonly record struct AttemptSentinels(
        PageSpoolState State,
        DateTime StateWriteUtc,
        long StateLength,
        DateTime JournalWriteUtc,
        long JournalLength,
        DateTime PagesDirectoryWriteUtc
    );

    /// <summary>One preselected terminal attempt, with the bytes measured outside the root lock.</summary>
    internal readonly record struct PruneCandidate(
        string Directory,
        long Bytes,
        AttemptSentinels Sentinels
    );

    private readonly record struct TaskDirPreScan(
        Dictionary<string, PageSpoolState> States,
        List<PruneCandidate> PruneCandidates
    );

    private readonly record struct AttemptInspection(
        string Directory,
        AttemptSentinels Sentinels,
        DateTime TouchedUtc,
        long Bytes,
        List<string> OrphanTemps
    );

    private readonly record struct EntryInspection(
        string Directory,
        long Bytes,
        DateTime TouchedUtc
    );
}
