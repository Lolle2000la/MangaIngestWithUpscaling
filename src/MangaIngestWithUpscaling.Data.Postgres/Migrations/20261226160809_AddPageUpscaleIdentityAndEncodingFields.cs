using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MangaIngestWithUpscaling.Data.Postgres.Migrations
{
    /// <inheritdoc />
    public partial class AddPageUpscaleIdentityAndEncodingFields : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "CompressionFormat",
                table: "ChapterPageUpscales",
                type: "integer",
                nullable: true
            );

            migrationBuilder.AddColumn<string>(
                name: "OutputEntryName",
                table: "ChapterPageUpscales",
                type: "text",
                nullable: true
            );

            migrationBuilder.AddColumn<int>(
                name: "Quality",
                table: "ChapterPageUpscales",
                type: "integer",
                nullable: true
            );

            migrationBuilder.AddColumn<string>(
                name: "SourceEntryName",
                table: "ChapterPageUpscales",
                type: "text",
                nullable: true
            );
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(name: "CompressionFormat", table: "ChapterPageUpscales");

            migrationBuilder.DropColumn(name: "OutputEntryName", table: "ChapterPageUpscales");

            migrationBuilder.DropColumn(name: "Quality", table: "ChapterPageUpscales");

            migrationBuilder.DropColumn(name: "SourceEntryName", table: "ChapterPageUpscales");
        }
    }
}
