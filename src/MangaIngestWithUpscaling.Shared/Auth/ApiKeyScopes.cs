namespace MangaIngestWithUpscaling.Shared.Auth;

/// <summary>
/// Authorization policy names for API key endpoints.
/// </summary>
public static class ApiKeyPolicies
{
    public const string WorkerUpscale = "ApiKey:worker:upscale";
}

/// <summary>
/// Describes an API key scope for UI display and validation.
/// </summary>
public sealed record ApiKeyScopeDefinition(string Value, string DisplayName, string Description);

/// <summary>
/// Well-known API key scopes and normalization helpers.
/// </summary>
public static class ApiKeyScopes
{
    /// <summary>
    /// Allows a remote worker to connect to the gRPC upscaling distribution service.
    /// </summary>
    public const string WorkerUpscale = "worker:upscale";

    public static IReadOnlyList<ApiKeyScopeDefinition> All { get; } =
    [
        new(
            WorkerUpscale,
            "Remote Worker Upscaling",
            "Connect to the gRPC upscaling service to claim, stream, and complete tasks."
        ),
    ];

    public static IReadOnlySet<string> ValidScopes { get; } =
        All.Select(s => s.Value).ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// Splits a space-delimited scope string into distinct, sorted scope tokens.
    /// </summary>
    public static IReadOnlyList<string> ParseScopes(string? scopes)
    {
        if (string.IsNullOrWhiteSpace(scopes))
        {
            return [];
        }

        return scopes
            .Split(
                (char[]?)null,
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries
            )
            .Distinct(StringComparer.Ordinal)
            .OrderBy(s => s, StringComparer.Ordinal)
            .ToArray();
    }

    /// <summary>
    /// Normalizes a sequence of scope tokens into a canonical space-delimited string.
    /// </summary>
    public static string NormalizeScopes(IEnumerable<string> scopes)
    {
        ArgumentNullException.ThrowIfNull(scopes);

        return string.Join(
            ' ',
            scopes
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Select(s => s.Trim())
                .Distinct(StringComparer.Ordinal)
                .OrderBy(s => s, StringComparer.Ordinal)
        );
    }

    /// <summary>
    /// Returns <c>true</c> if the space-delimited <paramref name="scopes"/> string grants
    /// <paramref name="requiredScope"/>.
    /// </summary>
    public static bool HasScope(string? scopes, string requiredScope)
    {
        if (string.IsNullOrWhiteSpace(scopes) || string.IsNullOrWhiteSpace(requiredScope))
        {
            return false;
        }

        return ParseScopes(scopes).Contains(requiredScope, StringComparer.Ordinal);
    }
}
