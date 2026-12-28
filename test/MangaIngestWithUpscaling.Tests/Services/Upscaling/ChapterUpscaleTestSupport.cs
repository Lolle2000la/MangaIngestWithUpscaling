using System.Globalization;
using System.IO.Compression;
using System.Text;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using Microsoft.Extensions.Logging.Abstractions;

namespace MangaIngestWithUpscaling.Tests.Services.Upscaling;

/// <summary>
/// Shared fixtures for the per-page upscale metadata persistence, sync and backfill tests:
/// chapter seeding against a real (temporary) library root, CBZ writing and marker JSON bodies.
/// </summary>
internal static class ChapterUpscaleTestSupport
{
    /// <summary>The first shipped <see cref="UpscaleModel" /> id, used as the default test model.</summary>
    internal const int DefaultKnownModelId = 1;

    /// <summary>
    /// Seeds a library/manga/chapter triple. The library points at <paramref name="upscaledLibraryPath" />
    /// when given, so the caller can place real archives under it and resolve them through
    /// <see cref="ChapterArchivePath.In" />.
    /// </summary>
    internal static async Task<Chapter> SeedChapterAsync(
        ApplicationDbContext context,
        string? upscaledLibraryPath = null,
        bool isUpscaled = false,
        string fileName = "chapter1.cbz"
    )
    {
        string unique = Guid.NewGuid().ToString("N");
        Library library = new()
        {
            Name = $"Library {unique}",
            NotUpscaledLibraryPath = "/regular",
            UpscaledLibraryPath = upscaledLibraryPath,
        };
        Manga manga = new() { PrimaryTitle = $"Manga {unique}", Library = library };
        Chapter chapter = new()
        {
            FileName = fileName,
            RelativePath = $"Manga {unique}/{fileName}",
            Manga = manga,
            IsUpscaled = isUpscaled,
        };
        context.Chapters.Add(chapter);
        await context.SaveChangesAsync();
        return chapter;
    }

    /// <summary>Writes a CBZ at the chapter's resolved upscaled path and returns that path.</summary>
    internal static string CreateArchiveFile(
        string libraryRoot,
        Chapter chapter,
        params (string Name, byte[] Content)[] entries
    )
    {
        string path = ChapterArchivePath.In(chapter, libraryRoot);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        WriteCbz(path, entries);
        return path;
    }

    internal static void WriteCbz(string path, params (string Name, byte[] Content)[] entries)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }

        using ZipArchive archive = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach ((string name, byte[] content) in entries)
        {
            using Stream stream = archive.CreateEntry(name).Open();
            stream.Write(content, 0, content.Length);
        }
    }

    internal static byte[] ImageBytes(string name) => Encoding.UTF8.GetBytes($"fake image {name}");

    /// <summary>A metadata-complete page record whose source and output entry names differ (for
    /// example after a format-conversion upscale), so the writer must carry the source name
    /// explicitly as <c>rawSourceFileName</c>.</summary>
    internal static PageUpscaleMetadata CompletePageMetadata(
        int pageIndex,
        string sourceEntryName,
        string outputEntryName,
        CompressionFormat compressionFormat = CompressionFormat.Webp,
        int quality = 85
    ) =>
        new()
        {
            PageIndex = pageIndex,
            Model = UpscaleModel.MangaJaNai2x1200pV1Esrgan70k,
            UpscalerVersion = "v1",
            ExecutionSide = UpscaleExecutionSide.Worker,
            UpscaledAtUtc = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc),
            OriginalWidth = 100,
            OriginalHeight = 200,
            UpscaledWidth = 400,
            UpscaledHeight = 800,
            ScaleFactor = ScaleFactor.TwoX,
            CompressionFormat = compressionFormat,
            Quality = quality,
            IsGrayscale = false,
            SourceEntryName = sourceEntryName,
            OutputEntryName = outputEntryName,
        };

    /// <summary>Writes a full page marker through the real marker writer into an existing archive,
    /// matching how production assembly writes it (after the archive entries exist).</summary>
    internal static void WriteFullMarker(
        string archivePath,
        UpscalerProfile profile,
        params PageUpscaleMetadata[] pages
    )
    {
        var markerService = new UpscalerJsonHandlingService(
            NullLogger<UpscalerJsonHandlingService>.Instance,
            new GenericFileSystem()
        );
        using FileStream stream = new(
            archivePath,
            FileMode.Open,
            FileAccess.ReadWrite,
            FileShare.None
        );
        using ZipArchive archive = new(stream, ZipArchiveMode.Update);
        markerService
            .WriteUpscalerJsonAsync(archive, profile, pages, CancellationToken.None)
            .GetAwaiter()
            .GetResult();
    }

    /// <summary>
    /// A valid legacy marker root (the strict five fields) without a <c>pages</c> property.
    /// </summary>
    internal static string LegacyMarkerJson(int scalingFactor = 2) => $$"""
        {"name":"profile","upscalerMethod":0,"scalingFactor":{{scalingFactor}},"compressionFormat":0,"quality":90}
        """;

    /// <summary>
    /// One <c>modelsUsed</c> entry for <paramref name="modelId" />. Known shipped ids (1..64)
    /// default to their canonical file name; custom ids (&gt;= 1_000_000) require
    /// <paramref name="fileName" />.
    /// </summary>
    internal static string ModelEntryJson(int modelId, string? fileName = null)
    {
        if (fileName is null)
        {
            if (modelId is < 1 or > UpscalerMarkerSchemaLimits.MaxShippedModelId)
            {
                throw new InvalidOperationException(
                    $"Model id {modelId} needs an explicit fileName."
                );
            }

            fileName = UpscaleModelMapping.GetFileName((UpscaleModel)modelId)
                ?? throw new InvalidOperationException(
                    $"Model id {modelId} has no canonical file name."
                );
        }

        return $$""" "{{modelId}}":{"fileName":"{{fileName}}"} """;
    }

    internal static string ModelsUsedJson(params int[] modelIds) =>
        string.Join(",", modelIds.Select(id => ModelEntryJson(id).Trim()));

    internal static string ModelsUsedJson(params (int Id, string? FileName)[] entries) =>
        string.Join(",", entries.Select(e => ModelEntryJson(e.Id, e.FileName).Trim()));

    /// <summary>
    /// A strict schema-2 marker root with the given <c>modelsUsed</c> and <c>pages</c> bodies.
    /// Every page's <c>upscalerConfig.model</c> must be present in <paramref name="modelsUsedJson" />.
    /// </summary>
    internal static string MarkerWithPagesJson(
        string pagesArrayBody,
        string modelsUsedJson,
        int scalingFactor = 2,
        int compressionFormat = 0,
        int quality = 90,
        double threshold = 12.0,
        string rootExtra = ""
    )
    {
        string thresholdText = threshold.ToString("R", CultureInfo.InvariantCulture);
        string extra = rootExtra.Length == 0 ? string.Empty : "," + rootExtra;
        return $$"""
            {"name":"profile","upscalerMethod":0,"scalingFactor":{{scalingFactor}},"compressionFormat":{{compressionFormat}},"quality":{{quality}},"schemaVersion":2,"grayscaleDetectionThreshold":{{thresholdText}},"modelsUsed":{ {{modelsUsedJson}} },"pages":[{{pagesArrayBody}}]{{extra}}}
            """;
    }

    /// <summary>
    /// A complete schema-2 marker page whose <c>fileName</c> is the extension-less archive stem
    /// and whose defaults make a metadata-complete page. Extra top-level page fields (for the
    /// unknown-field preservation tests) ride in <paramref name="extraFields" />; extra
    /// <c>upscalerConfig</c> fields (per-page overrides) ride in <paramref name="configExtraFields" />.
    /// </summary>
    internal static string V2PageJson(
        string fileName,
        int modelId = DefaultKnownModelId,
        string? rawSourceFileName = null,
        string upscalerVersion = "v1",
        string executionSide = "server",
        string upscaledAt = "2026-01-02T03:04:05Z",
        int originalWidth = 100,
        int originalHeight = 200,
        int finalWidth = 400,
        int finalHeight = 800,
        string? preprocessingJson = null,
        string? encodingJson = null,
        bool isColor = false,
        string extraFields = "",
        string configExtraFields = ""
    )
    {
        var builder = new StringBuilder();
        builder.Append("{\"fileName\":");
        builder.Append(JsonString(fileName));
        if (rawSourceFileName is not null)
        {
            builder.Append(",\"rawSourceFileName\":");
            builder.Append(JsonString(rawSourceFileName));
        }

        builder.Append(",\"upscalerConfig\":{\"upscalerVersion\":");
        builder.Append(JsonString(upscalerVersion));
        builder.Append(",\"executionSide\":");
        builder.Append(JsonString(executionSide));
        builder.Append(",\"model\":");
        builder.Append(modelId.ToString(CultureInfo.InvariantCulture));
        if (configExtraFields.Length > 0)
        {
            builder.Append(',').Append(configExtraFields);
        }

        builder.Append('}');
        if (preprocessingJson is not null)
        {
            builder.Append(",\"preprocessing\":").Append(preprocessingJson);
        }

        builder.Append(",\"dimensions\":{\"original\":{\"width\":");
        builder.Append(originalWidth.ToString(CultureInfo.InvariantCulture));
        builder.Append(",\"height\":");
        builder.Append(originalHeight.ToString(CultureInfo.InvariantCulture));
        builder.Append("},\"final\":{\"width\":");
        builder.Append(finalWidth.ToString(CultureInfo.InvariantCulture));
        builder.Append(",\"height\":");
        builder.Append(finalHeight.ToString(CultureInfo.InvariantCulture));
        builder.Append("}}");
        builder.Append(",\"upscaledAt\":");
        builder.Append(JsonString(upscaledAt));
        if (encodingJson is not null)
        {
            builder.Append(",\"encoding\":").Append(encodingJson);
        }

        builder.Append(",\"isColor\":").Append(isColor ? "true" : "false");
        if (extraFields.Length > 0)
        {
            builder.Append(',').Append(extraFields);
        }

        builder.Append('}');
        return builder.ToString();
    }

    private static string JsonString(string value) =>
        System.Text.Json.JsonSerializer.Serialize(value);
}
