using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using MuseSpace.Infrastructure.Persistence;
namespace MuseSpace.Infrastructure.Migrations;
[DbContext(typeof(MuseSpaceDbContext))]
[Migration("20261225134000_AddPreparedRoleMaterials")]
public sealed class AddPreparedRoleMaterials : Migration {
 protected override void Up(MigrationBuilder m)=>m.Sql("""
 CREATE TABLE ms_prepared_role_targets(
   chapter_id uuid PRIMARY KEY,
   owner_id uuid NOT NULL,project_id uuid NOT NULL,outline_id uuid NOT NULL,
   initial_version text NOT NULL,approval_ref text NOT NULL UNIQUE CHECK(approval_ref ~ '^[0-9a-f]{64}$'),
   created_at timestamptz NOT NULL DEFAULT clock_timestamp());
 CREATE INDEX ms_prepared_role_targets_project ON ms_prepared_role_targets(project_id);
 CREATE TABLE ms_prepared_role_grants(
   id uuid PRIMARY KEY,chapter_id uuid NOT NULL REFERENCES ms_prepared_role_targets(chapter_id) ON DELETE CASCADE,
   owner_id uuid NOT NULL,project_id uuid NOT NULL,outline_id uuid NOT NULL,chapter_version text NOT NULL,
   approval_ref text NOT NULL UNIQUE CHECK(approval_ref ~ '^[0-9a-f]{64}$'),
   manifest_sha text NOT NULL CHECK(manifest_sha ~ '^[0-9a-f]{64}$'),
   grant_sha text NOT NULL CHECK(grant_sha ~ '^[0-9a-f]{64}$'),
   pins jsonb NOT NULL CHECK(jsonb_typeof(pins)='array' AND jsonb_array_length(pins)=4),
   created_at timestamptz NOT NULL DEFAULT clock_timestamp());
 """);
 protected override void Down(MigrationBuilder m)=>m.Sql("DROP TABLE ms_prepared_role_grants; DROP TABLE ms_prepared_role_targets;");
}
