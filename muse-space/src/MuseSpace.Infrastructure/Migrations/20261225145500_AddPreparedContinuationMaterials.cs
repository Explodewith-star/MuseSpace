using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using MuseSpace.Infrastructure.Persistence;
namespace MuseSpace.Infrastructure.Migrations;
[DbContext(typeof(MuseSpaceDbContext))]
[Migration("20261225145500_AddPreparedContinuationMaterials")]
public sealed class AddPreparedContinuationMaterials:Migration
{
 protected override void Up(MigrationBuilder m)=>m.Sql("""
 CREATE TABLE ms_continuation_targets(
   chapter_id uuid PRIMARY KEY, owner_id uuid NOT NULL, project_id uuid NOT NULL, outline_id uuid NOT NULL,
   chapter_number integer NOT NULL CHECK(chapter_number BETWEEN 2 AND 8), initial_version text NOT NULL,
   approval_ref text NOT NULL UNIQUE CHECK(approval_ref ~ '^[0-9a-f]{64}$'),created_at timestamptz NOT NULL DEFAULT clock_timestamp());
 CREATE TABLE ms_continuation_sources(
   id uuid PRIMARY KEY,chapter_id uuid NOT NULL REFERENCES ms_continuation_targets(chapter_id) ON DELETE CASCADE,
   owner_id uuid NOT NULL,project_id uuid NOT NULL,outline_id uuid NOT NULL,version integer NOT NULL CHECK(version=1),
   purpose text NOT NULL CHECK(purpose IN ('chapter_title','chapter_outline','style_rule')),repository_commit text NOT NULL CHECK(repository_commit ~ '^[0-9a-f]{40}$'),
   repository_path text NOT NULL CHECK(length(repository_path) BETWEEN 1 AND 512),line_number integer NOT NULL CHECK(line_number>0),
   content text NOT NULL,byte_length integer NOT NULL CHECK(byte_length BETWEEN 1 AND 65536 AND octet_length(content)=byte_length),
   sha text NOT NULL CHECK(sha ~ '^[0-9a-f]{64}$'),created_at timestamptz NOT NULL DEFAULT clock_timestamp());
 CREATE TABLE ms_continuation_deactivations(source_id uuid PRIMARY KEY REFERENCES ms_continuation_sources(id) ON DELETE CASCADE,created_at timestamptz NOT NULL DEFAULT clock_timestamp());
 CREATE TABLE ms_continuation_grants(
   id uuid PRIMARY KEY,chapter_id uuid NOT NULL REFERENCES ms_continuation_targets(chapter_id) ON DELETE CASCADE,
   owner_id uuid NOT NULL,project_id uuid NOT NULL,outline_id uuid NOT NULL,chapter_version text NOT NULL,
   approval_ref text NOT NULL UNIQUE CHECK(approval_ref ~ '^[0-9a-f]{64}$'),
   manifest_sha text NOT NULL CHECK(manifest_sha ~ '^[0-9a-f]{64}$'),grant_sha text NOT NULL CHECK(grant_sha ~ '^[0-9a-f]{64}$'),
   pins jsonb NOT NULL CHECK(jsonb_typeof(pins)='array' AND jsonb_array_length(pins) BETWEEN 5 AND 6),
   created_at timestamptz NOT NULL DEFAULT clock_timestamp());
 CREATE INDEX ms_continuation_sources_scope ON ms_continuation_sources(chapter_id,owner_id);
 """);
 protected override void Down(MigrationBuilder m)=>m.Sql("DROP TABLE ms_continuation_grants;DROP TABLE ms_continuation_deactivations;DROP TABLE ms_continuation_sources;DROP TABLE ms_continuation_targets;");
}
