using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MangaIngestWithUpscaling.Data.Sqlite.Migrations
{
    /// <inheritdoc />
    public partial class AddWorkerSettingsAndProfilePipeline : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "EnableSmartDownscale",
                table: "UpscalerProfiles",
                type: "INTEGER",
                nullable: true
            );

            migrationBuilder.AddColumn<double>(
                name: "GrayscaleDetectionThreshold",
                table: "UpscalerProfiles",
                type: "REAL",
                nullable: true
            );

            migrationBuilder.AddColumn<int>(
                name: "MaxDimensionBeforeUpscaling",
                table: "UpscalerProfiles",
                type: "INTEGER",
                nullable: true
            );

            migrationBuilder.AddColumn<double>(
                name: "SmartDownscaleFactor",
                table: "UpscalerProfiles",
                type: "REAL",
                nullable: true
            );

            migrationBuilder.AddColumn<double>(
                name: "SmartDownscaleThreshold",
                table: "UpscalerProfiles",
                type: "REAL",
                nullable: true
            );

            migrationBuilder.CreateTable(
                name: "GlobalSchedulerSettings",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false),
                    PauseAllMlWorkers = table.Column<bool>(type: "INTEGER", nullable: false),
                    ManualJobsBypassQuietHours = table.Column<bool>(
                        type: "INTEGER",
                        nullable: false
                    ),
                    ModifiedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_GlobalSchedulerSettings", x => x.Id);
                }
            );

            migrationBuilder.CreateTable(
                name: "WorkerSettings",
                columns: table => new
                {
                    Id = table
                        .Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    WorkerId = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                    DisplayName = table.Column<string>(
                        type: "TEXT",
                        maxLength: 256,
                        nullable: false
                    ),
                    IsEphemeral = table.Column<bool>(type: "INTEGER", nullable: false),
                    IsPaused = table.Column<bool>(type: "INTEGER", nullable: false),
                    ManualJobsBypassQuietHours = table.Column<bool>(
                        type: "INTEGER",
                        nullable: false
                    ),
                    QuietHoursJson = table.Column<string>(type: "TEXT", nullable: true),
                    DisabledCapabilitiesJson = table.Column<string>(type: "TEXT", nullable: true),
                    PageLookahead = table.Column<int>(type: "INTEGER", nullable: true),
                    PageGrouping = table.Column<bool>(type: "INTEGER", nullable: true),
                    TileSize = table.Column<int>(type: "INTEGER", nullable: true),
                    VramUtilizationFraction = table.Column<double>(type: "REAL", nullable: true),
                    UseFp16 = table.Column<bool>(type: "INTEGER", nullable: true),
                    MaxCachedSessions = table.Column<int>(type: "INTEGER", nullable: true),
                    AvifEncoder = table.Column<string>(type: "TEXT", nullable: true),
                    AvifGpuChroma = table.Column<string>(type: "TEXT", nullable: true),
                    LastSeenUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    ModifiedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WorkerSettings", x => x.Id);
                }
            );

            migrationBuilder.CreateIndex(
                name: "IX_WorkerSettings_IsEphemeral",
                table: "WorkerSettings",
                column: "IsEphemeral"
            );

            migrationBuilder.CreateIndex(
                name: "IX_WorkerSettings_WorkerId",
                table: "WorkerSettings",
                column: "WorkerId",
                unique: true
            );
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(name: "GlobalSchedulerSettings");

            migrationBuilder.DropTable(name: "WorkerSettings");

            migrationBuilder.DropColumn(name: "EnableSmartDownscale", table: "UpscalerProfiles");

            migrationBuilder.DropColumn(
                name: "GrayscaleDetectionThreshold",
                table: "UpscalerProfiles"
            );

            migrationBuilder.DropColumn(
                name: "MaxDimensionBeforeUpscaling",
                table: "UpscalerProfiles"
            );

            migrationBuilder.DropColumn(name: "SmartDownscaleFactor", table: "UpscalerProfiles");

            migrationBuilder.DropColumn(name: "SmartDownscaleThreshold", table: "UpscalerProfiles");
        }
    }
}
