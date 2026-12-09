using System;
using Microsoft.EntityFrameworkCore.Migrations;
using MuseSpace.Infrastructure.Persistence;

#nullable disable

namespace MuseSpace.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class ChapterDraftTracking : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(ChapterDraftTrackingSchema.UpSql);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_background_tasks_chapters_ChapterId",
                table: "background_tasks");

            migrationBuilder.DropIndex(
                name: "IX_background_tasks_ChapterId",
                table: "background_tasks");

            migrationBuilder.DropIndex(
                name: "IX_background_tasks_ChapterId_CreatedAt",
                table: "background_tasks");

            migrationBuilder.DropIndex(
                name: "IX_background_tasks_ChapterId_RequestId",
                table: "background_tasks");

            migrationBuilder.DropColumn(
                name: "LastDraftTaskId",
                table: "chapters");

            migrationBuilder.DropColumn(
                name: "CandidateText",
                table: "background_tasks");

            migrationBuilder.DropColumn(
                name: "ChapterId",
                table: "background_tasks");

            migrationBuilder.DropColumn(
                name: "ChapterVersion",
                table: "background_tasks");

            migrationBuilder.DropColumn(
                name: "FailureCode",
                table: "background_tasks");

            migrationBuilder.DropColumn(
                name: "FinishedAt",
                table: "background_tasks");

            migrationBuilder.DropColumn(
                name: "HangfireJobId",
                table: "background_tasks");

            migrationBuilder.DropColumn(
                name: "Model",
                table: "background_tasks");

            migrationBuilder.DropColumn(
                name: "PostProcessingPending",
                table: "background_tasks");

            migrationBuilder.DropColumn(
                name: "PostProcessingWarning",
                table: "background_tasks");

            migrationBuilder.DropColumn(
                name: "Provider",
                table: "background_tasks");

            migrationBuilder.DropColumn(
                name: "RequestId",
                table: "background_tasks");

            migrationBuilder.DropColumn(
                name: "Stage",
                table: "background_tasks");

            migrationBuilder.DropColumn(
                name: "StartedAt",
                table: "background_tasks");

            migrationBuilder.DropColumn(
                name: "ValidationDetails",
                table: "background_tasks");
        }
    }
}
