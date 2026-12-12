namespace MuseSpace.Infrastructure.Persistence;

public static class DraftOutputSchema
{
    public const string Version = "draft_output_sources_v1";
    public const string LockSql = "SELECT pg_advisory_xact_lock(hashtext('musespace.draft_output_sources_v1'));";
    public const string UpSql = """
        ALTER TABLE chapter_events ADD COLUMN IF NOT EXISTS "SourceDraftTaskId" uuid,
            ADD COLUMN IF NOT EXISTS "AuthorManaged" boolean;
        ALTER TABLE agent_suggestions ADD COLUMN IF NOT EXISTS "SourceChapterId" uuid,
            ADD COLUMN IF NOT EXISTS "SourceDraftTaskId" uuid,
            ADD COLUMN IF NOT EXISTS "SourceTextHash" varchar(64);
        CREATE INDEX IF NOT EXISTS "IX_chapter_events_draft_source"
            ON chapter_events ("StoryProjectId", "ChapterId", "SourceDraftTaskId");
        CREATE INDEX IF NOT EXISTS "IX_agent_suggestions_draft_source"
            ON agent_suggestions ("StoryProjectId", "SourceChapterId", "SourceDraftTaskId");
        """;
}
