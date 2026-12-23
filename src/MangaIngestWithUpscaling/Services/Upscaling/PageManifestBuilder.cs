using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Constants;
using MangaIngestWithUpscaling.Shared.Services.ImageProcessing;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling.Spool;
using SharedCompressionFormat = MangaIngestWithUpscaling.Shared.Data.LibraryManagement.CompressionFormat;
using SharedUpscalerProfile = MangaIngestWithUpscaling.Shared.Data.LibraryManagement.UpscalerProfile;

namespace MangaIngestWithUpscaling.Services.Upscaling;

/// <summary>
/// Builds the page descriptors and identities that drive page streaming: which source entries make up
/// a chapter, the output name each maps to, and the hash that pins a streamed run to its inputs.
/// </summary>
public static class PageManifestBuilder
{
    internal static List<SpoolPageDescriptor> BuildPageDescriptors(
        string sourcePath,
        SharedUpscalerProfile profile
    )
    {
        string extension = FormatExtension(profile.CompressionFormat);
        var pages = new List<SpoolPageDescriptor>();
        using ZipArchive archive = ZipFile.OpenRead(sourcePath);
        List<ZipArchiveEntry> ordered = ArchivePageEnumerator.SelectOrderedImageEntries(archive);

        var outputNames = new HashSet<string>(StringComparer.Ordinal);
        int index = 0;
        // Natural order, matching the whole-CBZ path: page sequence is content-critical and an
        // ordinal comparison would place "10" before "2". The per-page index is derived from this
        // order, so the streamed manifest and the whole-CBZ archive agree on page sequence.
        foreach (ZipArchiveEntry entry in ordered)
        {
            // Preserve the entry's folder (matching the whole-CBZ worker) so nested pages are not
            // flattened and same-stemmed pages in different folders do not collide.
            string outputName = ArchivePageEnumerator.ReplaceExtension(entry.FullName, extension);

            // Two entries in one folder can share a stem (001.jpg + 001.png) and thus an output
            // name; the shared helper disambiguates so both pages survive.
            outputName = ArchivePageEnumerator.UniqueOutputName(outputName, outputNames);

            pages.Add(new SpoolPageDescriptor(index, entry.FullName, outputName));
            index++;
        }

        return pages;
    }

    // Repair deliberately keeps its own selection semantics: explicit missing stems, a
    // case-insensitive first match per stem and flat stem output names (the merge copies top-level
    // files by name, and the whole-CBZ repair path flattens too), unlike the ordered page selection
    // shared by the upscale and detection manifests.
    internal static List<SpoolPageDescriptor> BuildRepairPageDescriptors(
        string sourcePath,
        IReadOnlyList<string> missingStems,
        SharedUpscalerProfile profile
    )
    {
        string extension = FormatExtension(profile.CompressionFormat);
        var byStem = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using (ZipArchive archive = ZipFile.OpenRead(sourcePath))
        {
            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                if (string.IsNullOrEmpty(entry.Name))
                {
                    continue;
                }

                if (!ImageConstants.IsSupportedImageExtension(Path.GetExtension(entry.FullName)))
                {
                    continue;
                }

                if (!ArchiveEntryNameGuard.IsSafeEntryName(entry.FullName))
                {
                    continue;
                }

                byStem.TryAdd(Path.GetFileNameWithoutExtension(entry.FullName), entry.FullName);
            }
        }

        var pages = new List<SpoolPageDescriptor>();
        int index = 0;
        foreach (string stem in missingStems)
        {
            if (byStem.TryGetValue(stem, out string? sourceName))
            {
                // Repair flattens to the stem: the merge (RepairService.MergeRepairResults) copies
                // top-level files by name, and the whole-CBZ repair path flattens too. Preserving
                // the source folder here would make the merged page invisible and silently no-op.
                pages.Add(new SpoolPageDescriptor(index, sourceName, $"{stem}.{extension}"));
                index++;
            }
        }

        return pages;
    }

    internal static string ComputeRepairIdentity(
        string sourcePath,
        string upscaledPath,
        SharedUpscalerProfile profile,
        IReadOnlyList<string> missingPages,
        ImagePreprocessingOptions preprocessing
    )
    {
        FileInfo source = new(sourcePath);
        FileInfo upscaled = new(upscaledPath);
        string material = string.Join(
            '|',
            "repair",
            sourcePath,
            source.Length,
            source.LastWriteTimeUtc.Ticks,
            upscaledPath,
            upscaled.Length,
            upscaled.LastWriteTimeUtc.Ticks,
            profile.Id,
            (int)profile.CompressionFormat,
            (int)profile.ScalingFactor,
            profile.Quality,
            (int)profile.UpscalerMethod,
            string.Join(',', missingPages.OrderBy(p => p, StringComparer.Ordinal)),
            ImagePreprocessingFingerprint.Compute(preprocessing)
        );
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(material)));
    }

    internal static List<SpoolPageDescriptor> BuildDetectionPageDescriptors(string sourcePath)
    {
        var pages = new List<SpoolPageDescriptor>();
        using ZipArchive archive = ZipFile.OpenRead(sourcePath);
        int index = 0;
        // Natural order, the same as BuildPageDescriptors and the whole-CBZ path. The page index is
        // derived from this order, so a detection run and an upscale run over the same archive must
        // iterate the entries the same way or the index names a different page on each path.
        foreach (ZipArchiveEntry entry in ArchivePageEnumerator.SelectOrderedImageEntries(archive))
        {
            pages.Add(new SpoolPageDescriptor(index, entry.FullName, entry.FullName));
            index++;
        }

        return pages;
    }

    internal static string ComputeDetectionIdentity(string sourcePath, int detectorVersion)
    {
        FileInfo info = new(sourcePath);
        string material = string.Join(
            '|',
            "detect",
            sourcePath,
            info.Length,
            info.LastWriteTimeUtc.Ticks,
            detectorVersion
        );
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(material)));
    }

    internal static string ComputeIdentity(
        string sourcePath,
        SharedUpscalerProfile profile,
        ImagePreprocessingOptions preprocessing
    )
    {
        FileInfo info = new(sourcePath);
        string material = string.Join(
            '|',
            sourcePath,
            info.Length,
            info.LastWriteTimeUtc.Ticks,
            profile.Id,
            (int)profile.CompressionFormat,
            (int)profile.ScalingFactor,
            profile.Quality,
            (int)profile.UpscalerMethod,
            ImagePreprocessingFingerprint.Compute(preprocessing)
        );
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(material)));
    }

    /// <summary>
    /// The output extension for a compression format, without the dot. Delegates to the one shared
    /// mapping (<see cref="MangaJaNaiWorkerClient.ToExtension"/>) so the streamed and whole-CBZ
    /// paths cannot disagree — one writing ".jpg" while the other writes ".jpeg".
    /// </summary>
    internal static string FormatExtension(SharedCompressionFormat format) =>
        MangaJaNaiWorkerClient.ToExtension(format).TrimStart('.');
}
