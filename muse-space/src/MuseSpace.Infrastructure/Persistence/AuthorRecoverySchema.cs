namespace MuseSpace.Infrastructure.Persistence;

/// <summary>作者放弃失败任务标记 + 定稿版本归档表。</summary>
public static class AuthorRecoverySchema
{
    public const string Version = "author_recovery_v2";
    public const string LockSql = "SELECT pg_advisory_xact_lock(hashtext('musespace.author_recovery_v2'))";
    public const string UpSql = """
        ALTER TABLE background_tasks ADD COLUMN IF NOT EXISTS "AbandonedByAuthor" boolean NOT NULL DEFAULT false;
        ALTER TABLE world_rules ADD COLUMN IF NOT EXISTS "WriterVisible" boolean NOT NULL DEFAULT false;
        ALTER TABLE characters ADD COLUMN IF NOT EXISTS "WriterVisible" boolean NOT NULL DEFAULT false;
        ALTER TABLE canon_facts ADD COLUMN IF NOT EXISTS "WriterVisible" boolean NOT NULL DEFAULT false;
        ALTER TABLE story_outlines ADD COLUMN IF NOT EXISTS "WriterVisible" boolean NOT NULL DEFAULT false;
        ALTER TABLE characters ADD COLUMN IF NOT EXISTS "IdentityType" text;
        ALTER TABLE characters ADD COLUMN IF NOT EXISTS "LifeStatus" text;
        ALTER TABLE characters ADD COLUMN IF NOT EXISTS "CurrentLocation" text;
        ALTER TABLE characters ADD COLUMN IF NOT EXISTS "IdentityLocked" boolean NOT NULL DEFAULT false;
        ALTER TABLE chapters ADD COLUMN IF NOT EXISTS "TargetWordCountMin" integer;
        ALTER TABLE chapters ADD COLUMN IF NOT EXISTS "TargetWordCountMax" integer;
        CREATE TABLE IF NOT EXISTS chapter_final_versions (
            "Id" uuid PRIMARY KEY,
            "StoryProjectId" uuid NOT NULL,
            "ChapterId" uuid NOT NULL,
            "FinalText" text NOT NULL,
            "ArchivedAt" timestamp with time zone NOT NULL DEFAULT now()
        );
        CREATE INDEX IF NOT EXISTS "IX_chapter_final_versions_Project_Chapter"
            ON chapter_final_versions ("StoryProjectId", "ChapterId", "ArchivedAt");
        """;
}
