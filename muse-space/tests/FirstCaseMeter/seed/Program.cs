using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MuseSpace.Api.Controllers;
using MuseSpace.Infrastructure.Drafting;
using MuseSpace.Contracts.Common;
using System.Security.Claims;
using System.Text.Json;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using MuseSpace.Domain.Entities;
using MuseSpace.Infrastructure.Persistence;

var conn=Environment.GetEnvironmentVariable("MUSE_TEST_APP_CONNECTION") ?? throw new InvalidOperationException();
var dsn=new Npgsql.NpgsqlConnectionStringBuilder(conn);
if (dsn.Database!="fixture_app" || dsn.Host!="127.0.0.1" || dsn.Username!="fixture_app") return 2;
using var db=new MuseSpaceDbContext(new DbContextOptionsBuilder<MuseSpaceDbContext>().UseNpgsql(conn,o=>o.UseVector()).Options);
if (args is ["ordinary-tls-control"])
{
    var control = new Npgsql.NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("MUSE_TEST_API_METER_DSN"));
    if (control is not { Host: "muse-firstcase-pg-tls", Database: "fixture_meter", Username: "fixture_writer",
        SslMode: Npgsql.SslMode.VerifyFull }) return 2;
    await using var client = new Npgsql.NpgsqlConnection(control.ConnectionString);
    await client.OpenAsync();
    await using var check = new Npgsql.NpgsqlCommand("SELECT ssl FROM pg_stat_ssl WHERE pid=pg_backend_pid()", client);
    return await check.ExecuteScalarAsync() is true ? 0 : 2;
}
if(args is ["readback", var manifest])
{
    using var input=JsonDocument.Parse(File.ReadAllBytes(manifest));
    var m=input.RootElement;
    Guid Id(string key)=>m.GetProperty(key).GetGuid();
    var config=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>
    {
        ["DeepSeek:BaseUrl"]=Environment.GetEnvironmentVariable("MUSE_TEST_API_BASE"),
        ["DeepSeek:ApiKey"]=Environment.GetEnvironmentVariable("MUSE_TEST_API_EXISTING_KEY"),
        ["DeepSeek:FirstCaseOriginalDraftApiKey"]=Environment.GetEnvironmentVariable("MUSE_TEST_API_DEDICATED_KEY") switch { "unset" => null, string value => value, _ => "synthetic-key-not-live" },
        ["DeepSeek:FirstCaseOriginalDraftUseExistingApiKey"]=Environment.GetEnvironmentVariable("MUSE_TEST_API_REUSE_KEY"),
        ["DeepSeek:FirstCaseOriginalDraftModelName"]="fake",
        ["FirstCaseOriginalDraftMeter:RouteProofSha256"]=Environment.GetEnvironmentVariable("MUSESPACE_PROVISION_ROUTE_SHA256"),
        ["FirstCaseOriginalDraftMeter:StorageId"]=Environment.GetEnvironmentVariable("MUSESPACE_PROVISION_STORAGE_ID"),
        ["FirstCaseOriginalDraftMeter:BatchId"]=Environment.GetEnvironmentVariable("MUSESPACE_PROVISION_BATCH_ID"),
        ["FirstCaseOriginalDraftMeter:TlsHost"]=Environment.GetEnvironmentVariable("MUSESPACE_PROVISION_TLS_HOST"),
        ["FirstCaseOriginalDraftMeter:TlsPort"]=Environment.GetEnvironmentVariable("MUSESPACE_PROVISION_TLS_PORT"),
        ["FirstCaseOriginalDraftMeter:TlsRootCertificatePath"]=Environment.GetEnvironmentVariable("MUSESPACE_PROVISION_TLS_ROOT_CERTIFICATE_PATH"),
        ["FirstCaseOriginalDraftMeter:TlsRootCertificateSha256"]=Environment.GetEnvironmentVariable("MUSESPACE_PROVISION_TLS_ROOT_CERTIFICATE_SHA256"),
        ["ConnectionStrings:DefaultConnection"]=conn,
        ["ConnectionStrings:FirstCaseOriginalDraftMeter"]=Environment.GetEnvironmentVariable("MUSE_TEST_API_METER_DSN"),
    }).Build();
    var sc=new ServiceCollection();
    sc.AddScoped(_=>db);sc.AddScoped<ChapterDraftTracker>();sc.AddOriginalDraftTrial(config);
    await using var services=sc.BuildServiceProvider();
    await using var scope=services.CreateAsyncScope();
    var endpoint=new FirstCaseOriginalDraftController(scope.ServiceProvider.GetRequiredService<IOriginalDraftTrialRuntime>());
    var http=new DefaultHttpContext { User=new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, Id("ownerId").ToString())],"synthetic")) };
    endpoint.ControllerContext=new ControllerContext{HttpContext=http};
    async Task<string?> State() => ((await endpoint.Get(Id("projectId"),Id("chapterId"),default)).Result as OkObjectResult)?.Value is ApiResponse<OriginalDraftTrialStatus> x?x.Data?.State:null;
    if(await State()!="ready") return 3;
    http.Request.QueryString=new QueryString("?taskId="+Id("taskId"));
    if(await State()!="held") return 4;
    Console.WriteLine("synthetic-owner-readback: ready/held");
    return 0;
}
if (db.Database.GetAppliedMigrations().Any() || !db.Database.EnsureCreated()) return 2;
var u=new User{PhoneNumber="fixture"};
var p=new StoryProject{UserId=u.Id,Name="fixture"}; var b=new OutlineChain{StoryProjectId=p.Id,Name="fixture"};
var o=new StoryOutline{StoryProjectId=p.Id,Name="fixture",IsDefault=true,ChainId=b.Id,ChainIndex=1};
var c=new Chapter{StoryProjectId=p.Id,StoryOutlineId=o.Id,Number=1};
db.AddRange(u,p,b,o,c); db.SaveChanges();db.Entry(o).Reload();db.Entry(c).Reload();
var txt="Synthetic fixture, not manuscript.";
File.WriteAllText(args.Single(),JsonSerializer.Serialize(new{schema=1,scope="BlankOriginalFirstDraftOneSend",manifestId=Guid.NewGuid(),
runId=Guid.NewGuid(),taskId=Guid.NewGuid(),requestId=Guid.NewGuid(),ownerId=u.Id,projectId=p.Id,branchId=b.Id,outlineId=o.Id,chapterId=c.Id,
chainIndex=1,outlineVersionTicks=o.UpdatedAt.Ticks,chapterVersion=c.Version,outline=(object?)null,plan=(object?)null,
chapter=new{id=c.Id,version=1,text=txt,sha256=Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(txt)))}}));
return 0;
