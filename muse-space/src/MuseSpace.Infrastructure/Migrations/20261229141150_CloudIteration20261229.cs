using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MuseSpace.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class CloudIteration20261229 : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // 幂等：云端已由运行时 ALTER（AuthorRecovery/ProductionReadiness/IterationP0/Volume/TaskRecovery schema）建好，
            // 迁移在旧库升级与空库建表两条路径都必须可重复执行，故用 IF NOT EXISTS 原生 SQL。
            migrationBuilder.Sql(@"
        ALTER TABLE world_rules ADD COLUMN IF NOT EXISTS ""Boundary"" text;
        ALTER TABLE world_rules ADD COLUMN IF NOT EXISTS ""Exceptions"" text;
        ALTER TABLE world_rules ADD COLUMN IF NOT EXISTS ""ForbiddenPhrases"" text;
        ALTER TABLE world_rules ADD COLUMN IF NOT EXISTS ""IsLocked"" boolean NOT NULL DEFAULT false;
        ALTER TABLE world_rules ADD COLUMN IF NOT EXISTS ""RuleKind"" text;
        ALTER TABLE world_rules ADD COLUMN IF NOT EXISTS ""WriterVisible"" boolean NOT NULL DEFAULT false;
        ALTER TABLE story_outlines ADD COLUMN IF NOT EXISTS ""VolumesJson"" text;
        ALTER TABLE story_outlines ADD COLUMN IF NOT EXISTS ""WriterVisible"" boolean NOT NULL DEFAULT false;
        ALTER TABLE plot_threads ADD COLUMN IF NOT EXISTS ""PayoffEvidence"" text;
        ALTER TABLE plot_threads ADD COLUMN IF NOT EXISTS ""PlantedChapterNumber"" integer;
        ALTER TABLE characters ADD COLUMN IF NOT EXISTS ""ArcStage"" text;
        ALTER TABLE characters ADD COLUMN IF NOT EXISTS ""BodyTemperature"" text;
        ALTER TABLE characters ADD COLUMN IF NOT EXISTS ""CurrentLocation"" text;
        ALTER TABLE characters ADD COLUMN IF NOT EXISTS ""IdentityLocked"" boolean NOT NULL DEFAULT false;
        ALTER TABLE characters ADD COLUMN IF NOT EXISTS ""IdentityType"" text;
        ALTER TABLE characters ADD COLUMN IF NOT EXISTS ""InjuryState"" text;
        ALTER TABLE characters ADD COLUMN IF NOT EXISTS ""LastAppearanceChapter"" integer;
        ALTER TABLE characters ADD COLUMN IF NOT EXISTS ""LifeStatus"" text;
        ALTER TABLE characters ADD COLUMN IF NOT EXISTS ""Relationships"" text;
        ALTER TABLE characters ADD COLUMN IF NOT EXISTS ""SignatureActions"" text;
        ALTER TABLE characters ADD COLUMN IF NOT EXISTS ""Stance"" text;
        ALTER TABLE characters ADD COLUMN IF NOT EXISTS ""ValuesAnchor"" text;
        ALTER TABLE characters ADD COLUMN IF NOT EXISTS ""WriterVisible"" boolean NOT NULL DEFAULT false;
        ALTER TABLE chapters ADD COLUMN IF NOT EXISTS ""EventMechanism"" text;
        ALTER TABLE chapters ADD COLUMN IF NOT EXISTS ""PlanEventTags"" text;
        ALTER TABLE chapters ADD COLUMN IF NOT EXISTS ""TargetWordCountMax"" integer;
        ALTER TABLE chapters ADD COLUMN IF NOT EXISTS ""TargetWordCountMin"" integer;
        ALTER TABLE canon_facts ADD COLUMN IF NOT EXISTS ""WriterVisible"" boolean NOT NULL DEFAULT false;
        ALTER TABLE background_tasks ADD COLUMN IF NOT EXISTS ""AbandonedByAuthor"" boolean NOT NULL DEFAULT false;
        ALTER TABLE background_tasks ADD COLUMN IF NOT EXISTS ""AttemptNumber"" integer NOT NULL DEFAULT 1;
        ALTER TABLE background_tasks ADD COLUMN IF NOT EXISTS ""IdempotencyKey"" text;
        ALTER TABLE background_tasks ADD COLUMN IF NOT EXISTS ""RecoveryRowVersion"" integer NOT NULL DEFAULT 0;
        ALTER TABLE background_tasks ADD COLUMN IF NOT EXISTS ""RecoveryState"" text;
        ALTER TABLE background_tasks ADD COLUMN IF NOT EXISTS ""RecoveryTraceJson"" text;
        CREATE TABLE IF NOT EXISTS chapter_final_versions (
            ""Id"" uuid PRIMARY KEY, ""StoryProjectId"" uuid NOT NULL, ""ChapterId"" uuid NOT NULL,
            ""FinalText"" text NOT NULL, ""ArchivedAt"" timestamp with time zone NOT NULL DEFAULT now());
        CREATE INDEX IF NOT EXISTS ""IX_chapter_final_versions_Project_Chapter""
            ON chapter_final_versions (""StoryProjectId"", ""ChapterId"", ""ArchivedAt"");
        CREATE UNIQUE INDEX IF NOT EXISTS ""IX_background_tasks_IdempotencyKey""
            ON background_tasks (""IdempotencyKey"") WHERE ""IdempotencyKey"" IS NOT NULL;
            ");

        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "chapter_final_versions");

            migrationBuilder.DropColumn(
                name: "Boundary",
                table: "world_rules");

            migrationBuilder.DropColumn(
                name: "Exceptions",
                table: "world_rules");

            migrationBuilder.DropColumn(
                name: "ForbiddenPhrases",
                table: "world_rules");

            migrationBuilder.DropColumn(
                name: "IsLocked",
                table: "world_rules");

            migrationBuilder.DropColumn(
                name: "RuleKind",
                table: "world_rules");

            migrationBuilder.DropColumn(
                name: "WriterVisible",
                table: "world_rules");

            migrationBuilder.DropColumn(
                name: "VolumesJson",
                table: "story_outlines");

            migrationBuilder.DropColumn(
                name: "WriterVisible",
                table: "story_outlines");

            migrationBuilder.DropColumn(
                name: "PayoffEvidence",
                table: "plot_threads");

            migrationBuilder.DropColumn(
                name: "PlantedChapterNumber",
                table: "plot_threads");

            migrationBuilder.DropColumn(
                name: "ArcStage",
                table: "characters");

            migrationBuilder.DropColumn(
                name: "BodyTemperature",
                table: "characters");

            migrationBuilder.DropColumn(
                name: "CurrentLocation",
                table: "characters");

            migrationBuilder.DropColumn(
                name: "IdentityLocked",
                table: "characters");

            migrationBuilder.DropColumn(
                name: "IdentityType",
                table: "characters");

            migrationBuilder.DropColumn(
                name: "InjuryState",
                table: "characters");

            migrationBuilder.DropColumn(
                name: "LastAppearanceChapter",
                table: "characters");

            migrationBuilder.DropColumn(
                name: "LifeStatus",
                table: "characters");

            migrationBuilder.DropColumn(
                name: "Relationships",
                table: "characters");

            migrationBuilder.DropColumn(
                name: "SignatureActions",
                table: "characters");

            migrationBuilder.DropColumn(
                name: "Stance",
                table: "characters");

            migrationBuilder.DropColumn(
                name: "ValuesAnchor",
                table: "characters");

            migrationBuilder.DropColumn(
                name: "WriterVisible",
                table: "characters");

            migrationBuilder.DropColumn(
                name: "EventMechanism",
                table: "chapters");

            migrationBuilder.DropColumn(
                name: "PlanEventTags",
                table: "chapters");

            migrationBuilder.DropColumn(
                name: "TargetWordCountMax",
                table: "chapters");

            migrationBuilder.DropColumn(
                name: "TargetWordCountMin",
                table: "chapters");

            migrationBuilder.DropColumn(
                name: "WriterVisible",
                table: "canon_facts");

            migrationBuilder.DropColumn(
                name: "AbandonedByAuthor",
                table: "background_tasks");

            migrationBuilder.DropColumn(
                name: "AttemptNumber",
                table: "background_tasks");

            migrationBuilder.DropColumn(
                name: "IdempotencyKey",
                table: "background_tasks");

            migrationBuilder.DropColumn(
                name: "RecoveryRowVersion",
                table: "background_tasks");

            migrationBuilder.DropColumn(
                name: "RecoveryState",
                table: "background_tasks");

            migrationBuilder.DropColumn(
                name: "RecoveryTraceJson",
                table: "background_tasks");
        }
    }
}
