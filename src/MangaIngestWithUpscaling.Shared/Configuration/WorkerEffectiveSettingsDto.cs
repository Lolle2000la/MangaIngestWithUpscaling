using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MangaIngestWithUpscaling.Shared.Configuration;

/// <summary>
/// Effective runtime settings pushed from the server to a remote worker on handshake and settings
/// updates. Nullable properties represent overrides; null keeps the worker's local default.
/// </summary>
public sealed class WorkerEffectiveSettingsDto
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    public bool IsPaused { get; set; }
    public bool ManualJobsBypassQuietHours { get; set; }
    public QuietHoursConfig? QuietHours { get; set; }
    public List<string> DisabledCapabilities { get; set; } = [];
    public int? PageLookahead { get; set; }
    public bool? PageGrouping { get; set; }
    public int? TileSize { get; set; }
    public double? VramUtilizationFraction { get; set; }
    public bool? UseFp16 { get; set; }
    public int? MaxCachedSessions { get; set; }
    public AvifEncoder? AvifEncoder { get; set; }
    public AvifGpuChroma? AvifGpuChroma { get; set; }

    /// <summary>Serializes <paramref name="dto"/> to canonical JSON for wire transport and hashing.</summary>
    public static string ToJson(WorkerEffectiveSettingsDto dto) =>
        JsonSerializer.Serialize(dto, SerializerOptions);

    /// <summary>
    /// Deserializes a JSON payload into a <see cref="WorkerEffectiveSettingsDto"/>, returning null
    /// for null, empty, whitespace, or invalid JSON.
    /// </summary>
    public static WorkerEffectiveSettingsDto? FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<WorkerEffectiveSettingsDto>(json, SerializerOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Computes the first 16 uppercase hex characters of the SHA-256 hash of <paramref name="json"/>.</summary>
    public static string ComputeHash(string json)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(json));
        return Convert.ToHexString(hash)[..16];
    }
}
