namespace MuseSpace.Infrastructure.Persistence;

public static class ChapterMemoryTextProvenanceSchema
{
    public const string Version = "chapter_memory_text_provenance_v1";

    public const string UpSql = """
        ALTER TABLE chapter_events ADD COLUMN IF NOT EXISTS "SourceTextHash" varchar(64);
        ALTER TABLE canon_facts ADD COLUMN IF NOT EXISTS "SourceTextHash" varchar(64);
        """;
}
