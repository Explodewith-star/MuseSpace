namespace MuseSpace.Infrastructure.Persistence;

/// <summary>迭代清单 P0 schema（标志动作/价值观锚点/章纲事件标签/事件机制），幂等。</summary>
public static class IterationP0Schema
{
    public const string Version = "iteration_p0_v1";
    public const string LockSql = "SELECT pg_advisory_xact_lock(hashtext('musespace.iteration_p0_v1'))";
    public const string UpSql = """
        ALTER TABLE characters ADD COLUMN IF NOT EXISTS "SignatureActions" text;
        ALTER TABLE characters ADD COLUMN IF NOT EXISTS "ValuesAnchor" text;
        ALTER TABLE chapters ADD COLUMN IF NOT EXISTS "PlanEventTags" text;
        ALTER TABLE chapters ADD COLUMN IF NOT EXISTS "EventMechanism" text;
        """;
}
