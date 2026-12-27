using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Hangfire;
using Hangfire.Dashboard;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;
using MuseSpace.Api.Extensions;
using MuseSpace.Api.Hangfire;
using MuseSpace.Api.Hubs;
using MuseSpace.Api.Middleware;
using MuseSpace.Api.Services;
using Scalar.AspNetCore;
using Serilog;

if (args.Contains("--provision-original-draft", StringComparer.Ordinal))
{
    var ok = false;
    try
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ok = args.Length == 1 &&
            !PrivatePreparationHost.Requested(new ConfigurationBuilder().AddEnvironmentVariables().Build(), "") &&
            await MuseSpace.Infrastructure.Drafting.OriginalDraftProvisionCommand.RunAsync(limit.Token);
    }
    catch { /* No DSNs, material, IDs or exception text in operator output. */ }
    Console.WriteLine(ok ? "original-draft-task: provisioned" : "original-draft-task: held");
    Environment.ExitCode = ok ? 0 : 2;
    return;
}

Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Information()
    .WriteTo.Console()
    .CreateBootstrapLogger();

bool placementRequested = false;
bool preparationRequested = false;
try
{
    var builder = WebApplication.CreateBuilder(args);
    preparationRequested = PrivatePreparationHost.Requested(builder.Configuration, builder.Environment.EnvironmentName);
    var preparation = preparationRequested ? await PrivatePreparationHost.ConfigureAsync(builder) : null;
    placementRequested = builder.Configuration.GetValue<bool>("DotCloud:PlacementOnly");
    var local = MuseSpace.Infrastructure.Llm.LocalDotPhases.ReadScope();
    var recovery = MuseSpace.Infrastructure.Llm.LocalDotPhases.ReadRecovery(local);
    var nativeFirstCase = MuseSpace.Infrastructure.Llm.NativeFirstCaseApproval.IsConfigured;
    var syntheticRetry = MuseSpace.Infrastructure.Llm.NativeFirstCaseApproval.SyntheticRetryConfigured;
    if (syntheticRetry && !nativeFirstCase)
        throw new MuseSpace.Infrastructure.Llm.LocalDotHoldException();
    if (nativeFirstCase)
    {
        if (local is null || recovery is not null || !builder.Configuration.GetValue<bool>("FirstCaseNativeDraft:Enabled"))
            throw new MuseSpace.Infrastructure.Llm.LocalDotHoldException();
        var approval=MuseSpace.Infrastructure.Llm.NativeFirstCaseApproval.ReadConfigured(local);
        if(approval.RoleProtocol&&MuseSpace.Infrastructure.Llm.LocalIdentityPolicyPin.RoleLifecycleRequested)
            throw new MuseSpace.Infrastructure.Llm.LocalDotHoldException();
    }
    var adopter = builder.Configuration.GetValue<bool>("DotCloud:AdoptionOnly");
    var placement = MuseSpace.Infrastructure.Jobs.NextChapterPlacement.ReadScope(
        placementRequested, key => builder.Configuration["DotCloud:Placement" + key],
        DateTimeOffset.UtcNow);
    if (placement is not null && (local is not null || adopter))
        throw new MuseSpace.Infrastructure.Llm.LocalDotHoldException();
    var nativeRolePlacement=placement is not null&&builder.Configuration.GetValue<bool>("FirstCaseNativeDraft:RolePlacementEnabled");
    var ordinaryRolePlacement=placement is not null&&MuseSpace.Infrastructure.Llm.LocalIdentityPolicyPin.RoleLifecycleRequested;
    var rolePlacement=ordinaryRolePlacement||nativeRolePlacement;
    if(nativeRolePlacement&&(!builder.Configuration.GetValue<bool>("FirstCaseNativeDraft:Enabled")||ordinaryRolePlacement||
       !MuseSpace.Infrastructure.Llm.NativeFirstCaseApproval.IsRoleAdmission(placement!.Owner,placement.Project,placement.Outline,placement.PreviousChapter,placement.Number-1))||
       ordinaryRolePlacement&&!MuseSpace.Infrastructure.Llm.LocalIdentityPolicyPin.RoleLifecycleMatches(placement!.Owner,placement.Project,placement.Outline))
        throw new MuseSpace.Infrastructure.Llm.LocalDotHoldException();
    var adoptProject = Guid.Empty;
    var adoptChapter = Guid.Empty;
    if (adopter && (local is not null ||
        !Guid.TryParse(builder.Configuration["DotCloud:AdoptionProject"], out adoptProject) || adoptProject == Guid.Empty ||
        !Guid.TryParse(builder.Configuration["DotCloud:AdoptionChapter"], out adoptChapter) || adoptChapter == Guid.Empty))
        throw new MuseSpace.Infrastructure.Llm.LocalDotHoldException();
    if (local is not null || adopter || placement is not null)
    {
        if (!builder.Environment.IsEnvironment("DotCloudPrivate") ||
            Environment.GetEnvironmentVariable("ASPNETCORE_URLS") is not { } urls ||
            !Uri.TryCreate(urls, UriKind.Absolute, out var addr) || addr.Scheme != "http" || addr.Host != "127.0.0.1" ||
            addr.IsDefaultPort || addr.PathAndQuery != "/" || addr.Fragment.Length != 0 ||
            builder.Configuration.GetSection("Kestrel:Endpoints").GetChildren().Any())
            throw new MuseSpace.Infrastructure.Llm.LocalDotHoldException();
        var pg = new Npgsql.NpgsqlConnectionStringBuilder(builder.Configuration.GetConnectionString("DefaultConnection"));
        if (pg.Host != "127.0.0.1" || string.IsNullOrWhiteSpace(pg.Database) || string.IsNullOrWhiteSpace(pg.Username)
            || pg.Multiplexing || pg.LoadBalanceHosts
            || new[] {"Llm","DeepSeek","OpenRouter","Venice","Embedding"}.Any(section =>
                !string.IsNullOrEmpty(builder.Configuration[$"{section}:ApiKey"])))
            throw new MuseSpace.Infrastructure.Llm.LocalDotHoldException();
        if (placement is not null)
        {
            if (pg.Database != placement.DatabaseName || pg.Username != placement.DatabaseRole)
                throw new MuseSpace.Infrastructure.Llm.LocalDotHoldException();
            MuseSpace.Infrastructure.Jobs.NextChapterPlacement.AssertMarkDirectory();
        }
        builder.WebHost.UseUrls(urls);
        MuseSpace.Infrastructure.Llm.DotLocalProofLedger.AssertConfigured();
        builder.Services.ConfigureHttpClientDefaults(x => x.AddHttpMessageHandler(() => new PrivateNoUpstreamTransport()));
    }
    if (ProtectedAuthorFixture.IsEnabled(builder.Configuration, builder.Environment.EnvironmentName))
    {
        builder.Services.ConfigureHttpClientDefaults(x => x.AddHttpMessageHandler(() => new PrivateNoUpstreamTransport()));
        builder.Services.AddSingleton<SyntheticContinuationWriter>();
    }
    if (ProtectedAuthorAdmission.IsHost(builder.Environment.EnvironmentName))
    {
        if (Environment.GetEnvironmentVariable("ASPNETCORE_URLS") is not { } authorUrls ||
            !Uri.TryCreate(authorUrls, UriKind.Absolute, out var authorAddress) ||
            authorAddress.Scheme != "http" || authorAddress.Host != "127.0.0.1" || authorAddress.IsDefaultPort ||
            authorAddress.PathAndQuery != "/" || authorAddress.Fragment.Length != 0 ||
            builder.Configuration.GetSection("Kestrel:Endpoints").GetChildren().Any())
            throw new InvalidOperationException("The private author host requires an explicit loopback listener.");
        builder.WebHost.UseUrls(authorUrls);
        builder.Services.ConfigureHttpClientDefaults(x => x.AddHttpMessageHandler(() => new PrivateNoUpstreamTransport()));
    }

    builder.Host.UseSerilog((context, services, configuration) => configuration
        .ReadFrom.Configuration(context.Configuration)
        .ReadFrom.Services(services)
        .Enrich.FromLogContext());

    builder.Services.AddControllers()
        .AddJsonOptions(opts =>
        {
            opts.JsonSerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
            opts.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter());
        });
    builder.Services.AddOpenApi();
    builder.Services.AddHttpContextAccessor();
    await PrivateWriterSchema.VerifyAsync(builder.Configuration, builder.Environment.EnvironmentName);
    builder.Services.AddMuseSpaceServices(builder.Configuration, builder.Environment.EnvironmentName);

    // ── JWT 认证（Fail-Fast：未配置 Auth:JwtSecret 直接拒绝启动） ─────────────
    // 开发环境请在 appsettings.Development.json 或 user-secrets 设置 Auth:JwtSecret（≥32 字符）
    // 生产环境通过容器环境变量 Auth__JwtSecret 注入
    var jwtSecret = builder.Configuration["Auth:JwtSecret"];
    if (string.IsNullOrWhiteSpace(jwtSecret))
        throw new InvalidOperationException(
            "Auth:JwtSecret 未配置。请在 appsettings.Development.json / user-secrets / 环境变量（Auth__JwtSecret）中设置一个长度至少 32 字符的随机密钥。");
    if (jwtSecret.Length < 32)
        throw new InvalidOperationException(
            $"Auth:JwtSecret 长度过短（当前 {jwtSecret.Length}），需至少 32 字符以保证 HMAC-SHA256 安全性。");

    builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
        .AddJwtBearer(options =>
        {
            options.TokenValidationParameters = new TokenValidationParameters
            {
                ValidateIssuerSigningKey = true,
                IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtSecret)),
                ValidateIssuer = false,
                ValidateAudience = false,
                ValidateLifetime = true,
                ClockSkew = TimeSpan.FromMinutes(5)
            };
            // SignalR 需要从 query string 读取 Token
            options.Events = new JwtBearerEvents
            {
                OnMessageReceived = context =>
                {
                    var accessToken = context.Request.Query["access_token"];
                    var path = context.HttpContext.Request.Path;
                    if (!string.IsNullOrEmpty(accessToken) && path.StartsWithSegments("/hubs"))
                        context.Token = accessToken;
                    return Task.CompletedTask;
                }
            };
        });
    builder.Services.AddAuthorization();

    builder.Services.AddCors(options =>
    {
        options.AddPolicy("DevFrontend", policy =>
            policy.WithOrigins("http://localhost:5173")
                  .AllowAnyHeader()
                  .AllowAnyMethod()
                  .AllowCredentials()); // required for SignalR WebSocket
    });

    var app = builder.Build();

    if (app.Environment.IsDevelopment())
    {
        app.MapOpenApi();
        app.MapScalarApiReference();
        app.UseCors("DevFrontend");
        app.MapHangfireDashboard("/hangfire", new DashboardOptions
        {
            Authorization = [new AllowAllDashboardAuthorizationFilter()]
        });
    }

    app.UseSerilogRequestLogging();
    app.UseHttpsRedirection();
    app.UseAuthentication();
    if (preparation is not null)
        app.Use(preparation.InvokeAsync);
    app.UseAuthorization();
    if (ProtectedAuthorAdmission.IsHost(app.Environment.EnvironmentName))
    {
        app.Use(async (context, next) =>
        {
            var request = context.Request;
            if (request.Method is not ("GET" or "HEAD"))
            {
                var grant = ProtectedAuthorAdmission.Read(app.Configuration, app.Environment.EnvironmentName);
                var manuscriptPath = grant is null ? null :
                    $"/api/projects/{grant.ProjectId:D}/chapters/{grant.ChapterId:D}/protected-author-manuscript-v1";
                var review = grant is null ? null : ProtectedAuthorAdmission.ReadReview(app.Configuration, grant);
                var adoption = grant is null ? null : ProtectedAuthorAdmission.ReadAdoption(app.Configuration, grant);
                var path = request.Path.Value;
                var allowed = string.Equals(path, "/api/auth/login", StringComparison.OrdinalIgnoreCase) ||
                    !ProtectedAuthorAdmission.RecoveryReadOnly(app.Configuration) && manuscriptPath is not null &&
                    (string.Equals(path, manuscriptPath + "/versions", StringComparison.OrdinalIgnoreCase) ||
                     review is not null && string.Equals(path, manuscriptPath + "/independent-review", StringComparison.OrdinalIgnoreCase) ||
                     review is not null && adoption is not null &&
                        string.Equals(path, manuscriptPath + "/adoptions", StringComparison.OrdinalIgnoreCase));
                if (!HttpMethods.IsPost(request.Method) || request.QueryString.HasValue ||
                    !allowed)
                {
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }
            }
            await next();
        });
    }
    // 按当前用户加载 LLM 偏好（必须在 UseAuthentication 之后）
    if (preparation is null)
        app.UseMiddleware<LlmPreferenceMiddleware>();
    if (local is not null || adopter || placement is not null)
    {
        // Ordinary generation is the only authoring entry point in the private trial.
        // The publication service validates its separate database role and picks the exact draft.
        var chapterPath = placement is not null ? $"/api/projects/{placement.Project:D}/chapters" + (rolePlacement?$"/{placement.PreviousChapter:D}/place-next-role-chapter":"")
            : adopter ? $"/api/projects/{adoptProject:D}/chapters/{adoptChapter:D}"
            : $"/api/projects/{local!.Project:D}/chapters/{local.Chapter:D}";
        var allowedWrites = new HashSet<string>(StringComparer.Ordinal)
        {
            "POST " + chapterPath + (syntheticRetry ? "/first-case-native-draft-v1/retry" : placement is not null ? "" : adopter ? "/adopt-draft" : nativeFirstCase ? "/first-case-native-draft-v1" : recovery is null ? "/generate-draft" : "/draft-recovery-attempts"),
        };
        app.Use(async (context, next) =>
        {
            var p = context.Request.Path.Value ?? "";
            if (p.StartsWith("/hangfire", StringComparison.OrdinalIgnoreCase) ||
                (context.Request.Method is not ("GET" or "HEAD")) &&
                (!allowedWrites.Contains(context.Request.Method + " " + p) || context.Request.QueryString.HasValue))
            {
                context.Response.StatusCode = 405;
                return;
            }
            if (placement is not null && context.Request.Method == "POST")
            {
                var q = context.Request;
                var limit = MuseSpace.Infrastructure.Jobs.NextChapterPlacement.MaxRequestBytes;
                if (DateTimeOffset.UtcNow >= placement.ExpiresUtc || !q.HasJsonContentType()
                    || q.ContentLength is not long len || len <= 0 || len > limit
                    || q.Headers.ContainsKey("Content-Encoding"))
                { context.Response.StatusCode = 400; return; }
                q.EnableBuffering(bufferThreshold: limit, bufferLimit: limit);
                try
                {
                    using var json = await System.Text.Json.JsonDocument.ParseAsync(q.Body,
                        new System.Text.Json.JsonDocumentOptions { MaxDepth = 4 }, context.RequestAborted);
                    if (!(rolePlacement?MuseSpace.Infrastructure.Jobs.NextChapterPlacement.AcceptsRoleWire(json.RootElement,placement):MuseSpace.Infrastructure.Jobs.NextChapterPlacement.AcceptsWire(json.RootElement, placement)))
                    { context.Response.StatusCode = 400; return; }
                    q.Body.Position = 0;
                    context.Items[MuseSpace.Infrastructure.Jobs.NextChapterPlacement.ContextScope] = placement;
                }
                catch (Exception ex) when (ex is System.Text.Json.JsonException or IOException or InvalidOperationException)
                { context.Response.StatusCode = 400; return; }
            }
            await next();
        });
    }
    var buildRevision = Environment.GetEnvironmentVariable("MUSESPACE_BUILD_REVISION");
    var revision = buildRevision is { Length: 40 } && buildRevision.All(Uri.IsHexDigit)
        && buildRevision.Any(ch => ch != '0')
        ? buildRevision.ToLowerInvariant()
        : null;
    app.MapGet("/api/version", (HttpContext context) =>
    {
        context.Response.Headers.CacheControl = "no-store";
        return Results.Json(new { revision });
    }).AllowAnonymous().WithMetadata(new SkipLlmPreferenceAttribute());

    app.MapControllers();
    app.MapHub<NovelImportHub>("/hubs/novel-import");
    app.MapHub<AgentProgressHub>("/hubs/agent-progress");
    app.MapHub<TaskProgressHub>("/hubs/task-progress");

    app.Run();
}
catch (Exception ex)
{
    Log.Fatal(ex, "Application startup failed");
    if (preparationRequested || placementRequested || MuseSpace.Infrastructure.Llm.LocalDotPhases.Enabled) Environment.ExitCode = 2;
}
finally
{
    Log.CloseAndFlush();
}


sealed class PrivateNoUpstreamTransport : DelegatingHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        => Task.FromException<HttpResponseMessage>(new MuseSpace.Infrastructure.Llm.LocalDotHoldException());
}
