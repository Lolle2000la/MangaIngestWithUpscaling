using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MangaIngestWithUpscaling.Data.Postgres.Migrations
{
    /// <inheritdoc />
    public partial class AddSplitDetectionFailureDetails : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Column-only change, deliberately without a backfill: a ChapterSplitProcessingStates row that
            // already says Failed has no record of which detector version it failed against, nor of the file
            // it read, and guessing either would permanently suppress re-detection of a chapter that might
            // now succeed. Such a row has no signature, so the sweep ignores its marker, re-runs it once (the
            // integrity sweep reaches it within three hours) and it records both then.
            migrationBuilder.AddColumn<int>(
                name: "FailedDetectorVersion",
                table: "ChapterSplitProcessingStates",
                type: "integer",
                nullable: true
            );

            migrationBuilder.AddColumn<long>(
                name: "FailedFileLastWriteUtcTicks",
                table: "ChapterSplitProcessingStates",
                type: "bigint",
                nullable: true
            );

            migrationBuilder.AddColumn<long>(
                name: "FailedFileLength",
                table: "ChapterSplitProcessingStates",
                type: "bigint",
                nullable: true
            );

            migrationBuilder.AddColumn<string>(
                name: "FailureMessage",
                table: "ChapterSplitProcessingStates",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true
            );
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "FailedDetectorVersion",
                table: "ChapterSplitProcessingStates"
            );

            migrationBuilder.DropColumn(
                name: "FailedFileLastWriteUtcTicks",
                table: "ChapterSplitProcessingStates"
            );

            migrationBuilder.DropColumn(
                name: "FailedFileLength",
                table: "ChapterSplitProcessingStates"
            );

            migrationBuilder.DropColumn(
                name: "FailureMessage",
                table: "ChapterSplitProcessingStates"
            );
        }
    }
}
