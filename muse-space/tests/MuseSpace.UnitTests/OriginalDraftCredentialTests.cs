using Microsoft.Extensions.Configuration;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using MuseSpace.Infrastructure.Drafting;
using Npgsql;
using MuseSpace.Infrastructure.Llm;

namespace MuseSpace.UnitTests;

public class OriginalDraftCredentialTests : IDisposable
{
    private readonly string caPath;
    private readonly string caHash;
    private const string Alias = "muse-firstcase-pg-tls";

    public OriginalDraftCredentialTests()
    {
        caPath=Path.GetTempFileName();
        using var key=ECDsa.Create();
        var csr=new CertificateRequest("CN=MuseSpace synthetic scoped CA",key,HashAlgorithmName.SHA256);
        csr.CertificateExtensions.Add(new X509BasicConstraintsExtension(true,false,0,true));
        using var c=csr.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1),DateTimeOffset.UtcNow.AddDays(1));
        File.WriteAllText(caPath,c.ExportCertificatePem());
        caHash=Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(caPath)));
    }

    public void Dispose() => File.Delete(caPath);

    [Theory]
    [InlineData(null, null, "ordinary-key", null)]
    [InlineData("false", "", "ordinary-key", null)]
    [InlineData("yes", null, "ordinary-key", null)]
    [InlineData("true", null, "ordinary-key", "ordinary-key")]
    [InlineData("true", "", "ordinary-key", "ordinary-key")]
    [InlineData("true", null, "bad key", null)]
    [InlineData("true", null, null, null)]
    [InlineData(null, "dedicated-key", "ordinary-key", "dedicated-key")]
    [InlineData("true", "dedicated-key", "ordinary-key", "dedicated-key")]
    [InlineData("true", "bad key", "ordinary-key", null)]
    [InlineData("true", " ", "ordinary-key", null)]
    [InlineData("true", "ordinary-key", "ordinary-key", null)]
    [InlineData("true", "ordinary-key", " ordinary-key ", null)]
    public void SelectionIsExplicitAndConflictingDedicatedValuesFailClosed(
        string? reuse, string? dedicated, string? ordinary, string? selected)
    {
        var config = Configuration(new Dictionary<string, string?> {
            ["DeepSeek:FirstCaseOriginalDraftUseExistingApiKey"] = reuse,
            ["DeepSeek:FirstCaseOriginalDraftApiKey"] = dedicated,
            ["DeepSeek:ApiKey"] = ordinary,
        });
        Assert.Equal(selected, ConfiguredOriginalDraftTrialRoute.SelectBearer(config.GetSection("DeepSeek")));
        Assert.Equal(selected is not null, ConfiguredOriginalDraftTrialRoute.ReadFactory(config) is not null);
    }

    [Theory]
    [InlineData("DeepSeek:BaseUrl", "https://other.example.invalid/v1")]
    [InlineData("DeepSeek:FirstCaseOriginalDraftModelName", null)]
    [InlineData("FirstCaseOriginalDraftMeter:RouteProofSha256", "invalid")]
    [InlineData("FirstCaseOriginalDraftMeter:BatchId", "invalid")]
    [InlineData("ConnectionStrings:FirstCaseOriginalDraftMeter", "Host=127.0.0.1;Database=app;Username=meter;SSL Mode=VerifyFull")]
    [InlineData("ConnectionStrings:FirstCaseOriginalDraftMeter", "Host=127.0.0.1;Database=meter;Username=app;SSL Mode=VerifyFull")]
    [InlineData("ConnectionStrings:FirstCaseOriginalDraftMeter", "Host=127.0.0.1;Database=meter;Username=meter;SSL Mode=Require")]
    public void ReuseCannotBypassTheProtectedRouteGuards(string key, string? value)
    {
        Assert.Null(ConfiguredOriginalDraftTrialRoute.ReadFactory(Configuration(new Dictionary<string, string?> {
            ["DeepSeek:FirstCaseOriginalDraftUseExistingApiKey"] = "true",
            ["DeepSeek:ApiKey"] = "ordinary-key",
            [key] = value,
        })));
    }

    [Theory]
    [InlineData("TlsRootCertificatePath", null)]
    [InlineData("TlsRootCertificateSha256", null)]
    [InlineData("TlsRootCertificateSha256", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("TlsHost", "muse-firstcase-other")]
    [InlineData("TlsPort", "5433")]
    public void ProtectedTcpNeedsExactScopedCertificateAndEndpoint(string key,string? value)
        => Assert.Null(ConfiguredOriginalDraftTrialRoute.ReadFactory(Configuration(new Dictionary<string,string?> {
            ["DeepSeek:FirstCaseOriginalDraftUseExistingApiKey"]="true",
            ["DeepSeek:ApiKey"]="ordinary-key",
            ["FirstCaseOriginalDraftMeter:"+key]=value,
        })));

    [Theory]
    [InlineData("localhost")]
    [InlineData("ip6-localhost")]
    [InlineData("ip6-loopback")]
    [InlineData("0x7f000001")]
    [InlineData("0x08080808")]
    [InlineData("2130706433")]
    [InlineData("017700000001")]
    [InlineData("0177.0.0.1")]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    public void NumericResolverAliasesAndLoopbackNamesAreNotTrialDnsLabels(string host)
    {
        var dsn=new NpgsqlConnectionStringBuilder { Host=host, Username="meter", Database="meter", SslMode=SslMode.VerifyFull };
        Assert.Null(ProtectedOriginalDraftPostgres.Read(dsn,host,"5432",caPath,caHash));
    }

    [Fact]
    public void MultiplePublishedCaObjectsDoNotBecomeOneScopedAnchor()
    {
        var pem=File.ReadAllText(caPath);
        File.WriteAllText(caPath,pem+"\n"+pem);
        var twice=Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(caPath)));
        var dsn=new NpgsqlConnectionStringBuilder { Host=Alias, Username="meter", Database="meter", SslMode=SslMode.VerifyFull };
        Assert.Null(ProtectedOriginalDraftPostgres.Read(dsn,Alias,"5432",caPath,twice));
    }

    [Fact]
    public async Task ExplicitLocalSocketDoesNotInheritOrFallBackFromTcpPolicy()
    {
        if (OperatingSystem.IsWindows()) return;
        var dsn=new NpgsqlConnectionStringBuilder { Host="/run/muse-fixture-socket",Username="meter",Database="meter" };
        Assert.Null(ProtectedOriginalDraftPostgres.Read(dsn,Alias,"5432",caPath,caHash));
        var scope=ProtectedOriginalDraftPostgres.Read(dsn,null,null,null,null);
        Assert.NotNull(scope);
        await using var source=scope!.CreateDataSource(); // Defined transport only; no socket is opened.
    }

    private IConfiguration Configuration(Dictionary<string, string?> overrides)
    {
        var values = new Dictionary<string, string?> {
            ["DeepSeek:FirstCaseOriginalDraftModelName"] = "first-draft-fixture",
            ["FirstCaseOriginalDraftMeter:RouteProofSha256"] = new string('a', 64),
            ["FirstCaseOriginalDraftMeter:StorageId"] = "bafdcfc0-f128-459a-8ee3-aa407aa4407a",
            ["FirstCaseOriginalDraftMeter:BatchId"] = "ffa20e32-cd72-4519-ad9a-e6172089f660",
            ["ConnectionStrings:DefaultConnection"] = "Host=127.0.0.1;Database=app;Username=app",
            ["ConnectionStrings:FirstCaseOriginalDraftMeter"] = $"Host={Alias};Database=meter;Username=meter;SSL Mode=VerifyFull",
            ["FirstCaseOriginalDraftMeter:TlsHost"] = Alias,
            ["FirstCaseOriginalDraftMeter:TlsPort"] = "5432",
            ["FirstCaseOriginalDraftMeter:TlsRootCertificatePath"] = caPath,
            ["FirstCaseOriginalDraftMeter:TlsRootCertificateSha256"] = caHash,
        };
        foreach (var (key, value) in overrides) values[key] = value;
        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }
}
