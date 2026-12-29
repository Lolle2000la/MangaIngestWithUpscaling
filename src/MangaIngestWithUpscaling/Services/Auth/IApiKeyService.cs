using MangaIngestWithUpscaling.Data;

namespace MangaIngestWithUpscaling.Services.Auth;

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
