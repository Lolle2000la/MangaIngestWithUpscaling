using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MangaIngestWithUpscaling.Data.Sqlite.Migrations
{
    /// <inheritdoc />
    public partial class AddDenseImageDescriptors : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<byte[]>(
                name: "DenseDescriptor",
                table: "FilteredImages",
                type: "BLOB",
                nullable: true
            );

            migrationBuilder.AddColumn<byte[]>(
                name: "CoarseDescriptor",
                table: "ChapterPages",
                type: "BLOB",
                nullable: true
            );
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(name: "DenseDescriptor", table: "FilteredImages");

            migrationBuilder.DropColumn(name: "CoarseDescriptor", table: "ChapterPages");
        }
    }
}
