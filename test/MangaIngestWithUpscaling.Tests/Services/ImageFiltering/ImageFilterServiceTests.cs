using System.IO.Compression;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.ImageFiltering;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Testing;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using NetVips;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.ImageFiltering;

public class ImageFilterServiceTests : IDisposable
{
    private readonly ILogger<ImageFilterService> _mockLogger;
    private readonly ImageFilterService _service;
    private readonly string _tempDir;
    private readonly string _testCbzPath;
    private readonly string _testImagePath;

    public ImageFilterServiceTests()
    {
        _mockLogger = Substitute.For<ILogger<ImageFilterService>>();
        _service = new ImageFilterService(
            _mockLogger,
            Substitute.For<IStringLocalizer<ImageFilterService>>(),
            new GenericFileSystem()
        );
        _tempDir = Path.Combine(Path.GetTempPath(), $"image_filter_test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);

        _testCbzPath = Path.Combine(_tempDir, "test.cbz");
        _testImagePath = Path.Combine(_tempDir, "test.jpg");

        CreateTestFiles();
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ApplyFiltersToChapterAsync_WithNonExistentFile_ShouldReturnError()
    {
        // Arrange
        var nonExistentPath = Path.Combine(_tempDir, "nonexistent.cbz");
        var filters = new List<FilteredImage>();

        // Act
        var result = await _service.ApplyFiltersToChapterAsync(
            nonExistentPath,
            null,
            filters,
            CreateMutationScope(),
            TestContext.Current.CancellationToken
        );

        // Assert
        Assert.Contains($"Original CBZ file not found: {nonExistentPath}", result.ErrorMessages);
        Assert.Equal(0, result.FilteredCount);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ApplyFiltersToChapterAsync_WithNonExistentUpscaledFile_ShouldReturnError()
    {
        // Arrange
        var nonExistentUpscaledPath = Path.Combine(_tempDir, "nonexistent_upscaled.cbz");
        var filters = new List<FilteredImage>();

        // Act
        var result = await _service.ApplyFiltersToChapterAsync(
            _testCbzPath,
            nonExistentUpscaledPath,
            filters,
            CreateMutationScope(),
            TestContext.Current.CancellationToken
        );

        // Assert
        Assert.Contains(
            $"Upscaled CBZ file not found: {nonExistentUpscaledPath}",
            result.ErrorMessages
        );
        Assert.Equal(0, result.FilteredCount);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ApplyFiltersToChapterAsync_WithNoFilters_ShouldReturnEmptyResult()
    {
        // Arrange
        var filters = new List<FilteredImage>();

        // Act
        var result = await _service.ApplyFiltersToChapterAsync(
            _testCbzPath,
            null,
            filters,
            CreateMutationScope(),
            TestContext.Current.CancellationToken
        );

        // Assert
        Assert.Equal(0, result.FilteredCount);
        Assert.Empty(result.FilteredImageNames);
        Assert.Empty(result.ErrorMessages);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ApplyFiltersToChapterAsync_WithValidFile_ShouldCompleteWithoutErrors()
    {
        // Arrange
        var filters = new List<FilteredImage>
        {
            new()
            {
                OriginalFileName = "nonexistent.jpg",
                ContentHash = "somehash",
                Library = CreateTestLibrary(),
            },
        };

        // Act
        var result = await _service.ApplyFiltersToChapterAsync(
            _testCbzPath,
            null,
            filters,
            CreateMutationScope(),
            TestContext.Current.CancellationToken
        );

        // Assert: the filter's content hash does not match the CBZ entry and it carries no
        // perceptual hash, so nothing is filtered. Asserting a lower bound (>= 0) let an
        // implementation that filtered the wrong images — or nothing at all — pass.
        Assert.Empty(result.ErrorMessages);
        Assert.Equal(0, result.FilteredCount);
        Assert.Empty(result.FilteredImageNames);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ApplyFiltersToChapterAsync_WithMultipleMatchingImages_RewritesEachArchiveOnce()
    {
        // Arrange
        byte[] blockedBytes = [0xAA, 0xBB, 0xCC, 0xDD];
        byte[] keepBytes = CreateTestImageBytes(differentContent: true);
        string libraryRoot = Path.Combine(_tempDir, "library-root");
        string scratchDir = Path.Combine(_tempDir, "ingest-scratch");
        Directory.CreateDirectory(libraryRoot);
        Directory.CreateDirectory(scratchDir);
        string originalCbzPath = Path.Combine(scratchDir, "chapter1.cbz");
        string upscaledCbzPath = Path.Combine(scratchDir, "chapter1-upscaled.cbz");
        CreateCbzWithEntries(
            originalCbzPath,
            ("blocked1.jpg", blockedBytes),
            ("blocked2.jpg", blockedBytes),
            ("blocked3.jpg", blockedBytes),
            ("keep.jpg", keepBytes)
        );
        CreateCbzWithEntries(
            upscaledCbzPath,
            ("blocked1.jpg", blockedBytes),
            ("blocked2.jpg", blockedBytes),
            ("blocked3.jpg", blockedBytes),
            ("keep.jpg", keepBytes)
        );

        var filters = new List<FilteredImage>
        {
            new()
            {
                OriginalFileName = "blocked1.jpg",
                ContentHash = _service.CalculateContentHash(blockedBytes),
                Library = CreateTestLibrary(),
            },
        };

        var recordingFileSystem = new RecordingMoveFileSystem();
        ImageFilterService service = new(
            _mockLogger,
            Substitute.For<IStringLocalizer<ImageFilterService>>(),
            recordingFileSystem
        );
        var createdScratches = new List<string>();
        Action<string>? previousObserver = SharedTestSeams.ScratchDirectoryObserver;
        SharedTestSeams.ScratchDirectoryObserver = path =>
        {
            lock (createdScratches)
            {
                createdScratches.Add(path);
            }
        };

        try
        {
            // Act
            var result = await service.ApplyFiltersToChapterAsync(
                originalCbzPath,
                upscaledCbzPath,
                filters,
                new ImageFilterLibraryMutationScope
                {
                    Mode = ImageFilterMutationScopeMode.ScratchOutsideLibraryRoots,
                    LibraryRoots = [libraryRoot],
                },
                TestContext.Current.CancellationToken
            );

            // Assert
            Assert.Equal(3, result.FilteredCount);
            Assert.Equal(
                ["blocked1.jpg", "blocked2.jpg", "blocked3.jpg"],
                result.FilteredImageNames
            );
            Assert.Empty(result.ErrorMessages);

            // One scratch copy and one publish per archive, not one per matched image: three
            // blocked images across two archives must produce two scratches and two moves, not six.
            string[] scratches;
            lock (createdScratches)
            {
                scratches = createdScratches.ToArray();
            }

            Assert.Equal(2, scratches.Length);
            foreach (string scratch in scratches)
            {
                Assert.StartsWith(
                    "miwu-cbz-cleanup-",
                    Path.GetFileName(scratch),
                    StringComparison.Ordinal
                );
                Assert.False(Directory.Exists(scratch));
            }

            Assert.Equal(2, recordingFileSystem.Moves.Count);
            Assert.Contains(recordingFileSystem.Moves, move =>
                move.Destination == originalCbzPath && move.Overwrite
            );
            Assert.Contains(recordingFileSystem.Moves, move =>
                move.Destination == upscaledCbzPath && move.Overwrite
            );

            using (ZipArchive archive = ZipFile.OpenRead(originalCbzPath))
            {
                Assert.Equal(
                    ["keep.jpg"],
                    archive.Entries.Select(e => e.FullName).OrderBy(n => n, StringComparer.Ordinal)
                );
                // The surviving page keeps its exact bytes: the batched rewrite must not
                // re-encode or drop pages.
                Assert.Equal(keepBytes, ReadAllEntryBytes(archive.Entries.Single()));
            }

            using (ZipArchive upscaledArchive = ZipFile.OpenRead(upscaledCbzPath))
            {
                Assert.Equal(
                    ["keep.jpg"],
                    upscaledArchive
                        .Entries.Select(e => e.FullName)
                        .OrderBy(n => n, StringComparer.Ordinal)
                );
                Assert.Equal(keepBytes, ReadAllEntryBytes(upscaledArchive.Entries.Single()));
            }
        }
        finally
        {
            SharedTestSeams.ScratchDirectoryObserver = previousObserver;
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ApplyFiltersToChapterAsync_ReturnsFilterMatchCountsWithoutMutatingFilters()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        byte[] blockedBytes = [0x11, 0x22, 0x33, 0x44];
        byte[] keepBytes = CreateTestImageBytes(differentContent: true);
        string libraryRoot = Path.Combine(_tempDir, "counts-library");
        string scratchDir = Path.Combine(_tempDir, "counts-scratch");
        Directory.CreateDirectory(libraryRoot);
        Directory.CreateDirectory(scratchDir);
        string cbzPath = Path.Combine(scratchDir, "chapter1.cbz");
        CreateCbzWithEntries(
            cbzPath,
            ("blocked1.jpg", blockedBytes),
            ("blocked2.jpg", blockedBytes),
            ("keep.jpg", keepBytes)
        );
        var filter = new FilteredImage
        {
            OriginalFileName = "blocked1.jpg",
            ContentHash = _service.CalculateContentHash(blockedBytes),
            Library = CreateTestLibrary(),
        };

        ImageFilterResult result = await _service.ApplyFiltersToChapterAsync(
            cbzPath,
            null,
            [filter],
            new ImageFilterLibraryMutationScope
            {
                Mode = ImageFilterMutationScopeMode.ScratchOutsideLibraryRoots,
                LibraryRoots = [libraryRoot],
            },
            ct
        );

        Assert.Equal(2, result.FilteredCount);
        Assert.Equal(2, result.FilterMatchCounts[filter]);
        Assert.Single(result.FilterMatchCounts);
        // The service records matches on the result only; the caller persists the counts on the
        // owning tracked entities so parallel chapter workers never mutate shared filter objects.
        Assert.Equal(0, filter.OccurrenceCount);
        Assert.Null(filter.LastMatchedAt);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ApplyFiltersToChapterAsync_PerceptualMatchAtHammingDistanceTwo_RemovesPage()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        byte[] pageBytes = CreateNoiseTestImageBytes(seed: 12345);
        ulong pageHash = _service.CalculatePerceptualHash(pageBytes);
        Assert.True(ImageFilterMatchPolicy.IsUsablePerceptualHash(pageHash));
        ulong filterHash = FlipOneSetAndOneClearBit(pageHash);
        Assert.Equal(2, NetVipsPerceptualHash.CalculateHammingDistance(pageHash, filterHash));

        string cbzPath = CreatePerceptualTestCbz(pageBytes);

        FilteredImage filter = new()
        {
            OriginalFileName = "blocked.png",
            ContentHash = "unrelated-content-hash",
            PerceptualHash = filterHash,
            Library = CreateTestLibrary(),
        };

        ImageFilterResult result = await _service.ApplyFiltersToChapterAsync(
            cbzPath,
            null,
            [filter],
            CreatePerceptualMutationScope(),
            ct
        );

        Assert.Empty(result.ErrorMessages);
        Assert.Equal(["blocked.png"], result.FilteredImageNames);
        using ZipArchive archive = ZipFile.OpenRead(cbzPath);
        Assert.Equal(["keep.png"], archive.Entries.Select(e => e.FullName));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ApplyFiltersToChapterAsync_PerceptualHashAtHammingDistanceFour_DoesNotRemovePage()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        byte[] pageBytes = CreateNoiseTestImageBytes(seed: 12345);
        ulong pageHash = _service.CalculatePerceptualHash(pageBytes);
        Assert.True(ImageFilterMatchPolicy.IsUsablePerceptualHash(pageHash));
        ulong filterHash = FlipTwoSetAndTwoClearBits(pageHash);
        Assert.Equal(4, NetVipsPerceptualHash.CalculateHammingDistance(pageHash, filterHash));

        string cbzPath = CreatePerceptualTestCbz(pageBytes);

        FilteredImage filter = new()
        {
            OriginalFileName = "blocked.png",
            ContentHash = "unrelated-content-hash",
            PerceptualHash = filterHash,
            Library = CreateTestLibrary(),
        };

        ImageFilterResult result = await _service.ApplyFiltersToChapterAsync(
            cbzPath,
            null,
            [filter],
            CreatePerceptualMutationScope(),
            ct
        );

        Assert.Empty(result.ErrorMessages);
        Assert.Equal(0, result.FilteredCount);
        using ZipArchive archive = ZipFile.OpenRead(cbzPath);
        Assert.Equal(["blocked.png", "keep.png"], archive.Entries.Select(e => e.FullName));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ApplyFiltersToChapterAsync_DegenerateFilterHashAtDistanceOne_DoesNotRemovePage()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        byte[] pageBytes = CreateNoiseTestImageBytes(seed: 12345);
        ulong pageHash = _service.CalculatePerceptualHash(pageBytes);
        Assert.True(ImageFilterMatchPolicy.IsUsablePerceptualHash(pageHash));
        ulong filterHash = pageHash ^ 1UL;
        Assert.False(ImageFilterMatchPolicy.IsUsablePerceptualHash(filterHash));
        Assert.Equal(1, NetVipsPerceptualHash.CalculateHammingDistance(pageHash, filterHash));

        string cbzPath = CreatePerceptualTestCbz(pageBytes);

        FilteredImage filter = new()
        {
            OriginalFileName = "blocked.png",
            ContentHash = "unrelated-content-hash",
            PerceptualHash = filterHash,
            Library = CreateTestLibrary(),
        };

        ImageFilterResult result = await _service.ApplyFiltersToChapterAsync(
            cbzPath,
            null,
            [filter],
            CreatePerceptualMutationScope(),
            ct
        );

        Assert.Empty(result.ErrorMessages);
        Assert.Equal(0, result.FilteredCount);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ApplyFiltersToChapterAsync_ExactContentHashStillMatchesWhenPerceptualHashIsDegenerate()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        byte[] pageBytes = CreateNoiseTestImageBytes(seed: 12345);
        string cbzPath = CreatePerceptualTestCbz(pageBytes);

        FilteredImage filter = new()
        {
            OriginalFileName = "blocked.png",
            ContentHash = _service.CalculateContentHash(pageBytes),
            PerceptualHash = 0UL,
            Library = CreateTestLibrary(),
        };

        ImageFilterResult result = await _service.ApplyFiltersToChapterAsync(
            cbzPath,
            null,
            [filter],
            CreatePerceptualMutationScope(),
            ct
        );

        Assert.Empty(result.ErrorMessages);
        Assert.Equal(["blocked.png"], result.FilteredImageNames);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void CalculateContentHash_WithValidImageBytes_ShouldReturnConsistentHash()
    {
        // Arrange
        var imageBytes = CreateTestImageBytes();

        // Act
        var hash1 = _service.CalculateContentHash(imageBytes);
        var hash2 = _service.CalculateContentHash(imageBytes);

        // Assert
        Assert.NotNull(hash1);
        Assert.NotNull(hash2);
        Assert.Equal(hash1, hash2);
        Assert.True(hash1.Length > 0);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void CalculateContentHash_WithDifferentImageBytes_ShouldReturnDifferentHashes()
    {
        // Arrange
        var imageBytes1 = CreateTestImageBytes();
        var imageBytes2 = CreateTestImageBytes(differentContent: true);

        // Act
        var hash1 = _service.CalculateContentHash(imageBytes1);
        var hash2 = _service.CalculateContentHash(imageBytes2);

        // Assert
        Assert.NotEqual(hash1, hash2);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void CalculatePerceptualHash_WithValidImageBytes_ShouldReturnValidHash()
    {
        // Arrange
        var imageBytes = CreateTestImageBytes();

        // Act
        var hash = _service.CalculatePerceptualHash(imageBytes);

        // Assert: a degenerate hash (0, or one value for every image) must fail. The hash of the
        // fixed test image is non-zero, and the two differently-patterned test images must not
        // collide.
        Assert.NotEqual(0UL, hash);
        var differentHash = _service.CalculatePerceptualHash(
            CreateTestImageBytes(differentContent: true)
        );
        Assert.NotEqual(hash, differentHash);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void CalculatePerceptualHash_WithSameImageBytes_ShouldReturnSameHash()
    {
        // Arrange
        var imageBytes = CreateTestImageBytes();

        // Act
        var hash1 = _service.CalculatePerceptualHash(imageBytes);
        var hash2 = _service.CalculatePerceptualHash(imageBytes);

        // Assert
        Assert.Equal(hash1, hash2);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void CalculateImageSimilarity_WithIdenticalHashes_ShouldReturn100Percent()
    {
        // Arrange
        const ulong hash = 12345UL;

        // Act
        var similarity = _service.CalculateImageSimilarity(hash, hash);

        // Assert
        Assert.Equal(100.0, similarity);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void CalculateImageSimilarity_WithDifferentHashes_ShouldReturnLessThan100Percent()
    {
        // Arrange
        const ulong hash1 = 12345UL;
        const ulong hash2 = 54321UL;

        // Act
        var similarity = _service.CalculateImageSimilarity(hash1, hash2);

        // Assert: 12345 ^ 54321 has five set bits, so the similarity is (64-5)/64*100. Asserting only
        // a lower bound (>= 0) was satisfied by a zero result.
        Assert.Equal(92.1875, similarity);
        Assert.True(similarity < 100.0); // Different hashes should not be 100% similar
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void CalculateHammingDistance_WithIdenticalHashes_ShouldReturnZero()
    {
        // Arrange
        const ulong hash = 12345UL;

        // Act
        var distance = _service.CalculateHammingDistance(hash, hash);

        // Assert
        Assert.Equal(0, distance);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void CalculateHammingDistance_WithDifferentHashes_ShouldReturnPositiveValue()
    {
        // Arrange
        const ulong hash1 = 12345UL;
        const ulong hash2 = 54321UL;

        // Act
        var distance = _service.CalculateHammingDistance(hash1, hash2);

        // Assert: 12345 ^ 54321 has five set bits. The test name promises a positive value, so assert
        // the exact distance; a lower bound of >= 0 was satisfied by a zero result.
        Assert.Equal(5, distance);
        Assert.True(distance <= 64); // Max hamming distance for 64-bit value
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task GenerateThumbnailBase64Async_WithValidImageBytes_ShouldReturnBase64String()
    {
        // Arrange
        var imageBytes = CreateTestImageBytes();

        // Act
        var thumbnail = await _service.GenerateThumbnailBase64Async(imageBytes);

        // Assert
        Assert.NotNull(thumbnail);
        Assert.True(thumbnail.Length > 0);

        // Should be valid base64
        var exception = Record.Exception(() => Convert.FromBase64String(thumbnail));
        Assert.Null(exception);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task GenerateThumbnailBase64Async_WithCustomMaxSize_ShouldUseSpecifiedSize()
    {
        // Arrange
        var imageBytes = CreateTestImageBytes();
        const int customMaxSize = 75;

        // Act
        var thumbnail = await _service.GenerateThumbnailBase64Async(imageBytes, customMaxSize);

        // Assert
        Assert.NotNull(thumbnail);
        Assert.True(thumbnail.Length > 0);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CreateFilteredImageFromBytesAsync_WithValidInputs_ShouldCreateFilteredImage()
    {
        // Arrange
        var imageBytes = CreateTestImageBytes();
        var fileName = "test.jpg";
        var library = CreateTestLibrary();
        const string mimeType = "image/jpeg";
        const string description = "Test description";

        // Act
        FilteredImage result = await _service.CreateFilteredImageFromBytesAsync(
            imageBytes,
            fileName,
            library,
            mimeType,
            description
        );

        // Assert
        Assert.NotNull(result);
        Assert.Equal(fileName, result.OriginalFileName);
        Assert.Equal(mimeType, result.MimeType);
        Assert.Equal(description, result.Description);
        Assert.Equal(imageBytes.Length, result.FileSizeBytes);
        Assert.NotNull(result.ContentHash);
        Assert.NotNull(result.PerceptualHash);
        Assert.NotNull(result.ThumbnailBase64);
        Assert.True(result.DateAdded <= DateTime.UtcNow);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CreateFilteredImageFromBytesAsync_WithNullMimeType_ShouldInferFromFileName()
    {
        // Arrange
        var imageBytes = CreateTestImageBytes();
        var fileName = "test.png";
        var library = CreateTestLibrary();

        // Act
        var result = await _service.CreateFilteredImageFromBytesAsync(
            imageBytes,
            fileName,
            library
        );

        // Assert
        Assert.NotNull(result);
        Assert.Equal("image/png", result.MimeType);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CreateFilteredImageFromFileAsync_WithNonExistentFile_ShouldThrowFileNotFoundException()
    {
        // Arrange
        var nonExistentPath = Path.Combine(_tempDir, "nonexistent.jpg");
        var library = CreateTestLibrary();

        // Act & Assert
        await Assert.ThrowsAsync<FileNotFoundException>(() =>
            _service.CreateFilteredImageFromFileAsync(
                nonExistentPath,
                library,
                cancellationToken: TestContext.Current.CancellationToken
            )
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CreateFilteredImageFromFileAsync_WithValidFile_ShouldCreateFilteredImage()
    {
        // Arrange
        var library = CreateTestLibrary();

        // Act
        var result = await _service.CreateFilteredImageFromFileAsync(
            _testImagePath,
            library,
            "Test description",
            TestContext.Current.CancellationToken
        );

        // Assert
        Assert.NotNull(result);
        Assert.Equal("test.jpg", result.OriginalFileName);
        Assert.Equal("Test description", result.Description);
        Assert.NotNull(result.ContentHash);
        Assert.NotNull(result.PerceptualHash);
        Assert.NotNull(result.ThumbnailBase64);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CreateFilteredImageFromCbzAsync_WithNonExistentCbz_ShouldThrowFileNotFoundException()
    {
        // Arrange
        var nonExistentPath = Path.Combine(_tempDir, "nonexistent.cbz");
        var library = CreateTestLibrary();

        // Act & Assert
        await Assert.ThrowsAsync<FileNotFoundException>(() =>
            _service.CreateFilteredImageFromCbzAsync(
                nonExistentPath,
                "image.jpg",
                library,
                cancellationToken: TestContext.Current.CancellationToken
            )
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CreateFilteredImageFromCbzAsync_WithNonExistentEntry_ShouldThrowArgumentException()
    {
        // Arrange
        var library = CreateTestLibrary();

        // Act & Assert
        var exception = await Assert.ThrowsAsync<ArgumentException>(() =>
            _service.CreateFilteredImageFromCbzAsync(
                _testCbzPath,
                "nonexistent.jpg",
                library,
                cancellationToken: TestContext.Current.CancellationToken
            )
        );

        Assert.Contains("not found in CBZ file", exception.Message);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CreateFilteredImageFromCbzAsync_WithValidEntry_ShouldCreateFilteredImage()
    {
        // Arrange
        var library = CreateTestLibrary();

        // Act
        FilteredImage result = await _service.CreateFilteredImageFromCbzAsync(
            _testCbzPath,
            "test_image.jpg",
            library,
            "Test description",
            TestContext.Current.CancellationToken
        );

        // Assert
        Assert.NotNull(result);
        Assert.Equal("test_image.jpg", result.OriginalFileName);
        Assert.Equal("Test description", result.Description);
        Assert.NotNull(result.ContentHash);
        Assert.NotNull(result.PerceptualHash);
        Assert.NotNull(result.ThumbnailBase64);
        Assert.Equal(PerceptualHashProvenance.Original, result.PerceptualHashProvenance);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CreateFilteredImageFromBytesAsync_WithNoteLikeMimeType_InfersMimeAndKeepsDescription()
    {
        byte[] imageBytes = CreateTestImageBytes();
        Library library = CreateTestLibrary();

        FilteredImage result = await _service.CreateFilteredImageFromBytesAsync(
            imageBytes,
            "test.png",
            library,
            mimeType: "Spanish Manga Page ad",
            description: "The note belongs in Description"
        );

        Assert.Equal("image/png", result.MimeType);
        Assert.Equal("The note belongs in Description", result.Description);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CreateFilteredImageFromBytesAsync_WithNoteLikeMimeTypeAndUnknownExtension_LeavesMimeNull()
    {
        byte[] imageBytes = CreateTestImageBytes();
        Library library = CreateTestLibrary();

        FilteredImage result = await _service.CreateFilteredImageFromBytesAsync(
            imageBytes,
            "test.unknownext",
            library,
            mimeType: "A scam ad for youtube",
            description: "still the description"
        );

        Assert.Null(result.MimeType);
        Assert.Equal("still the description", result.Description);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CreateFilteredImageFromCbzAsync_FromUpscaledArchive_ResolvesOriginalPageByFilenameStem()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string originalRoot = Path.Combine(_tempDir, "resolve-orig");
        string upscaledRoot = Path.Combine(_tempDir, "resolve-upscaled");
        string relativeCbz = Path.Combine("Series", "chapter.cbz");
        string originalCbz = Path.Combine(originalRoot, relativeCbz);
        string upscaledCbz = Path.Combine(upscaledRoot, relativeCbz);
        Directory.CreateDirectory(Path.GetDirectoryName(originalCbz)!);
        Directory.CreateDirectory(Path.GetDirectoryName(upscaledCbz)!);

        byte[] originalBytes = CreateNoiseTestImageBytes(seed: 111);
        byte[] upscaledBytes = CreateNoiseTestImageBytes(seed: 222);
        CreateCbzWithEntries(originalCbz, ("002.jpg", originalBytes));
        CreateCbzWithEntries(upscaledCbz, ("002.avif", upscaledBytes));

        var library = new Library
        {
            Id = 1,
            Name = "Resolve Library",
            NotUpscaledLibraryPath = originalRoot,
            UpscaledLibraryPath = upscaledRoot,
        };

        FilteredImage result = await _service.CreateFilteredImageFromCbzAsync(
            upscaledCbz,
            "002.avif",
            library,
            "note",
            ct
        );

        Assert.Equal("002.jpg", result.OriginalFileName);
        Assert.Equal(_service.CalculateContentHash(originalBytes), result.ContentHash);
        Assert.Equal("image/jpeg", result.MimeType);
        Assert.Equal(_service.CalculatePerceptualHash(originalBytes), result.PerceptualHash);
        Assert.Equal(PerceptualHashProvenance.Original, result.PerceptualHashProvenance);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CreateFilteredImageFromCbzAsync_FromUpscaledArchive_PrefersExactEntryNameOverStem()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string originalRoot = Path.Combine(_tempDir, "resolve-exact-orig");
        string upscaledRoot = Path.Combine(_tempDir, "resolve-exact-upscaled");
        string relativeCbz = "chapter.cbz";
        Directory.CreateDirectory(originalRoot);
        Directory.CreateDirectory(upscaledRoot);
        string originalCbz = Path.Combine(originalRoot, relativeCbz);
        string upscaledCbz = Path.Combine(upscaledRoot, relativeCbz);

        byte[] originalBytes = CreateNoiseTestImageBytes(seed: 333);
        byte[] exactOriginalBytes = CreateNoiseTestImageBytes(seed: 444);
        CreateCbzWithEntries(
            originalCbz,
            ("scans/002.avif", exactOriginalBytes),
            ("scans/002.jpg", originalBytes)
        );
        CreateCbzWithEntries(upscaledCbz, ("scans/002.avif", originalBytes));

        var library = new Library
        {
            Id = 1,
            Name = "Resolve Library",
            NotUpscaledLibraryPath = originalRoot,
            UpscaledLibraryPath = upscaledRoot,
        };

        FilteredImage result = await _service.CreateFilteredImageFromCbzAsync(
            upscaledCbz,
            "scans/002.avif",
            library,
            null,
            ct
        );

        Assert.Equal("scans/002.avif", result.OriginalFileName);
        Assert.Equal(_service.CalculateContentHash(exactOriginalBytes), result.ContentHash);
        Assert.Equal("image/avif", result.MimeType);
        Assert.Equal(_service.CalculatePerceptualHash(exactOriginalBytes), result.PerceptualHash);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CreateFilteredImageFromCbzAsync_FromUpscaledArchive_FallsBackWhenOriginalArchiveMissing()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string originalRoot = Path.Combine(_tempDir, "fallback-orig");
        string upscaledRoot = Path.Combine(_tempDir, "fallback-upscaled");
        Directory.CreateDirectory(originalRoot);
        Directory.CreateDirectory(upscaledRoot);
        string upscaledCbz = Path.Combine(upscaledRoot, "chapter.cbz");

        byte[] upscaledBytes = CreateNoiseTestImageBytes(seed: 555);
        CreateCbzWithEntries(upscaledCbz, ("002.avif", upscaledBytes));

        var library = new Library
        {
            Id = 1,
            Name = "Fallback Library",
            NotUpscaledLibraryPath = originalRoot,
            UpscaledLibraryPath = upscaledRoot,
        };

        FilteredImage result = await _service.CreateFilteredImageFromCbzAsync(
            upscaledCbz,
            "002.avif",
            library,
            null,
            ct
        );

        Assert.Equal("002.avif", result.OriginalFileName);
        Assert.Equal(_service.CalculateContentHash(upscaledBytes), result.ContentHash);
        Assert.Equal("image/avif", result.MimeType);
        Assert.Equal(_service.CalculatePerceptualHash(upscaledBytes), result.PerceptualHash);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CreateFilteredImageFromCbzAsync_FromOriginalArchive_UsesSuppliedPage()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string originalRoot = Path.Combine(_tempDir, "nonscaled-orig");
        string upscaledRoot = Path.Combine(_tempDir, "nonscaled-upscaled");
        Directory.CreateDirectory(originalRoot);
        Directory.CreateDirectory(upscaledRoot);
        string originalCbz = Path.Combine(originalRoot, "chapter.cbz");

        byte[] originalBytes = CreateNoiseTestImageBytes(seed: 666);
        CreateCbzWithEntries(originalCbz, ("002.jpg", originalBytes));

        var library = new Library
        {
            Id = 1,
            Name = "Original Library",
            NotUpscaledLibraryPath = originalRoot,
            UpscaledLibraryPath = upscaledRoot,
        };

        FilteredImage result = await _service.CreateFilteredImageFromCbzAsync(
            originalCbz,
            "002.jpg",
            library,
            null,
            ct
        );

        Assert.Equal("002.jpg", result.OriginalFileName);
        Assert.Equal(_service.CalculateContentHash(originalBytes), result.ContentHash);
        Assert.Equal("image/jpeg", result.MimeType);
        Assert.Equal(_service.CalculatePerceptualHash(originalBytes), result.PerceptualHash);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ApplyFiltersToChapterAsync_ThumbnailDerivedFilterHash_DoesNotRemovePage()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        byte[] pageBytes = CreateNoiseTestImageBytes(seed: 12345);
        ulong pageHash = _service.CalculatePerceptualHash(pageBytes);
        Assert.True(ImageFilterMatchPolicy.IsUsablePerceptualHash(pageHash));

        string cbzPath = CreatePerceptualTestCbz(pageBytes);

        FilteredImage filter = new()
        {
            OriginalFileName = "blocked.png",
            ContentHash = "unrelated-content-hash",
            PerceptualHash = pageHash,
            PerceptualHashProvenance = PerceptualHashProvenance.ThumbnailDerived,
            Library = CreateTestLibrary(),
        };

        ImageFilterResult result = await _service.ApplyFiltersToChapterAsync(
            cbzPath,
            null,
            [filter],
            CreatePerceptualMutationScope(),
            ct
        );

        Assert.Empty(result.ErrorMessages);
        Assert.Equal(0, result.FilteredCount);
        using ZipArchive archive = ZipFile.OpenRead(cbzPath);
        Assert.Equal(["blocked.png", "keep.png"], archive.Entries.Select(e => e.FullName));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ApplyFiltersToChapterAsync_ThumbnailDerivedFilter_ExactContentHashStillRemovesPage()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        byte[] pageBytes = CreateNoiseTestImageBytes(seed: 12345);
        string cbzPath = CreatePerceptualTestCbz(pageBytes);

        FilteredImage filter = new()
        {
            OriginalFileName = "blocked.png",
            ContentHash = _service.CalculateContentHash(pageBytes),
            PerceptualHash = _service.CalculatePerceptualHash(pageBytes),
            PerceptualHashProvenance = PerceptualHashProvenance.ThumbnailDerived,
            Library = CreateTestLibrary(),
        };

        ImageFilterResult result = await _service.ApplyFiltersToChapterAsync(
            cbzPath,
            null,
            [filter],
            CreatePerceptualMutationScope(),
            ct
        );

        Assert.Empty(result.ErrorMessages);
        Assert.Equal(["blocked.png"], result.FilteredImageNames);
    }

    private ImageFilterLibraryMutationScope CreatePerceptualMutationScope()
    {
        string libraryRoot = Path.Combine(_tempDir, "library-root");
        Directory.CreateDirectory(libraryRoot);
        return new ImageFilterLibraryMutationScope
        {
            Mode = ImageFilterMutationScopeMode.ScratchOutsideLibraryRoots,
            LibraryRoots = [libraryRoot],
        };
    }

    private string CreatePerceptualTestCbz(byte[] pageBytes)
    {
        string cbzPath = Path.Combine(_tempDir, $"perceptual-{Guid.NewGuid():N}.cbz");
        CreateCbzWithEntries(
            cbzPath,
            ("blocked.png", pageBytes),
            ("keep.png", CreateNoiseTestImageBytes(seed: 67890))
        );
        return cbzPath;
    }

    private static byte[] CreateNoiseTestImageBytes(int seed)
    {
        // Deterministic pseudo-random 64x64 grayscale image: distinct DCT coefficients produce a
        // normal pHash with popcount 32, unlike flat or banded synthetic images.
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
        // Flipping one set and one clear bit keeps the hash at popcount 32 while changing two bits.
        int setBit = FindBit(hash, set: true, skip: []);
        int clearBit = FindBit(hash, set: false, skip: []);
        return hash ^ (1UL << setBit) ^ (1UL << clearBit);
    }

    private static ulong FlipTwoSetAndTwoClearBits(ulong hash)
    {
        // Flipping two set and two clear bits keeps the hash at popcount 32 while changing four
        // bits, the smallest distance above the threshold reachable by two normal pHashes.
        int firstSet = FindBit(hash, set: true, skip: []);
        int secondSet = FindBit(hash, set: true, skip: [firstSet]);
        int firstClear = FindBit(hash, set: false, skip: []);
        int secondClear = FindBit(hash, set: false, skip: [firstClear]);
        return hash
            ^ (1UL << firstSet)
            ^ (1UL << secondSet)
            ^ (1UL << firstClear)
            ^ (1UL << secondClear);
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

    private ImageFilterLibraryMutationScope CreateMutationScope() =>
        new()
        {
            LibraryRoots = [_tempDir],
            OriginalLibraryRoots = [_tempDir],
            OwnerChapterId = 1,
        };

    private static void CreateCbzWithEntries(
        string path,
        params (string Name, byte[] Data)[] entries
    )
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

    private static byte[] ReadAllEntryBytes(ZipArchiveEntry entry)
    {
        using Stream stream = entry.Open();
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    private sealed class RecordingMoveFileSystem : IFileSystem
    {
        private readonly GenericFileSystem _inner = new();

        public List<MoveCall> Moves { get; } = [];

        public void Move(string sourceFileName, string destFileName) =>
            Move(sourceFileName, destFileName, overwrite: false);

        public void Move(string sourceFileName, string destFileName, bool overwrite)
        {
            Moves.Add(new MoveCall(sourceFileName, destFileName, overwrite));
            _inner.Move(sourceFileName, destFileName, overwrite);
        }

        public void CreateDirectory(string path) => _inner.CreateDirectory(path);

        public void ApplyPermissions(string path) => _inner.ApplyPermissions(path);

        public bool FileExists(string path) => _inner.FileExists(path);

        internal readonly record struct MoveCall(string Source, string Destination, bool Overwrite);
    }

    private void CreateTestFiles()
    {
        // Create a test image file
        var testImageBytes = CreateTestImageBytes();
        File.WriteAllBytes(_testImagePath, testImageBytes);

        // Create a test CBZ file with an image entry
        using var fileStream = new FileStream(_testCbzPath, FileMode.Create);
        using var archive = new ZipArchive(fileStream, ZipArchiveMode.Create);

        var entry = archive.CreateEntry("test_image.jpg");
        using var entryStream = entry.Open();
        entryStream.Write(testImageBytes);
    }

    private static byte[] CreateTestImageBytes(bool differentContent = false)
    {
        // Create a simple but valid test image using NetVips directly
        // This ensures compatibility with NetVips processing
        try
        {
            Image image;

            if (differentContent)
            {
                // Create a different pattern - vertical stripes
                Image? leftHalf = Image.Black(16, 32) + 200;
                Image? rightHalf = Image.Black(16, 32) + 80;
                image = leftHalf.Join(rightHalf, Enums.Direction.Horizontal);
            }
            else
            {
                // Create a simple checkerboard-like pattern with horizontal bands
                Image? topHalf = Image.Black(32, 16) + 150;
                Image? bottomHalf = Image.Black(32, 16) + 80;
                image = topHalf.Join(bottomHalf, Enums.Direction.Vertical);
            }

            // Save as JPEG bytes (simpler than PNG and widely supported)
            return image.JpegsaveBuffer();
        }
        catch
        {
            // Fallback to a minimal valid JPEG if NetVips fails
            return CreateMinimalJpeg(differentContent);
        }
    }

    private static byte[] CreateMinimalJpeg(bool differentContent = false)
    {
        // Create a minimal valid JPEG header for a 32x32 grayscale image
        // This is a very basic JPEG that most image libraries can read
        var jpeg = new List<byte>();

        // JPEG SOI marker
        jpeg.AddRange(new byte[] { 0xFF, 0xD8 });

        // APP0 marker (JFIF)
        jpeg.AddRange(
            new byte[]
            {
                0xFF,
                0xE0,
                0x00,
                0x10,
                0x4A,
                0x46,
                0x49,
                0x46,
                0x00,
                0x01,
                0x01,
                0x01,
                0x00,
                0x48,
                0x00,
                0x48,
                0x00,
                0x00,
            }
        );

        // DQT marker (quantization table)
        jpeg.AddRange(new byte[] { 0xFF, 0xDB, 0x00, 0x43, 0x00 });

        // Standard luminance quantization table (simplified)
        byte[] qtable = new byte[64];
        for (int i = 0; i < 64; i++)
        {
            qtable[i] = (byte)(10 + (i % 20)); // Simple pattern
        }

        jpeg.AddRange(qtable);

        // SOF0 marker (start of frame)
        jpeg.AddRange(
            new byte[]
            {
                0xFF,
                0xC0,
                0x00,
                0x11,
                0x08,
                0x00,
                0x20,
                0x00,
                0x20,
                0x01,
                0x01,
                0x11,
                0x00,
                0x02,
                0x11,
                0x01,
                0x03,
                0x11,
                0x01,
            }
        );

        // DHT marker (Huffman table) - simplified
        jpeg.AddRange(
            new byte[]
            {
                0xFF,
                0xC4,
                0x00,
                0x1A,
                0x00,
                0x00,
                0x01,
                0x05,
                0x01,
                0x01,
                0x01,
                0x01,
                0x01,
                0x01,
                0x00,
                0x00,
                0x00,
                0x00,
                0x00,
                0x00,
                0x00,
                0x00,
                0x01,
                0x02,
                0x03,
                0x04,
                0x05,
                0x06,
                0x07,
                0x08,
                0x09,
                0x0A,
                0x0B,
            }
        );

        // SOS marker (start of scan)
        jpeg.AddRange(new byte[] { 0xFF, 0xDA, 0x00, 0x08, 0x01, 0x01, 0x00, 0x00, 0x3F, 0x00 });

        // Minimal image data (32x32 pixels)
        for (int i = 0; i < 1024; i++) // 32*32 pixels worth of data
        {
            if (differentContent)
            {
                jpeg.Add((byte)(0x80 + (i % 64))); // Different pattern
            }
            else
            {
                jpeg.Add((byte)(0x40 + (i % 32))); // Checkerboard-like pattern
            }
        }

        // EOI marker
        jpeg.AddRange(new byte[] { 0xFF, 0xD9 });

        return jpeg.ToArray();
    }

    private static Library CreateTestLibrary()
    {
        return new Library
        {
            Id = 1,
            Name = "Test Library",
            IngestPaths = [new LibraryIngestPath { Path = "/test/path" }],
        };
    }
}
