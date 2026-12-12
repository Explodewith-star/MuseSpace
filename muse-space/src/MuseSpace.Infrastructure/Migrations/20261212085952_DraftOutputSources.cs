using MuseSpace.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MuseSpace.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class DraftOutputSources : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(DraftOutputSchema.LockSql);
            migrationBuilder.Sql(SchemaMigrationRegistry.EnsureTableSql);
            migrationBuilder.Sql(DraftOutputSchema.UpSql);
            migrationBuilder.Sql("""INSERT INTO schema_migrations ("Version") VALUES ('draft_output_sources_v1') ON CONFLICT DO NOTHING;""");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(DraftOutputSchema.LockSql);
            migrationBuilder.Sql("""DELETE FROM schema_migrations WHERE "Version" = 'draft_output_sources_v1';""");
            migrationBuilder.DropIndex(
                name: "IX_chapter_events_draft_source",
                table: "chapter_events");

            migrationBuilder.DropIndex(
                name: "IX_agent_suggestions_draft_source",
                table: "agent_suggestions");

            migrationBuilder.DropColumn(
                name: "AuthorManaged",
                table: "chapter_events");

            migrationBuilder.DropColumn(
                name: "SourceDraftTaskId",
                table: "chapter_events");

            migrationBuilder.DropColumn(
                name: "SourceChapterId",
                table: "agent_suggestions");

            migrationBuilder.DropColumn(
                name: "SourceDraftTaskId",
                table: "agent_suggestions");

            migrationBuilder.DropColumn(
                name: "SourceTextHash",
                table: "agent_suggestions");
        }
    }
}
