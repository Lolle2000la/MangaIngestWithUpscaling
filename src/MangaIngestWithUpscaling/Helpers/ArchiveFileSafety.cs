using System.Text;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Testing;
using Microsoft.Extensions.Logging;

namespace MangaIngestWithUpscaling.Helpers;

/// <summary>
/// Four-state result of comparing two directory-entry paths. Only <see cref="Different" /> proves
/// that two paths cannot refer to the same directory entry; callers that delete or overwrite must
/// treat <see cref="Same" />, <see cref="PossibleAlias" /> and <see cref="Unknown" /> as unsafe.
/// <see cref="Same" /> and <see cref="Different" /> classify directory entries, not inode identity:
/// hardlinks are not detected, and two hardlinked names are reported as <see cref="Different" />.
/// Metadata and archive writes must therefore use temp+rename replacement (never in-place writes),
/// so rewriting the entry one name points at cannot mutate a hardlinked original's other name.
/// </summary>
public enum PathIdentity
{
    /// <summary>
    /// The two paths are proven to name distinct directory entries (including two existing
    /// case-variant entries in one directory). Hardlinks are not detected.
    /// </summary>
    Different,

    /// <summary>
    /// Accessible evidence suggests the paths could name the same entry (for example a case-only
    /// difference whose spelling cannot be disambiguated), but it cannot be proven either way. Only
    /// used to refuse destructive operations (fail closed).
    /// </summary>
    PossibleAlias,

    /// <summary>
    /// Identity could not be inspected: null/whitespace/invalid path, broken or looping symlink,
    /// inaccessible component, enumeration/stat failure, or inconsistent observation.
    /// </summary>
    Unknown,

    /// <summary>
    /// The paths are proven to name the same logical directory entry: exact normalized full-path
    /// <see cref="StringComparison.Ordinal" /> equality, symlink-resolved physical path equality, or
    /// a case-variant paths that provably land on the same existing entry through directory lookup.
    /// Hardlinks are not detected.
    /// </summary>
    Same,
}

/// <summary>
/// High-level outcome of a safety policy check for callers about to mutate or produce files.
/// </summary>
public enum ArchiveMutationDecision
{
    /// <summary>The operation may proceed because every safety precondition was verified.</summary>
    Proceed,

    /// <summary>An already-valid target holds the intended result and may be adopted without rewriting.</summary>
    AdoptExisting,

    /// <summary>All files must be left untouched and the caller must not report success.</summary>
    Preserve,

    /// <summary>The files are preserved and integrity recovery should be scheduled.</summary>
    NeedsRecovery,

    /// <summary>The operation is refused because a policy guard failed (for example aliased roots).</summary>
    Refuse,

    /// <summary>
    /// A configured root directory is missing or cannot be inspected/enumerated, so the safety
    /// policy could not be evaluated. Callers must never treat this as permission to mutate.
    /// </summary>
    Unavailable,
}

/// <summary>
/// Decision returned by a shared <see cref="ArchiveFileSafety" /> policy check. Callers act on
/// <see cref="Action" /> and include <see cref="Reason" /> in the log/exception they emit.
/// </summary>
public readonly record struct ArchiveDecision(ArchiveMutationDecision Action, string Reason);

/// <summary>
/// Outcome of the shared quarantine-then-delete protocol used by duplicate deletion and
/// semantic superseded-upscaled deletion. <see cref="Deleted" /> is true only when the source
/// entry was removed after the preserved target passed the required verification both before and
/// after the source move; <see cref="Verified" /> records whether the preserved target last passed
/// that verification; <see cref="FailureReason" /> is null on success and carries the precise
/// refusal/verification/restore reason otherwise. <see cref="RemainingQuarantinePath" /> is set
/// only when a durable <c>.miwu-delete-&lt;guid&gt;.tmp</c> quarantine copy was left on disk (for
/// example a non-overwriting restore failed or the final temp delete failed), so callers can
/// poison their mutation epoch and surface the artifact for recovery. On cancellation the core
/// rethrows and callers must account for any remaining quarantine artifact themselves.
/// </summary>
internal readonly record struct QuarantineDeleteCoreResult(
    bool Deleted,
    bool Verified,
    string? FailureReason,
    string? RemainingQuarantinePath = null
);

/// <summary>
/// Wording/policy context for shared quarantine-delete validation. The duplicate path keeps the
/// existing duplicate wording; the semantic superseded-upscaled-source path uses neutral
/// superseded-source wording instead of calling the archive a duplicate.
/// </summary>
internal enum QuarantineDeleteContextPolicy
{
    Duplicate,
    SupersededUpscaledSource,
}

/// <summary>
/// Conservative path and byte-identity safety checks shared by rename, integrity recovery and
/// upscale reconciliation. Path normalisation and symlink resolution are delegated to
/// <see cref="PhysicalPathResolver" />; every helper refuses to treat two paths as distinct entries
/// when they may be the same physical file through a symlinked directory or file, and no deletion
/// decision is made on unverifiable bytes.
/// </summary>
public static class ArchiveFileSafety
{
    /// <summary>
    /// Exact normalized full-path comparison: normalizes both paths to full paths (trimming trailing
    /// directory separators) and compares them with <see cref="StringComparison.Ordinal" />. Null
    /// both returns true, one null or an invalid path returns false. Never throws.
    /// </summary>
    public static bool PathsAreExactlyEqual(string? left, string? right)
    {
        if (left is null || right is null)
        {
            return left is null && right is null;
        }

        try
        {
            if (
                !PhysicalPathResolver.TryNormalizeFullPath(left, out string normalizedLeft)
                || !PhysicalPathResolver.TryNormalizeFullPath(right, out string normalizedRight)
            )
            {
                return false;
            }

            return string.Equals(normalizedLeft, normalizedRight, StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Legacy name retained for callers: lexical path equality is now exact
    /// <see cref="StringComparison.Ordinal" /> equality after normalization (see
    /// <see cref="PathsAreExactlyEqual" />). A case-only difference is not lexical equality; use
    /// <see cref="ClassifyPathIdentity" /> or <see cref="PathsEqual" /> when alias awareness is
    /// required.
    /// </summary>
    public static bool PathsAreLexicallyEqual(string? left, string? right) =>
        PathsAreExactlyEqual(left, right);

    /// <summary>
    /// Legacy, ambiguous path comparison: returns true when the paths could name the same directory
    /// entry (<see cref="PathIdentity.Same" /> or <see cref="PathIdentity.PossibleAlias" />). Null
    /// both returns true; one null or an invalid path returns false. Never throws.
    /// </summary>
    /// <remarks>
    /// Do not use this for adoption or expected-path checks that must require a proven match, nor
    /// for destructive checks that must require proven distinctness: use
    /// <see cref="IsProvenSameEntry" /> or <see cref="PathsAreExactlyEqual" /> for the former and
    /// <see cref="IsDefinitelyDistinctEntry" /> for the latter.
    /// </remarks>
    public static bool PathsEqual(string? left, string? right)
    {
        if (left is null || right is null)
        {
            return left is null && right is null;
        }

        if (
            !PhysicalPathResolver.TryNormalizeFullPath(left, out _)
            || !PhysicalPathResolver.TryNormalizeFullPath(right, out _)
        )
        {
            return false;
        }

        PathIdentity identity = ClassifyPathIdentity(left, right);
        return identity is PathIdentity.Same or PathIdentity.PossibleAlias;
    }

    /// <summary>
    /// Classifies two paths as the same directory entry (<see cref="PathIdentity.Same" />),
    /// possibly the same entry (<see cref="PathIdentity.PossibleAlias" />), proven distinct
    /// (<see cref="PathIdentity.Different" />), or unverifiable (<see cref="PathIdentity.Unknown" />).
    /// Never throws.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The comparison is deliberately conservative for case-only differences. Exact normalized
    /// equality and symlink-resolved equality prove <see cref="PathIdentity.Same" />. Paths that
    /// differ beyond case after resolution are <see cref="PathIdentity.Different" />. For a
    /// case-only difference, the parent directory of the first differing component is enumerated
    /// with exact ordinal names: two exact entries prove <see cref="PathIdentity.Different" />;
    /// neither exact entry yields <see cref="PathIdentity.PossibleAlias" /> when the parent is
    /// accessible; one exact entry is never turned into <see cref="PathIdentity.Different" /> —
    /// it only converges to <see cref="PathIdentity.Same" /> when both spellings resolve to the
    /// same existing entry and every later component also converges, otherwise it remains
    /// <see cref="PathIdentity.PossibleAlias" />. Enumeration/inspection failures are
    /// <see cref="PathIdentity.Unknown" />.
    /// </para>
    /// <para>
    /// Same and Different classify directory entries, not inode identity: hardlinks are not
    /// detected. Writers must replace archives via temp+rename so a hardlinked original's other
    /// name is not mutated in place.
    /// </para>
    /// </remarks>
    public static PathIdentity ClassifyPathIdentity(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
        {
            return PathIdentity.Unknown;
        }

        try
        {
            if (
                !PhysicalPathResolver.TryNormalizeFullPath(left, out string normalizedLeft)
                || !PhysicalPathResolver.TryNormalizeFullPath(right, out string normalizedRight)
            )
            {
                return PathIdentity.Unknown;
            }

            if (string.Equals(normalizedLeft, normalizedRight, StringComparison.Ordinal))
            {
                return PathIdentity.Same;
            }

            if (
                !TryResolvePhysicalPath(left, out string resolvedLeft)
                || !TryResolvePhysicalPath(right, out string resolvedRight)
            )
            {
                return PathIdentity.Unknown;
            }

            if (string.Equals(resolvedLeft, resolvedRight, StringComparison.Ordinal))
            {
                return PathIdentity.Same;
            }

            if (!string.Equals(resolvedLeft, resolvedRight, StringComparison.OrdinalIgnoreCase))
            {
                return PathIdentity.Different;
            }

            return ClassifyCaseOnlyDifference(resolvedLeft, resolvedRight);
        }
        catch
        {
            return PathIdentity.Unknown;
        }
    }

    /// <summary>True only when both paths are proven to name the same directory entry.</summary>
    public static bool IsProvenSameEntry(string? left, string? right) =>
        ClassifyPathIdentity(left, right) == PathIdentity.Same;

    /// <summary>
    /// Pre-resolved-candidate overload of <see cref="ClassifyPathIdentity" />. The candidate's
    /// normalized and resolved forms are computed once by the caller and reused against many
    /// other paths; the classification semantics (including case-only differences and
    /// unverifiable inputs) are identical.
    /// </summary>
    internal static PathIdentity ClassifyPathIdentityWithPrecomputedCandidate(
        string? candidatePath,
        bool candidateNormalized,
        string normalizedCandidate,
        bool candidateResolved,
        string resolvedCandidate,
        string? otherPath
    )
    {
        if (string.IsNullOrWhiteSpace(candidatePath) || string.IsNullOrWhiteSpace(otherPath))
        {
            return PathIdentity.Unknown;
        }

        try
        {
            if (
                !candidateNormalized
                || !PhysicalPathResolver.TryNormalizeFullPath(otherPath, out string normalizedOther)
            )
            {
                return PathIdentity.Unknown;
            }

            if (string.Equals(normalizedCandidate, normalizedOther, StringComparison.Ordinal))
            {
                return PathIdentity.Same;
            }

            if (!candidateResolved || !TryResolvePhysicalPath(otherPath, out string resolvedOther))
            {
                return PathIdentity.Unknown;
            }

            if (string.Equals(resolvedCandidate, resolvedOther, StringComparison.Ordinal))
            {
                return PathIdentity.Same;
            }

            if (
                !string.Equals(resolvedCandidate, resolvedOther, StringComparison.OrdinalIgnoreCase)
            )
            {
                return PathIdentity.Different;
            }

            return ClassifyCaseOnlyDifference(resolvedCandidate, resolvedOther);
        }
        catch
        {
            return PathIdentity.Unknown;
        }
    }

    /// <summary>
    /// Fail-closed "may be the same" check: true unless the paths are proven distinct directory
    /// entries. Null, invalid and unverifiable paths report true so callers never act destructively
    /// on an unverified identity.
    /// </summary>
    public static bool MayReferToSamePath(string? left, string? right) =>
        ClassifyPathIdentity(left, right) != PathIdentity.Different;

    /// <summary>True only when both paths are proven to name distinct directory entries.</summary>
    public static bool IsDefinitelyDistinctEntry(string? left, string? right) =>
        ClassifyPathIdentity(left, right) == PathIdentity.Different;

    /// <summary>
    /// Affirmative form of <see cref="ClassifyPathIdentity" /> for callers that need "definitely
    /// distinct" rather than "possibly the same". Hardlinks are not detected.
    /// </summary>
    public static bool IsDefinitelyDistinctPhysicalFile(string? left, string? right) =>
        IsDefinitelyDistinctEntry(left, right);

    /// <summary>
    /// Compares two files byte-for-byte using streaming reads. Any missing file or read error is
    /// reported as not identical, so a deletion decision is never made on an unreadable archive.
    /// Never throws.
    /// </summary>
    public static bool FilesAreByteIdentical(string leftPath, string rightPath)
    {
        try
        {
            var leftInfo = new FileInfo(leftPath);
            var rightInfo = new FileInfo(rightPath);
            if (!leftInfo.Exists || !rightInfo.Exists || leftInfo.Length != rightInfo.Length)
            {
                return false;
            }

            using FileStream left = File.OpenRead(leftPath);
            using FileStream right = File.OpenRead(rightPath);
            byte[] leftBuffer = new byte[81920];
            byte[] rightBuffer = new byte[81920];
            while (true)
            {
                int leftRead = left.Read(leftBuffer, 0, leftBuffer.Length);
                int rightRead = right.Read(rightBuffer, 0, rightBuffer.Length);
                if (leftRead != rightRead)
                {
                    return false;
                }

                if (leftRead == 0)
                {
                    return true;
                }

                if (!leftBuffer.AsSpan(0, leftRead).SequenceEqual(rightBuffer.AsSpan(0, rightRead)))
                {
                    return false;
                }
            }
        }
        catch
        {
            // A read error must never be interpreted as "identical" for deletion decisions.
            return false;
        }
    }

    /// <summary>
    /// Resolves symlinks in any component of <paramref name="path" /> to a physical path. Delegates
    /// to <see cref="PhysicalPathResolver.ResolvePhysicalPath" />, which falls back to the
    /// lexically normalised full path when resolution fails and never throws.
    /// </summary>
    public static string ResolvePhysicalPath(string path) =>
        PhysicalPathResolver.ResolvePhysicalPath(path);

    /// <summary>
    /// Attempts to resolve symlinks in every existing component of <paramref name="path" /> to a
    /// normalized physical path. Delegates to
    /// <see cref="PhysicalPathResolver.TryResolvePhysicalPath" />.
    /// </summary>
    public static bool TryResolvePhysicalPath(string? path, out string resolved) =>
        PhysicalPathResolver.TryResolvePhysicalPath(path, out resolved);

    /// <summary>
    /// True when <paramref name="path" /> is the same as, or lies under,
    /// <paramref name="directory" /> after resolving symlinks on both. Refuses (returns false) when
    /// either path cannot be resolved. Comparison uses a separator boundary and is ordinal on
    /// Unix-like platforms.
    /// </summary>
    public static bool IsSameOrUnderDirectory(string path, string directory) =>
        IsUnderDirectoryCore(path, directory, allowEqual: true);

    /// <summary>
    /// True when <paramref name="path" /> lies strictly under <paramref name="root" /> after
    /// resolving symlinks on both (not equal to the root). Refuses (returns false) when either path
    /// cannot be resolved.
    /// </summary>
    public static bool IsStrictlyUnderDirectory(string path, string root) =>
        IsUnderDirectoryCore(path, root, allowEqual: false);

    /// <summary>
    /// True only when both the normalized lexical path and the symlink-resolved physical path of
    /// <paramref name="path" /> lie strictly under the corresponding normalized lexical and
    /// resolved physical paths of <paramref name="root" />. A lexical/resolved mismatch or an
    /// unresolvable path fails closed (returns false). Never throws.
    /// </summary>
    internal static bool IsStrictlyUnderDirectoryBothWays(string? path, string? root)
    {
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(root))
        {
            return false;
        }

        try
        {
            if (
                !PhysicalPathResolver.TryNormalizeFullPath(path, out string normalizedPath)
                || !PhysicalPathResolver.TryNormalizeFullPath(root, out string normalizedRoot)
                || !IsUnderNormalizedDirectory(normalizedPath, normalizedRoot, allowEqual: false)
            )
            {
                return false;
            }

            if (
                !TryResolvePhysicalPath(path, out string resolvedPath)
                || !TryResolvePhysicalPath(root, out string resolvedRoot)
            )
            {
                return false;
            }

            return IsStrictlyUnderNormalizedDirectory(resolvedPath, resolvedRoot);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Strictly-under containment test over already-normalized lexical or resolved paths using the
    /// same separator-boundary and platform-casing rules as <see cref="IsStrictlyUnderDirectory" />.
    /// Never throws.
    /// </summary>
    internal static bool IsStrictlyUnderNormalizedDirectory(
        string? normalizedPath,
        string? normalizedRoot
    )
    {
        if (string.IsNullOrWhiteSpace(normalizedPath) || string.IsNullOrWhiteSpace(normalizedRoot))
        {
            return false;
        }

        try
        {
            if (
                !PhysicalPathResolver.TryNormalizeFullPath(normalizedPath, out string fullPath)
                || !PhysicalPathResolver.TryNormalizeFullPath(normalizedRoot, out string fullRoot)
            )
            {
                return false;
            }

            return IsUnderNormalizedDirectory(fullPath, fullRoot, allowEqual: false);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Same-or-under containment test over already-normalized lexical or resolved paths using the
    /// same separator-boundary and platform-casing rules as <see cref="IsSameOrUnderDirectory" />.
    /// Never throws.
    /// </summary>
    internal static bool IsSameOrUnderNormalizedDirectory(
        string? normalizedPath,
        string? normalizedRoot
    )
    {
        if (string.IsNullOrWhiteSpace(normalizedPath) || string.IsNullOrWhiteSpace(normalizedRoot))
        {
            return false;
        }

        try
        {
            if (
                !PhysicalPathResolver.TryNormalizeFullPath(normalizedPath, out string fullPath)
                || !PhysicalPathResolver.TryNormalizeFullPath(normalizedRoot, out string fullRoot)
            )
            {
                return false;
            }

            return IsUnderNormalizedDirectory(fullPath, fullRoot, allowEqual: true);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// True when <paramref name="path" /> names an existing directory entry, including a symlink
    /// whose target is missing or loops (which <see cref="File.Exists" /> /
    /// <see cref="Directory.Exists" /> report as absent), or when entry presence could not be
    /// inspected because a component is inaccessible. A valid, inspectable path with no entry
    /// returns false. Never throws.
    /// </summary>
    public static bool IsExistingDirectoryEntryOrLink(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        try
        {
            if (!PhysicalPathResolver.TryNormalizeFullPath(path, out string normalized))
            {
                return false;
            }

            if (!TryReadLinkTarget(normalized, out bool inspected, out string? linkTarget))
            {
                // The entry could not be inspected (permissions/IO): treat presence as unknown.
                return true;
            }

            if (!inspected)
            {
                return true;
            }

            if (linkTarget is not null)
            {
                return true;
            }

            if (File.Exists(normalized) || Directory.Exists(normalized))
            {
                return true;
            }

            string? parent = Path.GetDirectoryName(normalized);
            if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent))
            {
                return false;
            }

            string name = Path.GetFileName(normalized);
            if (string.IsNullOrEmpty(name))
            {
                return false;
            }

            foreach (string entry in Directory.EnumerateFileSystemEntries(parent))
            {
                if (string.Equals(Path.GetFileName(entry), name, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }
        catch (Exception ex)
            when (ex
                    is IOException
                        or UnauthorizedAccessException
                        or System.Security.SecurityException
            )
        {
            // Inaccessible or interrupted inspection: conservative "may exist".
            return true;
        }
        catch
        {
            return true;
        }
    }

    /// <summary>
    /// True when <paramref name="path" /> cannot be resolved to a physical path by
    /// <see cref="TryResolvePhysicalPath" /> and the path is, or passes through, a directory entry
    /// that is a dangling/looping symlink, a non-directory used as a directory, or an inaccessible
    /// component. A valid path that merely does not exist under accessible directories resolves
    /// with a non-existing tail and returns false. Never throws.
    /// </summary>
    public static bool IsUnresolvableLinkEntry(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        try
        {
            if (!PhysicalPathResolver.TryNormalizeFullPath(path, out string normalized))
            {
                return false;
            }

            if (TryResolvePhysicalPath(normalized, out _))
            {
                return false;
            }

            if (IsExistingDirectoryEntryOrLink(normalized))
            {
                return true;
            }

            // The final entry may not be listable when an ancestor is a dangling/looping symlink or
            // an inaccessible directory: inspect each ancestor component.
            string? current = Path.GetDirectoryName(normalized);
            int guard = 0;
            while (!string.IsNullOrEmpty(current) && guard++ < 256)
            {
                if (
                    IsExistingDirectoryEntryOrLink(current)
                    && (
                        !TryReadLinkTarget(current, out bool inspected, out string? linkTarget)
                        || !inspected
                        || linkTarget is not null
                        || !Directory.Exists(current)
                    )
                )
                {
                    return true;
                }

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

            // Resolution failed without an entry that could be positively inspected; treat the
            // path as unverifiable rather than absent.
            return true;
        }
        catch
        {
            return true;
        }
    }

    private static bool TryReadLinkTarget(string path, out bool inspected, out string? linkTarget)
    {
        inspected = false;
        linkTarget = null;
        try
        {
            string? fileTarget = new FileInfo(path).LinkTarget;
            inspected = true;
            if (fileTarget is not null)
            {
                linkTarget = fileTarget;
                return true;
            }
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            inspected = true;
        }
        catch (Exception ex)
            when (ex
                    is IOException
                        or UnauthorizedAccessException
                        or System.Security.SecurityException
            )
        {
            return false;
        }
        catch
        {
            return false;
        }

        try
        {
            string? directoryTarget = new DirectoryInfo(path).LinkTarget;
            inspected = true;
            if (directoryTarget is not null)
            {
                linkTarget = directoryTarget;
            }

            return true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            inspected = true;
            return true;
        }
        catch (Exception ex)
            when (ex
                    is IOException
                        or UnauthorizedAccessException
                        or System.Security.SecurityException
            )
        {
            return false;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Deletes <paramref name="sourcePath" /> only when its directory-entry identity is proven
    /// distinct from <paramref name="preservedTargetPath" />, both files exist, and the bytes are
    /// identical. The source is first moved to a fresh unique temporary name in the same directory
    /// without overwriting; the preserved target is then re-verified against that temporary copy
    /// before the temporary entry is deleted. If the target disappeared/changed after the move the
    /// source is restored when possible, otherwise the temporary copy is left in place and logged.
    /// Any refusal or IO error preserves the bytes and returns false.
    /// </summary>
    /// <remarks>
    ///     A duplicate deletion is a destructive library mutation, so the public contract requires a
    ///     non-empty <paramref name="libraryRoot" />, a currently held covering
    ///     <paramref name="heldLibraryBatch" /> (not disposed), and a current complete versioned
    ///     <paramref name="protectedOriginals" /> snapshot covering that root; without them the call
    ///     refuses before touching any file. Both the mutated source and the preserved target must
    ///     also lie strictly under <paramref name="libraryRoot" /> in both their normalized lexical
    ///     paths and their symlink-resolved physical paths; a path outside that covered root refuses
    ///     before any mutation mark or version publication. Both paths are evaluated against the
    ///     snapshot (using <paramref name="sourceProtection" /> and
    ///     <paramref name="preservedTargetProtection" />) before and inside the alias-aware chapter
    ///     write gate, and the held batch is marked immediately before the first write so the
    ///     eventual disposal publishes its mutation version. Nothing here acquires the library gate:
    ///     the caller owns the held batch and its publication.
    /// </remarks>
    public static bool TryDeleteDuplicateFile(
        string sourcePath,
        string preservedTargetPath,
        ILogger logger,
        string? libraryRoot,
        LibraryMutationBatch? heldLibraryBatch,
        OriginalArchiveIndex? protectedOriginals,
        int ownerChapterId = 0,
        ArchiveMutationProtectionMode sourceProtection = ArchiveMutationProtectionMode.Distinct,
        ArchiveMutationProtectionMode? preservedTargetProtection = null,
        bool invalidateProtectedOriginalsOnDelete = true,
        CancellationToken cancellationToken = default,
        string? sourceRoot = null,
        string? preservedTargetRoot = null
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (
            !ValidateDuplicateDeleteContext(
                sourcePath,
                preservedTargetPath,
                libraryRoot,
                heldLibraryBatch,
                protectedOriginals,
                out string? contextFailure,
                sourceRoot,
                preservedTargetRoot
            )
        )
        {
            logger.LogWarning(
                "Refusing to delete duplicate archive {SourcePath}: {Reason}",
                sourcePath,
                contextFailure
            );
            return false;
        }

        ArchiveMutationProtectionMode targetProtection = preservedTargetProtection
            ?? sourceProtection;
        if (
            !EvaluateDuplicateDeletePaths(
                protectedOriginals!,
                sourcePath,
                preservedTargetPath,
                ownerChapterId,
                sourceProtection,
                targetProtection,
                logger,
                out string? evaluationFailure
            )
        )
        {
            logger.LogWarning(
                "Refusing to delete duplicate archive {SourcePath}: {Reason}",
                sourcePath,
                evaluationFailure
            );
            return false;
        }

        using IDisposable gate = ChapterArchiveWriteGate.Acquire([sourcePath, preservedTargetPath]);

        if (
            !ValidateDuplicateDeleteContext(
                sourcePath,
                preservedTargetPath,
                libraryRoot,
                heldLibraryBatch,
                protectedOriginals,
                out contextFailure,
                sourceRoot,
                preservedTargetRoot
            )
        )
        {
            logger.LogWarning(
                "Refusing to delete duplicate archive {SourcePath} after acquiring the chapter write gate: {Reason}",
                sourcePath,
                contextFailure
            );
            return false;
        }

        if (
            !EvaluateDuplicateDeletePaths(
                protectedOriginals!,
                sourcePath,
                preservedTargetPath,
                ownerChapterId,
                sourceProtection,
                targetProtection,
                logger,
                out evaluationFailure
            )
        )
        {
            logger.LogWarning(
                "Refusing to delete duplicate archive {SourcePath} after acquiring the chapter write gate: {Reason}",
                sourcePath,
                evaluationFailure
            );
            return false;
        }

        bool deleted = TryDeleteDuplicateFileCore(
            sourcePath,
            preservedTargetPath,
            logger,
            File.Move,
            File.Delete,
            File.Exists,
            FilesAreByteIdentical,
            () => heldLibraryBatch!.MarkMutationStarting()
        );
        if (invalidateProtectedOriginalsOnDelete && (deleted || !File.Exists(sourcePath)))
        {
            protectedOriginals!.Invalidate();
        }

        return deleted;
    }

    internal static bool ValidateDuplicateDeleteContext(
        string sourcePath,
        string preservedTargetPath,
        string? libraryRoot,
        LibraryMutationBatch? heldLibraryBatch,
        OriginalArchiveIndex? protectedOriginals,
        out string? failureReason,
        string? sourceRoot = null,
        string? preservedTargetRoot = null
    ) =>
        ValidateQuarantineDeleteContext(
            sourcePath,
            preservedTargetPath,
            libraryRoot,
            heldLibraryBatch,
            protectedOriginals,
            out failureReason,
            sourceRoot,
            preservedTargetRoot,
            QuarantineDeleteContextPolicy.Duplicate
        );

    private readonly record struct QuarantineDeleteContextWording(
        string SourceLabel,
        string DeletionLabel,
        string SourceLibraryRootLabel,
        string PreservedTargetLibraryRootLabel
    )
    {
        public static QuarantineDeleteContextWording For(QuarantineDeleteContextPolicy policy) =>
            policy switch
            {
                QuarantineDeleteContextPolicy.Duplicate => new(
                    "duplicate source",
                    "duplicate archive deletion",
                    "duplicate source library root",
                    "preserved-target library root"
                ),
                QuarantineDeleteContextPolicy.SupersededUpscaledSource => new(
                    "superseded source",
                    "superseded upscaled source deletion",
                    "superseded source library root",
                    "preserved-target library root"
                ),
                _ => throw new ArgumentOutOfRangeException(nameof(policy)),
            };
    }

    /// <summary>
    /// Shared context validation for guarded quarantine-then-delete operations (duplicate delete
    /// and semantic superseded-upscaled delete): requires a configured, valid, non-overlapping
    /// source/target root pair, a held undisposed mutation batch covering every required root, a
    /// current complete versioned original-archive snapshot covering them, and both paths strictly
    /// under their roots in normalized lexical and symlink-resolved physical form. Fails closed
    /// with the exact reason when any check is not met. <paramref name="policy"/> selects the
    /// duplicate or superseded-source wording of the failure reasons.
    /// </summary>
    internal static bool ValidateQuarantineDeleteContext(
        string sourcePath,
        string preservedTargetPath,
        string? libraryRoot,
        LibraryMutationBatch? heldLibraryBatch,
        OriginalArchiveIndex? protectedOriginals,
        out string? failureReason,
        string? sourceRoot = null,
        string? preservedTargetRoot = null,
        QuarantineDeleteContextPolicy policy = QuarantineDeleteContextPolicy.Duplicate
    )
    {
        failureReason = null;
        QuarantineDeleteContextWording wording = QuarantineDeleteContextWording.For(policy);
        if (
            string.IsNullOrWhiteSpace(libraryRoot)
            && string.IsNullOrWhiteSpace(sourceRoot)
            && string.IsNullOrWhiteSpace(preservedTargetRoot)
        )
        {
            failureReason =
                $"a library root is required for a {wording.DeletionLabel} so the library mutation gate and version are enforced";
            return false;
        }

        string? effectiveSourceRoot = sourceRoot ?? libraryRoot;
        string? effectiveTargetRoot = preservedTargetRoot ?? libraryRoot;
        if (
            !TryResolveDuplicateDeleteRoots(
                effectiveSourceRoot,
                effectiveTargetRoot,
                out string normalizedSourceRoot,
                out string normalizedTargetRoot,
                out failureReason,
                policy
            )
        )
        {
            return false;
        }

        if (heldLibraryBatch is null || heldLibraryBatch.IsDisposed)
        {
            failureReason =
                $"a held library mutation batch is required for a {wording.DeletionLabel}";
            return false;
        }

        if (
            !heldLibraryBatch.Covers(normalizedSourceRoot)
            || !heldLibraryBatch.Covers(normalizedTargetRoot)
        )
        {
            string uncoveredRoot = !heldLibraryBatch.Covers(normalizedSourceRoot)
                ? normalizedSourceRoot
                : normalizedTargetRoot;
            failureReason =
                $"the held library mutation batch does not cover library root '{uncoveredRoot}'";
            return false;
        }

        string[] requiredRoots = string.Equals(
            normalizedSourceRoot,
            normalizedTargetRoot,
            StringComparison.OrdinalIgnoreCase
        )
            ? [normalizedSourceRoot]
            : [normalizedSourceRoot, normalizedTargetRoot];
        if (
            !OriginalArchiveIndex.TryValidateVersionedSnapshot(
                protectedOriginals,
                requiredRoots,
                out string? snapshotFailure
            )
        )
        {
            failureReason = snapshotFailure;
            return false;
        }

        bool sourceUnderRoot =
            !string.IsNullOrWhiteSpace(sourcePath)
            && IsStrictlyUnderDirectoryBothWays(sourcePath, normalizedSourceRoot);
        if (!sourceUnderRoot)
        {
            failureReason =
                $"the {wording.SourceLabel} '{sourcePath}' is not strictly under library root '{normalizedSourceRoot}' in both its normalized lexical and symlink-resolved physical paths";
            return false;
        }

        bool preservedTargetUnderRoot =
            !string.IsNullOrWhiteSpace(preservedTargetPath)
            && IsStrictlyUnderDirectoryBothWays(preservedTargetPath, normalizedTargetRoot);
        if (!preservedTargetUnderRoot)
        {
            failureReason =
                $"the preserved target '{preservedTargetPath}' is not strictly under library root '{normalizedTargetRoot}' in both its normalized lexical and symlink-resolved physical paths";
            return false;
        }

        return true;
    }

    /// <summary>
    /// Resolves the quarantine-delete source root and preserved-target root. The existing
    /// single-library-root contract passes the same root for both: an identical normalized pair is
    /// accepted as one root. Any other pair must be valid, proven distinct, and neither root may
    /// overlap or alias the other. <paramref name="policy"/> selects duplicate or superseded-source
    /// wording for failure reasons.
    /// </summary>
    internal static bool TryResolveDuplicateDeleteRoots(
        string? sourceRoot,
        string? preservedTargetRoot,
        out string normalizedSourceRoot,
        out string normalizedTargetRoot,
        out string? failureReason,
        QuarantineDeleteContextPolicy policy = QuarantineDeleteContextPolicy.Duplicate
    )
    {
        normalizedSourceRoot = string.Empty;
        normalizedTargetRoot = string.Empty;
        failureReason = null;
        QuarantineDeleteContextWording wording = QuarantineDeleteContextWording.For(policy);
        if (string.IsNullOrWhiteSpace(sourceRoot))
        {
            failureReason =
                $"a {wording.SourceLibraryRootLabel} is required for a {wording.DeletionLabel}";
            return false;
        }

        if (string.IsNullOrWhiteSpace(preservedTargetRoot))
        {
            failureReason =
                $"a {wording.PreservedTargetLibraryRootLabel} is required for a {wording.DeletionLabel}";
            return false;
        }

        if (!PhysicalPathResolver.TryNormalizeFullPath(sourceRoot, out normalizedSourceRoot))
        {
            failureReason =
                $"the {wording.SourceLibraryRootLabel} '{sourceRoot}' is not a valid path";
            return false;
        }

        if (
            !PhysicalPathResolver.TryNormalizeFullPath(
                preservedTargetRoot,
                out normalizedTargetRoot
            )
        )
        {
            failureReason =
                $"the {wording.PreservedTargetLibraryRootLabel} '{preservedTargetRoot}' is not a valid path";
            return false;
        }

        if (string.Equals(normalizedSourceRoot, normalizedTargetRoot, StringComparison.Ordinal))
        {
            normalizedTargetRoot = normalizedSourceRoot;
            return true;
        }

        return TryValidateDistinctNonOverlappingRoots(
            normalizedSourceRoot,
            normalizedTargetRoot,
            wording.SourceLibraryRootLabel,
            wording.PreservedTargetLibraryRootLabel,
            out normalizedSourceRoot,
            out normalizedTargetRoot,
            out failureReason,
            wording.DeletionLabel
        );
    }

    /// <summary>
    /// Validates that two library roots are non-blank, valid, proven distinct, and neither is the
    /// same as, under, or an alias of the other in either their normalized lexical or resolved
    /// physical paths. Fails closed on any unverifiable or overlapping pair.
    /// </summary>
    internal static bool TryValidateDistinctNonOverlappingRoots(
        string? firstRoot,
        string? secondRoot,
        string firstLabel,
        string secondLabel,
        out string normalizedFirstRoot,
        out string normalizedSecondRoot,
        out string? failureReason,
        string deletionLabel = "duplicate archive deletion"
    )
    {
        normalizedFirstRoot = string.Empty;
        normalizedSecondRoot = string.Empty;
        failureReason = null;
        if (string.IsNullOrWhiteSpace(firstRoot))
        {
            failureReason = $"a {firstLabel} is required for a {deletionLabel}";
            return false;
        }

        if (string.IsNullOrWhiteSpace(secondRoot))
        {
            failureReason = $"a {secondLabel} is required for a {deletionLabel}";
            return false;
        }

        if (!PhysicalPathResolver.TryNormalizeFullPath(firstRoot, out normalizedFirstRoot))
        {
            failureReason = $"the {firstLabel} '{firstRoot}' is not a valid path";
            return false;
        }

        if (!PhysicalPathResolver.TryNormalizeFullPath(secondRoot, out normalizedSecondRoot))
        {
            failureReason = $"the {secondLabel} '{secondRoot}' is not a valid path";
            return false;
        }

        PathIdentity identity = ClassifyPathIdentity(normalizedFirstRoot, normalizedSecondRoot);
        if (identity != PathIdentity.Different)
        {
            failureReason =
                $"the {firstLabel} '{firstRoot}' and {secondLabel} '{secondRoot}' are the same or could not be proven distinct ({identity})";
            return false;
        }

        bool lexicalOverlap =
            IsSameOrUnderNormalizedDirectory(normalizedFirstRoot, normalizedSecondRoot)
            || IsSameOrUnderNormalizedDirectory(normalizedSecondRoot, normalizedFirstRoot);
        bool resolvedOverlap = false;
        if (
            TryResolvePhysicalPath(normalizedFirstRoot, out string resolvedFirstRoot)
            && TryResolvePhysicalPath(normalizedSecondRoot, out string resolvedSecondRoot)
        )
        {
            resolvedOverlap =
                IsSameOrUnderNormalizedDirectory(resolvedFirstRoot, resolvedSecondRoot)
                || IsSameOrUnderNormalizedDirectory(resolvedSecondRoot, resolvedFirstRoot);
        }

        if (lexicalOverlap || resolvedOverlap)
        {
            failureReason =
                $"the {firstLabel} '{firstRoot}' and {secondLabel} '{secondRoot}' overlap or alias each other";
            return false;
        }

        return true;
    }

    private static bool EvaluateDuplicateDeletePaths(
        OriginalArchiveIndex index,
        string sourcePath,
        string preservedTargetPath,
        int ownerChapterId,
        ArchiveMutationProtectionMode sourceProtection,
        ArchiveMutationProtectionMode targetProtection,
        ILogger logger,
        out string? failureReason
    )
    {
        failureReason = null;
        ArchiveDecision source = EvaluateDuplicateDeletePath(
            index,
            sourcePath,
            ownerChapterId,
            sourceProtection,
            logger
        );
        if (source.Action != ArchiveMutationDecision.Proceed)
        {
            failureReason = source.Reason;
            return false;
        }

        ArchiveDecision target = EvaluateDuplicateDeletePath(
            index,
            preservedTargetPath,
            ownerChapterId,
            targetProtection,
            logger
        );
        if (target.Action != ArchiveMutationDecision.Proceed)
        {
            failureReason = $"the preserved target was refused: {target.Reason}";
            return false;
        }

        return true;
    }

    private static ArchiveDecision EvaluateDuplicateDeletePath(
        OriginalArchiveIndex index,
        string path,
        int ownerChapterId,
        ArchiveMutationProtectionMode protection,
        ILogger logger
    )
    {
        if (protection != ArchiveMutationProtectionMode.OwnOriginalOrDistinct)
        {
            return index.Evaluate(
                path,
                ownerChapterId,
                operationTargetsOwnOriginal: protection
                    == ArchiveMutationProtectionMode.OwnOriginal,
                logger
            );
        }

        ArchiveDecision own = index.Evaluate(
            path,
            ownerChapterId,
            operationTargetsOwnOriginal: true,
            logger
        );
        if (own.Action == ArchiveMutationDecision.Proceed)
        {
            return own;
        }

        ArchiveDecision distinct = index.Evaluate(
            path,
            ownerChapterId,
            operationTargetsOwnOriginal: false,
            logger
        );
        if (distinct.Action == ArchiveMutationDecision.Proceed)
        {
            return distinct;
        }

        return new ArchiveDecision(
            ArchiveMutationDecision.Refuse,
            $"candidate could not be proven safe ({own.Reason}; {distinct.Reason})"
        );
    }

    /// <summary>
    /// Legacy chapter-gate-only duplicate deletion helper retained only for internal protocol
    /// tests and the injected-operations test seam. No production caller uses it; production
    /// callers must use the library-gated overload so a duplicate original cannot be deleted
    /// without a held library mutation batch, a current versioned snapshot covering the root, and
    /// both paths proven strictly inside that root.
    /// </summary>
    internal static bool TryDeleteDuplicateFile(
        string sourcePath,
        string preservedTargetPath,
        ILogger logger
    )
    {
        if (!CanAcquireGateFor(sourcePath, preservedTargetPath))
        {
            return TryDeleteDuplicateFileCore(
                sourcePath,
                preservedTargetPath,
                logger,
                File.Move,
                File.Delete,
                File.Exists,
                FilesAreByteIdentical
            );
        }

        using IDisposable gate = ChapterArchiveWriteGate.Acquire([sourcePath, preservedTargetPath]);
        return TryDeleteDuplicateFileCore(
            sourcePath,
            preservedTargetPath,
            logger,
            File.Move,
            File.Delete,
            File.Exists,
            FilesAreByteIdentical
        );
    }

    internal static bool TryDeleteDuplicateFile(
        string sourcePath,
        string preservedTargetPath,
        ILogger logger,
        Action<string, string, bool> moveFile,
        Action<string> deleteFile,
        Func<string, bool> fileExists,
        Func<string, string, bool> filesAreByteIdentical
    )
    {
        if (!CanAcquireGateFor(sourcePath, preservedTargetPath))
        {
            return TryDeleteDuplicateFileCore(
                sourcePath,
                preservedTargetPath,
                logger,
                moveFile,
                deleteFile,
                fileExists,
                filesAreByteIdentical
            );
        }

        using IDisposable gate = ChapterArchiveWriteGate.Acquire([sourcePath, preservedTargetPath]);
        return TryDeleteDuplicateFileCore(
            sourcePath,
            preservedTargetPath,
            logger,
            moveFile,
            deleteFile,
            fileExists,
            filesAreByteIdentical
        );
    }

    /// <summary>
    /// Synchronous protocol wrapper for byte-identical duplicate deletion used by the public and
    /// injected-operations duplicate APIs and by <see cref="ArchiveMutationBoundary" />. The caller
    /// must already hold the chapter write gate for both paths (or a covering permit). Delegates to
    /// the shared quarantine/restore core with a byte-identity verifier comparing the candidate
    /// (source before the move, quarantine temp after it) with the preserved target; all callbacks
    /// complete synchronously so this never blocks on an incomplete task.
    /// </summary>
    internal static bool TryDeleteDuplicateFileCore(
        string sourcePath,
        string preservedTargetPath,
        ILogger logger,
        Action<string, string, bool> moveFile,
        Action<string> deleteFile,
        Func<string, bool> fileExists,
        Func<string, string, bool> filesAreByteIdentical,
        Action? beforeFirstWrite = null
    ) =>
        TryDeleteQuarantinedSourceCoreAsync(
                sourcePath,
                preservedTargetPath,
                logger,
                (candidate, _) =>
                    Task.FromResult(
                        (filesAreByteIdentical(candidate, preservedTargetPath), (string?)null)
                    ),
                moveFile,
                deleteFile,
                fileExists,
                QuarantineDeleteProtocolPolicy.Duplicate,
                cancellationToken: default,
                beforeFirstWrite: beforeFirstWrite
            )
            .GetAwaiter()
            .GetResult()
            .Deleted;

    /// <summary>
    /// Injected-operations entry point for the superseded upscaled source deletion protocol: runs
    /// the shared quarantine-then-delete core with the semantic (strong-verification) policy under
    /// the alias-aware chapter write gate when a gate can be acquired for both paths. Tests use this
    /// to exercise the protocol without the production library mutation epoch; production callers
    /// hold the library gate and call the shared core directly through the guarded helper. The
    /// semantic strong verification validates every supported image page structurally (including
    /// its central-directory CRC32) while skipping non-image entries and never performing a full
    /// image decode.
    /// </summary>
    internal static async Task<QuarantineDeleteCoreResult> TryDeleteSupersededUpscaledSourceAsync(
        string sourcePath,
        string preservedTargetPath,
        ILogger logger,
        Action<string, string, bool> moveFile,
        Action<string> deleteFile,
        Func<string, bool> fileExists,
        Func<CancellationToken, Task<(bool Verified, string? Reason)>> verifyPreservedTargetAsync,
        CancellationToken cancellationToken = default,
        Action? afterSourceMoved = null,
        Action? beforeFirstWrite = null
    )
    {
        Task<QuarantineDeleteCoreResult> RunCoreAsync() =>
            TryDeleteQuarantinedSourceCoreAsync(
                sourcePath,
                preservedTargetPath,
                logger,
                (_, verificationCancellationToken) =>
                    verifyPreservedTargetAsync(verificationCancellationToken),
                moveFile,
                deleteFile,
                fileExists,
                QuarantineDeleteProtocolPolicy.SupersededUpscaledSource,
                cancellationToken,
                beforeFirstWrite,
                afterSourceMoved
            );

        if (!CanAcquireGateFor(sourcePath, preservedTargetPath))
        {
            return await RunCoreAsync();
        }

        using IDisposable gate = ChapterArchiveWriteGate.Acquire([sourcePath, preservedTargetPath]);
        return await RunCoreAsync();
    }

    /// <summary>
    /// Shared quarantine-then-delete protocol core for both byte-identical duplicate deletion and
    /// semantic superseded-upscaled deletion. The caller must already hold the chapter write gate
    /// for both paths (or a covering permit) and, for production callers, the library mutation
    /// batch. The source must be proven physically distinct from the preserved target, both entries
    /// must exist, the source directory must be determinable, and
    /// <paramref name="verifyPreservedTargetAsync" /> must verify the preserved target before the
    /// source is moved to a unique non-overwriting <c>.miwu-delete-&lt;guid&gt;.tmp</c> sibling and
    /// again after the move. Only then is the quarantine copy deleted. Never mutates the preserved
    /// target. <paramref name="beforeFirstWrite" /> is invoked exactly once immediately before the
    /// source-to-quarantine move, after every pre-move validation, verification, path and
    /// cancellation check (never on a pre-move refusal/failure/cancellation), so callers can mark
    /// their mutation version starting before any filesystem write. Post-move verification failure,
    /// target disappearance, IO failure or cancellation attempts a non-overwriting restore of the
    /// source; because restore does not overwrite, if the source path exists again or the restore
    /// move fails the quarantine copy stays on disk. On a returned failure that durable artifact is
    /// surfaced in <see cref="QuarantineDeleteCoreResult.RemainingQuarantinePath" />; on the
    /// exception/cancellation paths the core rethrows while leaving the same durable artifact, so
    /// callers must detect and poison their epoch when needed. Generic exceptions after the move
    /// restore first and then fail closed instead of leaving the source moved away.
    /// </summary>
    internal static async Task<QuarantineDeleteCoreResult> TryDeleteQuarantinedSourceCoreAsync(
        string sourcePath,
        string preservedTargetPath,
        ILogger logger,
        Func<
            string,
            CancellationToken,
            Task<(bool Verified, string? Reason)>
        > verifyPreservedTargetAsync,
        Action<string, string, bool> moveFile,
        Action<string> deleteFile,
        Func<string, bool> fileExists,
        QuarantineDeleteProtocolPolicy policy,
        CancellationToken cancellationToken = default,
        Action? beforeFirstWrite = null,
        Action? afterSourceMoved = null
    )
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || string.IsNullOrWhiteSpace(preservedTargetPath))
        {
            policy.LogEmptyPaths(logger, sourcePath, preservedTargetPath);
            return new QuarantineDeleteCoreResult(
                false,
                false,
                policy.EmptyPathsFailureReason(sourcePath, preservedTargetPath)
            );
        }

        bool targetVerified = false;
        string? tempPath = null;
        bool sourceMoved = false;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            PathIdentity identity = ClassifyPathIdentity(sourcePath, preservedTargetPath);
            if (identity != PathIdentity.Different)
            {
                policy.LogIdentityRefusal(logger, sourcePath, preservedTargetPath, identity);
                return new QuarantineDeleteCoreResult(
                    false,
                    false,
                    policy.IdentityFailureReason(sourcePath, preservedTargetPath, identity)
                );
            }

            if (!fileExists(preservedTargetPath))
            {
                policy.LogTargetMissing(logger, sourcePath, preservedTargetPath);
                return new QuarantineDeleteCoreResult(
                    false,
                    false,
                    policy.TargetMissingFailureReason(sourcePath, preservedTargetPath)
                );
            }

            if (!fileExists(sourcePath))
            {
                policy.LogSourceMissing(logger, sourcePath, preservedTargetPath);
                return new QuarantineDeleteCoreResult(
                    false,
                    false,
                    policy.SourceMissingFailureReason(sourcePath, preservedTargetPath)
                );
            }

            async Task<(bool Verified, string? Reason)> VerifyAsync(string candidateSource)
            {
                try
                {
                    (bool verified, string? reason) = await verifyPreservedTargetAsync(
                        candidateSource,
                        cancellationToken
                    );
                    if (verified)
                    {
                        return (true, null);
                    }

                    return (
                        false,
                        string.IsNullOrWhiteSpace(reason)
                            ? policy.FallbackVerifyFailureReason
                            : reason
                    );
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    return (false, policy.VerifyExceptionReason(ex));
                }
            }

            (bool preVerified, string? preReason) = await VerifyAsync(sourcePath);
            if (!preVerified)
            {
                string reason = preReason ?? policy.FallbackVerifyFailureReason;
                policy.LogPreVerifyFailure(logger, sourcePath, preservedTargetPath, reason);
                return new QuarantineDeleteCoreResult(
                    false,
                    false,
                    policy.PreVerifyFailureReason(sourcePath, preservedTargetPath, reason)
                );
            }

            targetVerified = true;

            string? sourceDirectory = Path.GetDirectoryName(sourcePath);
            if (string.IsNullOrEmpty(sourceDirectory) || !Directory.Exists(sourceDirectory))
            {
                string reason = policy.SourceDirectoryFailureReason(sourcePath);
                policy.LogSourceDirectoryFailure(logger, sourcePath, preservedTargetPath, reason);
                return new QuarantineDeleteCoreResult(false, false, reason);
            }

            string candidateTempPath = Path.Combine(
                sourceDirectory,
                $"{TempSiblingPath.DeleteQuarantinePrefix}{Guid.NewGuid():N}.tmp"
            );
            cancellationToken.ThrowIfCancellationRequested();
            beforeFirstWrite?.Invoke();
            moveFile(sourcePath, candidateTempPath, false);
            tempPath = candidateTempPath;
            sourceMoved = true;

            afterSourceMoved?.Invoke();

            // Re-verify the target after moving the source entry: a bind mount or alias could have
            // made the target disappear or change when the source directory entry was moved.
            cancellationToken.ThrowIfCancellationRequested();
            if (!fileExists(preservedTargetPath))
            {
                string reason = policy.PostMoveTargetDisappearedReason;
                bool tempRemains = RestoreQuarantinedSourceAfterFailure(
                    sourcePath,
                    tempPath,
                    preservedTargetPath,
                    reason,
                    logger,
                    moveFile,
                    fileExists,
                    policy
                );
                return new QuarantineDeleteCoreResult(
                    false,
                    false,
                    reason,
                    tempRemains ? tempPath : null
                );
            }

            (bool postVerified, string? postReason) = await VerifyAsync(tempPath);
            if (!postVerified)
            {
                string reason = policy.PostMoveVerifyFailureReason(
                    postReason ?? policy.FallbackVerifyFailureReason
                );
                bool tempRemains = RestoreQuarantinedSourceAfterFailure(
                    sourcePath,
                    tempPath,
                    preservedTargetPath,
                    reason,
                    logger,
                    moveFile,
                    fileExists,
                    policy
                );
                return new QuarantineDeleteCoreResult(
                    false,
                    false,
                    reason,
                    tempRemains ? tempPath : null
                );
            }

            targetVerified = true;
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                deleteFile(tempPath);
            }
            catch (Exception ex)
            {
                string reason = policy.TempDeleteFailureReason(tempPath);
                policy.LogTempDeleteFailure(logger, ex, sourcePath, preservedTargetPath, tempPath);
                return new QuarantineDeleteCoreResult(false, targetVerified, reason, tempPath);
            }

            policy.LogSuccess(logger, sourcePath, preservedTargetPath);
            return new QuarantineDeleteCoreResult(true, targetVerified, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (sourceMoved && tempPath is not null)
            {
                RestoreQuarantinedSourceAfterFailure(
                    sourcePath,
                    tempPath,
                    preservedTargetPath,
                    "the operation was canceled after the source entry was moved",
                    logger,
                    moveFile,
                    fileExists,
                    policy
                );
            }

            throw;
        }
        catch (Exception ex)
        {
            string reason = policy.UnexpectedFailureReason(ex);
            bool tempRemains = false;
            if (sourceMoved && tempPath is not null)
            {
                tempRemains = RestoreQuarantinedSourceAfterFailure(
                    sourcePath,
                    tempPath,
                    preservedTargetPath,
                    reason,
                    logger,
                    moveFile,
                    fileExists,
                    policy
                );
            }
            else
            {
                policy.LogFailureBeforeSourceMoved(
                    logger,
                    ex,
                    sourcePath,
                    preservedTargetPath,
                    tempPath
                );
            }

            if (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(reason, ex, cancellationToken);
            }

            return new QuarantineDeleteCoreResult(
                false,
                targetVerified,
                reason,
                tempRemains ? tempPath : null
            );
        }
    }

    /// <summary>
    /// Non-overwriting restore of a source entry quarantined at <paramref name="tempPath" /> after
    /// a post-move refusal, verification failure, cancellation or generic failure. When the source
    /// path exists again or the restore move throws, the quarantine copy is left in place and logged
    /// with its path; the return value reports whether the durable quarantine copy remains on disk.
    /// Never touches the preserved target.
    /// </summary>
    private static bool RestoreQuarantinedSourceAfterFailure(
        string sourcePath,
        string tempPath,
        string preservedTargetPath,
        string reason,
        ILogger logger,
        Action<string, string, bool> moveFile,
        Func<string, bool> fileExists,
        QuarantineDeleteProtocolPolicy policy
    )
    {
        try
        {
            if (fileExists(sourcePath))
            {
                logger.LogWarning(
                    "Refusing to restore {RestoreSubject} {SourcePath} from {TempLabel} {TempPath} after {Reason} because the source path already exists again; leaving {TempPath} in place for recovery and preserving target {TargetPath}.",
                    policy.RestoreSubject,
                    sourcePath,
                    policy.TempLabel,
                    tempPath,
                    reason,
                    tempPath,
                    preservedTargetPath
                );
                return true;
            }

            moveFile(tempPath, sourcePath, false);
            logger.LogWarning(
                "Restored {RestoreSubject} {SourcePath} from {TempLabel} {TempPath} after {Reason}; preserved target {TargetPath} was left untouched and {RestoreNoDeletionClause}.",
                policy.RestoreSubject,
                sourcePath,
                policy.TempLabel,
                tempPath,
                reason,
                preservedTargetPath,
                policy.RestoreNoDeletionClause
            );
            return false;
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Could not restore {RestoreSubject} {SourcePath} from {TempLabel} {TempPath} after {Reason}; the bytes are preserved at {TempPath} for recovery and target {TargetPath} was left untouched.",
                policy.RestoreSubject,
                sourcePath,
                policy.TempLabel,
                tempPath,
                reason,
                tempPath,
                preservedTargetPath
            );
            return true;
        }
    }

    /// <summary>
    /// Policy describing the protocol wording and failure reasons for a quarantine-then-delete
    /// flow. The duplicate policy retains byte-identity wording; the semantic policy retains
    /// strong-verification wording for superseded upscaled sources.
    /// </summary>
    internal abstract class QuarantineDeleteProtocolPolicy
    {
        public static QuarantineDeleteProtocolPolicy Duplicate { get; } =
            new DuplicateQuarantineDeletePolicy();

        public static QuarantineDeleteProtocolPolicy SupersededUpscaledSource { get; } =
            new SupersededUpscaledQuarantineDeletePolicy();

        public abstract string RestoreSubject { get; }

        public abstract string TempLabel { get; }

        public abstract string RestoreNoDeletionClause { get; }

        public abstract string FallbackVerifyFailureReason { get; }

        public abstract string PostMoveTargetDisappearedReason { get; }

        public abstract void LogEmptyPaths(
            ILogger logger,
            string sourcePath,
            string preservedTargetPath
        );

        public abstract string EmptyPathsFailureReason(
            string sourcePath,
            string preservedTargetPath
        );

        public abstract void LogIdentityRefusal(
            ILogger logger,
            string sourcePath,
            string preservedTargetPath,
            PathIdentity identity
        );

        public abstract string IdentityFailureReason(
            string sourcePath,
            string preservedTargetPath,
            PathIdentity identity
        );

        public abstract void LogTargetMissing(
            ILogger logger,
            string sourcePath,
            string preservedTargetPath
        );

        public abstract string TargetMissingFailureReason(
            string sourcePath,
            string preservedTargetPath
        );

        public abstract void LogSourceMissing(
            ILogger logger,
            string sourcePath,
            string preservedTargetPath
        );

        public abstract string SourceMissingFailureReason(
            string sourcePath,
            string preservedTargetPath
        );

        public abstract string VerifyExceptionReason(Exception exception);

        public abstract void LogPreVerifyFailure(
            ILogger logger,
            string sourcePath,
            string preservedTargetPath,
            string reason
        );

        public abstract string PreVerifyFailureReason(
            string sourcePath,
            string preservedTargetPath,
            string reason
        );

        public abstract string SourceDirectoryFailureReason(string sourcePath);

        public abstract void LogSourceDirectoryFailure(
            ILogger logger,
            string sourcePath,
            string preservedTargetPath,
            string reason
        );

        public abstract string PostMoveVerifyFailureReason(string reason);

        public abstract string TempDeleteFailureReason(string tempPath);

        public abstract void LogTempDeleteFailure(
            ILogger logger,
            Exception exception,
            string sourcePath,
            string preservedTargetPath,
            string tempPath
        );

        public abstract void LogSuccess(
            ILogger logger,
            string sourcePath,
            string preservedTargetPath
        );

        public abstract string UnexpectedFailureReason(Exception exception);

        public abstract void LogFailureBeforeSourceMoved(
            ILogger logger,
            Exception exception,
            string sourcePath,
            string preservedTargetPath,
            string? tempPath
        );
    }

    private sealed class DuplicateQuarantineDeletePolicy : QuarantineDeleteProtocolPolicy
    {
        public override string RestoreSubject => "source";

        public override string TempLabel => "temporary duplicate";

        public override string RestoreNoDeletionClause => "no duplicate was deleted";

        public override string FallbackVerifyFailureReason =>
            "the source is missing, unreadable or not byte-identical to the preserved target";

        public override string PostMoveTargetDisappearedReason =>
            "the preserved target disappeared after moving the source entry (possible path alias or bind mount)";

        public override void LogEmptyPaths(
            ILogger logger,
            string sourcePath,
            string preservedTargetPath
        )
        {
            logger.LogWarning(
                "Refusing to delete a duplicate archive because the source or target path is empty (source: {SourcePath}, target: {TargetPath}).",
                sourcePath,
                preservedTargetPath
            );
        }

        public override string EmptyPathsFailureReason(
            string sourcePath,
            string preservedTargetPath
        ) =>
            $"the source or target path is empty (source: '{sourcePath}', target: '{preservedTargetPath}')";

        public override void LogIdentityRefusal(
            ILogger logger,
            string sourcePath,
            string preservedTargetPath,
            PathIdentity identity
        )
        {
            if (identity == PathIdentity.Same)
            {
                logger.LogWarning(
                    "Refusing to delete source {SourcePath} because it is the same path as the preserved target {TargetPath} or resolves to the same physical file (for example through a symlinked directory or file alias). Preserving both paths.",
                    sourcePath,
                    preservedTargetPath
                );
            }
            else if (identity == PathIdentity.PossibleAlias)
            {
                logger.LogWarning(
                    "Refusing to delete source {SourcePath} because it could not be proven distinct from the preserved target {TargetPath} (possible alias through a case-only path difference). Preserving both paths.",
                    sourcePath,
                    preservedTargetPath
                );
            }
            else
            {
                logger.LogWarning(
                    "Refusing to delete source {SourcePath} because its physical identity could not be verified as distinct from the preserved target {TargetPath} (null, empty, invalid, broken/looping symlink or inaccessible path). Preserving both paths.",
                    sourcePath,
                    preservedTargetPath
                );
            }
        }

        public override string IdentityFailureReason(
            string sourcePath,
            string preservedTargetPath,
            PathIdentity identity
        ) =>
            identity switch
            {
                PathIdentity.Same =>
                    $"the source '{sourcePath}' is the same path as the preserved target '{preservedTargetPath}' or resolves to the same physical file",
                PathIdentity.PossibleAlias =>
                    $"the source '{sourcePath}' could not be proven distinct from the preserved target '{preservedTargetPath}' (possible alias through a case-only path difference)",
                _ =>
                    $"the source '{sourcePath}' could not be verified as physically distinct from the preserved target '{preservedTargetPath}' (null, empty, invalid, broken/looping symlink or inaccessible path)",
            };

        public override void LogTargetMissing(
            ILogger logger,
            string sourcePath,
            string preservedTargetPath
        ) =>
            logger.LogWarning(
                "Refusing to delete source {SourcePath} because the preserved target {TargetPath} does not exist.",
                sourcePath,
                preservedTargetPath
            );

        public override string TargetMissingFailureReason(
            string sourcePath,
            string preservedTargetPath
        ) => $"the preserved target '{preservedTargetPath}' does not exist";

        public override void LogSourceMissing(
            ILogger logger,
            string sourcePath,
            string preservedTargetPath
        ) =>
            logger.LogWarning(
                "Refusing to delete source {SourcePath} because it is missing; preserved target {TargetPath} was left in place.",
                sourcePath,
                preservedTargetPath
            );

        public override string SourceMissingFailureReason(
            string sourcePath,
            string preservedTargetPath
        ) => $"the source '{sourcePath}' does not exist";

        public override string VerifyExceptionReason(Exception exception) =>
            $"the source or preserved target could not be compared byte-for-byte ({exception.GetType().Name}: {exception.Message})";

        public override void LogPreVerifyFailure(
            ILogger logger,
            string sourcePath,
            string preservedTargetPath,
            string reason
        ) =>
            logger.LogWarning(
                "Refusing to delete source {SourcePath} because it is missing, unreadable or not byte-identical to the preserved target {TargetPath}. Preserving both files.",
                sourcePath,
                preservedTargetPath
            );

        public override string PreVerifyFailureReason(
            string sourcePath,
            string preservedTargetPath,
            string reason
        ) => reason;

        public override string SourceDirectoryFailureReason(string sourcePath) =>
            $"the directory of source '{sourcePath}' could not be determined";

        public override void LogSourceDirectoryFailure(
            ILogger logger,
            string sourcePath,
            string preservedTargetPath,
            string reason
        ) =>
            logger.LogWarning(
                "Refusing to delete source {SourcePath} because its directory could not be determined; preserved target {TargetPath} was left in place.",
                sourcePath,
                preservedTargetPath
            );

        public override string PostMoveVerifyFailureReason(string reason) =>
            "the preserved target is no longer byte-identical to the moved source copy";

        public override string TempDeleteFailureReason(string tempPath) =>
            $"could not delete the temporary duplicate copy '{tempPath}' after verifying the preserved target; the bytes remain at '{tempPath}'";

        public override void LogTempDeleteFailure(
            ILogger logger,
            Exception exception,
            string sourcePath,
            string preservedTargetPath,
            string tempPath
        ) =>
            logger.LogWarning(
                exception,
                "Kept existing archive at {TargetPath} but could not delete the temporary duplicate copy {TempPath} of source {SourcePath}; leaving {TempPath} in place for recovery. The source entry was moved so the duplicate no longer sits at {SourcePath}.",
                preservedTargetPath,
                tempPath,
                sourcePath,
                tempPath,
                sourcePath
            );

        public override void LogSuccess(
            ILogger logger,
            string sourcePath,
            string preservedTargetPath
        ) =>
            logger.LogInformation(
                "Kept existing archive at {TargetPath} and removed byte-identical duplicate source {SourcePath}.",
                preservedTargetPath,
                sourcePath
            );

        public override string UnexpectedFailureReason(Exception exception) =>
            $"the duplicate archive deletion failed unexpectedly ({exception.GetType().Name}: {exception.Message})";

        public override void LogFailureBeforeSourceMoved(
            ILogger logger,
            Exception exception,
            string sourcePath,
            string preservedTargetPath,
            string? tempPath
        ) =>
            logger.LogWarning(
                exception,
                "Kept existing archive at {TargetPath} but could not delete byte-identical source {SourcePath}; leaving it in place. No file was overwritten or deleted (temporary path: {TempPath}).",
                preservedTargetPath,
                sourcePath,
                tempPath
            );
    }

    private sealed class SupersededUpscaledQuarantineDeletePolicy : QuarantineDeleteProtocolPolicy
    {
        public override string RestoreSubject => "superseded upscaled source";

        public override string TempLabel => "quarantine copy";

        public override string RestoreNoDeletionClause => "no archive was deleted";

        public override string FallbackVerifyFailureReason =>
            "strong verification of the preserved target failed";

        public override string PostMoveTargetDisappearedReason =>
            "the preserved target disappeared after moving the source entry (possible path alias or bind mount)";

        public override void LogEmptyPaths(
            ILogger logger,
            string sourcePath,
            string preservedTargetPath
        ) =>
            logger.LogWarning(
                "Refusing to delete superseded upscaled source because the source or preserved target path is empty (source: {SourcePath}, target: {TargetPath}).",
                sourcePath,
                preservedTargetPath
            );

        public override string EmptyPathsFailureReason(
            string sourcePath,
            string preservedTargetPath
        ) => "the superseded source or preserved target path is empty";

        public override void LogIdentityRefusal(
            ILogger logger,
            string sourcePath,
            string preservedTargetPath,
            PathIdentity identity
        ) =>
            logger.LogWarning(
                "Refusing to delete superseded upscaled source: {Reason}. Preserving both paths.",
                IdentityFailureReason(sourcePath, preservedTargetPath, identity)
            );

        public override string IdentityFailureReason(
            string sourcePath,
            string preservedTargetPath,
            PathIdentity identity
        ) =>
            identity switch
            {
                PathIdentity.Same =>
                    $"the superseded source '{sourcePath}' is the same path as the preserved target '{preservedTargetPath}' or resolves to the same physical file",
                PathIdentity.PossibleAlias =>
                    $"the superseded source '{sourcePath}' could not be proven distinct from the preserved target '{preservedTargetPath}' (possible alias through a case-only path difference)",
                _ =>
                    $"the superseded source '{sourcePath}' could not be verified as physically distinct from the preserved target '{preservedTargetPath}' (null, empty, invalid, broken/looping symlink or inaccessible path)",
            };

        public override void LogTargetMissing(
            ILogger logger,
            string sourcePath,
            string preservedTargetPath
        ) =>
            logger.LogWarning(
                "Refusing to delete superseded upscaled source {SourcePath}: {Reason}.",
                sourcePath,
                TargetMissingFailureReason(sourcePath, preservedTargetPath)
            );

        public override string TargetMissingFailureReason(
            string sourcePath,
            string preservedTargetPath
        ) => $"the preserved target '{preservedTargetPath}' does not exist";

        public override void LogSourceMissing(
            ILogger logger,
            string sourcePath,
            string preservedTargetPath
        ) =>
            logger.LogWarning(
                "Refusing to delete superseded upscaled source {SourcePath}: {Reason}; preserved target {TargetPath} was left in place.",
                sourcePath,
                SourceMissingFailureReason(sourcePath, preservedTargetPath),
                preservedTargetPath
            );

        public override string SourceMissingFailureReason(
            string sourcePath,
            string preservedTargetPath
        ) => $"the superseded source '{sourcePath}' does not exist";

        public override string VerifyExceptionReason(Exception exception) =>
            $"strong verification of the preserved target threw an unexpected error ({exception.GetType().Name}: {exception.Message})";

        public override void LogPreVerifyFailure(
            ILogger logger,
            string sourcePath,
            string preservedTargetPath,
            string reason
        ) =>
            logger.LogWarning(
                "Refusing to delete superseded upscaled source {SourcePath} because the preserved target {TargetPath} failed strong verification: {Reason}. Preserving both archives.",
                sourcePath,
                preservedTargetPath,
                reason
            );

        public override string PreVerifyFailureReason(
            string sourcePath,
            string preservedTargetPath,
            string reason
        ) => reason;

        public override string SourceDirectoryFailureReason(string sourcePath) =>
            $"the directory of superseded source '{sourcePath}' could not be determined";

        public override void LogSourceDirectoryFailure(
            ILogger logger,
            string sourcePath,
            string preservedTargetPath,
            string reason
        ) =>
            logger.LogWarning(
                "Refusing to delete superseded upscaled source {SourcePath}: {Reason}; preserved target {TargetPath} was left in place.",
                sourcePath,
                reason,
                preservedTargetPath
            );

        public override string PostMoveVerifyFailureReason(string reason) =>
            $"strong verification of the preserved target failed after the source entry was moved: {reason}";

        public override string TempDeleteFailureReason(string tempPath) =>
            $"could not delete the temporary quarantine copy '{tempPath}' after verifying the preserved target; the bytes remain at '{tempPath}'";

        public override void LogTempDeleteFailure(
            ILogger logger,
            Exception exception,
            string sourcePath,
            string preservedTargetPath,
            string tempPath
        ) =>
            logger.LogWarning(
                exception,
                "Kept existing archive at {TargetPath} but could not delete the temporary quarantine copy {TempPath} of superseded source {SourcePath}; leaving {TempPath} in place for recovery. The source entry was moved so the superseded copy no longer sits at {SourcePath}.",
                preservedTargetPath,
                tempPath,
                sourcePath,
                tempPath,
                sourcePath
            );

        public override void LogSuccess(
            ILogger logger,
            string sourcePath,
            string preservedTargetPath
        ) =>
            logger.LogInformation(
                "Kept verified archive at {TargetPath} and removed superseded upscaled source {SourcePath}.",
                preservedTargetPath,
                sourcePath
            );

        public override string UnexpectedFailureReason(Exception exception) =>
            $"the superseded archive deletion failed unexpectedly ({exception.GetType().Name}: {exception.Message})";

        public override void LogFailureBeforeSourceMoved(
            ILogger logger,
            Exception exception,
            string sourcePath,
            string preservedTargetPath,
            string? tempPath
        ) =>
            logger.LogWarning(
                exception,
                "Kept existing archive at {TargetPath} but could not delete superseded upscaled source {SourcePath}; leaving it in place. No file was overwritten or deleted (temporary path: {TempPath}).",
                preservedTargetPath,
                sourcePath,
                tempPath
            );
    }

    /// <summary>
    /// Non-mutating policy check used by scans: decides whether a library's not-upscaled and
    /// upscaled roots are configured, both present and enumerable, and proven to be distinct
    /// directory roots. Never creates, modifies or deletes any file (no bind-mount probe marker).
    /// </summary>
    /// <remarks>
    /// Blank roots return <see cref="ArchiveMutationDecision.Refuse" />; an invalid or unverifiable
    /// path identity returns <see cref="ArchiveMutationDecision.Refuse" />; a missing or unreadable
    /// root returns <see cref="ArchiveMutationDecision.Unavailable" />; only a proven
    /// <see cref="PathIdentity.Different" /> pair with both roots readable returns
    /// <see cref="ArchiveMutationDecision.Proceed" />.
    /// </remarks>
    public static async Task<ArchiveDecision> EvaluateLibraryRootAliasesForScanAsync(
        string? notUpscaledRoot,
        string? upscaledRoot,
        ILogger logger,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        ArchiveDecision? precheck = ValidateRootsBeforeIdentity(
            notUpscaledRoot,
            upscaledRoot,
            logger,
            out string validNotRoot,
            out string validUpscaledRoot
        );
        if (precheck is ArchiveDecision early)
        {
            return early;
        }

        ArchiveDecision? identityDecision = EvaluateRootIdentityPolicy(
            validNotRoot,
            validUpscaledRoot,
            logger
        );
        if (identityDecision is ArchiveDecision refused)
        {
            return refused;
        }

        await Task.CompletedTask;
        return new ArchiveDecision(
            ArchiveMutationDecision.Proceed,
            $"the not-upscaled root '{notUpscaledRoot}' and upscaled root '{upscaledRoot}' resolve to distinct, readable locations"
        );
    }

    /// <summary>
    /// Mutation policy check: validates the configured roots, requires both directories to exist and
    /// be readable/enumerable, refuses any identity other than <see cref="PathIdentity.Different" />,
    /// and verifies with a reversible bind-mount probe that a marker written into
    /// <paramref name="notUpscaledRoot" /> is not visible in <paramref name="upscaledRoot" />.
    /// Missing/inaccessible roots return <see cref="ArchiveMutationDecision.Unavailable" />; any
    /// probe failure refuses (fail closed). The probe marker uses the reserved
    /// <see cref="TempSiblingPath.RootAliasProbePrefix" /> name and is only removed when this probe
    /// created it (or, on the right root, when it holds this probe's exact content).
    /// </summary>
    public static Task<ArchiveDecision> EvaluateLibraryRootAliasesForMutationAsync(
        string? notUpscaledRoot,
        string? upscaledRoot,
        ILogger logger,
        CancellationToken cancellationToken = default
    )
    {
        string markerName =
            $"{TempSiblingPath.RootAliasProbePrefix}{Guid.NewGuid():N}{RootAliasProbeSuffix}";
        byte[] markerContent = Encoding.UTF8.GetBytes($"miwu-root-alias-probe:{Guid.NewGuid():N}");
        return EvaluateLibraryRootAliasesForMutationAsync(
            notUpscaledRoot,
            upscaledRoot,
            logger,
            markerName,
            markerContent,
            cancellationToken
        );
    }

    /// <summary>
    /// Test seam for <see cref="EvaluateLibraryRootAliasesForMutationAsync(string?, string?, ILogger, CancellationToken)" />
    /// with an explicit probe marker name/content, so probe cleanup ownership can be exercised
    /// with a pre-existing right-root marker.
    /// </summary>
    internal static async Task<ArchiveDecision> EvaluateLibraryRootAliasesForMutationAsync(
        string? notUpscaledRoot,
        string? upscaledRoot,
        ILogger logger,
        string markerName,
        byte[] markerContent,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        ArchiveDecision? precheck = ValidateRootsBeforeIdentity(
            notUpscaledRoot,
            upscaledRoot,
            logger,
            out string validNotRoot,
            out string validUpscaledRoot
        );
        if (precheck is ArchiveDecision early)
        {
            return early;
        }

        ArchiveDecision? identityDecision = EvaluateRootIdentityPolicy(
            validNotRoot,
            validUpscaledRoot,
            logger
        );
        if (identityDecision is ArchiveDecision refused)
        {
            return refused;
        }

        // Mutation-time only: reclaim stale root probe markers a crash left directly in either
        // root before creating this probe. A read-only/unreadable root fails the sweep quietly and
        // then fails closed in the probe below, so the sweep can never weaken the decision.
        TrySweepStaleRootAliasProbes(validNotRoot, logger);
        TrySweepStaleRootAliasProbes(validUpscaledRoot, logger);

        return await ProbeRootAliasAsync(
            validNotRoot,
            validUpscaledRoot,
            markerName,
            markerContent,
            logger,
            cancellationToken
        );
    }

    private static void TrySweepStaleRootAliasProbes(string root, ILogger logger)
    {
        try
        {
            TempSiblingPath.SweepStaleRootAliasProbes(root, logger);
        }
        catch (Exception ex)
        {
            logger.LogDebug(
                ex,
                "Could not sweep stale root alias probe markers in {Root}; continuing with the root alias probe.",
                root
            );
        }
    }

    /// <summary>
    /// Existing entry-point policy check used by mutation callers; delegates to
    /// <see cref="EvaluateLibraryRootAliasesForMutationAsync(string?, string?, ILogger, CancellationToken)" />.
    /// Missing directories now report <see cref="ArchiveMutationDecision.Unavailable" /> instead of
    /// <see cref="ArchiveMutationDecision.Proceed" />.
    /// </summary>
    public static Task<ArchiveDecision> EvaluateLibraryRootAliasesAsync(
        string? notUpscaledRoot,
        string? upscaledRoot,
        ILogger logger,
        CancellationToken cancellationToken = default
    ) =>
        EvaluateLibraryRootAliasesForMutationAsync(
            notUpscaledRoot,
            upscaledRoot,
            logger,
            cancellationToken
        );

    private const string RootAliasProbeSuffix = ".tmp";

    private static ArchiveDecision? ValidateRootsBeforeIdentity(
        string? notUpscaledRoot,
        string? upscaledRoot,
        ILogger logger,
        out string validNotUpscaledRoot,
        out string validUpscaledRoot
    )
    {
        validNotUpscaledRoot = string.Empty;
        validUpscaledRoot = string.Empty;

        if (string.IsNullOrWhiteSpace(notUpscaledRoot))
        {
            string reason = "the not-upscaled library root is not configured";
            logger.LogWarning(
                "Refusing library output operation: {Reason} (upscaled root: {UpscaledRoot}).",
                reason,
                upscaledRoot
            );
            return new ArchiveDecision(ArchiveMutationDecision.Refuse, reason);
        }

        if (string.IsNullOrWhiteSpace(upscaledRoot))
        {
            string reason = "the upscaled library root is not configured";
            logger.LogWarning(
                "Refusing library output operation: {Reason} (not-upscaled root: {NotUpscaledRoot}).",
                reason,
                notUpscaledRoot
            );
            return new ArchiveDecision(ArchiveMutationDecision.Refuse, reason);
        }

        if (
            !PhysicalPathResolver.TryNormalizeFullPath(notUpscaledRoot, out validNotUpscaledRoot)
            || !PhysicalPathResolver.TryNormalizeFullPath(upscaledRoot, out validUpscaledRoot)
        )
        {
            string reason =
                $"could not verify whether the not-upscaled root '{notUpscaledRoot}' and upscaled root '{upscaledRoot}' are distinct and do not resolve to the same physical file (invalid path); failing closed as aliased";
            logger.LogWarning("Refusing library output operation: {Reason}.", reason);
            return new ArchiveDecision(ArchiveMutationDecision.Refuse, reason);
        }

        if (!Directory.Exists(validNotUpscaledRoot))
        {
            string reason =
                $"the not-upscaled library root '{notUpscaledRoot}' is unavailable: the directory does not exist or cannot be accessed";
            logger.LogWarning("Refusing library output operation: {Reason}.", reason);
            return new ArchiveDecision(ArchiveMutationDecision.Unavailable, reason);
        }

        if (!Directory.Exists(validUpscaledRoot))
        {
            string reason =
                $"the upscaled library root '{upscaledRoot}' is unavailable: the directory does not exist or cannot be accessed";
            logger.LogWarning("Refusing library output operation: {Reason}.", reason);
            return new ArchiveDecision(ArchiveMutationDecision.Unavailable, reason);
        }

        if (!TryEnumerateTopLevel(validNotUpscaledRoot, out string notRootError))
        {
            string reason =
                $"the not-upscaled library root '{notUpscaledRoot}' is unavailable: the directory could not be enumerated ({notRootError})";
            logger.LogWarning("Refusing library output operation: {Reason}.", reason);
            return new ArchiveDecision(ArchiveMutationDecision.Unavailable, reason);
        }

        if (!TryEnumerateTopLevel(validUpscaledRoot, out string upscaledRootError))
        {
            string reason =
                $"the upscaled library root '{upscaledRoot}' is unavailable: the directory could not be enumerated ({upscaledRootError})";
            logger.LogWarning("Refusing library output operation: {Reason}.", reason);
            return new ArchiveDecision(ArchiveMutationDecision.Unavailable, reason);
        }

        return null;
    }

    private static bool TryEnumerateTopLevel(string root, out string error)
    {
        error = string.Empty;
        try
        {
            using IEnumerator<string> enumerator = Directory
                .EnumerateFileSystemEntries(root)
                .GetEnumerator();
            _ = enumerator.MoveNext();
            return true;
        }
        catch (Exception ex)
        {
            error = $"{ex.GetType().Name}: {ex.Message}";
            return false;
        }
    }

    private static ArchiveDecision? EvaluateRootIdentityPolicy(
        string notUpscaledRoot,
        string upscaledRoot,
        ILogger logger
    )
    {
        PathIdentity identity = ClassifyPathIdentity(notUpscaledRoot, upscaledRoot);
        if (identity == PathIdentity.Same)
        {
            string reason =
                $"the not-upscaled root '{notUpscaledRoot}' and upscaled root '{upscaledRoot}' are the same path or aliased and resolve to the same physical file";
            logger.LogWarning("Refusing library output operation: {Reason}.", reason);
            return new ArchiveDecision(ArchiveMutationDecision.Refuse, reason);
        }

        if (identity == PathIdentity.PossibleAlias)
        {
            string reason =
                $"the not-upscaled root '{notUpscaledRoot}' and upscaled root '{upscaledRoot}' could be aliases (case-only path difference that could not be disproved); failing closed as aliased";
            logger.LogWarning("Refusing library output operation: {Reason}.", reason);
            return new ArchiveDecision(ArchiveMutationDecision.Refuse, reason);
        }

        if (identity == PathIdentity.Unknown)
        {
            string reason =
                $"could not verify whether the not-upscaled root '{notUpscaledRoot}' and upscaled root '{upscaledRoot}' are distinct and do not resolve to the same physical file (invalid, broken/looping symlink or inaccessible path); failing closed as aliased";
            logger.LogWarning("Refusing library output operation: {Reason}.", reason);
            return new ArchiveDecision(ArchiveMutationDecision.Refuse, reason);
        }

        return null;
    }

    private static async Task<ArchiveDecision> ProbeRootAliasAsync(
        string notUpscaledRoot,
        string upscaledRoot,
        string markerName,
        byte[] markerContent,
        ILogger logger,
        CancellationToken cancellationToken
    )
    {
        InternalTestSeams.MutationProbeLog?.Add(markerName);
        string leftMarker = Path.Combine(notUpscaledRoot, markerName);
        string rightMarker = Path.Combine(upscaledRoot, markerName);
        bool leftMarkerCreated = false;
        bool rightMarkerIsOurProbe = false;
        try
        {
            try
            {
                using (
                    var stream = new FileStream(
                        leftMarker,
                        FileMode.CreateNew,
                        FileAccess.Write,
                        FileShare.None
                    )
                )
                {
                    await stream.WriteAsync(markerContent, cancellationToken);
                    await stream.FlushAsync(cancellationToken);
                }

                leftMarkerCreated = true;

                bool rightMarkerVisible = File.Exists(rightMarker);
                if (!rightMarkerVisible)
                {
                    // Enumerating verifies the right root is readable: an inaccessible directory must
                    // fail closed instead of silently looking like a distinct root.
                    rightMarkerVisible = Directory
                        .EnumerateFiles(upscaledRoot, markerName, SearchOption.TopDirectoryOnly)
                        .Any();
                }

                if (rightMarkerVisible)
                {
                    byte[] rightContent = await File.ReadAllBytesAsync(
                        rightMarker,
                        cancellationToken
                    );
                    if (rightContent.AsSpan().SequenceEqual(markerContent))
                    {
                        rightMarkerIsOurProbe = true;
                        string reason =
                            $"the not-upscaled root '{notUpscaledRoot}' and upscaled root '{upscaledRoot}' are aliased: probe marker '{markerName}' written in one root is visible with the same content in the other";
                        logger.LogWarning("Refusing library output operation: {Reason}.", reason);
                        return new ArchiveDecision(ArchiveMutationDecision.Refuse, reason);
                    }

                    string unexpectedReason =
                        $"the not-upscaled root '{notUpscaledRoot}' and upscaled root '{upscaledRoot}' produced an unexpected probe marker '{markerName}' with different content; failing closed as aliased";
                    logger.LogWarning(
                        "Refusing library output operation: {Reason}.",
                        unexpectedReason
                    );
                    return new ArchiveDecision(ArchiveMutationDecision.Refuse, unexpectedReason);
                }

                return new ArchiveDecision(
                    ArchiveMutationDecision.Proceed,
                    $"the not-upscaled root '{notUpscaledRoot}' and upscaled root '{upscaledRoot}' are distinct (bind-mount probe found no alias)"
                );
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                string reason =
                    $"could not probe the not-upscaled root '{notUpscaledRoot}' and upscaled root '{upscaledRoot}' for a bind-mount alias ({ex.Message}); failing closed as aliased";
                logger.LogWarning(ex, "Refusing library output operation: {Reason}.", reason);
                return new ArchiveDecision(ArchiveMutationDecision.Refuse, reason);
            }
        }
        finally
        {
            bool sameMarkerPath = string.Equals(leftMarker, rightMarker, StringComparison.Ordinal);
            if (leftMarkerCreated)
            {
                TryDeleteMarker(leftMarker, logger);
            }

            if (rightMarkerIsOurProbe && !sameMarkerPath && File.Exists(rightMarker))
            {
                TryDeleteMarker(rightMarker, logger);
            }
        }
    }

    private static bool CanAcquireGateFor(string sourcePath, string preservedTargetPath)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || string.IsNullOrWhiteSpace(preservedTargetPath))
        {
            return false;
        }

        return PhysicalPathResolver.TryNormalizeFullPath(sourcePath, out _)
            && PhysicalPathResolver.TryNormalizeFullPath(preservedTargetPath, out _);
    }

    /// <summary>
    /// Containment test over already-resolved physical paths, avoiding a second symlink
    /// resolution of the roots per candidate. Uses the same separator-boundary comparison and
    /// platform casing as <see cref="IsSameOrUnderDirectory" />.
    /// </summary>
    internal static bool IsSameOrUnderResolvedDirectory(
        string? resolvedPath,
        string? resolvedDirectory
    )
    {
        if (string.IsNullOrWhiteSpace(resolvedPath) || string.IsNullOrWhiteSpace(resolvedDirectory))
        {
            return false;
        }

        try
        {
            if (
                !PhysicalPathResolver.TryNormalizeFullPath(resolvedPath, out string fullPath)
                || !PhysicalPathResolver.TryNormalizeFullPath(
                    resolvedDirectory,
                    out string fullDirectory
                )
            )
            {
                return false;
            }

            return IsUnderNormalizedDirectory(fullPath, fullDirectory, allowEqual: true);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsUnderDirectoryCore(string path, string directory, bool allowEqual)
    {
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(directory))
        {
            return false;
        }

        try
        {
            if (
                !TryResolvePhysicalPath(path, out string resolvedPath)
                || !TryResolvePhysicalPath(directory, out string resolvedDirectory)
            )
            {
                return false;
            }

            if (
                !PhysicalPathResolver.TryNormalizeFullPath(resolvedPath, out string fullPath)
                || !PhysicalPathResolver.TryNormalizeFullPath(
                    resolvedDirectory,
                    out string fullDirectory
                )
            )
            {
                return false;
            }

            return IsUnderNormalizedDirectory(fullPath, fullDirectory, allowEqual);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsUnderNormalizedDirectory(
        string fullPath,
        string fullDirectory,
        bool allowEqual
    )
    {
        StringComparison comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        if (string.Equals(fullPath, fullDirectory, comparison))
        {
            return allowEqual;
        }

        string prefix = fullDirectory.EndsWith(Path.DirectorySeparatorChar)
            ? fullDirectory
            : fullDirectory + Path.DirectorySeparatorChar;
        return fullPath.Length > prefix.Length && fullPath.StartsWith(prefix, comparison);
    }

    private static PathIdentity ClassifyCaseOnlyDifference(
        string resolvedLeft,
        string resolvedRight
    )
    {
        if (
            !TrySplitPath(resolvedLeft, out string rootLeft, out string[] leftSegments)
            || !TrySplitPath(resolvedRight, out string rootRight, out string[] rightSegments)
            || leftSegments.Length != rightSegments.Length
            || !string.Equals(rootLeft, rootRight, StringComparison.OrdinalIgnoreCase)
        )
        {
            return PathIdentity.Unknown;
        }

        for (int i = 0; i < leftSegments.Length; i++)
        {
            if (string.Equals(leftSegments[i], rightSegments[i], StringComparison.Ordinal))
            {
                continue;
            }

            if (
                !string.Equals(
                    leftSegments[i],
                    rightSegments[i],
                    StringComparison.OrdinalIgnoreCase
                )
            )
            {
                // The caller only invokes this for an ordinal-ignore-case equal pair; anything
                // else is an inconsistent observation and must fail closed.
                return PathIdentity.Unknown;
            }

            string parentPath = CombineSegments(rootLeft, leftSegments, i);
            bool hasLeftEntry;
            bool hasRightEntry;
            try
            {
                if (!Directory.Exists(parentPath))
                {
                    return PathIdentity.Unknown;
                }

                hasLeftEntry = false;
                hasRightEntry = false;
                foreach (string entry in Directory.EnumerateFileSystemEntries(parentPath))
                {
                    string name = Path.GetFileName(entry);
                    if (string.Equals(name, leftSegments[i], StringComparison.Ordinal))
                    {
                        hasLeftEntry = true;
                    }

                    if (string.Equals(name, rightSegments[i], StringComparison.Ordinal))
                    {
                        hasRightEntry = true;
                    }
                }
            }
            catch
            {
                return PathIdentity.Unknown;
            }

            if (hasLeftEntry && hasRightEntry)
            {
                // Both exact spellings exist as separate directory entries in one accessible
                // directory: two distinct files/directories, never an alias.
                return PathIdentity.Different;
            }

            if (!hasLeftEntry && !hasRightEntry)
            {
                // Case-only difference in an unresolved/absent tail under an accessible parent.
                return PathIdentity.PossibleAlias;
            }

            // Exactly one exact entry exists. Never infer Different from existence disagreement: it
            // is only the same entry when the other spelling also resolves to an existing path (a
            // case-insensitive filesystem); then later components must converge as well.
            string prefixLeft = CombineSegments(rootLeft, leftSegments, i + 1);
            string prefixRight = CombineSegments(rootRight, rightSegments, i + 1);
            bool leftExists = PathExists(prefixLeft);
            bool rightExists = PathExists(prefixRight);
            if (!leftExists || !rightExists)
            {
                return PathIdentity.PossibleAlias;
            }
        }

        return PathIdentity.Same;
    }

    private static bool TrySplitPath(string fullPath, out string root, out string[] segments)
    {
        root = Path.GetPathRoot(fullPath) ?? string.Empty;
        segments = fullPath[root.Length..]
            .Split(
                [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                StringSplitOptions.RemoveEmptyEntries
            );
        return segments.Length > 0;
    }

    private static string CombineSegments(string root, string[] segments, int count)
    {
        string path = root;
        for (int i = 0; i < count; i++)
        {
            path = Path.Combine(path, segments[i]);
        }

        return path.Length == 0 ? Path.DirectorySeparatorChar.ToString() : path;
    }

    private static bool PathExists(string path)
    {
        try
        {
            return File.Exists(path) || Directory.Exists(path);
        }
        catch
        {
            return false;
        }
    }

    private static bool RestoreSourceAfterTargetFailure(
        string sourcePath,
        string tempPath,
        string preservedTargetPath,
        string reason,
        ILogger logger,
        Action<string, string, bool> moveFile,
        Func<string, bool> fileExists
    )
    {
        try
        {
            if (fileExists(sourcePath))
            {
                logger.LogWarning(
                    "Refusing to restore source {SourcePath} from temporary duplicate {TempPath} after {Reason} because the source path already exists again; leaving {TempPath} in place for recovery and preserving target {TargetPath}.",
                    sourcePath,
                    tempPath,
                    reason,
                    tempPath,
                    preservedTargetPath
                );
                return false;
            }

            moveFile(tempPath, sourcePath, false);
            logger.LogWarning(
                "Restored source {SourcePath} from temporary duplicate {TempPath} after {Reason}; preserved target {TargetPath} was left untouched and no duplicate was deleted.",
                sourcePath,
                tempPath,
                reason,
                preservedTargetPath
            );
            return false;
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Could not restore source {SourcePath} from temporary duplicate {TempPath} after {Reason}; the bytes are preserved at {TempPath} for recovery and target {TargetPath} was left untouched.",
                sourcePath,
                tempPath,
                reason,
                tempPath,
                preservedTargetPath
            );
            return false;
        }
    }

    private static void TryDeleteMarker(string markerPath, ILogger logger)
    {
        try
        {
            File.Delete(markerPath);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Could not remove library root alias probe marker {MarkerPath}; remove it manually if it remains.",
                markerPath
            );
        }
    }
}
