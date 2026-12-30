namespace MuseSpace.Infrastructure.Persistence;

/// <summary>正式生产前迭代 schema（规则锁表/人物状态机/伏笔生命周期），幂等。</summary>
public static class ProductionReadinessSchema
{
    public const string Version = "production_readiness_v1";
    public const string LockSql = "SELECT pg_advisory_xact_lock(hashtext('musespace.production_readiness_v1'))";
    public const string UpSql = """
        ALTER TABLE world_rules ADD COLUMN IF NOT EXISTS "RuleKind" text;
        ALTER TABLE world_rules ADD COLUMN IF NOT EXISTS "Boundary" text;
        ALTER TABLE world_rules ADD COLUMN IF NOT EXISTS "Exceptions" text;
        ALTER TABLE world_rules ADD COLUMN IF NOT EXISTS "IsLocked" boolean NOT NULL DEFAULT false;
        ALTER TABLE world_rules ADD COLUMN IF NOT EXISTS "ForbiddenPhrases" text;
        ALTER TABLE characters ADD COLUMN IF NOT EXISTS "Relationships" text;
        ALTER TABLE characters ADD COLUMN IF NOT EXISTS "InjuryState" text;
        ALTER TABLE characters ADD COLUMN IF NOT EXISTS "BodyTemperature" text;
        ALTER TABLE characters ADD COLUMN IF NOT EXISTS "Stance" text;
        ALTER TABLE characters ADD COLUMN IF NOT EXISTS "ArcStage" text;
        ALTER TABLE characters ADD COLUMN IF NOT EXISTS "LastAppearanceChapter" integer;
        ALTER TABLE plot_threads ADD COLUMN IF NOT EXISTS "PlantedChapterNumber" integer;
        ALTER TABLE plot_threads ADD COLUMN IF NOT EXISTS "PayoffEvidence" text;
        """;
}
