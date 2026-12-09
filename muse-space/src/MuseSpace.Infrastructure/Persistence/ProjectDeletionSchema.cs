namespace MuseSpace.Infrastructure.Persistence;

public static class ProjectDeletionSchema
{
    public const string Version = "project_deletion_v1";

    // The release installs the constraints before the historical orphans are removed.
    // NOT VALID still checks new writes and enables cascade deletes immediately.
    public const string UpSql = """
        ALTER TABLE public.novels ADD COLUMN IF NOT EXISTS "StorageId" uuid;

        CREATE INDEX IF NOT EXISTS "IX_agent_runs_ProjectId" ON public.agent_runs ("ProjectId");
        CREATE INDEX IF NOT EXISTS "IX_background_tasks_StoryProjectId" ON public.background_tasks ("StoryProjectId");

        DO $$
        DECLARE
            relation_name text;
            fk_name text;
            fk_column text;
            parent_name text;
        BEGIN
            FOR relation_name, fk_name, fk_column, parent_name IN VALUES
                ('public.novel_chunks', 'FK_novel_chunks_novels_NovelId', 'NovelId', 'public.novels'),
                ('public.novel_chunks', 'FK_novel_chunks_story_projects_StoryProjectId', 'StoryProjectId', 'public.story_projects'),
                ('memory.chunk_embeddings', 'FK_chunk_embeddings_novel_chunks_ChunkId', 'ChunkId', 'public.novel_chunks'),
                ('memory.chunk_embeddings', 'FK_chunk_embeddings_story_projects_StoryProjectId', 'StoryProjectId', 'public.story_projects'),
                ('public.agent_runs', 'FK_agent_runs_story_projects_ProjectId', 'ProjectId', 'public.story_projects'),
                ('public.background_tasks', 'FK_background_tasks_story_projects_StoryProjectId', 'StoryProjectId', 'public.story_projects')
            LOOP
                IF NOT EXISTS (
                    SELECT 1 FROM pg_constraint WHERE conrelid = relation_name::regclass AND conname = fk_name
                ) THEN
                    EXECUTE format(
                        'ALTER TABLE %s ADD CONSTRAINT %I FOREIGN KEY (%I) REFERENCES %s ("Id") ON DELETE CASCADE NOT VALID',
                        relation_name, fk_name, fk_column, parent_name);
                END IF;
            END LOOP;
        END $$;

        CREATE TABLE IF NOT EXISTS public.novel_file_cleanup (
            "NovelId" uuid PRIMARY KEY,
            "ProjectId" uuid NOT NULL,
            "FileKey" text NOT NULL,
            "StorageId" uuid,
            "CreatedAt" timestamptz NOT NULL DEFAULT now(),
            "NextAttemptAt" timestamptz NOT NULL DEFAULT now()
        );

        CREATE INDEX IF NOT EXISTS "IX_novel_file_cleanup_NextAttemptAt"
            ON public.novel_file_cleanup ("NextAttemptAt");

        CREATE OR REPLACE FUNCTION public.enqueue_novel_file_cleanup()
        RETURNS trigger LANGUAGE plpgsql AS $$
        BEGIN
            INSERT INTO public.novel_file_cleanup ("NovelId", "ProjectId", "FileKey", "StorageId")
            VALUES (OLD."Id", OLD."StoryProjectId", OLD."FileKey", OLD."StorageId")
            ON CONFLICT ("NovelId") DO NOTHING;
            RETURN OLD;
        END $$;

        DROP TRIGGER IF EXISTS enqueue_novel_file_cleanup ON public.novels;
        CREATE TRIGGER enqueue_novel_file_cleanup
            AFTER DELETE ON public.novels FOR EACH ROW
            WHEN (OLD."FileKey" IS NOT NULL AND OLD."FileKey" <> '')
            EXECUTE FUNCTION public.enqueue_novel_file_cleanup();
        """;

    public const string DownSql = """
        DROP TRIGGER IF EXISTS enqueue_novel_file_cleanup ON public.novels;
        DROP FUNCTION IF EXISTS public.enqueue_novel_file_cleanup();
        DROP TABLE IF EXISTS public.novel_file_cleanup;
        ALTER TABLE public.novels DROP COLUMN IF EXISTS "StorageId";
        ALTER TABLE public.novel_chunks DROP CONSTRAINT IF EXISTS "FK_novel_chunks_novels_NovelId";
        ALTER TABLE public.novel_chunks DROP CONSTRAINT IF EXISTS "FK_novel_chunks_story_projects_StoryProjectId";
        ALTER TABLE memory.chunk_embeddings DROP CONSTRAINT IF EXISTS "FK_chunk_embeddings_novel_chunks_ChunkId";
        ALTER TABLE memory.chunk_embeddings DROP CONSTRAINT IF EXISTS "FK_chunk_embeddings_story_projects_StoryProjectId";
        ALTER TABLE public.agent_runs DROP CONSTRAINT IF EXISTS "FK_agent_runs_story_projects_ProjectId";
        ALTER TABLE public.background_tasks DROP CONSTRAINT IF EXISTS "FK_background_tasks_story_projects_StoryProjectId";
        DROP INDEX IF EXISTS public."IX_agent_runs_ProjectId";
        DROP INDEX IF EXISTS public."IX_background_tasks_StoryProjectId";
        """;
}
