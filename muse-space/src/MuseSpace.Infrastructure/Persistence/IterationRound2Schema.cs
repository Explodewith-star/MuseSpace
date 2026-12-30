namespace MuseSpace.Infrastructure.Persistence;

/// <summary>round2 schema：知识台账/盲读评审/章节版本库 + 事件因果列，幂等。</summary>
public static class IterationRound2Schema
{
    public const string Version = "iteration_round2_v1";
    public const string LockSql = "SELECT pg_advisory_xact_lock(hashtext('musespace.iteration_round2_v1'))";
    public const string UpSql = """
        CREATE TABLE IF NOT EXISTS knowledge_entries (
            "Id" uuid PRIMARY KEY, "StoryProjectId" uuid NOT NULL, "CharacterId" uuid NULL,
            "CharacterName" text NOT NULL DEFAULT '', "FactKey" text NOT NULL DEFAULT '',
            "Fact" text NOT NULL DEFAULT '', "Keywords" text NULL,
            "ValidFromChapter" integer NOT NULL DEFAULT 1, "ValidToChapter" integer NULL,
            "SourceChapterNumber" integer NULL, "Confidence" double precision NOT NULL DEFAULT 1,
            "Status" text NOT NULL DEFAULT 'Pending', "WriterVisible" boolean NOT NULL DEFAULT true,
            "CreatedAt" timestamptz NOT NULL DEFAULT now(), "UpdatedAt" timestamptz NOT NULL DEFAULT now());
        CREATE INDEX IF NOT EXISTS ix_knowledge_project ON knowledge_entries ("StoryProjectId", "FactKey", "ValidFromChapter");
        CREATE TABLE IF NOT EXISTS blind_reviews (
            "Id" uuid PRIMARY KEY, "StoryProjectId" uuid NOT NULL, "ChapterId" uuid NOT NULL,
            "ChapterNumber" integer NOT NULL, "Reviewer" text NOT NULL DEFAULT '',
            "Score" double precision NOT NULL, "DimensionsJson" text NULL, "Issues" text NULL,
            "Threshold" double precision NOT NULL DEFAULT 9,
            "CreatedAt" timestamptz NOT NULL DEFAULT now());
        CREATE INDEX IF NOT EXISTS ix_blind_reviews_project ON blind_reviews ("StoryProjectId", "ChapterNumber", "CreatedAt");
        CREATE TABLE IF NOT EXISTS chapter_text_versions (
            "Id" uuid PRIMARY KEY, "StoryProjectId" uuid NOT NULL, "ChapterId" uuid NOT NULL,
            "Source" text NOT NULL DEFAULT 'Draft', "Label" text NOT NULL DEFAULT '',
            "Text" text NOT NULL DEFAULT '', "TextHash" text NOT NULL DEFAULT '',
            "CreatedAt" timestamptz NOT NULL DEFAULT now());
        CREATE INDEX IF NOT EXISTS ix_chapter_versions ON chapter_text_versions ("StoryProjectId", "ChapterId", "CreatedAt");
        ALTER TABLE chapter_events ADD COLUMN IF NOT EXISTS "CauseEventId" uuid;
        ALTER TABLE chapter_events ADD COLUMN IF NOT EXISTS "CauseText" text;
        ALTER TABLE chapter_events ADD COLUMN IF NOT EXISTS "EffectText" text;
        """;
}
