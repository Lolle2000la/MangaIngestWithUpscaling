using System.Collections.ObjectModel;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace MangaIngestWithUpscaling.Helpers;

/// <summary>
///     Result of an optimistic read-only original-archive preflight. On success <see cref="Value" />
///     holds the caller's evaluation result and <see cref="Indexes" /> holds the validated index
///     keyed by library id; on failure <see cref="RefusalReason" /> carries the canonical validation
///     reason and <see cref="Value" /> is default.
/// </summary>
internal sealed class OriginalArchivePreflightEvaluation<T>
{
    private static readonly IReadOnlyDictionary<int, OriginalArchiveIndex> EmptyIndexes =
        new ReadOnlyDictionary<int, OriginalArchiveIndex>(
            new Dictionary<int, OriginalArchiveIndex>()
        );
    private static readonly IReadOnlyDictionary<int, string> EmptyFailures = new ReadOnlyDictionary<
        int,
        string
    >(new Dictionary<int, string>());

    private OriginalArchivePreflightEvaluation(
        bool succeeded,
        T value,
        string? refusalReason,
        IReadOnlyDictionary<int, OriginalArchiveIndex> indexes,
        IReadOnlyDictionary<int, string> failedLibraries
    )
    {
        Succeeded = succeeded;
        Value = value;
        RefusalReason = refusalReason;
        Indexes = indexes;
        FailedLibraries = failedLibraries;
    }

    public bool Succeeded { get; }

    /// <summary>The evaluation value; valid only when <see cref="Succeeded" /> is true.</summary>
    public T Value { get; }

    /// <summary>The canonical refusal reason when failed, null on success.</summary>
    public string? RefusalReason { get; }

    /// <summary>Validated original archive indexes keyed by library id; empty on failure.</summary>
    public IReadOnlyDictionary<int, OriginalArchiveIndex> Indexes { get; }

    /// <summary>
    ///     Per-library canonical validation failure reasons keyed by library id; empty on success
    ///     and when a failure cannot be attributed to one library (for example a failed resolve).
    /// </summary>
    public IReadOnlyDictionary<int, string> FailedLibraries { get; }

    /// <summary>The validated index when exactly one library was evaluated; otherwise null.</summary>
    public OriginalArchiveIndex? Index => Indexes.Count == 1 ? Indexes.Values.First() : null;

    internal static OriginalArchivePreflightEvaluation<T> Success(
        T value,
        IReadOnlyDictionary<int, OriginalArchiveIndex> indexes
    ) => new(true, value, null, indexes, EmptyFailures);

    internal static OriginalArchivePreflightEvaluation<T> Failure(
        string refusalReason,
        IReadOnlyDictionary<int, string>? failedLibraries = null
    ) =>
        new(
            false,
            default!,
            refusalReason,
            EmptyIndexes,
            failedLibraries is null || failedLibraries.Count == 0
                ? EmptyFailures
                : new ReadOnlyDictionary<int, string>(new Dictionary<int, string>(failedLibraries))
        );

    internal static OriginalArchivePreflightEvaluation<T> FailureForLibrary(
        int libraryId,
        string refusalReason
    ) => Failure(refusalReason, new Dictionary<int, string> { [libraryId] = refusalReason });
}

/// <summary>
///     Read-only preflight helpers for the protected original archive index. Production
///     library-wide mutations publish their version bump only while holding the library mutation
///     gate, so read-only preflight loads and evaluates the index optimistically outside any gate
///     and then briefly acquires a shared read lease only to revalidate the loaded index under the
///     gate. Any mutation that publishes while the index is loading, being evaluated or committed
///     advances the stamp; the helper retries a bounded number of times and only accepts a
///     snapshot that is still current under the read lease. A snapshot that stays stale or fails
///     another validation is returned with its canonical refusal reason so callers fail closed.
///     The helper never marks a mutation as starting and never publishes a new mutation version.
/// </summary>
internal static class OriginalArchiveProtectionPreflight
{
    /// <summary>Maximum number of index loads attempted by the optimistic preflight.</summary>
    internal const int MaxLoadAttempts = 3;

    /// <summary>
    ///     Maximum number of shared-read-lease fallback attempts when library roots or ids keep
    ///     changing while the fallback waits for or holds the read lease.
    /// </summary>
    internal const int MaxLeasedAttempts = 3;

    /// <summary>
    ///     Refusal reason used when the protected original archive index could not be loaded and
    ///     validated as current under the library mutation gate.
    /// </summary>
    internal const string SessionUnavailableRefusalReason =
        "the protected original archive index could not be loaded and validated as current under the library mutation gate";

    /// <summary>
    ///     Evaluates a read-only preflight against the protected original archive index of one
    ///     library. On each bounded attempt the library is resolved, a complete versioned index is
    ///     loaded (or a reusable current exact-root snapshot is reused on the first attempt),
    ///     pre-validated outside any gate, the library is resolved a second time so the tracked rows
    ///     cover the same state as the loaded index/stamp, the caller's evaluation runs outside any
    ///     gate, and the index is post-validated while a brief shared read lease is held. Only a
    ///     stale-mutation or post-load re-resolution mismatch is retried; every other failure returns
    ///     the canonical validation reason.
    /// </summary>
    /// <param name="resolveLibraryAsync">
    ///     Reloads the current library (and the chapter/manga rows the caller tracks) from the
    ///     database. It is invoked twice per attempt and must be idempotent and read-only: once
    ///     before the index load and once after the index load before evaluation, so a mutation
    ///     committed between the first refresh and the index stamp capture cannot leave tracked rows
    ///     stale while the loaded index/stamp already observes it. Returning null on either call
    ///     fails closed as unavailable without retrying; the second call also invalidates the
    ///     loaded index first. A changed library id or configured-root set on the second call
    ///     invalidates the index and retries bounded, failing closed with the canonical stale reason
    ///     on exhaustion.
    /// </param>
    /// <param name="evaluateAsync">
    ///     Evaluates source/target protection decisions against the freshly loaded index and the
    ///     refreshed rows. It must be idempotent and must not mutate protected files, the index or
    ///     library mutation state: it is invoked again on a retry with fresh rows and a new index.
    /// </param>
    internal static async Task<OriginalArchivePreflightEvaluation<T>> EvaluateAsync<T>(
        ApplicationDbContext dbContext,
        Func<CancellationToken, Task<Library?>> resolveLibraryAsync,
        ILogger logger,
        Func<OriginalArchiveIndex, Library, CancellationToken, Task<T>> evaluateAsync,
        CancellationToken cancellationToken,
        OriginalArchiveIndex? reusableSnapshot = null,
        IOriginalArchiveIndexCache? indexCache = null
    )
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        ArgumentNullException.ThrowIfNull(resolveLibraryAsync);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(evaluateAsync);

        for (int attempt = 1; attempt <= MaxLoadAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Library? library = await resolveLibraryAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (library is null)
            {
                return OriginalArchivePreflightEvaluation<T>.Failure(
                    SessionUnavailableRefusalReason
                );
            }

            string?[] roots = LibraryMutationValidation.ConfiguredRoots(library);
            LibraryRootSet requiredRoots = LibraryRootSet.Create(roots);
            OriginalArchiveIndex? index = null;
            if (attempt == 1 && reusableSnapshot is not null)
            {
                if (
                    LibraryMutationValidation.TryValidateVersionedSnapshotForExactRootReuse(
                        reusableSnapshot,
                        roots,
                        knownBatch: null,
                        out _
                    )
                )
                {
                    index = reusableSnapshot;
                }
                else
                {
                    // A stale or mismatched snapshot is never reused; invalidating it keeps any
                    // other holder from accepting an index that failed reuse validation.
                    reusableSnapshot.Invalidate();
                }
            }

            if (index is null)
            {
                index = indexCache is not null
                    ? await indexCache
                        .GetOrLoadAsync(dbContext, library, cancellationToken)
                        .ConfigureAwait(false)
                    : await OriginalArchiveIndex
                        .LoadForLibraryAsync(dbContext, library, cancellationToken)
                        .ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
            }

            if (
                !LibraryMutationValidation.TryValidateVersionedSnapshot(
                    index,
                    requiredRoots,
                    out string? preReason
                )
            )
            {
                index.Invalidate();
                if (IsStaleMutationReason(preReason))
                {
                    if (attempt < MaxLoadAttempts)
                    {
                        logger.LogDebug(
                            "Reloading the protected original archive index for library {LibraryId} because a library-wide mutation completed while the preflight index was loading (attempt {Attempt} of {MaxAttempts}).",
                            library.Id,
                            attempt + 1,
                            MaxLoadAttempts
                        );
                        continue;
                    }

                    break;
                }

                string failureReason = CanonicalRefusalReason(preReason);
                logger.LogWarning(
                    "Refusing the protected original archive index for library {LibraryId} because it could not be validated as current for the library-wide mutation preflight: {Reason}.",
                    library.Id,
                    failureReason
                );
                return OriginalArchivePreflightEvaluation<T>.FailureForLibrary(
                    library.Id,
                    failureReason
                );
            }

            // Resolve the current library/rows again after the index load: a mutation committed
            // between the first resolve and the stamp capture leaves tracked rows stale while the
            // loaded index/stamp already reflects it, so evaluation must only run once both observe
            // the same state. A changed library id or root set means the loaded index no longer
            // matches the current library and is retried bounded, failing closed as stale.
            Library? refreshedLibrary = await resolveLibraryAsync(cancellationToken)
                .ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (refreshedLibrary is null)
            {
                index.Invalidate();
                logger.LogWarning(
                    "Refusing the protected original archive index for library {LibraryId} because the library could not be re-resolved after the preflight index was loaded.",
                    library.Id
                );
                return OriginalArchivePreflightEvaluation<T>.Failure(
                    SessionUnavailableRefusalReason
                );
            }

            string?[] refreshedRoots = LibraryMutationValidation.ConfiguredRoots(refreshedLibrary);
            LibraryRootSet refreshedRequiredRoots = LibraryRootSet.Create(refreshedRoots);
            if (refreshedLibrary.Id != library.Id || !refreshedRequiredRoots.Equals(requiredRoots))
            {
                index.Invalidate();
                if (attempt < MaxLoadAttempts)
                {
                    logger.LogDebug(
                        "Reloading the protected original archive index for library {LibraryId} because the library or its configured roots changed between the index load and evaluation (attempt {Attempt} of {MaxAttempts}).",
                        library.Id,
                        attempt + 1,
                        MaxLoadAttempts
                    );
                    continue;
                }

                break;
            }

            library = refreshedLibrary;
            roots = refreshedRoots;
            requiredRoots = refreshedRequiredRoots;

            T value = await evaluateAsync(index, library, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            bool retry;
            string? postReason;
            await using (
                LibraryArchiveMutationLease readLease = await LibraryArchiveMutationGate
                    .AcquireReadAsync(roots, cancellationToken)
                    .ConfigureAwait(false)
            )
            {
                if (
                    LibraryMutationValidation.TryValidateVersionedSnapshot(
                        index,
                        requiredRoots,
                        out postReason
                    )
                    && !await LibraryRootsChangedAsync(
                            dbContext,
                            library,
                            requiredRoots,
                            cancellationToken
                        )
                        .ConfigureAwait(false)
                )
                {
                    var indexes = new ReadOnlyDictionary<int, OriginalArchiveIndex>(
                        new Dictionary<int, OriginalArchiveIndex> { [library.Id] = index }
                    );
                    return OriginalArchivePreflightEvaluation<T>.Success(value, indexes);
                }

                if (postReason is null)
                {
                    // The library's configured roots no longer match the root set the index was
                    // loaded and validated for; invalidating and retrying re-resolves the library
                    // from its current roots. A root edit need not publish a mutation version.
                    postReason = LibraryMutationStamp.StaleLibraryMutationReason;
                }

                index.Invalidate();
                retry = IsStaleMutationReason(postReason);
            }

            if (retry)
            {
                if (attempt < MaxLoadAttempts)
                {
                    logger.LogDebug(
                        "Reloading the protected original archive index for library {LibraryId} because a library-wide mutation completed while the preflight was evaluated (attempt {Attempt} of {MaxAttempts}).",
                        library.Id,
                        attempt + 1,
                        MaxLoadAttempts
                    );
                    continue;
                }

                break;
            }

            string finalReason = CanonicalRefusalReason(postReason);
            logger.LogWarning(
                "Refusing the protected original archive index for library {LibraryId} because it could not be validated as current for the library-wide mutation preflight: {Reason}.",
                library.Id,
                finalReason
            );
            return OriginalArchivePreflightEvaluation<T>.FailureForLibrary(library.Id, finalReason);
        }

        return await EvaluateUnderReadLeaseAsync(
                dbContext,
                resolveLibraryAsync,
                logger,
                evaluateAsync,
                cancellationToken,
                indexCache
            )
            .ConfigureAwait(false);
    }

    /// <summary>
    ///     Multi-library form of <see cref="EvaluateAsync{T}" />: resolves every current library,
    ///     loads and pre-validates each library's index outside any gate, resolves every library a
    ///     second time so tracked rows cover the loaded index/stamp state, evaluates against the
    ///     indexes keyed by library id outside any gate, then acquires one shared read lease over
    ///     the union of every configured root to revalidate every index. Any stale-mutation failure
    ///     or post-load re-resolution mismatch triggers a bounded retry with every loaded index
    ///     invalidated; all other failures return the canonical validation reason together with the
    ///     per-library failure reasons.
    /// </summary>
    /// <param name="resolveLibrariesAsync">
    ///     Reloads the current libraries (and the manga/chapter rows the caller tracks) from the
    ///     database. It is invoked twice per attempt and must be idempotent and read-only: once
    ///     before the index loads and once after all indexes load and are pre-validated before
    ///     evaluation. A null or empty result on the first call fails closed as unavailable; a null
    ///     or empty second result is treated as a library-set mismatch like a changed distinct
    ///     library id set or changed configured-root set per library, so it invalidates every
    ///     index, retries bounded, and fails closed with the canonical stale reason (populating the
    ///     per-library failure reasons for the previously resolved library ids on exhaustion).
    /// </param>
    internal static async Task<OriginalArchivePreflightEvaluation<T>> EvaluateManyAsync<T>(
        ApplicationDbContext dbContext,
        Func<CancellationToken, Task<IReadOnlyCollection<Library>>> resolveLibrariesAsync,
        ILogger logger,
        Func<
            IReadOnlyDictionary<int, OriginalArchiveIndex>,
            CancellationToken,
            Task<T>
        > evaluateAsync,
        CancellationToken cancellationToken,
        IOriginalArchiveIndexCache? indexCache = null
    )
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        ArgumentNullException.ThrowIfNull(resolveLibrariesAsync);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(evaluateAsync);

        for (int attempt = 1; attempt <= MaxLoadAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            IReadOnlyCollection<Library>? libraries = await resolveLibrariesAsync(cancellationToken)
                .ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (libraries is null || libraries.Count == 0)
            {
                return OriginalArchivePreflightEvaluation<T>.Failure(
                    SessionUnavailableRefusalReason
                );
            }

            var distinctLibraries = new List<Library>(libraries.Count);
            var seenLibraryIds = new HashSet<int>();
            foreach (Library? library in libraries)
            {
                if (library is null)
                {
                    return OriginalArchivePreflightEvaluation<T>.Failure(
                        SessionUnavailableRefusalReason
                    );
                }

                if (seenLibraryIds.Add(library.Id))
                {
                    distinctLibraries.Add(library);
                }
            }

            if (distinctLibraries.Count == 0)
            {
                return OriginalArchivePreflightEvaluation<T>.Failure(
                    SessionUnavailableRefusalReason
                );
            }

            string?[] allConfiguredRoots = distinctLibraries
                .SelectMany(LibraryMutationValidation.ConfiguredRoots)
                .ToArray();
            var indexes = new Dictionary<int, OriginalArchiveIndex>(distinctLibraries.Count);
            var requiredRootsByLibrary = new Dictionary<int, LibraryRootSet>(
                distinctLibraries.Count
            );
            string? firstFailureReason = null;
            bool staleFailure = false;
            var validationFailures = new Dictionary<int, string>();

            foreach (Library library in distinctLibraries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string?[] roots = LibraryMutationValidation.ConfiguredRoots(library);
                requiredRootsByLibrary[library.Id] = LibraryRootSet.Create(roots);
                OriginalArchiveIndex index = indexCache is not null
                    ? await indexCache
                        .GetOrLoadAsync(dbContext, library, cancellationToken)
                        .ConfigureAwait(false)
                    : await OriginalArchiveIndex
                        .LoadForLibraryAsync(dbContext, library, cancellationToken)
                        .ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                indexes[library.Id] = index;

                if (
                    !LibraryMutationValidation.TryValidateVersionedSnapshot(
                        index,
                        requiredRootsByLibrary[library.Id],
                        out string? reason
                    )
                )
                {
                    index.Invalidate();
                    string failureReason = CanonicalRefusalReason(reason);
                    validationFailures[library.Id] = failureReason;
                    firstFailureReason ??= failureReason;
                    if (IsStaleMutationReason(reason))
                    {
                        staleFailure = true;
                    }
                }
            }

            if (firstFailureReason is not null)
            {
                InvalidateAll(indexes);
                if (staleFailure)
                {
                    if (attempt < MaxLoadAttempts)
                    {
                        logger.LogDebug(
                            "Reloading the protected original archive indexes for {LibraryCount} libraries because a library-wide mutation completed while the preflight indexes were loading (attempt {Attempt} of {MaxAttempts}).",
                            distinctLibraries.Count,
                            attempt + 1,
                            MaxLoadAttempts
                        );
                        continue;
                    }

                    break;
                }

                logger.LogWarning(
                    "Refusing the protected original archive indexes for {LibraryCount} libraries because they could not be validated as current for the library-wide mutation preflight: {Reason}.",
                    distinctLibraries.Count,
                    firstFailureReason
                );
                return OriginalArchivePreflightEvaluation<T>.Failure(
                    firstFailureReason,
                    validationFailures
                );
            }

            // Resolve every library again after all indexes were loaded and pre-validated, so the
            // caller's tracked manga/chapter/library rows cover the exact state the loaded
            // index/stamp observes. A changed library set or configured root set means at least one
            // loaded index no longer matches the current rows and is retried bounded, failing closed
            // as stale.
            IReadOnlyCollection<Library>? refreshedLibraries = await resolveLibrariesAsync(
                    cancellationToken
                )
                .ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            List<Library>? refreshedDistinctLibraries = BuildDistinctLibraries(refreshedLibraries);
            bool refreshMatches =
                refreshedDistinctLibraries is not null
                && refreshedDistinctLibraries.Count == distinctLibraries.Count;
            if (refreshMatches)
            {
                foreach (Library refreshedLibrary in refreshedDistinctLibraries!)
                {
                    if (
                        !requiredRootsByLibrary.TryGetValue(
                            refreshedLibrary.Id,
                            out LibraryRootSet? requiredRootsForLibrary
                        )
                        || !LibraryRootSet
                            .Create(LibraryMutationValidation.ConfiguredRoots(refreshedLibrary))
                            .Equals(requiredRootsForLibrary)
                    )
                    {
                        refreshMatches = false;
                        break;
                    }
                }
            }

            if (!refreshMatches)
            {
                InvalidateAll(indexes);
                if (attempt < MaxLoadAttempts)
                {
                    logger.LogDebug(
                        "Reloading the protected original archive indexes for {LibraryCount} libraries because the resolved libraries or their configured roots changed between the index loads and evaluation (attempt {Attempt} of {MaxAttempts}).",
                        distinctLibraries.Count,
                        attempt + 1,
                        MaxLoadAttempts
                    );
                    continue;
                }

                break;
            }

            distinctLibraries = refreshedDistinctLibraries!;
            allConfiguredRoots = distinctLibraries
                .SelectMany(LibraryMutationValidation.ConfiguredRoots)
                .ToArray();

            var readOnlyIndexes = new ReadOnlyDictionary<int, OriginalArchiveIndex>(indexes);
            T value = await evaluateAsync(readOnlyIndexes, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            bool retry;
            string? postFailureReason = null;
            bool postStaleFailure = false;
            var postValidationFailures = new Dictionary<int, string>();
            await using (
                LibraryArchiveMutationLease readLease = await LibraryArchiveMutationGate
                    .AcquireReadAsync(allConfiguredRoots, cancellationToken)
                    .ConfigureAwait(false)
            )
            {
                foreach (Library library in distinctLibraries)
                {
                    OriginalArchiveIndex index = indexes[library.Id];
                    string? reason = null;
                    if (
                        !LibraryMutationValidation.TryValidateVersionedSnapshot(
                            index,
                            requiredRootsByLibrary[library.Id],
                            out reason
                        )
                        || await LibraryRootsChangedAsync(
                                dbContext,
                                library,
                                requiredRootsByLibrary[library.Id],
                                cancellationToken
                            )
                            .ConfigureAwait(false)
                    )
                    {
                        if (reason is null)
                        {
                            // The library's configured roots no longer match the root set the index
                            // was loaded and validated for; invalidating and retrying re-resolves
                            // the library from its current roots.
                            reason = LibraryMutationStamp.StaleLibraryMutationReason;
                        }

                        index.Invalidate();
                        string postReason = CanonicalRefusalReason(reason);
                        postValidationFailures[library.Id] = postReason;
                        postFailureReason ??= postReason;
                        if (IsStaleMutationReason(reason))
                        {
                            postStaleFailure = true;
                        }
                    }
                }

                if (postFailureReason is null)
                {
                    return OriginalArchivePreflightEvaluation<T>.Success(value, readOnlyIndexes);
                }
            }

            InvalidateAll(indexes);
            retry = postStaleFailure;
            if (retry)
            {
                if (attempt < MaxLoadAttempts)
                {
                    logger.LogDebug(
                        "Reloading the protected original archive indexes for {LibraryCount} libraries because a library-wide mutation completed while the preflight was evaluated (attempt {Attempt} of {MaxAttempts}).",
                        distinctLibraries.Count,
                        attempt + 1,
                        MaxLoadAttempts
                    );
                    continue;
                }

                break;
            }

            string finalReason = CanonicalRefusalReason(postFailureReason);
            logger.LogWarning(
                "Refusing the protected original archive indexes for {LibraryCount} libraries because they could not be validated as current for the library-wide mutation preflight: {Reason}.",
                distinctLibraries.Count,
                finalReason
            );
            return OriginalArchivePreflightEvaluation<T>.Failure(
                finalReason,
                postValidationFailures
            );
        }

        return await EvaluateManyUnderReadLeaseAsync(
                dbContext,
                resolveLibrariesAsync,
                logger,
                evaluateAsync,
                cancellationToken,
                indexCache
            )
            .ConfigureAwait(false);
    }

    /// <summary>
    ///     Contention fallback for <see cref="EvaluateAsync{T}" />: acquires a shared read lease
    ///     over the library's configured roots so no gated writer can advance the mutation stamp
    ///     while the library row is re-resolved, the index is loaded, and the caller's evaluation
    ///     runs. Retries up to <see cref="MaxLeasedAttempts" /> only if the library id or its
    ///     configured roots change without a gated mutation; an ungated stamp advance still fails
    ///     closed immediately with the canonical stale reason.
    /// </summary>
    private static async Task<OriginalArchivePreflightEvaluation<T>> EvaluateUnderReadLeaseAsync<T>(
        ApplicationDbContext dbContext,
        Func<CancellationToken, Task<Library?>> resolveLibraryAsync,
        ILogger logger,
        Func<OriginalArchiveIndex, Library, CancellationToken, Task<T>> evaluateAsync,
        CancellationToken cancellationToken,
        IOriginalArchiveIndexCache? indexCache = null
    )
    {
        for (int leasedAttempt = 1; leasedAttempt <= MaxLeasedAttempts; leasedAttempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Library? candidateLibrary = await resolveLibraryAsync(cancellationToken)
                .ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (candidateLibrary is null)
            {
                return OriginalArchivePreflightEvaluation<T>.Failure(
                    SessionUnavailableRefusalReason
                );
            }

            string?[] candidateRoots = LibraryMutationValidation.ConfiguredRoots(candidateLibrary);
            LibraryRootSet candidateRootSet = LibraryRootSet.Create(candidateRoots);
            logger.LogDebug(
                "Optimistic original archive preflight for library {LibraryId} saw repeated concurrent library-wide mutations; evaluating under a shared read lease (attempt {Attempt} of {MaxAttempts}).",
                candidateLibrary.Id,
                leasedAttempt,
                MaxLeasedAttempts
            );

            await using LibraryArchiveMutationLease readLease = await LibraryArchiveMutationGate
                .AcquireReadAsync(candidateRoots, cancellationToken)
                .ConfigureAwait(false);
            Library? leasedLibrary = await resolveLibraryAsync(cancellationToken)
                .ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (leasedLibrary is null)
            {
                return OriginalArchivePreflightEvaluation<T>.Failure(
                    SessionUnavailableRefusalReason
                );
            }

            string?[] leasedRoots = LibraryMutationValidation.ConfiguredRoots(leasedLibrary);
            LibraryRootSet leasedRootSet = LibraryRootSet.Create(leasedRoots);
            if (leasedLibrary.Id != candidateLibrary.Id || !leasedRootSet.Equals(candidateRootSet))
            {
                if (leasedAttempt < MaxLeasedAttempts)
                {
                    continue;
                }

                string staleReason = CanonicalRefusalReason(
                    LibraryMutationStamp.StaleLibraryMutationReason
                );
                logger.LogWarning(
                    "Refusing the protected original archive index for library {LibraryId} because it could not be validated as current for the library-wide mutation preflight: {Reason}.",
                    leasedLibrary.Id,
                    staleReason
                );
                return OriginalArchivePreflightEvaluation<T>.FailureForLibrary(
                    leasedLibrary.Id,
                    staleReason
                );
            }

            OriginalArchiveIndex index = indexCache is not null
                ? await indexCache
                    .GetOrLoadAsync(dbContext, leasedLibrary, cancellationToken)
                    .ConfigureAwait(false)
                : await OriginalArchiveIndex
                    .LoadForLibraryAsync(dbContext, leasedLibrary, cancellationToken)
                    .ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (
                !LibraryMutationValidation.TryValidateVersionedSnapshot(
                    index,
                    leasedRootSet,
                    out string? preReason
                )
            )
            {
                index.Invalidate();
                string failureReason = CanonicalRefusalReason(preReason);
                logger.LogWarning(
                    "Refusing the protected original archive index for library {LibraryId} because it could not be validated as current for the library-wide mutation preflight: {Reason}.",
                    leasedLibrary.Id,
                    failureReason
                );
                return OriginalArchivePreflightEvaluation<T>.FailureForLibrary(
                    leasedLibrary.Id,
                    failureReason
                );
            }

            if (
                await LibraryRootsChangedAsync(
                        dbContext,
                        leasedLibrary,
                        leasedRootSet,
                        cancellationToken
                    )
                    .ConfigureAwait(false)
            )
            {
                index.Invalidate();
                if (leasedAttempt < MaxLeasedAttempts)
                {
                    continue;
                }

                string staleReason = CanonicalRefusalReason(
                    LibraryMutationStamp.StaleLibraryMutationReason
                );
                logger.LogWarning(
                    "Refusing the protected original archive index for library {LibraryId} because it could not be validated as current for the library-wide mutation preflight: {Reason}.",
                    leasedLibrary.Id,
                    staleReason
                );
                return OriginalArchivePreflightEvaluation<T>.FailureForLibrary(
                    leasedLibrary.Id,
                    staleReason
                );
            }

            T value = await evaluateAsync(index, leasedLibrary, cancellationToken)
                .ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            if (
                !LibraryMutationValidation.TryValidateVersionedSnapshot(
                    index,
                    leasedRootSet,
                    out string? postReason
                )
            )
            {
                index.Invalidate();
                string failureReason = CanonicalRefusalReason(postReason);
                logger.LogWarning(
                    "Refusing the protected original archive index for library {LibraryId} because it could not be validated as current for the library-wide mutation preflight: {Reason}.",
                    leasedLibrary.Id,
                    failureReason
                );
                return OriginalArchivePreflightEvaluation<T>.FailureForLibrary(
                    leasedLibrary.Id,
                    failureReason
                );
            }

            if (
                await LibraryRootsChangedAsync(
                        dbContext,
                        leasedLibrary,
                        leasedRootSet,
                        cancellationToken
                    )
                    .ConfigureAwait(false)
            )
            {
                index.Invalidate();
                if (leasedAttempt < MaxLeasedAttempts)
                {
                    continue;
                }

                string staleReason = CanonicalRefusalReason(
                    LibraryMutationStamp.StaleLibraryMutationReason
                );
                logger.LogWarning(
                    "Refusing the protected original archive index for library {LibraryId} because it could not be validated as current for the library-wide mutation preflight: {Reason}.",
                    leasedLibrary.Id,
                    staleReason
                );
                return OriginalArchivePreflightEvaluation<T>.FailureForLibrary(
                    leasedLibrary.Id,
                    staleReason
                );
            }

            var indexes = new ReadOnlyDictionary<int, OriginalArchiveIndex>(
                new Dictionary<int, OriginalArchiveIndex> { [leasedLibrary.Id] = index }
            );
            return OriginalArchivePreflightEvaluation<T>.Success(value, indexes);
        }

        return OriginalArchivePreflightEvaluation<T>.Failure(SessionUnavailableRefusalReason);
    }

    /// <summary>
    ///     Multi-library contention fallback for <see cref="EvaluateManyAsync{T}" />: acquires one
    ///     shared read lease over the union of every resolved library's configured roots so no
    ///     gated writer can advance any covered stamp while the libraries are re-resolved, their
    ///     indexes are loaded, and the caller's evaluation runs.
    /// </summary>
    private static async Task<
        OriginalArchivePreflightEvaluation<T>
    > EvaluateManyUnderReadLeaseAsync<T>(
        ApplicationDbContext dbContext,
        Func<CancellationToken, Task<IReadOnlyCollection<Library>>> resolveLibrariesAsync,
        ILogger logger,
        Func<
            IReadOnlyDictionary<int, OriginalArchiveIndex>,
            CancellationToken,
            Task<T>
        > evaluateAsync,
        CancellationToken cancellationToken,
        IOriginalArchiveIndexCache? indexCache = null
    )
    {
        for (int leasedAttempt = 1; leasedAttempt <= MaxLeasedAttempts; leasedAttempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            IReadOnlyCollection<Library>? candidateLibraries = await resolveLibrariesAsync(
                    cancellationToken
                )
                .ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            List<Library>? distinctCandidates = BuildDistinctLibraries(candidateLibraries);
            if (distinctCandidates is null)
            {
                return OriginalArchivePreflightEvaluation<T>.Failure(
                    SessionUnavailableRefusalReason
                );
            }

            var requiredRootsByLibrary = new Dictionary<int, LibraryRootSet>(
                distinctCandidates.Count
            );
            foreach (Library library in distinctCandidates)
            {
                requiredRootsByLibrary[library.Id] = LibraryRootSet.Create(
                    LibraryMutationValidation.ConfiguredRoots(library)
                );
            }

            string?[] allCandidateRoots = distinctCandidates
                .SelectMany(LibraryMutationValidation.ConfiguredRoots)
                .ToArray();
            logger.LogDebug(
                "Optimistic original archive preflight for {LibraryCount} libraries saw repeated concurrent library-wide mutations; evaluating under a shared read lease (attempt {Attempt} of {MaxAttempts}).",
                distinctCandidates.Count,
                leasedAttempt,
                MaxLeasedAttempts
            );

            await using LibraryArchiveMutationLease readLease = await LibraryArchiveMutationGate
                .AcquireReadAsync(allCandidateRoots, cancellationToken)
                .ConfigureAwait(false);
            IReadOnlyCollection<Library>? leasedLibraries = await resolveLibrariesAsync(
                    cancellationToken
                )
                .ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            List<Library>? distinctLeased = BuildDistinctLibraries(leasedLibraries);
            bool refreshMatches =
                distinctLeased is not null && distinctLeased.Count == distinctCandidates.Count;
            if (refreshMatches)
            {
                foreach (Library leasedLibrary in distinctLeased!)
                {
                    if (
                        !requiredRootsByLibrary.TryGetValue(
                            leasedLibrary.Id,
                            out LibraryRootSet? requiredRootsForLibrary
                        )
                        || !LibraryRootSet
                            .Create(LibraryMutationValidation.ConfiguredRoots(leasedLibrary))
                            .Equals(requiredRootsForLibrary)
                    )
                    {
                        refreshMatches = false;
                        break;
                    }
                }
            }

            if (!refreshMatches)
            {
                if (leasedAttempt < MaxLeasedAttempts)
                {
                    continue;
                }

                string staleReason = CanonicalRefusalReason(
                    LibraryMutationStamp.StaleLibraryMutationReason
                );
                var refreshFailures = new Dictionary<int, string>(distinctCandidates.Count);
                foreach (Library library in distinctCandidates)
                {
                    refreshFailures[library.Id] = staleReason;
                }

                logger.LogWarning(
                    "Refusing the protected original archive indexes for {LibraryCount} libraries because they could not be validated as current for the library-wide mutation preflight: {Reason}.",
                    distinctCandidates.Count,
                    staleReason
                );
                return OriginalArchivePreflightEvaluation<T>.Failure(staleReason, refreshFailures);
            }

            var indexes = new Dictionary<int, OriginalArchiveIndex>(distinctLeased!.Count);
            string? firstFailureReason = null;
            var validationFailures = new Dictionary<int, string>();
            foreach (Library library in distinctLeased)
            {
                cancellationToken.ThrowIfCancellationRequested();
                OriginalArchiveIndex index = indexCache is not null
                    ? await indexCache
                        .GetOrLoadAsync(dbContext, library, cancellationToken)
                        .ConfigureAwait(false)
                    : await OriginalArchiveIndex
                        .LoadForLibraryAsync(dbContext, library, cancellationToken)
                        .ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                indexes[library.Id] = index;

                if (
                    !LibraryMutationValidation.TryValidateVersionedSnapshot(
                        index,
                        requiredRootsByLibrary[library.Id],
                        out string? reason
                    )
                )
                {
                    index.Invalidate();
                    string failureReason = CanonicalRefusalReason(reason);
                    validationFailures[library.Id] = failureReason;
                    firstFailureReason ??= failureReason;
                }
            }

            if (firstFailureReason is not null)
            {
                InvalidateAll(indexes);
                logger.LogWarning(
                    "Refusing the protected original archive indexes for {LibraryCount} libraries because they could not be validated as current for the library-wide mutation preflight: {Reason}.",
                    distinctLeased.Count,
                    firstFailureReason
                );
                return OriginalArchivePreflightEvaluation<T>.Failure(
                    firstFailureReason,
                    validationFailures
                );
            }

            bool preRootsChanged = false;
            var preRootFailures = new Dictionary<int, string>();
            foreach (Library library in distinctLeased)
            {
                if (
                    await LibraryRootsChangedAsync(
                            dbContext,
                            library,
                            requiredRootsByLibrary[library.Id],
                            cancellationToken
                        )
                        .ConfigureAwait(false)
                )
                {
                    preRootsChanged = true;
                }
            }

            if (preRootsChanged)
            {
                InvalidateAll(indexes);
                if (leasedAttempt < MaxLeasedAttempts)
                {
                    continue;
                }

                string staleReason = CanonicalRefusalReason(
                    LibraryMutationStamp.StaleLibraryMutationReason
                );
                foreach (Library library in distinctLeased)
                {
                    preRootFailures[library.Id] = staleReason;
                }

                logger.LogWarning(
                    "Refusing the protected original archive indexes for {LibraryCount} libraries because they could not be validated as current for the library-wide mutation preflight: {Reason}.",
                    distinctLeased.Count,
                    staleReason
                );
                return OriginalArchivePreflightEvaluation<T>.Failure(staleReason, preRootFailures);
            }

            var readOnlyIndexes = new ReadOnlyDictionary<int, OriginalArchiveIndex>(indexes);
            T value = await evaluateAsync(readOnlyIndexes, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            string? postFailureReason = null;
            bool versionFailed = false;
            bool rootsChanged = false;
            var postValidationFailures = new Dictionary<int, string>();
            foreach (Library library in distinctLeased)
            {
                OriginalArchiveIndex index = indexes[library.Id];
                if (
                    !LibraryMutationValidation.TryValidateVersionedSnapshot(
                        index,
                        requiredRootsByLibrary[library.Id],
                        out string? reason
                    )
                )
                {
                    index.Invalidate();
                    versionFailed = true;
                    string postReason = CanonicalRefusalReason(reason);
                    postValidationFailures[library.Id] = postReason;
                    postFailureReason ??= postReason;
                }
                else if (
                    await LibraryRootsChangedAsync(
                            dbContext,
                            library,
                            requiredRootsByLibrary[library.Id],
                            cancellationToken
                        )
                        .ConfigureAwait(false)
                )
                {
                    index.Invalidate();
                    rootsChanged = true;
                    string postReason = CanonicalRefusalReason(
                        LibraryMutationStamp.StaleLibraryMutationReason
                    );
                    postValidationFailures[library.Id] = postReason;
                    postFailureReason ??= postReason;
                }
            }

            if (postFailureReason is null)
            {
                return OriginalArchivePreflightEvaluation<T>.Success(value, readOnlyIndexes);
            }

            InvalidateAll(indexes);
            if (!versionFailed && rootsChanged && leasedAttempt < MaxLeasedAttempts)
            {
                continue;
            }

            logger.LogWarning(
                "Refusing the protected original archive indexes for {LibraryCount} libraries because they could not be validated as current for the library-wide mutation preflight: {Reason}.",
                distinctLeased.Count,
                postFailureReason
            );
            return OriginalArchivePreflightEvaluation<T>.Failure(
                postFailureReason,
                postValidationFailures
            );
        }

        return OriginalArchivePreflightEvaluation<T>.Failure(SessionUnavailableRefusalReason);
    }

    /// <summary>
    ///     Reloads <paramref name="chapter" />'s tracked scalar/foreign-key values and resolves the
    ///     current <see cref="Manga" /> and <see cref="Library" /> principals from the refreshed
    ///     foreign keys, assigning both navigations so path/root computation and protection
    ///     evaluation use the current graph instead of stale navigation references. A chapter merge
    ///     (<see cref="Chapter.MangaId" /> changed) or library move
    ///     (<see cref="Manga.LibraryId" /> changed) is therefore observed on the next attempt.
    ///     Also reloads the tracked Manga/Library rows and refreshes their
    ///     <see cref="Manga.OtherTitles" /> collection through the tracked/attached rows
    ///     (detaching stale titles, attaching current ones).
    ///     <para>
    ///         Because reloading overwrites those tracked Chapter/Manga/Library/OtherTitles instances,
    ///         any pending unsaved edits on them are discarded; callers must not hold pending edits
    ///         across a reload.
    ///     </para>
    ///     Read/planning only: never marks a library mutation and never publishes a mutation version,
    ///     and leaves every refreshed tracked row in <see cref="EntityState.Unchanged" />. Repeated
    ///     calls with unchanged database state are idempotent for tracked values and the
    ///     ChangeTracker (all rows <see cref="EntityState.Unchanged" />, no Added/Modified/Deleted
    ///     entries). Returns the current library, or null when the chapter, its manga or its library
    ///     row no longer exists; callers must fail closed on null.
    /// </summary>
    internal static async Task<Library?> ReloadChapterGraphAsync(
        ApplicationDbContext dbContext,
        Chapter chapter,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        ArgumentNullException.ThrowIfNull(chapter);
        cancellationToken.ThrowIfCancellationRequested();

        // Read the current rows without tracking BEFORE touching the caller's tracked instances:
        // once a tracked chapter's foreign key is refreshed its old navigation is momentarily
        // inconsistent with the new FK, and any EF query would run DetectChanges in that window.
        Chapter? freshChapter = await dbContext
            .Chapters.AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == chapter.Id, cancellationToken)
            .ConfigureAwait(false);
        if (freshChapter is null)
        {
            return null;
        }

        Manga? freshManga = await dbContext
            .MangaSeries.AsNoTracking()
            .Include(m => m.Library)
            .Include(m => m.OtherTitles)
            .FirstOrDefaultAsync(m => m.Id == freshChapter.MangaId, cancellationToken)
            .ConfigureAwait(false);
        if (freshManga?.Library is null)
        {
            return null;
        }

        Library? library = await ResolveCurrentLibraryAsync(
                dbContext,
                freshManga.Library,
                cancellationToken
            )
            .ConfigureAwait(false);
        if (library is null)
        {
            return null;
        }

        Manga? manga;
        Manga? trackedManga = dbContext.MangaSeries.Local.FirstOrDefault(candidate =>
            candidate.Id == freshManga.Id
        );
        if (trackedManga is not null)
        {
            await dbContext
                .Entry(trackedManga)
                .ReloadAsync(cancellationToken)
                .ConfigureAwait(false);
            manga = trackedManga;
        }
        else
        {
            manga = await dbContext
                .MangaSeries.Include(m => m.OtherTitles)
                .FirstOrDefaultAsync(m => m.Id == freshManga.Id, cancellationToken)
                .ConfigureAwait(false);
            if (manga is null)
            {
                return null;
            }
        }

        // Assign immediately after the await above: no EF query may run while the refreshed FK and
        // the old navigation disagree.
        manga.Library = library;

        if (dbContext.Entry(chapter).State != EntityState.Detached)
        {
            await dbContext.Entry(chapter).ReloadAsync(cancellationToken).ConfigureAwait(false);
            chapter.Manga = manga;
        }
        else
        {
            chapter.MangaId = freshChapter.MangaId;
            chapter.FileName = freshChapter.FileName;
            chapter.RelativePath = freshChapter.RelativePath;
            chapter.IsUpscaled = freshChapter.IsUpscaled;
            chapter.UpscalerProfileId = freshChapter.UpscalerProfileId;
            chapter.CreatedAt = freshChapter.CreatedAt;
            chapter.ModifiedAt = freshChapter.ModifiedAt;
            chapter.Manga = manga;
        }

        await RefreshOtherTitlesAsync(dbContext, manga, freshManga.OtherTitles, cancellationToken)
            .ConfigureAwait(false);
        return library;
    }

    private static async Task<Library?> ResolveCurrentLibraryAsync(
        ApplicationDbContext dbContext,
        Library freshLibrary,
        CancellationToken cancellationToken
    )
    {
        Library? tracked = dbContext.Libraries.Local.FirstOrDefault(candidate =>
            candidate.Id == freshLibrary.Id
        );
        if (tracked is not null)
        {
            await dbContext.Entry(tracked).ReloadAsync(cancellationToken).ConfigureAwait(false);
            return tracked;
        }

        return await dbContext
            .Libraries.FirstOrDefaultAsync(
                library => library.Id == freshLibrary.Id,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    private static async Task RefreshOtherTitlesAsync(
        ApplicationDbContext dbContext,
        Manga manga,
        IReadOnlyList<MangaAlternativeTitle> freshTitles,
        CancellationToken cancellationToken
    )
    {
        var titlesNavigation = dbContext.Entry(manga).Collection(m => m.OtherTitles);
        if (!titlesNavigation.IsLoaded)
        {
            await titlesNavigation.LoadAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        var desiredTitles = new HashSet<string>(
            freshTitles.Select(title => title.Title),
            StringComparer.Ordinal
        );
        foreach (MangaAlternativeTitle existing in manga.OtherTitles.ToList())
        {
            if (desiredTitles.Contains(existing.Title))
            {
                continue;
            }

            if (dbContext.Entry(existing).State != EntityState.Detached)
            {
                dbContext.Entry(existing).State = EntityState.Detached;
            }

            manga.OtherTitles.Remove(existing);
        }

        foreach (MangaAlternativeTitle freshTitle in freshTitles)
        {
            bool present = manga.OtherTitles.Any(existing =>
                string.Equals(existing.Title, freshTitle.Title, StringComparison.Ordinal)
            );
            if (present)
            {
                continue;
            }

            freshTitle.Manga = manga;
            freshTitle.MangaId = manga.Id;
            dbContext.MangaAlternativeTitles.Attach(freshTitle);
            if (!manga.OtherTitles.Contains(freshTitle))
            {
                manga.OtherTitles.Add(freshTitle);
            }
        }
    }

    /// <summary>
    ///     Reloads a tracked library from the database and reports whether its configured roots
    ///     still equal the root set used to load and validate the index. A library configuration
    ///     edit need not publish a mutation version, so comparing the configured roots closes that
    ///     gap; a changed root set makes the loaded index stale and forces a bounded retry.
    /// </summary>
    private static async Task<bool> LibraryRootsChangedAsync(
        ApplicationDbContext dbContext,
        Library library,
        LibraryRootSet requiredRoots,
        CancellationToken cancellationToken
    )
    {
        // Read the current row through this context rather than reloading the caller's tracked
        // instance: the preflight runs on a dedicated fresh context, where the resolved library
        // objects are detached, and a root edit need not publish a mutation version.
        Library? freshLibrary = await dbContext
            .Libraries.AsNoTracking()
            .FirstOrDefaultAsync(candidate => candidate.Id == library.Id, cancellationToken)
            .ConfigureAwait(false);
        if (freshLibrary is null)
        {
            return true;
        }

        string?[] currentRoots = LibraryMutationValidation.ConfiguredRoots(freshLibrary);
        bool rootsChanged = !LibraryRootSet.Create(currentRoots).Equals(requiredRoots);
        if (dbContext.Entry(library).State != EntityState.Detached)
        {
            // Preserve the tracked-instance refresh contract for callers whose resolve callback
            // returns the same tracked entity (it observes the current roots on the next attempt).
            await dbContext.Entry(library).ReloadAsync(cancellationToken).ConfigureAwait(false);
        }

        return rootsChanged;
    }

    private static List<Library>? BuildDistinctLibraries(IReadOnlyCollection<Library>? libraries)
    {
        if (libraries is null || libraries.Count == 0)
        {
            return null;
        }

        var distinct = new List<Library>(libraries.Count);
        var seenIds = new HashSet<int>();
        foreach (Library? library in libraries)
        {
            if (library is null)
            {
                return null;
            }

            if (seenIds.Add(library.Id))
            {
                distinct.Add(library);
            }
        }

        return distinct.Count == 0 ? null : distinct;
    }

    private static bool IsStaleMutationReason(string? reason) =>
        reason
            is LibraryMutationStamp.StaleLibraryMutationReason
                or OriginalArchiveIndex.StaleIndexReason;

    private static string CanonicalRefusalReason(string? reason) =>
        IsStaleMutationReason(reason)
            ? LibraryMutationStamp.StaleLibraryMutationReason
            : reason ?? SessionUnavailableRefusalReason;

    private static void InvalidateAll(IReadOnlyDictionary<int, OriginalArchiveIndex> indexes)
    {
        foreach (OriginalArchiveIndex index in indexes.Values)
        {
            index.Invalidate();
        }
    }
}
