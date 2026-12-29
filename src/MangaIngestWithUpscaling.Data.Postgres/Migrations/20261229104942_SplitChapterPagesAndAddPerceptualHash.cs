using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace MangaIngestWithUpscaling.Data.Postgres.Migrations
{
    /// <inheritdoc />
    public partial class SplitChapterPagesAndAddPerceptualHash : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ChapterPages",
                columns: table => new
                {
                    Id = table
                        .Column<int>(type: "integer", nullable: false)
                        .Annotation(
                            "Npgsql:ValueGenerationStrategy",
                            NpgsqlValueGenerationStrategy.IdentityByDefaultColumn
                        ),
                    ChapterId = table.Column<int>(type: "integer", nullable: false),
                    PageIndex = table.Column<int>(type: "integer", nullable: false),
                    EntryName = table.Column<string>(type: "text", nullable: true),
                    PerceptualHash = table.Column<decimal>(type: "numeric(20,0)", nullable: true),
                    ContentHash = table.Column<string>(type: "text", nullable: true),
                    Width = table.Column<int>(type: "integer", nullable: true),
                    Height = table.Column<int>(type: "integer", nullable: true),
                    FileSizeBytes = table.Column<long>(type: "bigint", nullable: true),
                    Format = table.Column<string>(type: "text", nullable: true),
                    IsGrayscale = table.Column<bool>(type: "boolean", nullable: true),
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ChapterPages", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ChapterPages_Chapters_ChapterId",
                        column: x => x.ChapterId,
                        principalTable: "Chapters",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade
                    );
                }
            );

            migrationBuilder.CreateIndex(
                name: "IX_ChapterPages_ChapterId_PageIndex",
                table: "ChapterPages",
                columns: new[] { "ChapterId", "PageIndex" },
                unique: true
            );

            migrationBuilder.CreateIndex(
                name: "IX_ChapterPages_PerceptualHash",
                table: "ChapterPages",
                column: "PerceptualHash"
            );

            // Backfill ChapterPages from existing ChapterPageUpscales before dropping columns.
            migrationBuilder.Sql(
                """
                INSERT INTO "ChapterPages" ("ChapterId", "PageIndex", "EntryName", "Width", "Height", "IsGrayscale")
                SELECT "ChapterId", "PageIndex", "SourceEntryName", "OriginalWidth", "OriginalHeight", "IsGrayscale"
                FROM "ChapterPageUpscales"
                ORDER BY "ChapterId", "PageIndex";
                """
            );

            migrationBuilder.AddColumn<int>(
                name: "ChapterPageId",
                table: "ChapterPageUpscales",
                type: "integer",
                nullable: true
            );

            migrationBuilder.Sql(
                """
                UPDATE "ChapterPageUpscales" AS u
                SET "ChapterPageId" = cp."Id"
                FROM "ChapterPages" AS cp
                WHERE cp."ChapterId" = u."ChapterId"
                  AND cp."PageIndex" = u."PageIndex";
                """
            );

            migrationBuilder.AlterColumn<int>(
                name: "ChapterPageId",
                table: "ChapterPageUpscales",
                type: "integer",
                nullable: false,
                defaultValue: 0,
                oldClrType: typeof(int),
                oldType: "integer",
                oldNullable: true
            );

            migrationBuilder.DropForeignKey(
                name: "FK_ChapterPageUpscales_Chapters_ChapterId",
                table: "ChapterPageUpscales"
            );

            migrationBuilder.DropPrimaryKey(
                name: "PK_ChapterPageUpscales",
                table: "ChapterPageUpscales"
            );

            migrationBuilder.DropColumn(name: "ChapterId", table: "ChapterPageUpscales");

            migrationBuilder.DropColumn(name: "PageIndex", table: "ChapterPageUpscales");

            migrationBuilder.DropColumn(name: "IsGrayscale", table: "ChapterPageUpscales");

            migrationBuilder.DropColumn(name: "OriginalHeight", table: "ChapterPageUpscales");

            migrationBuilder.DropColumn(name: "OriginalWidth", table: "ChapterPageUpscales");

            migrationBuilder.DropColumn(name: "SourceEntryName", table: "ChapterPageUpscales");

            migrationBuilder.AddPrimaryKey(
                name: "PK_ChapterPageUpscales",
                table: "ChapterPageUpscales",
                column: "ChapterPageId"
            );

            migrationBuilder.AddForeignKey(
                name: "FK_ChapterPageUpscales_ChapterPages_ChapterPageId",
                table: "ChapterPageUpscales",
                column: "ChapterPageId",
                principalTable: "ChapterPages",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade
            );
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_ChapterPageUpscales_ChapterPages_ChapterPageId",
                table: "ChapterPageUpscales"
            );

            migrationBuilder.DropTable(name: "ChapterPages");

            migrationBuilder.DropPrimaryKey(
                name: "PK_ChapterPageUpscales",
                table: "ChapterPageUpscales"
            );

            migrationBuilder.RenameColumn(
                name: "ChapterPageId",
                table: "ChapterPageUpscales",
                newName: "PageIndex"
            );

            migrationBuilder.AddColumn<int>(
                name: "ChapterId",
                table: "ChapterPageUpscales",
                type: "integer",
                nullable: false,
                defaultValue: 0
            );

            migrationBuilder.AddColumn<bool>(
                name: "IsGrayscale",
                table: "ChapterPageUpscales",
                type: "boolean",
                nullable: true
            );

            migrationBuilder.AddColumn<int>(
                name: "OriginalHeight",
                table: "ChapterPageUpscales",
                type: "integer",
                nullable: true
            );

            migrationBuilder.AddColumn<int>(
                name: "OriginalWidth",
                table: "ChapterPageUpscales",
                type: "integer",
                nullable: true
            );

            migrationBuilder.AddColumn<string>(
                name: "SourceEntryName",
                table: "ChapterPageUpscales",
                type: "text",
                nullable: true
            );

            migrationBuilder.AddPrimaryKey(
                name: "PK_ChapterPageUpscales",
                table: "ChapterPageUpscales",
                columns: new[] { "ChapterId", "PageIndex" }
            );

            migrationBuilder.AddForeignKey(
                name: "FK_ChapterPageUpscales_Chapters_ChapterId",
                table: "ChapterPageUpscales",
                column: "ChapterId",
                principalTable: "Chapters",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade
            );
        }
    }
}
