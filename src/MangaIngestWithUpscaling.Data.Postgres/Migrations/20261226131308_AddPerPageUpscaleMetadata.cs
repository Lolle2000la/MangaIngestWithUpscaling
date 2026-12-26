using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace MangaIngestWithUpscaling.Data.Postgres.Migrations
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
                    ChapterId = table.Column<int>(type: "integer", nullable: false),
                    ArchiveLength = table.Column<long>(type: "bigint", nullable: true),
                    ArchiveLastWriteUtc = table.Column<DateTime>(
                        type: "timestamp with time zone",
                        nullable: true
                    ),
                    Status = table.Column<int>(type: "integer", nullable: false),
                    LastAttemptUtc = table.Column<DateTime>(
                        type: "timestamp with time zone",
                        nullable: true
                    ),
                    FailureCount = table.Column<int>(type: "integer", nullable: false),
                    LastFailureMessage = table.Column<string>(type: "text", nullable: true),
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
                        .Column<int>(type: "integer", nullable: false)
                        .Annotation(
                            "Npgsql:ValueGenerationStrategy",
                            NpgsqlValueGenerationStrategy.IdentityByDefaultColumn
                        ),
                    FileName = table.Column<string>(
                        type: "character varying(255)",
                        maxLength: 255,
                        nullable: false
                    ),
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
                    ChapterId = table.Column<int>(type: "integer", nullable: false),
                    PageIndex = table.Column<int>(type: "integer", nullable: false),
                    Model = table.Column<int>(type: "integer", nullable: true),
                    ModelFileId = table.Column<int>(type: "integer", nullable: true),
                    UpscalerVersion = table.Column<string>(type: "text", nullable: true),
                    ExecutionSide = table.Column<int>(type: "integer", nullable: true),
                    UpscaledAtUtc = table.Column<DateTime>(
                        type: "timestamp with time zone",
                        nullable: true
                    ),
                    OriginalWidth = table.Column<int>(type: "integer", nullable: true),
                    OriginalHeight = table.Column<int>(type: "integer", nullable: true),
                    PreprocessedWidth = table.Column<int>(type: "integer", nullable: true),
                    PreprocessedHeight = table.Column<int>(type: "integer", nullable: true),
                    UpscaledWidth = table.Column<int>(type: "integer", nullable: true),
                    UpscaledHeight = table.Column<int>(type: "integer", nullable: true),
                    ScaleFactor = table.Column<int>(type: "integer", nullable: true),
                    MaxDimension = table.Column<int>(type: "integer", nullable: true),
                    MaxDimensionSelected = table.Column<bool>(type: "boolean", nullable: true),
                    MaxDimensionApplied = table.Column<bool>(type: "boolean", nullable: true),
                    SmartDownscaleFactor = table.Column<double>(
                        type: "double precision",
                        nullable: true
                    ),
                    IsGrayscale = table.Column<bool>(type: "boolean", nullable: true),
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
