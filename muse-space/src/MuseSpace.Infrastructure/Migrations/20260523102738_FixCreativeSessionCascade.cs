using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MuseSpace.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class FixCreativeSessionCascade : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_creative_sessions_story_outlines_StoryOutlineId",
                table: "creative_sessions");

            migrationBuilder.AddForeignKey(
                name: "FK_creative_sessions_story_outlines_StoryOutlineId",
                table: "creative_sessions",
                column: "StoryOutlineId",
                principalTable: "story_outlines",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_creative_sessions_story_outlines_StoryOutlineId",
                table: "creative_sessions");

            migrationBuilder.AddForeignKey(
                name: "FK_creative_sessions_story_outlines_StoryOutlineId",
                table: "creative_sessions",
                column: "StoryOutlineId",
                principalTable: "story_outlines",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);
        }
    }
}
