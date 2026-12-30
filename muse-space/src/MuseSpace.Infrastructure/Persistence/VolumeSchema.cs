namespace MuseSpace.Infrastructure.Persistence;

/// <summary>大纲卷信息保留（卷序/标题/theme 落库），幂等 ALTER，旧数据为空兼容。</summary>
public static class VolumeSchema
{
    public const string Version = "outline_volumes_v1";
    public const string LockSql = "SELECT pg_advisory_xact_lock(hashtext('musespace.outline_volumes_v1'))";
    public const string UpSql = "ALTER TABLE story_outlines ADD COLUMN IF NOT EXISTS \"VolumesJson\" text;";
}
