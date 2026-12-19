using System.Security;
using System.Text;
using MangaIngestWithUpscaling.Shared.Helpers;
using Microsoft.Extensions.Logging;

namespace MangaIngestWithUpscaling.Helpers;

/// <summary>
/// Three-state result of comparing two paths conservatively. Only <see cref="Different"/> proves
/// that two paths cannot refer to the same file/directory; callers that delete or overwrite must
/// treat <see cref="Same"/> and <see cref="Unknown"/> as unsafe.
/// </summary>
public enum PathIdentity
{
    Same,
    Different,
    Unknown,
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
}

/// <summary>
/// Decision returned by a shared <see cref="ArchiveFileSafety" /> policy check. Callers act on
/// <see cref="Action" /> and include <see cref="Reason" /> in the log/exception they emit.
/// </summary>
public readonly record struct ArchiveDecision(ArchiveMutationDecision Action, string Reason);

/// <summary>
/// Conservative path and byte-identity safety checks shared by rename, integrity recovery and
/// upscale reconciliation. Every helper refuses to treat two paths as distinct files when they may
/// be the same physical file through a symlinked directory or file, and no deletion decision is
/// made on unverifiable bytes.
/// </summary>
public static class ArchiveFileSafety
{
    private const string RootAliasProbePrefix =
        $"{TempSiblingPath.SafetyTempPrefix}root-alias-probe-";
    private const string RootAliasProbeSuffix = ".tmp";
    private const int MaxLinkResolutionSteps = 64;

    /// <summary>
    /// Lexical-only path comparison: normalizes both paths to full paths (trimming trailing
    /// directory separators) and compares case-insensitively on every OS so an uncertain pair is
    /// never treated as distinct. Symlinks are not resolved; use <see cref="PathsEqual"/> for the
    /// conservative resolved comparison. Never throws.
    /// </summary>
    public static bool PathsAreLexicallyEqual(string? left, string? right)
    {
        if (left is null || right is null)
        {
            return left is null && right is null;
        }

        try
        {
            if (
                !TryNormalizeFullPath(left, out string normalizedLeft)
                || !TryNormalizeFullPath(right, out string normalizedRight)
            )
            {
                return false;
            }

            return string.Equals(
                normalizedLeft,
                normalizedRight,
                StringComparison.OrdinalIgnoreCase
            );
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Conservative path comparison: normalizes both paths and resolves symlinks in every existing
    /// path component, then compares case-insensitively on every OS (so a false positive preserves
    /// files rather than risking a deletion). Never throws; invalid paths compare false.
    /// </summary>
    public static bool PathsEqual(string? left, string? right)
    {
        if (left is null || right is null)
        {
            return left is null && right is null;
        }

        if (PathsAreLexicallyEqual(left, right))
        {
            return true;
        }

        try
        {
            if (
                !TryResolvePhysicalPath(left, out string resolvedLeft)
                || !TryResolvePhysicalPath(right, out string resolvedRight)
            )
            {
                return false;
            }

            if (
                !TryNormalizeFullPath(resolvedLeft, out string normalizedLeft)
                || !TryNormalizeFullPath(resolvedRight, out string normalizedRight)
            )
            {
                return false;
            }

            return string.Equals(
                normalizedLeft,
                normalizedRight,
                StringComparison.OrdinalIgnoreCase
            );
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Classifies two paths as <see cref="PathIdentity.Same"/> when their conservative normalized
    /// and link-resolved paths are equal, <see cref="PathIdentity.Different"/> only when both paths
    /// resolve successfully and are conservatively unequal, and <see cref="PathIdentity.Unknown"/>
    /// for null/empty/invalid paths or any resolution failure (broken symlink, loop, inaccessible
    /// component). Never throws.
    /// </summary>
    public static PathIdentity ClassifyPathIdentity(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
        {
            return PathIdentity.Unknown;
        }

        try
        {
            if (PathsAreLexicallyEqual(left, right))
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

            if (
                !TryNormalizeFullPath(resolvedLeft, out string normalizedLeft)
                || !TryNormalizeFullPath(resolvedRight, out string normalizedRight)
            )
            {
                return PathIdentity.Unknown;
            }

            return string.Equals(
                normalizedLeft,
                normalizedRight,
                StringComparison.OrdinalIgnoreCase
            )
                ? PathIdentity.Same
                : PathIdentity.Different;
        }
        catch
        {
            return PathIdentity.Unknown;
        }
    }

    /// <summary>
    /// Returns true only when both paths resolve successfully and are conservatively proven to be
    /// different physical entries. This is the affirmative form of
    /// <see cref="ClassifyPathIdentity"/> for callers that need "definitely distinct" rather than
    /// "possibly the same".
    /// </summary>
    public static bool IsDefinitelyDistinctPhysicalFile(string? left, string? right) =>
        ClassifyPathIdentity(left, right) == PathIdentity.Different;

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
    /// Resolves symlinks in any component of <paramref name="path"/> (including symlinked parent
    /// directories and a symlink as the final file/directory) to a physical path. When the path or
    /// part of it cannot be resolved, the lexically normalised full path is returned instead; this
    /// helper never throws.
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
    /// Attempts to resolve symlinks in every existing component of <paramref name="path"/> to a
    /// normalized physical path. Returns false when the path is empty/invalid, a component cannot
    /// be inspected, or a symlink is broken or loops. Never throws.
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
    /// Returns true when both paths are lexically equal or resolve to the same physical path
    /// through symlinked directories or files. Fails closed: <see cref="PathIdentity.Same"/> and
    /// <see cref="PathIdentity.Unknown"/> both report true so deletion/overwrite callers never act
    /// on an unverifiable identity. Never throws.
    /// </summary>
    public static bool AreSamePhysicalFile(string? left, string? right) =>
        ClassifyPathIdentity(left, right) != PathIdentity.Different;

    /// <summary>
    /// Deletes <paramref name="sourcePath"/> only when its physical identity is proven distinct
    /// from <paramref name="preservedTargetPath"/>, both files exist, and the bytes are identical.
    /// The source is first moved to a fresh unique temporary name in the same directory without
    /// overwriting; the preserved target is then re-verified against that temporary copy before
    /// the temporary entry is deleted. If the target disappeared/changed after the move the source
    /// is restored when possible, otherwise the temporary copy is left in place and logged.
    /// Any refusal or IO error preserves the bytes and returns false.
    /// </summary>
    public static bool TryDeleteDuplicateFile(
        string sourcePath,
        string preservedTargetPath,
        ILogger logger
    ) =>
        TryDeleteDuplicateFile(
            sourcePath,
            preservedTargetPath,
            logger,
            File.Move,
            File.Delete,
            File.Exists,
            FilesAreByteIdentical
        );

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
        if (string.IsNullOrWhiteSpace(sourcePath) || string.IsNullOrWhiteSpace(preservedTargetPath))
        {
            logger.LogWarning(
                "Refusing to delete a duplicate archive because the source or target path is empty (source: {SourcePath}, target: {TargetPath}).",
                sourcePath,
                preservedTargetPath
            );
            return false;
        }

        string? tempPath = null;
        bool sourceMoved = false;
        try
        {
            PathIdentity identity = ClassifyPathIdentity(sourcePath, preservedTargetPath);
            if (identity != PathIdentity.Different)
            {
                if (identity == PathIdentity.Same)
                {
                    logger.LogWarning(
                        "Refusing to delete source {SourcePath} because it is the same path as the preserved target {TargetPath} or resolves to the same physical file (for example through a symlinked directory or file alias). Preserving both paths.",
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

                return false;
            }

            if (!fileExists(preservedTargetPath))
            {
                logger.LogWarning(
                    "Refusing to delete source {SourcePath} because the preserved target {TargetPath} does not exist.",
                    sourcePath,
                    preservedTargetPath
                );
                return false;
            }

            if (!fileExists(sourcePath))
            {
                logger.LogWarning(
                    "Refusing to delete source {SourcePath} because it is missing; preserved target {TargetPath} was left in place.",
                    sourcePath,
                    preservedTargetPath
                );
                return false;
            }

            if (!filesAreByteIdentical(sourcePath, preservedTargetPath))
            {
                logger.LogWarning(
                    "Refusing to delete source {SourcePath} because it is missing, unreadable or not byte-identical to the preserved target {TargetPath}. Preserving both files.",
                    sourcePath,
                    preservedTargetPath
                );
                return false;
            }

            string? sourceDirectory = Path.GetDirectoryName(sourcePath);
            if (string.IsNullOrEmpty(sourceDirectory) || !Directory.Exists(sourceDirectory))
            {
                logger.LogWarning(
                    "Refusing to delete source {SourcePath} because its directory could not be determined; preserved target {TargetPath} was left in place.",
                    sourcePath,
                    preservedTargetPath
                );
                return false;
            }

            string candidateTempPath = Path.Combine(
                sourceDirectory,
                $"{TempSiblingPath.SafetyTempPrefix}delete-{Guid.NewGuid():N}.tmp"
            );
            moveFile(sourcePath, candidateTempPath, false);
            tempPath = candidateTempPath;
            sourceMoved = true;

            // Re-verify the target after moving the source entry: a bind mount or alias could have
            // made the target disappear or change when the source directory entry was moved.
            if (!fileExists(preservedTargetPath))
            {
                return RestoreSourceAfterTargetFailure(
                    sourcePath,
                    tempPath,
                    preservedTargetPath,
                    "the preserved target disappeared after moving the source entry (possible path alias or bind mount)",
                    logger,
                    moveFile,
                    fileExists
                );
            }

            if (!filesAreByteIdentical(tempPath, preservedTargetPath))
            {
                return RestoreSourceAfterTargetFailure(
                    sourcePath,
                    tempPath,
                    preservedTargetPath,
                    "the preserved target is no longer byte-identical to the moved source copy",
                    logger,
                    moveFile,
                    fileExists
                );
            }

            try
            {
                deleteFile(tempPath);
            }
            catch (Exception ex)
            {
                logger.LogWarning(
                    ex,
                    "Kept existing archive at {TargetPath} but could not delete the temporary duplicate copy {TempPath} of source {SourcePath}; leaving {TempPath} in place for recovery. The source entry was moved so the duplicate no longer sits at {SourcePath}.",
                    preservedTargetPath,
                    tempPath,
                    sourcePath,
                    tempPath,
                    sourcePath
                );
                return false;
            }

            logger.LogInformation(
                "Kept existing archive at {TargetPath} and removed byte-identical duplicate source {SourcePath}.",
                preservedTargetPath,
                sourcePath
            );
            return true;
        }
        catch (Exception ex)
        {
            if (sourceMoved && tempPath is not null)
            {
                logger.LogWarning(
                    ex,
                    "Could not complete deletion of byte-identical source {SourcePath} for preserved target {TargetPath}; the source entry now sits at temporary path {TempPath} and was left in place for recovery. No file was overwritten or deleted.",
                    sourcePath,
                    preservedTargetPath,
                    tempPath
                );
            }
            else
            {
                logger.LogWarning(
                    ex,
                    "Kept existing archive at {TargetPath} but could not delete byte-identical source {SourcePath}; leaving it in place. No file was overwritten or deleted (temporary path: {TempPath}).",
                    preservedTargetPath,
                    sourcePath,
                    tempPath
                );
            }

            return false;
        }
    }

    /// <summary>
    /// Central policy check for destructive/output operations that write into a library's
    /// upscaled root: decides whether the not-upscaled and upscaled roots are distinct enough to
    /// proceed. Returns <see cref="ArchiveMutationDecision.Refuse" /> when either root is not
    /// configured, the roots are equal, resolve through symlinks to the same location or the same
    /// physical file, their identity cannot be verified, or a bind-mount probe fails (fail closed).
    /// When both directories exist, a unique hidden marker is created in
    /// <paramref name="notUpscaledRoot"/> and checked for visibility in
    /// <paramref name="upscaledRoot"/>; the marker uses the reserved
    /// <see cref="TempSiblingPath.SafetyTempPrefix" /> and ends in <c>.tmp</c> so recognition and
    /// the stale-temp sweep ignore it, and it is removed from both roots in a finally block.
    /// </summary>
    public static async Task<ArchiveDecision> EvaluateLibraryRootAliasesAsync(
        string? notUpscaledRoot,
        string? upscaledRoot,
        ILogger logger,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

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

        PathIdentity identity = ClassifyPathIdentity(notUpscaledRoot, upscaledRoot);
        if (identity == PathIdentity.Same)
        {
            string reason =
                $"the not-upscaled root '{notUpscaledRoot}' and upscaled root '{upscaledRoot}' are the same path or aliased and resolve to the same physical file";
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

        if (!Directory.Exists(notUpscaledRoot) || !Directory.Exists(upscaledRoot))
        {
            return new ArchiveDecision(
                ArchiveMutationDecision.Proceed,
                $"the not-upscaled root '{notUpscaledRoot}' and upscaled root '{upscaledRoot}' resolve to distinct locations"
            );
        }

        string markerName = $"{RootAliasProbePrefix}{Guid.NewGuid():N}{RootAliasProbeSuffix}";
        string leftMarker = Path.Combine(notUpscaledRoot, markerName);
        string rightMarker = Path.Combine(upscaledRoot, markerName);
        byte[] markerContent = Encoding.UTF8.GetBytes($"miwu-root-alias-probe:{Guid.NewGuid():N}");
        bool leftMarkerCreated = false;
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
            if (leftMarkerCreated || File.Exists(leftMarker))
            {
                TryDeleteMarker(leftMarker, logger);
            }

            if (File.Exists(rightMarker))
            {
                TryDeleteMarker(rightMarker, logger);
            }
        }
    }

    /// <summary>
    /// Boolean wrapper over <see cref="EvaluateLibraryRootAliasesAsync" />. Returns false when
    /// either path is null/empty/whitespace (callers handle invalid configuration) or when both
    /// roots resolve distinctly and at least one directory is missing. Fails closed otherwise:
    /// Same/Unknown identity or any probe failure returns true.
    /// </summary>
    public static async Task<bool> AreLibraryRootsSameOrAliasedAsync(
        string? leftRoot,
        string? rightRoot,
        ILogger logger,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(leftRoot) || string.IsNullOrWhiteSpace(rightRoot))
        {
            return false;
        }

        ArchiveDecision decision = await EvaluateLibraryRootAliasesAsync(
            leftRoot,
            rightRoot,
            logger,
            cancellationToken
        );
        return decision.Action == ArchiveMutationDecision.Refuse;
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
    /// Reads the target of a symlink at <paramref name="path"/> without following it. Returns
    /// false when the component cannot be inspected (permissions, IO error or symlink loop);
    /// missing components are reported as "not a link".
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

    private static bool TryNormalizeFullPath(string path, out string normalized)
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

    private static string TrimPath(string path) =>
        string.IsNullOrEmpty(path) ? path : Path.TrimEndingDirectorySeparator(path);
}
