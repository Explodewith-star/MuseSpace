using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MuseSpace.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddBatchDraftRunHeartbeatAndItems : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "CurrentStage",
                table: "chapter_batch_draft_runs",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ExecutionJobId",
                table: "chapter_batch_draft_runs",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "LastHeartbeatAt",
                table: "chapter_batch_draft_runs",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "LastProgressAt",
                table: "chapter_batch_draft_runs",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "LeaseExpiresAt",
                table: "chapter_batch_draft_runs",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "LeaseOwner",
                table: "chapter_batch_draft_runs",
                type: "character varying(300)",
                maxLength: 300,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "RecoveryCount",
                table: "chapter_batch_draft_runs",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<uint>(
                name: "xmin",
                table: "chapter_batch_draft_runs",
                type: "xid",
                rowVersion: true,
                nullable: false,
                defaultValue: 0u);

            migrationBuilder.CreateTable(
                name: "chapter_batch_draft_run_items",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    RunId = table.Column<Guid>(type: "uuid", nullable: false),
                    ChapterId = table.Column<Guid>(type: "uuid", nullable: false),
                    ChapterNumber = table.Column<int>(type: "integer", nullable: false),
                    Status = table.Column<int>(type: "integer", nullable: false),
                    StartedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    FinishedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ErrorMessage = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_chapter_batch_draft_run_items", x => x.Id);
                    table.ForeignKey(
                        name: "FK_chapter_batch_draft_run_items_chapter_batch_draft_runs_RunId",
                        column: x => x.RunId,
                        principalTable: "chapter_batch_draft_runs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_chapter_batch_draft_run_items_RunId",
                table: "chapter_batch_draft_run_items",
                column: "RunId");

            migrationBuilder.CreateIndex(
                name: "IX_chapter_batch_draft_run_items_RunId_Status",
                table: "chapter_batch_draft_run_items",
                columns: new[] { "RunId", "Status" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "chapter_batch_draft_run_items");

            migrationBuilder.DropColumn(
                name: "CurrentStage",
                table: "chapter_batch_draft_runs");

            migrationBuilder.DropColumn(
                name: "ExecutionJobId",
                table: "chapter_batch_draft_runs");

            migrationBuilder.DropColumn(
                name: "LastHeartbeatAt",
                table: "chapter_batch_draft_runs");

            migrationBuilder.DropColumn(
                name: "LastProgressAt",
                table: "chapter_batch_draft_runs");

            migrationBuilder.DropColumn(
                name: "LeaseExpiresAt",
                table: "chapter_batch_draft_runs");

            migrationBuilder.DropColumn(
                name: "LeaseOwner",
                table: "chapter_batch_draft_runs");

            migrationBuilder.DropColumn(
                name: "RecoveryCount",
                table: "chapter_batch_draft_runs");

            migrationBuilder.DropColumn(
                name: "xmin",
                table: "chapter_batch_draft_runs");
        }
    }
}
