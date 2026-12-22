namespace MangaIngestWithUpscaling.Shared.Helpers;

/// <summary>
///     Explicit, permit-scoped nesting for <see cref="ChapterArchiveWriteGate" />. A boundary that
///     already holds the real gate establishes a permit for a set of covered paths; metadata writers
///     that run inside that boundary and touch only covered paths then skip waiting on gates the
///     boundary already owns instead of deadlocking against it.
/// </summary>
/// <remarks>
///     The permit is stored in an <see cref="AsyncLocal{T}" /> so it follows the asynchronous call
///     graph of the boundary without becoming ambient process state. It covers the same gate keys as
///     <see cref="ChapterArchiveWriteGate" />, matched case-insensitively
///     (<see cref="StringComparer.OrdinalIgnoreCase" />) so a permit established for one spelling also
///     covers case-variant spellings of the same path. It is never used to re-enter a gate by itself:
///     the boundary first acquires the real gate through
///     <see cref="ChapterArchiveWriteGate.AcquireExclusiveAsync" /> and only then creates the scope.
///     Disposing the scope marks the permit inactive before the caller releases the gate, so a writer
///     that observes the permit after the boundary has unwound cannot bypass the gate.
/// </remarks>
public sealed class ArchiveMutationPermit
{
    private static readonly AsyncLocal<ArchiveMutationPermit?> CurrentSlot = new();

    private readonly HashSet<string> _coveredKeys;
    private int _active = 1;

    private ArchiveMutationPermit(HashSet<string> coveredKeys)
    {
        _coveredKeys = coveredKeys;
    }

    internal static ArchiveMutationPermit? Current => CurrentSlot.Value;

    /// <summary>False once the permit's scope has been disposed.</summary>
    public bool Active => Volatile.Read(ref _active) != 0;

    /// <summary>
    ///     True when the current asynchronous flow has an active <see cref="ArchiveMutationPermit" />
    ///     that covers every gate key of <paramref name="path" />. Callers nested inside a boundary
    ///     use this to skip re-acquiring only the gates the boundary already owns while still
    ///     acquiring gates for paths the permit does not cover.
    /// </summary>
    public static bool IsCoveredByActivePermit(string path) =>
        Current is { Active: true } permit && permit.Covers(path);

    /// <summary>
    ///     True when this permit is still active and every gate key
    ///     (<see cref="PhysicalPathResolver.GetGateKeys" />) for <paramref name="path" /> is covered;
    ///     keys are matched case-insensitively like the gate itself.
    /// </summary>
    public bool Covers(string path)
    {
        if (!Active || string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        if (!PhysicalPathResolver.TryNormalizeFullPath(path, out string lexical))
        {
            return false;
        }

        if (!_coveredKeys.Contains(lexical))
        {
            return false;
        }

        if (PhysicalPathResolver.TryResolvePhysicalPath(path, out string resolved))
        {
            if (!_coveredKeys.Contains(resolved))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    ///     Establishes a permit covering every gate key of <paramref name="coveredPaths" /> for the
    ///     current asynchronous flow and returns a scope that deactivates and pops it on dispose.
    ///     The caller must already hold the real gate for those paths (via
    ///     <see cref="ChapterArchiveWriteGate.AcquireExclusiveAsync" />) and should dispose this scope
    ///     before releasing that gate.
    /// </summary>
    public static IDisposable CreateScope(IReadOnlyCollection<string> coveredPaths)
    {
        ArgumentNullException.ThrowIfNull(coveredPaths);

        var coveredKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string path in coveredPaths)
        {
            foreach (string key in PhysicalPathResolver.GetGateKeys(path))
            {
                coveredKeys.Add(key);
            }
        }

        var permit = new ArchiveMutationPermit(coveredKeys);
        ArchiveMutationPermit? previous = CurrentSlot.Value;
        CurrentSlot.Value = permit;
        return new Scope(permit, previous);
    }

    internal void Deactivate() => Interlocked.Exchange(ref _active, 0);

    private sealed class Scope(ArchiveMutationPermit permit, ArchiveMutationPermit? previous)
        : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            permit.Deactivate();
            CurrentSlot.Value = previous;
        }
    }
}
