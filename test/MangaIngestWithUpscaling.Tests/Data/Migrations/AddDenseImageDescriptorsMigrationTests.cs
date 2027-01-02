using System.Data.Common;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace MangaIngestWithUpscaling.Tests.Data.Migrations;

/// <summary>
/// Verifies that <c>AddDenseImageDescriptors</c> applies on both providers and leaves the new
/// nullable <c>FilteredImages.DenseDescriptor</c> and <c>ChapterPages.CoarseDescriptor</c> columns
/// NULL for rows that already existed before the migration.
/// </summary>
public class AddDenseImageDescriptorsMigrationTests
{
    private const string PreviousSqliteMigration =
        "20270102025640_FixFilteredImageMetadataAndHashProvenance";
    private const string PreviousPostgresMigration =
        "20270102025647_FixFilteredImageMetadataAndHashProvenance";

    [Fact]
    public async Task Migrate_ExistingFilterAndPageRowsGetNullDescriptorColumns()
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

        await migrator.MigrateAsync(previousMigration, ct);

        await using (
            ApplicationDbContext seed = await testDb.CreateContextAsync(ensureSchema: false, ct)
        )
        {
            var library = new Library
            {
                Name = "DenseMigrationLib",
                NotUpscaledLibraryPath = "/orig",
                UpscaledLibraryPath = "/up",
            };
            var manga = new Manga { PrimaryTitle = "DenseMigrationManga", Library = library };
            var chapter = new Chapter
            {
                Manga = manga,
                FileName = "ch1.cbz",
                RelativePath = "DenseMigrationManga/ch1.cbz",
            };
            seed.Libraries.Add(library);
            seed.Chapters.Add(chapter);
            await seed.SaveChangesAsync(ct);

            await InsertLegacyFilterRowAsync(seed, library.Id, ct);
            await InsertLegacyPageRowAsync(seed, chapter.Id, ct);
        }

        await migrator.MigrateAsync(targetMigration: null, ct);

        await using ApplicationDbContext verify = await testDb.CreateContextAsync(
            ensureSchema: false,
            ct
        );
        FilteredImage filter = await verify.FilteredImages.AsNoTracking().SingleAsync(ct);
        Assert.Null(filter.DenseDescriptor);
        ChapterPage page = await verify.ChapterPages.AsNoTracking().SingleAsync(ct);
        Assert.Null(page.CoarseDescriptor);
        Assert.Equal("001.png", page.EntryName);
    }

    private static async Task InsertLegacyFilterRowAsync(
        ApplicationDbContext context,
        int libraryId,
        CancellationToken ct
    )
    {
        DbConnection connection = context.Database.GetDbConnection();
        if (connection.State != System.Data.ConnectionState.Open)
        {
            await connection.OpenAsync(ct);
        }

        await using DbCommand cmd = connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO "FilteredImages" ("LibraryId", "OriginalFileName", "ThumbnailBase64", "MimeType", "FileSizeBytes", "DateAdded", "Description", "ContentHash", "OccurrenceCount", "LastMatchedAt")
            VALUES (@libraryId, @fileName, NULL, NULL, NULL, @dateAdded, NULL, 'legacy-content-hash', 0, NULL);
            """;
        AddParameter(cmd, "@libraryId", libraryId);
        AddParameter(cmd, "@fileName", "legacy.png");
        AddParameter(cmd, "@dateAdded", DateTime.UtcNow);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task InsertLegacyPageRowAsync(
        ApplicationDbContext context,
        int chapterId,
        CancellationToken ct
    )
    {
        DbConnection connection = context.Database.GetDbConnection();
        if (connection.State != System.Data.ConnectionState.Open)
        {
            await connection.OpenAsync(ct);
        }

        await using DbCommand cmd = connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO "ChapterPages" ("ChapterId", "PageIndex", "EntryName")
            VALUES (@chapterId, 0, '001.png');
            """;
        AddParameter(cmd, "@chapterId", chapterId);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static void AddParameter(DbCommand command, string name, object? value)
    {
        DbParameter parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value ?? DBNull.Value;
        command.Parameters.Add(parameter);
    }
}
