using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MangaIngestWithUpscaling.Data.Sqlite.Migrations
{
    /// <inheritdoc />
    public partial class FixFilteredImageMetadataAndHashProvenance : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "PerceptualHashProvenance",
                table: "FilteredImages",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0
            );

            // Legacy rows stored free-text human notes in MimeType instead of a MIME type. Move
            // the note into Description (preserving an existing Description) and then restore a
            // real MIME type from the original filename extension. Both statements use the same
            // predicate, which mirrors ImageFilterService.IsPlausibleImageMimeType: the trimmed
            // value must start with "image/" (case-insensitive), contain no whitespace, have
            // exactly one '/' and a non-empty subtype. The MimeType column is only rewritten
            // after the note was copied.
            migrationBuilder.Sql(
                """
                UPDATE "FilteredImages"
                SET "Description" = CASE
                    WHEN "Description" IS NULL OR TRIM("Description") = '' THEN "MimeType"
                    ELSE "Description" || ' — ' || "MimeType"
                END
                WHERE "MimeType" IS NOT NULL
                  AND TRIM("MimeType", ' ' || CHAR(9) || CHAR(10) || CHAR(11) || CHAR(12) || CHAR(13)) <> ''
                  AND NOT (
                      LOWER(SUBSTR(TRIM("MimeType", ' ' || CHAR(9) || CHAR(10) || CHAR(11) || CHAR(12) || CHAR(13)), 1, 6)) = 'image/'
                      AND LENGTH(TRIM("MimeType", ' ' || CHAR(9) || CHAR(10) || CHAR(11) || CHAR(12) || CHAR(13))) > 6
                      AND LENGTH(TRIM("MimeType", ' ' || CHAR(9) || CHAR(10) || CHAR(11) || CHAR(12) || CHAR(13)))
                          - LENGTH(REPLACE(TRIM("MimeType", ' ' || CHAR(9) || CHAR(10) || CHAR(11) || CHAR(12) || CHAR(13)), '/', '')) = 1
                      AND INSTR(TRIM("MimeType", ' ' || CHAR(9) || CHAR(10) || CHAR(11) || CHAR(12) || CHAR(13)), ' ') = 0
                      AND INSTR(TRIM("MimeType", ' ' || CHAR(9) || CHAR(10) || CHAR(11) || CHAR(12) || CHAR(13)), CHAR(9)) = 0
                      AND INSTR(TRIM("MimeType", ' ' || CHAR(9) || CHAR(10) || CHAR(11) || CHAR(12) || CHAR(13)), CHAR(10)) = 0
                      AND INSTR(TRIM("MimeType", ' ' || CHAR(9) || CHAR(10) || CHAR(11) || CHAR(12) || CHAR(13)), CHAR(11)) = 0
                      AND INSTR(TRIM("MimeType", ' ' || CHAR(9) || CHAR(10) || CHAR(11) || CHAR(12) || CHAR(13)), CHAR(12)) = 0
                      AND INSTR(TRIM("MimeType", ' ' || CHAR(9) || CHAR(10) || CHAR(11) || CHAR(12) || CHAR(13)), CHAR(13)) = 0
                  );
                """
            );

            // Same extension -> MIME mapping as ImageConstants.GetMimeTypeFromExtension; an
            // unknown extension normalises to NULL rather than keeping note-like text.
            migrationBuilder.Sql(
                """
                UPDATE "FilteredImages"
                SET "MimeType" = CASE
                    WHEN LOWER("OriginalFileName") LIKE '%.png' THEN 'image/png'
                    WHEN LOWER("OriginalFileName") LIKE '%.jpg' THEN 'image/jpeg'
                    WHEN LOWER("OriginalFileName") LIKE '%.jpeg' THEN 'image/jpeg'
                    WHEN LOWER("OriginalFileName") LIKE '%.webp' THEN 'image/webp'
                    WHEN LOWER("OriginalFileName") LIKE '%.bmp' THEN 'image/bmp'
                    WHEN LOWER("OriginalFileName") LIKE '%.tif' THEN 'image/tiff'
                    WHEN LOWER("OriginalFileName") LIKE '%.tiff' THEN 'image/tiff'
                    WHEN LOWER("OriginalFileName") LIKE '%.avif' THEN 'image/avif'
                    ELSE NULL
                END
                WHERE "MimeType" IS NOT NULL
                  AND TRIM("MimeType", ' ' || CHAR(9) || CHAR(10) || CHAR(11) || CHAR(12) || CHAR(13)) <> ''
                  AND NOT (
                      LOWER(SUBSTR(TRIM("MimeType", ' ' || CHAR(9) || CHAR(10) || CHAR(11) || CHAR(12) || CHAR(13)), 1, 6)) = 'image/'
                      AND LENGTH(TRIM("MimeType", ' ' || CHAR(9) || CHAR(10) || CHAR(11) || CHAR(12) || CHAR(13))) > 6
                      AND LENGTH(TRIM("MimeType", ' ' || CHAR(9) || CHAR(10) || CHAR(11) || CHAR(12) || CHAR(13)))
                          - LENGTH(REPLACE(TRIM("MimeType", ' ' || CHAR(9) || CHAR(10) || CHAR(11) || CHAR(12) || CHAR(13)), '/', '')) = 1
                      AND INSTR(TRIM("MimeType", ' ' || CHAR(9) || CHAR(10) || CHAR(11) || CHAR(12) || CHAR(13)), ' ') = 0
                      AND INSTR(TRIM("MimeType", ' ' || CHAR(9) || CHAR(10) || CHAR(11) || CHAR(12) || CHAR(13)), CHAR(9)) = 0
                      AND INSTR(TRIM("MimeType", ' ' || CHAR(9) || CHAR(10) || CHAR(11) || CHAR(12) || CHAR(13)), CHAR(10)) = 0
                      AND INSTR(TRIM("MimeType", ' ' || CHAR(9) || CHAR(10) || CHAR(11) || CHAR(12) || CHAR(13)), CHAR(11)) = 0
                      AND INSTR(TRIM("MimeType", ' ' || CHAR(9) || CHAR(10) || CHAR(11) || CHAR(12) || CHAR(13)), CHAR(12)) = 0
                      AND INSTR(TRIM("MimeType", ' ' || CHAR(9) || CHAR(10) || CHAR(11) || CHAR(12) || CHAR(13)), CHAR(13)) = 0
                  );
                """
            );
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // The metadata move is lossy by design (the note now lives in Description), so Down
            // only reverses the schema change.
            migrationBuilder.DropColumn(name: "PerceptualHashProvenance", table: "FilteredImages");
        }
    }
}
