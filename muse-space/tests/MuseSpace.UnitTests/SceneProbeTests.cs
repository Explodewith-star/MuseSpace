using System.Collections.Immutable;
using System.Text.Json;
using MuseSpace.Infrastructure.Drafting;

namespace MuseSpace.UnitTests;

public sealed class SceneProbeTests
{
    private const string Story = "她问：“现在走吗？”\n\n他拿起伞。";
    private static readonly EvidenceVersion V = new EvidenceDocument("t", "c", null, Story).Version;
    private static ReaderGoal Goal(string expected) => new("x", ReaderRule.Action, "他拿起伞",
        Probe: new("他拿的是什么？", ["雨伞", "手套"], expected));

    private static string Answer(string choice, int line = 2) =>
        JsonSerializer.Serialize(new { items = new[] { new { id = "x", answer = choice, line, reason = "看动作" } } });

    [Theory]
    [InlineData("他拿的是什么？", "雨伞", 2, true)]
    [InlineData("他拿的是什么?", "雨伞", 2, false)]
    [InlineData(null, "雨伞", 2, false)]
    [InlineData("他拿的是什么？", "手套", 2, false)]
    [InlineData("他拿的是什么？", "雨伞", 3, false)]
    public async Task OnlyExactQuestionEchoIsAccepted(string? question, string answer, int line, bool clear)
    {
        var reply = JsonSerializer.Serialize(new { items = new[] { new { id = "x", question, answer, line, reason = "正文" } } });
        var audit = await SceneReader.InspectAsync(V, Story, [Goal("雨伞")], (_, _, _) => Task.FromResult(reply));
        Assert.Equal(clear, audit.Clear);
    }

    [Theory]
    [InlineData("extra")]
    [InlineData("id")]
    [InlineData("question")]
    public async Task EchoDoesNotRelaxOtherFields(string field)
    {
        var reply = Answer("雨伞").Replace("\"id\":", $"\"{field}\":\"他拿的是什么？\",\"question\":\"他拿的是什么？\",\"id\":");
        var audit = await SceneReader.InspectAsync(V, Story, [Goal("雨伞")], (_, _, _) => Task.FromResult(reply));
        Assert.Equal("format", audit.Error);
    }

    [Fact]
    public async Task ExpectedAnswerDoesNotReachTheExtractor()
    {
        var requests = new List<string>();
        Task<string> Ask(string s, string u, CancellationToken token)
        {
            requests.Add(u);
            Assert.DoesNotContain("expected", u);
            Assert.Contains("L1 她问：“现在走吗？”", u);
            return Task.FromResult("```json\n" + Answer("雨伞") + "\n```");
        }
        var a = await SceneReader.InspectAsync(V, Story, [Goal("雨伞")], Ask);
        var b = await SceneReader.InspectAsync(V, Story, [Goal("手套") with { Description = "他拿起手套" }], Ask);
        Assert.Equal(requests[0], requests[1]);
        Assert.True(a.Clear);
        Assert.Equal("他拿起伞。", a.Findings.Single().Anchor.Quote);
        Assert.Equal(2, a.Findings.Single().Anchor.Paragraph);
        Assert.Equal("unmet", b.Findings.Single().Issue);
    }

    [Theory]
    [InlineData("待核", 2)]
    [InlineData("1", 2)]
    [InlineData("雨伞", 3)]
    [InlineData("雨伞", 0)]
    public async Task UnknownOrInvalidNeverClears(string choice, int line)
    {
        var audit = await SceneReader.InspectAsync(V, Story, [Goal("雨伞")],
            (_, _, _) => Task.FromResult(Answer(choice, line)));
        Assert.False(audit.Clear);
        var result = await SceneRevision.PreviewAsync(V, Story, audit,
            (_, _, _) => throw new InvalidOperationException(), (_, _, _) => throw new InvalidOperationException());
        Assert.Null(result.Text);
    }

    [Theory]
    [InlineData("clear")]
    [InlineData("cross")]
    public async Task ShadowQuestionsWithholdBothOutcomes(string key)
    {
        using var book = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory,
            "Fixtures", "EvidenceReaderGoals.json")));
        var goals = new[] { "common", key }.SelectMany(k => book.RootElement.GetProperty(k)
            .Deserialize<ReaderGoal[]>(SceneReader.Format)!).ToImmutableArray();
        Assert.Equal(9, goals.Length);
        string? seen = null;
        var result = await SceneReader.InspectAsync(V, Story, goals, (_, input, _) =>
        {
            seen = input;
            return Task.FromResult("{}");
        });
        Assert.NotNull(seen);
        Assert.DoesNotContain("expected", seen);
        Assert.DoesNotContain("description", seen);
        Assert.False(result.Clear);
    }
}
