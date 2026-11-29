using System.IO.Compression;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;

namespace MangaIngestWithUpscaling.Shared.Services.Upscaling;

public interface IUpscalerJsonHandlingService
{
    Task<UpscalerProfileJsonDto?> ReadUpscalerJsonAsync(
        string cbzFilePath,
        CancellationToken cancellationToken
    );
    Task WriteUpscalerJsonAsync(
        string cbzFilePath,
        UpscalerProfile profile,
        CancellationToken cancellationToken
    );
    Task WriteUpscalerJsonAsync(
        ZipArchive archive,
        UpscalerProfile profile,
        CancellationToken cancellationToken
    );

    /// <summary>
    ///     Adds or replaces upscaler.json in a chapter archive that is live in the library, publishing
    ///     the result with a rename so a concurrent reader never sees the archive mid-rewrite. Unlike
    ///     <see cref="WriteUpscalerJsonAsync(string, UpscalerProfile, CancellationToken)" />, which
    ///     writes a file the caller is still staging, this must not rewrite the chapter in place.
    /// </summary>
    Task WriteUpscalerJsonToChapterAsync(
        string cbzFilePath,
        UpscalerProfile profile,
        CancellationToken cancellationToken
    );
}
