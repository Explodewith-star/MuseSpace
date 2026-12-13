using System.Text.Json;
using MuseSpace.Infrastructure.Drafting;

namespace MuseSpace.UnitTests;

public sealed class HandoffLocatorTests
{
    private static string Events(params (int line, string kind, string actor)[] entries) =>
        JsonSerializer.Serialize(new { events = entries.Select(e => new { e.line, e.kind, e.actor }) });

    private static async Task<(ReaderAudit Audit, ReaderGoal Goal)> Context(string text,
        string from = "宁心", string to = "柳山", string item = "胶片", string prior = "柳山念了编号。",
        int paragraph = 1, bool split = true)
    {
        var version = new EvidenceDocument("case", "chapter", null, text).Version;
        var reply = JsonSerializer.Serialize(new { items = new[] {
            new { id = "prior", signal = "Shown", paragraph, quote = prior, reason = "固定前置" } } });
        var audit = await SceneReader.InspectAsync(version, text, [new("prior", ReaderRule.Action, "报告")],
            (_, _, _) => Task.FromResult(reply));
        Assert.True(audit.Clear);
        return (audit, new("transfer", ReaderRule.Action, "交接", "prior", TransferItem: item,
            Handoff: new([from, to], from, from, to, ActionParts: split)));
    }

    [Theory]
    [InlineData(1, "陆秋核过末班车的座位表。")]
    [InlineData(2, "孙微念完了欠条上的数目。")]
    [InlineData(3, "杨安报出了药名。")]
    public async Task RecoverTargetsFromRecordedEventsWithoutSupplyingTheAnswers(int number, string report)
    {
        using var data = JsonDocument.Parse(await File.ReadAllTextAsync(
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "EvidencePairedEdits.json")));
        var sample = data.RootElement[number - 1];
        string Get(string key) => sample.GetProperty(key).GetString()!;
        var text = Get("text");
        string from = Get("from"), to = Get("to");
        var (audit, goal) = await Context(text, from, to, Get("item"), report, 2, split: false);
        var events = number switch
        {
            1 => Events((1, "Put", from), (6, "Take", to), (13, "Put", to)),
            2 => Events((1, "Put", from), (5, "Take", to), (11, "Put", to), (12, "Mention", "")),
            _ => Events((1, "Put", from), (4, "Take", to), (5, "Put", to))
        };
        Assert.Null(goal.Handoff!.ApprovedEdit);
        var result = await HandoffLocator.InspectAsync(text, audit, goal, (_, input, _) =>
        {
            Assert.DoesNotContain("approvedEdit", input);
            return Task.FromResult(events);
        });
        if (number == 3)
        {
            Assert.Null(result.Suggestion);
            Assert.Equal("no-site", result.Stop);
            return;
        }
        Assert.Null(result.Stop);
        Assert.Equal(new Citation(audit.Version, GetParagraph("earlier"), Get("earlier")), result.Suggestion!.Pickup);
        Assert.Equal(new Citation(audit.Version, GetParagraph("later"), Get("later")), result.Suggestion.Later);
        Assert.Null(goal.Handoff.ApprovedEdit);

        int GetParagraph(string key) => sample.GetProperty(key + "P").GetInt32();
    }

    [Theory]
    [InlineData("宁心拿起胶片，最后没递出去。", "handoff-not-offered")]
    [InlineData("宁心拿起胶片，最终没有递出去。", "handoff-not-offered")]
    [InlineData("宁心拿起胶片，终究没交出去。", "handoff-not-offered")]
    [InlineData("宁心拿起胶片，始终未交出。", "handoff-not-offered")]
    [InlineData("宁心拿起胶片，并非没递出去。", "handoff-state")]
    [InlineData("宁心拿起胶片，想起上次没递出去。", "handoff-state")]
    [InlineData("宁心拿起胶片，柳山却没接。", "handoff-actor")]
    public async Task ExplainOnlySupportedDenials(string action, string expected)
    {
        var text = "宁心搁下胶片。柳山念了编号。" + action;
        var (audit, goal) = await Context(text);
        var result = await HandoffLocator.InspectAsync(text, audit, goal, (_, _, _) =>
            Task.FromResult(Events((1, "Put", "宁心"), (3, "Take", "宁心"), (4, "NoReceipt", "宁心"))));
        Assert.Null(result.Suggestion);
        Assert.Equal(expected, result.Stop);
    }

    [Theory]
    [InlineData("宁心摆好椅子。宁心关上窗。", "multiple-sites")]
    [InlineData("宁心说：“你先等等。”", "protected")]
    [InlineData("“先等等。”", "no-site")]
    [InlineData("柳山站了起来。", "no-site")]
    public async Task DoNotGuessOrEditSpeech(string candidate, string stop)
    {
        var text = "宁心搁下胶片。柳山念了编号。柳山拿起胶片。" + candidate;
        var (audit, goal) = await Context(text);
        var result = await HandoffLocator.InspectAsync(text, audit, goal, (_, _, _) =>
            Task.FromResult(Events((1, "Put", "宁心"), (3, "Take", "柳山"))));
        Assert.Null(result.Suggestion);
        Assert.Equal(stop, result.Stop);
    }

    [Fact]
    public async Task ProtectedDecisionAndStaleVersionCannotBeSuggested()
    {
        const string text = "宁心搁下胶片。柳山念了编号。柳山拿起胶片。宁心决定退回定金。";
        var (audit, goal) = await Context(text);
        var stale = await HandoffLocator.InspectAsync(text + "。", audit, goal, (_, _, _) => throw new InvalidOperationException());
        Assert.Equal("source", stale.Stop);
        var doc = new EvidenceDocument("case", "chapter", null, text);
        var decision = new Citation(doc.Version, 1, "宁心决定退回定金。");
        Assert.True(doc.TryBind(decision, out var span));
        var keep = new ReaderFinding(new("keep", ReaderRule.Action, "退定金"), ReaderSignal.Shown, decision, span,
            "决定", null);
        var result = await HandoffLocator.InspectAsync(text, audit with { Findings = audit.Findings.Add(keep) },
            goal, (_, _, _) => Task.FromResult(Events((1, "Put", "宁心"), (3, "Take", "柳山"))));
        Assert.Null(result.Suggestion);
        Assert.Equal("protected", result.Stop);
    }

    [Fact]
    public async Task CompletedHandoffNeedsNoSuggestion()
    {
        const string text = "柳山念了编号。宁心把胶片递给柳山。柳山接住了。";
        var (audit, goal) = await Context(text);
        var result = await HandoffLocator.InspectAsync(text, audit, goal, (_, _, _) =>
            Task.FromResult(Events((2, "Offer", "宁心"), (3, "Accept", "柳山"))));
        Assert.Null(result.Stop);
        Assert.Null(result.Suggestion);
        Assert.NotNull(result.Evidence!.At);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PrintShopAlternativesKeepTransferAfterTheDecision(bool first)
    {
        var source = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "EvidencePrintShop.json"));
        var story = JsonSerializer.Deserialize<SceneChoiceTests.Story>(source, new JsonSerializerOptions
        {
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
            RespectRequiredConstructorParameters = true,
            RespectNullableAnnotations = true,
            UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow
        })!;
        var fork = story.Design.Fork;
        var selected = first ? fork.First : fork.Second;
        var other = first ? fork.Second : fork.First;
        var condition = new SceneCondition(SceneChoice.Revision(story.Source, story.Design), fork.Question,
            selected.Value, DesignStatus.Confirmed);
        var inspected = false;
        var result = await SceneTrial.RunBoundAsync(story.Source, story.Design, [condition], (input, _) =>
        {
            inspected = true;
            foreach (var grouped in new[] { true, false })
            {
                var rendered = SceneBrief.Render(input, grouped);
                Assert.Contains(selected.Observation, rendered);
                Assert.Contains(selected.Decision, rendered);
                Assert.Contains(selected.Cost, rendered);
                Assert.DoesNotContain(other.Observation, rendered);
                Assert.DoesNotContain(other.Decision, rendered);
                Assert.True(rendered.IndexOf(selected.Cost, StringComparison.Ordinal) <
                    rendered.IndexOf("等取舍落实", StringComparison.Ordinal));
            }
            return Task.FromResult<ScenePlanReview?>(null);
        }, (_, _) => throw new InvalidOperationException());
        Assert.True(inspected);
        Assert.Null(result.Draft);
    }

    [Fact]
    public async Task ReadersSeeIdenticalQuestionsForOppositeDisplayDecisions()
    {
        var file = Path.Combine(AppContext.BaseDirectory, "Fixtures", "EvidencePrintChecks.json");
        var sets = JsonSerializer.Deserialize<Dictionary<string, ReaderGoal[]>>(
            await File.ReadAllTextAsync(file), SceneReader.Format)!;
        const string text = "纸字写着周三代写书信。她说看得清。彩色样张还挂着。蒋桥收起了旧告示。";
        string[] answers = ["写明周三代写书信", "说看得清", "还挂着", "蒋桥收起来"];
        string? previous = null;
        foreach (var name in new[] { "legible", "lost" })
        {
            var goals = sets["common"].Concat(sets[name]).ToArray();
            var doc = new EvidenceDocument("trial", name, null, text);
            var audit = await SceneReader.InspectAsync(doc.Version, text, [.. goals], (_, input, _) =>
            {
                Assert.DoesNotContain("expected", input);
                Assert.DoesNotContain("description", input);
                previous ??= input;
                Assert.Equal(previous, input);
                return Task.FromResult(JsonSerializer.Serialize(new
                {
                    items = goals.Select((g, i) => new { id = g.Id, line = i + 1, answer = answers[i], reason = "标注" })
                }));
            });
            Assert.Null(audit.Error);
            Assert.Equal(4, audit.Findings.Length);
            Assert.Equal(name == "legible" ? 0 : 3, audit.Findings.Count(f => f.Issue == "unmet"));
        }
    }
}
