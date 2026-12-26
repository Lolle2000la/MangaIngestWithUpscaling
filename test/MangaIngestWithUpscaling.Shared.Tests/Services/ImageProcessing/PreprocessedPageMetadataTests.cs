using System.IO.Compression;
using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Services.ImageProcessing;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using NetVips;
using NSubstitute;
using Xunit;

namespace MangaIngestWithUpscaling.Shared.Tests.Services.ImageProcessing;

/// <summary>
/// Preprocessing metadata is collected from the decode preprocessing already performs, so the
/// grouping scheduler does not need a second full decode per page. These tests pin the final entry
/// names (including format-conversion renames and nested folders), final dimensions/mode and the
/// legacy/error paths that must not invent metadata.
/// </summary>
public class PreprocessedPageMetadataTests : IDisposable
{
    private readonly string _tempDir;
    private readonly ImageResizeService _service;

    public PreprocessedPageMetadataTests()
    {
        _tempDir = Directory.CreateTempSubdirectory("preprocess_metadata").FullName;

        var logger = Substitute.For<ILogger<ImageResizeService>>();
        var localizer = Substitute.For<IStringLocalizer<ImageResizeService>>();
        localizer["Error_InputCbzFileNotFound", Arg.Any<object[]>()]
            .Returns(x => new LocalizedString(
                "Error_InputCbzFileNotFound",
                $"File not found: {x.Arg<object[]>()[0]}"
            ));
        localizer["Error_MaxDimensionMustBePositive"]
            .Returns(
                new LocalizedString(
                    "Error_MaxDimensionMustBePositive",
                    "Maximum dimension must be greater than 0"
                )
            );
        localizer["Error_SmartDownscaleThresholdMustBePositive"]
            .Returns(
                new LocalizedString(
                    "Error_SmartDownscaleThresholdMustBePositive",
                    "SmartDownscaleThreshold must be greater than 0"
                )
            );
        localizer["Error_SmartDownscaleFactorOutOfRange"]
            .Returns(
                new LocalizedString(
                    "Error_SmartDownscaleFactorOutOfRange",
                    "SmartDownscaleFactor must be in the range (0, 1)"
                )
            );
        _service = new ImageResizeService(logger, localizer);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CreatePreprocessedTempCbzAsync_CollectsFinalNamesDimensionsAndGrayscale()
    {
        string cbz = Path.Combine(_tempDir, "chapter.cbz");
        using (ZipArchive archive = ZipFile.Open(cbz, ZipArchiveMode.Create))
        {
            AddEntry(archive, "folder/1.png", CreateGrayPng(20, 30, 10));
            AddEntry(archive, "2.png", CreateColourPng(20, 30, 200, 10, 10));
            AddEntry(archive, "sub/deep/3.png", CreateColourPng(40, 50, 10, 200, 10));
        }

        var options = new ImagePreprocessingOptions
        {
            MaxDimension = 25,
            EnableSmartDownscale = false,
            FormatConversionRules =
            [
                new ImageFormatConversionRule { FromFormat = ".png", ToFormat = ".jpg" },
            ],
        };

        using TempResizedCbz result = await _service.CreatePreprocessedTempCbzAsync(
            cbz,
            options,
            TestContext.Current.CancellationToken
        );

        IReadOnlyDictionary<string, PreprocessedPageMetadata> metadata = Assert.IsAssignableFrom<
            IReadOnlyDictionary<string, PreprocessedPageMetadata>
        >(result.PageMetadata);
        Assert.Equal(3, metadata.Count);

        // Nested folder entry keeps its relative path, and conversion renames the entry to .jpg.
        PreprocessedPageMetadata gray = metadata["folder/1.jpg"];
        Assert.Equal("folder/1.jpg", gray.EntryName);
        Assert.Equal(17, gray.Width);
        Assert.Equal(26, gray.Height);
        Assert.True(gray.IsGrayscale);
        Assert.True(gray.HasConfidence);

        PreprocessedPageMetadata colour = metadata["2.jpg"];
        Assert.Equal("2.jpg", colour.EntryName);
        Assert.Equal(17, colour.Width);
        Assert.Equal(26, colour.Height);
        Assert.False(colour.IsGrayscale);
        Assert.True(colour.HasConfidence);

        PreprocessedPageMetadata deep = metadata["sub/deep/3.jpg"];
        Assert.Equal("sub/deep/3.jpg", deep.EntryName);
        Assert.Equal(20, deep.Width);
        Assert.Equal(25, deep.Height);
        Assert.False(deep.IsGrayscale);

        // The metadata's entry names must be exactly the archive's page entries.
        using ZipArchive produced = ZipFile.OpenRead(result.FilePath);
        string[] entries = produced
            .Entries.Where(entry => entry.Name.Length > 0)
            .Select(entry => entry.FullName)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(new[] { "2.jpg", "folder/1.jpg", "sub/deep/3.jpg" }, entries);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CreatePreprocessedTempCbzAsync_WithPreprocessingDisabled_StillReportsMetadata()
    {
        string cbz = Path.Combine(_tempDir, "noop.cbz");
        using (ZipArchive archive = ZipFile.Open(cbz, ZipArchiveMode.Create))
        {
            AddEntry(archive, "a/1.png", CreateGrayPng(12, 18, 40));
        }

        using TempResizedCbz result = await _service.CreatePreprocessedTempCbzAsync(
            cbz,
            new ImagePreprocessingOptions { EnableSmartDownscale = false },
            TestContext.Current.CancellationToken
        );

        PreprocessedPageMetadata metadata = Assert.Single(result.PageMetadata!.Values);
        Assert.Equal("a/1.png", metadata.EntryName);
        Assert.Equal(12, metadata.Width);
        Assert.Equal(18, metadata.Height);
        Assert.True(metadata.IsGrayscale);
        Assert.True(metadata.HasConfidence);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CreatePreprocessedTempCbzAsync_GrayscaleThresholdFlipsTheNoResizePathMetadata()
    {
        // (13, 12, 11) sits inside the default deadband of 12 — every channel difference is
        // free, so the page is grayscale at the default threshold — but with the threshold at
        // 0 the same pixels diverge by 1 + 2 + 1, ratio 4/3 > 0, and the page is colour. The
        // no-preprocessing path collects its metadata without resizing, so this pins that the
        // configured threshold reaches the detector there instead of the default.
        string cbz = Path.Combine(_tempDir, "threshold-noresize.cbz");
        using (ZipArchive archive = ZipFile.Open(cbz, ZipArchiveMode.Create))
        {
            AddEntry(archive, "1.png", CreateColourPng(20, 30, 13, 12, 11));
        }

        using TempResizedCbz strict = await _service.CreatePreprocessedTempCbzAsync(
            cbz,
            new ImagePreprocessingOptions
            {
                GrayscaleDetectionThreshold = 0,
                EnableSmartDownscale = false,
            },
            TestContext.Current.CancellationToken
        );
        Assert.False(Assert.Single(strict.PageMetadata!.Values).IsGrayscale);

        using TempResizedCbz relaxed = await _service.CreatePreprocessedTempCbzAsync(
            cbz,
            new ImagePreprocessingOptions { EnableSmartDownscale = false },
            TestContext.Current.CancellationToken
        );
        Assert.True(Assert.Single(relaxed.PageMetadata!.Values).IsGrayscale);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CreatePreprocessedTempCbzAsync_GrayscaleThresholdFlipsTheResizedPathMetadata()
    {
        // The same page with MaxDimension set: the resize forces the processed-image path,
        // which collects its metadata from the resized copy at the other call site. A uniform
        // page survives the Linear-kernel resize at (13, 12, 11) — or within one unit of it,
        // which cannot flip either verdict — so the threshold still decides.
        string cbz = Path.Combine(_tempDir, "threshold-resize.cbz");
        using (ZipArchive archive = ZipFile.Open(cbz, ZipArchiveMode.Create))
        {
            AddEntry(archive, "1.png", CreateColourPng(20, 30, 13, 12, 11));
        }

        using TempResizedCbz strict = await _service.CreatePreprocessedTempCbzAsync(
            cbz,
            new ImagePreprocessingOptions
            {
                MaxDimension = 25,
                GrayscaleDetectionThreshold = 0,
                EnableSmartDownscale = false,
            },
            TestContext.Current.CancellationToken
        );
        Assert.False(Assert.Single(strict.PageMetadata!.Values).IsGrayscale);

        using TempResizedCbz relaxed = await _service.CreatePreprocessedTempCbzAsync(
            cbz,
            new ImagePreprocessingOptions { MaxDimension = 25, EnableSmartDownscale = false },
            TestContext.Current.CancellationToken
        );
        Assert.True(Assert.Single(relaxed.PageMetadata!.Values).IsGrayscale);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CreateResizedTempCbzAsync_LegacyPath_DoesNotExposeMetadata()
    {
        string cbz = Path.Combine(_tempDir, "legacy.cbz");
        using (ZipArchive archive = ZipFile.Open(cbz, ZipArchiveMode.Create))
        {
            AddEntry(archive, "1.png", CreateGrayPng(20, 30, 10));
        }

        using TempResizedCbz result = await _service.CreateResizedTempCbzAsync(
            cbz,
            25,
            TestContext.Current.CancellationToken
        );

        Assert.Null(result.PageMetadata);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CreatePreprocessedTempCbzAsync_UndecodablePage_IsAbsentFromMetadata()
    {
        string cbz = Path.Combine(_tempDir, "corrupt.cbz");
        using (ZipArchive archive = ZipFile.Open(cbz, ZipArchiveMode.Create))
        {
            AddEntry(archive, "1.png", CreateGrayPng(20, 30, 10));
            AddEntry(archive, "2.png", [1, 2, 3, 4, 5]);
        }

        using TempResizedCbz result = await _service.CreatePreprocessedTempCbzAsync(
            cbz,
            new ImagePreprocessingOptions { MaxDimension = 25, EnableSmartDownscale = false },
            TestContext.Current.CancellationToken
        );

        PreprocessedPageMetadata metadata = Assert.Single(result.PageMetadata!.Values);
        Assert.Equal("1.png", metadata.EntryName);
        Assert.DoesNotContain("2.png", result.PageMetadata!.Keys);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task PreprocessImageInPlaceWithMetadataAsync_Conversion_ReportsInstalledNameAndMetadata()
    {
        string path = Path.Combine(_tempDir, "page.png");
        await File.WriteAllBytesAsync(
            path,
            CreateColourPng(20, 30, 200, 10, 10),
            TestContext.Current.CancellationToken
        );

        PreprocessedImageResult result = await _service.PreprocessImageInPlaceWithMetadataAsync(
            path,
            new ImagePreprocessingOptions
            {
                MaxDimension = 25,
                EnableSmartDownscale = false,
                FormatConversionRules =
                [
                    new ImageFormatConversionRule { FromFormat = ".png", ToFormat = ".jpg" },
                ],
            },
            TestContext.Current.CancellationToken
        );

        Assert.Equal(Path.Combine(_tempDir, "page.jpg"), result.Path);
        Assert.True(File.Exists(result.Path));
        Assert.False(File.Exists(path));
        PreprocessedPageMetadata metadata = Assert.IsType<PreprocessedPageMetadata>(
            result.Metadata
        );
        Assert.Equal("page.jpg", metadata.EntryName);
        Assert.Equal(17, metadata.Width);
        Assert.Equal(26, metadata.Height);
        Assert.False(metadata.IsGrayscale);
        Assert.True(metadata.HasConfidence);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task PreprocessImageInPlaceWithMetadataAsync_Undecodable_ReturnsOriginalAndNoMetadata()
    {
        string path = Path.Combine(_tempDir, "bad.png");
        byte[] original = [9, 8, 7, 6];
        await File.WriteAllBytesAsync(path, original, TestContext.Current.CancellationToken);

        PreprocessedImageResult result = await _service.PreprocessImageInPlaceWithMetadataAsync(
            path,
            new ImagePreprocessingOptions { MaxDimension = 25, EnableSmartDownscale = false },
            TestContext.Current.CancellationToken
        );

        Assert.Equal(path, result.Path);
        Assert.Null(result.Metadata);
        Assert.Equal(
            original,
            await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void NormalizeEntryName_StripsLeadingDotSlashAndBackslashes()
    {
        Assert.Equal("a/b/c.png", PreprocessedPageMetadata.NormalizeEntryName("./a\\b/c.png"));
        Assert.Equal("a.png", PreprocessedPageMetadata.NormalizeEntryName("/a.png"));
        Assert.Equal(string.Empty, PreprocessedPageMetadata.NormalizeEntryName(""));
    }

    private static void AddEntry(ZipArchive archive, string name, byte[] bytes)
    {
        ZipArchiveEntry entry = archive.CreateEntry(name, CompressionLevel.Optimal);
        using Stream stream = entry.Open();
        stream.Write(bytes);
    }

    private static byte[] CreateGrayPng(int width, int height, byte value)
    {
        byte[] pixels = new byte[width * height];
        Array.Fill(pixels, value);
        using Image image = Image.NewFromMemory(pixels, width, height, 1, Enums.BandFormat.Uchar);
        return image.WriteToBuffer(".png");
    }

    private static byte[] CreateColourPng(int width, int height, byte red, byte green, byte blue)
    {
        byte[] pixels = new byte[width * height * 3];
        for (int i = 0; i < width * height; i++)
        {
            pixels[i * 3] = red;
            pixels[i * 3 + 1] = green;
            pixels[i * 3 + 2] = blue;
        }

        using Image image = Image.NewFromMemory(pixels, width, height, 3, Enums.BandFormat.Uchar);
        return image.WriteToBuffer(".png");
    }
}
