using System.IO.Compression;
using System.Text.Json;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using Microsoft.Extensions.Logging;

namespace MangaIngestWithUpscaling.Shared.Services.Upscaling;

[RegisterScoped]
public class UpscalerJsonHandlingService(
    ILogger<UpscalerJsonHandlingService> logger,
    IFileSystem fileSystem
) : IUpscalerJsonHandlingService
{
    public async Task<UpscalerProfileJsonDto?> ReadUpscalerJsonAsync(
        string cbzFilePath,
        CancellationToken cancellationToken
    )
    {
        if (!cbzFilePath.EndsWith(".cbz", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (!File.Exists(cbzFilePath))
        {
            return null;
        }

        try
        {
            await using ZipArchive archive = await ZipFile.OpenReadAsync(
                cbzFilePath,
                cancellationToken
            );
            ZipArchiveEntry? upscalerJsonEntry = archive.GetEntry("upscaler.json");
            if (upscalerJsonEntry != null)
            {
                await using Stream stream = await upscalerJsonEntry.OpenAsync(cancellationToken);
                UpscalerProfileJsonDto? upscalerProfileDto = await JsonSerializer.DeserializeAsync(
                    stream,
                    UpscalerJsonContext.Default.UpscalerProfileJsonDto,
                    cancellationToken
                );
                return upscalerProfileDto;
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error checking for upscaler.json in {Path}", cbzFilePath);
        }

        return null;
    }

    /// <inheritdoc />
    public async Task WriteUpscalerJsonToStagingFileAsync(
        string stagingFilePath,
        UpscalerProfile profile,
        CancellationToken cancellationToken
    )
    {
        if (!IsStagingFilePath(stagingFilePath))
        {
            throw new ArgumentException(
                "WriteUpscalerJsonToStagingFileAsync only accepts a dot-prefixed .tmp staging sibling; "
                    + "use WriteUpscalerJsonToChapterAsync for a live chapter archive.",
                nameof(stagingFilePath)
            );
        }

        if (!File.Exists(stagingFilePath))
        {
            return;
        }

        await using ZipArchive archive = await ZipFile.OpenAsync(
            stagingFilePath,
            ZipArchiveMode.Update,
            cancellationToken
        );
        await WriteUpscalerJsonAsync(archive, profile, cancellationToken);
    }

    /// <summary>
    ///     Raw in-place rewrite. Kept internal so callers outside Shared cannot bypass publication
    ///     safety on a live chapter; staging callers use
    ///     <see cref="WriteUpscalerJsonToStagingFileAsync" /> and live chapter writers use
    ///     <see cref="WriteUpscalerJsonToChapterAsync" />.
    /// </summary>
    internal async Task WriteUpscalerJsonAsync(
        string cbzFilePath,
        UpscalerProfile profile,
        CancellationToken cancellationToken
    )
    {
        if (!File.Exists(cbzFilePath))
        {
            return;
        }

        await using ZipArchive archive = await ZipFile.OpenAsync(
            cbzFilePath,
            ZipArchiveMode.Update,
            cancellationToken
        );
        await WriteUpscalerJsonAsync(archive, profile, cancellationToken);
    }

    private static bool IsStagingFilePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        string name = Path.GetFileName(path);
        return name.StartsWith('.')
            && name.EndsWith(".tmp", StringComparison.Ordinal)
            && !name.EndsWith(".cbz", StringComparison.OrdinalIgnoreCase);
    }

    /// <inheritdoc />
    public async Task WriteUpscalerJsonToChapterAsync(
        string cbzFilePath,
        UpscalerProfile profile,
        CancellationToken cancellationToken
    )
    {
        if (!File.Exists(cbzFilePath))
        {
            return;
        }

        using IDisposable chapterLock = await ChapterArchiveWriteGate.AcquireAsync(
            cbzFilePath,
            cancellationToken
        );
        using AtomicFileReplacement replacement = AtomicFileReplacement.Begin(
            cbzFilePath,
            "upscalerjson",
            logger
        );

        File.Copy(cbzFilePath, replacement.TempPath);
        await using (
            ZipArchive archive = await ZipFile.OpenAsync(
                replacement.TempPath,
                ZipArchiveMode.Update,
                cancellationToken
            )
        )
        {
            await WriteUpscalerJsonAsync(archive, profile, cancellationToken);
        }

        replacement.Commit(fileSystem);
    }

    public async Task WriteUpscalerJsonAsync(
        ZipArchive archive,
        UpscalerProfile profile,
        CancellationToken cancellationToken
    )
    {
        var upscalerJson = new UpscalerProfileJsonDto
        {
            Name = profile.Name,
            UpscalerMethod = profile.UpscalerMethod,
            ScalingFactor = (int)profile.ScalingFactor,
            CompressionFormat = profile.CompressionFormat,
            Quality = profile.Quality,
        };

        string jsonString = JsonSerializer.Serialize(
            upscalerJson,
            UpscalerJsonContext.Default.UpscalerProfileJsonDto
        );

        // For Update mode, delete existing entry first
        if (archive.Mode != ZipArchiveMode.Create)
        {
            ZipArchiveEntry? existingEntry = archive.GetEntry("upscaler.json");
            existingEntry?.Delete();
        }

        ZipArchiveEntry entry = archive.CreateEntry("upscaler.json");
        await using Stream stream = await entry.OpenAsync(cancellationToken);
        await using var writer = new StreamWriter(stream);
        await writer.WriteAsync(jsonString);
    }
}
