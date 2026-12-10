using System;
using Microsoft.EntityFrameworkCore.Migrations;
using MuseSpace.Infrastructure.Persistence;

#nullable disable

namespace MuseSpace.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddChapterDraftTrace : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(ChapterDraftTraceSchema.LockSql);
            migrationBuilder.Sql(SchemaMigrationRegistry.EnsureTableSql);
            migrationBuilder.Sql(ChapterDraftTraceSchema.UpSql);
            migrationBuilder.Sql(ChapterDraftTraceSchema.RecordVersionSql);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(ChapterDraftTraceSchema.LockSql);
            migrationBuilder.DropTable(
                name: "chapter_draft_traces");
            migrationBuilder.DropColumn(name: "TraceWarning", table: "background_tasks");
            migrationBuilder.Sql(SchemaMigrationRegistry.EnsureTableSql);
            migrationBuilder.Sql(ChapterDraftTraceSchema.RemoveVersionSql);
        }
    }
}
