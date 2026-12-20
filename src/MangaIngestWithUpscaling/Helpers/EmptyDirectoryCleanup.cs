using MangaIngestWithUpscaling.Shared.Helpers;
using Microsoft.Extensions.Logging;

namespace MangaIngestWithUpscaling.Helpers;

/// <summary>
///     Safe cleanup of empty directories inside a library tree. A configured library root (and any
///     alias or ancestor of one) is never deleted, and a protected root, alias or ancestor
///     encountered beneath the start directory is neither traversed nor deleted. Safety artifacts
///     are never treated as throwaway content, and the owning mutation batch is marked only after a
///     directory was actually removed so a no-op or failed cleanup publishes no mutation version.
/// </summary>
public static class EmptyDirectoryCleanup
{
    private enum ProtectedRelation
    {
        Allowed,
        SameAsProtectedRoot,
        AliasOfProtectedRoot,
        AncestorOfProtectedRoot,
        Unverifiable,
    }

    private static readonly AsyncLocal<Action<string>?> BeforeDirectoryDeleteState = new();

    /// <summary>
    ///     Test-only hook invoked immediately before a validated empty directory is deleted from disk.
    ///     Backed by <see cref="AsyncLocal{T}" /> so it flows through awaits into the cleanup work and
    ///     remains isolated between concurrently running tests; null in production so the hook has no
    ///     behavioural effect.
    /// </summary>
    internal static Action<string>? BeforeDirectoryDeleteForTest
    {
        get => BeforeDirectoryDeleteState.Value;
        set => BeforeDirectoryDeleteState.Value = value;
    }

    /// <summary>
    ///     Returns true when <paramref name="path" /> is an existing, link-free, empty directory that
    ///     is safe to delete against <paramref name="protectedLibraryRoots" />. Performs no deletion.
    /// </summary>
    public static bool IsDeletableEmptyDirectory(
        string? path,
        IEnumerable<string?>? protectedLibraryRoots = null
    )
    {
        string?[] roots = MaterializeRoots(protectedLibraryRoots);
        return CanDeleteEmptyDirectory(path, roots, out _);
    }

    /// <summary>
    ///     Returns true when recursively cleaning <paramref name="startLocation" /> would delete at
    ///     least one subdirectory. Uses the same protection, link and emptiness rules as
    ///     <see cref="DeleteEmptySubdirectories" />; <paramref name="startLocation" /> itself is
    ///     never considered for deletion and protected roots beneath it are skipped with their
    ///     subtrees.
    /// </summary>
    public static bool HasEmptySubdirectoryToDelete(
        string? startLocation,
        IEnumerable<string?>? protectedLibraryRoots = null
    )
    {
        if (string.IsNullOrWhiteSpace(startLocation))
        {
            return false;
        }

        string?[] roots = MaterializeRoots(protectedLibraryRoots);
        ProtectedRelation relation = Classify(startLocation, roots);
        if (relation is ProtectedRelation.AliasOfProtectedRoot or ProtectedRelation.Unverifiable)
        {
            return false;
        }

        if (!Directory.Exists(startLocation) || IsLinkOrReparsePoint(startLocation))
        {
            return false;
        }

        return HasEmptyChild(startLocation, roots);
    }

    /// <summary>
    ///     Deletes <paramref name="path" /> only when it is an existing empty directory, contains no
    ///     safety artifact, and is not equal to, an alias of, or an ancestor of any protected library
    ///     root. Returns whether the directory was actually deleted; invokes
    ///     <paramref name="markMutation" /> once only after a successful deletion.
    /// </summary>
    public static bool DeleteIfEmpty(
        string? path,
        ILogger logger,
        IEnumerable<string?>? protectedLibraryRoots = null,
        Action? markMutation = null
    )
    {
        string?[] roots = MaterializeRoots(protectedLibraryRoots);
        if (!CanDeleteEmptyDirectory(path, roots, out string? refusal))
        {
            if (!string.IsNullOrWhiteSpace(path) && refusal is not null)
            {
                logger.LogDebug(
                    "Preserved directory {Path} during empty-directory cleanup: {Reason}.",
                    path,
                    refusal
                );
            }

            return false;
        }

        if (!TryDeleteEmptyDirectoryCore(path!, logger))
        {
            return false;
        }

        markMutation?.Invoke();
        return true;
    }

    /// <summary>
    ///     Recursively deletes empty subdirectories beneath <paramref name="startLocation" />. The
    ///     starting directory itself is never deleted, though its children are traversed when it is
    ///     an allowed directory, a protected root or an ancestor of one; a start directory that is a
    ///     symbolic link, aliases a protected root or cannot be verified is refused without
    ///     traversal. Beneath it, symlinked directories and any protected root, alias or ancestor of
    ///     one are neither traversed nor deleted. Returns whether anything was deleted; invokes
    ///     <paramref name="markMutation" /> once only after at least one actual deletion.
    /// </summary>
    public static bool DeleteEmptySubdirectories(
        string? startLocation,
        ILogger logger,
        IEnumerable<string?>? protectedLibraryRoots = null,
        Action? markMutation = null
    )
    {
        if (string.IsNullOrWhiteSpace(startLocation))
        {
            return false;
        }

        string?[] roots = MaterializeRoots(protectedLibraryRoots);
        ProtectedRelation relation = Classify(startLocation, roots);
        if (relation is ProtectedRelation.AliasOfProtectedRoot or ProtectedRelation.Unverifiable)
        {
            logger.LogDebug(
                "Preserved directory tree {Path} during empty-directory cleanup: the cleanup root is an alias of or cannot be verified against a protected library root.",
                startLocation
            );
            return false;
        }

        if (!Directory.Exists(startLocation) || IsLinkOrReparsePoint(startLocation))
        {
            return false;
        }

        int deletedCount = 0;
        CleanupChildren(startLocation, roots, logger, ref deletedCount);
        if (deletedCount == 0)
        {
            return false;
        }

        markMutation?.Invoke();
        return true;
    }

    private static void CleanupChildren(
        string directory,
        string?[] protectedRoots,
        ILogger logger,
        ref int deletedCount
    )
    {
        string[] children;
        try
        {
            children = Directory.GetDirectories(directory);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error enumerating directory {directory}", directory);
            return;
        }

        foreach (string child in children)
        {
            if (IsLinkOrReparsePoint(child))
            {
                continue;
            }

            // Only a directory strictly inside the cleanup scope is traversed or deleted. A child
            // that is itself a protected root, an alias of one, or an ancestor of one is skipped with
            // its whole subtree.
            if (Classify(child, protectedRoots) != ProtectedRelation.Allowed)
            {
                continue;
            }

            if (Directory.Exists(child))
            {
                CleanupChildren(child, protectedRoots, logger, ref deletedCount);
            }

            if (
                Classify(child, protectedRoots) == ProtectedRelation.Allowed
                && TryDeleteEmptyDirectoryCore(child, logger)
            )
            {
                deletedCount++;
            }
        }
    }

    private static bool HasEmptyChild(string directory, string?[] protectedRoots)
    {
        string[] children;
        try
        {
            children = Directory.GetDirectories(directory);
        }
        catch
        {
            return true;
        }

        foreach (string child in children)
        {
            if (IsLinkOrReparsePoint(child))
            {
                continue;
            }

            if (Classify(child, protectedRoots) != ProtectedRelation.Allowed)
            {
                continue;
            }

            if (HasEmptyChild(child, protectedRoots))
            {
                return true;
            }

            try
            {
                if (
                    Directory.Exists(child)
                    && !TempSiblingPath.ContainsSafetyArtifact(child)
                    && !Directory.EnumerateFileSystemEntries(child).Any()
                )
                {
                    return true;
                }
            }
            catch
            {
                return true;
            }
        }

        return false;
    }

    private static bool CanDeleteEmptyDirectory(
        string? path,
        string?[] protectedRoots,
        out string? refusal
    )
    {
        refusal = null;
        if (string.IsNullOrWhiteSpace(path))
        {
            refusal = "the path is empty";
            return false;
        }

        ProtectedRelation relation = Classify(path, protectedRoots);
        if (relation != ProtectedRelation.Allowed)
        {
            refusal = relation switch
            {
                ProtectedRelation.SameAsProtectedRoot =>
                    "the directory is a configured protected library root",
                ProtectedRelation.AliasOfProtectedRoot =>
                    "the directory aliases a configured protected library root",
                ProtectedRelation.AncestorOfProtectedRoot =>
                    "the directory is an ancestor of a configured protected library root",
                ProtectedRelation.Unverifiable =>
                    "the directory identity could not be safely verified",
                _ => "the directory is not safe to delete",
            };
            return false;
        }

        try
        {
            if (!Directory.Exists(path))
            {
                refusal = "the directory does not exist";
                return false;
            }

            if (IsLinkOrReparsePoint(path))
            {
                refusal = "the directory is a symbolic link or reparse point";
                return false;
            }

            if (TempSiblingPath.ContainsSafetyArtifact(path))
            {
                refusal = "the directory contains a safety artifact";
                return false;
            }

            if (Directory.EnumerateFileSystemEntries(path).Any())
            {
                refusal = "the directory is not empty";
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            refusal = $"the directory could not be inspected ({ex.Message})";
            return false;
        }
    }

    private static bool TryDeleteEmptyDirectoryCore(string path, ILogger logger)
    {
        try
        {
            if (!Directory.Exists(path))
            {
                return false;
            }

            if (IsLinkOrReparsePoint(path))
            {
                return false;
            }

            if (TempSiblingPath.ContainsSafetyArtifact(path))
            {
                return false;
            }

            if (Directory.EnumerateFileSystemEntries(path).Any())
            {
                return false;
            }

            BeforeDirectoryDeleteForTest?.Invoke(path);

            var directoryInfo = new DirectoryInfo(path);
            directoryInfo.Attributes = FileAttributes.Normal;
            directoryInfo.Delete();
            return true;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error deleting directory {path}", path);
            return false;
        }
    }

    private static ProtectedRelation Classify(string? candidate, string?[] protectedRoots)
    {
        if (
            string.IsNullOrWhiteSpace(candidate)
            || !PhysicalPathResolver.TryNormalizeFullPath(candidate, out string normalizedCandidate)
            || !ArchiveFileSafety.TryResolvePhysicalPath(candidate, out string resolvedCandidate)
        )
        {
            return ProtectedRelation.Unverifiable;
        }

        bool sameAsRoot = false;
        bool aliasesRoot = false;
        bool ancestorOfRoot = false;
        foreach (string? root in protectedRoots)
        {
            if (string.IsNullOrWhiteSpace(root))
            {
                continue;
            }

            if (
                !PhysicalPathResolver.TryNormalizeFullPath(root, out string normalizedRoot)
                || !ArchiveFileSafety.TryResolvePhysicalPath(root, out string resolvedRoot)
            )
            {
                return ProtectedRelation.Unverifiable;
            }

            bool sameLexically = string.Equals(
                normalizedCandidate,
                normalizedRoot,
                StringComparison.Ordinal
            );
            if (sameLexically)
            {
                sameAsRoot = true;
            }
            else if (ArchiveFileSafety.MayReferToSamePath(candidate, root))
            {
                aliasesRoot = true;
            }

            if (
                ArchiveFileSafety.IsStrictlyUnderNormalizedDirectory(
                    normalizedRoot,
                    normalizedCandidate
                )
                || ArchiveFileSafety.IsStrictlyUnderNormalizedDirectory(
                    resolvedRoot,
                    resolvedCandidate
                )
            )
            {
                ancestorOfRoot = true;
            }
        }

        if (aliasesRoot)
        {
            return ProtectedRelation.AliasOfProtectedRoot;
        }

        if (ancestorOfRoot)
        {
            return ProtectedRelation.AncestorOfProtectedRoot;
        }

        return sameAsRoot ? ProtectedRelation.SameAsProtectedRoot : ProtectedRelation.Allowed;
    }

    private static bool IsLinkOrReparsePoint(string path)
    {
        try
        {
            var directoryInfo = new DirectoryInfo(path);
            if (directoryInfo.LinkTarget is not null)
            {
                return true;
            }

            return (directoryInfo.Attributes & FileAttributes.ReparsePoint) != 0;
        }
        catch
        {
            // An uninspectable entry is treated as unsafe to traverse or delete.
            return true;
        }
    }

    private static string?[] MaterializeRoots(IEnumerable<string?>? protectedLibraryRoots) =>
        protectedLibraryRoots is null
            ? []
            : protectedLibraryRoots.Where(root => !string.IsNullOrWhiteSpace(root)).ToArray();
}
