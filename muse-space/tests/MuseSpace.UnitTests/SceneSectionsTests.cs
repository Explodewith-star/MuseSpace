using System.Text.Json;
using MuseSpace.Infrastructure.Drafting;

namespace MuseSpace.UnitTests;

public sealed class SceneSectionsTests
{
    private static readonly SceneWritingInput Input = new("两人是姐妹。\n院内有口井。", [],
        [new(10, [new("姐姐", "推门。", 1, new("go"))]),
         new(10, [new("妹妹", "提水。", 2, new("lift", Result: "桶里有水。")),
                  new("姐姐", "决定。", 3, new("decide", BasedOn:"lift", Decision:"洗衣。", Cost:"费时。"))])], []);
    private static readonly string Version = SceneDisclosureLayout.Revision(Input);
    private static readonly SceneDisclosure[] Facts = [new("两人是姐妹。", "go")];
    private const string First = "姐妹二人站着。姐姐推门。";
    private const string Last = "妹妹提水。姐姐决定洗衣。";
    private int calls;
    private int checks;
    private readonly CancellationTokenSource cancel = new();

    private Task<SectionResult> Run(string first = First, string last = Last, int min = 10, int max = 40,
        string version = "", string? fail = null) =>
        SceneSections.WriteAsync(Input, version == "" ? Version : version, Facts, min, max,
            (system, prompt, _) =>
            {
                Assert.Equal(SceneSections.Writer, system);
                Assert.Contains("院内有口井", prompt);
                if (++calls == 1)
                {
                    Assert.Contains("两人是姐妹", prompt);
                    Assert.DoesNotContain("提水", prompt);
                    Assert.DoesNotContain("洗衣", prompt);
                    Assert.DoesNotContain("费时", prompt);
                    if (fail == "cancel-write") cancel.Cancel();
                    return Task.FromResult(first);
                }
                Assert.Contains(first, prompt);
                Assert.DoesNotContain("让读者读出", prompt);
                Assert.Contains("桶里有水", prompt);
                Assert.Contains("洗衣", prompt);
                Assert.Contains("费时", prompt);
                return Task.FromResult(last);
            },
            (system, prompt, _) =>
            {
                Assert.Equal(SceneReader.Prompt, system);
                var initial = ++checks == 1;
                if (!initial) Assert.DoesNotContain(First, prompt);
                if (fail == "cancel-read") cancel.Cancel();
                if (fail == "format") return Task.FromResult("{}");
                string[] quotes = initial ? ["姐妹二人", "姐姐推门"] : ["妹妹提水", "姐姐决定洗衣"];
                if (!initial && fail == "order") Array.Reverse(quotes);
                if (!initial && fail == "stale") quotes[0] = "姐姐推门";
                Assert.Equal(initial, prompt.Contains("early-choice"));
                if (initial) Assert.DoesNotContain("洗衣", prompt.Split('\n')[0]);
                var items = quotes.Select((quote, i) => new { id="g" + i,
                    signal=fail == "missing" && i == 0 ? "Missing" : "Shown",
                    paragraph=1, quote, reason="模拟取证" }).ToList();
                if (initial)
                    items.Add(new { id="early-choice", signal=fail == "decided" ? "Shown" : "Missing",
                        paragraph=1, quote=fail == "decided" ? "我决定洗衣" : "姐姐推门", reason="模拟取证" });
                return Task.FromResult(JsonSerializer.Serialize(new {items}));
            }, cancel.Token);

    [Theory]
    [InlineData("red")]
    [InlineData("clean")]
    public async Task RealBoundInputStopsAtUnprovenOpening(string branch)
    {
        var story = JsonSerializer.Deserialize<SceneChoiceTests.Story>(
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "EvidenceUmbrella.json")),
            new JsonSerializerOptions { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } })!;
        var revision = SceneChoice.Revision(story.Source, story.Design);
        var draft = await SceneTrial.RunBoundAsync(story.Source, story.Design,
            [new(revision, story.Design.Fork.Question, branch, DesignStatus.Confirmed)],
            (_, _) => Task.FromResult<ScenePlanReview?>(new ScenePlanReview(
                PlanFinding.Supported, PlanFinding.Supported, PlanFinding.Supported, "模拟")),
            async (input, ct) =>
            {
                var lines = input.Brief.Split('\n');
                var result = await SceneSections.WriteAsync(input, SceneDisclosureLayout.Revision(input),
                    [new(lines[0], "raise"), new(lines[1], "raise"), new(lines[2], "raise"),
                     new(lines[3], "raise"), new(lines[4], "front"), new(lines[5], "front")],
                    700, 1000, (_, prompt, _) =>
                    {
                        calls++;
                        Assert.Contains(lines[0], prompt);
                        Assert.Contains(lines[1], prompt);
                        Assert.Contains(lines[2], prompt);
                        Assert.Contains(lines[3], prompt);
                        Assert.DoesNotContain(lines[4], prompt);
                        Assert.DoesNotContain("白布", prompt);
                        Assert.DoesNotContain("浇花壶", prompt);
                        Assert.DoesNotContain(story.Design.Fork.First.Observation, prompt);
                        Assert.DoesNotContain(story.Design.Fork.Second.Observation, prompt);
                        return Task.FromResult("她看着样伞。");
                    }, (_, _, _) => Task.FromResult("{\"items\":[]}"), ct, releases: [new(lines[6], "front", "本段已经写出了样伞淋水后白布的颜色结果，包括没有染色。")]);
                Assert.Equal("coverage", result.Stop);
                return result.Text ?? "";
            });
        Assert.Null(draft.Draft);
        Assert.Contains("empty-draft", draft.Errors);
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData("Shown", 1)]
    [InlineData("Implied", 1)]
    [InlineData("Unsure", 1)]
    [InlineData("Missing", 2)]
    public async Task WithholdSetupAndCheckEarlyOutcomeOnlyBeforeRelease(string signal, int expected)
    {
        var result = await SceneSections.WriteAsync(Input, Version, Facts, 1, 100,
            (_, prompt, _) =>
            {
                Assert.DoesNotContain("取水结果", prompt);
                Assert.Equal(++calls == 2, prompt.Contains("院内有口井"));
                return Task.FromResult(calls == 1 ? First : Last);
            },
            (_, prompt, _) =>
            {
                if (++checks == 2)
                {
                    Assert.DoesNotContain("取水结果", prompt);
                    return Task.FromResult("{}");
                }
                Assert.Contains("取水结果", prompt);
                var items = new[]{
                    new { id="d0", signal, paragraph=1, quote="姐妹二人", reason="模拟" },
                    new { id="g1", signal="Shown", paragraph=1, quote="姐妹二人", reason="模拟" },
                    new { id="g2", signal="Shown", paragraph=1, quote="姐姐推门", reason="模拟" },
                    new { id="early-choice", signal="Missing", paragraph=1, quote="姐姐推门", reason="模拟" }
                };
                return Task.FromResult(JsonSerializer.Serialize(new {items}));
            }, releases: [new("院内有口井。", "lift", "取水结果")]);
        Assert.Equal(expected, checks);
        Assert.Equal(expected, calls);
        Assert.Null(result.Text);
        Assert.Equal(expected == 2, result.Attempts[0].Review!.Clear);
    }

    [Theory]
    [InlineData("两人是姐妹。", "lift", "取水结果")]
    [InlineData("院内有口井。", "wrong", "取水结果")]
    [InlineData("院内有口井。", "lift", "")]
    public async Task InvalidReleaseStopsBeforeWriter(string line, string id, string subject)
    {
        var result = await SceneSections.WriteAsync(Input, Version, Facts, 1, 100,
            (_, _, _) => throw new InvalidOperationException(),
            (_, _, _) => throw new InvalidOperationException(), releases: [new(line, id, subject)]);
        Assert.Null(result.Text);
        Assert.Empty(result.Attempts);
    }

    [Fact]
    public async Task OnlyReviewedPrefixIsCarriedAndJoinedOnce()
    {
        var result = await Run();
        Assert.Null(result.Stop);
        Assert.Equal(First + "\n\n" + Last, result.Text);
        Assert.Equal(2, checks);
        Assert.All(result.Attempts, a => Assert.True(a.Review!.Clear));
        Assert.Equal(result.Attempts[0].Review!.Version.TextHash, result.Attempts[1].Review!.Version.Parent);
    }

    [Theory]
    [InlineData("missing", "unmet", 1)]
    [InlineData("format", "format", 1)]
    [InlineData("stale", "citation:g0", 2)]
    [InlineData("order", "unmet", 2)]
    public async Task FailedReviewDoesNotDeliverOrContinue(string fail, string stop, int attempts)
    {
        var result = await Run(fail: fail);
        Assert.Equal(stop, result.Stop);
        Assert.Null(result.Text);
        Assert.Equal(attempts, result.Attempts.Length);
        Assert.Equal(attempts, calls);
        Assert.Equal(attempts, checks);
    }

    [Theory]
    [InlineData("cancel-read")]
    [InlineData("cancel-write")]
    public async Task NoNextCallAfterCancellation(string fail)
    {
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(fail: fail));
        Assert.Equal(1, calls);
        Assert.Equal(fail == "cancel-read" ? 1 : 0, checks);
    }

    [Fact]
    public async Task RejectBeforeWriting()
    {
        Assert.Equal("disclosure", (await Run(version: "old")).Stop);
        Assert.Equal("limits", (await Run(min: 41)).Stop);
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData("尚未选定", 2)]
    [InlineData("红色", 1)]
    [InlineData("蓝色", 1)]
    [InlineData("已选定其他结果或已选定但没说是哪一个", 1)]
    [InlineData("待核", 1)]
    [InlineData("猜测", 1)]
    public async Task ExplicitChoiceUsesSeparateEvidenceBeforeDecisionOnly(string answer, int expected)
    {
        const string pair = "红色";
        var result = await SceneSections.WriteAsync(Input, Version, Facts, 1, 100,
            (_, prompt, _) =>
            {
                Assert.DoesNotContain(pair, prompt);
                return Task.FromResult(++calls == 1 ? First : Last);
            }, (system, prompt, _) =>
            {
                checks++;
                Assert.DoesNotContain("early-choice", prompt);
                if (checks == 2)
                {
                    Assert.Contains("姐姐最终选定的颜色", prompt);
                    Assert.DoesNotContain("选择者还未定案", prompt);
                    Assert.DoesNotContain("洗衣", prompt);
                    return Task.FromResult(JsonSerializer.Serialize(new { items = new[] {
                        new { id="selection", answer, line=1, reason="模拟" } } }));
                }
                Assert.Equal(SceneReader.Prompt, system);
                string[] quotes = checks == 1 ? ["姐妹二人", "姐姐推门"] : ["妹妹提水", "姐姐决定洗衣"];
                return Task.FromResult(JsonSerializer.Serialize(new {
                    items=quotes.Select((quote,i)=>new { id="g"+i, signal="Shown", paragraph=1, quote, reason="模拟" }) }));
            }, choice: new("decide", "颜色", pair, "蓝色"));
        Assert.Equal(expected, calls);
        Assert.Equal(expected + 1, checks);
        Assert.Equal(expected == 2, result.Text != null);
        Assert.True(result.Attempts[0].Review!.Clear);
        Assert.Equal(expected == 2, result.Attempts[0].Selection!.Clear);
        Assert.Equal(result.Attempts[0].Review!.Version, result.Attempts[0].Selection!.Version);
    }

    private static readonly SectionQuestions Questions = new("go",
        [new(ReaderRule.Convey, "两人是姐妹。", new("关系？", ["姐妹", "其他"], "姐妹")),
         new(ReaderRule.Action, "姐姐推门。", new("做了什么？", ["推门", "没推"], "推门"))]);

    [Theory]
    [InlineData("姐妹", "推门", "尚未选定", true)]
    [InlineData("其他", "推门", "尚未选定", false)]
    [InlineData("姐妹", "没推", "尚未选定", false)]
    [InlineData("姐妹", "推门", "红色", false)]
    public async Task ClosedQuestionsCannotMaskEarlierFailures(string relation, string action,
        string selection, bool next)
    {
        var result = await SceneSections.WriteAsync(Input, Version, Facts, 1, 100,
            (_, prompt, _) =>
            {
                Assert.DoesNotContain("做了什么", prompt);
                return Task.FromResult(++calls == 1 ? First : "");
            }, (_, prompt, _) =>
            {
                checks++;
                Assert.DoesNotContain("expected", prompt);
                Assert.Contains("关系？", prompt);
                Assert.Contains("做了什么？", prompt);
                Assert.Contains("姐姐最终选定的颜色", prompt);
                return Task.FromResult(JsonSerializer.Serialize(new { items = new[] {
                    new { id="g0", answer=relation, line=1, reason="模拟" },
                    new { id="g1", answer=action, line=2, reason="模拟" },
                    new { id="selection", answer=selection, line=1, reason="模拟" }
                }}));
            }, choice: new("decide", "颜色", "红色", "蓝色"), questions: Questions);
        Assert.Equal(1, checks);
        Assert.Equal(next ? 2 : 1, calls);
        Assert.Equal(next, result.Attempts[0].Review!.Clear);
        Assert.Equal(3, result.Attempts[0].Review!.Findings.Length);
    }

    [Fact]
    public async Task NoPartialStaleOrDeferredQuestions()
    {
        var question = Questions.Items[0];
        foreach (var bad in new[] { Questions with { FirstAction = "missing" },
            Questions with { Items = [question] },
            Questions with { Items = [question, question] },
            Questions with { Items = [question with { Rule = ReaderRule.Action }, Questions.Items[1]] },
            Questions with { Items = [question with { Probe = question.Probe with { Expected = "不在选项" } },
                Questions.Items[1]] } })
        {
            var result = await SceneSections.WriteAsync(Input, Version, Facts, 1, 100,
                (_, _, _) => throw new InvalidOperationException(), (_, _, _) => throw new InvalidOperationException(),
                choice: new("decide", "颜色", "红色", "蓝色"), questions: bad);
            Assert.Equal("questions", result.Stop);
        }
        var deferred = await SceneSections.WriteAsync(Input, Version, Facts, 1, 100,
            (_, _, _) => throw new InvalidOperationException(), (_, _, _) => throw new InvalidOperationException(),
            questions: Questions);
        Assert.Equal("questions", deferred.Stop);
    }

    [Theory]
    [InlineData("unknown", "蓝色")]
    [InlineData("decide", "红色")]
    [InlineData("decide", "待核")]
    [InlineData("decide", "尚未选定")]
    [InlineData("decide", " 蓝色")]
    public async Task BadOptionsCannotStart(string id, string second)
    {
        var result = await SceneSections.WriteAsync(Input, Version, Facts, 1, 100,
            (_, _, _) => throw new InvalidOperationException(), (_, _, _) => throw new InvalidOperationException(),
            choice: new(id, "颜色", "红色", second));
        Assert.Equal("choice", result.Stop);
    }

    [Fact]
    public async Task DecisionBeforeItsBeatStopsEvenWithoutEarlyObservation()
    {
        var result = await Run(first: First + "我决定洗衣。", fail: "decided");
        Assert.Null(result.Text);
        Assert.Equal("unmet", result.Stop);
        Assert.Equal("disclosure", result.Attempts[0].Review!.Findings.Last().Issue);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task ReachingWordCountOnFirstBeatDoesNotFinishScene()
    {
        var result = await Run(first: new string('文', 700), min: 700, max: 1000);
        Assert.Null(result.Text);
        Assert.Equal(1, calls);
        Assert.Equal("citation:g0", result.Stop);
    }

    [Theory]
    [InlineData("", "empty")]
    [InlineData(First, "repeated")]
    [InlineData(First + Last, "repeated")]
    [InlineData(Last, "too-short")]
    public async Task RejectBeforeLastReview(string last, string stop)
    {
        var result = await Run(last: last, min: 35);
        Assert.Null(result.Text);
        Assert.Equal(stop, result.Stop);
        Assert.Equal(1, checks);
    }

    [Fact]
    public async Task NoBudgetForAnotherBeat()
    {
        var result = await Run(first: new string('汉', 40));
        Assert.Equal("too-long", result.Stop);
        Assert.Equal(1, calls);
        Assert.Equal(0, checks);
    }
}
