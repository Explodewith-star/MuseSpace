namespace MuseSpace.Infrastructure.Persistence;

/// <summary>
/// 章节身份策略列（2026-12-24 EF 迁移 AddChapterIdentityPolicy）。
/// 项目不自动跑 EF Migration，线上旧库缺这两列会导致 chapters/outlines 查询 500
/// 并级联角色/关系图/Canon/创作页为空，故运行时幂等补列。
/// </summary>
public static class ChapterIdentityPolicySchema
{
    public const string Version = "chapter_identity_policy_v1";
    public const string LockSql = "SELECT pg_advisory_xact_lock(hashtext('musespace.chapter_identity_policy_v1'))";
    public const string UpSql = """
        ALTER TABLE chapters ADD COLUMN IF NOT EXISTS "IdentityPolicyJson" text;
        ALTER TABLE chapters ADD COLUMN IF NOT EXISTS "IdentityPolicyStale" boolean NOT NULL DEFAULT false;
        """;
}
