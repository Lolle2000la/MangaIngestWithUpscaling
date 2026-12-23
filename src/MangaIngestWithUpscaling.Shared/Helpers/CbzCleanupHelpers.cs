using System.IO.Compression;
using MangaIngestWithUpscaling.Shared.Constants;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Testing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace MangaIngestWithUpscaling.Shared.Helpers;

/// <summary>
///     How <see cref="CbzCleanupMutationScope" /> authorizes a destructive CBZ rewrite.
/// </summary>
public enum CbzCleanupMutationMode
{
    /// <summary>
    ///     The rewritten archive must lie strictly under a configured role library root in both its
    ///     normalized lexical path and its symlink-resolved physical path, and the supplied held
    ///     <see cref="LibraryMutationBatch" /> must cover that root and not be disposed.
    /// </summary>
    Library,

    /// <summary>
    ///     The rewritten archive must lie strictly outside every configured normalized library root
    ///     in both its lexical and symlink-resolved physical path (ingest scratch).
    /// </summary>
    ScratchOutsideLibraryRoots,
}

/// <summary>
///     Explicit destructive-cleanup contract for <see cref="CbzCleanupHelpers" />. There is no
///     un-scoped overload: every rewrite must present either a held, root-covering library mutation
///     batch with its library root(s), or the configured library roots for an ingest scratch proof.
///     The helper re-validates the archive path against this contract before acquiring the chapter
///     gate and again after acquiring it, before creating scratch or touching the archive.
/// </summary>
public sealed class CbzCleanupMutationScope
{
    private CbzCleanupMutationScope(
        CbzCleanupMutationMode mode,
        IReadOnlyCollection<string?> libraryRoots,
        LibraryMutationBatch? heldLibraryMutationBatch
    )
    {
        Mode = mode;
        LibraryRoots = libraryRoots;
        HeldLibraryMutationBatch = heldLibraryMutationBatch;
    }

    public CbzCleanupMutationMode Mode { get; }

    public IReadOnlyCollection<string?> LibraryRoots { get; }

    public LibraryMutationBatch? HeldLibraryMutationBatch { get; }

    public static CbzCleanupMutationScope ForLibraryMutation(
        IEnumerable<string?> libraryRoots,
        LibraryMutationBatch heldLibraryMutationBatch
    )
    {
        ArgumentNullException.ThrowIfNull(libraryRoots);
        ArgumentNullException.ThrowIfNull(heldLibraryMutationBatch);
        string?[] roots = libraryRoots.ToArray();
        if (roots.Length == 0)
        {
            throw new ArgumentException(
                "At least one library root is required for a library mutation cleanup scope.",
                nameof(libraryRoots)
            );
        }

        return new CbzCleanupMutationScope(
            CbzCleanupMutationMode.Library,
            roots,
            heldLibraryMutationBatch
        );
    }

    public static CbzCleanupMutationScope ForScratchOutsideLibraryRoots(
        IEnumerable<string?> libraryRoots
    )
    {
        ArgumentNullException.ThrowIfNull(libraryRoots);
        string?[] roots = libraryRoots.ToArray();
        if (roots.Length == 0)
        {
            throw new ArgumentException(
                "At least one library root is required to prove ingest scratch containment.",
                nameof(libraryRoots)
            );
        }

        return new CbzCleanupMutationScope(
            CbzCleanupMutationMode.ScratchOutsideLibraryRoots,
            roots,
            heldLibraryMutationBatch: null
        );
    }
}

/// <summary>
///     The outcome of a batched cleanup removal: which requested names matched an entry and were
///     removed, and which matched no entry. Requested names that were refused before any rewrite
///     also appear in <see cref="Missing" />; both lists follow the request order, and a name
///     appears in at most one of them unless the request itself repeated it.
/// </summary>
public sealed record CbzCleanupRemovalOutcome(
    IReadOnlyList<string> Removed,
    IReadOnlyList<string> Missing
);

/// <summary>
///     Destructive CBZ entry cleanup helpers. Every destructive overload requires an explicit
///     <see cref="CbzCleanupMutationScope" /> proving either a held, root-covering library mutation
///     batch with both lexical and symlink-resolved containment, or ingest scratch strictly outside
///     every configured library root. Callers cannot opt out of the contract.
/// </summary>
public static class CbzCleanupHelpers
{
    /// <summary>
    ///     Removes a specific image by name from a CBZ archive.
    ///     Returns true if the image was found and removed. The explicit
    ///     <paramref name="mutationScope" /> must prove the archive is inside a held library
    ///     mutation root or is ingest scratch strictly outside every configured library root.
    /// </summary>
    public static async Task<bool> TryRemoveImageByNameAsync(
        string cbzPath,
        string imageName,
        IFileSystem fileSystem,
        CbzCleanupMutationScope mutationScope,
        ILogger? logger = null
    )
    {
        try
        {
            if (!TryValidateMutationScope(cbzPath, mutationScope, out string? scopeFailure))
            {
                logger?.LogWarning(
                    "Refusing to remove image {ImageName} from {Cbz}: {Reason}",
                    imageName,
                    cbzPath,
                    scopeFailure
                );
                return false;
            }

            if (!File.Exists(cbzPath))
                return false;

            return await RewriteThroughSiblingCopyAsync(
                cbzPath,
                fileSystem,
                logger,
                mutationScope,
                archive =>
                {
                    ZipArchiveEntry? entry = FindEntryByName(archive, imageName);
                    if (entry == null)
                    {
                        logger?.LogWarning(
                            "Image {ImageName} not found in {Cbz}",
                            imageName,
                            cbzPath
                        );
                        return false;
                    }

                    logger?.LogInformation(
                        "Removing matching image from {Cbz}: {EntryFullName}",
                        cbzPath,
                        entry.FullName
                    );
                    entry.Delete();
                    return true;
                }
            );
        }
        catch (Exception ex)
        {
            logger?.LogError(
                ex,
                "Failed to remove image {ImageName} from {Cbz}",
                imageName,
                cbzPath
            );
            return false;
        }
    }

    /// <summary>
    ///     Removes every requested image by name from a CBZ archive with a single scratch copy,
    ///     zip rewrite and atomic publish instead of one rewrite per image. Returns which requested
    ///     names were removed and which matched no entry. The explicit
    ///     <paramref name="mutationScope" /> must prove the archive is inside a held library
    ///     mutation root or is ingest scratch strictly outside every configured library root; the
    ///     proof is validated before the chapter gate and re-validated after acquiring it, exactly
    ///     as for <see cref="TryRemoveImageByNameAsync" />. A batch in which no requested entry was
    ///     found publishes nothing and never marks a held library mutation batch.
    /// </summary>
    public static async Task<CbzCleanupRemovalOutcome> RemoveImagesByNameAsync(
        string cbzPath,
        IReadOnlyCollection<string> imageNames,
        IFileSystem fileSystem,
        CbzCleanupMutationScope mutationScope,
        ILogger? logger = null
    )
    {
        ArgumentNullException.ThrowIfNull(imageNames);
        string[] names = imageNames.ToArray();
        if (names.Length == 0)
        {
            return new CbzCleanupRemovalOutcome([], []);
        }

        try
        {
            if (!TryValidateMutationScope(cbzPath, mutationScope, out string? scopeFailure))
            {
                foreach (string imageName in names)
                {
                    logger?.LogWarning(
                        "Refusing to remove image {ImageName} from {Cbz}: {Reason}",
                        imageName,
                        cbzPath,
                        scopeFailure
                    );
                }

                return new CbzCleanupRemovalOutcome([], names);
            }

            if (!File.Exists(cbzPath))
                return new CbzCleanupRemovalOutcome([], names);

            var removed = new List<string>();
            var missing = new List<string>();
            bool changed = await RewriteThroughSiblingCopyAsync(
                cbzPath,
                fileSystem,
                logger,
                mutationScope,
                archive =>
                {
                    foreach (string imageName in names)
                    {
                        ZipArchiveEntry? entry = FindEntryByName(archive, imageName);
                        if (entry == null)
                        {
                            logger?.LogWarning(
                                "Image {ImageName} not found in {Cbz}",
                                imageName,
                                cbzPath
                            );
                            missing.Add(imageName);
                            continue;
                        }

                        logger?.LogInformation(
                            "Removing matching image from {Cbz}: {EntryFullName}",
                            cbzPath,
                            entry.FullName
                        );
                        entry.Delete();
                        removed.Add(imageName);
                    }

                    return removed.Count > 0;
                }
            );

            if (changed || removed.Count > 0 || missing.Count > 0)
            {
                return new CbzCleanupRemovalOutcome(removed, missing);
            }

            // The rewrite refused after acquiring the chapter gate (a scope re-validation race):
            // the mutate callback never ran, so no requested name matched.
            return new CbzCleanupRemovalOutcome([], names);
        }
        catch (Exception ex)
        {
            foreach (string imageName in names)
            {
                logger?.LogError(
                    ex,
                    "Failed to remove image {ImageName} from {Cbz}",
                    imageName,
                    cbzPath
                );
            }

            return new CbzCleanupRemovalOutcome([], names);
        }
    }

    /// <summary>
    ///     Removes a specific image by base name (without extension) from a CBZ archive.
    ///     This is useful when the file extension might have changed after processing (e.g., upscaling).
    ///     Returns true if the image was found and removed. The explicit
    ///     <paramref name="mutationScope" /> must prove the archive is inside a held library
    ///     mutation root or is ingest scratch strictly outside every configured library root.
    /// </summary>
    public static async Task<bool> TryRemoveImageByBaseNameAsync(
        string cbzPath,
        string imageName,
        IFileSystem fileSystem,
        CbzCleanupMutationScope mutationScope,
        ILogger? logger = null
    )
    {
        try
        {
            if (!TryValidateMutationScope(cbzPath, mutationScope, out string? scopeFailure))
            {
                logger?.LogWarning(
                    "Refusing to remove image with base name {BaseImageName} from {Cbz}: {Reason}",
                    Path.GetFileNameWithoutExtension(imageName),
                    cbzPath,
                    scopeFailure
                );
                return false;
            }

            if (!File.Exists(cbzPath))
                return false;

            return await RewriteThroughSiblingCopyAsync(
                cbzPath,
                fileSystem,
                logger,
                mutationScope,
                archive =>
                {
                    ZipArchiveEntry? entry = FindEntryByBaseName(archive, imageName);
                    if (entry == null)
                    {
                        logger?.LogWarning(
                            "Image with base name {BaseImageName} not found in {Cbz}",
                            Path.GetFileNameWithoutExtension(imageName),
                            cbzPath
                        );
                        return false;
                    }

                    logger?.LogInformation(
                        "Removing matching image by base name from {Cbz}: {EntryFullName} (original: {OriginalName})",
                        cbzPath,
                        entry.FullName,
                        imageName
                    );
                    entry.Delete();
                    return true;
                }
            );
        }
        catch (Exception ex)
        {
            logger?.LogError(
                ex,
                "Failed to remove image with base name {BaseImageName} from {Cbz}",
                Path.GetFileNameWithoutExtension(imageName),
                cbzPath
            );
            return false;
        }
    }

    /// <summary>
    ///     Removes every requested image by base name (without extension) from a CBZ archive with a
    ///     single scratch copy, zip rewrite and atomic publish instead of one rewrite per image.
    ///     This is useful when the file extension might have changed after processing (e.g.,
    ///     upscaling). Returns which requested names were removed and which matched no entry. The
    ///     explicit <paramref name="mutationScope" /> must prove the archive is inside a held
    ///     library mutation root or is ingest scratch strictly outside every configured library
    ///     root; the proof is validated before the chapter gate and re-validated after acquiring
    ///     it, exactly as for <see cref="TryRemoveImageByBaseNameAsync" />. A batch in which no
    ///     requested entry was found publishes nothing and never marks a held library mutation
    ///     batch.
    /// </summary>
    public static async Task<CbzCleanupRemovalOutcome> RemoveImagesByBaseNameAsync(
        string cbzPath,
        IReadOnlyCollection<string> imageNames,
        IFileSystem fileSystem,
        CbzCleanupMutationScope mutationScope,
        ILogger? logger = null
    )
    {
        ArgumentNullException.ThrowIfNull(imageNames);
        string[] names = imageNames.ToArray();
        if (names.Length == 0)
        {
            return new CbzCleanupRemovalOutcome([], []);
        }

        try
        {
            if (!TryValidateMutationScope(cbzPath, mutationScope, out string? scopeFailure))
            {
                foreach (string imageName in names)
                {
                    logger?.LogWarning(
                        "Refusing to remove image with base name {BaseImageName} from {Cbz}: {Reason}",
                        Path.GetFileNameWithoutExtension(imageName),
                        cbzPath,
                        scopeFailure
                    );
                }

                return new CbzCleanupRemovalOutcome([], names);
            }

            if (!File.Exists(cbzPath))
                return new CbzCleanupRemovalOutcome([], names);

            var removed = new List<string>();
            var missing = new List<string>();
            bool changed = await RewriteThroughSiblingCopyAsync(
                cbzPath,
                fileSystem,
                logger,
                mutationScope,
                archive =>
                {
                    foreach (string imageName in names)
                    {
                        ZipArchiveEntry? entry = FindEntryByBaseName(archive, imageName);
                        if (entry == null)
                        {
                            logger?.LogWarning(
                                "Image with base name {BaseImageName} not found in {Cbz}",
                                Path.GetFileNameWithoutExtension(imageName),
                                cbzPath
                            );
                            missing.Add(imageName);
                            continue;
                        }

                        logger?.LogInformation(
                            "Removing matching image by base name from {Cbz}: {EntryFullName} (original: {OriginalName})",
                            cbzPath,
                            entry.FullName,
                            imageName
                        );
                        entry.Delete();
                        removed.Add(imageName);
                    }

                    return removed.Count > 0;
                }
            );

            if (changed || removed.Count > 0 || missing.Count > 0)
            {
                return new CbzCleanupRemovalOutcome(removed, missing);
            }

            // The rewrite refused after acquiring the chapter gate (a scope re-validation race):
            // the mutate callback never ran, so no requested name matched.
            return new CbzCleanupRemovalOutcome([], names);
        }
        catch (Exception ex)
        {
            foreach (string imageName in names)
            {
                logger?.LogError(
                    ex,
                    "Failed to remove image with base name {BaseImageName} from {Cbz}",
                    Path.GetFileNameWithoutExtension(imageName),
                    cbzPath
                );
            }

            return new CbzCleanupRemovalOutcome([], names);
        }
    }

    /// <summary>
    ///     Applies <paramref name="mutate" /> to a scratch copy of the chapter outside the library,
    ///     then builds a replacement beside the chapter and publishes it with a rename, so a reader
    ///     never sees the archive mid-rewrite. Returns false, publishing nothing, when
    ///     <paramref name="mutate" /> removes nothing; in that case no library sibling temp or stale
    ///     temp sweep happens and a held <see cref="CbzCleanupMutationScope.HeldLibraryMutationBatch" />
    ///     is never marked.
    /// </summary>
    /// <remarks>
    ///     <see cref="AtomicFileReplacement" /> provides the stale-temp sweep for this directory and
    ///     the <paramref name="fileSystem" /> publish (configured owner, else the copying process's
    ///     uid/gid); the gate serialises in-process rewrites of the same chapter, which a copy-rename
    ///     publish does not do by itself. Scratch work happens in the system temp directory outside
    ///     the library, so it needs no library mutation version; a held batch is marked only
    ///     immediately before the first sibling replacement write in the library. The scope is
    ///     re-validated after acquiring the chapter gate so a path change, alias or disposed/wrong
    ///     batch while waiting fails before any scratch or library write.
    /// </remarks>
    private static async Task<bool> RewriteThroughSiblingCopyAsync(
        string cbzPath,
        IFileSystem fileSystem,
        ILogger? logger,
        CbzCleanupMutationScope mutationScope,
        Func<ZipArchive, bool> mutate
    )
    {
        using IDisposable chapterLock = await ChapterArchiveWriteGate.AcquireAsync(cbzPath);
        ILogger effectiveLogger = logger ?? NullLogger.Instance;
        if (!TryValidateMutationScope(cbzPath, mutationScope, out string? scopeFailure))
        {
            effectiveLogger.LogWarning(
                "Refusing destructive image-filter cleanup of archive {Cbz} after acquiring the chapter gate: {Reason}. No scratch or library archive write was started.",
                cbzPath,
                scopeFailure
            );
            return false;
        }

        string scratchDirectory = Path.Combine(
            Path.GetTempPath(),
            $"miwu-cbz-cleanup-{Guid.NewGuid():N}"
        );
        DirectoryPermissions.CreateDirectoryRestricted(scratchDirectory, effectiveLogger);
        SharedTestSeams.ScratchDirectoryObserver?.Invoke(scratchDirectory);
        string scratchPath = Path.Combine(scratchDirectory, "chapter.tmp");
        try
        {
            File.Copy(cbzPath, scratchPath);
            bool changed;
            await using (
                ZipArchive archive = await ZipFile.OpenAsync(scratchPath, ZipArchiveMode.Update)
            )
            {
                changed = mutate(archive);
            }

            if (!changed)
            {
                return false;
            }

            // Scratch work outside the library is finished; the first library write is about to
            // start (stale-temp sweep, sibling copy and publish). Mark a held batch here so a
            // partial failure publishes the mutation version while the gate is still held.
            mutationScope.HeldLibraryMutationBatch?.MarkMutationStarting();
            using AtomicFileReplacement replacement = AtomicFileReplacement.Begin(
                cbzPath,
                "cleanup",
                effectiveLogger
            );
            File.Copy(scratchPath, replacement.TempPath);
            replacement.Commit(fileSystem);
            return true;
        }
        finally
        {
            try
            {
                if (Directory.Exists(scratchDirectory))
                {
                    Directory.Delete(scratchDirectory, recursive: true);
                }
            }
            catch (Exception ex)
            {
                effectiveLogger.LogWarning(
                    ex,
                    "Failed to delete scratch cleanup directory {ScratchDirectory}.",
                    scratchDirectory
                );
            }
        }
    }

    private static ZipArchiveEntry? FindEntryByName(ZipArchive archive, string imageName)
    {
        ZipArchiveEntry? entry = archive.GetEntry(imageName);
        if (entry != null)
        {
            return entry;
        }

        // Try to find by name without path
        string nameOnly = Path.GetFileName(imageName);
        return archive.Entries.FirstOrDefault(e => Path.GetFileName(e.FullName) == nameOnly);
    }

    private static ZipArchiveEntry? FindEntryByBaseName(ZipArchive archive, string imageName)
    {
        // Get the base name without extension from the original image
        string baseNameWithoutExt = Path.GetFileNameWithoutExtension(imageName);
        string? directoryName = Path.GetDirectoryName(imageName);

        // Find an image entry that matches the base name but potentially has a different extension
        ZipArchiveEntry? entry = archive
            .Entries.Where(e => !string.IsNullOrEmpty(e.Name)) // skip directories
            .Where(e => ImageConstants.IsSupportedImageExtension(Path.GetExtension(e.FullName)))
            .FirstOrDefault(e =>
            {
                string entryBaseName = Path.GetFileNameWithoutExtension(e.FullName);
                string? entryDirectory = Path.GetDirectoryName(e.FullName);

                // Match both the base name and directory path
                return string.Equals(
                        entryBaseName,
                        baseNameWithoutExt,
                        StringComparison.OrdinalIgnoreCase
                    )
                    && string.Equals(
                        entryDirectory,
                        directoryName,
                        StringComparison.OrdinalIgnoreCase
                    );
            });

        if (entry != null)
        {
            return entry;
        }

        // Fallback: try to find by base name only (ignore directory structure)
        return archive
            .Entries.Where(e => !string.IsNullOrEmpty(e.Name))
            .Where(e => ImageConstants.IsSupportedImageExtension(Path.GetExtension(e.FullName)))
            .FirstOrDefault(e =>
                string.Equals(
                    Path.GetFileNameWithoutExtension(e.FullName),
                    baseNameWithoutExt,
                    StringComparison.OrdinalIgnoreCase
                )
            );
    }

    private static bool TryValidateMutationScope(
        string cbzPath,
        CbzCleanupMutationScope mutationScope,
        out string? failureReason
    )
    {
        failureReason = null;
        if (string.IsNullOrWhiteSpace(cbzPath))
        {
            failureReason = "the archive path is empty";
            return false;
        }

        if (
            !PhysicalPathResolver.TryNormalizeFullPath(cbzPath, out string normalizedTarget)
            || !PhysicalPathResolver.TryResolvePhysicalPath(cbzPath, out string resolvedTarget)
        )
        {
            failureReason =
                $"the archive path '{cbzPath}' could not be normalized and symlink-resolved";
            return false;
        }

        if (mutationScope.Mode == CbzCleanupMutationMode.Library)
        {
            LibraryMutationBatch? batch = mutationScope.HeldLibraryMutationBatch;
            if (batch is null || batch.IsDisposed)
            {
                failureReason =
                    "a live held library mutation batch is required for a library cleanup rewrite";
                return false;
            }

            bool contained = false;
            foreach (string? root in mutationScope.LibraryRoots)
            {
                if (
                    string.IsNullOrWhiteSpace(root)
                    || !PhysicalPathResolver.TryNormalizeFullPath(root, out string normalizedRoot)
                    || !PhysicalPathResolver.TryResolvePhysicalPath(root, out string resolvedRoot)
                )
                {
                    failureReason =
                        $"library root '{root}' could not be normalized and symlink-resolved";
                    return false;
                }

                if (!batch.Covers(root))
                {
                    failureReason =
                        $"the held library mutation batch does not cover library root '{root}'";
                    return false;
                }

                if (
                    IsStrictlyUnderNormalizedDirectory(normalizedTarget, normalizedRoot)
                    && IsStrictlyUnderNormalizedDirectory(resolvedTarget, resolvedRoot)
                )
                {
                    contained = true;
                }
            }

            if (!contained)
            {
                failureReason =
                    $"the archive path '{cbzPath}' is not strictly under a scope library root in both its normalized lexical path and its symlink-resolved physical path";
                return false;
            }

            return true;
        }

        foreach (string? root in mutationScope.LibraryRoots)
        {
            if (
                string.IsNullOrWhiteSpace(root)
                || !PhysicalPathResolver.TryNormalizeFullPath(root, out string normalizedRoot)
                || !PhysicalPathResolver.TryResolvePhysicalPath(root, out string resolvedRoot)
            )
            {
                failureReason =
                    $"library root '{root}' could not be normalized and symlink-resolved, so ingest scratch containment cannot be proven";
                return false;
            }

            if (
                IsSameOrUnderNormalizedDirectory(normalizedTarget, normalizedRoot)
                || IsSameOrUnderNormalizedDirectory(resolvedTarget, resolvedRoot)
            )
            {
                failureReason =
                    $"the archive path '{cbzPath}' lies inside library root '{root}' in its normalized lexical path or its symlink-resolved physical path";
                return false;
            }
        }

        return true;
    }

    private static bool IsStrictlyUnderNormalizedDirectory(string path, string directory) =>
        IsUnderNormalizedDirectory(path, directory, allowEqual: false);

    private static bool IsSameOrUnderNormalizedDirectory(string path, string directory) =>
        IsUnderNormalizedDirectory(path, directory, allowEqual: true);

    private static bool IsUnderNormalizedDirectory(string path, string directory, bool allowEqual)
    {
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(directory))
        {
            return false;
        }

        try
        {
            if (
                !PhysicalPathResolver.TryNormalizeFullPath(path, out string normalizedPath)
                || !PhysicalPathResolver.TryNormalizeFullPath(
                    directory,
                    out string normalizedDirectory
                )
            )
            {
                return false;
            }

            StringComparison comparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            if (string.Equals(normalizedPath, normalizedDirectory, comparison))
            {
                return allowEqual;
            }

            string prefix = normalizedDirectory.EndsWith(Path.DirectorySeparatorChar)
                ? normalizedDirectory
                : normalizedDirectory + Path.DirectorySeparatorChar;
            return normalizedPath.Length > prefix.Length
                && normalizedPath.StartsWith(prefix, comparison);
        }
        catch
        {
            return false;
        }
    }
}
