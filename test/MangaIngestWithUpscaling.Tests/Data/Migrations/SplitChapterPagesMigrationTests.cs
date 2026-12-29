using System.Data.Common;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace MangaIngestWithUpscaling.Tests.Data.Migrations;

/// <summary>
/// Verifies that the <c>SplitChapterPagesAndAddPerceptualHash</c> migration backfills existing
/// <c>ChapterPageUpscales</c> rows into <c>ChapterPages</c> and links them via
/// <c>ChapterPageId</c> before dropping the moved columns, on both SQLite and PostgreSQL.
/// </summary>
public class SplitChapterPagesMigrationTests
{
    private const string PreviousSqliteMigration =
        "20261228235818_AddWorkerSettingsAndProfilePipeline";
    private const string PreviousPostgresMigration =
        "20261228235824_AddWorkerSettingsAndProfilePipeline";

    [Fact]
    public async Task Migrate_BackfillsExistingChapterPageUpscalesIntoChapterPages()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase testDb = TestDatabaseFactory.Create();
        await using ApplicationDbContext context = await testDb.CreateContextAsync(
            ensureSchema: false,
            ct
        );

        bool isPostgres = context.Database.IsNpgsql();
        string previousMigration = isPostgres ? PreviousPostgresMigration : PreviousSqliteMigration;
        IMigrator migrator = context.GetService<IMigrator>();

        // Move to the migration immediately before the ChapterPage split.
        await migrator.MigrateAsync(previousMigration, ct);

        int chapterId;
        await using (
            ApplicationDbContext seed = await testDb.CreateContextAsync(ensureSchema: false, ct)
        )
        {
            var library = new Library
            {
                Name = "SplitTestLib",
                NotUpscaledLibraryPath = "/orig",
                UpscaledLibraryPath = "/up",
            };
            var manga = new Manga { PrimaryTitle = "SplitTestManga", Library = library };
            var chapter = new Chapter
            {
                Manga = manga,
                FileName = "ch1.cbz",
                RelativePath = "SplitTestManga/ch1.cbz",
                IsUpscaled = true,
            };
            seed.Chapters.Add(chapter);
            await seed.SaveChangesAsync(ct);
            chapterId = chapter.Id;

            DbConnection connection = seed.Database.GetDbConnection();
            await connection.OpenAsync(ct);
            await using DbCommand cmd = connection.CreateCommand();
            cmd.CommandText = $"""
                INSERT INTO "ChapterPageUpscales" ("ChapterId", "PageIndex", "SourceEntryName", "OriginalWidth", "OriginalHeight", "IsGrayscale", "OutputEntryName", "CompressionFormat", "Quality", "UpscalerVersion")
                VALUES ({chapterId}, 0, 'scans/001.jpg', 1200, 1800, {(
                    isPostgres ? "true" : "1"
                )}, '001.avif', 0, 82, '1.2.3');
                """;
            await cmd.ExecuteNonQueryAsync(ct);
        }

        // Migrate forward to latest (SplitChapterPagesAndAddPerceptualHash).
        await migrator.MigrateAsync(targetMigration: null, ct);

        await using ApplicationDbContext verify = await testDb.CreateContextAsync(
            ensureSchema: false,
            ct
        );
        MangaIngestWithUpscaling.Data.LibraryManagement.ChapterPage page = await verify
            .ChapterPages.AsNoTracking()
            .Include(p => p.Upscale)
            .SingleAsync(p => p.ChapterId == chapterId, ct);

        Assert.Equal(0, page.PageIndex);
        Assert.Equal("scans/001.jpg", page.EntryName);
        Assert.Equal(1200, page.Width);
        Assert.Equal(1800, page.Height);
        Assert.True(page.IsGrayscale);
        Assert.Null(page.PerceptualHash);

        Assert.NotNull(page.Upscale);
        Assert.Equal(page.Id, page.Upscale!.ChapterPageId);
        Assert.Equal("001.avif", page.Upscale.OutputEntryName);
        Assert.Equal(CompressionFormat.Avif, page.Upscale.CompressionFormat);
        Assert.Equal(82, page.Upscale.Quality);
        Assert.Equal("1.2.3", page.Upscale.UpscalerVersion);
    }
}
