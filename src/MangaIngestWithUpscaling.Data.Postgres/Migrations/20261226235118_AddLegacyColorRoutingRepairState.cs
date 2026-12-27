using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MangaIngestWithUpscaling.Data.Postgres.Migrations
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
                    ChapterId = table.Column<int>(type: "integer", nullable: false),
                    PageIndex = table.Column<int>(type: "integer", nullable: false),
                    SourceEntryName = table.Column<string>(type: "text", nullable: true),
                    OutputEntryName = table.Column<string>(type: "text", nullable: true),
                    Outcome = table.Column<int>(type: "integer", nullable: false),
                    SourceIsGrayscale = table.Column<bool>(type: "boolean", nullable: true),
                    SourceGrayscaleScore = table.Column<double>(
                        type: "double precision",
                        nullable: true
                    ),
                    OutputIsGrayscale = table.Column<bool>(type: "boolean", nullable: true),
                    OutputGrayscaleScore = table.Column<double>(
                        type: "double precision",
                        nullable: true
                    ),
                    ScaleFactor = table.Column<int>(type: "integer", nullable: true),
                    MaxDimension = table.Column<int>(type: "integer", nullable: true),
                    EnableSmartDownscale = table.Column<bool>(type: "boolean", nullable: true),
                    SmartDownscaleThreshold = table.Column<double>(
                        type: "double precision",
                        nullable: true
                    ),
                    SmartDownscaleFactor = table.Column<double>(
                        type: "double precision",
                        nullable: true
                    ),
                    EffectiveSmartDownscaleFactor = table.Column<double>(
                        type: "double precision",
                        nullable: true
                    ),
                    CompressionFormat = table.Column<int>(type: "integer", nullable: true),
                    Quality = table.Column<int>(type: "integer", nullable: true),
                    QualityProvenance = table.Column<int>(type: "integer", nullable: false),
                    UpdatedAtUtc = table.Column<DateTime>(
                        type: "timestamp with time zone",
                        nullable: true
                    ),
                    FailureMessage = table.Column<string>(
                        type: "character varying(1000)",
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
                    ChapterId = table.Column<int>(type: "integer", nullable: false),
                    AlgorithmVersion = table.Column<int>(type: "integer", nullable: false),
                    ArchiveFingerprint = table.Column<string>(
                        type: "character varying(128)",
                        maxLength: 128,
                        nullable: true
                    ),
                    Status = table.Column<int>(type: "integer", nullable: false),
                    ClaimToken = table.Column<string>(
                        type: "character varying(64)",
                        maxLength: 64,
                        nullable: true
                    ),
                    ClaimExpiresUtc = table.Column<DateTime>(
                        type: "timestamp with time zone",
                        nullable: true
                    ),
                    LastAttemptUtc = table.Column<DateTime>(
                        type: "timestamp with time zone",
                        nullable: true
                    ),
                    CompletedAtUtc = table.Column<DateTime>(
                        type: "timestamp with time zone",
                        nullable: true
                    ),
                    FailureCount = table.Column<int>(type: "integer", nullable: false),
                    LastFailureMessage = table.Column<string>(
                        type: "character varying(1000)",
                        maxLength: 1000,
                        nullable: true
                    ),
                    ResultSummary = table.Column<string>(
                        type: "character varying(1000)",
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
