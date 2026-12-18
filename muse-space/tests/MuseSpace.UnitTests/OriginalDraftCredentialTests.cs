using Microsoft.Extensions.Configuration;
using MuseSpace.Infrastructure.Llm;

namespace MuseSpace.UnitTests;

public class OriginalDraftCredentialTests
{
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

    private static IConfiguration Configuration(Dictionary<string, string?> overrides)
    {
        var values = new Dictionary<string, string?> {
            ["DeepSeek:FirstCaseOriginalDraftModelName"] = "first-draft-fixture",
            ["FirstCaseOriginalDraftMeter:RouteProofSha256"] = new string('a', 64),
            ["FirstCaseOriginalDraftMeter:StorageId"] = "bafdcfc0-f128-459a-8ee3-aa407aa4407a",
            ["FirstCaseOriginalDraftMeter:BatchId"] = "ffa20e32-cd72-4519-ad9a-e6172089f660",
            ["ConnectionStrings:DefaultConnection"] = "Host=127.0.0.1;Database=app;Username=app",
            ["ConnectionStrings:FirstCaseOriginalDraftMeter"] = "Host=127.0.0.1;Database=meter;Username=meter;SSL Mode=VerifyFull",
        };
        foreach (var (key, value) in overrides) values[key] = value;
        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }
}
