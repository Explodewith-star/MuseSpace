using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Text.Json;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);
builder.Configuration.Sources.Clear(); // No externally configured Kestrel endpoints for this slice.
var database = Environment.GetEnvironmentVariable("GATEWAY_TEST_DB")
    ?? throw new InvalidOperationException("An explicit gateway test database is required.");
var connection = new NpgsqlConnectionStringBuilder(database);
if (connection.Host != "127.0.0.1" || connection.Username != "gateway_app" || connection.Database is null ||
    !Regex.IsMatch(connection.Database, @"\Agateway_[a-z0-9_]+_test\z"))
    throw new InvalidOperationException("Use a dedicated loopback gateway test database.");
// Expose no production listen address or configurable remote upstream in this slice.
var portSetting = Environment.GetEnvironmentVariable("GATEWAY_LOOPBACK_PORT") ?? "5194";
if (!int.TryParse(portSetting, out var port) || port is <1024 or >65535)
    throw new InvalidOperationException("Invalid loopback port.");
builder.WebHost.UseKestrel(o => o.ListenLocalhost(port, l =>
    l.Protocols = Microsoft.AspNetCore.Server.Kestrel.Core.HttpProtocols.Http1));
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = 4096);
builder.Logging.ClearProviders(); // Never log headers/body/connection details by default.
builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connection.ConnectionString));
builder.Services.AddSingleton<GatewayStore>();
builder.Services.AddSingleton<FakeSupplier>();
var identities = new Identities();
if (Environment.GetEnvironmentVariable("GATEWAY_DISPATCH_FAKE") == "1")
    builder.Services.AddHostedService<Dispatcher>();

var app = builder.Build();
app.Use(async (context, next) =>
{
    try { await next(context); }
    catch (DbException) when (!context.Response.HasStarted)
    {
        await Results.Json(new { code = "store_unavailable" }, statusCode: 503).ExecuteAsync(context);
    }
});
app.MapGet("/health", () => Results.Ok(new { mode = "fake-only" }));
app.MapGet("/v1/pm/fake-count", (HttpContext context, FakeSupplier supplier) =>
{
    var actor = identities.Resolve(context);
    return actor switch
    {
        null => Results.Unauthorized(),
        "pm" => Results.Ok(new { fakeInvocationsThisProcess = supplier.Invocations }),
        _ => Results.StatusCode(403)
    };
});
app.MapPost("/v1/requests", async (HttpContext context, Intake body, GatewayStore store, CancellationToken ct) =>
{
    var actor = identities.Resolve(context);
    if (actor is null) return Results.Unauthorized();
    if (actor == "pm") return Results.StatusCode(403);
    var key = context.Request.Headers["Idempotency-Key"];
    if (key.Count != 1 || key[0] is null || !Regex.IsMatch(key[0]!, @"\A[A-Za-z0-9_.:-]{1,120}\z")
        || body.SlotId == Guid.Empty || body.FrozenSha is null || !Regex.IsMatch(body.FrozenSha, @"\A[a-f0-9]{64}\z"))
        return Results.BadRequest(new { code = "invalid_request" });
    var (code, requestId) = await store.Submit(actor, key[0]!, body, ct);
    return Results.Json(new { code, requestId }, statusCode: code switch
    {
        "queued" => 202, "existing" => 200, "not_found" => 404, "conflict" => 409,
        "capacity" => 429, _ => 503
    });
});
app.MapGet("/v1/requests/{id:guid}", async (HttpContext context, Guid id, GatewayStore store, CancellationToken ct) =>
{
    var actor = identities.Resolve(context);
    if (actor is null) return Results.Unauthorized();
    var result = await store.Status(id, actor, ct);
    return result is null ? Results.NotFound() : Results.Ok(result);
});
app.MapGet("/v1/pm/summary", async (HttpContext context, GatewayStore store, FakeSupplier supplier, CancellationToken ct) =>
{
    var actor = identities.Resolve(context);
    if (actor is null) return Results.Unauthorized();
    if (actor != "pm") return Results.StatusCode(403);
    var budget = await store.Budget(ct);
    return budget is null ? Results.NotFound() : Results.Ok(new { budget, fakeInvocationsThisProcess = supplier.Invocations });
});
app.MapGet("/v1/pm/batches/{id:guid}", async (HttpContext context, Guid id, GatewayStore store, CancellationToken ct) =>
{
    var actor = identities.Resolve(context);
    if (actor is null) return Results.Unauthorized();
    if (actor != "pm") return Results.StatusCode(403);
    var budget = await store.BatchBudget(id, ct);
    return budget is null ? Results.NotFound() : Results.Ok(budget);
});
app.MapGet("/v1/pm/audit", async (HttpContext context, long? after, GatewayStore store, CancellationToken ct) =>
{
    var actor = identities.Resolve(context);
    if (actor is null) return Results.Unauthorized();
    if (actor != "pm") return Results.StatusCode(403);
    return Results.Ok(await store.Audit(Math.Max(0, after ?? 0), ct));
});
app.Run();

internal sealed record Intake(Guid SlotId, string? FrozenSha);
internal sealed record StatusResult(Guid Id, string State, long? Number);
internal sealed class Identities
{
    private readonly (string Id, byte[] Hash)[] _principals;
    public Identities()
    {
        _principals = new[] { ("windows", "GATEWAY_WINDOWS_TOKEN"), ("linux", "GATEWAY_LINUX_TOKEN"), ("pm", "GATEWAY_PM_TOKEN") }
            .Select(p => (p.Item1, Load(p.Item2))).ToArray();
        if (_principals.Select(p => Convert.ToHexString(p.Hash)).Distinct().Count() != _principals.Length)
            throw new InvalidOperationException("Synthetic credentials must be distinct.");
    }
    private static byte[] Load(string name)
    {
        var token = Environment.GetEnvironmentVariable(name);
        if (token is null || !Regex.IsMatch(token, @"\A[a-fA-F0-9]{64}\z"))
            throw new InvalidOperationException("Set independent 32-byte hex credentials for the isolated run.");
        return SHA256.HashData(Encoding.UTF8.GetBytes(token));
    }
    public string? Resolve(HttpContext context)
    {
        var header = context.Request.Headers.Authorization;
        if (header.Count != 1 || header[0] is not { Length: 71 } text || !text.StartsWith("Bearer ", StringComparison.Ordinal))
            return null;
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(text[7..]));
        string? result = null;
        foreach (var principal in _principals)
            if (CryptographicOperations.FixedTimeEquals(hash, principal.Hash)) result = principal.Id;
        return result;
    }
}
internal sealed class GatewayStore(NpgsqlDataSource source)
{
    private NpgsqlCommand Query(string sql, params object[] parameters)
    {
        var command = source.CreateCommand(sql);
        foreach (var parameter in parameters)
            command.Parameters.Add(new NpgsqlParameter { Value = parameter });
        return command;
    }
    public async Task<(string Code, Guid? Id)> Submit(string actor, string key, Intake input, CancellationToken ct)
    {
        await using var command = Query("SELECT * FROM gateway.submit($1,$2,$3,$4)", actor, key, input.SlotId, input.FrozenSha!);
        await using var r = await command.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) throw new InvalidOperationException("Missing submit result.");
        return (r.GetString(0), r.IsDBNull(1) ? null : r.GetGuid(1));
    }
    public async Task<StatusResult?> Status(Guid id, string actor, CancellationToken ct)
    {
        await using var command = Query("""
            SELECT q.id,q.state,q.number FROM gateway.request q
            WHERE q.id=$1 AND ($2='pm' OR EXISTS (
                SELECT FROM gateway.slot_access s WHERE s.slot_id=q.slot_id AND s.principal=$2
            ))
            """, id, actor);
        await using var r = await command.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? new(r.GetGuid(0),r.GetString(1),r.IsDBNull(2) ? null : r.GetInt64(2)) : null;
    }
    public async Task<object?> Budget(CancellationToken ct)
    {
        await using var command = Query("""
            SELECT approved,consumed,reserved,pending,last_number,enabled,evidence_frozen
            FROM gateway.budget WHERE singleton
            """);
        await using var r = await command.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? new
        {
            approved = r.GetInt32(0), consumed = r.GetInt32(1), reserved = r.GetInt32(2),
            pendingReconciliation = r.GetInt32(3), lastIssuedNumber = r.GetInt64(4), fakeEnabled = r.GetBoolean(5) && !r.GetBoolean(6), evidenceFrozen = r.GetBoolean(6),
            available = r.GetInt32(0) - r.GetInt32(1) - r.GetInt32(2)
        } : null;
    }
    public async Task<object?> BatchBudget(Guid id, CancellationToken ct)
    {
        await using var command = Query("""
            SELECT approved,consumed,reserved,pending FROM gateway.batch WHERE id=$1
            """, id);
        await using var r = await command.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? new
        {
            id, approved = r.GetInt32(0), consumed = r.GetInt32(1), reserved = r.GetInt32(2),
            pendingReconciliation = r.GetInt32(3), available = r.GetInt32(0) - r.GetInt32(1) - r.GetInt32(2)
        } : null;
    }
    public async Task<List<object>> Audit(long after, CancellationToken ct)
    {
        await using var command = Query("""
            SELECT event_id,request_id,event,actor,from_state,to_state,at,number,consumed_delta,reserved_delta,pending_delta,db_principal,decision_id,before_counts,after_counts
            FROM gateway.audit WHERE event_id>$1 ORDER BY event_id LIMIT 100
            """, after);
        await using var r = await command.ExecuteReaderAsync(ct);
        var rows = new List<object>();
        while (await r.ReadAsync(ct))
            rows.Add(new { eventId = r.GetInt64(0), requestId = r.IsDBNull(1) ? (Guid?)null : r.GetGuid(1),
                transition = r.GetString(2), actor = r.GetString(3),
                fromState = r.IsDBNull(4) ? null : r.GetString(4), toState = r.GetString(5),
                at = r.GetDateTime(6), number = r.IsDBNull(7) ? (long?)null : r.GetInt64(7),
                consumedDelta = r.GetInt32(8), reservedDelta = r.GetInt32(9), pendingDelta = r.GetInt32(10), databasePrincipal = r.GetString(11),
                decisionId = r.IsDBNull(12) ? (Guid?)null : r.GetGuid(12),
                beforeCounts = r.IsDBNull(13) ? (JsonElement?)null : JsonSerializer.Deserialize<JsonElement>(r.GetString(13)),
                afterCounts = r.IsDBNull(14) ? (JsonElement?)null : JsonSerializer.Deserialize<JsonElement>(r.GetString(14)) });
        return rows;
    }
    public async Task<(Guid Id, long Fence)?> Claim(CancellationToken ct)
    {
        await using var command = Query("SELECT * FROM gateway.claim()");
        await using var r = await command.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? (r.GetGuid(0),r.GetInt64(1)) : null;
    }
    public async Task<long?> Begin(Guid id, long fence, CancellationToken ct)
    {
        await using var command = Query("SELECT gateway.begin_send($1,$2)", id, fence);
        return await command.ExecuteScalarAsync(ct) is long number ? number : null;
    }
    public async Task Settle(Guid id, long number, CancellationToken ct)
    {
        await using var command = Query("SELECT gateway.settle($1,$2,'ok')", id, number);
        if (await command.ExecuteScalarAsync(ct) is not true)
            throw new InvalidOperationException("Fake result was not accepted; do not send again.");
    }
    public async Task ExpireIntents(CancellationToken ct)
    {
        await using var command = Query("SELECT gateway.expire_intents()");
        await command.ExecuteScalarAsync(ct);
    }
}
internal sealed class FakeSupplier
{
    private int _invocations;
    public int Invocations => Volatile.Read(ref _invocations);
    public void Invoke() => Interlocked.Increment(ref _invocations); // This class never uses the network.
}
internal sealed class Dispatcher(GatewayStore store, FakeSupplier fake) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await store.ExpireIntents(stoppingToken);
                var claim = await store.Claim(stoppingToken);
                if (claim is { } q && await store.Begin(q.Id, q.Fence, stoppingToken) is { } number)
                {
                    // The database commit is observed before discharging the
                    // fake effect. A later failure can never cause re-dispatch.
                    fake.Invoke();
                    await store.Settle(q.Id, number, stoppingToken);
                }
            }
            catch (DbException) { /* Fail closed. On recovery intents can only become unknown. */ }
            await Task.Delay(200, stoppingToken);
        }
    }
}
