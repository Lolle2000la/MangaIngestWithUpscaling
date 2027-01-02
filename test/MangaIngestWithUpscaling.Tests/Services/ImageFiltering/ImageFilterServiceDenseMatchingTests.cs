using System.IO.Compression;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.ImageFiltering;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using NetVips;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.ImageFiltering;

public class ImageFilterServiceDenseMatchingTests : IDisposable
{
    private readonly ImageFilterService _service;
    private readonly string _tempDir;
    private readonly string _libraryRoot;
    private readonly Library _library;

    public ImageFilterServiceDenseMatchingTests()
    {
        _service = new ImageFilterService(
            Substitute.For<ILogger<ImageFilterService>>(),
            Substitute.For<IStringLocalizer<ImageFilterService>>(),
            new GenericFileSystem()
        );
        _tempDir = Path.Combine(Path.GetTempPath(), $"dense_filter_test_{Guid.NewGuid():N}");
        _libraryRoot = Path.Combine(_tempDir, "library");
        Directory.CreateDirectory(_libraryRoot);
        _library = new Library { Name = "DenseLib", NotUpscaledLibraryPath = _libraryRoot };
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, true);
        }
    }

    [Fact]
    public async Task CreateFilteredImageFromBytes_StoresUsableOriginalDenseDescriptor()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        byte[] page = DenseImageMatchGateTests.CreatePage(900, 1200, seed: 42);

        FilteredImage filter = await _service.CreateFilteredImageFromBytesAsync(
            page,
            "blocked.png",
            _library
        );

        Assert.Equal(PerceptualHashProvenance.Original, filter.PerceptualHashProvenance);
        Assert.NotNull(filter.DenseDescriptor);
        Assert.True(DenseImageMatchPolicy.TryGetUsableDenseDescriptor(filter, out var descriptor));
        Assert.Equal(DenseImageClass.Ordinary, descriptor!.Class);
        Assert.Equal(256, descriptor.Coarse16.Length);
    }

    [Fact]
    public async Task ApplyFiltersToChapterAsync_RemovesPageMatchedOnlyByDenseGate()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        byte[] page = DenseImageMatchGateTests.CreatePage(900, 1200, seed: 42);
        byte[] variant = DenseImageMatchGateTests.AddCentralHomogeneousBlock(page, fraction: 0.01);
        byte[] keep = DenseImageMatchGateTests.CreatePage(900, 1200, seed: 99);

        FilteredImage filter = await _service.CreateFilteredImageFromBytesAsync(
            page,
            "blocked.png",
            _library
        );
        Assert.NotEqual(
            _service.CalculateContentHash(page),
            _service.CalculateContentHash(variant)
        );
        ulong pageHash = _service.CalculatePerceptualHash(page);
        ulong variantHash = _service.CalculatePerceptualHash(variant);
        Assert.True(
            NetVipsPerceptualHash.CalculateHammingDistance(pageHash, variantHash)
                > ImageFilterMatchPolicy.MaxPerceptualHashHammingDistance
        );

        string cbzPath = Path.Combine(_tempDir, "scratch", "chapter.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(cbzPath)!);
        CreateCbz(cbzPath, ("blocked.png", variant), ("keep.png", keep));

        ImageFilterResult result = await _service.ApplyFiltersToChapterAsync(
            cbzPath,
            null,
            [filter],
            CreateScratchScope(),
            ct
        );

        Assert.Empty(result.ErrorMessages);
        Assert.Equal(["blocked.png"], result.FilteredImageNames);
        Assert.Equal(1, result.FilteredCount);
        using ZipArchive archive = ZipFile.OpenRead(cbzPath);
        Assert.Equal(["keep.png"], archive.Entries.Select(e => e.FullName));
    }

    [Fact]
    public async Task ApplyFiltersToChapterAsync_ThumbnailDerivedFilterWithDenseDescriptorIsNotMatched()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        byte[] page = DenseImageMatchGateTests.CreatePage(900, 1200, seed: 42);
        byte[] variant = DenseImageMatchGateTests.AddCentralHomogeneousBlock(page, fraction: 0.01);

        FilteredImage filter = await _service.CreateFilteredImageFromBytesAsync(
            page,
            "blocked.png",
            _library
        );
        Assert.NotNull(filter.DenseDescriptor);
        filter.PerceptualHashProvenance = PerceptualHashProvenance.ThumbnailDerived;

        string cbzPath = Path.Combine(_tempDir, "scratch-thumb", "chapter.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(cbzPath)!);
        CreateCbz(cbzPath, ("blocked.png", variant));

        ImageFilterResult result = await _service.ApplyFiltersToChapterAsync(
            cbzPath,
            null,
            [filter],
            CreateScratchScope(),
            ct
        );

        Assert.Empty(result.ErrorMessages);
        Assert.Equal(0, result.FilteredCount);
        Assert.Empty(result.FilteredImageNames);
    }

    [Fact]
    public async Task ApplyFiltersToChapterAsync_LegacyFilterWithoutDenseDescriptorStillMatchesByPerceptualHash()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        byte[] pageBytes = CreateNoiseTestImageBytes(seed: 12345);
        ulong pageHash = _service.CalculatePerceptualHash(pageBytes);
        Assert.True(ImageFilterMatchPolicy.IsUsablePerceptualHash(pageHash));
        ulong filterHash = FlipOneSetAndOneClearBit(pageHash);
        Assert.Equal(2, NetVipsPerceptualHash.CalculateHammingDistance(pageHash, filterHash));

        string cbzPath = Path.Combine(_tempDir, "scratch-pHash", "chapter.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(cbzPath)!);
        CreateCbz(cbzPath, ("blocked.png", pageBytes));

        FilteredImage filter = new()
        {
            OriginalFileName = "blocked.png",
            ContentHash = "unrelated-content-hash",
            PerceptualHash = filterHash,
            PerceptualHashProvenance = PerceptualHashProvenance.LegacyUnknown,
            DenseDescriptor = null,
            Library = _library,
        };

        ImageFilterResult result = await _service.ApplyFiltersToChapterAsync(
            cbzPath,
            null,
            [filter],
            CreateScratchScope(),
            ct
        );

        Assert.Empty(result.ErrorMessages);
        Assert.Equal(["blocked.png"], result.FilteredImageNames);
    }

    [Fact]
    public async Task ApplyFiltersToChapterAsync_BlankPageIsNotRemovedByPerceptualHashCollisionOnlyByMd5()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        byte[] grayFilterBytes = CreateFlatGrayPng(64, 64, 128);
        byte[] grayPageBytes = CreateFlatGrayPng(32, 32, 128);

        // Precondition: flat mid-grey pages produce a normal popcount-32 pHash, so the existing
        // degenerate-hash guard does NOT reject this pair; the Empty class guard must.
        ulong filterHash = _service.CalculatePerceptualHash(grayFilterBytes);
        ulong pageHash = _service.CalculatePerceptualHash(grayPageBytes);
        Assert.True(ImageFilterMatchPolicy.IsUsablePerceptualHash(filterHash));
        Assert.True(ImageFilterMatchPolicy.IsUsablePerceptualHash(pageHash));
        Assert.Equal(0, NetVipsPerceptualHash.CalculateHammingDistance(filterHash, pageHash));
        Assert.NotEqual(
            _service.CalculateContentHash(grayFilterBytes),
            _service.CalculateContentHash(grayPageBytes)
        );

        FilteredImage grayFilter = await _service.CreateFilteredImageFromBytesAsync(
            grayFilterBytes,
            "blank.png",
            _library
        );
        Assert.Equal(DenseImageClass.Empty, DenseImageClassOf(grayFilter));
        Assert.False(DenseImageMatchPolicy.TryGetUsableDenseDescriptor(grayFilter, out _));

        string cbzPath = Path.Combine(_tempDir, "scratch-blank", "chapter.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(cbzPath)!);
        CreateCbz(cbzPath, ("blank.png", grayPageBytes));

        ImageFilterResult perceptualOnly = await _service.ApplyFiltersToChapterAsync(
            cbzPath,
            null,
            [grayFilter],
            CreateScratchScope(),
            ct
        );
        Assert.Equal(0, perceptualOnly.FilteredCount);
        Assert.Empty(perceptualOnly.FilteredImageNames);

        // Exact MD5 remains unconditional even for an Empty page.
        FilteredImage exactFilter = await _service.CreateFilteredImageFromBytesAsync(
            grayPageBytes,
            "blank-exact.png",
            _library
        );
        ImageFilterResult exact = await _service.ApplyFiltersToChapterAsync(
            cbzPath,
            null,
            [exactFilter],
            CreateScratchScope(),
            ct
        );
        Assert.Equal(["blank.png"], exact.FilteredImageNames);
    }

    private static DenseImageClass DenseImageClassOf(FilteredImage filter)
    {
        Assert.True(DenseDescriptorCodec.TryDecode(filter.DenseDescriptor, out var descriptor));
        return descriptor!.Class;
    }

    private ImageFilterLibraryMutationScope CreateScratchScope() =>
        new()
        {
            Mode = ImageFilterMutationScopeMode.ScratchOutsideLibraryRoots,
            LibraryRoots = [_libraryRoot],
        };

    private static void CreateCbz(string path, params (string Name, byte[] Data)[] entries)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }

        using ZipArchive archive = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach ((string name, byte[] data) in entries)
        {
            using Stream stream = archive.CreateEntry(name).Open();
            stream.Write(data);
        }
    }

    private static byte[] CreateFlatGrayPng(int width, int height, byte value)
    {
        byte[] pixels = Enumerable.Repeat(value, width * height).ToArray();
        using Image image = Image.NewFromMemory(pixels, width, height, 1, Enums.BandFormat.Uchar);
        return image.PngsaveBuffer();
    }

    private static byte[] CreateNoiseTestImageBytes(int seed)
    {
        const int width = 64;
        const int height = 64;
        byte[] pixels = new byte[width * height];
        uint state = (uint)seed;
        for (int i = 0; i < pixels.Length; i++)
        {
            state = unchecked((state * 1664525u) + 1013904223u);
            pixels[i] = (byte)(state >> 24);
        }

        using Image image = Image.NewFromMemory(pixels, width, height, 1, Enums.BandFormat.Uchar);
        return image.PngsaveBuffer();
    }

    private static ulong FlipOneSetAndOneClearBit(ulong hash)
    {
        int setBit = FindBit(hash, set: true, skip: []);
        int clearBit = FindBit(hash, set: false, skip: []);
        return hash ^ (1UL << setBit) ^ (1UL << clearBit);
    }

    private static int FindBit(ulong hash, bool set, IReadOnlyCollection<int> skip)
    {
        for (int i = 0; i < 64; i++)
        {
            if (skip.Contains(i))
            {
                continue;
            }

            if (((hash >> i) & 1UL) == (set ? 1UL : 0UL))
            {
                return i;
            }
        }

        throw new InvalidOperationException("Hash is missing a bit with the requested value.");
    }
}
