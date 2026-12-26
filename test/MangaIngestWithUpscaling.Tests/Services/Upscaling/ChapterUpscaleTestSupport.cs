using System.IO.Compression;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;

namespace MangaIngestWithUpscaling.Tests.Services.Upscaling;

/// <summary>
/// Shared fixtures for the per-page upscale metadata persistence, sync and backfill tests:
/// chapter seeding against a real (temporary) library root, CBZ writing and marker JSON bodies.
/// </summary>
internal static class ChapterUpscaleTestSupport
{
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
        using ZipArchive archive = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach ((string name, byte[] content) in entries)
        {
            using Stream stream = archive.CreateEntry(name).Open();
            stream.Write(content, 0, content.Length);
        }
    }

    internal static byte[] ImageBytes(string name) =>
        System.Text.Encoding.UTF8.GetBytes($"fake image {name}");

    /// <summary>
    /// A valid legacy marker root (the strict five fields) without a <c>pages</c> property.
    /// </summary>
    internal static string LegacyMarkerJson(int scalingFactor = 2) => $$"""
        {"name":"profile","upscalerMethod":0,"scalingFactor":{{scalingFactor}},"compressionFormat":0,"quality":90}
        """;

    /// <summary>
    /// A valid schema-2 marker root with the given raw <c>pages</c> array body.
    /// </summary>
    internal static string MarkerWithPagesJson(
        string pagesArrayBody,
        int scalingFactor = 2
    ) => $$"""
        {"name":"profile","upscalerMethod":0,"scalingFactor":{{scalingFactor}},"compressionFormat":0,"quality":90,"schemaVersion":2,"pages":[{{pagesArrayBody}}]}
        """;

    internal static string PageJson(int pageIndex, string extraFields = "") =>
        extraFields.Length == 0
            ? $$"""{"pageIndex":{{pageIndex}}}"""
            : $$"""{"pageIndex":{{pageIndex}},{{extraFields}}}""";
}
