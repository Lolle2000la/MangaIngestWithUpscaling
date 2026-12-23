using System.IO.Compression;
using MangaIngestWithUpscaling.Shared.Services.Upscaling.Spool;
using NetVips;

namespace MangaIngestWithUpscaling.Shared.Tests.Services.Upscaling.Spool;

public class PageImageHeaderReaderTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("page_header_reader").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch { }
    }

    [Fact]
    public void ReadFromPath_DefinitiveGrayscaleHeader_IsConfidentWhenTrusted()
    {
        string path = Path.Combine(_root, "gray.png");
        File.WriteAllBytes(path, CreatePng(width: 20, height: 30, bands: 1));

        PageImageMetadata trusted = PageImageHeaderReader.ReadFromPath(path);
        Assert.Equal(20, trusted.Width);
        Assert.Equal(30, trusted.Height);
        Assert.True(trusted.IsGrayscale);
        Assert.True(trusted.HasConfidence);

        PageImageMetadata conservative = PageImageHeaderReader.ReadFromPath(
            path,
            definitiveGrayscaleIsConfident: false
        );
        Assert.Equal(20, conservative.Width);
        Assert.Equal(30, conservative.Height);
        Assert.True(conservative.IsGrayscale);
        Assert.False(conservative.HasConfidence);
    }

    [Fact]
    public void ReadFromPath_ColourHeader_IsUnknownAndLowConfidence()
    {
        string path = Path.Combine(_root, "colour.png");
        File.WriteAllBytes(path, CreatePng(64, 96, bands: 3));

        PageImageMetadata metadata = PageImageHeaderReader.ReadFromPath(path);

        Assert.Equal(64, metadata.Width);
        Assert.Equal(96, metadata.Height);
        Assert.Null(metadata.IsGrayscale);
        Assert.False(metadata.HasConfidence);
    }

    [Fact]
    public void ReadFromPath_UnreadableBytes_DegradesToUnknown()
    {
        string path = Path.Combine(_root, "not-an-image.png");
        File.WriteAllBytes(path, [1, 2, 3, 4]);

        PageImageMetadata metadata = PageImageHeaderReader.ReadFromPath(path);

        Assert.Equal(0, metadata.Width);
        Assert.Equal(0, metadata.Height);
        Assert.Null(metadata.IsGrayscale);
        Assert.False(metadata.HasConfidence);
    }

    [Fact]
    public void ReadFromZipEntry_ReadsTheHeaderWithoutExtractingTheEntry()
    {
        string path = Path.Combine(_root, "archive.cbz");
        using (ZipArchive zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            ZipArchiveEntry entry = zip.CreateEntry("001.png");
            using Stream stream = entry.Open();
            stream.Write(CreatePng(width: 12, height: 18, bands: 1));
        }

        using ZipArchive read = ZipFile.OpenRead(path);
        PageImageMetadata metadata = PageImageHeaderReader.ReadFromZipEntry(
            read.GetEntry("001.png")!
        );

        Assert.Equal(12, metadata.Width);
        Assert.Equal(18, metadata.Height);
        Assert.True(metadata.IsGrayscale);
        Assert.True(metadata.HasConfidence);
    }

    private static byte[] CreatePng(int width, int height, int bands)
    {
        byte[] pixels = new byte[width * height * bands];
        Array.Fill(pixels, (byte)128);
        using Image image = Image.NewFromMemory(
            pixels,
            width,
            height,
            bands,
            Enums.BandFormat.Uchar
        );
        return image.WriteToBuffer(".png");
    }
}
