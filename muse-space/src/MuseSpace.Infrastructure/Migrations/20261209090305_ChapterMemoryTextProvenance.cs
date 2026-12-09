using Microsoft.EntityFrameworkCore.Migrations;

using MuseSpace.Infrastructure.Persistence;

#nullable disable

namespace MuseSpace.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class ChapterMemoryTextProvenance : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(ChapterMemoryTextProvenanceSchema.UpSql);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "SourceTextHash",
                table: "chapter_events");

            migrationBuilder.DropColumn(
                name: "SourceTextHash",
                table: "canon_facts");
        }
    }
}
