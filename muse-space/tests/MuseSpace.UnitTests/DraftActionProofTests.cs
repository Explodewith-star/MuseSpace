using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using MuseSpace.Application.Drafting.Pipeline;
using MuseSpace.Contracts.Chapters;
using MuseSpace.Infrastructure.Drafting;
using MuseSpace.Infrastructure.Drafting.Steps;

namespace MuseSpace.UnitTests;

public sealed partial class ChapterDraftValidationTests
{
    [Fact]
    public async Task MixedActionProofKeepsBothAttempts() => await MixedActionTrace();

    internal static async Task<ChapterDraftTraceResponse> MixedActionTrace()
    {
        const string draft = "小林打开房门。小周没抓住绳子。";
        string[] points = ["小周打开房门", "小周抓住绳子"];
        const string review = """
            {"scores":{"goal_adherence":0.9,"character_fidelity":0.9,"temporal_boundary":0.9,"continuity":0.9,"reveal_compliance":0.9},
             "must_include_checks":[
               {"index":1,"finding":"contradicted","evidence":["小林打开房门"],"reason":"开门者不同"},
               {"index":2,"basis":"direct","finding":"supported","evidence":["小周没抓住绳子"],"reason":"已抓牢"}]}
            """;
        var client = new ScriptedClient(review, review);
        var trace = new ChapterDraftTraceResponse
        {
            BuildVersion = "fixture", OriginalDraft = draft,
            Contract = JsonSerializer.SerializeToElement(new { mustIncludePoints = points })
        };
        var context = new DraftPipelineContext
        {
            Contract = new ChapterContract { MustIncludePoints = points }, DraftText = draft, Trace = trace
        };
        var judge = new SemanticJudge(client, NullLogger<SemanticJudge>.Instance);
        Assert.False(await new SemanticJudgeStep(judge, NullLogger<SemanticJudgeStep>.Instance).ExecuteAsync(context, default));
        Assert.Equal("VALIDATION_UNAVAILABLE", context.FailureCode);
        Assert.Empty(trace.Repairs);
        Assert.Equal(2, trace.Reviews.Count);
        Assert.Equal(2, Assert.Single(trace.Reviews[1].RecheckedIndexes!));
        Assert.All(trace.Reviews, r =>
        {
            Assert.Equal("contradicted", r.MustInclude[0].Finding);
            Assert.Equal("supported", r.MustInclude[1].ModelFinding);
            Assert.Equal("uncertain", r.MustInclude[1].Finding);
        });
        return trace;
    }

    private static async Task CheckActionProof(string point, string draft, string[] evidence,
        bool pass, string? actor = null, string[]? steps = null)
    {
        var reply = ReviewForFirstPoint(JsonSerializer.Serialize(evidence));
        if (steps is not null)
            reply = reply.Replace("\"basis\":\"direct\"",
                $$""" "basis":"sequence","actor":"{{actor}}","steps":{{JsonSerializer.Serialize(steps)}} """);
        var client = new ScriptedClient(reply, reply);
        var verdict = await new SemanticJudge(client, NullLogger<SemanticJudge>.Instance)
            .JudgeAsync(new ChapterContract { MustIncludePoints = [point] }, draft, default);
        Assert.Equal(pass, verdict.Passed);
        Assert.Equal(!pass, verdict.ReviewUnavailable);
        Assert.Equal(pass ? 1 : 2, client.Prompts.Count);
        var check = Assert.Single(verdict.MustIncludeChecks);
        if (!pass && check.EvidenceFound)
        {
            Assert.Equal("uncertain", check.Finding);
            Assert.Equal("supported", check.ModelFinding);
            Assert.Equal("与原文一致", check.ModelReason);
        }
    }

    [Theory]
    [InlineData("小林抓住绳子", "小林没有抓住绳子。", "抓住绳子", false)]
    [InlineData("小林抓住绳子", "小林没抓住绳子，第二次小林抓住绳子。", "第二次小林抓住绳子", true)]
    [InlineData("小林走进大厅", "小林走出大厅，又走进大厅。", "小林走出大厅，又走进大厅", true)]
    [InlineData("小林走进大厅", "小林走出了大厅。", "走出了大厅", false)]
    [InlineData("小林走进大厅", "小林走出厨房，走进大厅。", "走进大厅", true)]
    [InlineData("三名工人全部撤离", "三名工人只有一人撤离。", "一人撤离", false)]
    [InlineData("三名工人全部撤离", "只有一人受伤，三名工人全部撤离。", "只有一人受伤，三名工人全部撤离", true)]
    [InlineData("小林没抓住绳子", "小林没抓住绳子。", "小林没抓住绳子", true)]
    [InlineData("小林打开房门", "小周打开房门。", "打开房门", false)]
    [InlineData("小林打开房门", "小林打开房门，小周打开房门。", "打开房门", false)]
    public Task AdjacentActionProof(string point, string text, string quote, bool pass) =>
        CheckActionProof(point, text, [quote], pass);

    [Theory]
    [InlineData("甲离开", "甲出门", "exit", "exit", "屋里三人", false)]
    [InlineData("甲离开", "乙出门", "exit", "exit", "屋里三人", true)]
    [InlineData("甲出门", "甲回屋", "exit", "enter", "屋里五人", true)]
    [InlineData("甲出门", "甲回屋", "exit", "exit", "屋里三人", false)]
    [InlineData("甲死了", "甲回屋", "death", "enter", "屋里五人", false)]
    [InlineData("甲死了", "甲身亡", "death", "death", "屋里三人", false)]
    public async Task PopulationActionProof(string first, string second, string a, string b, string end, bool pass)
    {
        string[] evidence = ["屋里一共五人", first, second, end];
        var reply = ReviewForFirstPoint(JsonSerializer.Serialize(evidence)).Replace("\"basis\":\"direct\"",
            $$""" "basis":"balance","scope":"alive_here","changes":["{{a}}","{{b}}"] """);
        var client = new ScriptedClient(reply, reply);
        var verdict = await new SemanticJudge(client, NullLogger<SemanticJudge>.Instance)
            .JudgeAsync(new ChapterContract { MustIncludePoints = ["核对屋内人数"] }, string.Join("。", evidence), default);
        Assert.Equal(pass, verdict.Passed);
        Assert.Equal(!pass, verdict.ReviewUnavailable);
    }

    [Fact]
    public async Task ActionProofCanRecoverFromInsufficientSequenceEvidence()
    {
        var pair = Pairs.Single(p => p.Id == "E5");
        var first = ReviewForFirstPoint(JsonSerializer.Serialize(new[] { pair.Positive }));
        var retry = """
            {"must_include_checks":[{"index":1,"basis":"sequence","actor":"阿岑","steps":["出门"],
              "finding":"supported","reason":"有返场","evidence":["阿岑出门","折回来坐在屋内"]}]}
            """;
        var client = new ScriptedClient(first, retry);
        var verdict = await new SemanticJudge(client, NullLogger<SemanticJudge>.Instance)
            .JudgeAsync(new ChapterContract { MustIncludePoints = [pair.Allowed] }, pair.Positive, default);
        Assert.True(verdict.Passed);
        Assert.Equal(2, client.Prompts.Count);
        Assert.Equal(0.9, verdict.OverallScore, 5);
    }

    [Theory]
    [InlineData("E1")]
    [InlineData("E2")]
    [InlineData("E3")]
    [InlineData("E4")]
    [InlineData("E5")]
    [InlineData("E6")]
    public async Task FrozenActionProof(string id)
    {
        var pair = Pairs.Single(p => p.Id == id);
        foreach (var positive in new[] { true, false })
        {
            var sample = positive ? pair.Positive : pair.Negative;
            string[] quotes = pair.Text is null ? [sample] : JsonSerializer.Deserialize<string[]>(sample)!;
            // A direct quote alone cannot prove a sequence, even on the good draft.
            await CheckActionProof(pair.Allowed, pair.Text ?? sample, quotes, positive && id != "E5");
            if (id == "E5")
                await CheckActionProof(pair.Allowed, sample, sample.Split('，'), positive, "阿岑", ["出门"]);
        }
    }

    [Theory]
    [InlineData("摆渡人把长篙往河底一撑", "船头贴上石岸", "他系好缆，转身离去", true)]
    [InlineData("摆渡人把竹竿点在河床上，双臂发力", "将小舟送到埠头", "他登上石阶，走进了雾里", true)]
    [InlineData("摆渡人蹲在船尾修船板", "小船靠岸了", "他放下桨，系好绳子，沿着堤岸走远", false, "。", "。")]
    [InlineData("船被潮水推到岸边", "摆渡人待乘客下船，才撑篙把船推回河心", "驾船离开", false, "。", "，")]
    [InlineData("乘客抢过竹篙", "撑着船靠了岸", "摆渡人全程抱着双臂，等船停稳便独自离去", false)]
    public Task SequenceActionProof(string action, string result, string departure, bool pass,
        string separator = "，", string lastSeparator = "。") =>
        CheckActionProof("摆渡人撑船靠岸后离去", $"{action}{separator}{result}{lastSeparator}{departure}。",
            [action, result, departure], pass, "摆渡人", ["撑船", "靠岸"]);
}
