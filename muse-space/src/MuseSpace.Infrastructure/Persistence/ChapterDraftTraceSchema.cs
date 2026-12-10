namespace MuseSpace.Infrastructure.Persistence;

public static class ChapterDraftTraceSchema
{
    public const string Version = "chapter_draft_trace_v1";
    public const string LockSql = """
        DO $musespace_lock$
        BEGIN
            PERFORM pg_advisory_xact_lock(hashtext('musespace.chapter_draft_trace_v1'));
        END $musespace_lock$;
        """;

    public const string RecordVersionSql = """
        INSERT INTO schema_migrations ("Version") VALUES ('chapter_draft_trace_v1') ON CONFLICT DO NOTHING;
        """;

    public const string RemoveVersionSql = """
        DELETE FROM schema_migrations WHERE "Version" = 'chapter_draft_trace_v1';
        """;

    public const string UpSql = """
        ALTER TABLE background_tasks ADD COLUMN IF NOT EXISTS "TraceWarning" text;

        CREATE TABLE IF NOT EXISTS chapter_draft_traces (
            "TaskId" uuid NOT NULL,
            "Payload" text NOT NULL,
            CONSTRAINT "PK_chapter_draft_traces" PRIMARY KEY ("TaskId"),
            CONSTRAINT "FK_chapter_draft_traces_background_tasks_TaskId"
                FOREIGN KEY ("TaskId") REFERENCES background_tasks ("Id") ON DELETE CASCADE
        );
        """;
}
