using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using Microsoft.Extensions.Logging;

namespace MangaIngestWithUpscaling.Services.MetadataHandling;

/// <summary>
///     Lifecycle phase of a durable whole-manga rename journal. The phase alone is never trusted as
///     proof of the database state: recovery always re-witnesses the commit from the live database
///     (see <see cref="MangaRenameService" />) before rolling forward or back.
/// </summary>
public enum MangaRenameJournalPhase
{
    /// <summary>Journal written before any filesystem mutation; backups not yet created.</summary>
    Prepared,

    /// <summary>Every filesystem mutation is done; the database transaction is about to start.</summary>
    Committing,

    /// <summary>The database title/relative-path transaction committed.</summary>
    DbCommitted,

    /// <summary>Post-commit cleanup (backups, empty directories) is in progress.</summary>
    Cleanup,

    /// <summary>Everything finished; the journal is deleted immediately after this is written.</summary>
    Completed,
}

/// <summary>
///     A significant filesystem action recorded in the journal. Actions are appended in execution
///     order and rolled back in reverse order.
/// </summary>
/// <remarks>
///     The <c>*Started</c> entries are <strong>intents</strong>: they are durably persisted
///     (with <see cref="CancellationToken.None" />) <em>before</em> the mutation they describe, so a
///     crash between the intent write and the completion action still leaves recovery with proof
///     that the mutation was about to happen. Rollback never trusts <see cref="Actions" /> alone:
///     it re-witnesses the filesystem state, and the intents only widen the set of bytes rollback
///     is allowed to overwrite (see <see cref="MangaRenameService" />).
/// </remarks>
public enum MangaRenameJournalAction
{
    /// <summary>A backup copy of a file that will be rewritten or moved was created.</summary>
    BackupCreated,

    /// <summary>
    ///     Intent: the original chapter archive's ComicInfo Series rewrite was about to start and
    ///     this was persisted before the rewrite.
    /// </summary>
    MetadataRewriteStarted,

    /// <summary>The original chapter archive's ComicInfo Series was rewritten to the target title.</summary>
    MetadataRewritten,

    /// <summary>Intent: the original chapter archive move was about to start, persisted before it.</summary>
    OriginalMoveStarted,

    /// <summary>The original chapter archive was moved from its old to its new relative path.</summary>
    OriginalMoved,

    /// <summary>A backup copy of the upscaled twin was created.</summary>
    UpscaledBackedUp,

    /// <summary>
    ///     Intent: the upscaled twin's ComicInfo Series rewrite was about to start and this was
    ///     persisted before the rewrite.
    /// </summary>
    UpscaledMetadataRewriteStarted,

    /// <summary>The upscaled twin's ComicInfo Series was rewritten to the target title.</summary>
    UpscaledMetadataRewritten,

    /// <summary>Intent: the upscaled twin move was about to start, persisted before it.</summary>
    UpscaledMoveStarted,

    /// <summary>The upscaled twin was moved to its new path.</summary>
    UpscaledMoved,

    /// <summary>A destination directory was created by this operation.</summary>
    CreatedDirectory,
}

/// <summary>
///     SHA-256 plus byte length of a file, recorded so rollback can prove a restored backup and a
///     moved file carry the expected bytes before trusting them.
/// </summary>
public sealed class MangaRenameJournalFingerprint
{
    public string Sha256 { get; set; } = string.Empty;
    public long Length { get; set; }
}

/// <summary>
///     Per-chapter plan and progress record inside a rename journal. Paths are recorded as the
///     operation resolved them (absolute, validated under the library roots at pre-flight time);
///     recovery re-validates containment before touching any of them.
/// </summary>
public sealed class MangaRenameJournalChapterEntry
{
    public int ChapterId { get; set; }
    public string FileName { get; set; } = string.Empty;
    public string OldRelativePath { get; set; } = string.Empty;
    public string NewRelativePath { get; set; } = string.Empty;
    public string OldOriginalFullPath { get; set; } = string.Empty;
    public string NewOriginalFullPath { get; set; } = string.Empty;
    public string? OldUpscaledFullPath { get; set; }
    public string? NewUpscaledFullPath { get; set; }

    /// <summary>Backup copy of the original archive taken before any rewrite or move.</summary>
    public string? OriginalBackupPath { get; set; }

    /// <summary>Fingerprint of the backup copy (the pre-rewrite original bytes).</summary>
    public MangaRenameJournalFingerprint? OriginalBackupFingerprint { get; set; }

    /// <summary>Backup copy of the upscaled twin, when one existed.</summary>
    public string? UpscaledBackupPath { get; set; }

    /// <summary>Fingerprint of the upscaled backup copy (the pre-rewrite upscaled bytes).</summary>
    public MangaRenameJournalFingerprint? UpscaledBackupFingerprint { get; set; }

    /// <summary>
    ///     Fingerprint of the original archive after its Series metadata was rewritten and before
    ///     it was moved. Used to prove a moved-back or restored file carries known bytes.
    /// </summary>
    public MangaRenameJournalFingerprint? OriginalRewrittenFingerprint { get; set; }

    /// <summary>Fingerprint of the upscaled twin after its Series metadata was rewritten.</summary>
    public MangaRenameJournalFingerprint? UpscaledRewrittenFingerprint { get; set; }

    /// <summary>
    ///     Never expected to be true: pre-flight refuses any unexpected target. Kept in the schema
    ///     so a future journal that records one stays readable.
    /// </summary>
    public bool PreExistingTargetUnexpected { get; set; }

    public List<MangaRenameJournalAction> Actions { get; set; } = [];

    /// <summary>Directories this operation created for the new title, shallowest first.</summary>
    public List<string> CreatedDirectories { get; set; } = [];
}

/// <summary>
///     Durable record of one whole-manga rename attempt, written before the first filesystem
///     mutation (including backups) so an interrupted rename can be rolled back or witnessed as
///     committed from the live database alone.
/// </summary>
public sealed class MangaRenameJournalRecord
{
    public int SchemaVersion { get; set; } = MangaRenameJournal.CurrentSchemaVersion;
    public string OperationId { get; set; } = string.Empty;
    public int MangaId { get; set; }
    public int LibraryId { get; set; }

    /// <summary>The library's not-upscaled root the journal and backups live under.</summary>
    public string NotUpscaledRoot { get; set; } = string.Empty;

    public string? UpscaledRoot { get; set; }
    public string OldTitle { get; set; } = string.Empty;
    public string TargetTitle { get; set; } = string.Empty;
    public bool AddOldTitleToOtherTitles { get; set; }

    /// <summary>Alternative titles present before the rename, for witness/audit only.</summary>
    public List<string> OldOtherTitles { get; set; } = [];

    public List<MangaRenameJournalChapterEntry> Chapters { get; set; } = [];
    public MangaRenameJournalPhase Phase { get; set; } = MangaRenameJournalPhase.Prepared;

    /// <summary>
    ///     Set and persisted before a pre-commit rollback starts, so a crash mid-rollback is
    ///     recognised and the rollback is completed instead of rolled forward.
    /// </summary>
    public bool RollbackRequested { get; set; }

    /// <summary>
    ///     Set and persisted (durably, with <see cref="CancellationToken.None" />) AFTER every
    ///     chapter has been restored and BEFORE any backup or the journal itself is deleted. A
    ///     recovery pass that finds this flag already set knows the files are fully restored and
    ///     must skip the chapter rollback and go straight to artifact cleanup, so a crash after
    ///     the backups were deleted (or a failed backup/journal delete) retries the cleanup
    ///     instead of failing on the now-missing backups.
    /// </summary>
    public bool RollbackCompleted { get; set; }

    public string? Error { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}

public enum MangaRenameJournalReadStatus
{
    Missing,
    Valid,
    Malformed,
    Foreign,
}

public sealed record MangaRenameJournalReadResult(
    MangaRenameJournalReadStatus Status,
    MangaRenameJournalRecord? Record,
    string? Error
);

/// <summary>
///     File-name rules and atomic IO for whole-manga rename journals. Every artifact this flow
///     creates carries the <see cref="TempSiblingPath.SafetyTempPrefix" /> (".miwu-") prefix so the
///     ingest scanner, orphan scans and empty-directory sweeps already skip or preserve it without
///     changes to those paths.
/// </summary>
public static class MangaRenameJournal
{
    public const int CurrentSchemaVersion = 1;

    /// <summary>Durable journal sibling in the not-upscaled root: <c>.miwu-manga-rename-journal-&lt;operationId&gt;.json</c>.</summary>
    public const string JournalFilePrefix =
        TempSiblingPath.SafetyTempPrefix + "manga-rename-journal-";

    /// <summary>Backup copy taken before a rewrite/move: <c>.miwu-rename-backup-&lt;operationId&gt;-&lt;chapterId&gt;-orig|up</c>.</summary>
    public const string BackupFilePrefix = TempSiblingPath.SafetyTempPrefix + "rename-backup-";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        Converters = { new JsonStringEnumConverter() },
    };

    public static string JournalFileName(string operationId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operationId);
        return $"{JournalFilePrefix}{operationId}.json";
    }

    public static string JournalPath(string notUpscaledRoot, string operationId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(notUpscaledRoot);
        return Path.Combine(notUpscaledRoot, JournalFileName(operationId));
    }

    public static string BackupFileName(string operationId, int chapterId, bool upscaled)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operationId);
        return $"{BackupFilePrefix}{operationId}-{chapterId}-{(upscaled ? "up" : "orig")}";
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

    /// <summary>True for durable rename journal file names (<c>.miwu-manga-rename-journal-*.json</c>).</summary>
    public static bool IsRenameJournalName(string name) =>
        name.StartsWith(JournalFilePrefix, StringComparison.Ordinal)
        && name.EndsWith(".json", StringComparison.Ordinal);

    /// <summary>True for rename backup artifacts (<c>.miwu-rename-backup-*</c>).</summary>
    public static bool IsRenameBackupName(string name) =>
        name.StartsWith(BackupFilePrefix, StringComparison.Ordinal);

    /// <summary>
    ///     Atomically writes the journal: unique sibling temp, flushed to disk, then same-directory
    ///     rename over the destination (the same crash-safety pattern as the chapter merge
    ///     journal). A crash leaves either the old journal or the complete new one.
    /// </summary>
    public static async Task WriteAsync(
        string journalPath,
        MangaRenameJournalRecord record,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(journalPath);
        ArgumentNullException.ThrowIfNull(record);
        if (record.SchemaVersion <= 0)
        {
            record.SchemaVersion = CurrentSchemaVersion;
        }

        record.UpdatedAtUtc = DateTime.UtcNow;
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(record, JsonOptions);
        string tempPath = TempSiblingPath.For(journalPath, "renamejournal");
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

            File.Move(tempPath, journalPath, overwrite: true);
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

    public static async Task<MangaRenameJournalReadResult> ReadAsync(
        string journalPath,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(journalPath);
        if (!File.Exists(journalPath))
        {
            return new MangaRenameJournalReadResult(
                MangaRenameJournalReadStatus.Missing,
                null,
                "journal file does not exist"
            );
        }

        try
        {
            FileInfo info = new(journalPath);
            if (info.LinkTarget is not null)
            {
                return new MangaRenameJournalReadResult(
                    MangaRenameJournalReadStatus.Foreign,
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

            MangaRenameJournalRecord? record;
            try
            {
                record = JsonSerializer.Deserialize<MangaRenameJournalRecord>(json, JsonOptions);
            }
            catch (JsonException ex)
            {
                return new MangaRenameJournalReadResult(
                    MangaRenameJournalReadStatus.Malformed,
                    null,
                    $"journal JSON is malformed: {ex.Message}"
                );
            }

            if (record is null)
            {
                return new MangaRenameJournalReadResult(
                    MangaRenameJournalReadStatus.Malformed,
                    null,
                    "journal JSON is empty"
                );
            }

            if (record.SchemaVersion != CurrentSchemaVersion)
            {
                return new MangaRenameJournalReadResult(
                    MangaRenameJournalReadStatus.Foreign,
                    null,
                    $"journal schema version {record.SchemaVersion} is not supported (expected {CurrentSchemaVersion})"
                );
            }

            if (!Enum.IsDefined(record.Phase))
            {
                return new MangaRenameJournalReadResult(
                    MangaRenameJournalReadStatus.Malformed,
                    null,
                    $"journal phase '{record.Phase}' is not supported"
                );
            }

            if (!IsValidOperationId(record.OperationId))
            {
                return new MangaRenameJournalReadResult(
                    MangaRenameJournalReadStatus.Malformed,
                    null,
                    "journal operation id is missing or invalid"
                );
            }

            string expectedName = JournalFileName(record.OperationId);
            if (
                !string.Equals(
                    Path.GetFileName(journalPath),
                    expectedName,
                    StringComparison.Ordinal
                )
            )
            {
                return new MangaRenameJournalReadResult(
                    MangaRenameJournalReadStatus.Foreign,
                    null,
                    $"journal file name does not match operation id '{record.OperationId}'"
                );
            }

            return new MangaRenameJournalReadResult(
                MangaRenameJournalReadStatus.Valid,
                record,
                null
            );
        }
        catch (IOException ex)
        {
            return new MangaRenameJournalReadResult(
                MangaRenameJournalReadStatus.Malformed,
                null,
                $"journal could not be read: {ex.Message}"
            );
        }
        catch (UnauthorizedAccessException ex)
        {
            return new MangaRenameJournalReadResult(
                MangaRenameJournalReadStatus.Malformed,
                null,
                $"journal could not be read: {ex.Message}"
            );
        }
    }

    public static void Delete(string journalPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(journalPath);
        if (File.Exists(journalPath))
        {
            File.Delete(journalPath);
        }
    }

    /// <summary>
    ///     Enumerates durable rename journal files directly inside <paramref name="root" /> (the
    ///     not-upscaled root, where journals are written). Symbolic links are never followed and
    ///     entries outside the normalized root are skipped. Paths are sorted ordinally.
    /// </summary>
    public static IReadOnlyList<string> EnumerateJournalFiles(string root)
    {
        if (
            string.IsNullOrWhiteSpace(root)
            || !PhysicalPathResolver.TryNormalizeFullPath(root, out string normalizedRoot)
            || !Directory.Exists(normalizedRoot)
        )
        {
            return [];
        }

        var results = new List<string>();
        try
        {
            foreach (string file in Directory.EnumerateFiles(normalizedRoot))
            {
                string name = Path.GetFileName(file);
                if (!IsRenameJournalName(name))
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
    ///     Computes the SHA-256 and byte length of <paramref name="path" />, or null when the file
    ///     does not exist. Streaming so large chapter archives never buffer fully in memory.
    /// </summary>
    public static async Task<MangaRenameJournalFingerprint?> ComputeFingerprintAsync(
        string path,
        CancellationToken cancellationToken = default
    )
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return null;
        }

        await using (
            var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                4096,
                FileOptions.Asynchronous | FileOptions.SequentialScan
            )
        )
        using (var sha256 = SHA256.Create())
        {
            byte[] hash = await sha256.ComputeHashAsync(stream, cancellationToken);
            return new MangaRenameJournalFingerprint
            {
                Sha256 = Convert.ToHexString(hash).ToLowerInvariant(),
                Length = stream.Length,
            };
        }
    }

    public static bool FingerprintsMatch(
        MangaRenameJournalFingerprint? expected,
        MangaRenameJournalFingerprint? actual
    )
    {
        if (ReferenceEquals(expected, actual))
        {
            return true;
        }

        if (expected is null || actual is null)
        {
            return false;
        }

        return expected.Length == actual.Length
            && string.Equals(expected.Sha256, actual.Sha256, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    ///     Deletes a backup artifact if it exists. Returns <see langword="true" /> when the artifact
    ///     is gone afterwards (it was deleted, or it never existed); <see langword="false" /> when a
    ///     delete failed and the artifact was left in place, so the caller can keep the journal for a
    ///     later retry instead of leaking an invisible backup. Failures are logged, never thrown.
    /// </summary>
    public static bool TryDeleteBackup(string? backupPath, ILogger logger, string operationId)
    {
        if (string.IsNullOrWhiteSpace(backupPath))
        {
            return true;
        }

        try
        {
            if (File.Exists(backupPath))
            {
                File.Delete(backupPath);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(
                ex,
                "Could not delete rename backup {BackupPath} for operation {OperationId}; the artifact was left in place.",
                backupPath,
                operationId
            );
            return false;
        }

        // Re-check: a delete can silently no-op if the file reappeared between the check and the
        // delete. Only report success once the path is genuinely gone.
        return !File.Exists(backupPath);
    }

    /// <summary>
    ///     True when <paramref name="path" /> normalises to a full path strictly inside
    ///     <paramref name="root" /> (after resolving symlinks on both). Never throws; an unresolvable
    ///     or empty path returns <see langword="false" />.
    /// </summary>
    public static bool IsStrictlyUnderRoot(string? path, string? root)
    {
        if (
            string.IsNullOrWhiteSpace(path)
            || string.IsNullOrWhiteSpace(root)
            || !PhysicalPathResolver.TryNormalizeFullPath(path, out string normalizedPath)
            || !PhysicalPathResolver.TryNormalizeFullPath(root, out string normalizedRoot)
        )
        {
            return false;
        }

        return ArchiveFileSafety.IsStrictlyUnderDirectory(normalizedPath, normalizedRoot);
    }

    /// <summary>
    ///     Fail-closed containment check for every path a rename journal references. Each original
    ///     path and the original backup must lie strictly under <paramref name="notUpscaledRoot" />;
    ///     each upscaled path and the upscaled backup must lie strictly under
    ///     <paramref name="upscaledRoot" /> (an upscaled path with no upscaled root is a refusal);
    ///     every created directory must lie strictly under one of the two roots. Throws
    ///     <see cref="InvalidOperationException" /> on the first violation so recovery and rollback
    ///     never touch a path the journal is not allowed to name.
    /// </summary>
    public static void ValidateEntryContainment(
        MangaRenameJournalRecord record,
        string notUpscaledRoot,
        string? upscaledRoot
    )
    {
        ArgumentNullException.ThrowIfNull(record);

        foreach (MangaRenameJournalChapterEntry entry in record.Chapters)
        {
            RequireStrictlyUnder(
                entry.OldOriginalFullPath,
                notUpscaledRoot,
                $"original source of chapter {entry.ChapterId}"
            );
            RequireStrictlyUnder(
                entry.NewOriginalFullPath,
                notUpscaledRoot,
                $"original target of chapter {entry.ChapterId}"
            );
            RequireStrictlyUnder(
                entry.OriginalBackupPath,
                notUpscaledRoot,
                $"original backup of chapter {entry.ChapterId}"
            );

            if (
                entry.OldUpscaledFullPath is not null
                || entry.NewUpscaledFullPath is not null
                || entry.UpscaledBackupPath is not null
            )
            {
                if (string.IsNullOrWhiteSpace(upscaledRoot))
                {
                    throw new InvalidOperationException(
                        $"rename journal '{record.OperationId}' references an upscaled path for chapter {entry.ChapterId} but the library has no upscaled root; refusing to touch uncontained bytes."
                    );
                }

                RequireStrictlyUnder(
                    entry.OldUpscaledFullPath,
                    upscaledRoot,
                    $"upscaled source of chapter {entry.ChapterId}"
                );
                RequireStrictlyUnder(
                    entry.NewUpscaledFullPath,
                    upscaledRoot,
                    $"upscaled target of chapter {entry.ChapterId}"
                );
                RequireStrictlyUnder(
                    entry.UpscaledBackupPath,
                    upscaledRoot,
                    $"upscaled backup of chapter {entry.ChapterId}"
                );
            }

            foreach (string directory in entry.CreatedDirectories)
            {
                if (
                    !IsStrictlyUnderRoot(directory, notUpscaledRoot)
                    && !IsStrictlyUnderRoot(directory, upscaledRoot)
                )
                {
                    throw new InvalidOperationException(
                        $"rename journal '{record.OperationId}' created directory '{directory}' for chapter {entry.ChapterId} is not strictly under any configured library root; refusing to touch uncontained bytes."
                    );
                }
            }
        }
    }

    private static void RequireStrictlyUnder(string? path, string? root, string description)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            // A null/empty optional path (no upscaled twin, no backup recorded) is not a violation.
            return;
        }

        if (!IsStrictlyUnderRoot(path, root))
        {
            throw new InvalidOperationException(
                $"rename journal path for the {description} ('{path}') is not strictly under its configured library root ('{root}'); refusing to touch uncontained bytes."
            );
        }
    }
}
