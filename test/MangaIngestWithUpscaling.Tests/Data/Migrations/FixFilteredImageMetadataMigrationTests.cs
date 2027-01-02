using System.Data.Common;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace MangaIngestWithUpscaling.Tests.Data.Migrations;

/// <summary>
/// Verifies that <c>FixFilteredImageMetadataAndHashProvenance</c> moves legacy note-like
/// <c>MimeType</c> values into <c>Description</c>, restores a MIME type from the original filename
/// extension (or NULL when unknown), leaves genuine <c>image/%</c> rows alone, and adds the
/// <c>PerceptualHashProvenance</c> column defaulting to <c>LegacyUnknown</c> on both providers.
/// </summary>
public class FixFilteredImageMetadataMigrationTests
{
    private const string PreviousSqliteMigration = "20261229181043_AddChapterPageErrors";
    private const string PreviousPostgresMigration = "20261229181048_AddChapterPageErrors";

    [Fact]
    public async Task Migrate_MovesNotesOutOfMimeTypeAndRestoresMimeTypeFromExtension()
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

        int libraryId;
        await using (
            ApplicationDbContext seed = await testDb.CreateContextAsync(ensureSchema: false, ct)
        )
        {
            var library = new Library
            {
                Name = "MetadataFixLib",
                NotUpscaledLibraryPath = "/orig",
                UpscaledLibraryPath = "/up",
            };
            seed.Libraries.Add(library);
            await seed.SaveChangesAsync(ct);
            libraryId = library.Id;

            await InsertFilteredImageRowAsync(
                seed,
                libraryId,
                "scans/031.png",
                "Spanish Manga Page ad",
                description: null,
                ct
            );
            await InsertFilteredImageRowAsync(
                seed,
                libraryId,
                "page_01.JPG",
                "A scam ad for youtube",
                description: "ads",
                ct
            );
            await InsertFilteredImageRowAsync(
                seed,
                libraryId,
                "31.avif",
                "image/avif",
                description: "legit",
                ct
            );
            await InsertFilteredImageRowAsync(
                seed,
                libraryId,
                "page.AVIF",
                "contains a space note",
                description: "   ",
                ct
            );
            await InsertFilteredImageRowAsync(
                seed,
                libraryId,
                "page.xyz",
                "another note",
                description: null,
                ct
            );
            await InsertFilteredImageRowAsync(
                seed,
                libraryId,
                "foo.bin",
                "image/png",
                description: "keep",
                ct
            );
            await InsertFilteredImageRowAsync(
                seed,
                libraryId,
                "note-with-space.png",
                "image/scan from publisher",
                description: null,
                ct
            );
            await InsertFilteredImageRowAsync(
                seed,
                libraryId,
                "extra-slash.png",
                "image/png/extra",
                description: null,
                ct
            );
            await InsertFilteredImageRowAsync(
                seed,
                libraryId,
                "empty-subtype.png",
                "image/",
                description: null,
                ct
            );
            await InsertFilteredImageRowAsync(
                seed,
                libraryId,
                "embedded-tab.png",
                "image/\tpng",
                description: null,
                ct
            );
            await InsertFilteredImageRowAsync(
                seed,
                libraryId,
                "uppercase.png",
                "IMAGE/PNG",
                description: "keep uppercase",
                ct
            );
            await InsertFilteredImageRowAsync(
                seed,
                libraryId,
                "trimmed.png",
                "\t image/png \r\n",
                description: "keep trimmed",
                ct
            );
        }

        await migrator.MigrateAsync(targetMigration: null, ct);

        await using ApplicationDbContext verify = await testDb.CreateContextAsync(
            ensureSchema: false,
            ct
        );
        List<FilteredImage> rows = await verify
            .FilteredImages.AsNoTracking()
            .OrderBy(f => f.OriginalFileName)
            .ToListAsync(ct);

        FilteredImage pngNote = rows.Single(f => f.OriginalFileName == "scans/031.png");
        Assert.Equal("Spanish Manga Page ad", pngNote.Description);
        Assert.Equal("image/png", pngNote.MimeType);

        FilteredImage jpgNote = rows.Single(f => f.OriginalFileName == "page_01.JPG");
        Assert.Equal("ads — A scam ad for youtube", jpgNote.Description);
        Assert.Equal("image/jpeg", jpgNote.MimeType);

        FilteredImage genuine = rows.Single(f => f.OriginalFileName == "31.avif");
        Assert.Equal("legit", genuine.Description);
        Assert.Equal("image/avif", genuine.MimeType);

        FilteredImage uppercaseExt = rows.Single(f => f.OriginalFileName == "page.AVIF");
        Assert.Equal("contains a space note", uppercaseExt.Description);
        Assert.Equal("image/avif", uppercaseExt.MimeType);

        FilteredImage unknownExt = rows.Single(f => f.OriginalFileName == "page.xyz");
        Assert.Equal("another note", unknownExt.Description);
        Assert.Null(unknownExt.MimeType);

        FilteredImage genuinePng = rows.Single(f => f.OriginalFileName == "foo.bin");
        Assert.Equal("keep", genuinePng.Description);
        Assert.Equal("image/png", genuinePng.MimeType);

        // Note-like values that merely start with "image/" must be repaired too.
        FilteredImage spaceNote = rows.Single(f => f.OriginalFileName == "note-with-space.png");
        Assert.Equal("image/scan from publisher", spaceNote.Description);
        Assert.Equal("image/png", spaceNote.MimeType);

        FilteredImage extraSlash = rows.Single(f => f.OriginalFileName == "extra-slash.png");
        Assert.Equal("image/png/extra", extraSlash.Description);
        Assert.Equal("image/png", extraSlash.MimeType);

        FilteredImage emptySubtype = rows.Single(f => f.OriginalFileName == "empty-subtype.png");
        Assert.Equal("image/", emptySubtype.Description);
        Assert.Equal("image/png", emptySubtype.MimeType);

        FilteredImage embeddedTab = rows.Single(f => f.OriginalFileName == "embedded-tab.png");
        Assert.Equal("image/\tpng", embeddedTab.Description);
        Assert.Equal("image/png", embeddedTab.MimeType);

        // Valid after trim and case-insensitive prefix check: untouched.
        FilteredImage uppercase = rows.Single(f => f.OriginalFileName == "uppercase.png");
        Assert.Equal("keep uppercase", uppercase.Description);
        Assert.Equal("IMAGE/PNG", uppercase.MimeType);

        FilteredImage trimmed = rows.Single(f => f.OriginalFileName == "trimmed.png");
        Assert.Equal("keep trimmed", trimmed.Description);
        Assert.Equal("\t image/png \r\n", trimmed.MimeType);

        Assert.All(rows, row =>
            Assert.Equal(PerceptualHashProvenance.LegacyUnknown, row.PerceptualHashProvenance)
        );
    }

    private static async Task InsertFilteredImageRowAsync(
        ApplicationDbContext context,
        int libraryId,
        string originalFileName,
        string? mimeType,
        string? description,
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
            INSERT INTO "FilteredImages" ("LibraryId", "OriginalFileName", "ThumbnailBase64", "MimeType", "FileSizeBytes", "DateAdded", "Description", "ContentHash", "PerceptualHash", "OccurrenceCount", "LastMatchedAt")
            VALUES (@libraryId, @originalFileName, NULL, @mimeType, NULL, @dateAdded, @description, NULL, NULL, 0, NULL);
            """;
        AddParameter(cmd, "@libraryId", libraryId);
        AddParameter(cmd, "@originalFileName", originalFileName);
        AddParameter(cmd, "@mimeType", mimeType);
        AddParameter(cmd, "@dateAdded", DateTime.UtcNow);
        AddParameter(cmd, "@description", description);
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
