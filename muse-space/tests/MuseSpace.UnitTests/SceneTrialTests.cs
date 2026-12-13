using MuseSpace.Infrastructure.Drafting;

namespace MuseSpace.UnitTests;

public sealed class SceneTrialTests
{
    private static readonly SceneTrialSource Source = new("trial", "room", null,
        "两人尚不知道寄件人。\r\n封口必须完整。", new(["林岚", "周南"], ["林岚", "周南"], ["林岚", "周南"],
            [4], [new("exit", "周南", 4, SceneMove.Exit, []),
                  new("check", "周南", null, SceneMove.Outside, ["exit"]),
                  new("back", "周南", 4, SceneMove.Enter, ["check"]),
                  new("choose", "周南", null, SceneMove.Inside, ["back"])], "check", "choose"),
        new Dictionary<string, SceneInstruction> { ["exit"] = new("走出值班室", "走出", "值班室"), ["check"] = new("在门外倾听"),
            ["back"] = new("回到值班室", "回到", "值班室"), ["choose"] = new("作出选择") }, 851);

    private const string Plan = """
        {
          "motives":[{"actor":"林岚","want":"保持原样","risk":"受到质疑"},
                     {"actor":"周南","want":"查明来历","risk":"耽误交班"}],
          "beats":[
            {"steps":[{"id":"exit"},{"id":"check","result":"门外听不清屋内的话"}],"completedPoints":[]},
            {"steps":[{"id":"back"},{"id":"choose","basedOn":"check","decision":"留在屋内当面核对","cost":"推迟离开"}],"completedPoints":[4]}
          ],
          "finalCast":["林岚","周南"]
        }
        """;

    private static Task<ScenePlanReview?> Accept(SceneWritingInput input, CancellationToken token) =>
        Task.FromResult<ScenePlanReview?>(new(PlanFinding.Supported, PlanFinding.Supported, PlanFinding.Supported,
            "模拟已审核的输入，仅用于测试写手交接。"));

    [Theory]
    [InlineData("\"exit\"", "\"back\"", "duplicate:back")]
    [InlineData("\"id\":\"back\"", "\"id\":\"back\",\"actor\":\"林岚\"", "format")]
    [InlineData("\"id\":\"exit\"", "\"id\":\"exit\",\"id\":\"exit\"", "format")]
    [InlineData("\"id\":\"exit\"", "\"id\":\"exit\",\"result\":\"伪造结果\"", "unexpected-detail")]
    [InlineData("门外听不清屋内的话", " ", "decision-source")]
    [InlineData("推迟离开", "", "missing-stakes")]
    [InlineData("[4]", "[]", "beat:2")]
    [InlineData("\"林岚\",\"周南\"", "\"林岚\"", "ending")]
    [InlineData("受到质疑", " ", "motives")]
    [InlineData("\"actor\":\"林岚\"", "\"actor\":\"周南\"", "motives")]
    [InlineData("{\"id\":\"exit\"}", "null", "format")]
    [InlineData("[{\"id\":\"exit\"},{\"id\":\"check\",\"result\":\"门外听不清屋内的话\"}]", "null", "format")]
    [InlineData("\"steps\":[", "\"steps\":null,\"unused\":[", "format")]
    [InlineData("\"beats\"", "\"parts\"", "format")]
    public async Task BadPlanNeverCallsWriter(string old, string replacement, string error)
    {
        var result = await SceneTrial.RunAsync(Source, Plan.Replace(old, replacement),
            (_, _) => throw new InvalidOperationException("Unexpected review"),
            (_, _) => throw new InvalidOperationException("Unexpected writer call"));
        Assert.Contains(error, result.Errors);
        Assert.Null(result.Draft);
    }

    [Fact]
    public async Task ApprovedBriefSurvivesButOnlyActualTextCountsAsEvidence()
    {
        var calls = 0;
        var result = await SceneTrial.RunAsync(Source, Plan, Accept, (input, _) =>
        {
            calls++;
            Assert.Equal(Source.Brief, input.Brief);
            Assert.Equal(new[] { 426, 425 }, input.Beats.Select(b => b.TargetCharacters));
            Assert.Equal("回到值班室", input.Beats[1].Steps[0].Instruction);
            Assert.Equal("周南", input.Beats[1].Steps[0].Actor);
            Assert.Equal(4, input.Beats[1].Steps[0].Point);
            Assert.Equal("推迟离开", input.Beats[1].Steps[1].Proposal.Cost);
            return Task.FromResult("周南走出值班室。");
        });
        Assert.Equal(1, calls);
        Assert.Empty(result.Errors);
        var draft = Assert.IsType<SceneDraft>(result.Draft);
        var doc = draft.Evidence;
        Assert.Equal(4, draft.Pending.Length);
        var statuses = draft.CheckActions(new Dictionary<string, Citation>
        {
            ["exit"] = new(doc.Version, 1, "周南走出值班室。"),
            ["back"] = new(doc.Version, 1, "周南回到值班室。")
        });
        Assert.Equal(ActionEvidence.Supported, statuses["exit"]);
        Assert.Equal(ActionEvidence.Unverified, statuses["back"]);
        Assert.Equal(ActionEvidence.Unverified, statuses["choose"]);
        Assert.Equal(ActionEvidence.Unverified, statuses["check"]);
        Assert.True(doc.TryBind(new(doc.Version, 1, "周南走出值班室。"), out _));
        Assert.False(doc.TryBind(new(doc.Version, 1, "回到值班室"), out _));
        Assert.Equal("empty extraction", NarrativeEvidence.Inspect(doc, []).Unverified);
    }

    [Fact]
    public async Task RepeatedActionNeedsTwoSeparateCitationsFromThisVersion()
    {
        var result = await SceneTrial.RunAsync(Source, Plan, Accept, (_, _) => Task.FromResult("周南走出值班室。"));
        var draft = Assert.IsType<SceneDraft>(result.Draft);
        var twice = draft with { Pending = [draft.Pending[0], draft.Pending[0] with { Id = "again" }] };
        var quote = new Citation(draft.Evidence.Version, 1, "周南走出值班室。");
        var citations = new Dictionary<string, Citation> { ["exit"] = quote, ["again"] = quote };
        Assert.All(twice.CheckActions(citations).Values, v => Assert.Equal(ActionEvidence.Ambiguous, v));
        citations["again"] = quote with { Version = quote.Version with { Chapter = "other" } };
        var status = twice.CheckActions(citations);
        Assert.Equal(ActionEvidence.Supported, status["exit"]);
        Assert.Equal(ActionEvidence.Unverified, status["again"]);
    }

    [Fact]
    public async Task MissingInstructionsStopBeforeWriting()
    {
        var result = await SceneTrial.RunAsync(Source with { Instructions = new Dictionary<string, SceneInstruction>() },
            Plan, Accept, (_, _) => throw new InvalidOperationException());
        Assert.Contains("source", result.Errors);
    }

    [Fact]
    public async Task CancellationAndEmptyWritingCannotSupplyEvidence()
    {
        var empty = await SceneTrial.RunAsync(Source, Plan, Accept, (_, _) => Task.FromResult(" "));
        Assert.Contains("empty-draft", empty.Errors);
        Assert.Null(empty.Draft);
        using var stop = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => SceneTrial.RunAsync(Source, Plan, Accept, (_, _) =>
        {
            stop.Cancel();
            return Task.FromResult("周南回到值班室。");
        }, stop.Token));
    }

    [Theory]
    [InlineData(null, "review-pending")]
    [InlineData(" ", "review-pending")]
    [InlineData("unknown", "review:observation")]
    [InlineData("unsupported", "review:outcome")]
    [InlineData("no-stakes", "review:cost")]
    public async Task MissingOrNegativeReviewCannotReachWriter(string? reason, string error)
    {
        ScenePlanReview? review = reason is null ? null : new(
            reason == "unknown" ? PlanFinding.Pending : PlanFinding.Supported,
            reason == "unsupported" ? PlanFinding.Rejected : PlanFinding.Supported,
            reason == "no-stakes" ? PlanFinding.Rejected : PlanFinding.Supported, reason);
        var result = await SceneTrial.RunAsync(Source, Plan, (_, _) => Task.FromResult(review),
            (_, _) => throw new InvalidOperationException("Unexpected writer call"));
        Assert.Contains(error, result.Errors);
        Assert.Null(result.Draft);
    }

    [Fact]
    public async Task ReviewSeesExactlyTheInputThatReachesWriter()
    {
        SceneWritingInput? reviewed = null;
        var result = await SceneTrial.RunAsync(Source, Plan, (input, token) =>
        {
            reviewed = input;
            return Accept(input, token);
        }, (input, _) =>
        {
            Assert.Same(reviewed, input);
            return Task.FromResult("周南走出值班室。");
        });
        Assert.NotNull(result.Draft);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task ReplayRejectedPlansWithRecordedEditorialFindings(int index)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "EvidenceScenePlans.json");
        using var data = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(path));
        var item = data.RootElement.GetProperty("cases")[index];
        var contract = new SceneOutlineContract(["林岚", "周南"], ["周南"], ["林岚", "周南"], [1, 2, 3, 4, 5],
            [new("open", "林岚", 2, SceneMove.Enter, []), new("alias", "林岚", 1, SceneMove.Inside, ["open"]),
             new("miss", "周南", 3, SceneMove.Inside, ["open"]), new("catch", "周南", 3, SceneMove.Inside, ["miss"]),
             new("notice", "林岚", 5, SceneMove.Inside, ["catch"]), new("leave", "周南", 4, SceneMove.Exit, ["notice"]),
             new("check", "周南", null, SceneMove.Outside, ["leave"]), new("return", "周南", 4, SceneMove.Enter, ["check"]),
             new("choose", "周南", null, SceneMove.Inside, ["return"])], "check", "choose");
        var source = new SceneTrialSource("trial", "synthetic", null, data.RootElement.GetProperty("brief").GetString()!,
            contract, new Dictionary<string, SceneInstruction>
            {
                ["open"] = new("打开木门进屋", "打开", "木门"), ["alias"] = new("点明又名青禾"),
                ["miss"] = new("第一次伸手没接住铜铃"), ["catch"] = new("铃落地前第二次伸手接住同一只铜铃", "接住", "铜铃"),
                ["notice"] = new("发现蓝蜡上的新鲜指印，封口完整"), ["leave"] = new("走出值班室", "走出", "值班室"),
                ["check"] = new("在门外实际检验"), ["return"] = new("回到值班室并让林岚了解结果", "回到", "值班室"),
                ["choose"] = new("基于检验作出处置，两人都留在屋内，封口完整")
            }, 850);

        // The rejection is a recorded judgment. This tests enforcement, not automatic semantic inference.
        var verdict = new ScenePlanReview(PlanFinding.Rejected, PlanFinding.Rejected, PlanFinding.Rejected,
            item.GetProperty("reason").GetString()!);
        var result = await SceneTrial.RunAsync(source, item.GetProperty("plan").GetRawText(), (input, _) =>
        {
            Assert.Contains("指印", input.Beats[1].Steps[2].Proposal.Result);
            return Task.FromResult<ScenePlanReview?>(verdict);
        }, (_, _) => throw new InvalidOperationException("Unexpected writer call"));
        Assert.Equal(verdict, result.Review);
        Assert.Equal(new[] { "review:observation", "review:outcome", "review:cost" }, result.Errors.ToArray());
        Assert.Null(result.Draft);
    }
}
