using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using MuseSpace.Infrastructure.Persistence;
namespace MuseSpace.Infrastructure.Migrations;
[DbContext(typeof(MuseSpaceDbContext))]
[Migration("20261225131500_AddOrdinaryRoleMaterials")]
public sealed class AddOrdinaryRoleMaterials : Migration
{
    protected override void Up(MigrationBuilder m)=>m.Sql("""
        CREATE TABLE ms_role_sources(
          id uuid PRIMARY KEY,owner_id uuid NOT NULL,project_id uuid NOT NULL,outline_id uuid NOT NULL,
          chapter_id uuid NOT NULL REFERENCES chapters("Id") ON DELETE CASCADE,version integer NOT NULL CHECK(version=1),
          purpose text NOT NULL CHECK(purpose IN ('chapter_outline','style_rule')),repository_commit text NOT NULL CHECK(repository_commit ~ '^[0-9a-f]{40}$'),
          repository_path text NOT NULL CHECK(length(repository_path) BETWEEN 1 AND 512),line_number integer NOT NULL CHECK(line_number>0),
          content text NOT NULL,byte_length integer NOT NULL CHECK(byte_length BETWEEN 1 AND 65536 AND octet_length(content)=byte_length),
          sha text NOT NULL CHECK(sha ~ '^[0-9a-f]{64}$'),created_at timestamptz NOT NULL DEFAULT clock_timestamp());
        CREATE TABLE ms_role_deactivations(source_id uuid PRIMARY KEY REFERENCES ms_role_sources(id) ON DELETE CASCADE,created_at timestamptz NOT NULL DEFAULT clock_timestamp());
        CREATE TABLE ms_role_grants(id uuid PRIMARY KEY,owner_id uuid NOT NULL,project_id uuid NOT NULL,outline_id uuid NOT NULL,
          chapter_id uuid NOT NULL REFERENCES chapters("Id") ON DELETE CASCADE,chapter_version text NOT NULL,
          approval_ref text NOT NULL CHECK(approval_ref ~ '^[0-9a-f]{64}$'),pins jsonb NOT NULL CHECK(jsonb_typeof(pins)='array' AND jsonb_array_length(pins)=4),
          created_at timestamptz NOT NULL DEFAULT clock_timestamp());
        CREATE INDEX ms_role_sources_scope ON ms_role_sources(chapter_id,owner_id);
        CREATE INDEX ms_role_grants_scope ON ms_role_grants(chapter_id,owner_id,created_at);
        """);
    protected override void Down(MigrationBuilder m)=>m.Sql("DROP TABLE ms_role_grants;DROP TABLE ms_role_deactivations;DROP TABLE ms_role_sources;");
}
