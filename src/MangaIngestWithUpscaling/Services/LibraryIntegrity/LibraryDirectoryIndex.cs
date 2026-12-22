using MangaIngestWithUpscaling.Shared.Helpers;

namespace MangaIngestWithUpscaling.Services.LibraryIntegrity;

/// <summary>
///     Per-root directory index shared by the scan-wide filename search
///     (<see cref="LibraryScanCache.SearchRootByFileName" />) and the mutation commit epoch
///     (<see cref="LibraryScanCache.LibraryMutationCommitEpoch" />), so one complete recursive
///     enumeration per root backs both views: the same move/delete/create deltas update one map,
///     and failure/invalidation paths mark it dirty so the next access rebuilds it fail-closed
///     instead of serving a partial enumeration. All mutable state is guarded by <see cref="Sync" />.
/// </summary>
internal sealed class LibraryDirectoryIndex
{
    public readonly object Sync = new();

    /// <summary>The root exactly as the first consumer supplied it; enumeration walks this path.</summary>
    public string Root { get; }

    private readonly IntegrityCounters? _counters;
    private RootFilenameData? _data;
    private bool _dirty;
    private long _sequence;

    public LibraryDirectoryIndex(string root, IntegrityCounters? counters)
    {
        Root = root;
        _counters = counters;
    }

    /// <summary>
    ///     Builds (or rebuilds when dirty/forced) the index and returns the candidate snapshot for
    ///     <paramref name="fileName" />. <paramref name="usable" /> is the epoch's disposed/poisoned
    ///     gate: an unusable consumer never builds and receives an incomplete empty snapshot.
    ///     Every physical build counts toward the per-root build counter;
    ///     <paramref name="countAsEpochBuild" /> additionally marks epoch-triggered builds so the
    ///     epoch diagnostic counter only counts builds the epoch itself needed.
    /// </summary>
    public RootFilenameCandidateSnapshot EnsureSnapshot(
        string? fileName,
        bool forceFresh,
        bool countAsEpochBuild,
        bool usable
    )
    {
        lock (Sync)
        {
            if (!usable)
            {
                return new RootFilenameCandidateSnapshot(
                    [],
                    Complete: false,
                    Error: null,
                    _sequence
                );
            }

            if (_data is null || _dirty || forceFresh)
            {
                BuildLocked(countAsEpochBuild);
                _dirty = false;
                _sequence++;
            }

            return _data is null
                ? new RootFilenameCandidateSnapshot([], Complete: false, Error: null, _sequence)
                : _data.CreateSnapshot(fileName, _sequence);
        }
    }

    private void BuildLocked(bool countAsEpochBuild)
    {
        bool provablyEmptyDirectory = false;
        try
        {
            provablyEmptyDirectory =
                Directory.Exists(Root) && !Directory.EnumerateFileSystemEntries(Root).Any();
        }
        catch
        {
            // An unreadable root falls through to the recursive build, which records
            // the incomplete enumeration and fails closed.
        }

        if (provablyEmptyDirectory)
        {
            // Completeness for an empty root needs no recursive enumeration (and no
            // filename-map build): it provably contains no candidate paths.
            _data = new RootFilenameData(
                new Dictionary<string, List<string>>(StringComparer.Ordinal),
                Complete: true,
                Error: null
            );
            return;
        }

        if (countAsEpochBuild)
        {
            _counters?.IncrementEpochFilenameMapBuild();
        }

        _counters?.IncrementFilenameMapBuild(Root);
        _data = BuildRootFilenameData(Root);
    }

    /// <summary>
    ///     Applies a completed move to the built map. An unbuilt index is left untouched (the next
    ///     ensure rebuilds it); an incomplete index is marked dirty so it fails closed.
    /// </summary>
    public void ApplyMove(string? sourcePath, string? targetPath)
    {
        if (
            string.IsNullOrWhiteSpace(sourcePath)
            || string.IsNullOrWhiteSpace(targetPath)
            || PathsNormalizeEqual(sourcePath, targetPath)
        )
        {
            return;
        }

        bool sourceAffected = IsPathUnderRoot(sourcePath, Root);
        bool targetAffected = IsPathUnderRoot(targetPath, Root);
        if (!sourceAffected && !targetAffected)
        {
            return;
        }

        lock (Sync)
        {
            if (_data is null)
            {
                return;
            }

            if (!_data.Complete)
            {
                _dirty = true;
                return;
            }

            if (sourceAffected)
            {
                RemovePath(_data.Map, sourcePath);
            }

            if (targetAffected)
            {
                AddPath(_data.Map, targetPath);
            }
        }
    }

    /// <summary>Applies a completed delete to the built map; see <see cref="ApplyMove" />.</summary>
    public void ApplyDelete(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !IsPathUnderRoot(path, Root))
        {
            return;
        }

        lock (Sync)
        {
            if (_data is null)
            {
                return;
            }

            if (!_data.Complete)
            {
                _dirty = true;
                return;
            }

            RemovePath(_data.Map, path);
        }
    }

    /// <summary>Applies a completed create to the built map; see <see cref="ApplyMove" />.</summary>
    public void ApplyCreate(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !IsPathUnderRoot(path, Root))
        {
            return;
        }

        lock (Sync)
        {
            if (_data is null)
            {
                return;
            }

            if (!_data.Complete)
            {
                _dirty = true;
                return;
            }

            AddPath(_data.Map, path);
        }
    }

    /// <summary>
    ///     Marks the index dirty when it holds built data, so the next ensure rebuilds it and the
    ///     epoch's publish validation refuses to advance while the map cannot reflect current state.
    /// </summary>
    public void Invalidate()
    {
        lock (Sync)
        {
            if (_data is not null)
            {
                _dirty = true;
            }
        }
    }

    /// <summary>
    ///     Drops the built data, clears the dirty state and forces the next ensure to enumerate
    ///     afresh. Only for a transient (cache-less) epoch's private index on its reload/poison:
    ///     a shared cache-backed index must never be Reset there, because that would silently
    ///     clear a dirty state marked by an unguarded write; such indexes are Invalidate()d
    ///     instead.
    /// </summary>
    public void Reset()
    {
        lock (Sync)
        {
            _data = null;
            _dirty = false;
            _sequence++;
        }
    }

    /// <summary>True when the index is clean and its built data (if any) is a complete enumeration.</summary>
    public bool ReflectsCurrentState()
    {
        lock (Sync)
        {
            return !_dirty && (_data is null || _data.Complete);
        }
    }

    internal static bool PathsNormalizeEqual(string left, string right)
    {
        try
        {
            if (
                !PhysicalPathResolver.TryNormalizeFullPath(left, out string fullLeft)
                || !PhysicalPathResolver.TryNormalizeFullPath(right, out string fullRight)
            )
            {
                return false;
            }

            StringComparison comparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            return string.Equals(fullLeft, fullRight, comparison);
        }
        catch
        {
            return false;
        }
    }

    internal static bool IsPathUnderRoot(string path, string root)
    {
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(root))
        {
            return false;
        }

        try
        {
            if (
                !PhysicalPathResolver.TryNormalizeFullPath(path, out string fullPath)
                || !PhysicalPathResolver.TryNormalizeFullPath(root, out string fullRoot)
            )
            {
                return false;
            }

            StringComparison comparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            if (string.Equals(fullPath, fullRoot, comparison))
            {
                return true;
            }

            string prefix = fullRoot.EndsWith(Path.DirectorySeparatorChar)
                ? fullRoot
                : fullRoot + Path.DirectorySeparatorChar;
            return fullPath.Length > prefix.Length && fullPath.StartsWith(prefix, comparison);
        }
        catch
        {
            return false;
        }
    }

    private static void RemovePath(Dictionary<string, List<string>> map, string path)
    {
        string fileName = Path.GetFileName(path);
        if (string.IsNullOrEmpty(fileName) || !map.TryGetValue(fileName, out List<string>? list))
        {
            return;
        }

        list.RemoveAll(existing => PathsNormalizeEqual(existing, path));
        if (list.Count == 0)
        {
            map.Remove(fileName);
        }
    }

    private static void AddPath(Dictionary<string, List<string>> map, string path)
    {
        string fileName = Path.GetFileName(path);
        if (string.IsNullOrEmpty(fileName))
        {
            return;
        }

        if (!map.TryGetValue(fileName, out List<string>? list))
        {
            list = [];
            map.Add(fileName, list);
        }

        if (list.Any(existing => PathsNormalizeEqual(existing, path)))
        {
            return;
        }

        list.Add(path);
    }

    private static RootFilenameData BuildRootFilenameData(string root)
    {
        var map = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        bool complete = false;
        Exception? error = null;
        try
        {
            foreach (
                string entry in Directory.EnumerateFileSystemEntries(
                    root,
                    "*",
                    SearchOption.AllDirectories
                )
            )
            {
                string name = Path.GetFileName(entry);
                if (!map.TryGetValue(name, out List<string>? list))
                {
                    list = [];
                    map.Add(name, list);
                }

                list.Add(entry);
            }

            complete = true;
        }
        catch (Exception ex)
        {
            error = ex;
        }

        return new RootFilenameData(map, complete, error);
    }

    private sealed record RootFilenameData(
        Dictionary<string, List<string>> Map,
        bool Complete,
        Exception? Error
    )
    {
        public RootFilenameCandidateSnapshot CreateSnapshot(string? fileName, long sequence)
        {
            IReadOnlyList<string> paths =
                !string.IsNullOrEmpty(fileName)
                && Map.TryGetValue(fileName, out List<string>? list)
                && list.Count > 0
                    ? list.ToArray()
                    : Array.Empty<string>();
            return new(paths, Complete, Error, sequence);
        }
    }
}
