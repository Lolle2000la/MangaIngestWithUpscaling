using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MangaIngestWithUpscaling.Data.Sqlite.Migrations
{
    /// <inheritdoc />
    public partial class AddPerPageUpscaleMetadata : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ChapterUpscaleSyncStates",
                columns: table => new
                {
                    ChapterId = table.Column<int>(type: "INTEGER", nullable: false),
                    ArchiveLength = table.Column<long>(type: "INTEGER", nullable: true),
                    ArchiveLastWriteUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    Status = table.Column<int>(type: "INTEGER", nullable: false),
                    LastAttemptUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    FailureCount = table.Column<int>(type: "INTEGER", nullable: false),
                    LastFailureMessage = table.Column<string>(type: "TEXT", nullable: true),
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ChapterUpscaleSyncStates", x => x.ChapterId);
                    table.ForeignKey(
                        name: "FK_ChapterUpscaleSyncStates_Chapters_ChapterId",
                        column: x => x.ChapterId,
                        principalTable: "Chapters",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade
                    );
                }
            );

            migrationBuilder.CreateTable(
                name: "UpscaleModelFiles",
                columns: table => new
                {
                    Id = table
                        .Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    FileName = table.Column<string>(type: "TEXT", maxLength: 255, nullable: false),
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_UpscaleModelFiles", x => x.Id);
                }
            );

            migrationBuilder.CreateTable(
                name: "ChapterPageUpscales",
                columns: table => new
                {
                    ChapterId = table.Column<int>(type: "INTEGER", nullable: false),
                    PageIndex = table.Column<int>(type: "INTEGER", nullable: false),
                    Model = table.Column<int>(type: "INTEGER", nullable: true),
                    ModelFileId = table.Column<int>(type: "INTEGER", nullable: true),
                    UpscalerVersion = table.Column<string>(type: "TEXT", nullable: true),
                    ExecutionSide = table.Column<int>(type: "INTEGER", nullable: true),
                    UpscaledAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    OriginalWidth = table.Column<int>(type: "INTEGER", nullable: true),
                    OriginalHeight = table.Column<int>(type: "INTEGER", nullable: true),
                    PreprocessedWidth = table.Column<int>(type: "INTEGER", nullable: true),
                    PreprocessedHeight = table.Column<int>(type: "INTEGER", nullable: true),
                    UpscaledWidth = table.Column<int>(type: "INTEGER", nullable: true),
                    UpscaledHeight = table.Column<int>(type: "INTEGER", nullable: true),
                    ScaleFactor = table.Column<int>(type: "INTEGER", nullable: true),
                    MaxDimension = table.Column<int>(type: "INTEGER", nullable: true),
                    MaxDimensionSelected = table.Column<bool>(type: "INTEGER", nullable: true),
                    MaxDimensionApplied = table.Column<bool>(type: "INTEGER", nullable: true),
                    SmartDownscaleFactor = table.Column<double>(type: "REAL", nullable: true),
                    IsGrayscale = table.Column<bool>(type: "INTEGER", nullable: true),
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ChapterPageUpscales", x => new
                    {
                        x.ChapterId,
                        x.PageIndex,
                    });
                    table.ForeignKey(
                        name: "FK_ChapterPageUpscales_Chapters_ChapterId",
                        column: x => x.ChapterId,
                        principalTable: "Chapters",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade
                    );
                    table.ForeignKey(
                        name: "FK_ChapterPageUpscales_UpscaleModelFiles_ModelFileId",
                        column: x => x.ModelFileId,
                        principalTable: "UpscaleModelFiles",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict
                    );
                }
            );

            migrationBuilder.CreateIndex(
                name: "IX_ChapterPageUpscales_ModelFileId",
                table: "ChapterPageUpscales",
                column: "ModelFileId"
            );

            migrationBuilder.CreateIndex(
                name: "IX_UpscaleModelFiles_FileName",
                table: "UpscaleModelFiles",
                column: "FileName",
                unique: true
            );
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(name: "ChapterPageUpscales");

            migrationBuilder.DropTable(name: "ChapterUpscaleSyncStates");

            migrationBuilder.DropTable(name: "UpscaleModelFiles");
        }
    }
}
