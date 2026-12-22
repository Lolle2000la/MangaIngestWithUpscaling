using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Shared.Helpers;

namespace MangaIngestWithUpscaling.Services.ChapterMerging;

/// <summary>
///     Single root-normalisation and identity rule shared by the merge coordinator, the journaled
///     writer, pending journal recovery and the recovery mutation guard.
/// </summary>
/// <remarks>
///     A configured library or ingest root is normalised to a full path and a filesystem/volume
///     root is always rejected: it can never be a legitimate root and accepting it would make every
///     path on the volume look "inside" a recorded root, letting a journal root widen recovery to the
///     whole volume. Every caller uses the same normalisation and the same
///     <see cref="ArchiveFileSafety.RootsAreSame" /> identity check for deduplication.
/// </remarks>
public static class ChapterMergeRootRules
{
    /// <summary>
    ///     Normalises a configured root and rejects a filesystem/volume root. Returns false for blank,
    ///     invalid or volume-root paths.
    /// </summary>
    public static bool TryNormalizeRoot(string? root, out string normalized)
    {
        normalized = string.Empty;
        if (
            string.IsNullOrWhiteSpace(root)
            || !PhysicalPathResolver.TryNormalizeFullPath(root, out normalized)
        )
        {
            return false;
        }

        if (IsVolumeRoot(normalized))
        {
            normalized = string.Empty;
            return false;
        }

        return true;
    }

    /// <summary>
    ///     True when the (already normalised) <paramref name="normalizedPath" /> names the root of a
    ///     filesystem/volume, including a drive root on Windows. Never throws.
    /// </summary>
    public static bool IsVolumeRoot(string? normalizedPath)
    {
        if (string.IsNullOrWhiteSpace(normalizedPath))
        {
            return false;
        }

        string? volumeRoot;
        try
        {
            volumeRoot = Path.GetPathRoot(normalizedPath);
        }
        catch
        {
            // Fail closed: a path that cannot be classified is not accepted as a legitimate root.
            return true;
        }

        if (string.IsNullOrWhiteSpace(volumeRoot))
        {
            return false;
        }

        // Path.TrimEndingDirectorySeparator keeps a root's separator ("/" or "C:\"), while a
        // normal volume-root path normalised by PhysicalPathResolver is already trimmed the same way.
        return string.Equals(
            Path.TrimEndingDirectorySeparator(volumeRoot),
            Path.TrimEndingDirectorySeparator(normalizedPath),
            OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal
        );
    }

    /// <summary>
    ///     True when any non-blank root in <paramref name="roots" /> is invalid, cannot be
    ///     normalised, or is a filesystem/volume root. Callers refuse the whole operation instead
    ///     of dropping the root silently, so a misconfigured ingest root never reaches a session
    ///     or journal.
    /// </summary>
    public static bool ContainsVolumeRoot(IEnumerable<string?>? roots)
    {
        if (roots is null)
        {
            return false;
        }

        foreach (string? root in roots)
        {
            if (string.IsNullOrWhiteSpace(root))
            {
                continue;
            }

            if (!TryNormalizeRoot(root, out string normalized) || IsVolumeRoot(normalized))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    ///     True when every configured ingest root is proven to be a distinct directory entry from the
    ///     library's not-upscaled and upscaled roots. An ingest root that is the same path as, or
    ///     physically aliases, either library root (or whose identity to it cannot be verified) is
    ///     refused: consuming such a source would make the ingest and library layouts indistinguishable
    ///     and could bind a renamed part to the wrong relative path during rollback.
    /// </summary>
    public static bool TryValidateIngestRootsAgainstLibraryRoots(
        IEnumerable<string?>? ingestRoots,
        string? notUpscaledRoot,
        string? upscaledRoot,
        out string error
    )
    {
        error = string.Empty;
        if (ingestRoots is null)
        {
            return true;
        }

        var libraryRoots = new List<(string Label, string Root)>(2);
        if (!string.IsNullOrWhiteSpace(notUpscaledRoot))
        {
            if (!TryNormalizeRoot(notUpscaledRoot, out string normalizedNotUpscaled))
            {
                error =
                    $"the not-upscaled library root '{notUpscaledRoot}' is invalid or is a filesystem/volume root";
                return false;
            }

            libraryRoots.Add(("not-upscaled library root", normalizedNotUpscaled));
        }

        if (!string.IsNullOrWhiteSpace(upscaledRoot))
        {
            if (!TryNormalizeRoot(upscaledRoot, out string normalizedUpscaled))
            {
                error =
                    $"the upscaled library root '{upscaledRoot}' is invalid or is a filesystem/volume root";
                return false;
            }

            libraryRoots.Add(("upscaled library root", normalizedUpscaled));
        }

        foreach (string? ingestRoot in ingestRoots)
        {
            if (string.IsNullOrWhiteSpace(ingestRoot))
            {
                continue;
            }

            if (!TryNormalizeRoot(ingestRoot, out string normalizedIngestRoot))
            {
                error =
                    $"ingest root '{ingestRoot}' is invalid or is a filesystem/volume root, which is never accepted as a merge source root";
                return false;
            }

            foreach ((string label, string libraryRoot) in libraryRoots)
            {
                PathIdentity identity = ArchiveFileSafety.ClassifyPathIdentity(
                    normalizedIngestRoot,
                    libraryRoot
                );
                switch (identity)
                {
                    case PathIdentity.Same:
                        error =
                            $"ingest root '{ingestRoot}' is the same path as, or physically aliases, the {label} '{libraryRoot}'";
                        return false;
                    case PathIdentity.PossibleAlias:
                        error =
                            $"ingest root '{ingestRoot}' could alias the {label} '{libraryRoot}' (case-only path difference could not be disproved); failing closed as aliased";
                        return false;
                    case PathIdentity.Unknown:
                        error =
                            $"could not verify whether ingest root '{ingestRoot}' aliases the {label} '{libraryRoot}' (invalid, broken/looping symlink or inaccessible path); failing closed as aliased";
                        return false;
                }
            }
        }

        return true;
    }

    /// <summary>
    ///     Normalises and deduplicates configured roots by proven root identity, dropping blank
    ///     values, invalid paths and volume roots.
    /// </summary>
    public static List<string> NormalizeRoots(IEnumerable<string?>? roots)
    {
        var normalizedRoots = new List<string>();
        if (roots is null)
        {
            return normalizedRoots;
        }

        foreach (string? root in roots)
        {
            if (!TryNormalizeRoot(root, out string normalized))
            {
                continue;
            }

            if (
                !normalizedRoots.Any(existing =>
                    ArchiveFileSafety.RootsAreSame(existing, normalized)
                )
            )
            {
                normalizedRoots.Add(normalized);
            }
        }

        return normalizedRoots;
    }
}
