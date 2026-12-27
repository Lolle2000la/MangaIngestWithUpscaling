using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MangaIngestWithUpscaling.Data.Sqlite.Migrations
{
    /// <inheritdoc />
    public partial class AddDeletionMarkers : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "DeletionMarkers",
                columns: table => new
                {
                    Id = table
                        .Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    MangaId = table.Column<int>(type: "INTEGER", nullable: true),
                    ChapterId = table.Column<int>(type: "INTEGER", nullable: true),
                    LibraryId = table.Column<int>(type: "INTEGER", nullable: false),
                    DeleteOriginalFiles = table.Column<bool>(type: "INTEGER", nullable: false),
                    DeleteUpscaledFiles = table.Column<bool>(type: "INTEGER", nullable: false),
                    RelativePathsJson = table.Column<string>(type: "TEXT", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DeletionMarkers", x => x.Id);
                }
            );

            migrationBuilder.CreateIndex(
                name: "IX_DeletionMarkers_ChapterId",
                table: "DeletionMarkers",
                column: "ChapterId"
            );

            migrationBuilder.CreateIndex(
                name: "IX_DeletionMarkers_LibraryId",
                table: "DeletionMarkers",
                column: "LibraryId"
            );

            migrationBuilder.CreateIndex(
                name: "IX_DeletionMarkers_MangaId",
                table: "DeletionMarkers",
                column: "MangaId"
            );
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(name: "DeletionMarkers");
        }
    }
}
