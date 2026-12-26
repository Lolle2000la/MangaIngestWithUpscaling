using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MangaIngestWithUpscaling.Data.Postgres.Migrations
{
    /// <inheritdoc />
    public partial class AddGrayscaleRoutingRecheck : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ChapterGrayscaleRoutingRechecks",
                columns: table => new
                {
                    ChapterId = table.Column<int>(type: "integer", nullable: false),
                    CheckKey = table.Column<string>(
                        type: "character varying(128)",
                        maxLength: 128,
                        nullable: false
                    ),
                    Message = table.Column<string>(
                        type: "character varying(500)",
                        maxLength: 500,
                        nullable: true
                    ),
                    Outcome = table.Column<int>(type: "integer", nullable: false),
                    CheckedAt = table.Column<DateTime>(
                        type: "timestamp with time zone",
                        nullable: false
                    ),
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ChapterGrayscaleRoutingRechecks", x => x.ChapterId);
                    table.ForeignKey(
                        name: "FK_ChapterGrayscaleRoutingRechecks_Chapters_ChapterId",
                        column: x => x.ChapterId,
                        principalTable: "Chapters",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade
                    );
                }
            );

            migrationBuilder.CreateIndex(
                name: "IX_ChapterGrayscaleRoutingRechecks_CheckKey",
                table: "ChapterGrayscaleRoutingRechecks",
                column: "CheckKey"
            );
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(name: "ChapterGrayscaleRoutingRechecks");
        }
    }
}
