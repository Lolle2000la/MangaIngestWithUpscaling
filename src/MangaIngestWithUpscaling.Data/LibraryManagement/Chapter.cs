using System.ComponentModel.DataAnnotations.Schema;
using MangaIngestWithUpscaling.Shared.Data.Abstractions;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;

namespace MangaIngestWithUpscaling.Data.LibraryManagement;

/// <summary>
/// Represents a chapter in a manga series, including file name,
/// relative path, and optional reference to an UpscalerConfig.
/// </summary>
public class Chapter : IHasCreatedAt, IHasModifiedAt
{
    public int Id { get; set; }
    public int MangaId { get; set; }
    public required Manga Manga { get; set; }

    public string FileName { get; set; } = string.Empty;
    public string RelativePath { get; set; } = string.Empty;

    public bool IsUpscaled { get; set; }
    public int? UpscalerProfileId { get; set; }
    public UpscalerProfile? UpscalerProfile { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime ModifiedAt { get; set; } = DateTime.UtcNow;

    [NotMapped]
    public string NotUpscaledFullPath =>
        Path.Combine(Manga.Library.NotUpscaledLibraryPath, RelativePath);

    [NotMapped]
    public string? UpscaledFullPath
    {
        get
        {
            if (string.IsNullOrWhiteSpace(Manga.Library.UpscaledLibraryPath))
                return null;
            return Path.Combine(Manga.Library.UpscaledLibraryPath, RelativePath);
        }
    }
}
