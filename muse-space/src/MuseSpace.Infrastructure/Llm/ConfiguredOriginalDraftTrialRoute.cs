using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Configuration;
using MuseSpace.Application.Abstractions.Llm;
using MuseSpace.Infrastructure.Drafting;
using Npgsql;
using NpgsqlTypes;

namespace MuseSpace.Infrastructure.Llm;

/// <summary>One configured trial through the already approved DeepSeek and R2 meter path, never a generic LLM route.</summary>
internal sealed class ConfiguredOriginalDraftTrialRoute : IOriginalDraftTrialRouteAuthority, IAsyncDisposable
{
    private readonly ProtectedOriginalDraftPostgres.Lease sourceLease;
    private readonly Uri endpoint;
    private readonly string credentialSha;
    private readonly string model;
    private readonly string proof;
    private readonly Guid storage;
    private readonly Guid batch;
    private readonly ProtectedBlankDeepSeekOnce writer;

    private ConfiguredOriginalDraftTrialRoute(ProtectedOriginalDraftPostgres meter, Uri endpoint, string bearer,
        string model, Guid storage, Guid batch, string proof)
    {
        sourceLease = meter.CreateDataSource(); // no connection until a scoped owner request
        this.endpoint = endpoint;
        this.model = model;
        this.storage = storage;
        this.batch = batch;
        this.proof = proof;
        credentialSha = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(bearer)));
        writer = new(new ProtectedBlankNpgsqlPhysicalLedger(sourceLease.Source, storage, batch, proof),
            endpoint, model, bearer, TimeProvider.System);
    }

    internal static Func<ConfiguredOriginalDraftTrialRoute>? ReadFactory(IConfiguration? cfg)
    {
        if (cfg is null) return null;
        var deepSeek = cfg.GetSection(DeepSeekOptions.SectionName);
        var baseAddress = deepSeek["BaseUrl"] ?? new DeepSeekOptions().BaseUrl;
        var bearer = SelectBearer(deepSeek);
        var model = deepSeek["FirstCaseOriginalDraftModelName"];
        var options = cfg.GetSection("FirstCaseOriginalDraftMeter");
        var proof = options["RouteProofSha256"];
        // Do not take an endpoint from HTTP, job arguments or another LLM provider. Recognize only
        // the existing first-party DeepSeek base with its two canonical API paths.
        var endpoint = baseAddress switch
        {
            "https://api.deepseek.com" or "https://api.deepseek.com/" => new Uri("https://api.deepseek.com/chat/completions"),
            "https://api.deepseek.com/v1" or "https://api.deepseek.com/v1/" => new Uri("https://api.deepseek.com/v1/chat/completions"),
            _ => null,
        };
        if (endpoint is null || bearer is null ||
            model is not { Length: > 0 and <= 150 } ||
            !model.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') ||
            proof is not { Length: 64 } || !proof.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f') ||
            !proof.Any(c => c != '0') ||
            !Guid.TryParseExact(options["StorageId"], "D", out var storage) || storage == Guid.Empty ||
            !Guid.TryParseExact(options["BatchId"], "D", out var batch) || batch == Guid.Empty ||
            cfg.GetConnectionString("FirstCaseOriginalDraftMeter") is not { Length: > 0 } meterDsn ||
            cfg.GetConnectionString("DefaultConnection") is not { Length: > 0 } appDsn)
            return null;

        try
        {
            var meter = new NpgsqlConnectionStringBuilder(meterDsn);
            var app = new NpgsqlConnectionStringBuilder(appDsn);
            if (string.IsNullOrWhiteSpace(meter.Host) || meter.Host.Contains(',') ||
                string.IsNullOrWhiteSpace(meter.Username) || string.IsNullOrWhiteSpace(app.Username) ||
                string.IsNullOrWhiteSpace(meter.Database) || string.IsNullOrWhiteSpace(app.Database) ||
                string.Equals(meter.Username, app.Username, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(meter.Database, app.Database, StringComparison.OrdinalIgnoreCase) ||
                (!Path.IsPathFullyQualified(meter.Host) && meter.SslMode != SslMode.VerifyFull))
                return null;
            meter.Timeout = 3;
            meter.CommandTimeout = 3;
            meter.PersistSecurityInfo = false;
            meter.IncludeErrorDetail = false;
            var scopedMeter = ProtectedOriginalDraftPostgres.Read(meter, options["TlsHost"], options["TlsPort"],
                options["TlsRootCertificatePath"], options["TlsRootCertificateSha256"]);
            if (scopedMeter is null) return null;
            return () => new ConfiguredOriginalDraftTrialRoute(scopedMeter, endpoint, bearer, model, storage, batch, proof);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NotSupportedException)
        {
            return null; // No connection/credential/path diagnostics leave this route.
        }
    }

    internal static string? SelectBearer(IConfigurationSection deepSeek)
    {
        var dedicated = deepSeek["FirstCaseOriginalDraftApiKey"];
        var existing = deepSeek["ApiKey"];
        if (!string.IsNullOrEmpty(dedicated))
            // A present but invalid or conflicting override fails closed; never falls back to the shared key.
            return IsBearer(dedicated) && !string.Equals(dedicated, existing?.Trim(), StringComparison.Ordinal)
                ? dedicated
                : null;

        return bool.TryParse(deepSeek["FirstCaseOriginalDraftUseExistingApiKey"], out var reuse) && reuse &&
            IsBearer(existing) ? existing : null;

        static bool IsBearer(string? value) => value is { Length: > 0 and <= 512 } &&
            value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
    }

    public async Task<OriginalDraftTrialRoute?> ReadCurrentAsync(ProtectedBlankScope b, CancellationToken ct)
    {
        await using var conn = await sourceLease.Source.OpenConnectionAsync(ct);
        var g = await ReadGrantAsync(conn,b,storage,batch,proof,model,endpoint.AbsoluteUri,credentialSha,ct);
        return g.HasValue ? new OriginalDraftTrialRoute(b,writer,model,g.Value.MaxOutput,g.Value.Until) : null;
    }

    internal static async Task<(int MaxOutput, DateTimeOffset Until)?> ReadGrantAsync(NpgsqlConnection conn, ProtectedBlankScope b,
        Guid storage, Guid batch, string proof, string model, string target, string credentialSha, CancellationToken ct)
    {
        await using var read = new NpgsqlCommand("""
            SELECT max_output, admit_until
              FROM first_case_meter.read_one_writer(@storage,@batch,@proof,@run,@task,@owner,
                    @project,@chapter,@projection,@model,@target,@credential)
            """, conn);
        Add("storage", NpgsqlDbType.Uuid, storage);
        Add("batch", NpgsqlDbType.Uuid, batch);
        Add("proof", NpgsqlDbType.Text, proof);
        Add("run", NpgsqlDbType.Uuid, b.RunId);
        Add("task", NpgsqlDbType.Uuid, b.TaskId);
        Add("owner", NpgsqlDbType.Uuid, b.OwnerId);
        Add("project", NpgsqlDbType.Uuid, b.ProjectId);
        Add("chapter", NpgsqlDbType.Uuid, b.ChapterId);
        Add("projection", NpgsqlDbType.Text, b.ProjectionSha256);
        Add("model", NpgsqlDbType.Text, model);
        Add("target", NpgsqlDbType.Text, target);
        Add("credential", NpgsqlDbType.Text, credentialSha);
        await using var reader = await read.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        var tokens = reader.GetInt32(0);
        var until = new DateTimeOffset(reader.GetDateTime(1), TimeSpan.Zero);
        return await reader.ReadAsync(ct) ? null : (tokens, until);

        void Add(string name, NpgsqlDbType type, object value) => read.Parameters.AddWithValue(name, type, value);
    }

    public ValueTask DisposeAsync() => sourceLease.DisposeAsync();
}
