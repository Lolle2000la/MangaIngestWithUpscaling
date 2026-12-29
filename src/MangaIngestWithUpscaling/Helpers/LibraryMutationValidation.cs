using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Helpers;

namespace MangaIngestWithUpscaling.Helpers;

/// <summary>
/// Shared validation helpers for flows that mutate library archives under the library mutation
/// gate: fail closed on missing, stale, incomplete, unversioned or root-uncovering snapshots.
/// </summary>
internal static class LibraryMutationValidation
{
    public static string?[] ConfiguredRoots(Library library)
    {
        ArgumentNullException.ThrowIfNull(library);
        return new[] { library.NotUpscaledLibraryPath, library.UpscaledLibraryPath }
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .ToArray();
    }

    /// <summary>
    ///     Returns <see cref="LibraryMutationScope.NonOriginalOnly" /> only when
    ///     <paramref name="targetPath" /> is strictly under <paramref name="upscaledRoot" /> and
    ///     not under (or equal to) <paramref name="notUpscaledRoot" />, preventing a nested raw
    ///     root from being misclassified as non-original.
    /// </summary>
    internal static LibraryMutationScope ResolveUpscaledMutationScope(
        string targetPath,
        string? upscaledRoot,
        string? notUpscaledRoot
    ) =>
        !string.IsNullOrWhiteSpace(upscaledRoot)
        && ArchiveFileSafety.IsStrictlyUnderDirectory(targetPath, upscaledRoot)
        && (
            string.IsNullOrWhiteSpace(notUpscaledRoot)
            || (
                PhysicalPathResolver.TryResolvePhysicalPath(notUpscaledRoot, out _)
                && !ArchiveFileSafety.IsSameOrUnderDirectory(targetPath, notUpscaledRoot)
            )
        )
            ? LibraryMutationScope.NonOriginalOnly
            : LibraryMutationScope.OriginalArchivePaths;

    public static string? ValidateVersionedSnapshot(
        OriginalArchiveIndex? index,
        IReadOnlyCollection<string?> requiredRoots
    ) => ValidateVersionedSnapshot(index, (IEnumerable<string?>)requiredRoots);

    /// <summary>
    /// Resolves <paramref name="requiredRoots" /> once, reusing the held batch's resolved root set
    /// as a zero-probe subset proof when every required root is already known to it.
    /// </summary>
    internal static LibraryRootSet ResolveRequiredRoots(
        IEnumerable<string?> requiredRoots,
        LibraryMutationBatch? knownBatch = null
    )
    {
        ArgumentNullException.ThrowIfNull(requiredRoots);
        string?[] roots = requiredRoots.ToArray();
        return
            knownBatch is not null
            && knownBatch.RootSet.TryCreateSubset(roots, out LibraryRootSet subset)
            ? subset
            : LibraryRootSet.Create(roots);
    }

    /// <summary>
    /// The state refusal for <paramref name="snapshot" /> — missing, explicitly stale, incomplete,
    /// unversioned or version-changed — without resolving required roots or probing the file
    /// system. Null when the snapshot's state may authorize a mutation.
    /// </summary>
    private static string? GetSnapshotStateRefusal(OriginalArchiveIndex? snapshot) =>
        snapshot is null
            ? OriginalArchiveIndex.MissingVersionedSnapshotReason
            : snapshot.GetMutationStaleReason();

    /// <summary>
    /// Core fail-closed snapshot validation: a null snapshot, a stale/incomplete/unversioned or
    /// version-changed snapshot, or one whose captured stamp does not cover every gate key of
    /// <paramref name="requiredRoots" /> cannot authorize a mutation. Performs no filesystem
    /// probes beyond what the snapshot's own state checks require.
    /// </summary>
    internal static bool TryValidateVersionedSnapshot(
        OriginalArchiveIndex? snapshot,
        LibraryRootSet requiredRoots,
        out string? reason
    )
    {
        ArgumentNullException.ThrowIfNull(requiredRoots);
        reason = GetSnapshotStateRefusal(snapshot);
        if (reason is not null)
        {
            return false;
        }

        return TryValidateRootCoverage(snapshot!, requiredRoots, out reason);
    }

    /// <summary>
    /// Fail-closed snapshot validation resolving <paramref name="requiredRoots" /> once through
    /// <see cref="LibraryRootSet.Create" />. The snapshot's state is checked first, so a failing
    /// snapshot never enumerates the caller's sequence or touches the file system.
    /// </summary>
    internal static bool TryValidateVersionedSnapshot(
        OriginalArchiveIndex? snapshot,
        IEnumerable<string?> requiredRoots,
        out string? reason
    )
    {
        ArgumentNullException.ThrowIfNull(requiredRoots);
        reason = GetSnapshotStateRefusal(snapshot);
        if (reason is not null)
        {
            return false;
        }

        return TryValidateRootCoverage(snapshot!, LibraryRootSet.Create(requiredRoots), out reason);
    }

    /// <summary>
    /// Fail-closed snapshot validation reusing <paramref name="knownBatch" />'s resolved root set
    /// as a zero-probe subset proof when it covers every required root. The snapshot's state is
    /// checked first, so a failing snapshot never enumerates the caller's sequence or touches the
    /// file system.
    /// </summary>
    internal static bool TryValidateVersionedSnapshot(
        OriginalArchiveIndex? snapshot,
        IEnumerable<string?> requiredRoots,
        LibraryMutationBatch? knownBatch,
        out string? reason
    )
    {
        ArgumentNullException.ThrowIfNull(requiredRoots);
        reason = GetSnapshotStateRefusal(snapshot);
        if (reason is not null)
        {
            return false;
        }

        return TryValidateRootCoverage(
            snapshot!,
            ResolveRequiredRoots(requiredRoots, knownBatch),
            out reason
        );
    }

    /// <summary>
    /// The shared exact-root reuse validation: the snapshot must pass the fail-closed state and
    /// root-coverage checks above and its captured <see cref="LibraryMutationStamp.RootSet" /> must
    /// exactly equal the resolved required root set for <paramref name="requiredRoots" />. A wider
    /// or different-root snapshot covers the required roots but may reflect library configuration
    /// the caller has since changed, so it is not reusable. The snapshot's state is checked before
    /// resolving the roots, so a missing or stale snapshot never enumerates
    /// <paramref name="requiredRoots" /> or touches the file system. On failure
    /// <paramref name="reason" /> carries the underlying state/coverage refusal (including the
    /// stale "predates" reason) or <see cref="ExactRootSetMismatchReason" />.
    /// </summary>
    internal static bool TryValidateVersionedSnapshotForExactRootReuse(
        OriginalArchiveIndex? snapshot,
        IEnumerable<string?> requiredRoots,
        LibraryMutationBatch? knownBatch,
        out string? reason
    )
    {
        ArgumentNullException.ThrowIfNull(requiredRoots);
        reason = GetSnapshotStateRefusal(snapshot);
        if (reason is not null)
        {
            return false;
        }

        LibraryRootSet resolvedRoots = ResolveRequiredRoots(requiredRoots, knownBatch);
        if (!TryValidateRootCoverage(snapshot!, resolvedRoots, out reason))
        {
            return false;
        }

        if (!snapshot!.MutationStamp.RootSet.Equals(resolvedRoots))
        {
            reason = ExactRootSetMismatchReason;
            return false;
        }

        reason = null;
        return true;
    }

    internal const string ExactRootSetMismatchReason =
        "the original archive index snapshot was captured for a different library root set than the required root set";

    /// <summary>
    /// The coverage half of snapshot validation: the captured stamp must carry a mutation version
    /// for every gate key of <paramref name="requiredRoots" />.
    /// <paramref name="snapshot" /> must have passed <see cref="GetSnapshotStateRefusal" />
    /// first; a null snapshot is therefore unreachable here.
    /// </summary>
    private static bool TryValidateRootCoverage(
        OriginalArchiveIndex snapshot,
        LibraryRootSet requiredRoots,
        out string? reason
    )
    {
        if (!snapshot.MutationStamp.Covers(requiredRoots))
        {
            reason = OriginalArchiveIndex.UncoveredSnapshotRootReason;
            return false;
        }

        reason = null;
        return true;
    }

    /// <summary>
    /// The refusal reason for <see cref="TryValidateVersionedSnapshot(OriginalArchiveIndex?, LibraryRootSet, out string?)" />,
    /// or null when validation succeeds.
    /// </summary>
    internal static string? ValidateVersionedSnapshot(
        OriginalArchiveIndex? snapshot,
        LibraryRootSet requiredRoots
    ) => TryValidateVersionedSnapshot(snapshot, requiredRoots, out string? reason) ? null : reason;

    /// <summary>
    /// The refusal reason for the enumerable-root form of
    /// <see cref="TryValidateVersionedSnapshot(OriginalArchiveIndex?, IEnumerable{string?}, out string?)" />,
    /// or null when validation succeeds.
    /// </summary>
    internal static string? ValidateVersionedSnapshot(
        OriginalArchiveIndex? snapshot,
        IEnumerable<string?> requiredRoots
    ) => TryValidateVersionedSnapshot(snapshot, requiredRoots, out string? reason) ? null : reason;

    /// <summary>
    /// The refusal reason for the batch-reusing form of
    /// <see cref="TryValidateVersionedSnapshot(OriginalArchiveIndex?, IEnumerable{string?}, LibraryMutationBatch?, out string?)" />,
    /// or null when validation succeeds.
    /// </summary>
    internal static string? ValidateVersionedSnapshot(
        OriginalArchiveIndex? snapshot,
        IEnumerable<string?> requiredRoots,
        LibraryMutationBatch? knownBatch
    ) =>
        TryValidateVersionedSnapshot(snapshot, requiredRoots, knownBatch, out string? reason)
            ? null
            : reason;
}
