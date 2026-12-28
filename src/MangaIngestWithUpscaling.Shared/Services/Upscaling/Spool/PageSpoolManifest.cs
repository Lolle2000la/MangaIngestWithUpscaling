using System.Text.Json;
using System.Text.Json.Serialization;

namespace MangaIngestWithUpscaling.Shared.Services.Upscaling.Spool;

/// <summary>
///     The durable description of one spool attempt: what task it serves, under which identities,
///     and which pages it expects. Written atomically at attempt creation and read back on adoption
///     to decide whether an existing attempt matches the incoming request.
/// </summary>
public sealed class PageSpoolManifest
{
    /// <summary>The manifest schema this build writes and understands.</summary>
    public const int CurrentSchemaVersion = 1;

    [JsonPropertyName("schema_version")]
    public int SchemaVersion { get; set; } = CurrentSchemaVersion;

    [JsonPropertyName("task_key")]
    public string TaskKey { get; set; } = string.Empty;

    [JsonPropertyName("task_id")]
    public int? TaskId { get; set; }

    [JsonPropertyName("attempt_id")]
    public string AttemptId { get; set; } = string.Empty;

    [JsonPropertyName("created_utc")]
    public DateTime CreatedUtc { get; set; }

    [JsonPropertyName("identity")]
    public string Identity { get; set; } = string.Empty;

    [JsonPropertyName("engine_identity")]
    public string EngineIdentity { get; set; } = string.Empty;

    [JsonPropertyName("pipeline_fingerprint")]
    public string PipelineFingerprint { get; set; } = string.Empty;

    [JsonPropertyName("source_fingerprint")]
    public string SourceFingerprint { get; set; } = string.Empty;

    [JsonPropertyName("destination_identity")]
    public string? DestinationIdentity { get; set; }

    [JsonPropertyName("source_path")]
    public string? SourcePath { get; set; }

    [JsonPropertyName("pages")]
    public List<PageSpoolPageDescriptor> Pages { get; set; } = [];
}

[JsonSourceGenerationOptions(WriteIndented = false)]
[JsonSerializable(typeof(PageSpoolManifest))]
[JsonSerializable(typeof(PageSpoolJournal))]
// The journal's optional per-page metadata rides on the marker DTO shape, so the spool context
// must generate it too (source generation does not infer it from the PageSpoolJournal member).
[JsonSerializable(typeof(PageUpscaleJsonDto))]
public partial class PageSpoolJsonContext : JsonSerializerContext { }

/// <summary>
///     File helpers for the spool's small durable files. Every write goes to a unique temp file in
///     the same directory, is flushed to disk, and is then moved over the target, so a crash mid-write
///     can never leave a half-written manifest, STATE or journal line where a reader would trust it.
/// </summary>
internal static class PageSpoolFileIo
{
    public static void WriteAllTextAtomic(string path, string contents)
    {
        string? directory = Path.GetDirectoryName(path);
        if (directory is null)
        {
            throw new IOException($"Cannot resolve the directory of '{path}'.");
        }

        string temp = Path.Combine(directory, $"{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (
                FileStream stream = new(
                    temp,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    4096,
                    FileOptions.Asynchronous
                )
            )
            {
                using StreamWriter writer = new(stream);
                writer.Write(contents);
                writer.Flush();
                stream.Flush(flushToDisk: true);
            }

            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            TryDelete(temp);
            throw;
        }
    }

    public static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
            // Best-effort cleanup only; a leftover temp is reclaimed by the next sweep.
        }
    }

    /// <summary>
    ///     Deletes orphan <c>*.tmp*</c> files under <paramref name="directory"/>. A temp file only
    ///     ever belongs to a write that died before committing, so nothing else can reach it; call
    ///     under the attempt lock so a live writer's temp is not pulled out from under it.
    /// </summary>
    public static void DeleteOrphanTempFiles(string directory)
    {
        try
        {
            if (!Directory.Exists(directory))
            {
                return;
            }

            foreach (string temp in Directory.EnumerateFiles(directory, "*.tmp*"))
            {
                TryDelete(temp);
            }
        }
        catch (IOException)
        {
            // Best effort; the adoption or sweep must not fail over an undeletable temp.
        }
    }
}
