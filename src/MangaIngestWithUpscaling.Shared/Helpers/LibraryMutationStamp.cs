using System.Collections.ObjectModel;

namespace MangaIngestWithUpscaling.Shared.Helpers;

/// <summary>
///     An immutable snapshot of the per-gate-key mutation generations captured under
///     <see cref="LibraryMutationCoordinator" />, together with the root set they were captured for.
///     Consumers hold a stamp while they load or evaluate an index, then ask the stamp whether the
///     world moved underneath it before mutating.
/// </summary>
public sealed class LibraryMutationStamp
{
    /// <summary>Reason reported when a captured version predates a completed library mutation.</summary>
    public const string StaleLibraryMutationReason =
        "the protected original archive index predates a completed library-wide mutation; reload the index before mutating";

    /// <summary>Reason reported when a snapshot carries no mutation versions at all.</summary>
    public const string UnversionedSnapshotReason =
        "the original archive index is not versioned for the current library mutation state; load it under the library mutation gate with its library roots";

    /// <summary>Reason reported when a snapshot lacks versions for required library roots.</summary>
    public const string UncoveredSnapshotRootReason =
        "the original archive index does not carry mutation versions for the required library root(s)";

    /// <summary>Reason reported when a complete versioned snapshot is required but none was supplied.</summary>
    public const string MissingVersionedSnapshotReason =
        "a complete versioned original archive index is required";

    /// <summary>Reason reported when two snapshots disagree on a shared gate key's version.</summary>
    public const string ConflictReason =
        "the combined original archive indexes carry conflicting mutation versions for a shared gate key";

    private readonly IReadOnlyDictionary<string, long>? _originalPathGenerations;

    /// <summary>The empty, unversioned stamp.</summary>
    public static LibraryMutationStamp Empty { get; } =
        new(
            LibraryRootSet.Empty,
            new ReadOnlyDictionary<string, long>(
                new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase)
            )
        );

    private LibraryMutationStamp(
        LibraryRootSet rootSet,
        IReadOnlyDictionary<string, long> generations,
        IReadOnlyDictionary<string, long>? originalPathGenerations = null
    )
    {
        RootSet = rootSet;
        Generations = generations;
        _originalPathGenerations = originalPathGenerations;
    }

    /// <summary>The root set this stamp was captured for.</summary>
    public LibraryRootSet RootSet { get; }

    /// <summary>
    ///     The captured mutation generation per gate key (ordinal-ignore-case keys). Never mutated
    ///     after construction.
    /// </summary>
    public IReadOnlyDictionary<string, long> Generations { get; }

    /// <summary>
    ///     The captured original-archive-path generation per gate key when captured separately from
    ///     <see cref="Generations" />; otherwise <see cref="Generations" />.
    /// </summary>
    public IReadOnlyDictionary<string, long> OriginalPathGenerations =>
        _originalPathGenerations ?? Generations;

    /// <summary>
    ///     True when this stamp carries an explicit <see cref="OriginalPathGenerations" /> map
    ///     distinct from <see cref="Generations" />.
    /// </summary>
    internal bool HasSeparateOriginalPathGenerations => _originalPathGenerations is not null;

    /// <summary>True when the stamp carries at least one captured generation.</summary>
    public bool IsVersioned => Generations.Count > 0 || (_originalPathGenerations?.Count ?? 0) > 0;

    /// <summary>True when the stamp carries neither generations nor roots.</summary>
    public bool IsEmpty => !IsVersioned && RootSet.IsEmpty;

    /// <summary>
    ///     True when this versioned stamp still reflects the coordinator's current generations for
    ///     every captured gate key.
    /// </summary>
    public bool IsCurrent =>
        Generations.Count > 0
        && LibraryMutationCoordinator.AreGenerationsCurrent(Generations, out _);

    /// <summary>
    ///     True when this versioned stamp still reflects the coordinator's current
    ///     original-archive-path generations for every captured gate key (or current
    ///     <see cref="Generations" /> when constructed without a separate original-path map).
    /// </summary>
    public bool IsOriginalPathsCurrent =>
        IsVersioned && GetOriginalPathsCurrentRefusal(out _) is null;

    /// <summary>
    ///     True when the stamp carries a captured generation for every gate key derived from
    ///     <paramref name="requiredRoots" />. An unversioned or empty stamp never covers anything; a
    ///     versioned stamp trivially covers an empty required root set.
    /// </summary>
    /// <exception cref="ArgumentNullException">
    ///     <paramref name="requiredRoots" /> is null.
    /// </exception>
    public bool Covers(LibraryRootSet requiredRoots)
    {
        ArgumentNullException.ThrowIfNull(requiredRoots);

        if (!IsVersioned || IsEmpty)
        {
            return false;
        }

        if (requiredRoots.IsEmpty)
        {
            return true;
        }

        return LibraryMutationCoordinator.CoversGenerations(
            _originalPathGenerations ?? Generations,
            requiredRoots
        );
    }

    /// <summary>
    ///     The canonical refusal reason for mutating against this stamp, or null when the stamp is
    ///     current. Canonical order: unversioned first, then stale. Never invalidates anything.
    /// </summary>
    /// <param name="versionChanged">
    ///     True when a captured generation differs from the coordinator's current generation.
    /// </param>
    public string? GetCurrentRefusal(out bool versionChanged)
    {
        if (Generations.Count == 0)
        {
            versionChanged = false;
            return UnversionedSnapshotReason;
        }

        // AreGenerationsCurrent reports the same flag through its out parameter and returns its
        // negation, so negating the result is the per-key difference signal itself.
        versionChanged = !LibraryMutationCoordinator.AreGenerationsCurrent(Generations, out _);
        return versionChanged ? StaleLibraryMutationReason : null;
    }

    /// <summary>
    ///     The canonical refusal reason for relying on original archive paths under this stamp, or
    ///     null when no <see cref="LibraryMutationScope.OriginalArchivePaths" /> mutation has
    ///     published since capture. Stamps constructed without separate original-path generations
    ///     fall back to <see cref="GetCurrentRefusal" /> so manual stamps stay fail-closed.
    /// </summary>
    public string? GetOriginalPathsCurrentRefusal(out bool versionChanged)
    {
        if (!IsVersioned)
        {
            versionChanged = false;
            return UnversionedSnapshotReason;
        }

        if (_originalPathGenerations is null)
        {
            return GetCurrentRefusal(out versionChanged);
        }

        if (_originalPathGenerations.Count == 0)
        {
            versionChanged = false;
            return UnversionedSnapshotReason;
        }

        versionChanged = !LibraryMutationCoordinator.AreOriginalPathGenerationsCurrent(
            _originalPathGenerations,
            out _
        );
        return versionChanged ? StaleLibraryMutationReason : null;
    }

    /// <summary>
    ///     True when this stamp may be used to mutate against <paramref name="requiredRoots" />: it
    ///     must be current, and it must cover every required root's gate keys.
    /// </summary>
    /// <param name="reason">The refusal reason, or null when validation succeeds.</param>
    /// <exception cref="ArgumentNullException">
    ///     <paramref name="requiredRoots" /> is null.
    /// </exception>
    public bool TryValidate(LibraryRootSet requiredRoots, out string? reason)
    {
        ArgumentNullException.ThrowIfNull(requiredRoots);

        string? refusal = GetCurrentRefusal(out _);
        if (refusal is not null)
        {
            reason = refusal;
            return false;
        }

        if (!Covers(requiredRoots))
        {
            reason = UncoveredSnapshotRootReason;
            return false;
        }

        reason = null;
        return true;
    }

    /// <summary>
    ///     The refusal reason for <see cref="TryValidate" />, or null when validation succeeds.
    /// </summary>
    /// <exception cref="ArgumentNullException">
    ///     <paramref name="requiredRoots" /> is null.
    /// </exception>
    public string? Validate(LibraryRootSet requiredRoots) =>
        TryValidate(requiredRoots, out string? reason) ? null : reason;

    /// <summary>
    ///     Creates an immutable stamp from <paramref name="generations" /> (copied) for
    ///     <paramref name="rootSet" />. An empty generation map over an empty root set yields
    ///     <see cref="Empty" />.
    /// </summary>
    /// <exception cref="ArgumentNullException">
    ///     <paramref name="rootSet" /> or <paramref name="generations" /> is null.
    /// </exception>
    public static LibraryMutationStamp Create(
        LibraryRootSet rootSet,
        IReadOnlyDictionary<string, long> generations
    )
    {
        ArgumentNullException.ThrowIfNull(rootSet);
        ArgumentNullException.ThrowIfNull(generations);

        if (generations.Count == 0 && rootSet.IsEmpty)
        {
            return Empty;
        }

        return new LibraryMutationStamp(rootSet, CopyMap(generations));
    }

    /// <summary>
    ///     Creates an immutable stamp carrying both full mutation <paramref name="generations" />
    ///     and separate <paramref name="originalPathGenerations" /> (copied).
    /// </summary>
    public static LibraryMutationStamp Create(
        LibraryRootSet rootSet,
        IReadOnlyDictionary<string, long> generations,
        IReadOnlyDictionary<string, long> originalPathGenerations
    )
    {
        ArgumentNullException.ThrowIfNull(rootSet);
        ArgumentNullException.ThrowIfNull(generations);
        ArgumentNullException.ThrowIfNull(originalPathGenerations);

        if (generations.Count == 0 && originalPathGenerations.Count == 0 && rootSet.IsEmpty)
        {
            return Empty;
        }

        if (generations.Count > 0 && originalPathGenerations.Count > 0)
        {
            if (generations.Count != originalPathGenerations.Count)
            {
                throw new ArgumentException(
                    "Full generations and original-path generations must contain the exact same gate keys.",
                    nameof(originalPathGenerations)
                );
            }

            foreach (string key in generations.Keys)
            {
                if (!originalPathGenerations.ContainsKey(key))
                {
                    throw new ArgumentException(
                        $"Original-path generations is missing gate key '{key}'.",
                        nameof(originalPathGenerations)
                    );
                }
            }
        }

        return new LibraryMutationStamp(
            rootSet,
            CopyMap(generations),
            CopyMap(originalPathGenerations)
        );
    }

    internal static LibraryMutationStamp CreateOriginalPathOnly(
        LibraryRootSet rootSet,
        IReadOnlyDictionary<string, long> originalPathGenerations
    )
    {
        ArgumentNullException.ThrowIfNull(rootSet);
        ArgumentNullException.ThrowIfNull(originalPathGenerations);

        if (originalPathGenerations.Count == 0 && rootSet.IsEmpty)
        {
            return Empty;
        }

        return new LibraryMutationStamp(
            rootSet,
            new ReadOnlyDictionary<string, long>(
                new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase)
            ),
            CopyMap(originalPathGenerations)
        );
    }

    /// <summary>
    ///     Merges two stamps into one over <paramref name="combinedRoots" />. When either carries
    ///     separate original-path generations, conflicts are judged against
    ///     <see cref="OriginalPathGenerations" />; if both full <see cref="Generations" /> maps are
    ///     non-empty and agree both maps are preserved, otherwise the merged stamp is
    ///     original-path-only so callers requiring full mutation generations fail closed.
    /// </summary>
    public static bool TryMerge(
        LibraryMutationStamp first,
        LibraryMutationStamp second,
        LibraryRootSet combinedRoots,
        out LibraryMutationStamp? mergedStamp,
        out string? failureReason
    )
    {
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);
        ArgumentNullException.ThrowIfNull(combinedRoots);

        if (first.HasSeparateOriginalPathGenerations || second.HasSeparateOriginalPathGenerations)
        {
            if (
                !TryMergeGenerations(
                    first.OriginalPathGenerations,
                    second.OriginalPathGenerations,
                    out IReadOnlyDictionary<string, long>? mergedOriginal,
                    out failureReason
                )
            )
            {
                mergedStamp = null;
                return false;
            }

            if (
                first.Generations.Count > 0
                && second.Generations.Count > 0
                && TryMergeGenerations(
                    first.Generations,
                    second.Generations,
                    out IReadOnlyDictionary<string, long>? mergedGenerations,
                    out _
                )
            )
            {
                mergedStamp = Create(combinedRoots, mergedGenerations!, mergedOriginal!);
                failureReason = null;
                return true;
            }

            mergedStamp = CreateOriginalPathOnly(combinedRoots, mergedOriginal!);
            failureReason = null;
            return true;
        }

        if (
            !TryMergeGenerations(
                first.Generations,
                second.Generations,
                out IReadOnlyDictionary<string, long>? merged,
                out failureReason
            )
        )
        {
            mergedStamp = null;
            return false;
        }

        mergedStamp = Create(combinedRoots, merged!);
        failureReason = null;
        return true;
    }

    private static ReadOnlyDictionary<string, long> CopyMap(IReadOnlyDictionary<string, long> map)
    {
        var copy = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (KeyValuePair<string, long> pair in map)
        {
            copy[pair.Key] = pair.Value;
        }

        return new ReadOnlyDictionary<string, long>(copy);
    }

    /// <summary>
    ///     Merges two captured generation maps into one immutable dictionary. Fails with
    ///     <see cref="ConflictReason" /> when a gate key shared by both maps carries differing
    ///     versions; identical values for a shared key merge without conflict.
    /// </summary>
    /// <exception cref="ArgumentNullException">
    ///     <paramref name="first" /> or <paramref name="second" /> is null.
    /// </exception>
    public static bool TryMergeGenerations(
        IReadOnlyDictionary<string, long> first,
        IReadOnlyDictionary<string, long> second,
        out IReadOnlyDictionary<string, long>? merged,
        out string? failureReason
    )
    {
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);

        var result = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (KeyValuePair<string, long> pair in first)
        {
            result[pair.Key] = pair.Value;
        }

        foreach (KeyValuePair<string, long> pair in second)
        {
            if (result.TryGetValue(pair.Key, out long existing) && existing != pair.Value)
            {
                merged = null;
                failureReason = ConflictReason;
                return false;
            }

            result[pair.Key] = pair.Value;
        }

        merged = new ReadOnlyDictionary<string, long>(result);
        failureReason = null;
        return true;
    }
}
