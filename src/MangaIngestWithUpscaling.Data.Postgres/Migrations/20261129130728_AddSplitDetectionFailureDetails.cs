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
            // No backfill: an existing Failed row records neither a detector version nor a file signature,
            // and guessing either would suppress a chapter that might now succeed. It re-runs once and
            // records both then.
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
