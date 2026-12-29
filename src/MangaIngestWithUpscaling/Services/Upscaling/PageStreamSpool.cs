using System.Collections.Concurrent;
using System.IO.Compression;
using System.Runtime.ExceptionServices;
using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Constants;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling.Spool;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace MangaIngestWithUpscaling.Services.Upscaling;

/// <summary>A page of a streamed chapter, in source-archive order.</summary>
public sealed record SpoolPageDescriptor(int Index, string SourceName, string OutputName);

/// <summary>Outcome of committing a spooled page.</summary>
public enum CommitPageResult
{
    /// <summary>The page was moved into place and recorded.</summary>
    Committed,

    /// <summary>
    /// The page cannot be committed into this session: its content identity no longer matches the
    /// caller's, or the attempt was sealed or superseded while the page was in flight. The page was
    /// dropped.
    /// </summary>
    IdentityMismatch,

    /// <summary>The session's engine identity differs from the caller's; the page was dropped.</summary>
    EngineMismatch,

    /// <summary>Committing the page would exceed the per-task spool budget.</summary>
    OverBudget,
}

/// <summary>Outcome of reserving in-flight bytes for a still-streaming page.</summary>
public enum ReserveInFlightResult
{
    /// <summary>The bytes were reserved against the per-task budget.</summary>
    Reserved,

    /// <summary>
    /// The reservation fits the committed total but not the peers' current in-flight reservations;
    /// it may succeed once those peers commit or release. Retryable.
    /// </summary>
    TransientlyFull,

    /// <summary>
    /// The committed total plus this page alone already exceeds the per-task budget, so no peer
    /// releasing a reservation can make it fit. Deterministic.
    /// </summary>
    OverBudget,
}

/// <summary>
/// Spool of upscaled pages for page-streamed tasks, backed by the semi-durable
/// <see cref="PageSpoolStore"/>. Pages are written atomically as they arrive and journalled on
/// disk, and the final CBZ is assembled from the source archive plus the spooled pages, so a
/// dropped connection only loses the in-flight pages and a re-dispatched task resumes at the first
/// missing page.
///
/// Every task's pages live in an on-disk attempt under the stable task key
/// <c>server-{taskId}</c>, so an attempt whose identity, engine, pipeline fingerprint, source
/// fingerprint, destination and page set all still match is adopted by the next manifest — across
/// a server restart included — instead of re-streaming the chapter. A manifest whose content or
/// engine identity differs gets a fresh attempt beside the old one (which is abandoned, never
/// deleted mid-flight), and a page produced by a different engine is rejected, so pages from
/// different engines are never mixed into one chapter.
///
/// This is the server's <see cref="IPageSpoolStore"/> implementation; see that interface for the
/// single-replica constraint the store's advisory locks assume.
/// <para>
/// Lifecycle operations (open/replace, seal, detach, remove, sweep, shutdown) are serialized by a
/// per-task ref-counted <see cref="TaskLifecycle"/> — its monitor plus a pending-finalizer count
/// and a single-flight open completion — under a lifecycle read/write lock that shutdown takes
/// exclusively. The strict lock order is lifecycle read lock → task monitor →
/// <see cref="PageStreamSession.Gate"/> → attempt/commit gate → spool root lock. The task monitor
/// is never held across a blocking session-gate wait (a contended session gate is waited on
/// outside the monitor, then the decision is retried top-to-bottom) nor across the store's
/// root-lock/sweep waits. On the open path a reusable held session (and an assembling one)
/// short-circuits before any reconcile or capacity check; when the store must open or adopt, the
/// reconcile and the open run with the task monitor released and — when an existing session was
/// found — its gate held across them as the attempt ownership lease, so a concurrent finalizer
/// cannot close the attempt mid-open and no global sweep runs under the task monitor. A
/// finalizer registers a pending intent before waiting on the session gate, so a same-task open
/// waits on the finalizer's completion signal instead of stealing the gate from under it.
/// </para>
/// </summary>
public sealed class PageStreamSpool : IPageSpoolStore
{
    /// <summary>
    /// Default upper bound on the total bytes spooled for one task, so a chapter cannot fill the
    /// disk. The effective bound is operator-configurable through
    /// <c>UpscalerConfig.MaxSpoolBytesPerTask</c>; this is the value used when that is unset or
    /// unparseable, and it matches the whole-CBZ path's fixed per-archive bound.
    /// </summary>
    public const long MaxTaskBytes = ArchiveSizeLimits.DefaultMaxArchiveBytes;

    private readonly ConcurrentDictionary<int, PageStreamSession> _sessions = new();
    private readonly ILogger<PageStreamSpool> _logger;
    private readonly PageSpoolStore _store;
    private readonly long _maxTaskBytes;

    /// <summary>
    ///     Serializes the lifecycle operations (open/replace, seal, detach, remove, sweep,
    ///     shutdown) against each other: opens and finalizers take the read lock, shutdown takes
    ///     the write lock exclusively, so no open or finalize can interleave with the shutdown
    ///     sweep. Non-recursive: a public method holding the read lock must call the
    ///     <c>*Core</c> helpers, never another public read-lock-acquiring method.
    /// </summary>
    private readonly ReaderWriterLockSlim _lifecycleLock = new(LockRecursionPolicy.NoRecursion);

    /// <summary>
    ///     Per-task lifecycle state serializing the open/replace and finalize operations of one
    ///     task, ref-counted so a lifecycle entry is only retired when no operation is using it.
    ///     Replaces the former fixed stripe array: two operations on different tasks no longer
    ///     share a gate, and the entry count is bounded by the live tasks.
    /// </summary>
    private readonly ConcurrentDictionary<int, TaskLifecycle> _taskLifecycles = new();

    /// <summary>
    ///     Set once <see cref="ShutdownGracefully"/> has claimed the write lock. Accessed only
    ///     under <see cref="_lifecycleLock"/>: written under the write lock, read under the read
    ///     lock by opens and finalizers, which then refuse instead of touching the store or the
    ///     session map.
    /// </summary>
    private bool _shutdown;

    /// <summary>Per-task lifecycle entry: the task monitor plus the single-flight open and
    /// pending-finalizer bookkeeping described on <see cref="PageStreamSpool"/>.</summary>
    private sealed class TaskLifecycle
    {
        /// <summary>The task monitor: acquired under the lifecycle read lock, released before any
        /// blocking session-gate wait and before the store's open/sweep/root-lock waits; it is
        /// held across a finalizer's own close/detach/remove transition (which blocks on neither
        /// a session gate nor the root lock) and across short session-map decisions. Guards
        /// <see cref="OpenCompletion"/>, <see cref="PendingFinalizers"/> and
        /// <see cref="FinalizeCompletion"/>.</summary>
        public object Gate { get; } = new();

        /// <summary>Guards <see cref="RefCount"/> and <see cref="Retired"/>; separate from
        /// <see cref="Gate"/> so taking or releasing a reference never blocks behind an operation
        /// holding <see cref="Gate"/> (which would also bypass the contention seam in
        /// <see cref="EnterTaskMonitor"/>).</summary>
        public object LifetimeGate { get; } = new();

        /// <summary>Number of in-flight operations holding this entry; the entry is retired and
        /// removed from the map when the last one releases it. Guarded by
        /// <see cref="LifetimeGate"/>.</summary>
        public int RefCount;

        /// <summary>Set once the entry is retired: no new references may be taken. Guarded by
        /// <see cref="LifetimeGate"/>.</summary>
        public bool Retired;

        /// <summary>The single-flight open claimed by the current opener, if any. Other opens of
        /// the same task wait on it instead of racing the store. Guarded by <see cref="Gate"/>.</summary>
        public TaskCompletionSource? OpenCompletion;

        /// <summary>Number of finalizers in flight for this task; while it is positive, opens of
        /// the same task wait on <see cref="FinalizeCompletion"/> instead of stealing the session
        /// gate. Guarded by <see cref="Gate"/>.</summary>
        public int PendingFinalizers;

        /// <summary>Completed when the last pending finalizer leaves; created when
        /// <see cref="PendingFinalizers"/> rises from zero. Guarded by <see cref="Gate"/>.</summary>
        public TaskCompletionSource? FinalizeCompletion;
    }

    /// <summary>
    ///     A reference-counted hold on a <see cref="TaskLifecycle"/> entry. Disposing decrements
    ///     the entry's ref count and retires it (marks it retired and removes it from the map)
    ///     when the count reaches zero, so a concurrent acquirer either joins the entry or starts
    ///     a fresh one. Idempotent.
    /// </summary>
    private sealed class TaskLifecycleLease : IDisposable
    {
        private readonly PageStreamSpool _owner;
        private readonly int _taskId;
        private readonly TaskLifecycle _lifecycle;
        private bool _disposed;

        public TaskLifecycleLease(PageStreamSpool owner, int taskId, TaskLifecycle lifecycle)
        {
            _owner = owner;
            _taskId = taskId;
            _lifecycle = lifecycle;
        }

        public TaskLifecycle Lifecycle => _lifecycle;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            lock (_lifecycle.LifetimeGate)
            {
                if (--_lifecycle.RefCount == 0)
                {
                    _lifecycle.Retired = true;
                    _owner._taskLifecycles.TryRemove(
                        new KeyValuePair<int, TaskLifecycle>(_taskId, _lifecycle)
                    );
                }
            }
        }
    }

    /// <summary>
    ///     Takes a reference-counted hold on the task's lifecycle entry, creating it if absent.
    ///     An entry retired between the lookup and the lock is skipped and the loop retries with a
    ///     fresh entry.
    /// </summary>
    private TaskLifecycleLease AcquireTaskLifecycle(int taskId)
    {
        while (true)
        {
            TaskLifecycle lifecycle = _taskLifecycles.GetOrAdd(
                taskId,
                static _ => new TaskLifecycle()
            );
            lock (lifecycle.LifetimeGate)
            {
                if (!lifecycle.Retired)
                {
                    lifecycle.RefCount++;
                    return new TaskLifecycleLease(this, taskId, lifecycle);
                }
            }
        }
    }

    /// <summary>
    ///     Enters the task's lifecycle monitor, invoking <see cref="TaskLifecycleContendedForTests"/>
    ///     first when the non-blocking attempt fails. The caller must always pair this with a
    ///     <see cref="Monitor.Exit"/> in a finally.
    /// </summary>
    private void EnterTaskMonitor(TaskLifecycle lifecycle, int taskId)
    {
        if (!Monitor.TryEnter(lifecycle.Gate))
        {
            TaskLifecycleContendedForTests?.Invoke(taskId);
            Monitor.Enter(lifecycle.Gate);
        }
    }

    /// <summary>
    ///     Source fingerprints per task, so a repeat manifest stats the source instead of re-hashing
    ///     it. An entry is only reused while its path, size and write time are unchanged.
    /// </summary>
    private readonly ConcurrentDictionary<int, SourceFingerprintCacheEntry> _sourceFingerprints =
        new();

    public PageStreamSpool(
        ILogger<PageStreamSpool> logger,
        IOptions<UpscalerConfig> config,
        PageSpoolStore? store = null
    )
    {
        _logger = logger;
        _store = store ?? new PageSpoolStore(config, NullLogger<PageSpoolStore>.Instance);
        _maxTaskBytes =
            config.Value.ResolvedMaxSpoolBytesPerTask > 0
                ? config.Value.ResolvedMaxSpoolBytesPerTask
                : MaxTaskBytes;
    }

    /// <summary>
    /// The resolved per-task hard byte budget this spool enforces on every attempt, for reporting in
    /// a manifest's capability-gated spool metrics.
    /// </summary>
    public long EffectiveMaxTaskBytes => _maxTaskBytes;

    /// <summary>The directory every spool task directory lives under.</summary>
    public string SpoolParent => _store.SpoolParent;

    /// <summary>Approximate total bytes currently stored across all spool attempts.</summary>
    public long ApproxTotalBytes => _store.ApproxTotalBytes;

    /// <summary>Configured process-wide soft byte limit (0 when disabled).</summary>
    public long SoftLimitBytes => _store.SoftLimitBytes;

    /// <summary>Registers the predicate identifying job-pinned staging keys.</summary>
    public void SetPinnedKeyPredicate(Func<string, bool>? predicate) =>
        _store.SetPinnedKeyPredicate(predicate);

    /// <summary>
    ///     The stable spool task key for a task id. The key survives a server restart, which is what
    ///     lets the next process adopt the task's on-disk attempt instead of re-streaming it.
    /// </summary>
    public static string TaskKey(int taskId) => $"server-{taskId}";

    /// <summary>
    /// Returns the session for a task, creating it or opening a fresh attempt when the identity,
    /// engine or page set changed. Legacy shape without source descriptors: the attempt is keyed by
    /// placeholder page descriptors, so real chapters should use
    /// <see cref="GetOrCreateSessionAsync"/>.
    /// </summary>
    public PageStreamSession GetOrCreateSession(
        int taskId,
        string identity,
        string engineIdentity,
        int pageCount
    )
    {
        var placeholders = new List<SpoolPageDescriptor>(pageCount);
        for (int index = 0; index < pageCount; index++)
        {
            string name = $"page_{index:D5}.bin";
            placeholders.Add(new SpoolPageDescriptor(index, name, name));
        }

        return OpenSession(
            taskId,
            identity,
            engineIdentity,
            placeholders,
            sourcePath: null,
            destinationIdentity: null,
            sourceFingerprint: string.Empty,
            CancellationToken.None
        );
    }

    /// <summary>
    /// Returns the session for a task, opening or adopting the on-disk attempt for its pipeline: an
    /// existing attempt whose identity, engine, pipeline fingerprint, source fingerprint,
    /// destination and page set all match is adopted (its committed pages survive a restart), and
    /// anything else gets a fresh attempt beside the abandoned one.
    /// <para>
    /// Attempts actively locked by another non-closing owner raise
    /// <see cref="PageSpoolContentionException"/>; an attempt observed terminal — or being closed by
    /// its owner — is skipped and a fresh attempt may be created beside it; an over-limit spool
    /// raises <see cref="PageSpoolCapacityException"/>. Both are retryable and must never be
    /// answered by deleting the competing attempt.
    /// </para>
    /// </summary>
    public async Task<PageStreamSession> GetOrCreateSessionAsync(
        int taskId,
        string identity,
        string engineIdentity,
        IReadOnlyList<SpoolPageDescriptor> pages,
        string sourcePath,
        string? destinationIdentity,
        CancellationToken cancellationToken = default
    )
    {
        string sourceFingerprint = await GetSourceFingerprintAsync(
            taskId,
            sourcePath,
            cancellationToken
        );
        return OpenSession(
            taskId,
            identity,
            engineIdentity,
            pages,
            sourcePath,
            destinationIdentity,
            sourceFingerprint,
            cancellationToken
        );
    }

    /// <summary>
    ///     Serializes the lifecycle operations of one task (open/replace, seal, detach, remove,
    ///     sweep) on the task's lifecycle entry, under the lifecycle read lock. Lock order is
    ///     strictly lifecycle read lock → task monitor → <see cref="PageStreamSession.Gate"/> →
    ///     attempt/commit gate → spool root lock. The reconcile is not run here: a reusable held
    ///     session (and an assembling one) short-circuits inside <see cref="OpenSessionCore"/>
    ///     before any reconcile or capacity check. Only a new/adopted/fresh attempt pays for the
    ///     store's global lazy reconcile (<see cref="PageSpoolStore.PrepareForOpen(CancellationToken)"/>),
    ///     which runs in the open's store block outside the task monitor — with the existing
    ///     session's gate still held as the attempt ownership lease when one was found — and the
    ///     store open then runs with <c>skipReconcile</c> so it never re-enters that reconcile
    ///     under the locks.
    /// </summary>
    private PageStreamSession OpenSession(
        int taskId,
        string identity,
        string engineIdentity,
        IReadOnlyList<SpoolPageDescriptor> pages,
        string? sourcePath,
        string? destinationIdentity,
        string sourceFingerprint,
        CancellationToken cancellationToken
    )
    {
        _lifecycleLock.EnterReadLock();
        try
        {
            if (_shutdown)
            {
                throw new PageSpoolException(
                    "The page spool is shutting down; no new sessions are opened."
                );
            }

            return OpenSessionCore(
                taskId,
                identity,
                engineIdentity,
                pages,
                sourcePath,
                destinationIdentity,
                sourceFingerprint,
                cancellationToken
            );
        }
        finally
        {
            _lifecycleLock.ExitReadLock();
        }
    }

    /// <summary>
    ///     Opens (or adopts) the attempt for the request and reconciles it with the in-memory
    ///     session map. Each iteration takes a lifecycle lease and decides under the task monitor:
    ///     wait behind a pending finalizer, wait behind an in-flight open, reuse an assembling
    ///     session, fast-reuse a session whose held attempt still matches the request (no reconcile
    ///     or capacity check runs for it), or claim the single-flight open. The store block runs
    ///     with the task monitor released; when an existing session was found, its gate is held
    ///     across the store block as the attempt ownership lease, so a concurrent finalizer cannot
    ///     close the attempt mid-open — the finalizer's pending intent meanwhile keeps this task's
    ///     opens queued behind it. With no existing session a reusable held attempt is checked
    ///     first; otherwise the store's global reconcile runs in the store block (outside the task
    ///     monitor, before the open). Must be called under the lifecycle read lock (see
    ///     <see cref="OpenSession"/>).
    /// </summary>
    private PageStreamSession OpenSessionCore(
        int taskId,
        string identity,
        string engineIdentity,
        IReadOnlyList<SpoolPageDescriptor> pages,
        string? sourcePath,
        string? destinationIdentity,
        string sourceFingerprint,
        CancellationToken cancellationToken
    )
    {
        PageSpoolOpenRequest request = new(
            TaskKey(taskId),
            taskId,
            identity,
            engineIdentity,
            PageSpoolPipelineFingerprint.Compute(identity, engineIdentity, pages),
            sourceFingerprint,
            destinationIdentity,
            [
                .. pages.Select(p => new PageSpoolPageDescriptor(
                    p.Index,
                    p.SourceName,
                    p.OutputName
                )),
            ],
            _maxTaskBytes,
            sourcePath
        );

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            using (TaskLifecycleLease lease = AcquireTaskLifecycle(taskId))
            {
                TaskLifecycle lifecycle = lease.Lifecycle;

                PageStreamSession? existing = null;
                TaskCompletionSource? openCompletion = null;
                bool ownsOpen = false;
                PageStreamSession? outcome = null;
                Exception? openFailure = null;

                // ---- Decide under the task monitor ----
                bool monitorHeld = false;
                try
                {
                    EnterTaskMonitor(lifecycle, taskId);
                    monitorHeld = true;

                    if (lifecycle.PendingFinalizers > 0)
                    {
                        // A finalizer of this task is in flight (it may be waiting for an assembly
                        // to finish). Wait for its completion outside the monitor, then re-decide.
                        TaskCompletionSource? finalizeCompletion = lifecycle.FinalizeCompletion;
                        Monitor.Exit(lifecycle.Gate);
                        monitorHeld = false;
                        PendingFinalizeWaitForTests?.Invoke(taskId);
                        finalizeCompletion!.Task.GetAwaiter().GetResult();
                        continue;
                    }

                    if (lifecycle.OpenCompletion is { } inFlightOpen)
                    {
                        // Another open of this task is in flight: wait for it outside the monitor,
                        // then re-decide against the session it installed.
                        Monitor.Exit(lifecycle.Gate);
                        monitorHeld = false;
                        inFlightOpen.Task.GetAwaiter().GetResult();
                        continue;
                    }

                    existing = TryGetSession(taskId);
                    if (existing is not null)
                    {
                        // Probe with Lock.TryEnter, not Monitor.TryEnter: on this
                        // System.Threading.Lock gate, Monitor.TryEnter observes neither a
                        // lock-statement hold nor a Lock-API hold, so it would wrongly
                        // succeed while the gate is busy.
                        if (existing.Gate.TryEnter())
                        {
                            if (!existing.Finalized && existing.Assembling)
                            {
                                // An assembly in progress owns the attempt: resetting now would
                                // abandon the spool out from under the finalizer, which would then
                                // commit a superseded identity's results. Leave the session alone:
                                // the caller sees the old identity and restarts its worker, and
                                // once assembly finishes (and the session is sealed) a later
                                // manifest opens a fresh attempt.
                                existing.LastTouchedUtc = DateTime.UtcNow;
                                outcome = existing;

                                // Release the session gate first, then the task monitor.
                                existing.Gate.Exit();
                                Monitor.Exit(lifecycle.Gate);
                                monitorHeld = false;
                                return existing;
                            }

                            if (
                                !existing.Finalized
                                && _store.TryReuseHeldAttempt(existing.Attempt, request)
                            )
                            {
                                // Fast reuse: the store still holds this session's attempt and its
                                // manifest matches. Short-circuit exactly like the store's held
                                // short-circuit — no reconcile, no capacity check, no open lease —
                                // so an active session's repeat manifest never runs a global sweep
                                // under these locks or is refused by the soft limit.
                                existing.PageCount = pages.Count;
                                existing.LastTouchedUtc = DateTime.UtcNow;

                                // Release the session gate first, then the task monitor.
                                existing.Gate.Exit();
                                Monitor.Exit(lifecycle.Gate);
                                monitorHeld = false;
                                return existing;
                            }

                            // Claim the single-flight open and keep the session gate as the
                            // attempt ownership lease across the store call.
                            openCompletion = new TaskCompletionSource(
                                TaskCreationOptions.RunContinuationsAsynchronously
                            );
                            lifecycle.OpenCompletion = openCompletion;
                            ownsOpen = true;
                        }
                        else
                        {
                            // The session gate is busy: never block on it while holding the task
                            // monitor. Release the monitor, wait for the gate outside it, and
                            // re-decide from the top.
                            Monitor.Exit(lifecycle.Gate);
                            monitorHeld = false;
                            SessionGateContendedForTests?.Invoke(taskId);
                            lock (existing.Gate) { }
                            continue;
                        }
                    }
                    else
                    {
                        // Claim the single-flight open with no session gate to hold.
                        openCompletion = new TaskCompletionSource(
                            TaskCreationOptions.RunContinuationsAsynchronously
                        );
                        lifecycle.OpenCompletion = openCompletion;
                        ownsOpen = true;
                    }

                    // The task monitor is never held across the store call.
                    Monitor.Exit(lifecycle.Gate);
                    monitorHeld = false;
                }
                finally
                {
                    if (monitorHeld)
                    {
                        Monitor.Exit(lifecycle.Gate);
                    }
                }

                // ---- Store block (single-flight open claimed) ----
                if (!ownsOpen)
                {
                    // Defensive: every path that did not claim the open already continued or
                    // returned above; never reach the store without the single-flight claim.
                    continue;
                }

                try
                {
                    PageSpoolAttempt attempt;
                    if (existing is null)
                    {
                        // No session to lease: check the store's held set for a reusable attempt
                        // first — a short in-memory check with no reconcile and no disk scan.
                        // Only a fresh or adopted open pays for the global reconcile, which runs
                        // here outside the task monitor.
                        PageSpoolAttempt? reusableHeld = _store.FindReusableHeldAttempt(request);
                        if (reusableHeld is not null)
                        {
                            attempt = reusableHeld;
                        }
                        else
                        {
                            _store.PrepareForOpen(cancellationToken);
                            attempt = _store.OpenOrAdopt(
                                request,
                                cancellationToken,
                                skipReconcile: true
                            );
                        }
                    }
                    else
                    {
                        // Existing mismatch/finalized path: the task monitor is released and only
                        // same-task operations wait, so running the reconcile here — with the
                        // existing session's gate held as the attempt ownership lease — is
                        // acceptable per the protocol.
                        _store.PrepareForOpen(cancellationToken);
                        attempt = _store.OpenOrAdopt(
                            request,
                            cancellationToken,
                            skipReconcile: true
                        );
                    }

                    AfterStoreOpenForTests?.Invoke();

                    if (existing is not null)
                    {
                        // The existing session's gate is still held (the ownership lease).
                        if (!existing.Finalized && ReferenceEquals(existing.Attempt, attempt))
                        {
                            // The opened attempt is the one this session already wraps: the
                            // pipeline is unchanged, so reuse the session instead of churning
                            // instances.
                            existing.PageCount = pages.Count;
                            existing.LastTouchedUtc = DateTime.UtcNow;
                            outcome = existing;
                        }
                        else
                        {
                            // The identity, engine or pipeline changed, or the old session was
                            // finalized under us: the store already abandoned the old attempt, so
                            // replace the session instance. Callers still holding the old one see
                            // Finalized and restart against the new attempt.
                            existing.Finalized = true;
                            existing.LastTouchedUtc = DateTime.UtcNow;

                            PageStreamSession replacement = new(
                                taskId,
                                identity,
                                engineIdentity,
                                pages.Count,
                                attempt
                            );
                            if (_sessions.TryUpdate(taskId, replacement, existing))
                            {
                                outcome = replacement;
                            }

                            // TryUpdate false: another path replaced the session concurrently.
                            // Loop without closing the returned attempt — its owner is unknown.
                        }
                    }
                    else
                    {
                        PageStreamSession session = new(
                            taskId,
                            identity,
                            engineIdentity,
                            pages.Count,
                            attempt
                        );
                        if (_sessions.TryAdd(taskId, session))
                        {
                            outcome = session;
                        }

                        // TryAdd false: another manifest won the race to insert; re-evaluate
                        // against its session next iteration.
                    }
                }
                catch (Exception ex)
                {
                    openFailure = ex;
                }
                finally
                {
                    // Release the session gate BEFORE re-acquiring the task monitor.
                    if (existing is not null)
                    {
                        existing.Gate.Exit();
                    }

                    EnterTaskMonitor(lifecycle, taskId);
                    try
                    {
                        if (ReferenceEquals(lifecycle.OpenCompletion, openCompletion))
                        {
                            lifecycle.OpenCompletion = null;
                        }
                    }
                    finally
                    {
                        Monitor.Exit(lifecycle.Gate);
                    }

                    // Wake anyone queued behind this open; they re-decide from the top.
                    openCompletion?.TrySetResult();
                }

                if (openFailure is not null)
                {
                    // The claimed open is cleared and waiters woken; propagate the failure
                    // (including OperationCanceledException) unchanged.
                    ExceptionDispatchInfo.Capture(openFailure).Throw();
                }

                if (outcome is not null)
                {
                    return outcome;
                }

                // Defensive race lost (session map changed under us): loop and re-decide.
            }
        }
    }

    /// <summary>
    /// Returns the session for a task if the manifest for this replica created one. An upload that
    /// finds no session is on the wrong replica (or skipped the manifest); that must be surfaced
    /// rather than silently spooled into a session that will never finalize.
    /// </summary>
    public PageStreamSession? TryGetSession(int taskId) =>
        _sessions.TryGetValue(taskId, out PageStreamSession? session) ? session : null;

    public IReadOnlyCollection<int> GetCompletedPages(PageStreamSession session)
    {
        lock (session.Gate)
        {
            return session.Attempt.Completed.ToArray();
        }
    }

    /// <summary>
    /// Writes one page atomically and records it as completed. Idempotent: re-uploading a page
    /// replaces it, and re-uploading identical bytes is a no-op the store reports as a duplicate.
    /// </summary>
    public async Task WritePageAsync(
        PageStreamSession session,
        int pageIndex,
        Stream content,
        CancellationToken cancellationToken = default
    )
    {
        FileStream output = BeginPageWrite(session, pageIndex, out string temp);
        try
        {
            await using (output)
            {
                await content.CopyToAsync(output, cancellationToken);
            }

            CommitPage(session, pageIndex, temp);
        }
        catch
        {
            // A cancelled or failed copy leaves the temp file behind, and the page was never
            // committed, so nothing else can reach it.
            DeleteTempFile(temp);
            throw;
        }
    }

    /// <summary>
    /// Opens a unique temp file for a page so a caller can stream bytes straight to disk instead of
    /// buffering the whole page in memory. The page is only recorded as done once
    /// <see cref="TryCommitPage"/> moves the temp file into place.
    /// </summary>
    public FileStream BeginPageWrite(PageStreamSession session, int pageIndex, out string tempPath)
    {
        lock (session.Gate)
        {
            if (session.Finalized)
            {
                // The session was sealed/swept after the caller resolved it; refuse rather than
                // write into an attempt that is no longer this task's.
                throw new PageStreamRestartException(
                    $"The page spool for task {session.TaskId} was finalized; restart the chapter.",
                    resetSpool: true
                );
            }

            try
            {
                return _store.BeginPageWrite(session.Attempt, pageIndex, out tempPath);
            }
            catch (PageSpoolException ex)
            {
                // The attempt was closed or superseded between the manifest and this write (an
                // identity churn, a shutdown, a replacement attempt): restart rather than surface
                // an opaque storage error.
                tempPath = string.Empty;
                _logger.LogDebug(
                    ex,
                    "Page spool attempt for task {TaskId} is no longer active.",
                    session.TaskId
                );
                throw new PageStreamRestartException(
                    $"The spool attempt for task {session.TaskId} is no longer active; restart the chapter.",
                    resetSpool: true
                );
            }
        }
    }

    /// <summary>
    /// Atomically moves a completed page into place and records it as done, but only while the
    /// session still holds <paramref name="expectedIdentity"/> and
    /// <paramref name="expectedEngineIdentity"/>. A session replaced by a concurrent manifest
    /// (content or engine changed) is stale, so the page is dropped instead of being mixed into the
    /// new chapter. The per-task byte budget is enforced by the store against the temp file's real
    /// bytes; <paramref name="size"/> is the caller's declared total and is advisory only.
    /// <paramref name="pageMetadata"/> is journaled with the page for
    /// <see cref="GetPageMetadata"/>; see <see cref="IPageSpoolStore.TryCommitPage"/> for the
    /// replacement/duplicate semantics.
    /// </summary>
    public CommitPageResult TryCommitPage(
        PageStreamSession session,
        string expectedIdentity,
        string expectedEngineIdentity,
        int pageIndex,
        string tempPath,
        long size = 0,
        PageUpscaleMetadata? pageMetadata = null
    )
    {
        lock (session.Gate)
        {
            // A sealed/swept session is terminal; committing into it would write into an attempt
            // that is no longer this task's.
            if (session.Finalized)
            {
                return CommitPageResult.IdentityMismatch;
            }

            if (!string.Equals(session.Identity, expectedIdentity, StringComparison.Ordinal))
            {
                return CommitPageResult.IdentityMismatch;
            }

            if (
                !string.Equals(
                    session.EngineIdentity,
                    expectedEngineIdentity,
                    StringComparison.Ordinal
                )
            )
            {
                return CommitPageResult.EngineMismatch;
            }

            // The temp file sits in the attempt directory the page was opened under; an attempt
            // replaced since then may have taken that directory with it. Drop such a stale page here
            // instead of letting the store's move throw out of the commit.
            if (!File.Exists(tempPath))
            {
                return CommitPageResult.IdentityMismatch;
            }

            PageSpoolCommitResult result;
            try
            {
                result = _store.CommitPage(
                    session.Attempt,
                    pageIndex,
                    tempPath,
                    _maxTaskBytes,
                    pageMetadata
                );
            }
            catch (Exception ex)
                when (ex
                        is PageSpoolException
                            or DirectoryNotFoundException
                            or FileNotFoundException
                )
            {
                // The attempt was closed under us (identity churn, shutdown) or its directory
                // vanished mid-commit: the page is stale, drop it. A disk-full or other storage
                // IOException is left to propagate as a transient failure instead of being reported
                // as a content change the worker would retry by re-streaming.
                _logger.LogDebug(
                    ex,
                    "Failed to commit page {PageIndex} for task {TaskId}.",
                    pageIndex,
                    session.TaskId
                );
                DeleteTempFile(tempPath);
                return CommitPageResult.IdentityMismatch;
            }

            switch (result)
            {
                case PageSpoolCommitResult.Committed:
                    session.LastTouchedUtc = DateTime.UtcNow;
                    return CommitPageResult.Committed;

                case PageSpoolCommitResult.Duplicate:
                    // A byte-identical re-upload: the page is already durable and the store already
                    // removed the temp (it carried no new bytes); deleting here is harmless. The
                    // upload is idempotent.
                    DeleteTempFile(tempPath);
                    session.LastTouchedUtc = DateTime.UtcNow;
                    return CommitPageResult.Committed;

                case PageSpoolCommitResult.OverBudget:
                case PageSpoolCommitResult.CapacityExceeded:
                    // The store leaves an over-budget temp for the caller to delete.
                    DeleteTempFile(tempPath);
                    return CommitPageResult.OverBudget;

                default:
                    // IdentityMismatch / AttemptClosed: the page no longer belongs to this attempt.
                    DeleteTempFile(tempPath);
                    return CommitPageResult.IdentityMismatch;
            }
        }
    }

    /// <summary>Atomically moves a completed page into place and records it as done.</summary>
    public void CommitPage(PageStreamSession session, int pageIndex, string tempPath)
    {
        // A concurrent reset/removal can take the temp file with it; treat that as the clean drop
        // TryCommitPage would have produced rather than throwing a FileNotFound out of the public
        // API.
        if (!File.Exists(tempPath))
        {
            DeleteTempFile(tempPath);
            return;
        }

        CommitPageResult result = TryCommitPage(
            session,
            session.Identity,
            session.EngineIdentity,
            pageIndex,
            tempPath
        );
        if (result != CommitPageResult.Committed)
        {
            DeleteTempFile(tempPath);
            throw new InvalidOperationException(
                $"Failed to commit page {pageIndex} for task {session.TaskId}: {result}."
            );
        }
    }

    /// <summary>Best-effort removal of a page temp file that was never committed.</summary>
    private void DeleteTempFile(string tempPath)
    {
        try
        {
            File.Delete(tempPath);
        }
        catch (Exception ex)
        {
            // The attempt directory may already have been reclaimed, taking the temp file with it.
            _logger.LogDebug(ex, "Failed to delete uncommitted page temp file {Temp}.", tempPath);
        }
    }

    /// <summary>Bytes committed to the session so far, for the per-task spool budget.</summary>
    public long GetTotalBytes(PageStreamSession session)
    {
        lock (session.Gate)
        {
            return session.Attempt.TotalBytes;
        }
    }

    /// <inheritdoc />
    public IReadOnlyDictionary<int, PageUpscaleMetadata> GetPageMetadata(PageStreamSession session)
    {
        // The attempt's commit gate is what guards PageMetadata (commits mutate it under it), so
        // copy under that gate rather than the session gate the byte/completed readers use.
        lock (session.Attempt.CommitGate)
        {
            return new Dictionary<int, PageUpscaleMetadata>(session.Attempt.PageMetadata);
        }
    }

    /// <summary>
    /// Removes pages whose spooled file is missing from the completed set, so a restarted chapter
    /// re-fetches them instead of failing assembly again. Recomputes the committed byte total.
    /// </summary>
    public void ForgetMissingPages(PageStreamSession session)
    {
        lock (session.Gate)
        {
            foreach (int index in session.Attempt.Completed.ToArray())
            {
                if (File.Exists(session.Attempt.PagePath(index)))
                {
                    continue;
                }

                session.Attempt.Completed.Remove(index);
                session.Attempt.PageSizes.Remove(index);
            }

            // The attempt's own total is internal to the spool core; the public helper recomputes
            // it from the remaining page sizes under the attempt commit gate.
            session.Attempt.RecalculateTotalBytes();
        }
    }

    /// <summary>
    ///     Reserves in-flight bytes for a page that is still streaming, so many concurrent uploads
    ///     cannot each write up to <c>MaxPageBytes</c> to temp before any committed-byte check runs.
    ///     Returns <see cref="ReserveInFlightResult.OverBudget"/> when the committed total plus this
    ///     page alone exceeds the per-task budget (deterministic), and
    ///     <see cref="ReserveInFlightResult.TransientlyFull"/> when only peers' in-flight reservations
    ///     push it over (retryable). A re-upload of a page that is already committed is measured against
    ///     the bytes it replaces. Accounting is per session instance, so a replaced session's
    ///     reservation is isolated from its replacement; <paramref name="generation"/> is an opaque
    ///     compatibility token (currently zero) passed back to <see cref="ReleaseInFlight"/>.
    /// </summary>
    public ReserveInFlightResult TryReserveInFlight(
        PageStreamSession session,
        int pageIndex,
        long bytes,
        out long generation
    )
    {
        lock (session.Gate)
        {
            generation = 0;
            // A re-upload replaces the page's committed bytes, so account for the replaced page
            // rather than double-counting it against the budget.
            long previous = session.Attempt.PageSizes.GetValueOrDefault(pageIndex);
            long committedAfter = session.Attempt.TotalBytes - previous + bytes;
            if (committedAfter > _maxTaskBytes)
            {
                // The page does not fit the committed total even with zero in-flight reservations,
                // so waiting for peers to release can never make it succeed.
                return ReserveInFlightResult.OverBudget;
            }

            if (committedAfter + session.InFlightBytes > _maxTaskBytes)
            {
                return ReserveInFlightResult.TransientlyFull;
            }

            session.InFlightBytes += bytes;
            return ReserveInFlightResult.Reserved;
        }
    }

    /// <summary>Releases a reservation made by <see cref="TryReserveInFlight"/>.</summary>
    public void ReleaseInFlight(PageStreamSession session, long generation, long bytes)
    {
        lock (session.Gate)
        {
            // Reservations belong to this session instance; a superseded session has its own
            // accounting, so releasing its reservation cannot touch the replacement.
            long remaining = session.InFlightBytes - bytes;
            session.InFlightBytes = remaining > 0 ? remaining : 0;
        }
    }

    public bool IsComplete(PageStreamSession session)
    {
        lock (session.Gate)
        {
            return session.PageCount > 0 && session.Attempt.Completed.Count >= session.PageCount;
        }
    }

    /// <summary>
    /// Claims the one-shot finalize for a session, so two workers that both see the chapter as
    /// complete cannot assemble (or finalize detection) concurrently. Also refuses when the
    /// session's identity no longer matches the caller's, so a stale worker cannot finalize the
    /// new identity's chapter.
    /// </summary>
    public bool TryBeginAssembly(PageStreamSession session, string expectedIdentity)
    {
        lock (session.Gate)
        {
            return TryBeginAssemblyLocked(session, expectedIdentity);
        }
    }

    public bool TryBeginAssembly(PageStreamSession session)
    {
        // Read the identity under the gate: reading it outside could race a replacement that
        // changes it between the read and the check.
        lock (session.Gate)
        {
            return TryBeginAssemblyLocked(session, session.Identity);
        }
    }

    private static bool TryBeginAssemblyLocked(PageStreamSession session, string expectedIdentity)
    {
        if (
            session.Finalized
            || session.Assembling
            || !string.Equals(session.Identity, expectedIdentity, StringComparison.Ordinal)
        )
        {
            return false;
        }

        session.Assembling = true;
        return true;
    }

    /// <summary>
    /// True once the session has been finalized (replaced, sealed or swept). A caller that held the
    /// session across a concurrent finalize must restart rather than report the discarded chapter
    /// as done.
    /// </summary>
    public bool IsFinalized(PageStreamSession session)
    {
        lock (session.Gate)
        {
            return session.Finalized;
        }
    }

    public void EndAssembly(PageStreamSession session)
    {
        lock (session.Gate)
        {
            session.Assembling = false;
        }
    }

    /// <summary>
    /// Builds the final CBZ at <paramref name="destinationPath"/> from the source archive: every
    /// non-image entry is copied unchanged and every image entry is replaced by its spooled page,
    /// written under the page's output name. The entry order matches the whole-CBZ writer's.
    /// </summary>
    public void Assemble(
        PageStreamSession session,
        string expectedIdentity,
        string sourcePath,
        IReadOnlyList<SpoolPageDescriptor> pages,
        string destinationPath
    )
    {
        // Hold the session gate for the whole read so a concurrent manifest that changes the
        // identity cannot replace the attempt out from under the assembler, and re-validate the
        // identity under the gate: TryBeginAssembly ran earlier and released the gate, so a
        // replacement in between could otherwise mix two identities' page bytes into one archive.
        lock (session.Gate)
        {
            EnsureAssemblyIdentity(session, expectedIdentity);
            PageSpoolArchiveAssembler.Assemble(
                sourcePath,
                [
                    .. pages.Select(p => new PageSpoolPageDescriptor(
                        p.Index,
                        p.SourceName,
                        p.OutputName
                    )),
                ],
                index => session.Attempt.PagePath(index),
                destinationPath,
                ArchiveSizeLimits.MaxEntryBytes,
                _maxTaskBytes,
                // The server pre-counts the committed page total, so the assembler must not add the
                // copied page bytes again (that would charge every page twice against the ceiling).
                precomputedPageBytes: session.Attempt.TotalBytes
            );
        }
    }

    /// <summary>
    /// Throws a restart if the session was finalized or its identity changed since the caller won
    /// <see cref="TryBeginAssembly"/>. Must be called under the session gate.
    /// </summary>
    private static void EnsureAssemblyIdentity(PageStreamSession session, string expectedIdentity)
    {
        if (
            session.Finalized
            || !string.Equals(session.Identity, expectedIdentity, StringComparison.Ordinal)
        )
        {
            throw new PageStreamRestartException(
                $"The spool for task {session.TaskId} was reset while assembling; restart the chapter.",
                resetSpool: true
            );
        }
    }

    /// <summary>
    /// Builds a CBZ containing only the spooled pages, named by their output names. Used for
    /// repair, where the result is merged into the existing upscaled chapter rather than replacing
    /// it.
    /// </summary>
    public void AssemblePagesOnly(
        PageStreamSession session,
        string expectedIdentity,
        IReadOnlyList<SpoolPageDescriptor> pages,
        string destinationPath
    )
    {
        // See Assemble: keep a concurrent replacement from deleting the spool mid-read, and
        // re-validate the identity under the gate.
        lock (session.Gate)
        {
            EnsureAssemblyIdentity(session, expectedIdentity);
            AssemblePagesOnlyCore(session, pages, destinationPath);
        }
    }

    private static void AssemblePagesOnlyCore(
        PageStreamSession session,
        IReadOnlyList<SpoolPageDescriptor> pages,
        string destinationPath
    )
    {
        string? destinationDirectory = Path.GetDirectoryName(destinationPath);
        if (destinationDirectory is not null)
        {
            Directory.CreateDirectory(destinationDirectory);
        }

        // The caller passes a fresh, unique temp path (the repair finalize commits it atomically),
        // so there is no existing destination to delete here.
        using ZipArchive output = ZipFile.Open(destinationPath, ZipArchiveMode.Create);
        foreach (SpoolPageDescriptor page in pages)
        {
            string pagePath = session.Attempt.PagePath(page.Index);
            if (!File.Exists(pagePath))
            {
                throw new PageStreamRestartException(
                    $"Spooled page {page.Index} for task {session.TaskId} is missing."
                );
            }

            ZipArchiveEntry outputEntry = output.CreateEntry(page.OutputName);
            using Stream input = File.OpenRead(pagePath);
            using Stream target = outputEntry.Open();
            input.CopyTo(target);
        }
    }

    /// <summary>
    ///     Removes a session from the spool and finalizes it (cheap, in-memory), closing its attempt
    ///     and returning its directory for the caller to delete. The recursive delete can be many
    ///     gigabytes, so a caller on a hot path should schedule <see cref="DeleteDirectory"/> rather
    ///     than block on it. Prefer <see cref="SealSession"/>, which keeps the directory for the sweep.
    /// </summary>
    public string? Detach(int taskId)
    {
        _lifecycleLock.EnterReadLock();
        try
        {
            if (_shutdown)
            {
                // Shutdown already finalized and closed every session; no new finalize runs.
                return null;
            }

            PageStreamSession? session = TryGetSession(taskId);
            if (session is null || !TryFinalizeSessionCore(session, PageSpoolState.Abandoned, null))
            {
                return null;
            }

            return session.Directory;
        }
        finally
        {
            _lifecycleLock.ExitReadLock();
        }
    }

    /// <summary>
    /// Detaches one specific session (compare-and-remove), so a concurrent manifest that replaced
    /// the task's session with a fresh one is not detached by mistake. Returns the directory to
    /// delete, or null when this instance is no longer the task's current session.
    /// </summary>
    public string? Detach(PageStreamSession session)
    {
        _lifecycleLock.EnterReadLock();
        try
        {
            if (_shutdown)
            {
                return null;
            }

            if (!TryFinalizeSessionCore(session, PageSpoolState.Abandoned, null))
            {
                return null;
            }

            return session.Directory;
        }
        finally
        {
            _lifecycleLock.ExitReadLock();
        }
    }

    /// <summary>
    ///     Closes an attempt through the test seam when one is installed, otherwise through the
    ///     store. Both finalize and sweep closures route through here so the hook sees every
    ///     terminal close.
    /// </summary>
    private void CloseAttemptForState(PageSpoolAttempt attempt, PageSpoolState state)
    {
        if (CloseAttemptForTests is { } closeAttemptForTests)
        {
            closeAttemptForTests(attempt, state);
        }
        else
        {
            _store.CloseAttempt(attempt, state);
        }
    }

    /// <summary>
    ///     Finalizes one specific session: marks it finalized and attempts to close its held
    ///     attempt with the terminal <paramref name="state"/> (a best-effort STATE write plus the
    ///     lock release) before the session is compare-and-removed from the map and before the
    ///     post-removal test hook runs. The lock release, the detach, the removal and the hook all
    ///     still run even if the close throws (the exception propagates after them), but the
    ///     terminal STATE may lag on disk when its best-effort write failed — a caller that
    ///     observes the session as gone observes the released attempt lock, never a close still
    ///     pending off the gate.
    ///     <para>
    ///     Runs under the task lifecycle monitor and the session gate together. A pending
    ///     finalizer is registered before any wait on the session gate and stays registered until
    ///     this method exits, so a same-task open waits on the finalizer's completion signal
    ///     instead of stealing the gate from under it. When the session gate is busy (e.g. an
    ///     assembly in flight) the task monitor is released first and the gate is waited on
    ///     outside it, then the transition is retried from the top — the task monitor is never
    ///     held across a blocking session-gate wait.
    ///     </para>
    ///     Returns false when the session no longer qualifies (already finalized, replaced,
    ///     assembling, or idle-fresh under <paramref name="idleCutoff"/>).
    /// </summary>
    private bool TryFinalizeSessionCore(
        PageStreamSession session,
        PageSpoolState state,
        DateTime? idleCutoff
    )
    {
        using TaskLifecycleLease lease = AcquireTaskLifecycle(session.TaskId);
        TaskLifecycle lifecycle = lease.Lifecycle;

        // Register the pending intent once, before any wait on the session gate: while
        // PendingFinalizers is positive, opens of this task wait on FinalizeCompletion instead of
        // racing for the gate.
        bool pendingRegistered = false;
        EnterTaskMonitor(lifecycle, session.TaskId);
        try
        {
            if (lifecycle.PendingFinalizers == 0)
            {
                lifecycle.FinalizeCompletion = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously
                );
            }

            lifecycle.PendingFinalizers++;
            pendingRegistered = true;
        }
        finally
        {
            Monitor.Exit(lifecycle.Gate);
        }

        bool finalized = false;
        try
        {
            while (true)
            {
                EnterTaskMonitor(lifecycle, session.TaskId);
                bool monitorHeld = true;
                try
                {
                    // Lock.TryEnter, not Monitor.TryEnter: monitor probes observe neither a
                    // lock-statement hold nor a Lock-API hold on this gate.
                    if (session.Gate.TryEnter())
                    {
                        try
                        {
                            // Revalidate under both gates: the session may have been touched,
                            // finalized or started assembling while this finalizer waited.
                            if (idleCutoff is { } cutoff)
                            {
                                if (
                                    session.LastTouchedUtc >= cutoff
                                    || session.Assembling
                                    || session.Finalized
                                )
                                {
                                    break;
                                }
                            }
                            else if (session.Finalized)
                            {
                                break;
                            }

                            session.Finalized = true;

                            // Attempt the close before the session becomes unobservable: while
                            // both gates are still held the close writes its best-effort STATE
                            // and releases the attempt lock, so a manifest that waits on the task
                            // lifecycle observes the released lock rather than a close still
                            // pending off the gate (the STATE may lag if its best-effort write
                            // failed). The detach and removal run even if the close throws; a
                            // throwing close propagates after them.
                            try
                            {
                                CloseAttemptForState(session.Attempt, state);
                            }
                            finally
                            {
                                _store.DetachAttempt(session.Attempt);
                                _sessions.TryRemove(
                                    new KeyValuePair<int, PageStreamSession>(
                                        session.TaskId,
                                        session
                                    )
                                );
                                AfterSessionRemovedForTests?.Invoke();
                            }

                            finalized = true;
                        }
                        finally
                        {
                            // Release the session gate before the task monitor.
                            session.Gate.Exit();
                        }

                        break;
                    }
                }
                finally
                {
                    if (monitorHeld)
                    {
                        Monitor.Exit(lifecycle.Gate);
                    }
                }

                // The session gate is busy: never block on it while holding the task monitor.
                // The pending intent keeps same-task opens queued behind this finalizer while it
                // waits for the gate to free up.
                SessionGateContendedForTests?.Invoke(session.TaskId);
                lock (session.Gate) { }
            }
        }
        finally
        {
            // De-register the pending intent; the last finalizer out releases anyone waiting on
            // it. Any exception still propagates after this cleanup.
            TaskCompletionSource? release = null;
            EnterTaskMonitor(lifecycle, session.TaskId);
            try
            {
                if (pendingRegistered && --lifecycle.PendingFinalizers == 0)
                {
                    release = lifecycle.FinalizeCompletion;
                    lifecycle.FinalizeCompletion = null;
                }
            }
            finally
            {
                Monitor.Exit(lifecycle.Gate);
            }

            release?.TrySetResult();
        }

        return finalized;
    }

    /// <summary>
    /// Seals one specific session (compare-and-remove): finalizes it, records <paramref name="state"/>
    /// in the attempt's STATE file and releases its lock — but deliberately keeps the attempt
    /// directory on disk, where the store's sweep reclaims it (stale TTL or soft-limit LRU) or a
    /// later process adopts it. Returns false when this instance is no longer the task's current
    /// session, so a concurrent manifest that replaced it leaves its fresh state alone.
    /// </summary>
    public bool SealSession(PageStreamSession session, PageSpoolState state)
    {
        _lifecycleLock.EnterReadLock();
        try
        {
            if (_shutdown)
            {
                return false;
            }

            return TryFinalizeSessionCore(session, state, null);
        }
        finally
        {
            _lifecycleLock.ExitReadLock();
        }
    }

    /// <summary>
    /// Deletes a detached session's directory. Best-effort: the store reclaims the detached
    /// attempt under the spool root lock (renaming it to a <c>deleting-*</c> sibling) so a
    /// concurrent manifest scan can never observe a half-deleted attempt; the recursive delete
    /// runs outside the lock. Failures are best-effort and logged.
    /// </summary>
    public void DeleteDirectory(string directory)
    {
        try
        {
            _store.DeleteAttemptDirectory(directory);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to delete page spool directory {Directory}.", directory);
        }
    }

    /// <summary>
    /// Detaches and finalizes the session, then deletes the detached attempt directory through the
    /// root-lock-synchronized delete path. The recursive delete runs outside the lifecycle read
    /// lock, so a large delete never delays a concurrent shutdown.
    /// </summary>
    public void Remove(int taskId)
    {
        string? directory = null;
        _lifecycleLock.EnterReadLock();
        try
        {
            if (_shutdown)
            {
                return;
            }

            PageStreamSession? session = TryGetSession(taskId);
            if (
                session is not null
                && TryFinalizeSessionCore(session, PageSpoolState.Abandoned, null)
            )
            {
                directory = session.Directory;
            }
        }
        finally
        {
            _lifecycleLock.ExitReadLock();
        }

        if (directory is not null)
        {
            DeleteDirectory(directory);
        }
    }

    /// <summary>
    /// Interrupts sessions idle longer than <paramref name="retention"/> and reclaims stale spool
    /// state on disk. An interrupted session's attempt directory is deliberately kept: the store's
    /// sweep reclaims it once it is older than the retention — or sooner when the soft limit forces
    /// an LRU eviction — so a chapter that resumes within the window still finds its pages.
    /// </summary>
    public PageSpoolSweepResult SweepStale(
        TimeSpan retention,
        long? evictAboveBytes = null,
        long? evictToBytes = null,
        TimeSpan? terminalRetention = null
    )
    {
        _lifecycleLock.EnterReadLock();
        try
        {
            if (_shutdown)
            {
                return new PageSpoolSweepResult(0, 0, ApproxTotalBytes, 0, false);
            }

            DateTime cutoff = DateTime.UtcNow - retention;
            foreach ((int taskId, PageStreamSession session) in _sessions.ToArray())
            {
                try
                {
                    // The idle/assembly/finalized revalidation and the compare-and-remove happen
                    // inside the core under the task lifecycle monitor and the session gate, so a
                    // manifest that refreshed LastTouchedUtc — or a finalize/reset that replaced
                    // the session — is never swept by mistake.
                    if (TryFinalizeSessionCore(session, PageSpoolState.Interrupted, cutoff))
                    {
                        _logger.LogInformation(
                            "Interrupting idle page spool for task {TaskId}.",
                            taskId
                        );
                    }
                }
                catch (Exception ex)
                {
                    // One throwing close must not abort the rest of the sweep; the core already
                    // detached and removed the session in its finally.
                    _logger.LogWarning(ex, "Failed to sweep page spool for task {TaskId}.", taskId);
                }
            }

            try
            {
                // The store sweep takes the spool root lock itself; keep it inside the lifecycle
                // read lock so shutdown waits for it.
                return _store.Sweep(
                    retention,
                    null,
                    evictAboveBytes,
                    evictToBytes,
                    terminalRetention,
                    CancellationToken.None
                );
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Page spool sweep failed.");
                return new PageSpoolSweepResult(0, 0, ApproxTotalBytes, 0, false);
            }
        }
        finally
        {
            _lifecycleLock.ExitReadLock();
        }
    }

    /// <summary>
    /// Graceful shutdown: takes the lifecycle write lock exclusively (so no open or finalize can
    /// interleave), marks the spool shutting down, finalizes every session with the terminal
    /// Interrupted state, and lets the store close every open attempt and release its locks so a
    /// later process can adopt the committed pages. No spool directory is deleted. Idempotent at
    /// the store level; new opens raise <see cref="PageSpoolException"/> afterwards.
    /// </summary>
    public void ShutdownGracefully()
    {
        if (!_lifecycleLock.TryEnterWriteLock(0))
        {
            ShutdownContendedForTests?.Invoke();
            _lifecycleLock.EnterWriteLock();
        }

        try
        {
            _shutdown = true;

            foreach (PageStreamSession session in _sessions.Values.ToArray())
            {
                try
                {
                    // The write lock excludes opens and finalizers, and the core takes no
                    // lifecycle read lock, so the core is called directly here — never a public
                    // read-lock-acquiring method. One throwing close must not abort the rest; the
                    // core's finally already detached and removed the session.
                    TryFinalizeSessionCore(session, PageSpoolState.Interrupted, null);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(
                        ex,
                        "Failed to finalize page spool for task {TaskId} during shutdown.",
                        session.TaskId
                    );
                }
            }

            // Defensive: anything a racing path left behind is unobservable now.
            _sessions.Clear();

            try
            {
                _store.ShutdownGracefully();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Page spool store shutdown failed.");
            }
        }
        finally
        {
            _lifecycleLock.ExitWriteLock();
        }
    }

    /// <summary>
    /// The full SHA-256 of the source archive, cached per task while its path, size and write time
    /// are unchanged, so a repeat manifest stats instead of re-hashing. A missing or unreadable
    /// source degrades to an empty fingerprint: the attempt still opens (the identity guards it),
    /// but no adoption by fingerprint is possible, and the next manifest with a readable source
    /// re-hashes and opens the proper attempt.
    /// </summary>
    private async Task<string> GetSourceFingerprintAsync(
        int taskId,
        string sourcePath,
        CancellationToken cancellationToken
    )
    {
        if (string.IsNullOrWhiteSpace(sourcePath))
        {
            return string.Empty;
        }

        try
        {
            FileInfo info = new(sourcePath);
            if (!info.Exists)
            {
                return string.Empty;
            }

            long length = info.Length;
            DateTime lastWriteUtc = info.LastWriteTimeUtc;
            if (
                _sourceFingerprints.TryGetValue(taskId, out SourceFingerprintCacheEntry cached)
                && string.Equals(cached.SourcePath, sourcePath, StringComparison.Ordinal)
                && cached.Length == length
                && cached.LastWriteUtc == lastWriteUtc
            )
            {
                return cached.Fingerprint;
            }

            string fingerprint = await ContentHash.ComputeSha256HexAsync(
                sourcePath,
                cancellationToken
            );
            _sourceFingerprints[taskId] = new SourceFingerprintCacheEntry(
                sourcePath,
                length,
                lastWriteUtc,
                fingerprint
            );
            return fingerprint;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The source vanished or became unreadable between the manifest's existence check and
            // here: degrade to no fingerprint rather than fail the manifest.
            _logger.LogDebug(
                ex,
                "Failed to fingerprint the source archive for task {TaskId}.",
                taskId
            );
            return string.Empty;
        }
    }

    /// <summary>
    /// Test hook invoked inside the session gate immediately after a finalized/swept session is
    /// compare-and-removed from the map — by which point the attempt's terminal STATE is already on
    /// disk and its lock released. Lets a test pause at the point where a concurrent caller can
    /// first observe the session as absent and assert the terminal state is already observable.
    /// Production leaves this null.
    /// </summary>
    internal Action? AfterSessionRemovedForTests { get; set; }

    /// <summary>
    /// Test seam invoked in place of <see cref="PageSpoolStore.CloseAttempt(PageSpoolAttempt, PageSpoolState)"/>
    /// while the task lifecycle monitor and the session gate are held (production leaves this null
    /// and calls the store directly). Both finalize and sweep closures route through
    /// <see cref="CloseAttemptForState"/>, so the hook sees every terminal close. The hook is
    /// expected to close the attempt; the spool detaches it afterwards regardless. Lets a test
    /// pause a finalizer inside the close and prove a concurrent finalizer blocks on the gates
    /// until the terminal STATE is written and the attempt lock released.
    /// </summary>
    internal Action<PageSpoolAttempt, PageSpoolState>? CloseAttemptForTests { get; set; }

    /// <summary>
    /// Test seam invoked before blocking on a task's lifecycle monitor when the non-blocking
    /// <see cref="Monitor.TryEnter"/> fails (production leaves this null). Lets a test observe and
    /// delay contention on the per-task lifecycle monitor.
    /// </summary>
    internal Action<int>? TaskLifecycleContendedForTests { get; set; }

    /// <summary>
    /// Test seam invoked each time a lifecycle operation fails the non-blocking
    /// <see cref="Lock.TryEnter()"/> probe on a session gate and is about to wait on it (or
    /// retry) outside the task monitor (production leaves this null). Lets a test observe
    /// session-gate contention without deadlocking it.
    /// </summary>
    internal Action<int>? SessionGateContendedForTests { get; set; }

    /// <summary>
    /// Test seam invoked by an open before it waits on a pending finalizer's completion signal
    /// (production leaves this null). Lets a test observe an open parked behind a finalizer.
    /// </summary>
    internal Action<int>? PendingFinalizeWaitForTests { get; set; }

    /// <summary>
    /// Test seam invoked by an open immediately after the store's open/adopt returns and before the
    /// session map is reconciled — while the existing session's gate (the attempt ownership lease)
    /// is still held when there was one (production leaves this null). Lets a test pause the open
    /// between the store call and the session replacement.
    /// </summary>
    internal Action? AfterStoreOpenForTests { get; set; }

    /// <summary>
    /// Test seam invoked at the start of <see cref="ShutdownGracefully"/> when the lifecycle write
    /// lock could not be taken non-blockingly, before the blocking take (production leaves this
    /// null). Lets a test observe a shutdown parked behind an open or finalize.
    /// </summary>
    internal Action? ShutdownContendedForTests { get; set; }

    private readonly record struct SourceFingerprintCacheEntry(
        string SourcePath,
        long Length,
        DateTime LastWriteUtc,
        string Fingerprint
    );
}

/// <summary>
/// Per-task spool state: the live handle on the task's spool attempt plus the in-memory budget and
/// finalize bookkeeping, guarded by <see cref="Gate"/>. A session is immutable with respect to its
/// attempt: an identity, engine or pipeline change replaces the session with a fresh one wrapping
/// the new attempt, so callers still holding the old instance see <see cref="Finalized"/> and
/// restart instead of writing into a superseded attempt.
/// </summary>
public sealed class PageStreamSession
{
    public PageStreamSession(
        int taskId,
        string identity,
        string engineIdentity,
        int pageCount,
        PageSpoolAttempt attempt
    )
    {
        TaskId = taskId;
        Identity = identity;
        EngineIdentity = engineIdentity;
        PageCount = pageCount;
        Attempt = attempt;
    }

    public int TaskId { get; }
    public string Identity { get; }

    /// <summary>Opaque identity of the engine that produced the spooled pages.</summary>
    public string EngineIdentity { get; }

    public int PageCount { get; set; }

    /// <summary>The on-disk attempt this session's pages live in.</summary>
    public PageSpoolAttempt Attempt { get; }

    /// <summary>The attempt's unique id, echoed by workers and validated on upload.</summary>
    public string AttemptId => Attempt.AttemptId;

    public string Directory => Attempt.Directory;

    /// <summary>The indexes of the pages committed to this session so far.</summary>
    public HashSet<int> Completed => Attempt.Completed;

    public Lock Gate { get; } = new();
    public DateTime LastTouchedUtc { get; set; } = DateTime.UtcNow;

    /// <summary>Bytes committed to this session, for the per-task spool budget.</summary>
    public long TotalBytes => Attempt.TotalBytes;

    /// <summary>
    ///     Bytes reserved by uploads that are still streaming, counted against the budget and
    ///     guarded by <see cref="Gate"/>. Scoped to this session instance, so a superseded session's
    ///     reservation can never affect the replacement's accounting.
    /// </summary>
    public long InFlightBytes { get; set; }

    /// <summary>Committed byte count per page index, so a re-upload replaces rather than adds.</summary>
    public Dictionary<int, long> PageSizes => Attempt.PageSizes;

    /// <summary>Set while a caller is finalizing (assembling) this session.</summary>
    public bool Assembling { get; set; }

    /// <summary>
    /// Set once the session has been replaced, sealed or swept. Blocks any further writes or
    /// assembly, so a concurrent caller that observed this session earlier restarts instead of
    /// working on a superseded attempt.
    /// </summary>
    public bool Finalized { get; set; }

    public string PagePath(int pageIndex) => Attempt.PagePath(pageIndex);
}
