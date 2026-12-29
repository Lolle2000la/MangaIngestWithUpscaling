using MangaIngestWithUpscaling.Data;

namespace MangaIngestWithUpscaling.Services.Auth;

/// <summary>
/// Controls what happens to the source API key when creating a new key from it.
/// </summary>
public enum ApiKeyRotationMode
{
    /// <summary>Leave the source key unchanged (clone only).</summary>
    None = 0,

    /// <summary>Revoke the source key immediately upon creating the replacement.</summary>
    RevokeImmediately = 1,

    /// <summary>Apply or update an expiration timestamp on the source key for graceful rollover.</summary>
    SetSourceExpiry = 2,
}

/// <summary>
/// Result of creating a new API key. <see cref="PlaintextKey"/> is returned once at creation time
/// and is never persisted.
/// </summary>
public sealed record CreateApiKeyResult(ApiKey ApiKey, string PlaintextKey);

public interface IApiKeyService
{
    Task<CreateApiKeyResult> CreateAsync(
        string name,
        string? description,
        IEnumerable<string> scopes,
        DateTime? expiresAtUtc,
        string? createdByUserId,
        CancellationToken cancellationToken = default
    );

    Task<CreateApiKeyResult> RotateAsync(
        int sourceKeyId,
        string name,
        string? description,
        IEnumerable<string> scopes,
        DateTime? expiresAtUtc,
        ApiKeyRotationMode rotationMode,
        DateTime? sourceExpiresAtUtc,
        string? createdByUserId,
        CancellationToken cancellationToken = default
    );

    Task<List<ApiKey>> ListAsync(CancellationToken cancellationToken = default);

    Task<bool> UpdateMetadataAsync(
        int id,
        string name,
        string? description,
        CancellationToken cancellationToken = default
    );

    Task<bool> RevokeAsync(int id, CancellationToken cancellationToken = default);

    Task<bool> DeleteAsync(int id, CancellationToken cancellationToken = default);
}
