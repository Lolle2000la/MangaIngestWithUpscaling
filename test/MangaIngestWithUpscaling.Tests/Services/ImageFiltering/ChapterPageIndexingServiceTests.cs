using System.IO.Compression;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.ImageFiltering;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using ChapterPage = MangaIngestWithUpscaling.Data.LibraryManagement.ChapterPage;

namespace MangaIngestWithUpscaling.Tests.Services.ImageFiltering;

public class ChapterPageIndexingServiceTests
{
    [Fact]
    public async Task IndexChapterAsync_PersistsHashesAndMetadata_AndIfMissingSkipsWhenComplete()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabaseHelper.TestDbContext testDb = TestDatabaseHelper.CreateDatabase();
        ApplicationDbContext db = testDb.Context;

        var library = new Library
        {
            Name = "IndexLib",
            NotUpscaledLibraryPath = Path.Combine(
                Path.GetTempPath(),
                "miwu-index-" + Guid.NewGuid().ToString("N")
            ),
        };
        var manga = new Manga { PrimaryTitle = "IndexManga", Library = library };
        var chapter = new Chapter
        {
            Manga = manga,
            FileName = "ch1.cbz",
            RelativePath = "IndexManga/ch1.cbz",
        };
        db.Chapters.Add(chapter);
        await db.SaveChangesAsync(ct);

        string tempDir = Path.Combine(
            Path.GetTempPath(),
            "miwu-index-cbz-" + Guid.NewGuid().ToString("N")
        );
        Directory.CreateDirectory(tempDir);
        string cbzPath = Path.Combine(tempDir, "ch1.cbz");
        try
        {
            using (ZipArchive archive = ZipFile.Open(cbzPath, ZipArchiveMode.Create))
            {
                ZipArchiveEntry entry = archive.CreateEntry("001.jpg");
                await using Stream s = entry.Open();
                await s.WriteAsync(new byte[] { 1, 2, 3, 4 }, ct);
            }

            IImageFilterService filterService = Substitute.For<IImageFilterService>();
            filterService.CalculatePerceptualHash(Arg.Any<byte[]>()).Returns(0xCAFE_BABEUL);
            filterService.CalculateContentHash(Arg.Any<byte[]>()).Returns("abcd1234");

            var service = new ChapterPageIndexingService(
                filterService,
                NullLogger<ChapterPageIndexingService>.Instance,
                fallbackDbContext: db
            );

            await service.IndexChapterAsync(chapter.Id, cbzPath, ct);

            ChapterPage page = await db
                .ChapterPages.AsNoTracking()
                .SingleAsync(p => p.ChapterId == chapter.Id, ct);
            Assert.Equal(0, page.PageIndex);
            Assert.Equal("001.jpg", page.EntryName);
            Assert.Equal(0xCAFE_BABEUL, page.PerceptualHash);
            Assert.Equal("abcd1234", page.ContentHash);
            Assert.Equal(4, page.FileSizeBytes);
            Assert.Equal("jpg", page.Format);

            filterService.ClearReceivedCalls();

            // Calling IndexChapterIfMissingHashesAsync must return immediately without re-hashing.
            await service.IndexChapterIfMissingHashesAsync(chapter.Id, cbzPath, ct);
            filterService.DidNotReceive().CalculatePerceptualHash(Arg.Any<byte[]>());
            filterService.DidNotReceive().CalculateContentHash(Arg.Any<byte[]>());
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}
