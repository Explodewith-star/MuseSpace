using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using MuseSpace.Application.Drafting.Pipeline;
using MuseSpace.Infrastructure.Drafting;

namespace MuseSpace.UnitTests;

public sealed partial class ChapterDraftValidationTests
{
    [Theory]
    [InlineData("杜青推上木门，扣好门闩。", "杜青推上木门", false)]
    [InlineData("杜青关上了木门。", "杜青关上了木门", false)]
    [InlineData("沈云推开木门。", "沈云推开木门", false)]
    [InlineData("沈云把手压上木门，用力一推。", "把手压上木门，用力一推", false)]
    [InlineData("杜青没有推开木门。", "推开木门", false)]
    [InlineData("杜青推开了走廊尽头的木门。", "杜青推开了走廊尽头的木门", true)]
    [InlineData("杜青又名云松。云松拉开木门。", "云松拉开木门", true)]
    [InlineData("杜青关上木门。杜青重新打开木门。", "杜青重新打开木门", true)]
    public Task ProductOpeningNeedsDirectionAndActor(string text, string evidence, bool pass) =>
        CheckActionProof("杜青打开木门", text, [evidence], pass);

    [Theory]
    [InlineData("最后屋里只有她一个人", "contradicted", false)]
    [InlineData("最后屋里只有她一个人", "supported", null)]
    [InlineData("最后屋里只有她一个人", "uncertain", null)]
    [InlineData("无法定位的反证", "contradicted", null)]
    public async Task ProductFinalCounterexampleIsSeparateFromIncompleteLedger(string quote, string finding, bool? met)
    {
        var raw = ReviewForFirstPoint(JsonSerializer.Serialize(new[] { quote }))
            .Replace("supported", finding).Replace("\"direct\"", "\"balance\"");
        var client = new ScriptedClient(raw, raw);
        var verdict = await new SemanticJudge(client, NullLogger<SemanticJudge>.Instance)
            .JudgeAsync(new ChapterContract { MustIncludePoints = ["小陈走出屋后返回，最后屋里仍只有小陈和小何两人"] },
                "小陈出门。最后屋里只有她一个人。", default);
        Assert.Equal(met, Assert.Single(verdict.MustIncludeChecks).Met);
        Assert.Equal(met is null, verdict.ReviewUnavailable);
        Assert.False(verdict.Passed);
    }

    [Fact]
    public async Task ProductEarlierCountAloneCannotTriggerRepair()
    {
        var raw = ReviewForFirstPoint("""["屋里只剩一人"]""")
            .Replace("supported", "contradicted").Replace("\"direct\"", "\"balance\"");
        var verdict = await new SemanticJudge(new ScriptedClient(raw, raw), NullLogger<SemanticJudge>.Instance)
            .JudgeAsync(new ChapterContract { MustIncludePoints = ["小陈走出屋后返回，最后屋里仍只有小陈和小何两人"] },
                "小陈出门。屋里只剩一人。\n后来小陈回来。\n屋里只剩两人。", default);
        Assert.True(verdict.ReviewUnavailable);
    }

    [Theory]
    [InlineData("屋内两人", "最后屋里两人", true)]
    [InlineData("屋内三人", "最后屋里三人", false)]
    public async Task ProductBalancedCountMustMeetPlan(string start, string end, bool pass)
    {
        string[] quotes = [start, "小陈出门", "小陈回屋", end];
        var raw = ReviewForFirstPoint(JsonSerializer.Serialize(quotes)).Replace("\"basis\":\"direct\"",
            """ "basis":"balance","scope":"alive_here","changes":["exit","enter"] """);
        var client = new ScriptedClient(raw, raw);
        var verdict = await new SemanticJudge(client, NullLogger<SemanticJudge>.Instance)
            .JudgeAsync(new ChapterContract { MustIncludePoints = ["小陈走出屋后返回，最后屋里仍只有小陈和小何两人"] },
                string.Join("。", quotes), default);
        Assert.Equal(pass, verdict.Passed);
        Assert.All(client.Prompts, p => Assert.Contains("第 1 项必须使用 basis=balance", p));
    }

    [Theory]
    [InlineData("小陈接住了球", "伸手没接住", true)]
    [InlineData("伸手没接住", "小陈接住了球", false)]
    [InlineData("小陈接住了球", "", false)]
    [InlineData("小陈也没有接住球", "伸手没接住", false)]
    public async Task ProductRepeatedAttemptsNeedOrderedProof(string second, string first, bool pass)
    {
        var raw = ReviewForFirstPoint(JsonSerializer.Serialize(new[] { first, second }.Where(x => x != "")));
        var client = new ScriptedClient(raw, raw);
        var verdict = await new SemanticJudge(client, NullLogger<SemanticJudge>.Instance)
            .JudgeAsync(new ChapterContract { MustIncludePoints = ["小陈第一次伸手没接住球，第二次接住了球"] },
                "小陈伸手没接住。小陈接住了球。小陈也没有接住球。", default);
        Assert.Equal(pass, verdict.Passed);
        Assert.All(client.Prompts, p => Assert.Contains("第 1 项使用 basis=direct", p));
    }
}
