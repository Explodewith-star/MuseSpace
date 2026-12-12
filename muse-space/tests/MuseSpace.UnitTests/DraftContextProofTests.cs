using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using MuseSpace.Application.Drafting.Pipeline;
using MuseSpace.Infrastructure.Drafting;

namespace MuseSpace.UnitTests;

public sealed partial class ChapterDraftValidationTests
{
    [Theory]
    [InlineData("林岚又名青禾。青禾打开木门。", "青禾打开木门", true)]
    [InlineData("林岚并非青禾。青禾打开木门。", "青禾打开木门", false)]
    [InlineData("林岚又名青禾。周南也叫青禾。青禾打开木门。", "青禾打开木门", false)]
    [InlineData("林岚又名青禾。青禾没打开木门。", "打开木门", false)]
    [InlineData("林岚伸出手，打开木门。", "打开木门", true)]
    [InlineData("周南伸出手，打开木门。", "打开木门", false)]
    [InlineData("林岚伸出手，周南打开木门。", "林岚伸出手，周南打开木门", false)]
    [InlineData("周南伸出手，林岚打开木门。", "周南伸出手，林岚打开木门", true)]
    [InlineData("林岚打开木门。其实，林岚并没有打开木门。", "林岚打开木门", false)]
    [InlineData("林岚打开木门。其实，林岚并没有打开铁门。", "林岚打开木门", true)]
    [InlineData("林岚打开木门。\n不，打开木门的是周南。", "林岚打开木门", false)]
    [InlineData("林岚打开木门。\n不，打开铁门的是周南。", "林岚打开木门", true)]
    [InlineData("林岚打开木门。那只是她的想象。", "林岚打开木门", false)]
    [InlineData("林岚打开木门。那只是她的习惯。", "林岚打开木门", true)]
    [InlineData("林岚没打开木门，后来林岚打开了木门。", "林岚没打开木门，后来林岚打开了木门", true)]
    [InlineData("林岚的弟弟打开木门。", "林岚的弟弟打开木门", false)]
    [InlineData("林岚轻轻打开木门。", "林岚轻轻打开木门", true)]
    [InlineData("林岚打开木门。第二天，林岚没打开木门。", "林岚打开木门", true)]
    public Task ContextualActionProof(string text, string quote, bool pass) =>
        CheckActionProof("林岚打开木门", text, [quote], pass);

    [Theory]
    [InlineData("周南打开木门。周南又名林岚。", "周南打开木门", false)]
    [InlineData("林岚又名青禾。青禾打开木门。", "林岚又名青禾。青禾打开木门", true)]
    [InlineData("林岚又名青禾。青禾轻轻打开木门。", "青禾轻轻打开木门", true)]
    [InlineData("林岚没有打开那扇木门。", "打开那扇木门", false)]
    [InlineData("林岚打开木门。那只是她的想象。", "林岚打开木门。那只是她的想象。", false)]
    [InlineData("林岚打开木门。不，打开木门的是周南。", "林岚打开木门。不，打开木门的是周南", false)]
    [InlineData("林岚推开窗，周南打开木门。", "打开木门", false)]
    [InlineData("林岚一度没打开木门。林岚打开木门。", "林岚打开木门", true)]
    [InlineData("林岚又名青禾。青禾的弟弟打开木门。", "青禾的弟弟打开木门", false)]
    [InlineData("林岚真的打开木门。", "林岚真的打开木门", true)]
    public Task ContextualQuoteBoundary(string text, string quote, bool pass) =>
        CheckActionProof("林岚打开木门", text, [quote], pass);

    [Theory]
    [InlineData("林岚没有打开木门。", "打开", false)]
    [InlineData("林岚打开木门。", "打开", true)]
    [InlineData("林岚又名青禾。青禾打开木门。其实，青禾没打开木门。", "青禾打开木门", false)]
    [InlineData("周南替林岚打开木门。", "周南替林岚打开木门", false)]
    [InlineData("林岚替周南打开木门。", "林岚替周南打开木门", true)]
    public Task ContextualActorBoundary(string text, string quote, bool pass) =>
        CheckActionProof("林岚打开木门", text, [quote], pass);

    [Fact]
    public async Task ContextualRetryCanSupplyASeparateSuccessfulAttempt()
    {
        const string text = "林岚没打开木门。她又试了一次。林岚打开了木门。";
        var first = ReviewForFirstPoint("""["林岚没打开木门"]""");
        const string second = """
            {"must_include_checks":[{"index":1,"basis":"direct","finding":"supported",
              "reason":"第二次成功","evidence":["林岚打开了木门"]}]}
            """;
        var client = new ScriptedClient(first, second);
        var verdict = await new SemanticJudge(client, NullLogger<SemanticJudge>.Instance)
            .JudgeAsync(new ChapterContract { MustIncludePoints = ["林岚打开木门"] }, text, default);
        Assert.True(verdict.Passed);
        Assert.Equal(2, client.Prompts.Count);
        Assert.Equal("林岚打开了木门", Assert.Single(verdict.MustIncludeChecks).Evidence);
    }

    [Theory]
    [InlineData("林岚又名青禾。", "青禾出门", "", "屋里三人", false)]
    [InlineData("林岚并非青禾。", "青禾出门", "", "屋里三人", true)]
    [InlineData("", "周南出门", "林岚又回屋。", "屋里三人", false)]
    [InlineData("", "周南出门", "林岚没有回屋。", "屋里三人", true)]
    [InlineData("", "周南出门", "林岚又回屋。", "全组五人", true)]
    [InlineData("", "周南出门", "林岚身亡。", "全组五人", false)]
    public async Task ContextualPopulationProof(string intro, string second, string gap, string end, bool pass)
    {
        var scope = end.StartsWith("全组", StringComparison.Ordinal) ? "alive" : "alive_here";
        string[] quotes = ["屋里一共五人", "林岚离开", second, end];
        var text = intro + string.Join("。", quotes.Take(3)) + "。" + gap + end + "。";
        var reply = ReviewForFirstPoint(JsonSerializer.Serialize(quotes)).Replace("\"basis\":\"direct\"",
            $$""" "basis":"balance","scope":"{{scope}}","changes":["exit","exit"] """);
        var verdict = await new SemanticJudge(new ScriptedClient(reply, reply), NullLogger<SemanticJudge>.Instance)
            .JudgeAsync(new ChapterContract { MustIncludePoints = ["核对人数"] }, text, default);
        Assert.Equal(pass, verdict.Passed);
        Assert.Equal(!pass, verdict.ReviewUnavailable);
    }
}
