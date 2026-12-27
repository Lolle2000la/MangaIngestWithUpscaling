using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace MangaIngestWithUpscaling.Data.Postgres.Migrations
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
                        .Column<int>(type: "integer", nullable: false)
                        .Annotation(
                            "Npgsql:ValueGenerationStrategy",
                            NpgsqlValueGenerationStrategy.IdentityByDefaultColumn
                        ),
                    MangaId = table.Column<int>(type: "integer", nullable: true),
                    ChapterId = table.Column<int>(type: "integer", nullable: true),
                    LibraryId = table.Column<int>(type: "integer", nullable: false),
                    DeleteOriginalFiles = table.Column<bool>(type: "boolean", nullable: false),
                    DeleteUpscaledFiles = table.Column<bool>(type: "boolean", nullable: false),
                    RelativePathsJson = table.Column<string>(type: "text", nullable: true),
                    CreatedAt = table.Column<DateTime>(
                        type: "timestamp with time zone",
                        nullable: false
                    ),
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
