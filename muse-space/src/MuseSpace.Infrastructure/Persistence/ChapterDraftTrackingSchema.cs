namespace MuseSpace.Infrastructure.Persistence;

public static class ChapterDraftTrackingSchema
{
    public const string Version = "chapter_draft_tracking_v1";

    public const string UpSql = """
        ALTER TABLE chapters ADD COLUMN IF NOT EXISTS "LastDraftTaskId" uuid;

        ALTER TABLE background_tasks
            ADD COLUMN IF NOT EXISTS "ChapterId" uuid,
            ADD COLUMN IF NOT EXISTS "RequestId" uuid,
            ADD COLUMN IF NOT EXISTS "ChapterVersion" bigint,
            ADD COLUMN IF NOT EXISTS "HangfireJobId" text,
            ADD COLUMN IF NOT EXISTS "StartedAt" timestamp with time zone,
            ADD COLUMN IF NOT EXISTS "FinishedAt" timestamp with time zone,
            ADD COLUMN IF NOT EXISTS "Stage" text,
            ADD COLUMN IF NOT EXISTS "FailureCode" text,
            ADD COLUMN IF NOT EXISTS "CandidateText" text,
            ADD COLUMN IF NOT EXISTS "ValidationDetails" text,
            ADD COLUMN IF NOT EXISTS "Provider" text,
            ADD COLUMN IF NOT EXISTS "Model" text,
            ADD COLUMN IF NOT EXISTS "PostProcessingWarning" text,
            ADD COLUMN IF NOT EXISTS "PostProcessingPending" boolean NOT NULL DEFAULT false;

        DO $$
        BEGIN
            IF NOT EXISTS (
                SELECT 1 FROM pg_constraint
                WHERE conname = 'FK_background_tasks_chapters_ChapterId'
                    AND conrelid = 'background_tasks'::regclass
            ) THEN
                ALTER TABLE background_tasks ADD CONSTRAINT "FK_background_tasks_chapters_ChapterId"
                    FOREIGN KEY ("ChapterId") REFERENCES chapters ("Id") ON DELETE CASCADE;
            END IF;
        END $$;

        CREATE INDEX IF NOT EXISTS "IX_background_tasks_ChapterId_CreatedAt"
            ON background_tasks ("ChapterId", "CreatedAt");
        CREATE UNIQUE INDEX IF NOT EXISTS "IX_background_tasks_ChapterId"
            ON background_tasks ("ChapterId") WHERE "ChapterId" IS NOT NULL AND "Status" IN (0, 1);
        CREATE UNIQUE INDEX IF NOT EXISTS "IX_background_tasks_ChapterId_RequestId"
            ON background_tasks ("ChapterId", "RequestId") WHERE "RequestId" IS NOT NULL;
        """;
}
