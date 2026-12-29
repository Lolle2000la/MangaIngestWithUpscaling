using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MangaIngestWithUpscaling.Data.Sqlite.Migrations
{
    /// <inheritdoc />
    public partial class AddChapterPageErrors : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "ErrorKind",
                table: "ChapterPages",
                type: "INTEGER",
                nullable: true
            );

            migrationBuilder.AddColumn<string>(
                name: "ErrorMessage",
                table: "ChapterPages",
                type: "TEXT",
                maxLength: 512,
                nullable: true
            );

            migrationBuilder.CreateIndex(
                name: "IX_ChapterPages_ErrorKind",
                table: "ChapterPages",
                column: "ErrorKind",
                filter: "\"ErrorKind\" IS NOT NULL"
            );
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(name: "IX_ChapterPages_ErrorKind", table: "ChapterPages");

            migrationBuilder.DropColumn(name: "ErrorKind", table: "ChapterPages");

            migrationBuilder.DropColumn(name: "ErrorMessage", table: "ChapterPages");
        }
    }
}
