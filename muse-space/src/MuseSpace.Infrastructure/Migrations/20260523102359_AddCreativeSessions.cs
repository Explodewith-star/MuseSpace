using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MuseSpace.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddCreativeSessions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "creative_sessions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    StoryProjectId = table.Column<Guid>(type: "uuid", nullable: false),
                    StoryOutlineId = table.Column<Guid>(type: "uuid", nullable: true),
                    Status = table.Column<int>(type: "integer", nullable: false),
                    Type = table.Column<int>(type: "integer", nullable: false),
                    SystemPrompt = table.Column<string>(type: "text", nullable: false),
                    ResultSuggestionId = table.Column<Guid>(type: "uuid", nullable: true),
                    UserId = table.Column<Guid>(type: "uuid", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_creative_sessions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_creative_sessions_agent_suggestions_ResultSuggestionId",
                        column: x => x.ResultSuggestionId,
                        principalTable: "agent_suggestions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_creative_sessions_story_outlines_StoryOutlineId",
                        column: x => x.StoryOutlineId,
                        principalTable: "story_outlines",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_creative_sessions_story_projects_StoryProjectId",
                        column: x => x.StoryProjectId,
                        principalTable: "story_projects",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "creative_session_messages",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    SessionId = table.Column<Guid>(type: "uuid", nullable: false),
                    Role = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    Content = table.Column<string>(type: "text", nullable: false),
                    Purpose = table.Column<int>(type: "integer", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_creative_session_messages", x => x.Id);
                    table.ForeignKey(
                        name: "FK_creative_session_messages_creative_sessions_SessionId",
                        column: x => x.SessionId,
                        principalTable: "creative_sessions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_creative_session_messages_SessionId",
                table: "creative_session_messages",
                column: "SessionId");

            migrationBuilder.CreateIndex(
                name: "IX_creative_sessions_ResultSuggestionId",
                table: "creative_sessions",
                column: "ResultSuggestionId");

            migrationBuilder.CreateIndex(
                name: "IX_creative_sessions_StoryOutlineId",
                table: "creative_sessions",
                column: "StoryOutlineId");

            migrationBuilder.CreateIndex(
                name: "IX_creative_sessions_StoryProjectId",
                table: "creative_sessions",
                column: "StoryProjectId");

            migrationBuilder.CreateIndex(
                name: "IX_creative_sessions_StoryProjectId_Status",
                table: "creative_sessions",
                columns: new[] { "StoryProjectId", "Status" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "creative_session_messages");

            migrationBuilder.DropTable(
                name: "creative_sessions");
        }
    }
}
