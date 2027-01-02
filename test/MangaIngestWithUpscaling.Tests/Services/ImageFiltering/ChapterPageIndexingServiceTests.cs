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
            byte[] coarseDescriptor = CoarseDescriptorCodec.Encode(
                DenseImageClass.Ordinary,
                Enumerable.Range(0, 256).Select(i => (byte)(i % 251)).ToArray()
            );
            filterService
                .CalculatePageFingerprint(Arg.Any<byte[]>())
                .Returns(new PageFingerprint(0xCAFE_BABEUL, coarseDescriptor));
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
            Assert.Equal(coarseDescriptor, page.CoarseDescriptor);
            Assert.Equal(4, page.FileSizeBytes);
            Assert.Equal("jpg", page.Format);

            filterService.ClearReceivedCalls();

            // Calling IndexChapterIfMissingHashesAsync must return immediately without re-hashing.
            await service.IndexChapterIfMissingHashesAsync(chapter.Id, cbzPath, ct);
            filterService.DidNotReceive().CalculatePageFingerprint(Arg.Any<byte[]>());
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

    [Fact]
    public async Task IndexChapterAsync_RecordsEmptyAndUnreadablePages_SkipsReindex_AndClearsOnRepair()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabaseHelper.TestDbContext testDb = TestDatabaseHelper.CreateDatabase();
        ApplicationDbContext db = testDb.Context;

        var library = new Library
        {
            Name = "BrokenLib",
            NotUpscaledLibraryPath = Path.Combine(
                Path.GetTempPath(),
                "miwu-broken-" + Guid.NewGuid().ToString("N")
            ),
        };
        var manga = new Manga { PrimaryTitle = "BrokenManga", Library = library };
        var chapter = new Chapter
        {
            Manga = manga,
            FileName = "ch13.cbz",
            RelativePath = "BrokenManga/ch13.cbz",
        };
        db.Chapters.Add(chapter);
        await db.SaveChangesAsync(ct);

        string tempDir = Path.Combine(
            Path.GetTempPath(),
            "miwu-broken-cbz-" + Guid.NewGuid().ToString("N")
        );
        Directory.CreateDirectory(tempDir);
        string cbzPath = Path.Combine(tempDir, "ch13.cbz");
        try
        {
            using (ZipArchive archive = ZipFile.Open(cbzPath, ZipArchiveMode.Create))
            {
                using (Stream s = archive.CreateEntry("0001.jpg").Open())
                {
                    await s.WriteAsync(new byte[] { 10, 20, 30 }, ct);
                }

                // Empty (0-byte) entry
                archive.CreateEntry("0002.jpg").Open().Dispose();

                // Non-empty unreadable entry
                using (Stream s = archive.CreateEntry("0003.jpg").Open())
                {
                    await s.WriteAsync(new byte[] { 99, 98, 97 }, ct);
                }
            }

            IImageFilterService filterService = Substitute.For<IImageFilterService>();
            byte[] coarseDescriptor = CoarseDescriptorCodec.Encode(
                DenseImageClass.Ordinary,
                Enumerable.Repeat((byte)7, 256).ToArray()
            );
            filterService
                .CalculatePageFingerprint(Arg.Is<byte[]>(b => b.Length == 3 && b[0] == 10))
                .Returns(new PageFingerprint(0x1111_2222UL, coarseDescriptor));
            filterService
                .CalculatePageFingerprint(Arg.Is<byte[]>(b => b.Length == 3 && b[0] == 99))
                .Returns(_ => throw new InvalidDataException("buffer is not in a known format"));
            filterService.CalculateContentHash(Arg.Any<byte[]>()).Returns("hash-ok");

            var service = new ChapterPageIndexingService(
                filterService,
                NullLogger<ChapterPageIndexingService>.Instance,
                fallbackDbContext: db
            );

            await service.IndexChapterAsync(chapter.Id, cbzPath, ct);

            List<ChapterPage> pages = await db
                .ChapterPages.AsNoTracking()
                .Where(p => p.ChapterId == chapter.Id)
                .OrderBy(p => p.PageIndex)
                .ToListAsync(ct);

            Assert.Equal(3, pages.Count);

            // Healthy page
            Assert.Equal("0001.jpg", pages[0].EntryName);
            Assert.Equal(0x1111_2222UL, pages[0].PerceptualHash);
            Assert.Equal("hash-ok", pages[0].ContentHash);
            Assert.Equal(coarseDescriptor, pages[0].CoarseDescriptor);
            Assert.Null(pages[0].ErrorKind);
            Assert.Null(pages[0].ErrorMessage);

            // Empty 0-byte page
            Assert.Equal("0002.jpg", pages[1].EntryName);
            Assert.Equal(0, pages[1].FileSizeBytes);
            Assert.Null(pages[1].PerceptualHash);
            Assert.Null(pages[1].ContentHash);
            Assert.Null(pages[1].CoarseDescriptor);
            Assert.Equal(ChapterPageErrorKind.EmptyFile, pages[1].ErrorKind);
            Assert.Null(pages[1].ErrorMessage);

            // Unreadable page
            Assert.Equal("0003.jpg", pages[2].EntryName);
            Assert.Equal(3, pages[2].FileSizeBytes);
            Assert.Null(pages[2].PerceptualHash);
            Assert.Null(pages[2].ContentHash);
            Assert.Null(pages[2].CoarseDescriptor);
            Assert.Equal(ChapterPageErrorKind.UnreadableImage, pages[2].ErrorKind);
            Assert.Equal("buffer is not in a known format", pages[2].ErrorMessage);

            // Subsequent integrity checks must NOT reopen the CBZ once broken pages are recorded.
            filterService.ClearReceivedCalls();
            await service.IndexChapterIfMissingHashesAsync(chapter.Id, cbzPath, ct);
            filterService.DidNotReceive().CalculatePageFingerprint(Arg.Any<byte[]>());
            filterService.DidNotReceive().CalculatePerceptualHash(Arg.Any<byte[]>());
            filterService.DidNotReceive().CalculateContentHash(Arg.Any<byte[]>());

            // Replacing the broken entries with valid bytes and explicitly re-indexing clears errors.
            File.Delete(cbzPath);
            using (ZipArchive archive = ZipFile.Open(cbzPath, ZipArchiveMode.Create))
            {
                foreach (string name in new[] { "0001.jpg", "0002.jpg", "0003.jpg" })
                {
                    using Stream s = archive.CreateEntry(name).Open();
                    await s.WriteAsync(new byte[] { 10, 20, 30 }, ct);
                }
            }

            await service.IndexChapterAsync(chapter.Id, cbzPath, ct);

            List<ChapterPage> repaired = await db
                .ChapterPages.AsNoTracking()
                .Where(p => p.ChapterId == chapter.Id)
                .OrderBy(p => p.PageIndex)
                .ToListAsync(ct);

            Assert.All(repaired, page =>
            {
                Assert.Null(page.ErrorKind);
                Assert.Null(page.ErrorMessage);
                Assert.Equal(0x1111_2222UL, page.PerceptualHash);
                Assert.Equal("hash-ok", page.ContentHash);
                Assert.Equal(coarseDescriptor, page.CoarseDescriptor);
            });
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task IndexChapterIfMissingHashesAsync_ReindexesHealthyPageMissingCoarseDescriptor()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabaseHelper.TestDbContext testDb = TestDatabaseHelper.CreateDatabase();
        ApplicationDbContext db = testDb.Context;

        var library = new Library
        {
            Name = "CoarseBackfillLib",
            NotUpscaledLibraryPath = Path.Combine(
                Path.GetTempPath(),
                "miwu-coarse-" + Guid.NewGuid().ToString("N")
            ),
        };
        var manga = new Manga { PrimaryTitle = "CoarseManga", Library = library };
        var chapter = new Chapter
        {
            Manga = manga,
            FileName = "ch1.cbz",
            RelativePath = "CoarseManga/ch1.cbz",
        };
        db.Chapters.Add(chapter);
        await db.SaveChangesAsync(ct);

        // Legacy row: has pHash and content hash (so old completeness checks passed), but no
        // coarse descriptor.
        db.ChapterPages.Add(
            new ChapterPage
            {
                ChapterId = chapter.Id,
                PageIndex = 0,
                EntryName = "001.png",
                PerceptualHash = 0x1234_5678UL,
                ContentHash = "legacy-hash",
                CoarseDescriptor = null,
            }
        );
        await db.SaveChangesAsync(ct);

        string tempDir = Path.Combine(
            Path.GetTempPath(),
            "miwu-coarse-cbz-" + Guid.NewGuid().ToString("N")
        );
        Directory.CreateDirectory(tempDir);
        string cbzPath = Path.Combine(tempDir, "ch1.cbz");
        try
        {
            using (ZipArchive archive = ZipFile.Open(cbzPath, ZipArchiveMode.Create))
            {
                using Stream s = archive.CreateEntry("001.png").Open();
                await s.WriteAsync(new byte[] { 7, 8, 9, 10 }, ct);
            }

            IImageFilterService filterService = Substitute.For<IImageFilterService>();
            byte[] coarse = CoarseDescriptorCodec.Encode(
                DenseImageClass.Ordinary,
                Enumerable.Range(0, 256).Select(i => (byte)i).ToArray()
            );
            filterService
                .CalculatePageFingerprint(Arg.Any<byte[]>())
                .Returns(new PageFingerprint(0x1234_5678UL, coarse));
            filterService.CalculateContentHash(Arg.Any<byte[]>()).Returns("legacy-hash");

            var service = new ChapterPageIndexingService(
                filterService,
                NullLogger<ChapterPageIndexingService>.Instance,
                fallbackDbContext: db
            );

            await service.IndexChapterIfMissingHashesAsync(chapter.Id, cbzPath, ct);

            filterService.Received(1).CalculatePageFingerprint(Arg.Any<byte[]>());
            ChapterPage saved = await db
                .ChapterPages.AsNoTracking()
                .SingleAsync(p => p.ChapterId == chapter.Id, ct);
            Assert.Equal(coarse, saved.CoarseDescriptor);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task IndexChapterWithResultAsync_CorruptOnly_TruncatesError_AndShrinkingToZeroClearsRows()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabaseHelper.TestDbContext testDb = TestDatabaseHelper.CreateDatabase();
        ApplicationDbContext db = testDb.Context;

        var library = new Library
        {
            Name = "CorruptLib",
            NotUpscaledLibraryPath = Path.Combine(
                Path.GetTempPath(),
                "miwu-corrupt-" + Guid.NewGuid().ToString("N")
            ),
        };
        var manga = new Manga { PrimaryTitle = "CorruptManga", Library = library };
        var chapter = new Chapter
        {
            Manga = manga,
            FileName = "ch1.cbz",
            RelativePath = "CorruptManga/ch1.cbz",
        };
        db.Chapters.Add(chapter);
        await db.SaveChangesAsync(ct);

        string tempDir = Path.Combine(
            Path.GetTempPath(),
            "miwu-corrupt-cbz-" + Guid.NewGuid().ToString("N")
        );
        Directory.CreateDirectory(tempDir);
        string cbzPath = Path.Combine(tempDir, "ch1.cbz");
        try
        {
            using (ZipArchive archive = ZipFile.Open(cbzPath, ZipArchiveMode.Create))
            {
                using Stream s1 = archive.CreateEntry("0001.jpg").Open();
                await s1.WriteAsync(new byte[] { 1, 2, 3 }, ct);
            }

            IImageFilterService filterService = Substitute.For<IImageFilterService>();
            filterService
                .CalculatePageFingerprint(Arg.Any<byte[]>())
                .Returns(_ => throw new InvalidDataException(new string('x', 700)));

            var service = new ChapterPageIndexingService(
                filterService,
                NullLogger<ChapterPageIndexingService>.Instance,
                fallbackDbContext: db
            );

            ChapterPageIndexResult first = await service.IndexChapterWithResultAsync(
                chapter.Id,
                cbzPath,
                ct
            );
            Assert.True(first.Succeeded);
            Assert.Equal(1, first.TotalPages);
            Assert.Equal(1, first.BrokenPages);

            ChapterPage stored = await db
                .ChapterPages.AsNoTracking()
                .SingleAsync(p => p.ChapterId == chapter.Id, ct);
            Assert.Equal(ChapterPageErrorKind.UnreadableImage, stored.ErrorKind);
            Assert.Equal(512, stored.ErrorMessage?.Length);

            // Re-calling IndexChapterIfMissingHashesAsync must skip reopening the CBZ.
            filterService.ClearReceivedCalls();
            await service.IndexChapterIfMissingHashesAsync(chapter.Id, cbzPath, ct);
            filterService.DidNotReceive().CalculatePageFingerprint(Arg.Any<byte[]>());
            filterService.DidNotReceive().CalculatePerceptualHash(Arg.Any<byte[]>());

            // Replacing with a 0-image archive drops stale broken rows.
            File.Delete(cbzPath);
            using (ZipArchive emptyArchive = ZipFile.Open(cbzPath, ZipArchiveMode.Create))
            {
                using Stream s = emptyArchive.CreateEntry("ComicInfo.xml").Open();
                await s.WriteAsync("<ComicInfo />"u8.ToArray(), ct);
            }

            ChapterPageIndexResult cleared = await service.IndexChapterWithResultAsync(
                chapter.Id,
                cbzPath,
                ct
            );
            Assert.True(cleared.Succeeded);
            Assert.Equal(0, cleared.TotalPages);
            Assert.Equal(0, cleared.BrokenPages);
            Assert.Empty(
                await db
                    .ChapterPages.AsNoTracking()
                    .Where(p => p.ChapterId == chapter.Id)
                    .ToListAsync(ct)
            );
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
