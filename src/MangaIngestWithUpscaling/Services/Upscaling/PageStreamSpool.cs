using System.Collections.Concurrent;
using System.IO.Compression;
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
    ///     Number of striped locks serializing the lifecycle operations (open/replace, seal, detach,
    ///     remove, sweep, shutdown) of one task. Tasks sharing a stripe serialize unnecessarily — the
    ///     count is a bound on memory, not a correctness knob; two operations on different tasks must
    ///     never interleave a lifecycle mutation of the same on-disk attempt.
    /// </summary>
    private const int TaskGateStripeCount = 256;

    private readonly object[] _taskGates = Enumerable
        .Range(0, TaskGateStripeCount)
        .Select(_ => new object())
        .ToArray();

    private object TaskGateFor(int taskId) => _taskGates[(uint)taskId % TaskGateStripeCount];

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
            sourceFingerprint: string.Empty
        );
    }

    /// <summary>
    /// Returns the session for a task, opening or adopting the on-disk attempt for its pipeline: an
    /// existing attempt whose identity, engine, pipeline fingerprint, source fingerprint,
    /// destination and page set all match is adopted (its committed pages survive a restart), and
    /// anything else gets a fresh attempt beside the abandoned one. Attempts locked by another
    /// owner raise <see cref="PageSpoolContentionException"/> and an over-limit spool raises
    /// <see cref="PageSpoolCapacityException"/>; both are retryable and must never be answered by
    /// deleting the competing attempt.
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
            sourceFingerprint
        );
    }

    /// <summary>
    ///     Serializes every lifecycle operation of one task (open/replace, seal, detach, remove,
    ///     sweep) on the task's gate stripe, so a manifest can never interleave with a finalizer of
    ///     the same task and observe a session whose terminal STATE write is still pending. Lock
    ///     order is strictly task gate → <see cref="PageStreamSession.Gate"/>; the gate is never
    ///     taken while a session gate is held.
    /// </summary>
    private PageStreamSession OpenSession(
        int taskId,
        string identity,
        string engineIdentity,
        IReadOnlyList<SpoolPageDescriptor> pages,
        string? sourcePath,
        string? destinationIdentity,
        string sourceFingerprint
    )
    {
        lock (TaskGateFor(taskId))
        {
            return OpenSessionCore(
                taskId,
                identity,
                engineIdentity,
                pages,
                sourcePath,
                destinationIdentity,
                sourceFingerprint
            );
        }
    }

    /// <summary>
    /// Opens (or adopts) the attempt for the request and reconciles it with the in-memory session
    /// map. The store call happens before the session map is touched, so a rejected open (contention,
    /// capacity, shutdown) never leaves a half-replaced session behind. Must be called under the
    /// task gate (see <see cref="OpenSession"/>).
    /// </summary>
    private PageStreamSession OpenSessionCore(
        int taskId,
        string identity,
        string engineIdentity,
        IReadOnlyList<SpoolPageDescriptor> pages,
        string? sourcePath,
        string? destinationIdentity,
        string sourceFingerprint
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
            PageStreamSession? existing = TryGetSession(taskId);
            if (existing is not null)
            {
                lock (existing.Gate)
                {
                    if (!existing.Finalized && existing.Assembling)
                    {
                        // An assembly in progress owns the attempt: resetting now would abandon the
                        // spool out from under the finalizer, which would then commit a superseded
                        // identity's results. Leave the session alone: the caller sees the old
                        // identity and restarts its worker, and once assembly finishes (and the
                        // session is sealed) a later manifest opens a fresh attempt.
                        existing.LastTouchedUtc = DateTime.UtcNow;
                        return existing;
                    }
                }
            }

            PageSpoolAttempt attempt = _store.OpenOrAdopt(request);

            if (existing is not null)
            {
                lock (existing.Gate)
                {
                    if (!existing.Finalized && ReferenceEquals(existing.Attempt, attempt))
                    {
                        // The opened attempt is the one this session already wraps: the pipeline is
                        // unchanged, so reuse the session instead of churning instances.
                        existing.PageCount = pages.Count;
                        existing.LastTouchedUtc = DateTime.UtcNow;
                        return existing;
                    }
                }
            }

            PageStreamSession session = new(taskId, identity, engineIdentity, pages.Count, attempt);
            if (existing is null)
            {
                if (_sessions.TryAdd(taskId, session))
                {
                    return session;
                }

                // Another manifest won the race to insert; re-evaluate against its session.
                continue;
            }

            // The identity, engine or pipeline changed, or the old session was finalized under us:
            // the store already abandoned the old attempt, so replace the session instance. Callers
            // still holding the old one see Finalized and restart against the new attempt.
            lock (existing.Gate)
            {
                existing.Finalized = true;
                existing.LastTouchedUtc = DateTime.UtcNow;
            }

            if (_sessions.TryUpdate(taskId, session, existing))
            {
                return session;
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
        PageStreamSession? session = TryGetSession(taskId);
        if (session is null || !TryFinalizeSession(session, PageSpoolState.Abandoned))
        {
            return null;
        }

        return session.Directory;
    }

    /// <summary>
    /// Detaches one specific session (compare-and-remove), so a concurrent manifest that replaced
    /// the task's session with a fresh one is not detached by mistake. Returns the directory to
    /// delete, or null when this instance is no longer the task's current session.
    /// </summary>
    public string? Detach(PageStreamSession session)
    {
        if (!TryFinalizeSession(session, PageSpoolState.Abandoned))
        {
            return null;
        }

        return session.Directory;
    }

    /// <summary>
    ///     Finalizes one specific session under the task gate and its session gate. The session is
    ///     marked finalized and its held attempt is closed with the terminal STATE (recording the
    ///     state and releasing the attempt lock) before the session is compare-and-removed from the
    ///     map and before the post-removal test hook runs, so a caller that observes the session as
    ///     gone also observes the terminal STATE on disk and the released attempt lock — never a
    ///     close still pending off the gate. When <paramref name="closeState"/> is given the attempt
    ///     is closed under both gates; without one the attempt is merely detached from the store.
    ///     Returns false when another owner already finalized the session.
    /// </summary>
    private bool TryFinalizeSession(PageStreamSession session, PageSpoolState? closeState = null)
    {
        // Task gate first, session gate second (the strict lock order): a concurrent manifest of the
        // same task blocks here instead of racing the close.
        lock (TaskGateFor(session.TaskId))
        {
            lock (session.Gate)
            {
                if (session.Finalized)
                {
                    return false;
                }

                session.Finalized = true;

                if (closeState is { } state)
                {
                    // Close before the session becomes unobservable: the terminal STATE is on disk
                    // and the attempt lock released while both gates are still held, so a manifest
                    // that waits on the task gate observes the closed attempt rather than a close
                    // still pending off the gate. The test hook stands in for the real close under
                    // the same gates production uses; DetachAttempt after it is idempotent (the real
                    // close already detached) and covers a hook that only closed.
                    if (CloseAttemptForTests is { } closeAttemptForTests)
                    {
                        closeAttemptForTests(session.Attempt, state);
                    }
                    else
                    {
                        _store.CloseAttempt(session.Attempt, state);
                    }

                    _store.DetachAttempt(session.Attempt);
                }
                else
                {
                    // No terminal state to record: detach the held handle so a concurrent opener
                    // cannot pick it up, without closing the attempt.
                    _store.DetachAttempt(session.Attempt);
                }

                // The attempt is closed/detached before the session leaves the map, so a manifest
                // that sees no session can no longer obtain the held handle. The compare-and-remove
                // still guards against a concurrent replacement; if it no longer matches, the session
                // is already unobservable and the caller still closed/detached the attempt.
                _sessions.TryRemove(
                    new KeyValuePair<int, PageStreamSession>(session.TaskId, session)
                );
                AfterSessionRemovedForTests?.Invoke();

                return true;
            }
        }
    }

    /// <summary>
    /// Seals one specific session (compare-and-remove): finalizes it, records <paramref name="state"/>
    /// in the attempt's STATE file and releases its lock — but deliberately keeps the attempt
    /// directory on disk, where the store's sweep reclaims it (stale TTL or soft-limit LRU) or a
    /// later process adopts it. Returns false when this instance is no longer the task's current
    /// session, so a concurrent manifest that replaced it leaves its fresh state alone.
    /// </summary>
    public bool SealSession(PageStreamSession session, PageSpoolState state) =>
        TryFinalizeSession(session, state);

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
    /// root-lock-synchronized delete path.
    /// </summary>
    public void Remove(int taskId)
    {
        string? directory = Detach(taskId);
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
    public void SweepStale(TimeSpan retention)
    {
        DateTime cutoff = DateTime.UtcNow - retention;
        foreach ((int taskId, PageStreamSession session) in _sessions)
        {
            bool interrupted;
            // Task gate first, session gate second (the strict lock order): the sweep must not race
            // a manifest/finalizer lifecycle operation of the same task.
            lock (TaskGateFor(taskId))
            {
                // Check, close and remove atomically under the gates: a manifest/upload that
                // refreshed LastTouchedUtc, or a finalize/reset that replaced the session, must not
                // be swept. The compare-and-remove overload removes only this exact instance, so a
                // newer live session is left alone.
                lock (session.Gate)
                {
                    if (session.LastTouchedUtc >= cutoff || session.Assembling || session.Finalized)
                    {
                        continue;
                    }

                    // Close the attempt before the session becomes unobservable: a caller that sees
                    // the session gone must also observe the Interrupted STATE on disk and the
                    // released attempt lock, not a still-Active attempt whose close is pending off
                    // the gate. Closing releases the attempt lock so the manifest sees it as
                    // adoptable (Interrupted) or absent rather than wrapping an attempt about to
                    // close. SweepStale already checked !Assembling under the gate, and setting
                    // Finalized stops new writes/assembly.
                    session.Finalized = true;
                    _store.CloseAttempt(session.Attempt, PageSpoolState.Interrupted);
                    interrupted = _sessions.TryRemove(
                        new KeyValuePair<int, PageStreamSession>(taskId, session)
                    );
                    AfterSessionRemovedForTests?.Invoke();
                }
            }

            if (interrupted)
            {
                _logger.LogInformation("Interrupting idle page spool for task {TaskId}.", taskId);
            }
        }

        try
        {
            // Outside all task/session gates: the store sweep takes the spool root lock itself.
            _store.Sweep(retention);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Page spool sweep failed.");
        }
    }

    /// <summary>
    /// Graceful shutdown: marks every open attempt Interrupted and releases its locks so a later
    /// process can adopt the committed pages, and finalizes this instance's sessions. No spool
    /// directory is deleted. Idempotent at the store level; new opens raise
    /// <see cref="PageSpoolException"/> afterwards.
    /// </summary>
    public void ShutdownGracefully()
    {
        foreach (PageStreamSession session in _sessions.Values.ToArray())
        {
            // Task gate first, session gate second (the strict lock order); marking Finalized only —
            // no attempt close and no deletion here, the store's shutdown closes every open attempt.
            lock (TaskGateFor(session.TaskId))
            {
                lock (session.Gate)
                {
                    session.Finalized = true;
                }
            }
        }

        _sessions.Clear();
        _store.ShutdownGracefully();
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
    /// </summary>
    internal Action? AfterSessionRemovedForTests { get; set; }

    /// <summary>
    /// Test seam invoked in place of <see cref="PageSpoolStore.CloseAttempt(PageSpoolAttempt, PageSpoolState)"/>
    /// while the task and session gates are held (production leaves this null and calls the store
    /// directly). The hook is expected to close the attempt; the spool detaches it afterwards
    /// regardless. Lets a test pause a finalizer inside the close and prove a concurrent finalizer
    /// blocks on the gates until the terminal STATE is written and the attempt lock released.
    /// </summary>
    internal Action<PageSpoolAttempt, PageSpoolState>? CloseAttemptForTests { get; set; }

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
