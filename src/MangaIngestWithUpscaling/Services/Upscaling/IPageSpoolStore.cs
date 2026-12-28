using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling.Spool;

namespace MangaIngestWithUpscaling.Services.Upscaling;

/// <summary>
/// Stores the upscaled pages of a page-streamed task and assembles the final chapter from them.
/// The handlers depend on this seam rather than on the concrete spool, so the process-local
/// constraint is stated once here instead of being repeated at every call site.
///
/// The production implementation, <see cref="PageStreamSpool"/>, keeps a task's session in memory
/// and its page files on local disk, so it is <b>process-local by design</b>: the manifest that
/// creates a task's session, the page fetches and the page uploads must all reach the same replica.
/// This interface exposes the mutable concrete <see cref="PageStreamSession"/> and the spool's
/// budget internals and omits lifecycle operations such as <c>Remove</c>/<c>SweepStale</c>, so a
/// distributed adapter is not achievable without reworking the handlers; a deployment must instead
/// pin every RPC for a chapter to one replica. This mirrors the single-replica constraint recorded
/// in <c>docs/PAGE_STREAMING_KNOWN_LIMITATIONS.md</c>.
/// <para>
/// Resume is <b>durable across server restarts</b>. The completed-page set is journalled on disk
/// in the task's spool attempt (keyed by the stable task key <c>server-{taskId}</c>), so a dropped
/// worker or connection resumes where it left off and a server restart adopts the attempt whose
/// identity, engine, pipeline and page set still match instead of re-streaming the chapter. See
/// <c>docs/PAGE_STREAMING_KNOWN_LIMITATIONS.md</c> for the durability guarantees (crash versus
/// power loss) and the cleanup that reclaims superseded attempts.
/// </para>
/// </summary>
public interface IPageSpoolStore
{
    /// <summary>
    /// Returns the session for a task, creating it or opening a fresh attempt when the content
    /// identity or the engine identity changed. A changed identity abandons the old attempt (it is
    /// never mixed with the new one) so pages produced by different engines never end up in one
    /// chapter.
    /// </summary>
    PageStreamSession GetOrCreateSession(
        int taskId,
        string identity,
        string engineIdentity,
        int pageCount
    );

    /// <summary>
    /// Returns the session for a task, opening or adopting the on-disk attempt for its pipeline.
    /// An existing attempt whose identity, engine, pipeline fingerprint, source fingerprint,
    /// destination and page set all match is adopted — its committed pages survive a server
    /// restart — and anything else gets a fresh attempt beside the abandoned one.
    /// <para>
    /// Attempts actively locked by another non-closing owner raise
    /// <see cref="PageSpoolContentionException"/>; an attempt observed terminal — or being closed
    /// by its owner — is skipped and a fresh attempt may be created beside it; an over-limit spool
    /// raises <see cref="PageSpoolCapacityException"/>. Both exceptions are retryable and must
    /// never be answered by deleting the competing attempt.
    /// </para>
    /// </summary>
    Task<PageStreamSession> GetOrCreateSessionAsync(
        int taskId,
        string identity,
        string engineIdentity,
        IReadOnlyList<SpoolPageDescriptor> pages,
        string sourcePath,
        string? destinationIdentity,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Returns the session for a task if the manifest for this replica created one. An upload that
    /// finds no session is on the wrong replica (or skipped the manifest); that must be surfaced
    /// rather than silently spooled into a session that will never finalize.
    /// </summary>
    PageStreamSession? TryGetSession(int taskId);

    /// <summary>The indexes of the pages committed to the session so far.</summary>
    IReadOnlyCollection<int> GetCompletedPages(PageStreamSession session);

    /// <summary>
    /// Bytes committed to the session so far, reported in a manifest's capability-gated spool
    /// metrics.
    /// </summary>
    long GetTotalBytes(PageStreamSession session);

    /// <summary>
    /// The spool's resolved per-task hard byte budget, reported in a manifest's capability-gated
    /// spool metrics.
    /// </summary>
    long EffectiveMaxTaskBytes { get; }

    /// <summary>
    /// Opens a unique temp file for a page so a caller can stream bytes straight to disk instead of
    /// buffering the whole page in memory. The page is only recorded as done once
    /// <see cref="TryCommitPage"/> moves the temp file into place.
    /// </summary>
    FileStream BeginPageWrite(PageStreamSession session, int pageIndex, out string tempPath);

    /// <summary>
    /// Atomically moves a completed page into place and records it as done, but only while the
    /// session still holds <paramref name="expectedIdentity"/> and
    /// <paramref name="expectedEngineIdentity"/>. A session replaced by a concurrent manifest
    /// (content or engine changed) is stale, so the page is dropped instead of being mixed into the
    /// new chapter. The per-task byte budget is enforced against the temp file's real bytes;
    /// <paramref name="size"/> is advisory. Re-uploading byte-identical content is idempotent and
    /// reports <see cref="CommitPageResult.Committed"/>.
    /// <para>
    /// <paramref name="pageMetadata"/> is the per-page execution metadata journaled with the page
    /// and recorded for <see cref="GetPageMetadata"/>. A replacement commit replaces the previous
    /// entry for the index (and drops it when null, since the old metadata described the old
    /// bytes); a byte-identical duplicate keeps the existing entry untouched. See
    /// <see cref="PageSpoolStore.CommitPage(PageSpoolAttempt, int, string, long, PageUpscaleMetadata)"/>.
    /// </para>
    /// </summary>
    CommitPageResult TryCommitPage(
        PageStreamSession session,
        string expectedIdentity,
        string expectedEngineIdentity,
        int pageIndex,
        string tempPath,
        long size = 0,
        PageUpscaleMetadata? pageMetadata = null
    );

    /// <summary>
    /// A snapshot of the per-page execution metadata committed to the session so far, keyed by page
    /// index. A page whose commit carried no metadata (a legacy worker, or a commit without one)
    /// simply has no entry; readers assembling a marker supply their own degraded record for those.
    /// </summary>
    IReadOnlyDictionary<int, PageUpscaleMetadata> GetPageMetadata(PageStreamSession session);

    /// <summary>
    ///     Reserves in-flight bytes for a page that is still streaming, so many concurrent uploads
    ///     cannot each write up to <c>MaxPageBytes</c> to temp before any committed-byte check runs.
    ///     Returns <see cref="ReserveInFlightResult.OverBudget"/> when the committed total plus this
    ///     page alone exceeds the per-task budget (deterministic) and
    ///     <see cref="ReserveInFlightResult.TransientlyFull"/> when only peers' in-flight reservations
    ///     push it over (retryable). Reservations are scoped to the session instance; the
    ///     <paramref name="generation"/> out value is an opaque compatibility token that must be
    ///     passed to <see cref="ReleaseInFlight"/>.
    /// </summary>
    ReserveInFlightResult TryReserveInFlight(
        PageStreamSession session,
        int pageIndex,
        long bytes,
        out long generation
    );

    /// <summary>Releases a reservation made by <see cref="TryReserveInFlight"/>.</summary>
    void ReleaseInFlight(PageStreamSession session, long generation, long bytes);

    /// <summary>True once every page of the session has been committed.</summary>
    bool IsComplete(PageStreamSession session);

    /// <summary>
    /// Claims the one-shot finalize for a session, so two workers that both see the chapter as
    /// complete cannot assemble it concurrently. Also refuses when the session's identity no longer
    /// matches the caller's, so a stale worker cannot finalize the new identity's chapter.
    /// </summary>
    bool TryBeginAssembly(PageStreamSession session, string expectedIdentity);

    /// <summary>
    /// True once the session has been finalized (replaced, sealed or swept). A caller that held the
    /// session across a concurrent finalize must restart rather than report the discarded chapter
    /// as done.
    /// </summary>
    bool IsFinalized(PageStreamSession session);

    /// <summary>Releases the one-shot finalize claimed by <see cref="TryBeginAssembly"/>.</summary>
    void EndAssembly(PageStreamSession session);

    /// <summary>
    /// Removes pages whose spooled file is missing from the completed set, so a restarted chapter
    /// re-fetches them instead of failing assembly again. Recomputes the committed byte total.
    /// </summary>
    void ForgetMissingPages(PageStreamSession session);

    /// <summary>
    /// Builds the final CBZ at <paramref name="destinationPath"/> from the source archive: every
    /// non-image entry is copied unchanged and every image entry is replaced by its spooled page,
    /// written under the page's output name.
    /// <para>
    /// The entry order is the one the whole-CBZ writer produces, not the source archive's: non-image
    /// entries first in source order, then the pages in <see cref="SpoolPageDescriptor.Index"/> order.
    /// The page order is content (a reader uses the archive's physical order) and it must not depend
    /// on the order a source zip happens to store its entries in.
    /// </para>
    /// </summary>
    void Assemble(
        PageStreamSession session,
        string expectedIdentity,
        string sourcePath,
        IReadOnlyList<SpoolPageDescriptor> pages,
        string destinationPath
    );

    /// <summary>
    /// Builds a CBZ containing only the spooled pages, named by their output names. Used for
    /// repair, where the result is merged into the existing upscaled chapter rather than replacing
    /// it.
    /// </summary>
    void AssemblePagesOnly(
        PageStreamSession session,
        string expectedIdentity,
        IReadOnlyList<SpoolPageDescriptor> pages,
        string destinationPath
    );

    /// <summary>
    /// Detaches one specific session (compare-and-remove), so a concurrent manifest that replaced the
    /// task's session with a fresh one is not detached by mistake. Returns the directory to delete,
    /// or null when this instance is no longer the task's current session.
    /// </summary>
    string? Detach(PageStreamSession session);

    /// <summary>
    /// Seals one specific session (compare-and-remove): finalizes it, records
    /// <paramref name="state"/> in the attempt's STATE file and releases its lock, but keeps the
    /// attempt directory on disk for the sweep (or for adoption by a later process). Returns false
    /// when this instance is no longer the task's current session.
    /// </summary>
    bool SealSession(PageStreamSession session, PageSpoolState state);

    /// <summary>
    /// Deletes a detached session's directory. Best-effort: the store renames the detached attempt
    /// out of the manifest-scan namespace under the spool's structural lock before recursively
    /// deleting it outside the lock, so a concurrent manifest can never observe a half-deleted
    /// attempt.
    /// </summary>
    void DeleteDirectory(string directory);
}
