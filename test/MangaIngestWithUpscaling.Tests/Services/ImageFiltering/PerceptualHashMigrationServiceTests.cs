using System.IO.Compression;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.ImageFiltering;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using NetVips;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.ImageFiltering;

public class PerceptualHashMigrationServiceTests : IDisposable
{
    private readonly string _tempDir;
    private readonly ImageFilterService _imageFilterService;
    private readonly ILogger<PerceptualHashMigrationService> _logger;

    public PerceptualHashMigrationServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"phash_migration_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _imageFilterService = new ImageFilterService(
            Substitute.For<ILogger<ImageFilterService>>(),
            Substitute.For<IStringLocalizer<ImageFilterService>>(),
            new GenericFileSystem()
        );
        _logger = Substitute.For<ILogger<PerceptualHashMigrationService>>();
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, true);
        }
    }

    [Fact]
    public async Task UpdateExistingFilteredImagesAsync_VerifiedOriginalPage_ComputesOriginalHashAndProvenance()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabaseHelper.TestDbContext testDb = TestDatabaseHelper.CreateDatabase();
        ApplicationDbContext db = testDb.Context;

        byte[] originalBytes = CreateNoisePng(seed: 101);
        string contentHash = _imageFilterService.CalculateContentHash(originalBytes);
        Library library = await SeedLibraryAsync(db, _tempDir, ct);
        await SeedIndexedOriginalPageAsync(
            db,
            library,
            "Series/ch1.cbz",
            "scans/001.png",
            originalBytes,
            contentHash,
            ct
        );
        FilteredImage filter = AddFilter(
            db,
            library,
            "001.png",
            contentHash,
            perceptualHash: null,
            PerceptualHashProvenance.LegacyUnknown
        );
        await db.SaveChangesAsync(ct);

        var progress = new List<(int Current, int Total)>();
        var service = new PerceptualHashMigrationService(db, _imageFilterService, _logger);

        PerceptualHashBackfillResult result = await service.UpdateExistingFilteredImagesAsync(
            ct,
            (current, total) => progress.Add((current, total))
        );

        Assert.Equal(1, result.Candidates);
        Assert.Equal(1, result.Updated);
        Assert.Equal(0, result.Unresolved);
        Assert.Equal([(0, 1), (1, 1)], progress);

        await using ApplicationDbContext verify = testDb.CreateContext();
        FilteredImage saved = await verify
            .FilteredImages.AsNoTracking()
            .SingleAsync(f => f.Id == filter.Id, ct);
        Assert.Equal(
            _imageFilterService.CalculatePerceptualHash(originalBytes),
            saved.PerceptualHash
        );
        Assert.Equal(PerceptualHashProvenance.Original, saved.PerceptualHashProvenance);
        Assert.NotNull(saved.DenseDescriptor);
        Assert.True(DenseDescriptorCodec.TryDecode(saved.DenseDescriptor, out var savedDescriptor));
        DenseImageDescriptor expected = DenseImageDescriptorFactory.CreateFromImageBytes(
            originalBytes
        );
        Assert.Equal(expected.Class, savedDescriptor!.Class);
        Assert.Equal(expected.Coarse16, savedDescriptor.Coarse16);
        Assert.Equal(expected.Luma512, savedDescriptor.Luma512);
    }

    [Fact]
    public async Task UpdateExistingFilteredImagesAsync_MismatchedOriginalBytes_AreNotTrusted()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabaseHelper.TestDbContext testDb = TestDatabaseHelper.CreateDatabase();
        ApplicationDbContext db = testDb.Context;

        byte[] expectedBytes = CreateNoisePng(seed: 201);
        byte[] actualCbzBytes = CreateNoisePng(seed: 202);
        string contentHash = _imageFilterService.CalculateContentHash(expectedBytes);
        Library library = await SeedLibraryAsync(db, _tempDir, ct);
        // The indexed row claims the expected content hash, but the CBZ entry on disk now holds
        // different bytes. Verification must reject it rather than trust the DB row.
        await SeedIndexedOriginalPageAsync(
            db,
            library,
            "Series/ch1.cbz",
            "001.png",
            actualCbzBytes,
            contentHash,
            ct
        );
        FilteredImage filter = AddFilter(
            db,
            library,
            "001.png",
            contentHash,
            perceptualHash: null,
            PerceptualHashProvenance.LegacyUnknown
        );
        await db.SaveChangesAsync(ct);

        var service = new PerceptualHashMigrationService(db, _imageFilterService, _logger);
        PerceptualHashBackfillResult result = await service.UpdateExistingFilteredImagesAsync(ct);

        Assert.Equal(1, result.Candidates);
        Assert.Equal(0, result.Updated);
        Assert.Equal(1, result.Unresolved);

        await using ApplicationDbContext verify = testDb.CreateContext();
        FilteredImage saved = await verify
            .FilteredImages.AsNoTracking()
            .SingleAsync(f => f.Id == filter.Id, ct);
        Assert.Null(saved.PerceptualHash);
        Assert.Null(saved.DenseDescriptor);
        Assert.Equal(PerceptualHashProvenance.LegacyUnknown, saved.PerceptualHashProvenance);
    }

    [Fact]
    public async Task UpdateExistingFilteredImagesAsync_OnlyThumbnail_LeavesHashNullAndNeverWritesThumbnailDerived()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabaseHelper.TestDbContext testDb = TestDatabaseHelper.CreateDatabase();
        ApplicationDbContext db = testDb.Context;

        byte[] thumbnailSource = CreateNoisePng(seed: 301);
        string thumbnailBase64 = await _imageFilterService.GenerateThumbnailBase64Async(
            thumbnailSource
        );
        Library library = await SeedLibraryAsync(db, _tempDir, ct);
        FilteredImage filter = AddFilter(
            db,
            library,
            "thumb-only.png",
            _imageFilterService.CalculateContentHash(thumbnailSource),
            perceptualHash: null,
            PerceptualHashProvenance.LegacyUnknown,
            thumbnailBase64
        );
        await db.SaveChangesAsync(ct);

        var service = new PerceptualHashMigrationService(db, _imageFilterService, _logger);
        PerceptualHashBackfillResult result = await service.UpdateExistingFilteredImagesAsync(ct);

        Assert.Equal(1, result.Candidates);
        Assert.Equal(0, result.Updated);
        Assert.Equal(1, result.Unresolved);

        await using ApplicationDbContext verify = testDb.CreateContext();
        FilteredImage saved = await verify
            .FilteredImages.AsNoTracking()
            .SingleAsync(f => f.Id == filter.Id, ct);
        Assert.Null(saved.PerceptualHash);
        Assert.Null(saved.DenseDescriptor);
        Assert.Equal(PerceptualHashProvenance.LegacyUnknown, saved.PerceptualHashProvenance);
    }

    [Fact]
    public async Task UpdateExistingFilteredImagesAsync_LegacyUnknownHash_WithVerifiedSource_IsUpgradedToOriginal()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabaseHelper.TestDbContext testDb = TestDatabaseHelper.CreateDatabase();
        ApplicationDbContext db = testDb.Context;

        byte[] originalBytes = CreateNoisePng(seed: 401);
        string contentHash = _imageFilterService.CalculateContentHash(originalBytes);
        Library library = await SeedLibraryAsync(db, _tempDir, ct);
        await SeedIndexedOriginalPageAsync(
            db,
            library,
            "Series/ch1.cbz",
            "001.png",
            originalBytes,
            contentHash,
            ct
        );
        // A pre-provenance hash that was in fact thumbnail-derived (or simply stale): it must be
        // replaced by a real original-source hash.
        const ulong staleHash = 0xFFFF_0000_FFFF_0000UL;
        FilteredImage filter = AddFilter(
            db,
            library,
            "001.png",
            contentHash,
            staleHash,
            PerceptualHashProvenance.LegacyUnknown
        );
        await db.SaveChangesAsync(ct);

        var service = new PerceptualHashMigrationService(db, _imageFilterService, _logger);
        PerceptualHashBackfillResult result = await service.UpdateExistingFilteredImagesAsync(ct);

        Assert.Equal(1, result.Updated);

        await using ApplicationDbContext verify = testDb.CreateContext();
        FilteredImage saved = await verify
            .FilteredImages.AsNoTracking()
            .SingleAsync(f => f.Id == filter.Id, ct);
        ulong expectedHash = _imageFilterService.CalculatePerceptualHash(originalBytes);
        Assert.NotEqual(staleHash, expectedHash);
        Assert.Equal(expectedHash, saved.PerceptualHash);
        Assert.Equal(PerceptualHashProvenance.Original, saved.PerceptualHashProvenance);
    }

    [Fact]
    public async Task UpdateExistingFilteredImagesAsync_ThumbnailDerivedHashWithoutVerifiedSource_IsPreserved()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabaseHelper.TestDbContext testDb = TestDatabaseHelper.CreateDatabase();
        ApplicationDbContext db = testDb.Context;

        const ulong thumbnailHash = 0xFFFF_0000_FFFF_0000UL;
        Library library = await SeedLibraryAsync(db, _tempDir, ct);
        FilteredImage filter = AddFilter(
            db,
            library,
            "thumb-derived.png",
            "content-without-indexed-page",
            thumbnailHash,
            PerceptualHashProvenance.ThumbnailDerived
        );
        await db.SaveChangesAsync(ct);

        var service = new PerceptualHashMigrationService(db, _imageFilterService, _logger);
        PerceptualHashBackfillResult result = await service.UpdateExistingFilteredImagesAsync(ct);

        Assert.Equal(1, result.Candidates);
        Assert.Equal(0, result.Updated);
        Assert.Equal(1, result.Unresolved);

        await using ApplicationDbContext verify = testDb.CreateContext();
        FilteredImage saved = await verify
            .FilteredImages.AsNoTracking()
            .SingleAsync(f => f.Id == filter.Id, ct);
        Assert.Equal(thumbnailHash, saved.PerceptualHash);
        Assert.Equal(PerceptualHashProvenance.ThumbnailDerived, saved.PerceptualHashProvenance);
    }

    [Fact]
    public async Task UpdateExistingFilteredImagesAsync_OriginalHashWithoutDenseDescriptor_BackfillsDenseDescriptor()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabaseHelper.TestDbContext testDb = TestDatabaseHelper.CreateDatabase();
        ApplicationDbContext db = testDb.Context;

        byte[] originalBytes = CreateNoisePng(seed: 501);
        string contentHash = _imageFilterService.CalculateContentHash(originalBytes);
        Library library = await SeedLibraryAsync(db, _tempDir, ct);
        await SeedIndexedOriginalPageAsync(
            db,
            library,
            "Series/ch1.cbz",
            "001.png",
            originalBytes,
            contentHash,
            ct
        );
        FilteredImage filter = AddFilter(
            db,
            library,
            "001.png",
            contentHash,
            _imageFilterService.CalculatePerceptualHash(originalBytes),
            PerceptualHashProvenance.Original
        );
        await db.SaveChangesAsync(ct);

        var service = new PerceptualHashMigrationService(db, _imageFilterService, _logger);
        PerceptualHashBackfillResult result = await service.UpdateExistingFilteredImagesAsync(ct);

        Assert.Equal(1, result.Candidates);
        Assert.Equal(1, result.Updated);
        Assert.Equal(0, result.Unresolved);

        await using ApplicationDbContext verify = testDb.CreateContext();
        FilteredImage saved = await verify
            .FilteredImages.AsNoTracking()
            .SingleAsync(f => f.Id == filter.Id, ct);
        Assert.Equal(PerceptualHashProvenance.Original, saved.PerceptualHashProvenance);
        Assert.NotNull(saved.DenseDescriptor);
        Assert.True(DenseDescriptorCodec.TryDecode(saved.DenseDescriptor, out var descriptor));
        Assert.Equal(
            DenseImageDescriptorFactory.CreateFromImageBytes(originalBytes).Coarse16,
            descriptor!.Coarse16
        );
    }

    [Fact]
    public async Task UpdateExistingFilteredImagesAsync_FilterWithoutContentHash_IsSkippedWithoutThrowing()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabaseHelper.TestDbContext testDb = TestDatabaseHelper.CreateDatabase();
        ApplicationDbContext db = testDb.Context;

        Library library = await SeedLibraryAsync(db, _tempDir, ct);
        FilteredImage filter = AddFilter(
            db,
            library,
            "no-content-hash.png",
            contentHash: null,
            perceptualHash: null,
            PerceptualHashProvenance.LegacyUnknown
        );
        await db.SaveChangesAsync(ct);

        var service = new PerceptualHashMigrationService(db, _imageFilterService, _logger);
        PerceptualHashBackfillResult result = await service.UpdateExistingFilteredImagesAsync(ct);

        Assert.Equal(0, result.Candidates);
        Assert.Equal(0, result.Updated);
        Assert.Equal(0, result.Unresolved);

        await using ApplicationDbContext verify = testDb.CreateContext();
        FilteredImage saved = await verify
            .FilteredImages.AsNoTracking()
            .SingleAsync(f => f.Id == filter.Id, ct);
        Assert.Null(saved.PerceptualHash);
        Assert.Equal(PerceptualHashProvenance.LegacyUnknown, saved.PerceptualHashProvenance);
    }

    [Fact]
    public async Task UpdateExistingFilteredImagesAsync_DescriptorFailure_LeavesFilterUnchangedAndUnresolved()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabaseHelper.TestDbContext testDb = TestDatabaseHelper.CreateDatabase();
        ApplicationDbContext db = testDb.Context;

        // The verified bytes pass the MD5 check and yield a perceptual hash, but they are not a
        // decodable image, so building the dense descriptor throws after the hash was already
        // computed. A second valid candidate makes the service save (Updated == 1), so the
        // failing row is actually flushed: if the failing candidate assigned its hash or
        // provenance before the descriptor threw, that partial upgrade would be persisted.
        byte[] corruptBytes = [1, 2, 3, 4, 5, 6, 7, 8];
        string corruptContentHash = _imageFilterService.CalculateContentHash(corruptBytes);
        const ulong originalHash = 0xFFFF_0000_FFFF_0000UL;
        byte[] originalDenseDescriptor = DenseDescriptorCodec.Encode(
            new DenseImageDescriptor(
                DenseImageClass.Ordinary,
                new byte[256],
                new byte[256 * 256],
                new byte[512 * 512],
                new byte[512 * 512]
            )
        );

        byte[] validBytes = CreateNoisePng(seed: 601);
        string validContentHash = _imageFilterService.CalculateContentHash(validBytes);
        const ulong recomputedValidHash = 0x1234_5678_9ABC_DEF0UL;

        Library library = await SeedLibraryAsync(db, _tempDir, ct);
        await SeedIndexedOriginalPageAsync(
            db,
            library,
            "Series/corrupt.cbz",
            "001.png",
            corruptBytes,
            corruptContentHash,
            ct
        );
        await SeedIndexedOriginalPageAsync(
            db,
            library,
            "Series/valid.cbz",
            "002.png",
            validBytes,
            validContentHash,
            ct
        );
        FilteredImage failingFilter = AddFilter(
            db,
            library,
            "001.png",
            corruptContentHash,
            originalHash,
            PerceptualHashProvenance.LegacyUnknown
        );
        failingFilter.DenseDescriptor = originalDenseDescriptor;
        FilteredImage validFilter = AddFilter(
            db,
            library,
            "002.png",
            validContentHash,
            perceptualHash: null,
            PerceptualHashProvenance.LegacyUnknown
        );
        await db.SaveChangesAsync(ct);

        IImageFilterService failingService = Substitute.For<IImageFilterService>();
        failingService
            .CalculateContentHash(Arg.Any<byte[]>())
            .Returns(ci => _imageFilterService.CalculateContentHash(ci.Arg<byte[]>()));
        failingService.CalculatePerceptualHash(Arg.Any<byte[]>()).Returns(recomputedValidHash);
        var service = new PerceptualHashMigrationService(db, failingService, _logger);

        PerceptualHashBackfillResult result = await service.UpdateExistingFilteredImagesAsync(ct);

        Assert.Equal(2, result.Candidates);
        Assert.Equal(1, result.Updated);
        Assert.Equal(1, result.Unresolved);

        await using ApplicationDbContext verify = testDb.CreateContext();
        FilteredImage savedFailing = await verify
            .FilteredImages.AsNoTracking()
            .SingleAsync(f => f.Id == failingFilter.Id, ct);
        Assert.Equal(originalHash, savedFailing.PerceptualHash);
        Assert.Equal(PerceptualHashProvenance.LegacyUnknown, savedFailing.PerceptualHashProvenance);
        Assert.Equal(originalDenseDescriptor, savedFailing.DenseDescriptor);

        FilteredImage savedValid = await verify
            .FilteredImages.AsNoTracking()
            .SingleAsync(f => f.Id == validFilter.Id, ct);
        Assert.Equal(recomputedValidHash, savedValid.PerceptualHash);
        Assert.Equal(PerceptualHashProvenance.Original, savedValid.PerceptualHashProvenance);
        Assert.NotNull(savedValid.DenseDescriptor);
    }

    private static async Task<Library> SeedLibraryAsync(
        ApplicationDbContext db,
        string notUpscaledRoot,
        CancellationToken ct
    )
    {
        var library = new Library
        {
            Name = "MigrationLib",
            NotUpscaledLibraryPath = notUpscaledRoot,
        };
        db.Libraries.Add(library);
        await db.SaveChangesAsync(ct);
        return library;
    }

    private static async Task SeedIndexedOriginalPageAsync(
        ApplicationDbContext db,
        Library library,
        string relativePath,
        string entryName,
        byte[] cbzEntryBytes,
        string indexedContentHash,
        CancellationToken ct
    )
    {
        var manga = new Manga
        {
            PrimaryTitle = "Manga-" + Guid.NewGuid().ToString("N"),
            Library = library,
            LibraryId = library.Id,
        };
        var chapter = new Chapter
        {
            Manga = manga,
            FileName = Path.GetFileName(relativePath),
            RelativePath = relativePath,
        };
        db.Chapters.Add(chapter);
        await db.SaveChangesAsync(ct);

        db.ChapterPages.Add(
            new ChapterPage
            {
                ChapterId = chapter.Id,
                PageIndex = 0,
                EntryName = entryName,
                ContentHash = indexedContentHash,
                PerceptualHash = 0xFFFF_0000_FFFF_0000UL,
            }
        );
        await db.SaveChangesAsync(ct);

        WriteCbz(
            Path.Combine(library.NotUpscaledLibraryPath, relativePath),
            entryName,
            cbzEntryBytes
        );
    }

    private static FilteredImage AddFilter(
        ApplicationDbContext db,
        Library library,
        string originalFileName,
        string? contentHash,
        ulong? perceptualHash,
        PerceptualHashProvenance provenance,
        string? thumbnailBase64 = null
    )
    {
        var filter = new FilteredImage
        {
            Library = library,
            LibraryId = library.Id,
            OriginalFileName = originalFileName,
            ContentHash = contentHash,
            PerceptualHash = perceptualHash,
            PerceptualHashProvenance = provenance,
            ThumbnailBase64 = thumbnailBase64,
        };
        db.FilteredImages.Add(filter);
        return filter;
    }

    private static void WriteCbz(string path, string entryName, byte[] data)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (File.Exists(path))
        {
            File.Delete(path);
        }

        using ZipArchive archive = ZipFile.Open(path, ZipArchiveMode.Create);
        using Stream stream = archive.CreateEntry(entryName).Open();
        stream.Write(data);
    }

    private static byte[] CreateNoisePng(int seed)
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
}
