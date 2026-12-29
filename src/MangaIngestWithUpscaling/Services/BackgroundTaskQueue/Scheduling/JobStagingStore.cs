using System.Text.Json;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling.Spool;

namespace MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling;

/// <summary>
///     Durable manifest written by <c>PrepareRepairTask</c> and consumed by <c>UpscalePagesTask</c>
///     and <c>CommitRepairTask</c>, replacing the non-durable in-memory <c>RemoteRepairState</c>
///     dictionary for DAG repair jobs.
/// </summary>
public sealed record DurableRepairManifest(
    int ChapterId,
    int UpscalerProfileId,
    string OriginalPath,
    string UpscaledPath,
    IReadOnlyList<string> MissingPages,
    IReadOnlyList<string> ExtraPages,
    string WorkDirectory,
    string UpscaledDirectory,
    string UpscaledMissingCbz,
    string? SourceFingerprint,
    DateTime CreatedAtUtc
);

/// <summary>
///     Durable handoff record written by <c>UpscalePagesTask</c> and consumed by
///     <c>FinalizeUpscaleTask</c> so finalization survives server restarts without holding a GPU
///     slot during archive assembly, DB commit, or external notifications.
/// </summary>
public sealed record DurableUpscaleStage(
    int ChapterId,
    int UpscalerProfileId,
    bool UpdateIfProfileNew,
    string? StagedArchivePath,
    string? SourceFingerprint,
    string? EngineIdentity,
    DateTime CreatedAtUtc,
    int? OriginalLibraryId = null,
    int? PlannedMangaId = null,
    string? PlannedRelativePath = null,
    string? PlannedFileName = null,
    string? OldTargetPath = null,
    IReadOnlyList<PageUpscaleMetadata>? RenderedPages = null,
    IReadOnlyList<string>? RunPrivateArtifacts = null
);

/// <summary>
///     Manages durable per-job staging directories under <c>{spoolParent}/staging/{key}/</c>.
///     Writes are atomic (temp file + rename) so a crash never leaves a half-written manifest.
/// </summary>
public sealed class JobStagingStore(PageSpoolStore spoolStore, ILogger<JobStagingStore> logger)
{
    public const string RepairManifestFileName = "repair-manifest.json";
    public const string UpscaleStageFileName = "upscale-stage.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        AllowTrailingCommas = true,
    };

    public string StagingRoot => Path.Combine(spoolStore.SpoolParent, "staging");

    public string GetStagingDirectory(string stagingKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stagingKey);
        string safeKey = PageSpoolStore.GetSanitizedTaskKey(stagingKey);
        return Path.Combine(StagingRoot, safeKey);
    }

    public IReadOnlyList<string> EnumerateStagingDirectories()
    {
        string root = StagingRoot;
        if (!Directory.Exists(root))
        {
            return [];
        }

        return [.. Directory.EnumerateDirectories(root)];
    }

    /// <summary>
    ///     Deletes staging directories whose directory name does not match any raw or sanitized key
    ///     in <paramref name="activeKeys" /> and whose last-write time is older than
    ///     <paramref name="minAge" />.
    /// </summary>
    public int DeleteOrphanedStagingDirectories(IReadOnlySet<string> activeKeys, TimeSpan minAge)
    {
        string root = StagingRoot;
        if (!Directory.Exists(root))
        {
            return 0;
        }

        HashSet<string> allowedNames = new(StringComparer.Ordinal);
        foreach (string key in activeKeys)
        {
            if (string.IsNullOrWhiteSpace(key))
            {
                continue;
            }

            allowedNames.Add(key);
            allowedNames.Add(PageSpoolStore.GetSanitizedTaskKey(key));
        }

        DateTime cutoffUtc = DateTime.UtcNow - minAge;
        int deleted = 0;

        foreach (string dir in EnumerateStagingDirectories())
        {
            string dirName = Path.GetFileName(dir);
            if (allowedNames.Contains(dirName))
            {
                continue;
            }

            try
            {
                if (Directory.GetLastWriteTimeUtc(dir) > cutoffUtc)
                {
                    continue;
                }

                CleanupReferencedArtifacts(dir);
                Directory.Delete(dir, recursive: true);
                deleted++;
            }
            catch (Exception ex)
            {
                logger.LogWarning(
                    ex,
                    "Failed to delete orphaned job staging directory {Directory}; leaving for next cleanup pass.",
                    dir
                );
            }
        }

        return deleted;
    }

    public async Task WriteRepairManifestAsync(
        string stagingKey,
        DurableRepairManifest manifest,
        CancellationToken cancellationToken = default
    )
    {
        await WriteJsonAtomicAsync(
                GetStagingDirectory(stagingKey),
                RepairManifestFileName,
                manifest,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    public Task<DurableRepairManifest?> TryReadRepairManifestAsync(
        string stagingKey,
        CancellationToken cancellationToken = default
    ) =>
        TryReadJsonAsync<DurableRepairManifest>(
            GetStagingDirectory(stagingKey),
            RepairManifestFileName,
            cancellationToken
        );

    public async Task WriteUpscaleStageAsync(
        string stagingKey,
        DurableUpscaleStage stage,
        CancellationToken cancellationToken = default
    )
    {
        await WriteJsonAtomicAsync(
                GetStagingDirectory(stagingKey),
                UpscaleStageFileName,
                stage,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    public Task<DurableUpscaleStage?> TryReadUpscaleStageAsync(
        string stagingKey,
        CancellationToken cancellationToken = default
    ) =>
        TryReadJsonAsync<DurableUpscaleStage>(
            GetStagingDirectory(stagingKey),
            UpscaleStageFileName,
            cancellationToken
        );

    public void DeleteStaging(string? stagingKey)
    {
        if (string.IsNullOrWhiteSpace(stagingKey))
        {
            return;
        }

        string dir = GetStagingDirectory(stagingKey);
        if (!Directory.Exists(dir))
        {
            return;
        }

        try
        {
            Directory.Delete(dir, recursive: true);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Failed to delete job staging directory {Directory}; leaving for periodic cleanup.",
                dir
            );
        }
    }

    private void CleanupReferencedArtifacts(string stagingDir)
    {
        string stagePath = Path.Combine(stagingDir, UpscaleStageFileName);
        if (File.Exists(stagePath))
        {
            try
            {
                string json = File.ReadAllText(stagePath);
                DurableUpscaleStage? stage = JsonSerializer.Deserialize<DurableUpscaleStage>(
                    json,
                    JsonOptions
                );
                if (stage is not null)
                {
                    DeleteUpscaleRunArtifactIfSafe(stage.StagedArchivePath);
                    if (stage.RunPrivateArtifacts is not null)
                    {
                        foreach (string artifactPath in stage.RunPrivateArtifacts)
                        {
                            DeleteUpscaleRunArtifactIfSafe(artifactPath);
                        }
                    }
                }
            }
            catch (Exception ex)
                when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(
                    ex,
                    "Failed to read orphaned upscale stage manifest {Path}; removing staging directory anyway.",
                    stagePath
                );
            }
        }

        string repairPath = Path.Combine(stagingDir, RepairManifestFileName);
        if (File.Exists(repairPath))
        {
            try
            {
                string json = File.ReadAllText(repairPath);
                DurableRepairManifest? manifest = JsonSerializer.Deserialize<DurableRepairManifest>(
                    json,
                    JsonOptions
                );
                if (manifest is not null)
                {
                    DeleteRepairWorkDirectoryIfSafe(manifest.WorkDirectory);
                }
            }
            catch (Exception ex)
                when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(
                    ex,
                    "Failed to read orphaned repair manifest {Path}; removing staging directory anyway.",
                    repairPath
                );
            }
        }
    }

    private void DeleteUpscaleRunArtifactIfSafe(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        string fileName = Path.GetFileName(path);
        if (!TempSiblingPath.IsUpscaleRunArtifactName(fileName) || !File.Exists(path))
        {
            return;
        }

        try
        {
            File.Delete(path);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to delete orphaned upscale run artifact {Path}.", path);
        }
    }

    private void DeleteRepairWorkDirectoryIfSafe(string? workDirectory)
    {
        if (string.IsNullOrWhiteSpace(workDirectory) || !Directory.Exists(workDirectory))
        {
            return;
        }

        string normalizedWorkDir = Path.GetFullPath(workDirectory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string dirName = Path.GetFileName(normalizedWorkDir);
        if (!dirName.StartsWith("manga_repair_", StringComparison.Ordinal))
        {
            return;
        }

        string? parentDir = Path.GetDirectoryName(normalizedWorkDir);
        string normalizedTempDir = Path.GetFullPath(Path.GetTempPath())
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (
            parentDir is null
            || !string.Equals(
                parentDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                normalizedTempDir,
                StringComparison.Ordinal
            )
        )
        {
            return;
        }

        try
        {
            var dirInfo = new DirectoryInfo(normalizedWorkDir);
            if (
                dirInfo.LinkTarget is not null
                || (dirInfo.Attributes & FileAttributes.ReparsePoint) != 0
            )
            {
                logger.LogWarning(
                    "Refusing to delete orphaned repair work directory {Directory} because it is a symlink or reparse point.",
                    normalizedWorkDir
                );
                return;
            }

            Directory.Delete(normalizedWorkDir, recursive: true);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Failed to delete orphaned repair work directory {Directory}.",
                normalizedWorkDir
            );
        }
    }

    private static async Task WriteJsonAtomicAsync<T>(
        string directory,
        string fileName,
        T value,
        CancellationToken cancellationToken
    )
    {
        Directory.CreateDirectory(directory);
        string finalPath = Path.Combine(directory, fileName);
        string tempPath = $"{finalPath}.{Guid.NewGuid():N}.tmp";

        try
        {
            await using (
                FileStream stream = new(
                    tempPath,
                    FileMode.Create,
                    FileAccess.Write,
                    FileShare.None,
                    bufferSize: 4096,
                    FileOptions.Asynchronous | FileOptions.WriteThrough
                )
            )
            {
                await JsonSerializer
                    .SerializeAsync(stream, value, JsonOptions, cancellationToken)
                    .ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            File.Move(tempPath, finalPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try
                {
                    File.Delete(tempPath);
                }
                catch { }
            }
        }
    }

    private static async Task<T?> TryReadJsonAsync<T>(
        string directory,
        string fileName,
        CancellationToken cancellationToken
    )
        where T : class
    {
        string path = Path.Combine(directory, fileName);
        if (!File.Exists(path))
        {
            return null;
        }

        await using FileStream stream = new(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 4096,
            FileOptions.Asynchronous | FileOptions.SequentialScan
        );
        return await JsonSerializer
            .DeserializeAsync<T>(stream, JsonOptions, cancellationToken)
            .ConfigureAwait(false);
    }
}
