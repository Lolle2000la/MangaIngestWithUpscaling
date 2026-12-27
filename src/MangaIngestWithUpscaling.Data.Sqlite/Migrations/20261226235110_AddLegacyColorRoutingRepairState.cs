using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MangaIngestWithUpscaling.Data.Sqlite.Migrations
{
    /// <inheritdoc />
    public partial class AddLegacyColorRoutingRepairState : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ChapterLegacyColorRepairPages",
                columns: table => new
                {
                    ChapterId = table.Column<int>(type: "INTEGER", nullable: false),
                    PageIndex = table.Column<int>(type: "INTEGER", nullable: false),
                    SourceEntryName = table.Column<string>(type: "TEXT", nullable: true),
                    OutputEntryName = table.Column<string>(type: "TEXT", nullable: true),
                    Outcome = table.Column<int>(type: "INTEGER", nullable: false),
                    SourceIsGrayscale = table.Column<bool>(type: "INTEGER", nullable: true),
                    SourceGrayscaleScore = table.Column<double>(type: "REAL", nullable: true),
                    OutputIsGrayscale = table.Column<bool>(type: "INTEGER", nullable: true),
                    OutputGrayscaleScore = table.Column<double>(type: "REAL", nullable: true),
                    ScaleFactor = table.Column<int>(type: "INTEGER", nullable: true),
                    MaxDimension = table.Column<int>(type: "INTEGER", nullable: true),
                    EnableSmartDownscale = table.Column<bool>(type: "INTEGER", nullable: true),
                    SmartDownscaleThreshold = table.Column<double>(type: "REAL", nullable: true),
                    SmartDownscaleFactor = table.Column<double>(type: "REAL", nullable: true),
                    EffectiveSmartDownscaleFactor = table.Column<double>(
                        type: "REAL",
                        nullable: true
                    ),
                    CompressionFormat = table.Column<int>(type: "INTEGER", nullable: true),
                    Quality = table.Column<int>(type: "INTEGER", nullable: true),
                    QualityProvenance = table.Column<int>(type: "INTEGER", nullable: false),
                    UpdatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    FailureMessage = table.Column<string>(
                        type: "TEXT",
                        maxLength: 1000,
                        nullable: true
                    ),
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ChapterLegacyColorRepairPages", x => new
                    {
                        x.ChapterId,
                        x.PageIndex,
                    });
                    table.ForeignKey(
                        name: "FK_ChapterLegacyColorRepairPages_Chapters_ChapterId",
                        column: x => x.ChapterId,
                        principalTable: "Chapters",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade
                    );
                }
            );

            migrationBuilder.CreateTable(
                name: "ChapterLegacyColorRepairStates",
                columns: table => new
                {
                    ChapterId = table.Column<int>(type: "INTEGER", nullable: false),
                    AlgorithmVersion = table.Column<int>(type: "INTEGER", nullable: false),
                    ArchiveFingerprint = table.Column<string>(
                        type: "TEXT",
                        maxLength: 128,
                        nullable: true
                    ),
                    Status = table.Column<int>(type: "INTEGER", nullable: false),
                    ClaimToken = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    ClaimExpiresUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    LastAttemptUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    CompletedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    FailureCount = table.Column<int>(type: "INTEGER", nullable: false),
                    LastFailureMessage = table.Column<string>(
                        type: "TEXT",
                        maxLength: 1000,
                        nullable: true
                    ),
                    ResultSummary = table.Column<string>(
                        type: "TEXT",
                        maxLength: 1000,
                        nullable: true
                    ),
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ChapterLegacyColorRepairStates", x => x.ChapterId);
                    table.ForeignKey(
                        name: "FK_ChapterLegacyColorRepairStates_Chapters_ChapterId",
                        column: x => x.ChapterId,
                        principalTable: "Chapters",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade
                    );
                }
            );
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(name: "ChapterLegacyColorRepairPages");

            migrationBuilder.DropTable(name: "ChapterLegacyColorRepairStates");
        }
    }
}
