using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace MangaIngestWithUpscaling.Data.Postgres.Migrations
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
                type: "boolean",
                nullable: true
            );

            migrationBuilder.AddColumn<double>(
                name: "GrayscaleDetectionThreshold",
                table: "UpscalerProfiles",
                type: "double precision",
                nullable: true
            );

            migrationBuilder.AddColumn<int>(
                name: "MaxDimensionBeforeUpscaling",
                table: "UpscalerProfiles",
                type: "integer",
                nullable: true
            );

            migrationBuilder.AddColumn<double>(
                name: "SmartDownscaleFactor",
                table: "UpscalerProfiles",
                type: "double precision",
                nullable: true
            );

            migrationBuilder.AddColumn<double>(
                name: "SmartDownscaleThreshold",
                table: "UpscalerProfiles",
                type: "double precision",
                nullable: true
            );

            migrationBuilder.CreateTable(
                name: "GlobalSchedulerSettings",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false),
                    PauseAllMlWorkers = table.Column<bool>(type: "boolean", nullable: false),
                    ManualJobsBypassQuietHours = table.Column<bool>(
                        type: "boolean",
                        nullable: false
                    ),
                    ModifiedAt = table.Column<DateTime>(
                        type: "timestamp with time zone",
                        nullable: false
                    ),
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
                        .Column<int>(type: "integer", nullable: false)
                        .Annotation(
                            "Npgsql:ValueGenerationStrategy",
                            NpgsqlValueGenerationStrategy.IdentityByDefaultColumn
                        ),
                    WorkerId = table.Column<string>(
                        type: "character varying(256)",
                        maxLength: 256,
                        nullable: false
                    ),
                    DisplayName = table.Column<string>(
                        type: "character varying(256)",
                        maxLength: 256,
                        nullable: false
                    ),
                    IsEphemeral = table.Column<bool>(type: "boolean", nullable: false),
                    IsPaused = table.Column<bool>(type: "boolean", nullable: false),
                    ManualJobsBypassQuietHours = table.Column<bool>(
                        type: "boolean",
                        nullable: false
                    ),
                    QuietHoursJson = table.Column<string>(type: "text", nullable: true),
                    DisabledCapabilitiesJson = table.Column<string>(type: "text", nullable: true),
                    PageLookahead = table.Column<int>(type: "integer", nullable: true),
                    PageGrouping = table.Column<bool>(type: "boolean", nullable: true),
                    TileSize = table.Column<int>(type: "integer", nullable: true),
                    VramUtilizationFraction = table.Column<double>(
                        type: "double precision",
                        nullable: true
                    ),
                    UseFp16 = table.Column<bool>(type: "boolean", nullable: true),
                    MaxCachedSessions = table.Column<int>(type: "integer", nullable: true),
                    AvifEncoder = table.Column<string>(type: "text", nullable: true),
                    AvifGpuChroma = table.Column<string>(type: "text", nullable: true),
                    LastSeenUtc = table.Column<DateTime>(
                        type: "timestamp with time zone",
                        nullable: true
                    ),
                    CreatedAt = table.Column<DateTime>(
                        type: "timestamp with time zone",
                        nullable: false
                    ),
                    ModifiedAt = table.Column<DateTime>(
                        type: "timestamp with time zone",
                        nullable: false
                    ),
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
