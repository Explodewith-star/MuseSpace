namespace MuseSpace.Infrastructure.Persistence;

/// <summary>统一任务重试/恢复四操作 schema：状态机/幂等键/乐观锁/审计 trace，幂等 ALTER。</summary>
public static class TaskRecoverySchema
{
    public const string Version = "task_recovery_v1";
    public const string LockSql = "SELECT pg_advisory_xact_lock(hashtext('musespace.task_recovery_v1'))";
    public const string UpSql = """
        ALTER TABLE background_tasks ADD COLUMN IF NOT EXISTS "RecoveryState" text;
        ALTER TABLE background_tasks ADD COLUMN IF NOT EXISTS "IdempotencyKey" text;
        ALTER TABLE background_tasks ADD COLUMN IF NOT EXISTS "AttemptNumber" integer NOT NULL DEFAULT 1;
        ALTER TABLE background_tasks ADD COLUMN IF NOT EXISTS "RecoveryRowVersion" integer NOT NULL DEFAULT 0;
        ALTER TABLE background_tasks ADD COLUMN IF NOT EXISTS "RecoveryTraceJson" text;
        CREATE UNIQUE INDEX IF NOT EXISTS "IX_background_tasks_IdempotencyKey"
            ON background_tasks ("IdempotencyKey") WHERE "IdempotencyKey" IS NOT NULL;
        """;
}
