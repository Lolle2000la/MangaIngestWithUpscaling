using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace MangaIngestWithUpscaling.Helpers;

/// <summary>
///     Library-gate mutation session for flows that perform their own file operations outside
///     <see cref="ArchiveMutationBoundary" /> (for example ingest, repair, merge or helper-driven
///     flows) while keeping their existing chapter gate/permit. Acquiring a session takes a
///     <see cref="LibraryMutationBatch" /> for every supplied library root, then obtains and
///     validates one fresh complete versioned <see cref="OriginalArchiveIndex" /> under that held
///     gate (from a fresh loader or a supplied versioned snapshot). The flow calls
///     <see cref="MarkMutationStarting" /> immediately before its first destructive write and the
///     session publishes the mutation version while still holding the library gate when it is
///     disposed, even on exceptions or partial outcomes after marking.
/// </summary>
public sealed class LibraryMutationSession : IDisposable, IAsyncDisposable
{
    private readonly string?[] _libraryRoots;

    private LibraryMutationSession(
        LibraryMutationBatch batch,
        OriginalArchiveIndex index,
        string?[] libraryRoots
    )
    {
        Batch = batch;
        Index = index;
        _libraryRoots = libraryRoots;
    }

    /// <summary>The gate lease and mutation-version publication capability owned by this session.</summary>
    public LibraryMutationBatch Batch { get; }

    /// <summary>The validated complete versioned snapshot obtained under the held library gate.</summary>
    public OriginalArchiveIndex Index { get; }

    /// <summary>Library roots covered by this session's batch.</summary>
    public IReadOnlyCollection<string?> LibraryRoots => _libraryRoots;

    /// <summary>True when this session's batch covers <paramref name="libraryRoot" />.</summary>
    public bool CoversRoot(string? libraryRoot) => Batch.Covers(libraryRoot);

    /// <summary>
    ///     Records that the flow is about to perform its first destructive write. Does not advance the
    ///     mutation version yet so nested held-gate evaluations still see the session's snapshot as
    ///     current.
    /// </summary>
    public void MarkMutationStarting() => Batch.MarkMutationStarting();

    public void MarkNonOriginalMutationStarting() => Batch.MarkNonOriginalMutationStarting();

    public void MarkMutationStarting(LibraryMutationScope scope) =>
        Batch.MarkMutationStarting(scope);

    /// <summary>Publishes the session's mutation version bump while the gate is still held.</summary>
    public void PublishMutationVersion() => Batch.PublishMutationVersion();

    /// <summary>
    ///     Asynchronously acquires the library mutation batch for <paramref name="libraryRoots" />
    ///     and validates a fresh complete versioned index under that held gate. When
    ///     <paramref name="reuseValidatedSnapshot" /> is set, a supplied <paramref name="snapshot" />
    ///     that already validates under the held gate (complete, non-stale, version-current and
    ///     root-covering) and whose captured <see cref="LibraryMutationStamp.RootSet" /> exactly
    ///     equals the required root set for <paramref name="libraryRoots" /> is reused without
    ///     invoking <paramref name="freshOriginalsLoader" />. A snapshot captured for a wider or
    ///     different root set reloads through the loader (so configuration changes such as a
    ///     cleared root keep fail-closed loader semantics), and the loaded index must also
    ///     validate for exactly the required root set when reuse was opted in; a wider
    ///     supplied snapshot without a loader, or a loader that returns a snapshot for a
    ///     different root set, fails closed. Without that opt-in the supplied loader is always
    ///     invoked, preserving reload semantics for callers whose loader also re-reads library
    ///     configuration. Returns null (and releases the gate without bumping any version) when
    ///     acquisition or validation fails closed.
    /// </summary>
    public static async Task<LibraryMutationSession?> TryAcquireAsync(
        IEnumerable<string?> libraryRoots,
        OriginalArchiveIndex? snapshot,
        FreshOriginalArchiveIndexLoader? freshOriginalsLoader,
        ILogger? logger = null,
        CancellationToken cancellationToken = default,
        bool reuseValidatedSnapshot = false
    )
    {
        ArgumentNullException.ThrowIfNull(libraryRoots);
        ILogger effectiveLogger = logger ?? NullLogger.Instance;
        string?[] roots = libraryRoots.ToArray();
        LibraryMutationBatch batch = await LibraryArchiveMutationGate
            .AcquireBatchAsync(roots, cancellationToken)
            .ConfigureAwait(false);
        SessionValidationOutcome outcome = await ValidateOrReleaseAsync(
                batch,
                roots,
                snapshot,
                freshOriginalsLoader,
                effectiveLogger,
                cancellationToken,
                reuseValidatedSnapshot
            )
            .ConfigureAwait(false);
        return outcome.Session;
    }

    /// <summary>
    ///     Asynchronous acquisition with the same validation, reuse and fresh-loader semantics as the
    ///     synchronous <see cref="Acquire" /> overload. Returns the session when acquisition and
    ///     snapshot validation succeed. When acquisition fails closed (loader failure, loader returning
    ///     no task, or a stale, unversioned, incomplete, uncovered or non-reusable snapshot) the gate
    ///     is released without bumping any version and <see cref="InvalidOperationException" /> is
    ///     thrown with the same refusal message the synchronous overload would have used.
    /// </summary>
    public static async Task<LibraryMutationSession> AcquireAsync(
        IEnumerable<string?> libraryRoots,
        OriginalArchiveIndex? snapshot,
        FreshOriginalArchiveIndexLoader? freshOriginalsLoader,
        ILogger? logger = null,
        CancellationToken cancellationToken = default,
        bool reuseValidatedSnapshot = false
    )
    {
        ArgumentNullException.ThrowIfNull(libraryRoots);
        ILogger effectiveLogger = logger ?? NullLogger.Instance;
        string?[] roots = libraryRoots.ToArray();
        LibraryMutationBatch batch = await LibraryArchiveMutationGate
            .AcquireBatchAsync(roots, cancellationToken)
            .ConfigureAwait(false);
        SessionValidationOutcome outcome = await ValidateOrReleaseAsync(
                batch,
                roots,
                snapshot,
                freshOriginalsLoader,
                effectiveLogger,
                cancellationToken,
                reuseValidatedSnapshot
            )
            .ConfigureAwait(false);
        if (outcome.Session is not null)
        {
            return outcome.Session;
        }

        string refusalReason = outcome.FailureReason
            ?? "the original archive index snapshot could not be validated";
        if (outcome.LoaderException is not null)
        {
            throw new InvalidOperationException(refusalReason, outcome.LoaderException);
        }

        throw new InvalidOperationException(refusalReason);
    }

    /// <summary>
    ///     Non-blocking, fail-closed synchronous acquisition for flows that cannot await (for
    ///     example synchronous repair paths). Returns null when a root is busy or the snapshot
    ///     cannot be validated.
    /// </summary>
    public static LibraryMutationSession? TryAcquire(
        IEnumerable<string?> libraryRoots,
        OriginalArchiveIndex? snapshot,
        Func<OriginalArchiveIndex?>? freshOriginalsLoader = null,
        ILogger? logger = null
    )
    {
        ArgumentNullException.ThrowIfNull(libraryRoots);
        ILogger effectiveLogger = logger ?? NullLogger.Instance;
        string?[] roots = libraryRoots.ToArray();
        LibraryMutationBatch? batch = LibraryArchiveMutationGate.TryAcquireBatch(roots);
        if (batch is null)
        {
            effectiveLogger.LogWarning(
                "Refusing library mutation session: a library-wide mutation is already in progress for the requested roots"
            );
            return null;
        }

        OriginalArchiveIndex? index = snapshot;
        if (freshOriginalsLoader is not null)
        {
            try
            {
                index = freshOriginalsLoader();
            }
            catch (Exception ex)
            {
                batch.Dispose();
                effectiveLogger.LogWarning(
                    ex,
                    "Refusing library mutation session: the fresh original archive index loader failed"
                );
                return null;
            }
        }

        if (!ValidateSnapshot(index, roots, batch, effectiveLogger, out string? failureReason))
        {
            batch.Dispose();
            return null;
        }

        return new LibraryMutationSession(batch, index!, roots);
    }

    /// <summary>
    ///     Blocking synchronous acquisition, symmetrical with <see cref="TryAcquireAsync" />. The
    ///     library gate wait is context-free (<see cref="SemaphoreSlim.Wait()" />), so synchronous
    ///     flows such as a repair path do not deadlock on a captured synchronization context. With
    ///     <paramref name="reuseValidatedSnapshot" /> a snapshot is reused only when it validates
    ///     under the held gate and its captured root set exactly equals the required root set,
    ///     matching <see cref="TryAcquireAsync" />. Throws
    ///     <see cref="InvalidOperationException" /> when the snapshot cannot be validated.
    /// </summary>
    public static LibraryMutationSession Acquire(
        IEnumerable<string?> libraryRoots,
        OriginalArchiveIndex? snapshot,
        Func<OriginalArchiveIndex?>? freshOriginalsLoader = null,
        ILogger? logger = null,
        bool reuseValidatedSnapshot = false
    )
    {
        ArgumentNullException.ThrowIfNull(libraryRoots);
        ILogger effectiveLogger = logger ?? NullLogger.Instance;
        string?[] roots = libraryRoots.ToArray();
        LibraryMutationBatch batch = LibraryArchiveMutationGate.AcquireBatch(roots);
        if (
            reuseValidatedSnapshot
            && snapshot is not null
            && CanReuseValidatedSnapshot(snapshot, roots, batch)
        )
        {
            return new LibraryMutationSession(batch, snapshot, roots);
        }

        OriginalArchiveIndex? index = snapshot;
        if (freshOriginalsLoader is not null)
        {
            try
            {
                index = freshOriginalsLoader();
            }
            catch (Exception ex)
            {
                batch.Dispose();
                throw new InvalidOperationException(
                    "the fresh original archive index loader failed",
                    ex
                );
            }
        }

        if (reuseValidatedSnapshot)
        {
            if (
                !LibraryMutationValidation.TryValidateVersionedSnapshotForExactRootReuse(
                    index,
                    roots,
                    batch,
                    out string? reuseFailureReason
                )
            )
            {
                batch.Dispose();
                string refusalReason =
                    $"the original archive index snapshot is not reusable for the required roots: {reuseFailureReason}";
                effectiveLogger.LogWarning(
                    "Refusing library mutation session: {Reason}.",
                    refusalReason
                );
                throw new InvalidOperationException(refusalReason);
            }

            return new LibraryMutationSession(batch, index!, roots);
        }

        if (!ValidateSnapshot(index, roots, batch, effectiveLogger, out string? failureReason))
        {
            batch.Dispose();
            throw new InvalidOperationException(failureReason);
        }

        return new LibraryMutationSession(batch, index!, roots);
    }

    /// <summary>Disposes the batch, publishing any marked mutation version before releasing the gate.</summary>
    public void Dispose() => Batch.Dispose();

    /// <summary>Publishes any marked mutation version while still holding the gate, then releases it.</summary>
    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    /// <summary>
    ///     Invokes the held-library-gate move boundary core with this session's batch and validated
    ///     index. The caller keeps whatever chapter gate/permit protocol its flow already uses.
    /// </summary>
    public Task<ArchiveDecision> MoveFileWithHeldGateAsync(
        IFileSystem fileSystem,
        string sourcePath,
        string targetPath,
        string libraryRoot,
        ILogger logger,
        int ownerChapterId,
        bool operationTargetsOwnOriginal,
        CancellationToken cancellationToken = default,
        ArchiveMutationProtectionMode? sourceProtection = null,
        ArchiveMutationProtectionMode? targetProtection = null,
        bool invalidateProtectedOriginals = true,
        bool preserveProtectedOriginalsOnVerifiedSuccess = false
    ) =>
        ArchiveMutationBoundary.MoveFileWithHeldLibraryGateAsync(
            Batch,
            fileSystem,
            sourcePath,
            targetPath,
            libraryRoot,
            logger,
            Index,
            ownerChapterId,
            operationTargetsOwnOriginal,
            cancellationToken,
            sourceProtection,
            targetProtection,
            invalidateProtectedOriginals,
            preserveProtectedOriginalsOnVerifiedSuccess
        );

    /// <summary>
    ///     Invokes the held-library-gate delete boundary core with this session's batch and validated
    ///     index.
    /// </summary>
    public Task<ArchiveDecision> DeleteFileWithHeldGateAsync(
        string path,
        string libraryRoot,
        ILogger logger,
        int ownerChapterId,
        bool operationTargetsOwnOriginal,
        Action<string>? deleteFile = null,
        CancellationToken cancellationToken = default,
        bool invalidateProtectedOriginals = true
    ) =>
        ArchiveMutationBoundary.DeleteFileWithHeldLibraryGateAsync(
            Batch,
            path,
            libraryRoot,
            logger,
            Index,
            ownerChapterId,
            operationTargetsOwnOriginal,
            deleteFile,
            cancellationToken,
            invalidateProtectedOriginals
        );

    private enum SessionValidationRefusal
    {
        None,
        LoaderFailed,
        LoaderReturnedNoTask,
        ReuseFailed,
        SnapshotFailed,
    }

    private readonly record struct SessionValidationOutcome(
        LibraryMutationSession? Session,
        string? FailureReason,
        Exception? LoaderException,
        SessionValidationRefusal Refusal
    );

    private static async Task<SessionValidationOutcome> ValidateOrReleaseAsync(
        LibraryMutationBatch batch,
        string?[] roots,
        OriginalArchiveIndex? snapshot,
        FreshOriginalArchiveIndexLoader? freshOriginalsLoader,
        ILogger logger,
        CancellationToken cancellationToken,
        bool reuseValidatedSnapshot
    )
    {
        // Opt-in reuse: a supplied snapshot that validates under the held gate (complete,
        // non-stale, version-current and root-covering) AND was captured for exactly the required
        // root set is as current as a fresh load, so reuse it instead of invoking the loader. A
        // snapshot captured for a wider/different root set is reloaded so library configuration
        // changes (such as a cleared root) keep fail-closed loader semantics; a stale, incomplete,
        // unversioned, uncovered or otherwise invalid snapshot also falls through to the loader.
        // When reuse is opted in, the final index (supplied or reloaded) must satisfy that same
        // exact-root reuse validation; a wider snapshot is never accepted through coverage-only
        // validation.
        if (
            reuseValidatedSnapshot
            && snapshot is not null
            && CanReuseValidatedSnapshot(snapshot, roots, batch)
        )
        {
            return new SessionValidationOutcome(
                new LibraryMutationSession(batch, snapshot, roots),
                null,
                null,
                SessionValidationRefusal.None
            );
        }

        OriginalArchiveIndex? index = snapshot;
        if (freshOriginalsLoader is not null)
        {
            Task<OriginalArchiveIndex>? loadTask;
            try
            {
                loadTask = freshOriginalsLoader(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                await batch.DisposeAsync().ConfigureAwait(false);
                throw;
            }
            catch (Exception ex)
            {
                await batch.DisposeAsync().ConfigureAwait(false);
                logger.LogWarning(
                    ex,
                    "Refusing library mutation session: the fresh original archive index loader failed"
                );
                return new SessionValidationOutcome(
                    null,
                    "the fresh original archive index loader failed",
                    ex,
                    SessionValidationRefusal.LoaderFailed
                );
            }

            if (loadTask is null)
            {
                await batch.DisposeAsync().ConfigureAwait(false);
                logger.LogWarning(
                    "Refusing library mutation session: the fresh original archive index loader returned no task"
                );
                return new SessionValidationOutcome(
                    null,
                    "the fresh original archive index loader returned no task",
                    null,
                    SessionValidationRefusal.LoaderReturnedNoTask
                );
            }

            try
            {
                index = await loadTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                await batch.DisposeAsync().ConfigureAwait(false);
                throw;
            }
            catch (Exception ex)
            {
                await batch.DisposeAsync().ConfigureAwait(false);
                logger.LogWarning(
                    ex,
                    "Refusing library mutation session: the fresh original archive index loader failed"
                );
                return new SessionValidationOutcome(
                    null,
                    "the fresh original archive index loader failed",
                    ex,
                    SessionValidationRefusal.LoaderFailed
                );
            }
        }

        if (reuseValidatedSnapshot)
        {
            if (
                !LibraryMutationValidation.TryValidateVersionedSnapshotForExactRootReuse(
                    index,
                    roots,
                    batch,
                    out string? reuseFailureReason
                )
            )
            {
                await batch.DisposeAsync().ConfigureAwait(false);
                logger.LogWarning(
                    "Refusing library mutation session: the original archive index snapshot is not reusable for the required roots: {Reason}.",
                    reuseFailureReason
                );
                return new SessionValidationOutcome(
                    null,
                    $"the original archive index snapshot is not reusable for the required roots: {reuseFailureReason}",
                    null,
                    SessionValidationRefusal.ReuseFailed
                );
            }

            return new SessionValidationOutcome(
                new LibraryMutationSession(batch, index!, roots),
                null,
                null,
                SessionValidationRefusal.None
            );
        }

        if (!ValidateSnapshot(index, roots, batch, logger, out string? failureReason))
        {
            await batch.DisposeAsync().ConfigureAwait(false);
            logger.LogWarning("Refusing library mutation session: {Reason}.", failureReason);
            return new SessionValidationOutcome(
                null,
                failureReason,
                null,
                SessionValidationRefusal.SnapshotFailed
            );
        }

        return new SessionValidationOutcome(
            new LibraryMutationSession(batch, index!, roots),
            null,
            null,
            SessionValidationRefusal.None
        );
    }

    /// <summary>
    ///     Opt-in reuse requires both a snapshot that validates under the held gate and an exact
    ///     match between its captured <see cref="LibraryMutationStamp.RootSet" /> and the required
    ///     root set for <paramref name="roots" />. A wider snapshot covers the required roots but
    ///     may still reflect configuration the caller has since changed; such a snapshot must be
    ///     reloaded by the loader instead of reused.
    /// </summary>
    private static bool CanReuseValidatedSnapshot(
        OriginalArchiveIndex snapshot,
        IReadOnlyCollection<string?> roots,
        LibraryMutationBatch batch
    ) =>
        LibraryMutationValidation.TryValidateVersionedSnapshotForExactRootReuse(
            snapshot,
            roots,
            batch,
            out _
        );

    private static bool ValidateSnapshot(
        OriginalArchiveIndex? index,
        IReadOnlyCollection<string?> requiredLibraryRoots,
        LibraryMutationBatch batch,
        ILogger logger,
        out string? failureReason
    )
    {
        if (
            LibraryMutationValidation.TryValidateVersionedSnapshot(
                index,
                requiredLibraryRoots,
                batch,
                out failureReason
            )
        )
        {
            return true;
        }

        logger.LogWarning("Refusing library mutation session: {Reason}.", failureReason);
        return false;
    }
}
