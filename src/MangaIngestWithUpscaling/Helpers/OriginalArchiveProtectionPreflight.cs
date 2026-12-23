using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Helpers;
using Microsoft.Extensions.Logging;

namespace MangaIngestWithUpscaling.Helpers;

/// <summary>
///     Read-only preflight helper that loads and validates the protected original archive index while
///     holding the library mutation gate. Production library-wide mutations publish their version bump
///     only while holding that gate, so loading and evaluating under the held gate serialises preflight
///     protection against completed mutation batches instead of racing a version bump into the freshly
///     loaded snapshot. A bounded reload still covers out-of-band mutation-version publications that can
///     advance the stamp during the load itself; a snapshot that stays stale after every attempt is
///     returned to <see cref="LibraryMutationSession" /> so validation fails closed with the canonical
///     stale reason. The helper never marks a mutation as starting, so disposing the returned session
///     releases the gate without publishing a new mutation version.
/// </summary>
internal static class OriginalArchiveProtectionPreflight
{
    /// <summary>Maximum number of index loads attempted while the library mutation gate is held.</summary>
    internal const int MaxLoadAttempts = 3;

    /// <summary>
    ///     Refusal reason used when the protected original archive index could not be loaded and
    ///     validated as current under the library mutation gate.
    /// </summary>
    internal const string SessionUnavailableRefusalReason =
        "the protected original archive index could not be loaded and validated as current under the library mutation gate";

    /// <summary>
    ///     Acquires the library mutation gate for <paramref name="library" />'s configured roots and
    ///     validates a complete, current, versioned original archive index under that held gate. The
    ///     caller must keep the returned session alive only across the protection <c>Evaluate</c> calls
    ///     and dispose it before acquiring any chapter gate, staging batch or mutation batch. Returns
    ///     null (with the gate released and no version published) when acquisition or validation fails
    ///     closed.
    /// </summary>
    internal static Task<LibraryMutationSession?> TryAcquireAsync(
        ApplicationDbContext dbContext,
        Library library,
        ILogger logger,
        CancellationToken cancellationToken,
        OriginalArchiveIndex? snapshot = null,
        bool reuseValidatedSnapshot = false
    )
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        ArgumentNullException.ThrowIfNull(library);
        ArgumentNullException.ThrowIfNull(logger);

        string?[] roots = LibraryMutationValidation.ConfiguredRoots(library);
        return LibraryMutationSession.TryAcquireAsync(
            roots,
            snapshot,
            ct => LoadFreshUnderGateAsync(dbContext, library, logger, ct),
            logger,
            cancellationToken,
            reuseValidatedSnapshot
        );
    }

    /// <summary>
    ///     Loads and validates a complete, current, versioned original archive index for
    ///     <paramref name="library" /> while the caller already holds <paramref name="heldBatch" />
    ///     for a root superset (for example the union of every library a planning pass touches).
    ///     A completed mutation version advance observed during an index load is retried a bounded
    ///     number of times under the same held batch; a snapshot that still fails incomplete,
    ///     stale, version or root-coverage validation is invalidated, the failure is logged and null
    ///     is returned. The helper never marks or publishes a mutation version.
    /// </summary>
    internal static async Task<OriginalArchiveIndex?> TryLoadValidatedUnderHeldBatchAsync(
        ApplicationDbContext dbContext,
        Library library,
        LibraryMutationBatch heldBatch,
        ILogger logger,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        ArgumentNullException.ThrowIfNull(library);
        ArgumentNullException.ThrowIfNull(heldBatch);
        ArgumentNullException.ThrowIfNull(logger);

        string?[] roots = LibraryMutationValidation.ConfiguredRoots(library);
        OriginalArchiveIndex index = await LoadFreshUnderGateAsync(
                dbContext,
                library,
                logger,
                cancellationToken
            )
            .ConfigureAwait(false);
        if (
            !LibraryMutationValidation.TryValidateVersionedSnapshot(
                index,
                roots,
                heldBatch,
                out string? reason
            )
        )
        {
            index.Invalidate();
            logger.LogWarning(
                "Refusing the protected original archive index for library {LibraryId} because it could not be validated as current under the held library mutation batch: {Reason}.",
                library.Id,
                reason
            );
            return null;
        }

        return index;
    }

    private static async Task<OriginalArchiveIndex> LoadFreshUnderGateAsync(
        ApplicationDbContext dbContext,
        Library library,
        ILogger logger,
        CancellationToken cancellationToken
    )
    {
        OriginalArchiveIndex? index = null;
        for (int attempt = 1; attempt <= MaxLoadAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            index = await OriginalArchiveIndex
                .LoadForLibraryAsync(dbContext, library, cancellationToken)
                .ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            // Only a completed-mutation version advance is retried. Ordinary incomplete or failed
            // loads fail closed below without reloading, and a versioned stamp that is still current
            // is accepted as-is. GetCurrentRefusal (unlike GetMutationStaleReason) never invalidates
            // the instance, so an index returned after the final attempt still reaches session
            // validation and fails closed there with the canonical stale-mutation reason.
            if (
                !index.IsComplete
                || !index.MutationStamp.IsVersioned
                || !HasVersionChanged(index.MutationStamp)
            )
            {
                return index;
            }

            if (attempt < MaxLoadAttempts)
            {
                index.Invalidate();
                logger.LogWarning(
                    "Reloading the protected original archive index for library {LibraryId} because a library-wide mutation completed while it was loading (attempt {Attempt} of {MaxAttempts}).",
                    library.Id,
                    attempt + 1,
                    MaxLoadAttempts
                );
            }
        }

        return index!;
    }

    private static bool HasVersionChanged(LibraryMutationStamp stamp)
    {
        string? refusal = stamp.GetCurrentRefusal(out bool versionChanged);
        return versionChanged && refusal == LibraryMutationStamp.StaleLibraryMutationReason;
    }
}
