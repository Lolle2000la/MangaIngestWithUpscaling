using System.Collections.ObjectModel;

namespace MangaIngestWithUpscaling.Shared.Helpers;

/// <summary>
///     An immutable set of library roots with their derived gate keys resolved once, so repeated
///     gate operations over the same roots never re-probe the file system.
/// </summary>
/// <remarks>
///     <para>
///         Roots are lexically normalised through <see cref="PhysicalPathResolver.TryNormalizeFullPath" />
///         and deduplicated case-insensitively by normalised path, preserving first-seen order. Each
///         distinct valid root contributes its <see cref="PhysicalPathResolver.GetGateKeys" /> result
///         exactly once; null, whitespace and invalid roots (including any root whose resolver call
///         throws <see cref="ArgumentException" />) are skipped. The aggregated gate keys are sorted in
///         case-insensitive ordinal order so concurrent acquisitions over overlapping root sets cannot
///         deadlock.
///     </para>
///     <para>
///         <see cref="TryCreateSubset" /> proves coverage purely from the cached mapping without any
///         file system probes; an unknown valid required root makes the proof fail.
///     </para>
///     <para>
///         Equality compares both the root set and the derived gate-key set for exact set equality
///         (case-insensitively), ignoring the first-seen order of the roots. The hash code is
///         order-independent and consistent with that equality.
///     </para>
/// </remarks>
public sealed class LibraryRootSet : IEquatable<LibraryRootSet>
{
    /// <summary>The empty root set; contains no roots and no gate keys.</summary>
    public static LibraryRootSet Empty { get; } =
        new(
            [],
            [],
            new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase)
        );

    private readonly IReadOnlyList<string> _roots;
    private readonly IReadOnlyList<string> _gateKeys;
    private readonly IReadOnlyDictionary<string, IReadOnlyList<string>> _gateKeysByRoot;
    private readonly HashSet<string> _gateKeySet;

    private LibraryRootSet(
        IReadOnlyList<string> roots,
        IReadOnlyList<string> gateKeys,
        IReadOnlyDictionary<string, IReadOnlyList<string>> gateKeysByRoot
    )
    {
        // Copy and wrap every stored collection so neither the exposed properties nor the cached
        // per-root keys can ever be cast back to a mutable List<string> or string[].
        _roots = AsReadOnlyCopy(roots);
        _gateKeys = AsReadOnlyCopy(gateKeys);
        var wrappedKeysByRoot = new Dictionary<string, IReadOnlyList<string>>(
            StringComparer.OrdinalIgnoreCase
        );
        foreach (KeyValuePair<string, IReadOnlyList<string>> pair in gateKeysByRoot)
        {
            wrappedKeysByRoot[pair.Key] = AsReadOnlyCopy(pair.Value);
        }

        _gateKeysByRoot = wrappedKeysByRoot;
        _gateKeySet = new HashSet<string>(gateKeys, StringComparer.OrdinalIgnoreCase);
    }

    private static IReadOnlyList<string> AsReadOnlyCopy(IReadOnlyList<string> values) =>
        Array.AsReadOnly(values.ToArray());

    /// <summary>The distinct normalised roots this set was built from, in first-seen order.</summary>
    public IReadOnlyList<string> Roots => _roots;

    /// <summary>
    ///     The distinct gate keys derived from every valid root, sorted in case-insensitive ordinal
    ///     order.
    /// </summary>
    public IReadOnlyList<string> GateKeys => _gateKeys;

    /// <summary>True when the set contains no valid roots (and therefore no gate keys).</summary>
    public bool IsEmpty => _roots.Count == 0;

    /// <summary>
    ///     Resolves <paramref name="libraryRoots" /> into a root set, calling
    ///     <see cref="PhysicalPathResolver.GetGateKeys" /> exactly once per distinct valid root.
    /// </summary>
    /// <exception cref="ArgumentNullException">
    ///     <paramref name="libraryRoots" /> is null.
    /// </exception>
    public static LibraryRootSet Create(IEnumerable<string?> libraryRoots)
    {
        ArgumentNullException.ThrowIfNull(libraryRoots);

        // Deduplicate before resolution so the (filesystem-touching) resolver runs once per distinct
        // root rather than once per supplied spelling.
        var distinct = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string? libraryRoot in libraryRoots)
        {
            if (string.IsNullOrWhiteSpace(libraryRoot))
            {
                continue;
            }

            if (
                PhysicalPathResolver.TryNormalizeFullPath(libraryRoot, out string normalized)
                && seen.Add(normalized)
            )
            {
                distinct.Add(normalized);
            }
        }

        var roots = new List<string>(distinct.Count);
        var gateKeysByRoot = new Dictionary<string, IReadOnlyList<string>>(
            StringComparer.OrdinalIgnoreCase
        );
        var allKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string normalized in distinct)
        {
            IReadOnlyList<string> keys;
            try
            {
                keys = PhysicalPathResolver.GetGateKeys(normalized);
            }
            catch (ArgumentException)
            {
                // An invalid root cannot identify a real library, so it never participates.
                continue;
            }

            roots.Add(normalized);
            gateKeysByRoot.Add(normalized, keys);
            foreach (string key in keys)
            {
                allKeys.Add(key);
            }
        }

        string[] sorted = new string[allKeys.Count];
        allKeys.CopyTo(sorted);
        Array.Sort(sorted, StringComparer.OrdinalIgnoreCase);
        return new LibraryRootSet(roots, sorted, gateKeysByRoot);
    }

    /// <summary>
    ///     Unions <paramref name="first" /> and <paramref name="second" /> without probing the file
    ///     system for either, optionally resolving <paramref name="additionalRoots" /> once through
    ///     <see cref="Create" /> and folding the result in. Roots keep first/second/extra order; gate
    ///     keys are the union.
    /// </summary>
    public static LibraryRootSet Union(
        LibraryRootSet first,
        LibraryRootSet second,
        IEnumerable<string?>? additionalRoots = null
    )
    {
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);

        LibraryRootSet extra = additionalRoots is null ? Empty : Create(additionalRoots);

        var roots = new List<string>(first.Roots.Count + second.Roots.Count + extra.Roots.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var gateKeysByRoot = new Dictionary<string, IReadOnlyList<string>>(
            StringComparer.OrdinalIgnoreCase
        );
        var allKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (LibraryRootSet set in new[] { first, second, extra })
        {
            foreach (string root in set.Roots)
            {
                if (seen.Add(root))
                {
                    roots.Add(root);
                    if (set._gateKeysByRoot.ContainsKey(root))
                    {
                        gateKeysByRoot.Add(root, set._gateKeysByRoot[root]);
                    }
                }
            }

            foreach (string key in set.GateKeys)
            {
                allKeys.Add(key);
            }
        }

        string[] sorted = new string[allKeys.Count];
        allKeys.CopyTo(sorted);
        Array.Sort(sorted, StringComparer.OrdinalIgnoreCase);
        return new LibraryRootSet(roots, sorted, gateKeysByRoot);
    }

    /// <summary>True when every gate key of <paramref name="other" /> is contained in this set.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="other" /> is null.</exception>
    public bool Covers(LibraryRootSet other)
    {
        ArgumentNullException.ThrowIfNull(other);

        foreach (string key in other.GateKeys)
        {
            if (!_gateKeySet.Contains(key))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    ///     True when <paramref name="root" /> normalises to one of this set's roots. Performs no
    ///     symlink resolution.
    /// </summary>
    public bool ContainsRoot(string? root)
    {
        if (string.IsNullOrWhiteSpace(root))
        {
            return false;
        }

        if (!PhysicalPathResolver.TryNormalizeFullPath(root, out string normalized))
        {
            return false;
        }

        return _gateKeysByRoot.ContainsKey(normalized);
    }

    /// <summary>
    ///     Mapping-based subset proof: builds a root set covering every valid root in
    ///     <paramref name="requiredRoots" /> from this set's cached gate keys, without probing the file
    ///     system. Null/whitespace/invalid required roots are skipped; if any valid required root is
    ///     unknown to this set (or has no cached keys) the proof fails. A blank-only or invalid-only
    ///     input yields the empty set and true.
    /// </summary>
    /// <exception cref="ArgumentNullException">
    ///     <paramref name="requiredRoots" /> is null.
    /// </exception>
    public bool TryCreateSubset(IEnumerable<string?> requiredRoots, out LibraryRootSet subset)
    {
        ArgumentNullException.ThrowIfNull(requiredRoots);

        var roots = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var gateKeysByRoot = new Dictionary<string, IReadOnlyList<string>>(
            StringComparer.OrdinalIgnoreCase
        );
        var allKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string? requiredRoot in requiredRoots)
        {
            if (string.IsNullOrWhiteSpace(requiredRoot))
            {
                continue;
            }

            if (
                !PhysicalPathResolver.TryNormalizeFullPath(requiredRoot, out string normalized)
                || !seen.Add(normalized)
            )
            {
                continue;
            }

            if (
                !TryGetGateKeysForKnownRoot(normalized, out IReadOnlyList<string> keys)
                || keys.Count == 0
            )
            {
                subset = Empty;
                return false;
            }

            foreach (string key in keys)
            {
                if (!_gateKeySet.Contains(key))
                {
                    subset = Empty;
                    return false;
                }

                allKeys.Add(key);
            }

            roots.Add(normalized);
            gateKeysByRoot.Add(normalized, keys);
        }

        string[] sorted = new string[allKeys.Count];
        allKeys.CopyTo(sorted);
        Array.Sort(sorted, StringComparer.OrdinalIgnoreCase);
        subset = new LibraryRootSet(roots, sorted, gateKeysByRoot);
        return true;
    }

    /// <summary>
    ///     True when <paramref name="root" /> is a root of this set and its cached gate keys are
    ///     returned. Performs no symlink resolution.
    /// </summary>
    internal bool TryGetGateKeysForKnownRoot(string? root, out IReadOnlyList<string> gateKeys)
    {
        gateKeys = [];
        if (string.IsNullOrWhiteSpace(root))
        {
            return false;
        }

        if (!PhysicalPathResolver.TryNormalizeFullPath(root, out string normalized))
        {
            return false;
        }

        if (
            !_gateKeysByRoot.TryGetValue(normalized, out IReadOnlyList<string>? keys)
            || keys is null
        )
        {
            return false;
        }

        gateKeys = keys;
        return true;
    }

    /// <inheritdoc />
    public bool Equals(LibraryRootSet? other)
    {
        if (other is null)
        {
            return false;
        }

        if (ReferenceEquals(this, other))
        {
            return true;
        }

        return SetEquals(Roots, other.Roots) && SetEquals(GateKeys, other.GateKeys);
    }

    private static bool SetEquals(IReadOnlyList<string> left, IReadOnlyList<string> right)
    {
        if (ReferenceEquals(left, right))
        {
            return true;
        }

        if (left.Count != right.Count)
        {
            return false;
        }

        var set = new HashSet<string>(left, StringComparer.OrdinalIgnoreCase);
        foreach (string value in right)
        {
            if (!set.Contains(value))
            {
                return false;
            }
        }

        return true;
    }

    /// <inheritdoc />
    public override bool Equals(object? obj) => Equals(obj as LibraryRootSet);

    /// <inheritdoc />
    public override int GetHashCode()
    {
        // Order-insensitive so equal root sets built in different orders hash identically.
        int rootsHash = 0;
        foreach (string root in Roots)
        {
            rootsHash ^= StringComparer.OrdinalIgnoreCase.GetHashCode(root);
        }

        int gateKeysHash = 0;
        foreach (string key in GateKeys)
        {
            gateKeysHash ^= StringComparer.OrdinalIgnoreCase.GetHashCode(key);
        }

        HashCode hash = new();
        hash.Add(rootsHash);
        hash.Add(gateKeysHash);
        return hash.ToHashCode();
    }
}
