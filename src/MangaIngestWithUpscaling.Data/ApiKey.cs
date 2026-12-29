using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using MangaIngestWithUpscaling.Shared.Data.Abstractions;

namespace MangaIngestWithUpscaling.Data;

/// <summary>
/// Server-global API key used to authenticate non-interactive clients (such as remote workers).
/// Only the SHA-256 hash and a short display prefix are stored after legacy key backfill.
/// </summary>
public class ApiKey : IHasCreatedAt
{
    public int Id { get; set; }

    [MaxLength(100)]
    public string Name { get; set; } = string.Empty;

    [MaxLength(500)]
    public string? Description { get; set; }

    [MaxLength(32)]
    public string KeyPrefix { get; set; } = string.Empty;

    /// <summary>
    /// Lowercase SHA-256 hex digest of the plaintext API key. Nullable only so existing rows from
    /// prior releases can be migrated before startup backfill populates the hash and clears
    /// <see cref="Key"/>.
    /// </summary>
    [MaxLength(64)]
    public string? KeyHash { get; set; }

    /// <summary>
    /// Space-delimited list of granted scope tokens (e.g. <c>worker:upscale</c>).
    /// </summary>
    [MaxLength(500)]
    public string Scopes { get; set; } = string.Empty;

    public DateTime CreatedAt { get; set; }

    public DateTime? ExpiresAtUtc { get; set; }

    public DateTime? RevokedAtUtc { get; set; }

    public DateTime? LastUsedAtUtc { get; set; }

    public string? CreatedByUserId { get; set; }

    [ForeignKey(nameof(CreatedByUserId))]
    public virtual ApplicationUser? CreatedByUser { get; set; }

    // Legacy columns retained for one release so startup C# migration can hash existing plaintext
    // keys (SQLite has no built-in SHA-256) and wipe Key immediately after backfill.
    public string? Key { get; set; }

    public string? UserId { get; set; }

    public DateTime? Expiration { get; set; }

    public bool IsActive { get; set; } = true;
}
