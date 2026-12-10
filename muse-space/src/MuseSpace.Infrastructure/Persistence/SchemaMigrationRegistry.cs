namespace MuseSpace.Infrastructure.Persistence;

public static class SchemaMigrationRegistry
{
    public const string EnsureTableSql = """
        CREATE TABLE IF NOT EXISTS schema_migrations (
            "Version" varchar(100) PRIMARY KEY,
            "AppliedAt" timestamptz NOT NULL DEFAULT now()
        );
        """;
}
