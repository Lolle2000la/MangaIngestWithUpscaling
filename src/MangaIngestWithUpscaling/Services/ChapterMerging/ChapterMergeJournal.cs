using System.Text.Json;
using System.Text.Json.Serialization;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;

namespace MangaIngestWithUpscaling.Services.ChapterMerging;

public enum ChapterMergeJournalKind
{
    Merge,
    Revert,
}

public enum ChapterMergeJournalPhase
{
    Prepared,
    TargetBackedUp,
    Published,
    DbCommitted,
    Cleanup,
    Completed,
}

public sealed class ChapterMergeJournalConsumedFile
{
    public string FullPath { get; set; } = string.Empty;

    /// <summary>
    ///     Renamed member identity relative path recorded on the resulting part. For an ingest
    ///     candidate whose rename rule changes the file name this differs from the source file name.
    /// </summary>
    public string? RelativePath { get; set; }

    /// <summary>
    ///     Original relative path of the consumed source file under its configured root. Recorded
    ///     for new journals so rename rules that change the file name still bind the exact source
    ///     file; legacy journal entries without it fall back to matching the source file name.
    /// </summary>
    public string? SourceRelativePath { get; set; }
    public string? ContentHash { get; set; }
    public int? ChapterId { get; set; }
    public bool? IsUpscaled { get; set; }
    public string? Role { get; set; }
}

public sealed class ChapterMergeJournalUpscaledFiles
{
    public bool TargetPreExisted { get; set; }
    public string? TargetFullPath { get; set; }
    public string? BackupPath { get; set; }
    public string? StagingTempPath { get; set; }
    public string? TargetPreHash { get; set; }
    public string? TargetPostHash { get; set; }
    public List<ChapterMergeJournalConsumedFile> ConsumedFiles { get; set; } = [];
}

/// <summary>
///     Revert-specific journal state. A revert's top-level target is the merged archive being
///     consumed; <see cref="RestoredParts" /> and <see cref="RestoredUpscaledParts" /> are files
///     published by the revert attempt that must be removed on rollback (before the database commit)
///     and preserved on forward cleanup (after the database commit).
/// </summary>
public sealed class ChapterMergeJournalRevertFiles
{
    public List<ChapterMergeJournalConsumedFile> RestoredParts { get; set; } = [];
    public List<ChapterMergeJournalConsumedFile> RestoredUpscaledParts { get; set; } = [];
    public List<string> StagingTempPaths { get; set; } = [];
    public string? UpscaledMergedArchivePath { get; set; }
    public string? UpscaledMergedArchiveHash { get; set; }

    /// <summary>
    ///     Revert: content hash of the restored original part that took the merged archive's own path
    ///     (a base-in-place merge). Non-null means the merged archive was moved to the top-level
    ///     <see cref="ChapterMergeJournalRecord.BackupPath" /> and replaced by that part: rollback
    ///     restores the backup, forward cleanup treats the restored part as authoritative and deletes
    ///     the backup instead of the target.
    /// </summary>
    public string? RestoredInPlacePartHash { get; set; }

    /// <summary>
    ///     Revert: backup path of the upscaled merged archive that was replaced in place by its
    ///     restored upscaled original part.
    /// </summary>
    public string? UpscaledMergedArchiveBackupPath { get; set; }

    /// <summary>
    ///     Revert: content hash of the restored upscaled original part that took the upscaled merged
    ///     archive's own path; see <see cref="RestoredInPlacePartHash" />.
    /// </summary>
    public string? UpscaledRestoredInPlacePartHash { get; set; }
}

/// <summary>
///     Post-commit work recorded before the database save so crash recovery does not silently
///     finalize a committed operation while required follow-up work (task scheduling, upscaler
///     metadata writes, preserved upscaled archives) is still outstanding.
/// </summary>
public sealed class ChapterMergeJournalPostCommitActions
{
    /// <summary>Merge: a full upscale task must be queued for the merged target chapter.</summary>
    public bool RequiresFullUpscale { get; set; }

    /// <summary>Revert: keep the recorded upscaled merged archive instead of deleting it.</summary>
    public bool PreserveUpscaledMergedArchive { get; set; }

    /// <summary>Revert: keep the merged archive instead of deleting it.</summary>
    public bool PreserveMergedArchive { get; set; }

    /// <summary>
    ///     Revert: the post-commit boundary delete refused to remove the merged archive. Recovery must
    ///     never retry a raw delete of a merged archive recorded as refused.
    /// </summary>
    public bool MergedArchiveDeleteRefused { get; set; }

    /// <summary>Revert: why the merged archive boundary delete was refused, when it was.</summary>
    public string? MergedArchiveDeleteRefusalReason { get; set; }

    /// <summary>Revert: upscaler profile used for post-commit metadata and task scheduling.</summary>
    public int? UpscalerProfileId { get; set; }

    /// <summary>Revert: upscaled part paths that still need an upscaler.json write.</summary>
    public List<string> UpscalerMetadataPaths { get; set; } = [];

    /// <summary>Revert: restored part file names that still need an individual upscale task.</summary>
    public List<string> MissingUpscalePartFileNames { get; set; } = [];
}

public sealed class ChapterMergeJournalRecord
{
    public int SchemaVersion { get; set; } = ChapterMergeJournal.CurrentSchemaVersion;
    public string OperationId { get; set; } = string.Empty;
    public ChapterMergeJournalKind Kind { get; set; } = ChapterMergeJournalKind.Merge;
    public int? LibraryId { get; set; }
    public int? MangaId { get; set; }
    public int? TargetChapterId { get; set; }
    public string? LibraryRoot { get; set; }

    /// <summary>
    ///     Additional source roots (for example configured ingest paths) that consumed input files
    ///     may live under. Targets, backups and staging temps always live under <see cref="LibraryRoot" />.
    /// </summary>
    public List<string>? AdditionalRoots { get; set; }
    public string? UpscaledLibraryRoot { get; set; }
    public string TargetFullPath { get; set; } = string.Empty;
    public string? TargetRelativePath { get; set; }
    public bool TargetPreExisted { get; set; }
    public string? BackupPath { get; set; }
    public string? StagingTempPath { get; set; }
    public string? TargetPreHash { get; set; }
    public string? TargetPostHash { get; set; }
    public int ExpectedPageCount { get; set; }
    public List<string> ExpectedPageNames { get; set; } = [];
    public List<OriginalChapterPart>? ResultingOriginalParts { get; set; }
    public List<ChapterMergeJournalConsumedFile> ConsumedFiles { get; set; } = [];
    public ChapterMergeJournalUpscaledFiles? Upscaled { get; set; }
    public ChapterMergeJournalRevertFiles? Revert { get; set; }
    public ChapterMergeJournalPostCommitActions? PostCommit { get; set; }

    /// <summary>
    ///     Destination directories created by staging before publish (shallowest first). Additive and
    ///     nullable so journals written before this field remain readable (treated as no recorded
    ///     directories). Recovery removes these only when they are still empty after a published
    ///     target was deleted on rollback; a successful publish keeps them because they hold the target.
    /// </summary>
    public List<string>? CreatedDirectories { get; set; }

    public ChapterMergeJournalPhase Phase { get; set; } = ChapterMergeJournalPhase.Prepared;
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
    public string? Error { get; set; }
}

public enum ChapterMergeJournalReadStatus
{
    Missing,
    Valid,
    Malformed,
    Foreign,
}

public sealed record ChapterMergeJournalReadResult(
    ChapterMergeJournalReadStatus Status,
    ChapterMergeJournalRecord? Record,
    string? Error
);

/// <summary>
///     Test-only deterministic journal filesystem walk counters. Scope one instance with
///     <see cref="ChapterMergeJournal.BeginWalkMetricsScope" /> around an operation to assert how
///     many recursive/shallow enumerations it performed.
/// </summary>
internal sealed class ChapterMergeJournalWalkMetrics
{
    private readonly object _sync = new();
    private readonly List<string> _recursiveWalkRoots = [];
    private readonly List<string> _shallowScanRoots = [];

    public IReadOnlyList<string> RecursiveWalkRoots => Snapshot(_recursiveWalkRoots);
    public IReadOnlyList<string> ShallowScanRoots => Snapshot(_shallowScanRoots);
    public int RecursiveWalkCount => RecursiveWalkRoots.Count;
    public int ShallowScanCount => ShallowScanRoots.Count;

    internal void RecordRecursiveWalk(string? root) => Add(_recursiveWalkRoots, root);

    internal void RecordShallowScan(string? root) => Add(_shallowScanRoots, root);

    private IReadOnlyList<string> Snapshot(List<string> roots)
    {
        lock (_sync)
        {
            return roots.ToList();
        }
    }

    private void Add(List<string> roots, string? root)
    {
        if (string.IsNullOrWhiteSpace(root))
        {
            return;
        }

        lock (_sync)
        {
            roots.Add(root);
        }
    }
}

public static class ChapterMergeJournal
{
    public const int CurrentSchemaVersion = 2;

    /// <summary>
    ///     Oldest journal schema this build still understands. Schema 1 records have no merge part
    ///     operation ids (so a merge commit cannot be witnessed) and are only accepted for revert
    ///     records, which never rely on that witness; schema-1 merges are rejected as foreign and
    ///     left untouched instead of being rolled back on an unwitnessable state.
    /// </summary>
    public const int MinimumSupportedSchemaVersion = 1;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        Converters = { new JsonStringEnumConverter() },
    };

    private static readonly StringComparer JournalPathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    private sealed record JournalEnumerationCacheEntry(
        long InvalidationEpoch,
        long PathGeneration,
        IReadOnlyList<string> Paths
    );

    private static readonly Dictionary<string, JournalEnumerationCacheEntry> JournalFilesByRoot =
        new(JournalPathComparer);
    private static readonly Dictionary<
        string,
        JournalEnumerationCacheEntry
    > JournalFilesByDirectoryScope = new(JournalPathComparer);

    /// <summary>
    ///     Per-directory journal mutation generation, keyed by normalized directory path. A journal
    ///     write/delete advances only the immediate parent directory generation, so cached
    ///     directory-scoped enumerations re-walk only when a journal in that exact directory changed.
    ///     Registered containing recursive roots are tracked separately in
    ///     <see cref="JournalRootGenerations" /> and patched incrementally in place.
    /// </summary>
    private static readonly Dictionary<string, long> DirectoryGenerations = new(
        JournalPathComparer
    );

    /// <summary>
    ///     Per-recursive-root journal generation keyed by normalized root. A mutation advances only
    ///     the immediate parent directory in <see cref="DirectoryGenerations" />, plus the generation
    ///     of every registered root containing the journal path, and then incrementally patches the
    ///     cached recursive/directory entries so nested journal write/delete does not force a full
    ///     recursive walk of the library root.
    /// </summary>
    private static readonly Dictionary<string, long> JournalRootGenerations = new(
        JournalPathComparer
    );
    private const int MaxTrackedDirectoryGenerations = 4096;
    private static readonly object DirectoryGenerationPruneSync = new();
    private static long _journalCacheInvalidationEpoch;

    internal static int TrackedDirectoryGenerationCount
    {
        get
        {
            lock (DirectoryGenerationPruneSync)
            {
                return DirectoryGenerations.Count;
            }
        }
    }

    private static readonly AsyncLocal<ChapterMergeJournalWalkMetrics?> ActiveWalkMetrics = new();

    internal static ChapterMergeJournalWalkMetrics? CurrentWalkMetrics => ActiveWalkMetrics.Value;

    internal static IDisposable BeginWalkMetricsScope(ChapterMergeJournalWalkMetrics metrics)
    {
        ArgumentNullException.ThrowIfNull(metrics);
        ChapterMergeJournalWalkMetrics? previous = ActiveWalkMetrics.Value;
        ActiveWalkMetrics.Value = metrics;
        return new WalkMetricsScope(previous);
    }

    private sealed class WalkMetricsScope(ChapterMergeJournalWalkMetrics? previous) : IDisposable
    {
        public void Dispose() => ActiveWalkMetrics.Value = previous;
    }

    private static readonly AsyncLocal<Action<string>?> JournalCacheAfterScanHookForTest = new();
    private static readonly AsyncLocal<Action?> JournalMutationBeforeFilesystemChangeHookForTest =
        new();
    private static readonly AsyncLocal<Action?> JournalMutationAfterFilesystemChangeHookForTest =
        new();

    private static long CurrentPathGenerationLocked(string normalizedPath) =>
        DirectoryGenerations.TryGetValue(normalizedPath, out long generation) ? generation : 0L;

    private static long CurrentRootGenerationLocked(string normalizedRoot) =>
        JournalRootGenerations.TryGetValue(normalizedRoot, out long generation) ? generation : 0L;

    private static void EnsureRootRegisteredLocked(string normalizedRoot)
    {
        if (!JournalRootGenerations.ContainsKey(normalizedRoot))
        {
            JournalRootGenerations[normalizedRoot] = 0L;
        }
    }

    private static void AdvanceJournalFilesGeneration(string journalPath) =>
        AdvanceJournalFilesGeneration(journalPath, MaxTrackedDirectoryGenerations);

    internal static void AdvanceJournalFilesGenerationForTest(
        string journalPath,
        int maxTrackedGenerations
    ) => AdvanceJournalFilesGeneration(journalPath, maxTrackedGenerations);

    internal static void SetDirectoryGenerationForTest(string directory, long generation)
    {
        if (!PhysicalPathResolver.TryNormalizeFullPath(directory, out string normalizedDirectory))
        {
            return;
        }

        lock (DirectoryGenerationPruneSync)
        {
            DirectoryGenerations[normalizedDirectory] = generation;
            JournalRootGenerations[normalizedDirectory] = generation;
        }
    }

    internal static void PruneDirectoryGenerationsForTest()
    {
        lock (DirectoryGenerationPruneSync)
        {
            PruneDirectoryGenerationsLocked();
        }
    }

    internal static bool HasCachedJournalEnumerationForTest(string root)
    {
        if (!ChapterMergeRootRules.TryNormalizeRoot(root, out string normalizedRoot))
        {
            return false;
        }

        lock (DirectoryGenerationPruneSync)
        {
            return JournalFilesByRoot.ContainsKey(normalizedRoot);
        }
    }

    internal static IDisposable BeginJournalCacheAfterScanHookForTest(Action<string> hook)
    {
        ArgumentNullException.ThrowIfNull(hook);
        Action<string>? previous = JournalCacheAfterScanHookForTest.Value;
        JournalCacheAfterScanHookForTest.Value = hook;
        return new JournalCacheAfterScanHookScope(previous);
    }

    private sealed class JournalCacheAfterScanHookScope(Action<string>? previous) : IDisposable
    {
        public void Dispose() => JournalCacheAfterScanHookForTest.Value = previous;
    }

    internal static IDisposable BeginJournalMutationBeforeFilesystemChangeHookForTest(Action hook)
    {
        ArgumentNullException.ThrowIfNull(hook);
        Action? previous = JournalMutationBeforeFilesystemChangeHookForTest.Value;
        JournalMutationBeforeFilesystemChangeHookForTest.Value = hook;
        return new JournalMutationBeforeFilesystemChangeHookScope(previous);
    }

    private sealed class JournalMutationBeforeFilesystemChangeHookScope(Action? previous)
        : IDisposable
    {
        public void Dispose() => JournalMutationBeforeFilesystemChangeHookForTest.Value = previous;
    }

    internal static IDisposable BeginJournalMutationAfterFilesystemChangeHookForTest(Action hook)
    {
        ArgumentNullException.ThrowIfNull(hook);
        Action? previous = JournalMutationAfterFilesystemChangeHookForTest.Value;
        JournalMutationAfterFilesystemChangeHookForTest.Value = hook;
        return new JournalMutationAfterFilesystemChangeHookScope(previous);
    }

    private sealed class JournalMutationAfterFilesystemChangeHookScope(Action? previous)
        : IDisposable
    {
        public void Dispose() => JournalMutationAfterFilesystemChangeHookForTest.Value = previous;
    }

    private static bool TryNormalizeJournalMutationPath(
        string journalPath,
        out string normalizedPath,
        out string parentDirectory
    )
    {
        normalizedPath = string.Empty;
        parentDirectory = string.Empty;
        try
        {
            if (!PhysicalPathResolver.TryNormalizeFullPath(journalPath, out normalizedPath))
            {
                normalizedPath = Path.GetFullPath(journalPath);
            }
        }
        catch
        {
            return false;
        }

        string? directory = Path.GetDirectoryName(normalizedPath);
        if (string.IsNullOrEmpty(directory))
        {
            return false;
        }

        parentDirectory = directory;
        return true;
    }

    private static long AdvanceDirectoryGenerationLocked(string directory)
    {
        DirectoryGenerations.TryGetValue(directory, out long current);
        long next = current + 1;
        DirectoryGenerations[directory] = next;
        return next;
    }

    private static void AdvanceContainingRootGenerationsLocked(string normalizedPath)
    {
        foreach (string root in JournalRootGenerations.Keys.ToList())
        {
            if (ArchiveFileSafety.IsStrictlyUnderNormalizedDirectory(normalizedPath, root))
            {
                JournalRootGenerations.TryGetValue(root, out long current);
                JournalRootGenerations[root] = current + 1;
            }
        }
    }

    private static void AdvanceJournalFilesGeneration(string journalPath, int maxTrackedGenerations)
    {
        if (
            !TryNormalizeJournalMutationPath(
                journalPath,
                out string normalizedPath,
                out string parentDirectory
            )
        )
        {
            return;
        }

        lock (DirectoryGenerationPruneSync)
        {
            if (maxTrackedGenerations > 0 && DirectoryGenerations.Count >= maxTrackedGenerations)
            {
                PruneDirectoryGenerationsLocked();
            }

            AdvanceDirectoryGenerationLocked(parentDirectory);
            AdvanceContainingRootGenerationsLocked(normalizedPath);
        }
    }

    /// <summary>
    ///     Completes an API journal write/delete: advances the immediate parent directory and the
    ///     containing recursive-root generations, then patches every still-valid cached recursive
    ///     root and directory-scope entry in place so the mutation is reflected without invalidating
    ///     the whole root cache.
    /// </summary>
    private static void CompleteJournalFilesGeneration(string journalPath, bool journalAdded)
    {
        if (
            !TryNormalizeJournalMutationPath(
                journalPath,
                out string normalizedPath,
                out string parentDirectory
            )
        )
        {
            return;
        }

        lock (DirectoryGenerationPruneSync)
        {
            if (DirectoryGenerations.Count >= MaxTrackedDirectoryGenerations)
            {
                PruneDirectoryGenerationsLocked();
                AdvanceDirectoryGenerationLocked(parentDirectory);
                return;
            }

            long parentGeneration = AdvanceDirectoryGenerationLocked(parentDirectory);
            AdvanceContainingRootGenerationsLocked(normalizedPath);
            ApplyIncrementalJournalCacheUpdateLocked(
                normalizedPath,
                journalAdded,
                parentDirectory,
                parentGeneration
            );
        }
    }

    private static IReadOnlyList<string> PatchJournalPaths(
        IReadOnlyList<string> existingPaths,
        string normalizedPath,
        bool added
    )
    {
        var paths = new SortedSet<string>(existingPaths, JournalPathComparer);
        if (added)
        {
            paths.Add(normalizedPath);
        }
        else
        {
            paths.Remove(normalizedPath);
        }

        return paths.ToList();
    }

    internal static IReadOnlyList<string> PatchJournalPathsForTest(
        IReadOnlyList<string> existingPaths,
        string normalizedPath,
        bool added
    ) => PatchJournalPaths(existingPaths, normalizedPath, added);

    private static void ApplyIncrementalJournalCacheUpdateLocked(
        string normalizedPath,
        bool journalAdded,
        string parentDirectory,
        long parentGeneration
    )
    {
        foreach (string root in JournalFilesByRoot.Keys.ToList())
        {
            if (!ArchiveFileSafety.IsStrictlyUnderNormalizedDirectory(normalizedPath, root))
            {
                continue;
            }

            JournalEnumerationCacheEntry entry = JournalFilesByRoot[root];
            if (entry.InvalidationEpoch != _journalCacheInvalidationEpoch)
            {
                JournalFilesByRoot.Remove(root);
                continue;
            }

            JournalFilesByRoot[root] = new JournalEnumerationCacheEntry(
                _journalCacheInvalidationEpoch,
                CurrentRootGenerationLocked(root),
                PatchJournalPaths(entry.Paths, normalizedPath, journalAdded)
            );
        }

        foreach (
            KeyValuePair<
                string,
                JournalEnumerationCacheEntry
            > cached in JournalFilesByDirectoryScope.ToList()
        )
        {
            int separator = cached.Key.IndexOf('\0');
            string directory = separator >= 0 ? cached.Key[..separator] : cached.Key;
            string containingRoot = separator >= 0 ? cached.Key[(separator + 1)..] : string.Empty;
            if (!PathComparer.Equals(directory, parentDirectory))
            {
                continue;
            }

            if (
                !string.IsNullOrEmpty(containingRoot)
                && !ArchiveFileSafety.IsStrictlyUnderNormalizedDirectory(
                    normalizedPath,
                    containingRoot
                )
            )
            {
                continue;
            }

            if (cached.Value.InvalidationEpoch != _journalCacheInvalidationEpoch)
            {
                JournalFilesByDirectoryScope.Remove(cached.Key);
                continue;
            }

            JournalFilesByDirectoryScope[cached.Key] = new JournalEnumerationCacheEntry(
                _journalCacheInvalidationEpoch,
                parentGeneration,
                PatchJournalPaths(cached.Value.Paths, normalizedPath, journalAdded)
            );
        }
    }

    /// <summary>
    ///     Bounds the per-directory generation map by clearing it when it reaches the cap. The
    ///     global invalidation epoch advances first so every cached enumeration entry (including
    ///     entries that observed generation zero for a directory) is invalidated together with the
    ///     clear and cannot later validate against re-used generation values. The cached
    ///     enumerations are cleared too so evicted probes do not accumulate. Caller holds
    ///     <see cref="DirectoryGenerationPruneSync" />.
    /// </summary>
    private static void PruneDirectoryGenerationsLocked()
    {
        _journalCacheInvalidationEpoch++;
        DirectoryGenerations.Clear();
        JournalRootGenerations.Clear();
        JournalFilesByRoot.Clear();
        JournalFilesByDirectoryScope.Clear();
    }

    /// <summary>
    ///     Invalidates every cached journal enumeration so the next pending-journal probe or
    ///     recovery rescans its roots. Production journal mutations advance the affected directory
    ///     generations automatically; this hook is for startup/integrity refreshes and tests that
    ///     seed raw crash files directly.
    /// </summary>
    internal static void InvalidateJournalCache()
    {
        lock (DirectoryGenerationPruneSync)
        {
            _journalCacheInvalidationEpoch++;
        }
    }

    public static string GetJournalPath(string targetPath, string operationId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);
        ValidateOperationId(operationId);
        string directory = Path.GetDirectoryName(targetPath)
            ?? throw new ArgumentException("target path has no directory", nameof(targetPath));
        return Path.Combine(directory, TempSiblingPath.MergeJournalFileName(operationId));
    }

    public static bool IsValidOperationId(string? operationId)
    {
        if (string.IsNullOrWhiteSpace(operationId) || operationId.Length > 128)
        {
            return false;
        }

        foreach (char c in operationId)
        {
            if (!char.IsLetterOrDigit(c) && c is not ('-' or '_'))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    ///     Atomically writes the journal: unique sibling temp, flushed to disk, then same-directory
    ///     rename over the destination. A crash leaves either the old journal or the complete new one.
    /// </summary>
    public static async Task WriteAsync(
        string journalPath,
        ChapterMergeJournalRecord record,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(journalPath);
        ArgumentNullException.ThrowIfNull(record);
        if (record.SchemaVersion <= 0)
        {
            record.SchemaVersion = CurrentSchemaVersion;
        }

        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(record, JsonOptions);
        string tempPath = TempSiblingPath.For(journalPath, "journal");
        try
        {
            await using (
                var stream = new FileStream(
                    tempPath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    4096,
                    FileOptions.Asynchronous
                )
            )
            {
                await stream.WriteAsync(bytes, cancellationToken);
                await stream.FlushAsync(cancellationToken);
                stream.Flush(flushToDisk: true);
            }

            AdvanceJournalFilesGeneration(journalPath);
            JournalMutationBeforeFilesystemChangeHookForTest.Value?.Invoke();
            File.Move(tempPath, journalPath, overwrite: true);
            JournalMutationAfterFilesystemChangeHookForTest.Value?.Invoke();
            CompleteJournalFilesGeneration(journalPath, journalAdded: true);
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
                // Preserve the original failure.
            }

            throw;
        }
    }

    public static async Task<ChapterMergeJournalReadResult> ReadAsync(
        string journalPath,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(journalPath);
        if (!File.Exists(journalPath))
        {
            return new ChapterMergeJournalReadResult(
                ChapterMergeJournalReadStatus.Missing,
                null,
                "journal file does not exist"
            );
        }

        try
        {
            FileInfo info = new(journalPath);
            if (info.LinkTarget is not null)
            {
                return new ChapterMergeJournalReadResult(
                    ChapterMergeJournalReadStatus.Foreign,
                    null,
                    "journal path is a symbolic link"
                );
            }

            string json;
            await using (
                var stream = new FileStream(
                    journalPath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read,
                    4096,
                    FileOptions.Asynchronous | FileOptions.SequentialScan
                )
            )
            using (var reader = new StreamReader(stream))
            {
                json = await reader.ReadToEndAsync(cancellationToken);
            }

            ChapterMergeJournalRecord? record;
            try
            {
                record = JsonSerializer.Deserialize<ChapterMergeJournalRecord>(json, JsonOptions);
            }
            catch (JsonException ex)
            {
                return new ChapterMergeJournalReadResult(
                    ChapterMergeJournalReadStatus.Malformed,
                    null,
                    $"journal JSON is malformed: {ex.Message}"
                );
            }

            if (record is null)
            {
                return new ChapterMergeJournalReadResult(
                    ChapterMergeJournalReadStatus.Malformed,
                    null,
                    "journal JSON is empty"
                );
            }

            if (
                record.SchemaVersion < MinimumSupportedSchemaVersion
                || record.SchemaVersion > CurrentSchemaVersion
            )
            {
                return new ChapterMergeJournalReadResult(
                    ChapterMergeJournalReadStatus.Foreign,
                    null,
                    $"journal schema version {record.SchemaVersion} is not supported (expected {MinimumSupportedSchemaVersion}-{CurrentSchemaVersion})"
                );
            }

            if (!Enum.IsDefined(record.Kind))
            {
                return new ChapterMergeJournalReadResult(
                    ChapterMergeJournalReadStatus.Foreign,
                    null,
                    $"journal kind '{record.Kind}' is not supported"
                );
            }

            if (record.SchemaVersion < 2 && record.Kind == ChapterMergeJournalKind.Merge)
            {
                // Schema 1 merge records predate part operation ids, so their commit cannot be
                // witnessed from the database. Refuse them as foreign instead of letting recovery
                // treat an unwitnessable record as NotCommitted and roll back a committed merge.
                return new ChapterMergeJournalReadResult(
                    ChapterMergeJournalReadStatus.Foreign,
                    null,
                    $"journal schema version {record.SchemaVersion} is not supported for merge records (expected 2-{CurrentSchemaVersion})"
                );
            }

            if (!Enum.IsDefined(record.Phase))
            {
                return new ChapterMergeJournalReadResult(
                    ChapterMergeJournalReadStatus.Malformed,
                    null,
                    $"journal phase '{record.Phase}' is not supported"
                );
            }

            if (!IsValidOperationId(record.OperationId))
            {
                return new ChapterMergeJournalReadResult(
                    ChapterMergeJournalReadStatus.Malformed,
                    null,
                    "journal operation id is missing or invalid"
                );
            }

            string expectedName = TempSiblingPath.MergeJournalFileName(record.OperationId);
            if (
                !string.Equals(
                    Path.GetFileName(journalPath),
                    expectedName,
                    StringComparison.Ordinal
                )
            )
            {
                return new ChapterMergeJournalReadResult(
                    ChapterMergeJournalReadStatus.Foreign,
                    null,
                    $"journal file name does not match operation id '{record.OperationId}'"
                );
            }

            if (!TryValidateRecordPaths(record, journalPath, out string? pathError))
            {
                return new ChapterMergeJournalReadResult(
                    ChapterMergeJournalReadStatus.Foreign,
                    null,
                    pathError
                );
            }

            return new ChapterMergeJournalReadResult(
                ChapterMergeJournalReadStatus.Valid,
                record,
                null
            );
        }
        catch (IOException ex)
        {
            return new ChapterMergeJournalReadResult(
                ChapterMergeJournalReadStatus.Malformed,
                null,
                $"journal could not be read: {ex.Message}"
            );
        }
        catch (UnauthorizedAccessException ex)
        {
            return new ChapterMergeJournalReadResult(
                ChapterMergeJournalReadStatus.Malformed,
                null,
                $"journal could not be read: {ex.Message}"
            );
        }
    }

    public static async Task UpdatePhaseAsync(
        string journalPath,
        ChapterMergeJournalPhase phase,
        string? error = null,
        Action<ChapterMergeJournalRecord>? mutate = null,
        CancellationToken cancellationToken = default
    )
    {
        ChapterMergeJournalReadResult read = await ReadAsync(journalPath, cancellationToken);
        if (read.Status != ChapterMergeJournalReadStatus.Valid || read.Record is null)
        {
            throw new InvalidOperationException(
                $"Cannot update merge journal '{journalPath}': {read.Error ?? read.Status.ToString()}"
            );
        }

        ChapterMergeJournalRecord record = read.Record;
        mutate?.Invoke(record);
        record.Phase = phase;
        record.Error = error;
        record.UpdatedAtUtc = DateTime.UtcNow;
        await WriteAsync(journalPath, record, cancellationToken);
    }

    public static void Delete(string journalPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(journalPath);
        if (File.Exists(journalPath))
        {
            AdvanceJournalFilesGeneration(journalPath);
            JournalMutationBeforeFilesystemChangeHookForTest.Value?.Invoke();
            File.Delete(journalPath);
            JournalMutationAfterFilesystemChangeHookForTest.Value?.Invoke();
            CompleteJournalFilesGeneration(journalPath, journalAdded: false);
        }
    }

    /// <summary>
    ///     Enumerates merge journals under <paramref name="root" /> using a process-wide cache
    ///     keyed by the normalized root and the journal filesystem generation. A journal write or
    ///     delete advances the immediate parent directory generation plus every registered
    ///     containing root generation and incrementally patches the cached root/directory entries
    ///     in place instead of invalidating the whole cache; enumeration retries if the generation
    ///     changes while a walk is in flight. Pass <paramref name="forceRefresh" /> for startup or
    ///     recovery probes that must rediscover raw external crash files.
    /// </summary>
    internal static IReadOnlyList<string> EnumerateJournalFilesCached(
        string root,
        bool forceRefresh = false
    )
    {
        if (
            string.IsNullOrWhiteSpace(root)
            || !ChapterMergeRootRules.TryNormalizeRoot(root, out string normalizedRoot)
            || !Directory.Exists(normalizedRoot)
        )
        {
            return [];
        }

        for (int attempt = 0; attempt < 3; attempt++)
        {
            long invalidationEpoch;
            long pathGeneration;
            IReadOnlyList<string>? cachedPaths = null;
            lock (DirectoryGenerationPruneSync)
            {
                EnsureRootRegisteredLocked(normalizedRoot);
                invalidationEpoch = _journalCacheInvalidationEpoch;
                pathGeneration = CurrentRootGenerationLocked(normalizedRoot);
                if (
                    !forceRefresh
                    && JournalFilesByRoot.TryGetValue(
                        normalizedRoot,
                        out JournalEnumerationCacheEntry? cached
                    )
                    && cached.InvalidationEpoch == invalidationEpoch
                    && cached.PathGeneration == pathGeneration
                )
                {
                    cachedPaths = cached.Paths;
                }
            }

            if (cachedPaths is not null)
            {
                return cachedPaths;
            }

            IReadOnlyList<string> paths = EnumerateJournalFiles(normalizedRoot);
            JournalCacheAfterScanHookForTest.Value?.Invoke(normalizedRoot);

            bool cacheStored = false;
            lock (DirectoryGenerationPruneSync)
            {
                if (
                    _journalCacheInvalidationEpoch == invalidationEpoch
                    && CurrentRootGenerationLocked(normalizedRoot) == pathGeneration
                )
                {
                    JournalFilesByRoot[normalizedRoot] = new JournalEnumerationCacheEntry(
                        invalidationEpoch,
                        pathGeneration,
                        paths
                    );
                    cacheStored = true;
                }
            }

            if (cacheStored)
            {
                return paths;
            }

            forceRefresh = true;
        }

        return EnumerateJournalFiles(normalizedRoot);
    }

    /// <summary>
    ///     Enumerates merge journal files under <paramref name="root" /> without following symbolic
    ///     links or returning anything outside the normalized root. Returns paths sorted ordinally.
    /// </summary>
    public static IReadOnlyList<string> EnumerateJournalFiles(string root)
    {
        if (
            string.IsNullOrWhiteSpace(root)
            || !ChapterMergeRootRules.TryNormalizeRoot(root, out string normalizedRoot)
            || !Directory.Exists(normalizedRoot)
        )
        {
            return [];
        }

        if (!PhysicalPathResolver.TryResolvePhysicalPath(normalizedRoot, out string resolvedRoot))
        {
            return [];
        }

        CurrentWalkMetrics?.RecordRecursiveWalk(normalizedRoot);
        var results = new List<string>();
        var seenPhysicalFiles = new HashSet<string>(PathComparer);
        var visitedRealDirectories = new HashSet<string>(PathComparer);
        var pending = new Stack<(string SearchPath, string RealPath)>();
        pending.Push((normalizedRoot, resolvedRoot));
        while (pending.Count > 0)
        {
            (string directory, string realDirectory) = pending.Pop();
            if (!visitedRealDirectories.Add(realDirectory))
            {
                continue;
            }

            try
            {
                foreach (string file in Directory.EnumerateFiles(directory))
                {
                    string name = Path.GetFileName(file);
                    if (!TempSiblingPath.IsMergeJournalName(name))
                    {
                        continue;
                    }

                    try
                    {
                        if (new FileInfo(file).LinkTarget is not null)
                        {
                            continue;
                        }

                        if (
                            !PhysicalPathResolver.TryNormalizeFullPath(
                                file,
                                out string normalizedFile
                            )
                            || !PhysicalPathResolver.TryResolvePhysicalPath(
                                normalizedFile,
                                out string resolvedFile
                            )
                            || !ArchiveFileSafety.IsStrictlyUnderDirectoryBothWays(
                                normalizedFile,
                                normalizedRoot
                            )
                        )
                        {
                            continue;
                        }

                        if (seenPhysicalFiles.Add(resolvedFile))
                        {
                            results.Add(normalizedFile);
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // Skip entries that cannot be inspected.
                    }
                }

                var normalSubdirectories = new List<string>();
                var containedSymlinkSubdirectories = new List<string>();
                foreach (string subdirectory in Directory.EnumerateDirectories(directory))
                {
                    try
                    {
                        if (new DirectoryInfo(subdirectory).LinkTarget is null)
                        {
                            normalSubdirectories.Add(subdirectory);
                            continue;
                        }

                        // A symlinked directory is followed only when its resolved physical target
                        // is strictly inside the resolved physical root, so a contained symlinked
                        // series directory stays visible to journal discovery while an escaping
                        // symlink or symlink loop is never traversed.
                        if (
                            PhysicalPathResolver.TryNormalizeFullPath(
                                subdirectory,
                                out string normalizedSubdirectory
                            )
                            && ArchiveFileSafety.IsStrictlyUnderDirectory(
                                normalizedSubdirectory,
                                normalizedRoot
                            )
                            && PhysicalPathResolver.TryResolvePhysicalPath(
                                normalizedSubdirectory,
                                out string resolvedSubdirectory
                            )
                            && ArchiveFileSafety.IsStrictlyUnderDirectory(
                                resolvedSubdirectory,
                                resolvedRoot
                            )
                        )
                        {
                            containedSymlinkSubdirectories.Add(subdirectory);
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // Skip entries that cannot be inspected.
                    }
                }

                // Push normal entries first so contained symlink aliases are popped (and scanned with
                // their lexical spelling, which is what the journal recorded) before the real name.
                foreach (string subdirectory in normalSubdirectories)
                {
                    if (
                        PhysicalPathResolver.TryNormalizeFullPath(
                            subdirectory,
                            out string normalizedSubdirectory
                        )
                        && PhysicalPathResolver.TryResolvePhysicalPath(
                            normalizedSubdirectory,
                            out string resolvedSubdirectory
                        )
                    )
                    {
                        pending.Push((normalizedSubdirectory, resolvedSubdirectory));
                    }
                }

                foreach (string subdirectory in containedSymlinkSubdirectories)
                {
                    if (
                        PhysicalPathResolver.TryNormalizeFullPath(
                            subdirectory,
                            out string normalizedSubdirectory
                        )
                        && PhysicalPathResolver.TryResolvePhysicalPath(
                            normalizedSubdirectory,
                            out string resolvedSubdirectory
                        )
                    )
                    {
                        pending.Push((normalizedSubdirectory, resolvedSubdirectory));
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Skip directories that cannot be enumerated.
            }
        }

        results.Sort(StringComparer.Ordinal);
        return results;
    }

    /// <summary>
    ///     Enumerates journal files directly inside one directory (no recursion, no symlink
    ///     following, normalized root containment). Used by per-chapter scans so a no-journal fast
    ///     path does not walk the whole library root.
    /// </summary>
    public static IReadOnlyList<string> EnumerateJournalFilesInDirectory(
        string directory,
        string? containingRoot = null
    )
    {
        if (
            string.IsNullOrWhiteSpace(directory)
            || !ChapterMergeRootRules.TryNormalizeRoot(directory, out string normalizedRoot)
            || !Directory.Exists(normalizedRoot)
        )
        {
            return [];
        }

        if (!PhysicalPathResolver.TryResolvePhysicalPath(normalizedRoot, out string resolvedRoot))
        {
            return [];
        }

        if (!string.IsNullOrWhiteSpace(containingRoot))
        {
            if (
                !ChapterMergeRootRules.TryNormalizeRoot(
                    containingRoot,
                    out string normalizedContainingRoot
                )
                || !PhysicalPathResolver.TryResolvePhysicalPath(
                    normalizedContainingRoot,
                    out string resolvedContainingRoot
                )
            )
            {
                return [];
            }

            bool directoryIsRoot = string.Equals(
                normalizedRoot,
                normalizedContainingRoot,
                PathComparison
            );
            if (
                !directoryIsRoot
                && (
                    !ArchiveFileSafety.IsStrictlyUnderDirectory(
                        normalizedRoot,
                        normalizedContainingRoot
                    )
                    || !ArchiveFileSafety.IsStrictlyUnderDirectory(
                        resolvedRoot,
                        resolvedContainingRoot
                    )
                )
            )
            {
                return [];
            }
        }

        CurrentWalkMetrics?.RecordShallowScan(normalizedRoot);
        var results = new List<string>();
        try
        {
            foreach (string file in Directory.EnumerateFiles(normalizedRoot))
            {
                string name = Path.GetFileName(file);
                if (!TempSiblingPath.IsMergeJournalName(name))
                {
                    continue;
                }

                try
                {
                    if (new FileInfo(file).LinkTarget is not null)
                    {
                        continue;
                    }

                    if (
                        PhysicalPathResolver.TryNormalizeFullPath(file, out string normalizedFile)
                        && ArchiveFileSafety.IsStrictlyUnderDirectory(
                            normalizedFile,
                            normalizedRoot
                        )
                        && PhysicalPathResolver.TryResolvePhysicalPath(
                            normalizedFile,
                            out string resolvedFile
                        )
                        && ArchiveFileSafety.IsStrictlyUnderDirectory(resolvedFile, resolvedRoot)
                    )
                    {
                        results.Add(normalizedFile);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Skip entries that cannot be inspected.
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Skip directories that cannot be enumerated.
        }

        results.Sort(StringComparer.Ordinal);
        return results;
    }

    /// <summary>
    ///     Same shallow directory enumeration as <see cref="EnumerateJournalFilesInDirectory" /> but
    ///     cached by (directory, containing root, journal filesystem generation) so repeated
    ///     per-chapter/per-series shallow probes skip directory listing until a journal is written,
    ///     recovered or deleted.
    /// </summary>
    internal static IReadOnlyList<string> EnumerateJournalFilesInDirectoryCached(
        string directory,
        string? containingRoot = null,
        bool forceRefresh = false
    )
    {
        if (
            string.IsNullOrWhiteSpace(directory)
            || !ChapterMergeRootRules.TryNormalizeRoot(directory, out string normalizedDirectory)
            || !Directory.Exists(normalizedDirectory)
        )
        {
            return [];
        }

        string normalizedContaining = string.Empty;
        if (!string.IsNullOrWhiteSpace(containingRoot))
        {
            if (!ChapterMergeRootRules.TryNormalizeRoot(containingRoot, out normalizedContaining))
            {
                return [];
            }
        }

        string key = normalizedDirectory + "\0" + normalizedContaining;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            long invalidationEpoch;
            long pathGeneration;
            IReadOnlyList<string>? cachedPaths = null;
            lock (DirectoryGenerationPruneSync)
            {
                invalidationEpoch = _journalCacheInvalidationEpoch;
                pathGeneration = CurrentPathGenerationLocked(normalizedDirectory);
                if (
                    !forceRefresh
                    && JournalFilesByDirectoryScope.TryGetValue(
                        key,
                        out JournalEnumerationCacheEntry? cached
                    )
                    && cached.InvalidationEpoch == invalidationEpoch
                    && cached.PathGeneration == pathGeneration
                )
                {
                    cachedPaths = cached.Paths;
                }
            }

            if (cachedPaths is not null)
            {
                return cachedPaths;
            }

            IReadOnlyList<string> paths = EnumerateJournalFilesInDirectory(
                directory,
                containingRoot
            );
            JournalCacheAfterScanHookForTest.Value?.Invoke(normalizedDirectory);

            bool cacheStored = false;
            lock (DirectoryGenerationPruneSync)
            {
                if (
                    _journalCacheInvalidationEpoch == invalidationEpoch
                    && CurrentPathGenerationLocked(normalizedDirectory) == pathGeneration
                )
                {
                    JournalFilesByDirectoryScope[key] = new JournalEnumerationCacheEntry(
                        invalidationEpoch,
                        pathGeneration,
                        paths
                    );
                    cacheStored = true;
                }
            }

            if (cacheStored)
            {
                return paths;
            }

            forceRefresh = true;
        }

        return EnumerateJournalFilesInDirectory(directory, containingRoot);
    }

    public static bool TryValidateRecordPaths(
        ChapterMergeJournalRecord record,
        string journalPath,
        out string? error
    )
    {
        if (string.IsNullOrWhiteSpace(record.LibraryRoot))
        {
            error = "journal library root is missing";
            return false;
        }

        if (!ChapterMergeRootRules.TryNormalizeRoot(record.LibraryRoot, out string root))
        {
            error =
                $"journal library root '{record.LibraryRoot}' is invalid or is a filesystem/volume root";
            return false;
        }

        if (
            !PhysicalPathResolver.TryNormalizeFullPath(journalPath, out string normalizedJournal)
            || !ArchiveFileSafety.IsStrictlyUnderDirectory(normalizedJournal, root)
        )
        {
            error = $"journal path '{journalPath}' is not inside library root '{root}'";
            return false;
        }

        List<string> additionalRoots = [];
        if (record.AdditionalRoots is not null)
        {
            foreach (string? additionalRoot in record.AdditionalRoots)
            {
                if (string.IsNullOrWhiteSpace(additionalRoot))
                {
                    error = "journal additional root is missing";
                    return false;
                }

                if (
                    !ChapterMergeRootRules.TryNormalizeRoot(
                        additionalRoot,
                        out string normalizedAdditional
                    )
                )
                {
                    error =
                        $"journal additional root '{additionalRoot}' is not strictly inside any recorded root (a filesystem/volume root is never accepted)";
                    return false;
                }

                additionalRoots.Add(normalizedAdditional);
            }
        }

        if (string.IsNullOrWhiteSpace(record.TargetFullPath))
        {
            error = "journal target path is missing";
            return false;
        }

        if (!IsUnderRoot(record.TargetFullPath, root, "target", out error))
        {
            return false;
        }

        PhysicalPathResolver.TryNormalizeFullPath(
            record.TargetFullPath,
            out string normalizedTarget
        );

        if (
            !TryResolveTargetLayout(
                record,
                out root,
                out normalizedTarget,
                out string targetRelative,
                out string normalizedUpscaledRoot,
                out string? layoutError
            )
        )
        {
            error = layoutError;
            return false;
        }

        if (
            !string.IsNullOrWhiteSpace(record.BackupPath)
            && !IsSiblingBackupOf(record.BackupPath, normalizedTarget, root, "backup", out error)
        )
        {
            return false;
        }

        if (
            !string.IsNullOrWhiteSpace(record.StagingTempPath)
            && !TryValidateMergeStagingTempPath(
                record.StagingTempPath,
                normalizedTarget,
                root,
                "staging temp",
                out error
            )
        )
        {
            return false;
        }

        foreach (ChapterMergeJournalConsumedFile consumed in record.ConsumedFiles)
        {
            if (string.IsNullOrWhiteSpace(consumed.FullPath))
            {
                error = "journal consumed file path is missing";
                return false;
            }

            if (
                !IsUnderRoot(consumed.FullPath, root, "consumed file", out error)
                && !IsUnderAdditionalRoot(
                    consumed.FullPath,
                    additionalRoots,
                    "consumed file",
                    out error
                )
            )
            {
                return false;
            }
        }

        if (record.Upscaled is not null)
        {
            string upscaledRoot = normalizedUpscaledRoot;

            string? normalizedUpscaledTarget = null;
            if (!string.IsNullOrWhiteSpace(record.Upscaled.TargetFullPath))
            {
                if (
                    !PhysicalPathResolver.TryNormalizeFullPath(
                        record.Upscaled.TargetFullPath,
                        out string candidateUpscaledTarget
                    )
                    || !ArchiveFileSafety.IsStrictlyUnderDirectoryBothWays(
                        candidateUpscaledTarget,
                        upscaledRoot
                    )
                )
                {
                    error =
                        $"journal upscaled target path '{record.Upscaled.TargetFullPath}' is outside upscaled library root '{upscaledRoot}' in its normalized or symlink-resolved physical path";
                    return false;
                }

                string expectedUpscaledTarget;
                try
                {
                    expectedUpscaledTarget = Path.GetFullPath(
                        Path.Combine(upscaledRoot, targetRelative)
                    );
                }
                catch
                {
                    error = "journal upscaled target relative path is invalid";
                    return false;
                }

                if (
                    !PhysicalPathResolver.TryNormalizeFullPath(
                        expectedUpscaledTarget,
                        out string normalizedExpectedUpscaled
                    )
                    || !string.Equals(
                        candidateUpscaledTarget,
                        normalizedExpectedUpscaled,
                        PathComparison
                    )
                )
                {
                    error =
                        $"journal upscaled target '{record.Upscaled.TargetFullPath}' does not match target relative path '{targetRelative}' under upscaled root '{upscaledRoot}'";
                    return false;
                }

                normalizedUpscaledTarget = candidateUpscaledTarget;
            }

            if (
                !string.IsNullOrWhiteSpace(record.Upscaled.BackupPath)
                && (
                    normalizedUpscaledTarget is null
                    || !IsSiblingBackupOf(
                        record.Upscaled.BackupPath,
                        normalizedUpscaledTarget,
                        upscaledRoot,
                        "upscaled backup",
                        out error
                    )
                )
            )
            {
                error ??= "journal upscaled backup has no upscaled target";
                return false;
            }

            if (!string.IsNullOrWhiteSpace(record.Upscaled.StagingTempPath))
            {
                if (normalizedUpscaledTarget is null)
                {
                    error = "journal upscaled staging temp has no upscaled target";
                    return false;
                }

                if (
                    !TryValidateMergeStagingTempPath(
                        record.Upscaled.StagingTempPath,
                        normalizedUpscaledTarget,
                        upscaledRoot,
                        "upscaled staging temp",
                        out error
                    )
                )
                {
                    return false;
                }
            }

            foreach (ChapterMergeJournalConsumedFile consumed in record.Upscaled.ConsumedFiles)
            {
                if (string.IsNullOrWhiteSpace(consumed.FullPath))
                {
                    error = "journal upscaled consumed file path is missing";
                    return false;
                }

                if (
                    !IsUnderRoot(
                        consumed.FullPath,
                        upscaledRoot,
                        "upscaled consumed file",
                        out error
                    )
                    && !IsUnderAdditionalRoot(
                        consumed.FullPath,
                        additionalRoots,
                        "upscaled consumed file",
                        out error
                    )
                )
                {
                    return false;
                }
            }
        }

        if (record.Revert is not null)
        {
            if (!TryValidateRevertBindings(record, root, record.UpscaledLibraryRoot, out error))
            {
                return false;
            }
        }

        if (record.PostCommit is not null)
        {
            string upscaledRoot = root;
            if (!string.IsNullOrWhiteSpace(record.UpscaledLibraryRoot))
            {
                if (
                    !ChapterMergeRootRules.TryNormalizeRoot(
                        record.UpscaledLibraryRoot,
                        out upscaledRoot
                    )
                )
                {
                    error =
                        $"journal upscaled library root '{record.UpscaledLibraryRoot}' is invalid or is a filesystem/volume root";
                    return false;
                }
            }

            foreach (string? metadataPath in record.PostCommit.UpscalerMetadataPaths)
            {
                if (string.IsNullOrWhiteSpace(metadataPath))
                {
                    error = "journal post-commit metadata path is missing";
                    return false;
                }

                if (
                    !IsUnderRoot(metadataPath, root, "post-commit metadata path", out error)
                    && !IsUnderRoot(
                        metadataPath,
                        upscaledRoot,
                        "post-commit metadata path",
                        out error
                    )
                )
                {
                    return false;
                }
            }
        }

        error = null;
        return true;
    }

    /// <summary>
    ///     Resolves the normalised normal/upscaled target layout shared by journal validation and
    ///     recovery guards. The target relative path is the journal's recorded one (or, for legacy
    ///     schema-1 records, derived from the target path) and must resolve to the exact target path.
    /// </summary>
    internal static bool TryResolveTargetLayout(
        ChapterMergeJournalRecord record,
        out string normalizedRoot,
        out string normalizedTarget,
        out string targetRelative,
        out string normalizedUpscaledRoot,
        out string? error
    )
    {
        normalizedRoot = string.Empty;
        normalizedTarget = string.Empty;
        targetRelative = string.Empty;
        normalizedUpscaledRoot = string.Empty;
        error = null;
        if (!ChapterMergeRootRules.TryNormalizeRoot(record.LibraryRoot, out normalizedRoot))
        {
            error =
                $"journal library root '{record.LibraryRoot}' is invalid or is a filesystem/volume root";
            return false;
        }

        if (
            !PhysicalPathResolver.TryNormalizeFullPath(record.TargetFullPath, out normalizedTarget)
            || !ArchiveFileSafety.IsStrictlyUnderDirectoryBothWays(normalizedTarget, normalizedRoot)
        )
        {
            error =
                $"journal target path '{record.TargetFullPath}' is not strictly inside library root '{normalizedRoot}'";
            return false;
        }

        normalizedUpscaledRoot = normalizedRoot;
        if (!string.IsNullOrWhiteSpace(record.UpscaledLibraryRoot))
        {
            if (
                !ChapterMergeRootRules.TryNormalizeRoot(
                    record.UpscaledLibraryRoot,
                    out normalizedUpscaledRoot
                )
            )
            {
                error =
                    $"journal upscaled library root '{record.UpscaledLibraryRoot}' is invalid or is a filesystem/volume root";
                return false;
            }

            if (ArchiveFileSafety.RootsAreSame(normalizedUpscaledRoot, normalizedRoot))
            {
                error =
                    $"journal upscaled library root '{record.UpscaledLibraryRoot}' names the same directory as the normal library root '{normalizedRoot}'";
                return false;
            }
        }

        targetRelative = string.IsNullOrWhiteSpace(record.TargetRelativePath)
            ? Path.GetRelativePath(normalizedRoot, normalizedTarget)
            : record.TargetRelativePath;
        if (
            string.IsNullOrWhiteSpace(targetRelative)
            || Path.IsPathRooted(targetRelative)
            || string.Equals(targetRelative, ".", StringComparison.Ordinal)
            || targetRelative.StartsWith("..", StringComparison.Ordinal)
        )
        {
            error = "journal target relative path is missing or invalid";
            return false;
        }

        string expectedTarget;
        try
        {
            expectedTarget = Path.GetFullPath(Path.Combine(normalizedRoot, targetRelative));
        }
        catch
        {
            error = "journal target relative path is invalid";
            return false;
        }

        if (
            !PhysicalPathResolver.TryNormalizeFullPath(
                expectedTarget,
                out string normalizedExpected
            ) || !string.Equals(normalizedExpected, normalizedTarget, PathComparison)
        )
        {
            error =
                $"journal target '{record.TargetFullPath}' does not match target relative path '{targetRelative}' under '{normalizedRoot}'";
            return false;
        }

        return true;
    }

    internal static bool TryValidateRevertBindings(
        ChapterMergeJournalRecord record,
        out string? error
    )
    {
        if (
            !TryResolveTargetLayout(
                record,
                out string root,
                out _,
                out _,
                out string upscaledRoot,
                out error
            )
        )
        {
            return false;
        }

        return TryValidateRevertBindings(record, root, record.UpscaledLibraryRoot, out error);
    }

    private static bool TryValidateRevertBindings(
        ChapterMergeJournalRecord record,
        string normalizedRoot,
        string? upscaledLibraryRoot,
        out string? error
    )
    {
        error = null;
        if (
            !TryResolveTargetLayout(
                record,
                out _,
                out string normalizedTarget,
                out string targetRelative,
                out string upscaledRoot,
                out error
            )
        )
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(upscaledLibraryRoot))
        {
            if (!ChapterMergeRootRules.TryNormalizeRoot(upscaledLibraryRoot, out upscaledRoot))
            {
                error =
                    $"journal upscaled library root '{upscaledLibraryRoot}' is invalid or is a filesystem/volume root";
                return false;
            }
        }
        else
        {
            upscaledRoot = normalizedRoot;
        }

        string targetDirectory = Path.GetDirectoryName(normalizedTarget) ?? normalizedRoot;
        string derivedUpscaledArchivePath;
        string derivedUpscaledDirectory;
        try
        {
            string combined = Path.Combine(upscaledRoot, targetRelative);
            if (
                !PhysicalPathResolver.TryNormalizeFullPath(combined, out derivedUpscaledArchivePath)
            )
            {
                error = "journal upscaled target path is invalid";
                return false;
            }

            derivedUpscaledDirectory = Path.GetDirectoryName(derivedUpscaledArchivePath)
                ?? upscaledRoot;
        }
        catch
        {
            error = "journal upscaled target path is invalid";
            return false;
        }

        if (
            record.Kind == ChapterMergeJournalKind.Revert
            && !string.IsNullOrWhiteSpace(record.BackupPath)
            && !IsSiblingBackupOf(
                record.BackupPath,
                normalizedTarget,
                normalizedRoot,
                "backup",
                out error
            )
        )
        {
            return false;
        }

        ChapterMergeJournalRevertFiles? revert = record.Revert;
        if (revert is null)
        {
            return true;
        }

        string? normalizedUpscaledArchive = null;
        if (!string.IsNullOrWhiteSpace(revert.UpscaledMergedArchivePath))
        {
            if (
                !IsUnderRoot(
                    revert.UpscaledMergedArchivePath,
                    upscaledRoot,
                    "upscaled merged archive",
                    out error
                )
            )
            {
                return false;
            }

            PhysicalPathResolver.TryNormalizeFullPath(
                revert.UpscaledMergedArchivePath,
                out string candidateUpscaledArchive
            );
            if (
                !string.Equals(candidateUpscaledArchive, derivedUpscaledArchivePath, PathComparison)
                || !ArchiveFileSafety.IsStrictlyUnderDirectoryBothWays(
                    candidateUpscaledArchive,
                    upscaledRoot
                )
            )
            {
                error =
                    $"journal upscaled merged archive path '{revert.UpscaledMergedArchivePath}' does not match the target relative path under the upscaled root";
                return false;
            }

            normalizedUpscaledArchive = candidateUpscaledArchive;
        }

        if (!string.IsNullOrWhiteSpace(revert.UpscaledMergedArchiveBackupPath))
        {
            if (normalizedUpscaledArchive is null)
            {
                error =
                    "journal records an upscaled merged archive backup without an upscaled merged archive";
                return false;
            }

            if (string.IsNullOrWhiteSpace(revert.UpscaledMergedArchiveHash))
            {
                error = "journal records an upscaled merged archive backup without a content hash";
                return false;
            }

            if (
                !IsSiblingBackupOf(
                    revert.UpscaledMergedArchiveBackupPath,
                    normalizedUpscaledArchive,
                    upscaledRoot,
                    "upscaled merged archive backup",
                    out error
                )
            )
            {
                return false;
            }
        }

        if (
            !string.IsNullOrWhiteSpace(revert.UpscaledRestoredInPlacePartHash)
            && (
                normalizedUpscaledArchive is null
                || string.IsNullOrWhiteSpace(revert.UpscaledMergedArchiveBackupPath)
                || string.IsNullOrWhiteSpace(revert.UpscaledMergedArchiveHash)
            )
        )
        {
            error =
                "journal records an upscaled in-place restored part without the full archive/backup/hash binding";
            return false;
        }

        if (!string.IsNullOrWhiteSpace(revert.RestoredInPlacePartHash))
        {
            if (
                string.IsNullOrWhiteSpace(record.BackupPath)
                || string.IsNullOrWhiteSpace(record.TargetPreHash)
            )
            {
                error =
                    "journal records an in-place restored part without the target backup and pre-hash binding";
                return false;
            }
        }

        foreach (ChapterMergeJournalConsumedFile part in revert.RestoredParts)
        {
            if (string.IsNullOrWhiteSpace(part.FullPath))
            {
                error = "journal restored part path is missing";
                return false;
            }

            if (!IsUnderRoot(part.FullPath, normalizedRoot, "restored part", out error))
            {
                return false;
            }

            PhysicalPathResolver.TryNormalizeFullPath(part.FullPath, out string normalizedPart);
            if (
                !string.Equals(
                    Path.GetDirectoryName(normalizedPart),
                    targetDirectory,
                    PathComparison
                )
                || IsSafetyArtifactName(Path.GetFileName(normalizedPart))
                || !MatchesResultingPartFileName(record, part.FullPath)
            )
            {
                error =
                    $"journal restored part path '{part.FullPath}' is not a restored original part beside the merged archive";
                return false;
            }
        }

        foreach (ChapterMergeJournalConsumedFile part in revert.RestoredUpscaledParts)
        {
            if (string.IsNullOrWhiteSpace(part.FullPath))
            {
                error = "journal restored upscaled part path is missing";
                return false;
            }

            if (!IsUnderRoot(part.FullPath, upscaledRoot, "restored upscaled part", out error))
            {
                return false;
            }

            PhysicalPathResolver.TryNormalizeFullPath(part.FullPath, out string normalizedPart);
            if (
                !string.Equals(
                    Path.GetDirectoryName(normalizedPart),
                    derivedUpscaledDirectory,
                    PathComparison
                )
                || IsSafetyArtifactName(Path.GetFileName(normalizedPart))
                || !MatchesResultingPartFileName(record, part.FullPath)
            )
            {
                error =
                    $"journal restored upscaled part path '{part.FullPath}' is not a restored original part beside the upscaled merged archive";
                return false;
            }
        }

        foreach (string? staging in revert.StagingTempPaths)
        {
            if (string.IsNullOrWhiteSpace(staging))
            {
                error = "journal staging temp path is missing";
                return false;
            }

            if (
                !TryValidateRevertStagingPath(
                    record,
                    staging,
                    targetDirectory,
                    derivedUpscaledDirectory,
                    normalizedRoot,
                    upscaledRoot,
                    out error
                )
            )
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryValidateRevertStagingPath(
        ChapterMergeJournalRecord record,
        string stagingPath,
        string targetDirectory,
        string derivedUpscaledDirectory,
        string normalizedRoot,
        string upscaledRoot,
        out string? error
    )
    {
        if (!PhysicalPathResolver.TryNormalizeFullPath(stagingPath, out string normalizedStaging))
        {
            error = $"journal staging temp path '{stagingPath}' is invalid";
            return false;
        }

        string? stagingDirectory = Path.GetDirectoryName(normalizedStaging);
        string stagingName = Path.GetFileName(normalizedStaging);
        bool normalSibling = string.Equals(stagingDirectory, targetDirectory, PathComparison);
        bool upscaledSibling = string.Equals(
            stagingDirectory,
            derivedUpscaledDirectory,
            PathComparison
        );
        if (!normalSibling && !upscaledSibling)
        {
            error =
                $"journal staging temp path '{stagingPath}' is not a sibling replacement beside the merged archive";
            return false;
        }

        if (
            normalSibling
            && !ArchiveFileSafety.IsStrictlyUnderDirectoryBothWays(
                normalizedStaging,
                normalizedRoot
            )
        )
        {
            error =
                $"journal staging temp path '{stagingPath}' is outside library root '{normalizedRoot}' in its normalized or symlink-resolved physical path";
            return false;
        }

        if (
            upscaledSibling
            && !ArchiveFileSafety.IsStrictlyUnderDirectoryBothWays(normalizedStaging, upscaledRoot)
        )
        {
            error =
                $"journal staging temp path '{stagingPath}' is outside upscaled root '{upscaledRoot}' in its normalized or symlink-resolved physical path";
            return false;
        }

        if (!IsRevertStagingName(record, stagingName))
        {
            error =
                $"journal staging temp path '{stagingPath}' is not a safe replacement temp name beside the merged archive";
            return false;
        }

        error = null;
        return true;
    }

    private static bool IsRevertStagingName(ChapterMergeJournalRecord record, string name)
    {
        if (!TempSiblingPath.IsReplacementName(name))
        {
            return false;
        }

        var candidates = new List<string>();
        if (record.ResultingOriginalParts is not null)
        {
            foreach (OriginalChapterPart part in record.ResultingOriginalParts)
            {
                if (!string.IsNullOrWhiteSpace(part.FileName))
                {
                    candidates.Add(part.FileName);
                }
            }
        }

        if (
            candidates.Count == 0
            && !string.IsNullOrWhiteSpace(record.TargetFullPath)
            && !string.IsNullOrWhiteSpace(Path.GetFileName(record.TargetFullPath))
        )
        {
            candidates.Add(Path.GetFileName(record.TargetFullPath));
        }

        foreach (string candidate in candidates)
        {
            if (
                IsWriterStagingName(name, candidate, "restore")
                || IsWriterStagingName(name, candidate, "merge")
            )
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    ///     Validates one merge staging temp path: it must be the writer's safe replacement sibling of
    ///     <paramref name="normalizedTarget" /> under <paramref name="normalizedRoot" /> and carry the
    ///     exact name shape <see cref="TempSiblingPath.For" /> produces for the "merge" label.
    /// </summary>
    internal static bool TryValidateMergeStagingTempPath(
        string? stagingPath,
        string normalizedTarget,
        string normalizedRoot,
        string label,
        out string? error
    )
    {
        if (string.IsNullOrWhiteSpace(stagingPath))
        {
            error = $"journal {label} path is missing";
            return false;
        }

        if (!PhysicalPathResolver.TryNormalizeFullPath(stagingPath, out string normalizedStaging))
        {
            error = $"journal {label} path '{stagingPath}' is invalid";
            return false;
        }

        if (!ArchiveFileSafety.IsStrictlyUnderDirectoryBothWays(normalizedStaging, normalizedRoot))
        {
            error =
                $"journal {label} path '{stagingPath}' is outside library root '{normalizedRoot}' in its normalized or symlink-resolved physical path";
            return false;
        }

        if (
            !string.Equals(
                Path.GetDirectoryName(normalizedStaging),
                Path.GetDirectoryName(normalizedTarget),
                PathComparison
            )
        )
        {
            error = $"journal {label} path '{stagingPath}' is not a sibling of the target";
            return false;
        }

        string stagingName = Path.GetFileName(normalizedStaging);
        if (
            !TempSiblingPath.IsReplacementName(stagingName)
            || !IsWriterStagingName(stagingName, Path.GetFileName(normalizedTarget), "merge")
        )
        {
            error =
                $"journal {label} path '{stagingPath}' is not a safe merge staging temp name beside the target";
            return false;
        }

        error = null;
        return true;
    }

    private static bool IsWriterStagingName(string name, string destinationFileName, string label)
    {
        string stem = Path.GetFileNameWithoutExtension(destinationFileName);
        if (stem.Length > 40)
        {
            stem = stem[..40];
        }

        string extension = Path.GetExtension(destinationFileName);
        string prefix = $".{stem}.{label}.";
        string suffix = $"{extension}.tmp";
        if (
            name.Length <= prefix.Length + suffix.Length
            || !name.StartsWith(prefix, StringComparison.Ordinal)
            || !name.EndsWith(suffix, StringComparison.Ordinal)
        )
        {
            return false;
        }

        string middle = name[prefix.Length..^suffix.Length];
        if (middle.Length != 32)
        {
            return false;
        }

        foreach (char c in middle)
        {
            if (!Uri.IsHexDigit(c))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    ///     Validates that <paramref name="normalizedPath" /> is not one of the journal's recorded
    ///     staging temp paths, or that it is a safely bound staging temp sibling of the matching
    ///     target. Returns true when the path is not a recorded staging path at all.
    /// </summary>
    internal static bool TryValidateRecordStagingTempPath(
        ChapterMergeJournalRecord record,
        string normalizedPath,
        out bool isStagingPath,
        out string? error
    )
    {
        isStagingPath = false;
        error = null;
        bool matchesNormal = IsSameNormalizedPath(normalizedPath, record.StagingTempPath);
        bool matchesUpscaled = IsSameNormalizedPath(
            normalizedPath,
            record.Upscaled?.StagingTempPath
        );
        bool matchesRevert =
            record.Revert?.StagingTempPaths is not null
            && record.Revert.StagingTempPaths.Any(path =>
                IsSameNormalizedPath(normalizedPath, path)
            );
        if (!matchesNormal && !matchesUpscaled && !matchesRevert)
        {
            return true;
        }

        isStagingPath = true;
        if (
            !TryResolveTargetLayout(
                record,
                out string normalizedRoot,
                out string normalizedTarget,
                out string targetRelative,
                out string normalizedUpscaledRoot,
                out string? layoutError
            )
        )
        {
            error = $"the journal target layout is invalid: {layoutError}";
            return false;
        }

        if (
            matchesNormal
            && !TryValidateMergeStagingTempPath(
                record.StagingTempPath,
                normalizedTarget,
                normalizedRoot,
                "staging temp",
                out error
            )
        )
        {
            return false;
        }

        if (matchesUpscaled)
        {
            if (string.IsNullOrWhiteSpace(record.Upscaled?.TargetFullPath))
            {
                error = "journal upscaled staging temp has no upscaled target";
                return false;
            }

            string expectedUpscaled;
            try
            {
                expectedUpscaled = Path.GetFullPath(
                    Path.Combine(normalizedUpscaledRoot, targetRelative)
                );
            }
            catch
            {
                error = "journal upscaled target path is invalid";
                return false;
            }

            if (
                !PhysicalPathResolver.TryNormalizeFullPath(
                    expectedUpscaled,
                    out string normalizedExpectedUpscaled
                )
                || !ArchiveFileSafety.IsStrictlyUnderDirectoryBothWays(
                    normalizedExpectedUpscaled,
                    normalizedUpscaledRoot
                )
            )
            {
                error = "journal upscaled target path is invalid";
                return false;
            }

            if (
                !TryValidateMergeStagingTempPath(
                    record.Upscaled!.StagingTempPath,
                    normalizedExpectedUpscaled,
                    normalizedUpscaledRoot,
                    "upscaled staging temp",
                    out error
                )
            )
            {
                return false;
            }
        }

        if (matchesRevert)
        {
            string targetDirectory = Path.GetDirectoryName(normalizedTarget) ?? normalizedRoot;
            string expectedUpscaled;
            try
            {
                expectedUpscaled = Path.GetFullPath(
                    Path.Combine(normalizedUpscaledRoot, targetRelative)
                );
            }
            catch
            {
                error = "journal upscaled target path is invalid";
                return false;
            }

            string upscaledDirectory = Path.GetDirectoryName(expectedUpscaled)
                ?? normalizedUpscaledRoot;
            if (
                !TryValidateRevertStagingPath(
                    record,
                    normalizedPath,
                    targetDirectory,
                    upscaledDirectory,
                    normalizedRoot,
                    normalizedUpscaledRoot,
                    out error
                )
            )
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsSameNormalizedPath(string normalizedPath, string? candidatePath)
    {
        if (string.IsNullOrWhiteSpace(candidatePath))
        {
            return false;
        }

        return PhysicalPathResolver.TryNormalizeFullPath(candidatePath, out string normalized)
            && string.Equals(normalizedPath, normalized, PathComparison);
    }

    private static bool MatchesResultingPartFileName(
        ChapterMergeJournalRecord record,
        string partPath
    )
    {
        if (record.ResultingOriginalParts is null || record.ResultingOriginalParts.Count == 0)
        {
            return true;
        }

        string fileName = Path.GetFileName(partPath);
        return record.ResultingOriginalParts.Any(part =>
            !string.IsNullOrWhiteSpace(part.FileName)
            && string.Equals(part.FileName, fileName, PathComparison)
        );
    }

    private static bool IsSafetyArtifactName(string fileName) =>
        fileName.StartsWith(TempSiblingPath.SafetyTempPrefix, StringComparison.Ordinal);

    private static bool IsSiblingBackupOf(
        string backupPath,
        string normalizedTarget,
        string normalizedRoot,
        string label,
        out string? error
    )
    {
        if (!PhysicalPathResolver.TryNormalizeFullPath(backupPath, out string normalizedBackup))
        {
            error = $"journal {label} path '{backupPath}' is invalid";
            return false;
        }

        if (!ArchiveFileSafety.IsStrictlyUnderDirectoryBothWays(normalizedBackup, normalizedRoot))
        {
            error =
                $"journal {label} path '{backupPath}' is not strictly inside library root '{normalizedRoot}' in both its normalized lexical and symlink-resolved physical paths";
            return false;
        }

        if (
            !string.Equals(
                Path.GetDirectoryName(normalizedBackup),
                Path.GetDirectoryName(normalizedTarget),
                PathComparison
            )
        )
        {
            error = $"journal {label} path '{backupPath}' is not a sibling of the target";
            return false;
        }

        string backupName = Path.GetFileName(normalizedBackup);
        if (!backupName.StartsWith(TempSiblingPath.BackupSafetyPrefix, StringComparison.Ordinal))
        {
            error = $"journal {label} path '{backupPath}' is not a durable backup artifact name";
            return false;
        }

        string targetExtension = Path.GetExtension(normalizedTarget);
        if (
            !string.Equals(
                Path.GetExtension(normalizedBackup),
                targetExtension,
                StringComparison.OrdinalIgnoreCase
            )
        )
        {
            error =
                $"journal {label} path '{backupPath}' does not have the target archive extension '{targetExtension}'";
            return false;
        }

        error = null;
        return true;
    }

    private static bool IsUnderRoot(
        string path,
        string normalizedRoot,
        string label,
        out string? error
    )
    {
        if (!PhysicalPathResolver.TryNormalizeFullPath(path, out string normalized))
        {
            error = $"journal {label} path '{path}' is invalid";
            return false;
        }

        if (!ArchiveFileSafety.IsStrictlyUnderDirectoryBothWays(normalized, normalizedRoot))
        {
            error =
                $"journal {label} path '{path}' is outside library root '{normalizedRoot}' in its normalized or symlink-resolved physical path";
            return false;
        }

        error = null;
        return true;
    }

    private static bool IsUnderAdditionalRoot(
        string path,
        IReadOnlyCollection<string> normalizedAdditionalRoots,
        string label,
        out string? error
    )
    {
        if (!PhysicalPathResolver.TryNormalizeFullPath(path, out string normalized))
        {
            error = $"journal {label} path '{path}' is invalid";
            return false;
        }

        foreach (string additionalRoot in normalizedAdditionalRoots)
        {
            if (ArchiveFileSafety.IsStrictlyUnderDirectoryBothWays(normalized, additionalRoot))
            {
                error = null;
                return true;
            }
        }

        error =
            $"journal {label} path '{path}' is outside the recorded library and additional roots";
        return false;
    }

    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static StringComparer PathComparer =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static void ValidateOperationId(string operationId)
    {
        if (!IsValidOperationId(operationId))
        {
            throw new ArgumentException(
                "operation id must be non-empty and contain only letters, digits, '-' or '_'",
                nameof(operationId)
            );
        }
    }
}
