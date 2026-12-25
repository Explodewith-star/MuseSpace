using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using MuseSpace.Infrastructure.Persistence;
namespace MuseSpace.Infrastructure.Migrations;

[DbContext(typeof(MuseSpaceDbContext))]
[Migration("20261225120000_AddOrdinaryManualManuscripts")]
public sealed class AddOrdinaryManualManuscripts : Migration
{
    protected override void Up(MigrationBuilder m) => m.Sql("""
        CREATE TABLE ms_manual_versions (
          id uuid PRIMARY KEY, owner_id uuid NOT NULL, project_id uuid NOT NULL, outline_id uuid NOT NULL,
          chapter_id uuid NOT NULL REFERENCES chapters("Id") ON DELETE CASCADE,
          content text NOT NULL CHECK(octet_length(content) BETWEEN 1 AND 65536),
          content_sha text NOT NULL CHECK(content_sha ~ '^[0-9a-f]{64}$'),
          origin text NOT NULL CHECK(origin='manual'), parent_choice_id uuid, parent_generation bigint,
          created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
          CHECK ((parent_choice_id IS NULL)=(parent_generation IS NULL)),
          CHECK(parent_generation IS NULL OR parent_generation>0),
          UNIQUE(chapter_id,id));
        CREATE TABLE ms_manual_choices (
          id uuid PRIMARY KEY, chapter_id uuid NOT NULL REFERENCES chapters("Id") ON DELETE CASCADE,
          version_id uuid NOT NULL, generation bigint NOT NULL CHECK(generation>0),
          expected_choice_id uuid, expected_generation bigint NOT NULL CHECK(expected_generation>=0),
          request_id uuid NOT NULL, chosen_at timestamptz NOT NULL DEFAULT clock_timestamp(),
          CHECK(generation=expected_generation+1),
          CHECK((expected_choice_id IS NULL)=(expected_generation=0)),
          FOREIGN KEY(chapter_id,version_id) REFERENCES ms_manual_versions(chapter_id,id) ON DELETE CASCADE,
          UNIQUE(chapter_id,generation), UNIQUE(chapter_id,request_id), UNIQUE(chapter_id,id,generation),
          UNIQUE(id,generation));
        ALTER TABLE ms_manual_versions ADD FOREIGN KEY(parent_choice_id,parent_generation)
          REFERENCES ms_manual_choices(id,generation) ON DELETE RESTRICT DEFERRABLE INITIALLY DEFERRED;
        ALTER TABLE ms_manual_choices ADD FOREIGN KEY(chapter_id,expected_choice_id,expected_generation)
          REFERENCES ms_manual_choices(chapter_id,id,generation) ON DELETE RESTRICT DEFERRABLE INITIALLY DEFERRED;
        CREATE TABLE ms_manual_current (
          chapter_id uuid PRIMARY KEY REFERENCES chapters("Id") ON DELETE CASCADE,
          choice_id uuid NOT NULL, generation bigint NOT NULL,
          FOREIGN KEY(chapter_id,choice_id,generation) REFERENCES ms_manual_choices(chapter_id,id,generation) ON DELETE CASCADE);
        CREATE TABLE ms_manual_invalidations (
          version_id uuid PRIMARY KEY REFERENCES ms_manual_versions(id) ON DELETE CASCADE,
          caused_by_choice_id uuid NOT NULL REFERENCES ms_manual_choices(id) ON DELETE RESTRICT DEFERRABLE INITIALLY DEFERRED,
          invalidated_at timestamptz NOT NULL DEFAULT clock_timestamp());
        CREATE INDEX ms_manual_versions_scope ON ms_manual_versions(project_id,outline_id,chapter_id);
        CREATE INDEX ms_manual_versions_parent ON ms_manual_versions(parent_choice_id);
        """);
    protected override void Down(MigrationBuilder m) => m.Sql("""
        DROP TABLE ms_manual_invalidations; DROP TABLE ms_manual_current;
        ALTER TABLE ms_manual_versions DROP CONSTRAINT ms_manual_versions_parent_choice_id_parent_generation_fkey;
        DROP TABLE ms_manual_choices; DROP TABLE ms_manual_versions;
        """);
}
