using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Shared.Helpers;
using Microsoft.Extensions.Logging;

namespace MangaIngestWithUpscaling.Services.ChapterMerging;

/// <summary>
///     Tracks directories a staging phase creates outside the library gate so a later refusal,
///     cancellation or failure can remove only those empty directories and never pre-existing ones.
/// </summary>
internal static class ChapterMergeStagingDirectories
{
    /// <summary>
    ///     Creates <paramref name="directory" /> (and any missing ancestors) and records each
    ///     directory it actually created that is strictly below an allowed root, in creation order
    ///     (shallowest first). Configured/library roots and their ancestors are never recorded, so
    ///     they can never be removed by cleanup.
    /// </summary>
    public static void CreateDirectoryTracked(
        string directory,
        List<string> createdDirectories,
        IEnumerable<string?>? allowedRoots = null
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentNullException.ThrowIfNull(createdDirectories);
        string fullPath = Path.GetFullPath(directory);
        string[] roots = NormalizeAllowedRoots(allowedRoots);
        bool filterToRoots = allowedRoots is not null;
        var missing = new List<string>();
        string? current = fullPath;
        while (
            !string.IsNullOrEmpty(current) && !ChapterMergeStagingDirectories.EntryExists(current)
        )
        {
            missing.Add(current);
            string? parent = Path.GetDirectoryName(current);
            if (
                string.IsNullOrEmpty(parent)
                || string.Equals(parent, current, StringComparison.Ordinal)
            )
            {
                break;
            }

            current = parent;
        }

        // Create shallowest first so the recorded list mirrors the directories now owned by this
        // staging operation; cleanup walks it in reverse to remove deepest-first.
        for (int i = missing.Count - 1; i >= 0; i--)
        {
            Directory.CreateDirectory(missing[i]);
            if (IsRecordableDirectory(missing[i], roots, filterToRoots))
            {
                createdDirectories.Add(missing[i]);
            }
        }
    }

    /// <summary>
    ///     Best-effort removal of directories created by a staging phase: deepest-first and only
    ///     when empty and link-free, so a published or concurrently populated directory is
    ///     preserved. Invalid, relative, volume-root, symlinked and (when
    ///     <paramref name="allowedRoots" /> is supplied) out-of-root directories are ignored;
    ///     configured/library roots themselves and their ancestors are never removed. A failure is
    ///     logged and never masks the original refusal or failure.
    /// </summary>
    public static void TryRemoveCreatedEmptyDirectories(
        IEnumerable<string>? createdDirectories,
        ILogger? logger = null,
        IEnumerable<string?>? allowedRoots = null
    )
    {
        if (createdDirectories is null)
        {
            return;
        }

        string[] roots = NormalizeAllowedRoots(allowedRoots);
        bool filterToRoots = allowedRoots is not null;
        var candidates = new List<string>();
        var seen = new HashSet<string>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal
        );
        foreach (string? directory in createdDirectories)
        {
            if (
                string.IsNullOrWhiteSpace(directory)
                || !Path.IsPathFullyQualified(directory)
                || !PhysicalPathResolver.TryNormalizeFullPath(directory, out string normalized)
                || ChapterMergeRootRules.IsVolumeRoot(normalized)
            )
            {
                continue;
            }

            if (filterToRoots)
            {
                if (roots.Length == 0)
                {
                    continue;
                }

                if (
                    !roots.Any(root =>
                        ArchiveFileSafety.IsStrictlyUnderDirectoryBothWays(normalized, root)
                    )
                )
                {
                    continue;
                }
            }

            if (seen.Add(normalized))
            {
                candidates.Add(normalized);
            }
        }

        // A child path is always longer than its parent, so longest-first is deepest-first and a
        // parent created together with its child can be removed once its child is gone.
        candidates.Sort(
            (left, right) =>
            {
                int byLength = right.Length.CompareTo(left.Length);
                return byLength != 0 ? byLength : StringComparer.Ordinal.Compare(left, right);
            }
        );
        foreach (string directory in candidates)
        {
            try
            {
                var info = new DirectoryInfo(directory);
                if (info.LinkTarget is not null)
                {
                    continue;
                }

                if (!info.Exists)
                {
                    continue;
                }

                if (Directory.EnumerateFileSystemEntries(directory).Any())
                {
                    continue;
                }

                Directory.Delete(directory, recursive: false);
            }
            catch (Exception ex)
            {
                logger?.LogWarning(
                    ex,
                    "Could not remove staging-created directory {Directory}.",
                    directory
                );
            }
        }
    }

    /// <summary>
    ///     Returns the normalized, deduplicated union of recorded created directories ordered
    ///     shallowest first, so sibling journals can share the directories staging created once.
    /// </summary>
    internal static List<string> MergeTrackedDirectories(IEnumerable<string?>? directories)
    {
        var merged = new List<string>();
        if (directories is null)
        {
            return merged;
        }

        var seen = new HashSet<string>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal
        );
        foreach (string? directory in directories)
        {
            if (string.IsNullOrWhiteSpace(directory))
            {
                continue;
            }

            if (!Path.IsPathFullyQualified(directory))
            {
                continue;
            }

            string normalized = PhysicalPathResolver.TryNormalizeFullPath(
                directory,
                out string fullPath
            )
                ? fullPath
                : directory;
            if (seen.Add(normalized))
            {
                merged.Add(normalized);
            }
        }

        merged.Sort(
            (left, right) =>
            {
                int byLength = left.Length.CompareTo(right.Length);
                return byLength != 0 ? byLength : StringComparer.Ordinal.Compare(left, right);
            }
        );
        return merged;
    }

    private static string[] NormalizeAllowedRoots(IEnumerable<string?>? allowedRoots)
    {
        if (allowedRoots is null)
        {
            return [];
        }

        var roots = new List<string>();
        foreach (string? root in allowedRoots)
        {
            if (
                ChapterMergeRootRules.TryNormalizeRoot(root, out string normalized)
                && !roots.Any(existing => ArchiveFileSafety.RootsAreSame(existing, normalized))
            )
            {
                roots.Add(normalized);
            }
        }

        return roots.ToArray();
    }

    private static bool IsRecordableDirectory(
        string path,
        string[] allowedRoots,
        bool filterToRoots
    )
    {
        if (ChapterMergeRootRules.IsVolumeRoot(path))
        {
            return false;
        }

        if (!filterToRoots)
        {
            return true;
        }

        return allowedRoots.Length > 0
            && allowedRoots.Any(root =>
                ArchiveFileSafety.IsStrictlyUnderDirectoryBothWays(path, root)
            );
    }

    private static bool EntryExists(string path)
    {
        try
        {
            return File.Exists(path)
                || Directory.Exists(path)
                || new FileInfo(path).LinkTarget is not null;
        }
        catch
        {
            // Fail closed: an entry that cannot be inspected is treated as pre-existing, so
            // cleanup never removes something this staging phase did not create.
            return true;
        }
    }
}
