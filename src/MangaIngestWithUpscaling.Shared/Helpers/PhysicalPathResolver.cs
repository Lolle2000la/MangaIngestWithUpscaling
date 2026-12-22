using System.Security;

namespace MangaIngestWithUpscaling.Shared.Helpers;

/// <summary>
///     Normalises paths and resolves symlinks in every existing component, so callers can key
///     in-process coordination on both the lexical spelling and the physical target.
/// </summary>
/// <remarks>
///     The resolver is deliberately conservative: an unreadable component, a broken link or a loop
///     reports failure rather than guessing, and the resolution helpers never throw.
/// </remarks>
public static class PhysicalPathResolver
{
    private const int MaxLinkResolutionSteps = 64;

    // Diagnostics counter: how many times gate-key resolution (symlink probing) has actually run.
    private static long _gateKeyResolutionCount;

    // The current probe scope: an AsyncLocal reference, so the scope flows through awaits and
    // child tasks (every resolution inside it lands on the same counter box) without polluting —
    // or being polluted by — other concurrent flows measuring the process-global counter.
    private static readonly AsyncLocal<GateKeyResolutionProbeScope?> GateKeyResolutionProbe = new();

    /// <summary>
    ///     The number of <see cref="GetGateKeys" /> invocations that reached symlink resolution.
    ///     Tests and diagnostics use it to prove callers resolve each distinct root at most once.
    /// </summary>
    internal static long GateKeyResolutionCount => Interlocked.Read(ref _gateKeyResolutionCount);

    /// <summary>
    ///     Starts a nesting-safe counting scope over <see cref="GetGateKeys" /> resolutions: the
    ///     scope's <see cref="GateKeyResolutionProbeScope.Count" /> receives every resolution
    ///     performed while the scope is current, including resolutions inside awaited
    ///     continuations and child tasks. Disposing the scope restores the previous one. Tests use
    ///     it to pin exact probe counts per operation without racing other tests through the
    ///     process-global counter.
    /// </summary>
    internal static GateKeyResolutionProbeScope BeginGateKeyResolutionProbe() => new();

    /// <summary>
    ///     Lexically normalises <paramref name="path" /> to a full path without a trailing directory
    ///     separator. Returns false for null/whitespace or a path the platform rejects.
    /// </summary>
    public static bool TryNormalizeFullPath(string? path, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        try
        {
            normalized = TrimPath(Path.GetFullPath(path));
            return normalized.Length > 0;
        }
        catch
        {
            normalized = string.Empty;
            return false;
        }
    }

    /// <summary>
    ///     Resolves symlinks in every existing component of <paramref name="path" /> (including
    ///     symlinked parent directories and a symlink as the final file/directory) to a physical path,
    ///     appending any non-existing tail components lexically. Returns false when the path is
    ///     empty/invalid, a component cannot be inspected, or a symlink is broken or loops. Never
    ///     throws.
    /// </summary>
    public static bool TryResolvePhysicalPath(string? path, out string resolved)
    {
        resolved = string.Empty;
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        try
        {
            if (!TryNormalizeFullPath(path, out string current))
            {
                return false;
            }

            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int step = 0; step < MaxLinkResolutionSteps; step++)
            {
                if (!visited.Add(current))
                {
                    // A symlink chain revisited the same path: a loop cannot be resolved safely.
                    return false;
                }

                if (!TryResolveFirstLink(current, out string next, out bool foundLink))
                {
                    return false;
                }

                if (!foundLink)
                {
                    resolved = TrimPath(current);
                    return true;
                }

                if (!TryNormalizeFullPath(next, out string normalizedNext))
                {
                    return false;
                }

                current = normalizedNext;
            }

            return false;
        }
        catch
        {
            resolved = string.Empty;
            return false;
        }
    }

    /// <summary>
    ///     Resolves symlinks in any component of <paramref name="path" /> to a physical path. When the
    ///     path or part of it cannot be resolved, the lexically normalised full path is returned
    ///     instead; this helper never throws.
    /// </summary>
    public static string ResolvePhysicalPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return path;
        }

        string fallback;
        try
        {
            fallback = TryNormalizeFullPath(path, out string normalized) ? normalized : path;
        }
        catch
        {
            return path;
        }

        try
        {
            return TryResolvePhysicalPath(path, out string resolved)
                ? TrimPath(resolved)
                : fallback;
        }
        catch
        {
            return fallback;
        }
    }

    /// <summary>
    ///     Returns the distinct gate keys for <paramref name="path" />: the normalised lexical full
    ///     path, plus the resolved physical path when symlink resolution succeeds and differs.
    /// </summary>
    /// <remarks>
    ///     Keys are compared case-insensitively with
    ///     <see cref="StringComparison.OrdinalIgnoreCase" /> and are never lowercased: on Windows
    ///     and macOS two spellings differing only by case name the same file, so they must share one
    ///     gate, and the same comparison is applied on every platform. On a case-sensitive filesystem
    ///     that can serialise two genuinely distinct chapters whose names differ only by case; the
    ///     over-serialisation is intentional and conservative, and is not a claim that the paths name
    ///     the same directory entry. A resolved physical path that differs from the lexical path only
    ///     by case is the same gate key and is not returned twice.
    /// </remarks>
    /// <exception cref="ArgumentException">The path is null, whitespace or invalid.</exception>
    public static IReadOnlyList<string> GetGateKeys(string path)
    {
        if (!TryNormalizeFullPath(path, out string lexical))
        {
            throw new ArgumentException(
                "A non-empty, valid file system path is required.",
                nameof(path)
            );
        }

        Interlocked.Increment(ref _gateKeyResolutionCount);
        GateKeyResolutionProbe.Value?.Record();

        if (
            !TryResolvePhysicalPath(path, out string resolved)
            || string.Equals(resolved, lexical, StringComparison.OrdinalIgnoreCase)
        )
        {
            return [lexical];
        }

        return [lexical, TrimPath(resolved)];
    }

    /// <summary>
    ///     A probe-counting scope over <see cref="PhysicalPathResolver.GetGateKeys" /> resolutions
    ///     started by <see cref="PhysicalPathResolver.BeginGateKeyResolutionProbe" />. Nesting is
    ///     safe: disposing restores the previously current scope, and repeated disposal is a
    ///     no-op.
    /// </summary>
    internal sealed class GateKeyResolutionProbeScope : IDisposable
    {
        private readonly long[] _count = new long[1];
        private readonly GateKeyResolutionProbeScope? _previous;
        private int _disposed;

        // Internal rather than private: the enclosing resolver creates scopes through
        // BeginGateKeyResolutionProbe, and an outer type cannot reach a nested type's private
        // members.
        internal GateKeyResolutionProbeScope()
        {
            _previous = GateKeyResolutionProbe.Value;
            GateKeyResolutionProbe.Value = this;
        }

        /// <summary>The resolutions recorded in this scope so far (thread-safe).</summary>
        internal long Count => Interlocked.Read(ref _count[0]);

        internal void Record() => Interlocked.Increment(ref _count[0]);

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            GateKeyResolutionProbe.Value = _previous;
        }
    }

    private static bool TryResolveFirstLink(
        string fullPath,
        out string resolved,
        out bool foundLink
    )
    {
        resolved = fullPath;
        foundLink = false;
        string? root = Path.GetPathRoot(fullPath);
        if (string.IsNullOrEmpty(root))
        {
            return false;
        }

        string[] segments = fullPath[root.Length..]
            .Split(
                [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                StringSplitOptions.RemoveEmptyEntries
            );
        string prefix = root;
        for (int i = 0; i < segments.Length; i++)
        {
            string candidate = Path.Combine(prefix, segments[i]);
            if (!TryGetLinkTarget(candidate, out string? linkTarget))
            {
                return false;
            }

            if (linkTarget is null)
            {
                if (
                    i < segments.Length - 1
                    && File.Exists(candidate)
                    && !Directory.Exists(candidate)
                )
                {
                    // A regular file used as a directory cannot be resolved.
                    return false;
                }

                prefix = candidate;
                continue;
            }

            if (string.IsNullOrWhiteSpace(linkTarget))
            {
                return false;
            }

            string targetFull;
            try
            {
                string linkDirectory = Path.GetDirectoryName(candidate) ?? prefix;
                targetFull = Path.GetFullPath(
                    Path.IsPathRooted(linkTarget)
                        ? linkTarget
                        : Path.Combine(linkDirectory, linkTarget)
                );
            }
            catch
            {
                return false;
            }

            if (!File.Exists(targetFull) && !Directory.Exists(targetFull))
            {
                // A broken symlink cannot be resolved reliably.
                return false;
            }

            if (i < segments.Length - 1 && File.Exists(targetFull) && !Directory.Exists(targetFull))
            {
                return false;
            }

            string combined = targetFull;
            for (int remaining = i + 1; remaining < segments.Length; remaining++)
            {
                combined = Path.Combine(combined, segments[remaining]);
            }

            try
            {
                resolved = Path.GetFullPath(combined);
            }
            catch
            {
                return false;
            }

            foundLink = true;
            return true;
        }

        return true;
    }

    /// <summary>
    ///     Reads the target of a symlink at <paramref name="path" /> without following it. Returns
    ///     false when the component cannot be inspected (permissions, IO error or symlink loop);
    ///     missing components are reported as "not a link".
    /// </summary>
    private static bool TryGetLinkTarget(string path, out string? linkTarget)
    {
        linkTarget = null;
        try
        {
            var fileInfo = new FileInfo(path);
            string? target = fileInfo.LinkTarget;
            if (target is not null)
            {
                linkTarget = target;
                return true;
            }
        }
        catch (FileNotFoundException)
        {
            // Missing component: not a link.
        }
        catch (DirectoryNotFoundException)
        {
            // Missing component: not a link.
        }
        catch (Exception ex)
            when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            return false;
        }
        catch
        {
            return false;
        }

        try
        {
            var directoryInfo = new DirectoryInfo(path);
            string? target = directoryInfo.LinkTarget;
            if (target is not null)
            {
                linkTarget = target;
                return true;
            }

            return true;
        }
        catch (FileNotFoundException)
        {
            return true;
        }
        catch (DirectoryNotFoundException)
        {
            return true;
        }
        catch (Exception ex)
            when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            return false;
        }
        catch
        {
            return false;
        }
    }

    private static string TrimPath(string path) =>
        string.IsNullOrEmpty(path) ? path : Path.TrimEndingDirectorySeparator(path);
}
