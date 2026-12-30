using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using MuseSpace.Api.Authorization;
using MuseSpace.Api.Controllers;
using MuseSpace.Infrastructure.Persistence;
using Npgsql;

namespace MuseSpace.Api.Extensions;

/// <summary>Short-lived, mutually exclusive account, preparation and recovery windows.</summary>
internal sealed class PrivatePreparationHost
{
    internal const string EnvironmentName = "PrivateFirstCasePreparation";
    private const string Section = "PrivatePreparation";
    private enum Window { Accounts, Prepare, ReadOnly }
    private readonly Window window;
    private readonly DateTimeOffset expires;

    private PrivatePreparationHost(Window window, DateTimeOffset expires)
    {
        this.window = window;
        this.expires = expires;
    }

    internal static bool Requested(IConfiguration configuration, string environment) =>
        string.Equals(environment, EnvironmentName, StringComparison.OrdinalIgnoreCase) ||
        configuration.GetSection(Section).Exists() ||
        new[] { "ASPNETCORE_ENVIRONMENT", "DOTNET_ENVIRONMENT" }.Any(key =>
            string.Equals(Environment.GetEnvironmentVariable(key), EnvironmentName, StringComparison.OrdinalIgnoreCase));

    internal static async Task<PrivatePreparationHost> ConfigureAsync(WebApplicationBuilder builder)
    {
        var config = builder.Configuration;
        var settings = config.GetSection(Section);
        var now = DateTimeOffset.UtcNow;
        if (builder.Environment.EnvironmentName != EnvironmentName ||
            new[] { "DOTNET_ENVIRONMENT", "ASPNETCORE_ENVIRONMENT" }.Any(key =>
                Environment.GetEnvironmentVariable(key) is { } name && name != EnvironmentName) ||
            !Enum.TryParse<Window>(settings["Window"], out var mode) || mode.ToString() != settings["Window"] ||
            !Enum.IsDefined(mode) ||
            !DateTimeOffset.TryParseExact(settings["ExpiresUtc"], "yyyy-MM-dd'T'HH:mm:ss'Z'",
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var end) ||
            end <= now || end > now.AddMinutes(mode == Window.Accounts ? 15 : 60) ||
            config.GetValue<bool>(FirstCaseProjectPreparationController.FeatureSetting) != (mode == Window.Prepare))
            throw new InvalidOperationException("Invalid private preparation window.");

        string[] forbidden = ["DotCloud", "FirstCaseNativeDraft", "FirstCaseOriginalDraftMeter",
            "ProtectedAuthorManuscript", "ProtectedAuthorAdmission", "Auth:ModelKey",
            "Llm", "DeepSeek", "OpenRouter", "Venice", "Embedding", "Kestrel:Endpoints"];
        if (forbidden.Any(key => config.GetSection(key).Exists()) ||
            config.AsEnumerable().Any(pair => pair.Value is { Length: > 0 } &&
                (pair.Key.StartsWith("MUSESPACE_LOCAL_DOT_", StringComparison.OrdinalIgnoreCase) ||
                 pair.Key.StartsWith("MUSESPACE_NATIVE_", StringComparison.OrdinalIgnoreCase) ||
                 pair.Key.StartsWith("MUSESPACE_PROVISION_", StringComparison.OrdinalIgnoreCase) ||
                 pair.Key.EndsWith("_API_KEY", StringComparison.OrdinalIgnoreCase))) ||
            mode != Window.Accounts && config.GetSection("Admin").Exists())
            throw new InvalidOperationException("Conflicting preparation settings or provider credentials.");

        var urls = config["urls"];
        if (urls != Environment.GetEnvironmentVariable("ASPNETCORE_URLS") ||
            !Uri.TryCreate(urls, UriKind.Absolute, out var address) || address.Port <= 0 ||
            urls != $"http://127.0.0.1:{address.Port}" || config["HTTP_PORTS"] != null || config["HTTPS_PORTS"] != null)
            throw new InvalidOperationException("Preparation requires one explicit loopback listener.");

        var path = config["Data:BasePath"];
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) ||
            !Directory.Exists(path) || Path.GetFullPath(path) != path || path != settings["DataRoot"] ||
            Path.GetPathRoot(path) == path ||
            !Guid.TryParseExact(settings["InstanceId"], "D", out var instance) || instance == Guid.Empty)
            throw new InvalidOperationException("Missing private preparation directory.");
        for (var directory = new DirectoryInfo(path); directory != null; directory = directory.Parent)
            if (directory.LinkTarget != null)
                throw new InvalidOperationException("Preparation requires a dedicated physical directory.");
        var marker = new FileInfo(Path.Combine(path, ".preparation-instance"));
        if (!marker.Exists || marker.LinkTarget != null || marker.Length != 36 ||
            File.ReadAllText(marker.FullName) != instance.ToString("D"))
            throw new InvalidOperationException("Preparation instance marker mismatch.");

        var dsn = config.GetConnectionString("DefaultConnection");
        var pg = new NpgsqlConnectionStringBuilder(dsn);
        if (string.IsNullOrWhiteSpace(dsn) || config["MUSESPACE_CONN"] != dsn ||
            pg.Host != "127.0.0.1" || pg.Port.ToString(CultureInfo.InvariantCulture) != settings["Port"] ||
            string.IsNullOrWhiteSpace(pg.Database) || pg.Database != settings["DatabaseName"] ||
            string.IsNullOrWhiteSpace(pg.Username) || pg.Username != settings["DatabaseRole"] ||
            pg.Multiplexing || pg.LoadBalanceHosts || pg.Options != null || pg.SearchPath != null ||
            !uint.TryParse(settings["DatabaseOid"], out var oid) || oid == 0 ||
            string.IsNullOrWhiteSpace(settings["SystemIdentifier"]))
            throw new InvalidOperationException("Preparation database settings do not match.");

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var connection = new NpgsqlConnection(dsn);
        await connection.OpenAsync(timeout.Token);
        await using var transaction = await connection.BeginTransactionAsync(timeout.Token);
        await using var check = new NpgsqlCommand(VerifyRoleSql, connection, transaction);
        check.Parameters.AddWithValue("oid", NpgsqlTypes.NpgsqlDbType.Oid, oid);
        check.Parameters.AddWithValue("systemId", settings["SystemIdentifier"]!);
        check.Parameters.AddWithValue("role", pg.Username);
        check.Parameters.AddWithValue("database", pg.Database);
        check.Parameters.AddWithValue("port", pg.Port);
        check.Parameters.AddWithValue("accounts", mode == Window.Accounts);
        check.Parameters.AddWithValue("prepare", mode == Window.Prepare);
        if (await check.ExecuteScalarAsync(timeout.Token) is not true)
            throw new InvalidOperationException("Preparation role or database identity rejected.");
        await using var catalog = new NpgsqlCommand("SET LOCAL search_path TO pg_catalog,public; " +
            PrivateWriterSchema.CatalogSql, connection, transaction);
        if (await catalog.ExecuteScalarAsync(timeout.Token) is not string digest || digest != settings["InstalledSchemaSha256"])
            throw new InvalidOperationException("Preparation schema mismatch.");
        await transaction.RollbackAsync(timeout.Token);
        builder.WebHost.UseUrls(urls);
        builder.Services.ConfigureHttpClientDefaults(client =>
            client.AddHttpMessageHandler(() => new PrivateNoUpstreamTransport()));
        return new PrivatePreparationHost(mode, end);
    }

    // Check effective grants, including column grants and role membership, before opening the HTTP listener.
    private const string VerifyRoleSql = """
        SET TRANSACTION READ ONLY;
        SELECT current_user = session_user AND current_user = @role AND current_database() = @database
          AND current_schemas(false) = ARRAY['public']::name[]
          AND (SELECT system_identifier::text FROM pg_catalog.pg_control_system()) = @systemId
          AND inet_server_addr() = inet '127.0.0.1' AND inet_server_port() = @port
          AND EXISTS (SELECT FROM pg_database WHERE datname=current_database() AND oid=@oid AND
            NOT pg_has_role(current_user, datdba, 'MEMBER'))
          AND EXISTS (SELECT FROM pg_roles r WHERE rolname=current_user AND NOT
            (rolsuper OR rolcreatedb OR rolcreaterole OR rolreplication OR rolbypassrls)
            AND NOT EXISTS (SELECT FROM pg_auth_members m WHERE m.member=r.oid))
          AND NOT has_database_privilege(current_database(),'CREATE,TEMP')
          AND NOT EXISTS (SELECT FROM pg_namespace n WHERE has_schema_privilege(n.oid,'CREATE'))
          AND has_table_privilege('public.users','SELECT')
          AND has_column_privilege('public.users','LastLoginAt','UPDATE')
          AND (NOT @accounts OR has_table_privilege('public.users','INSERT'))
          AND (@accounts OR has_table_privilege('public.story_projects','SELECT'))
          AND (NOT @prepare OR NOT EXISTS (
            SELECT FROM unnest(ARRAY['public.story_projects','public.outline_chains','public.story_outlines']) t(name)
            WHERE NOT has_table_privilege(t.name,'SELECT') OR NOT has_table_privilege(t.name,'INSERT')))
          AND NOT EXISTS (
            SELECT FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace
            WHERE n.nspname NOT IN ('pg_catalog','information_schema') AND c.relkind IN ('r','p','v','f')
              AND (pg_has_role(current_user,c.relowner,'MEMBER')
                OR has_table_privilege(c.oid,'DELETE,TRUNCATE,TRIGGER,REFERENCES')
                OR (has_any_column_privilege(c.oid,'INSERT') AND NOT
                  (n.nspname='public' AND ((@accounts AND c.relname='users') OR
                    (@prepare AND c.relname IN ('story_projects','story_outlines','outline_chains')))))
                OR (has_any_column_privilege(c.oid,'UPDATE') AND c.oid <> 'public.users'::regclass)))
          AND NOT EXISTS (SELECT FROM pg_attribute a WHERE attrelid='public.users'::regclass
            AND attnum>0 AND NOT attisdropped AND has_column_privilege(attrelid,attnum,'UPDATE')
            AND attname <> 'LastLoginAt' AND NOT (@accounts AND attname IN ('Role','PasswordHash')))
        """;

    internal async Task InvokeAsync(HttpContext context, RequestDelegate next)
    {
        var request = context.Request;
        if (DateTimeOffset.UtcNow < expires && !request.QueryString.HasValue &&
            context.Features.Get<IHttpRequestFeature>()?.RawTarget == request.Path.Value &&
            await AllowsAsync(context, request.Method, request.Path.Value))
        {
            await next(context);
            return;
        }

        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        await context.Response.WriteAsJsonAsync(new { code = "PREPARATION_SCOPE_DENIED" });
    }

    private async Task<bool> AllowsAsync(HttpContext context, string method, string? path)
    {
        if (method == "GET" && path == "/api/version") return true;
        if (window == Window.Accounts && method == "POST" && path == "/api/auth/admin-login") return true;
        if (window != Window.Accounts && method == "POST" && path == "/api/auth/login") return true;

        if (!ProjectRequesterIdentity.TryRead(context.User, out var subject) || subject is not Guid id)
            return false;
        var role = window == Window.Accounts ? "Admin" : "User";
        if (!context.User.IsInRole(role) || context.User.FindAll(ClaimTypes.Role).Count() != 1)
            return false;

        var allowed = window == Window.Accounts
            ? method == "POST" && path == "/api/admin/users"
            : method == "GET" && (path is "/api/auth/me" or "/api/projects" || IsProjectDetail(path)) ||
              window == Window.Prepare && method == "POST" && path == "/api/projects/prepare-first-case-v1";
        if (!allowed) return false;
        var db = context.RequestServices.GetRequiredService<MuseSpaceDbContext>();
        return await db.Users.AsNoTracking().AnyAsync(user => user.Id == id && user.Role == role,
            context.RequestAborted);
    }

    private static bool IsProjectDetail(string? path)
    {
        const string prefix = "/api/projects/";
        return path != null && path.StartsWith(prefix, StringComparison.Ordinal) &&
               Guid.TryParseExact(path.AsSpan(prefix.Length), "D", out var id) && id != Guid.Empty &&
               path == prefix + id.ToString("D");
    }
}
