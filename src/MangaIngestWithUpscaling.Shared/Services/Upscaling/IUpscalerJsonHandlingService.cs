using System.IO.Compression;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;

namespace MangaIngestWithUpscaling.Shared.Services.Upscaling;

public interface IUpscalerJsonHandlingService
{
    Task<UpscalerProfileJsonDto?> ReadUpscalerJsonAsync(
        string cbzFilePath,
        CancellationToken cancellationToken
    );

    /// <summary>
    ///     Adds or replaces upscaler.json in a source-owned staging temp sibling (a dot-prefixed
    ///     <c>.tmp</c> archive that will later be published through a boundary). Refuses a live
    ///     chapter path; use <see cref="WriteUpscalerJsonToChapterAsync" /> for those.
    /// </summary>
    Task WriteUpscalerJsonToStagingFileAsync(
        string stagingFilePath,
        UpscalerProfile profile,
        CancellationToken cancellationToken
    );

    /// <summary>
    ///     Adds or replaces upscaler.json in an archive the caller already owns (typically an open
    ///     staging archive or temp file). Never use this to rewrite a live chapter in place.
    /// </summary>
    Task WriteUpscalerJsonAsync(
        ZipArchive archive,
        UpscalerProfile profile,
        CancellationToken cancellationToken
    );

    /// <summary>
    ///     Adds or replaces upscaler.json in a chapter archive that is live in the library, publishing
    ///     the result with a rename so a concurrent reader never sees the archive mid-rewrite. Unlike
    ///     <see cref="WriteUpscalerJsonToStagingFileAsync" />, which writes a file the caller is still
    ///     staging, this must not rewrite the chapter in place.
    /// </summary>
    Task WriteUpscalerJsonToChapterAsync(
        string cbzFilePath,
        UpscalerProfile profile,
        CancellationToken cancellationToken
    );
}
