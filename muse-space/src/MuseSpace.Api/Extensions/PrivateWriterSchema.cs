using System.Data;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using MuseSpace.Infrastructure.Llm;
using MuseSpace.Infrastructure.Persistence;
using Npgsql;

namespace MuseSpace.Api.Extensions;

public static class PrivateWriterSchema
{
    private static readonly string[] Legacy =
    [
        "2026_04_30_split_legacy_consistency_categories", "2026_05_15_character_outline_scope_v2",
        "2026_04_30_plot_threads_and_feature_flags", "2026_04_30_agent_runs_started_at_index",
        "2026_04_30_agent_runs_full_input_output", "2026_04_30_plot_threads_expected_resolve_by",
        "2026_04_30_chapter_batch_draft_runs", ChapterDraftTrackingSchema.Version,
        ChapterMemoryTextProvenanceSchema.Version, ChapterDraftTraceSchema.Version,
        DraftOutputSchema.Version, ProjectDeletionSchema.Version,
    ];

    // Canonical schema only. It reads neither manuscript/task data nor role secrets.
    // Expected hash must come from independent verified bootstrap for this exact build, not the service's current database.
    internal const string CatalogSql = """
        WITH ns AS (SELECT oid,nspname FROM pg_namespace WHERE nspname IN ('public','hangfire','memory')),
        rel AS (SELECT c.*,ns.nspname FROM pg_class c JOIN ns ON c.relnamespace=ns.oid
            WHERE c.relkind IN ('r','p','S','v','m','i','I')),
        records AS (
          SELECT jsonb_build_array('pg-major', current_setting('server_version_num')::int / 10000)::text AS item
          UNION ALL SELECT jsonb_build_array('namespace',nspname)::text FROM ns
          UNION ALL SELECT jsonb_build_array('relation',nspname,relname,relkind,relpersistence,relrowsecurity,relforcerowsecurity,
              relreplident)::text FROM rel
          UNION ALL SELECT jsonb_build_array('column',r.nspname,r.relname,a.attnum,a.attname,
              format_type(a.atttypid,a.atttypmod),a.attnotnull,a.attidentity,a.attgenerated,
              pg_get_expr(ad.adbin,ad.adrelid,false))::text FROM rel r JOIN pg_attribute a ON a.attrelid=r.oid
              LEFT JOIN pg_attrdef ad ON ad.adrelid=a.attrelid AND ad.adnum=a.attnum
              WHERE a.attnum>0 AND NOT a.attisdropped AND r.relkind IN ('r','p','v','m')
          UNION ALL SELECT jsonb_build_array('constraint',r.nspname,r.relname,x.conname,
              x.contype,x.convalidated,pg_get_constraintdef(x.oid,false))::text
              FROM rel r JOIN pg_constraint x ON x.conrelid=r.oid
          UNION ALL SELECT jsonb_build_array('index',r.nspname,r.relname,i.indisvalid,i.indisready,i.indislive,
              pg_get_indexdef(i.indexrelid,0,false))::text FROM rel r JOIN pg_index i ON i.indrelid=r.oid
          UNION ALL SELECT jsonb_build_array('sequence',r.nspname,r.relname,s.seqstart,s.seqincrement,s.seqmin,s.seqmax,
              s.seqcache,s.seqcycle)::text FROM rel r JOIN pg_sequence s ON s.seqrelid=r.oid
          UNION ALL SELECT jsonb_build_array('trigger',r.nspname,r.relname,t.tgname,t.tgenabled,
              pg_get_triggerdef(t.oid,false))::text FROM rel r JOIN pg_trigger t ON t.tgrelid=r.oid WHERE NOT t.tgisinternal
          UNION ALL SELECT jsonb_build_array('policy',r.nspname,r.relname,p.polname,p.polpermissive,p.polcmd,
              pg_get_expr(p.polqual,p.polrelid,false),pg_get_expr(p.polwithcheck,p.polrelid,false))::text
              FROM rel r JOIN pg_policy p ON p.polrelid=r.oid
          UNION ALL SELECT jsonb_build_array('extension',n.nspname,e.extname,e.extversion)::text
              FROM pg_extension e JOIN ns n ON n.oid=e.extnamespace
        )
        SELECT encode(sha256(convert_to(string_agg(item,E'\n' ORDER BY item COLLATE "C"),'UTF8')),'hex') FROM records
        """;

    public static async Task VerifyAsync(IConfiguration configuration, string runtimeEnvironment, CancellationToken ct = default)
    {
        if (!LocalDotPhases.Enabled) return;
        if (!string.Equals(runtimeEnvironment, "DotCloudPrivate", StringComparison.Ordinal)
            || configuration.GetValue<bool>("DotCloud:AdoptionOnly"))
            throw new InvalidOperationException("Invalid private writer host mode.");
        var expectedRole = configuration["DotCloud:WriterDatabaseRole"];
        var expectedDb = configuration["DotCloud:WriterDatabaseName"];
        var expectedDigest = configuration["DotCloud:InstalledSchemaSha256"];
        if (string.IsNullOrWhiteSpace(expectedRole) || string.IsNullOrWhiteSpace(expectedDb)
            || expectedDigest is null || !Regex.IsMatch(expectedDigest, "\\A[a-f0-9]{64}\\z"))
            throw new InvalidOperationException("Missing independently witnessed private writer database pins.");

        var dsn = configuration.GetConnectionString("DefaultConnection") ??
            throw new InvalidOperationException("Missing private database connection.");
        var builder = new NpgsqlConnectionStringBuilder(dsn);
        if (builder.Host != "127.0.0.1" || builder.Database != expectedDb || builder.Username != expectedRole)
            throw new InvalidOperationException("Private writer database scope did not match.");
        using var time = CancellationTokenSource.CreateLinkedTokenSource(ct);
        time.CancelAfter(TimeSpan.FromSeconds(25));
        var token = time.Token;
        try
        {
            await using var db = new MuseSpaceDbContext(new DbContextOptionsBuilder<MuseSpaceDbContext>()
                .UseNpgsql(dsn, o => o.UseVector()).Options);
            var ef = db.Database.GetMigrations().OrderBy(x => x, StringComparer.Ordinal).ToArray();
            await using var conn = new NpgsqlConnection(dsn);
            await conn.OpenAsync(token);
            await using var tx = await conn.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
            async Task<object?> Scalar(string sql)
            {
                await using var c = new NpgsqlCommand(sql, conn, tx);
                return await c.ExecuteScalarAsync(token);
            }
            await Scalar("SET TRANSACTION READ ONLY");
            var appScope = await Scalar("""
              SELECT current_setting('transaction_read_only')='on' AND current_user=session_user
              AND inet_server_addr()=inet '127.0.0.1'
              AND EXISTS (SELECT 1 FROM pg_roles r WHERE r.rolname=current_user AND NOT
                (rolsuper OR rolcreatedb OR rolcreaterole OR rolreplication OR rolbypassrls)
                AND NOT EXISTS (SELECT 1 FROM pg_auth_members m WHERE m.member=r.oid))
              AND EXISTS (SELECT 1 FROM pg_database d WHERE d.datname=current_database()
                AND NOT pg_has_role(current_user,d.datdba,'MEMBER'))
              AND NOT has_database_privilege(current_database(),'CREATE')
              AND NOT EXISTS (SELECT 1 FROM pg_namespace n WHERE n.nspname IN ('public','hangfire','memory')
                AND (has_schema_privilege(n.oid,'CREATE') OR pg_has_role(current_user,n.nspowner,'MEMBER')))
              AND NOT EXISTS (SELECT 1 FROM unnest(ARRAY['chapters','background_tasks','chapter_draft_traces','schema_migrations',
                'chapter_events','canon_facts','plot_threads','story_projects','story_outlines']) p(name)
                WHERE to_regclass(p.name) IS DISTINCT FROM to_regclass('public.'||p.name))
              """);
            if (appScope is not true) throw new InvalidOperationException("Private writer effective role or relation path did not match.");
            await Scalar("SET LOCAL search_path TO pg_catalog, public");
            var actualEf = await Scalar("""SELECT array_agg("MigrationId" ORDER BY "MigrationId" COLLATE "C") FROM public."__EFMigrationsHistory" """);
            var actualLegacy = await Scalar("""SELECT array_agg("Version" ORDER BY "Version" COLLATE "C") FROM public.schema_migrations """);
            // Hangfire.PostgreSql 1.20.10's last shipped schema version.
            var hangfire = await Scalar("""SELECT count(*)=1 AND min("version")=23 FROM hangfire."schema" """);
            if (ef.Length == 0 || actualEf is not string[] e || !e.SequenceEqual(ef) ||
                actualLegacy is not string[] m || !m.SequenceEqual(Legacy.OrderBy(x => x, StringComparer.Ordinal))
                || hangfire is not true || await Scalar(CatalogSql) is not string digest
                || !string.Equals(digest, expectedDigest, StringComparison.Ordinal))
                throw new InvalidOperationException("Installed private writer schema pins did not match.");
            await tx.RollbackAsync(token);
        }
        catch (Exception ex) when (ex is NpgsqlException or TimeoutException or OperationCanceledException)
        {
            throw new InvalidOperationException("Installed private writer schema could not be verified read-only.");
        }
    }
}
