using System.IO.Compression;
using System.Reflection;
using System.Text;
using MangaIngestWithUpscaling.Services.ChapterMerging;
using MangaIngestWithUpscaling.Shared.Constants;
using MangaIngestWithUpscaling.Shared.Services.ChapterRecognition;

namespace MangaIngestWithUpscaling.Tests.Helpers;

/// <summary>
///     Pins that the chapter merger, the add-parts coordinator path and the archive validator all
///     agree with <see cref="ImageConstants.IsSupportedImageFileName" /> on which extensions are
///     pages. The old coordinator predicate accepted .gif and omitted .tif/.tiff.
/// </summary>
public class ImagePredicateParityTests
{
    [Theory]
    [Trait("Category", "Unit")]
    [InlineData(".jpg", true)]
    [InlineData(".jpeg", true)]
    [InlineData(".png", true)]
    [InlineData(".webp", true)]
    [InlineData(".bmp", true)]
    [InlineData(".tif", true)]
    [InlineData(".tiff", true)]
    [InlineData(".avif", true)]
    [InlineData(".gif", false)]
    [InlineData(".txt", false)]
    public void ImagePredicates_AgreeForExtension(string extension, bool expected)
    {
        MethodInfo mergerPredicate = typeof(ChapterPartMerger).GetMethod(
            "IsImageFile",
            BindingFlags.NonPublic | BindingFlags.Static
        )!;
        MethodInfo coordinatorPredicate = typeof(ChapterMergeCoordinator).GetMethod(
            "IsImageFile",
            BindingFlags.NonPublic | BindingFlags.Static
        )!;

        string fileName = "Chapter 1/" + "001" + extension.ToUpperInvariant();

        Assert.Equal(expected, ImageConstants.IsSupportedImageExtension(extension));
        Assert.Equal(expected, ImageConstants.IsSupportedImageFileName(fileName));
        Assert.Equal(expected, (bool)mergerPredicate.Invoke(null, [fileName])!);
        Assert.Equal(expected, (bool)coordinatorPredicate.Invoke(null, [fileName])!);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ArchiveValidator_AgreesWithImagePredicate_ForAcceptedFormats()
    {
        string[] accepted = [".jpg", ".jpeg", ".png", ".webp", ".bmp", ".tif", ".tiff", ".avif"];
        foreach (string extension in accepted)
        {
            using TestArchive archive = TestArchive.CreateWithBytes(
                "001" + extension,
                HeaderFor(extension)
            );

            Assert.True(ImageConstants.IsSupportedImageFileName("001" + extension));
            Assert.Equal(
                ChapterArchiveValidationResult.HasUsablePages,
                ChapterArchiveValidator.Validate(archive.Path)
            );
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ArchiveValidator_RejectsGif_ConsistentlyWithSharedPredicate()
    {
        using TestArchive gifArchive = TestArchive.CreateWithBytes(
            "001.gif",
            Encoding.ASCII.GetBytes("GIF89a")
        );

        Assert.False(ImageConstants.IsSupportedImageFileName("001.gif"));
        Assert.Equal(
            ChapterArchiveValidationResult.NoUsablePages,
            ChapterArchiveValidator.Validate(gifArchive.Path)
        );
    }

    private static byte[] HeaderFor(string extension) =>
        extension switch
        {
            ".jpg" or ".jpeg" => [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10],
            ".png" => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A],
            ".webp" => [0x52, 0x49, 0x46, 0x46, 0x00, 0x00, 0x00, 0x00, 0x57, 0x45, 0x42, 0x50],
            ".bmp" => [0x42, 0x4D, 0x00, 0x00],
            ".tif" or ".tiff" => [0x49, 0x49, 0x2A, 0x00],
            ".avif" => [0x00, 0x00, 0x00, 0x20, 0x66, 0x74, 0x79, 0x70, 0x61, 0x76, 0x69, 0x66],
            _ => [0x00, 0x01, 0x02, 0x03],
        };

    private sealed class TestArchive : IDisposable
    {
        private TestArchive(string path)
        {
            Path = path;
        }

        public string Path { get; }

        public static TestArchive CreateWithBytes(string entryName, byte[] bytes)
        {
            string path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                $"image-parity-{Guid.NewGuid():N}.cbz"
            );
            using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
            ZipArchiveEntry entry = archive.CreateEntry(entryName);
            using Stream stream = entry.Open();
            stream.Write(bytes);
            return new TestArchive(path);
        }

        public void Dispose()
        {
            if (File.Exists(Path))
            {
                File.Delete(Path);
            }
        }
    }
}
