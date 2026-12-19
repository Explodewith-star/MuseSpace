using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.ApplicationModels;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MuseSpace.Api.Controllers;
using MuseSpace.Infrastructure.Drafting;
using MuseSpace.Infrastructure.Llm;
using MuseSpace.Infrastructure.Persistence;
using Npgsql;

if (args is not [var path, var portText, var replyText] || !int.TryParse(portText, out var port) ||
    port is < 1024 or > 65535 || replyText is not ("settled" or "uncertain" or "combined" or "length" or "missing" or "conflict" or "no-done"))
    return 2;

static string E(string key) => Environment.GetEnvironmentVariable(key) ?? throw new InvalidOperationException(key);
static string LoopbackDsn(string key, string database, string username)
{
    var dsn = new NpgsqlConnectionStringBuilder(E(key));
    if (dsn.Host != "127.0.0.1" || dsn.Database != database || dsn.Username != username ||
        dsn.SslMode != SslMode.VerifyFull)
        throw new InvalidOperationException("Fixture requires fresh TLS loopback databases.");
    return dsn.ConnectionString;
}

using var manifest = JsonDocument.Parse(File.ReadAllBytes(path));
Guid Id(string key) => manifest.RootElement.GetProperty(key).GetGuid();
var appDsn = LoopbackDsn("MUSE_TEST_APP_CONNECTION", "fixture_app", "fixture_app");
await using var meter = NpgsqlDataSource.Create(LoopbackDsn("MUSE_TEST_API_METER_DSN", "fixture_meter", "fixture_writer"));
var storage = Guid.Parse(E("MUSESPACE_PROVISION_STORAGE_ID"));
var batch = Guid.Parse(E("MUSESPACE_PROVISION_BATCH_ID"));
var proof = E("MUSESPACE_PROVISION_ROUTE_SHA256");
var state = new Events();
const string token = "synthetic-key-not-live";
const string model = "fake";
const string target = "https://api.deepseek.com/chat/completions";
var provider = new ProtectedBlankDeepSeekOnce(new ProtectedBlankNpgsqlPhysicalLedger(meter, storage, batch, proof),
    new Uri(target), model, token, TimeProvider.System, () => new SyntheticWriter(state, replyText));
var binding = new ProtectedBlankScope(Id("runId"), Id("taskId"), Id("ownerId"), Id("projectId"), Id("chapterId"),
    E("MUSESPACE_APPROVED_CH1_ORIGINAL_DRAFT_SHA256"));

var builder = WebApplication.CreateBuilder(Array.Empty<string>());
builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
builder.Logging.ClearProviders();
builder.Services.AddAuthentication("fixture").AddScheme<AuthenticationSchemeOptions, SyntheticOwner>("fixture", null);
builder.Services.AddAuthorization();
builder.Services.AddSingleton(new Owner(Id("ownerId")));
builder.Services.AddDbContext<MuseSpaceDbContext>(options => options.UseNpgsql(appDsn, o => o.UseVector()));
builder.Services.AddScoped<ChapterDraftTracker>();
builder.Services.AddOriginalDraftTrial();
builder.Services.AddSingleton<IOriginalDraftTrialRouteAuthority>(new SyntheticRoute(meter, binding, storage, batch,
    proof, provider, model, target, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)))));
builder.Services.AddControllers(o => o.Conventions.Add(new TraceActionOnly())).ConfigureApplicationPartManager(parts =>
{
    parts.ApplicationParts.Clear();
    parts.ApplicationParts.Add(new AssemblyPart(typeof(FirstCaseOriginalDraftController).Assembly));
    parts.FeatureProviders.Add(new OnlyTrialController());
}).AddControllersAsServices();
// Only the trace action is exposed. No chapter mutation or job dispatch services in this fixture.
builder.Services.AddScoped(sp => new ChaptersController(null!, null!, sp.GetRequiredService<ChapterDraftTracker>(),
    sp.GetRequiredService<ILogger<ChaptersController>>()));
await using var app = builder.Build();
app.UseAuthentication();
app.UseAuthorization();
app.Use(async (context, next) =>
{
    using var registration = HttpMethods.IsPost(context.Request.Method)
        ? context.RequestAborted.Register(() => Interlocked.Increment(ref state.Aborts)) : default;
    await next(context);
});
app.MapControllers();
app.MapGet("/probe", () => Results.Content("<!doctype html><title>Loopback test fixture</title>", "text/html"));
app.MapGet("/events", () => new { sends = Volatile.Read(ref state.Sends), aborts = Volatile.Read(ref state.Aborts) });
app.MapGet("/fixture-trace", async (ChapterDraftTracker tracker, CancellationToken ct) =>
{
    var result = await tracker.ReadTraceAsync(binding.ProjectId, binding.ChapterId, binding.TaskId, ct, binding.OwnerId);
    return new { raw = result?.Trace?.OriginalDraft };
}).RequireAuthorization();
await app.RunAsync();
return 0;

sealed record Owner(Guid Id);
sealed class Events { public int Sends; public int Aborts; }

sealed class SyntheticOwner(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory log, UrlEncoder encoder,
    Owner owner) : AuthenticationHandler<AuthenticationSchemeOptions>(options, log, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync() => Task.FromResult(
        Request.Headers.Authorization == "Bearer fixture-owner"
            ? AuthenticateResult.Success(new AuthenticationTicket(
                new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, owner.Id.ToString())], Scheme.Name)), Scheme.Name))
            : AuthenticateResult.NoResult());
}

sealed class OnlyTrialController : IApplicationFeatureProvider<ControllerFeature>
{
    public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
    {
        foreach (var other in feature.Controllers.Where(c => c.AsType() != typeof(FirstCaseOriginalDraftController) &&
                     c.AsType() != typeof(ChaptersController)).ToArray())
            feature.Controllers.Remove(other);
    }
}

sealed class TraceActionOnly : IApplicationModelConvention
{
    public void Apply(ApplicationModel app)
    {
        var controller = app.Controllers.Single(c => c.ControllerType.AsType() == typeof(ChaptersController));
        foreach (var action in controller.Actions.Where(a => a.ActionName != nameof(ChaptersController.GetDraftTrace)).ToArray())
            controller.Actions.Remove(action);
    }
}

sealed class SyntheticRoute(NpgsqlDataSource meter, ProtectedBlankScope binding, Guid storage, Guid batch, string proof,
    ProtectedBlankDeepSeekOnce writer, string model, string target, string credential) : IOriginalDraftTrialRouteAuthority
{
    public async Task<OriginalDraftTrialRoute?> ReadCurrentAsync(ProtectedBlankScope candidate, CancellationToken ct)
    {
        if (candidate != binding) return null;
        await using var connection = await meter.OpenConnectionAsync(ct);
        var grant = await ConfiguredOriginalDraftTrialRoute.ReadGrantAsync(connection, candidate, storage, batch,
            proof, model, target, credential, ct);
        return grant is { } g ? new(candidate, writer, model, g.MaxOutput, g.Until) : null;
    }
}

sealed class SyntheticWriter(Events state, string reply) : HttpMessageHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Interlocked.Increment(ref state.Sends);
        // The synthetic handler has no URL/network client and cannot send to the recorded provider.
        await Task.Delay(2400, ct);
        const string sse = "data: {\"choices\":[{\"delta\":{\"content\":\"Synthetic writer result.\"}}]}\n\n";
        const string stop = "data: {\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}]}\n\n";
        const string usage = "\"usage\":{\"prompt_tokens\":12,\"completion_tokens\":10}";
        const string counts = "data: {\"choices\":[]," + usage + "}\n\n";
        const string done = "data: [DONE]\n\n";
        var ending = reply switch
        {
            "settled" => stop + counts + done,
            "combined" => stop.TrimEnd()[..^1] + "," + usage + "}\n\n" + done,
            "length" => stop.Replace("stop", "length") + counts + done,
            "missing" => counts + done,
            "conflict" => stop + stop.Replace("stop", "length") + counts + done,
            "no-done" => stop + counts,
            _ => "",
        };
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(sse + ending, Encoding.UTF8, "text/event-stream"),
        };
    }
}
