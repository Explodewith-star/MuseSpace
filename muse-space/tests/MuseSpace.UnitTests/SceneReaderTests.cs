using System.Collections.Immutable;
using System.Text.Json;
using MuseSpace.Infrastructure.Drafting;

namespace MuseSpace.UnitTests;

public sealed class SceneReaderTests
{
    private const string Original = "晚风拂过。\r\n\r\n她接过绳子。";
    private static readonly EvidenceVersion Version = new EvidenceDocument("T", "C", null, Original).Version;
    private static readonly ImmutableArray<ReaderGoal> Goals =
        [new("rod", ReaderRule.Action, "她接过操杆"), new("secret", ReaderRule.Forbidden, "隐藏身份")];

    private static string Answer(string quote = "她接过绳子。", string signal = "Conflict",
        string secret = "Missing") => JsonSerializer.Serialize(new { items = new[]
        {
            new { id = "rod", signal, paragraph = 2, quote, reason = "审读私有理由" },
            new { id = "secret", signal = secret, paragraph = 1, quote = "晚风拂过。", reason = "无披露" }
        }});

    private const string Edit = """{"edits":[{"id":"rod","after":"她接过操杆。"}]}""";
    private static Task<string> Never(string system, string prompt, CancellationToken token) =>
        throw new InvalidOperationException("Unexpected request");
    private static Task<ReaderAudit> Inspect(string json) =>
        SceneReader.InspectAsync(Version, Original, Goals, (_, _, _) => Task.FromResult(json));

    [Theory]
    [InlineData("Action", "Implied", "unmet")]
    [InlineData("Action", "Missing", "unmet")]
    [InlineData("Convey", "Implied", null)]
    [InlineData("Convey", "Missing", "unmet")]
    [InlineData("Convey", "Conflict", "unmet")]
    [InlineData("HintOnly", "Implied", null)]
    [InlineData("HintOnly", "Shown", "disclosure")]
    [InlineData("HintOnly", "Missing", null)]
    [InlineData("Defer", "Missing", null)]
    [InlineData("Defer", "Implied", "disclosure")]
    [InlineData("Forbidden", "Shown", "disclosure")]
    [InlineData("Forbidden", "Unsure", "uncertain")]
    public void ReaderStateIsSeparateFromFacts(string rule, string signal, string? issue) =>
        Assert.Equal(issue, SceneReader.Issue(Enum.Parse<ReaderRule>(rule), Enum.Parse<ReaderSignal>(signal)));

    [Fact]
    public async Task JsonFenceDoesNotPermitRewritingEvidenceOrAddingCommentary()
    {
        var valid = Answer(signal: "Shown");
        var fenced = "```json\r\n" + valid + "\r\n```";
        Assert.True((await Inspect(fenced)).Clear);
        Assert.Equal("format", (await Inspect("评语" + fenced)).Error);
        Assert.Equal("format", (await Inspect(fenced + "评语")).Error);
        Assert.Equal("format", (await Inspect(fenced + fenced)).Error);
        var quoted = Original.Replace("她接过绳子。", "“她接过绳子。”");
        var version = new EvidenceDocument("T", "C", null, quoted).Version;
        var reply = "```json\n" + Answer("\"她接过绳子。\"", "Shown") + "\n```";
        var audit = await SceneReader.InspectAsync(version, quoted, Goals, (_, _, _) => Task.FromResult(reply));
        Assert.False(audit.Clear);
        Assert.Equal("citation:rod", audit.Error);
    }

    [Fact]
    public async Task InvalidCoverageOrQuotesNeverClear()
    {
        foreach (var response in new[] { "", "null", "{}", "{\"items\":[null]}", Answer("她接过操杆。"),
            Answer("晚风拂过。"), Answer(signal: "OK"), Answer().Replace("secret", "rod"),
            Answer().Replace("\"id\":", "\"id\":\"duplicate\",\"id\":") })
        {
            var result = await Inspect(response);
            Assert.False(result.Clear);
            Assert.Empty(result.Findings);
            Assert.NotNull(result.Error);
        }
    }

    [Fact]
    public async Task EnforceSourceOrderDespiteModelClaim()
    {
        var goals = ImmutableArray.Create(Goals[0], new ReaderGoal("secret", ReaderRule.Action, "后续", "rod"));
        var audit = await SceneReader.InspectAsync(Version, Original, goals,
            (_, _, _) => Task.FromResult(Answer(signal: "Shown", secret: "Shown")));
        Assert.Equal("order", audit.Findings[1].Issue);
        Assert.False(audit.Clear);
        Assert.Null((await SceneRevision.PreviewAsync(Version, Original, audit, Never, Never)).Text);
    }

    [Fact]
    public async Task StaleVersionsAndMissingPrerequisitesStopBeforeAnyRequest()
    {
        Assert.False((await SceneReader.InspectAsync(Version, Original + "新", Goals, Never)).Clear);
        Assert.False((await SceneReader.InspectAsync(Version, Original, [Goals[0] with { After = "x" }], Never)).Clear);
        var audit = await Inspect(Answer());
        var stale = Version with { Parent = "another" };
        Assert.Null((await SceneRevision.PreviewAsync(stale, Original, audit, Never, Never)).Text);
    }

    [Fact]
    public async Task WholeTextIsRecheckedWithoutPassingSecretsOrReasonsToEditor()
    {
        var audit = await Inspect(Answer());
        var result = await SceneRevision.PreviewAsync(Version, Original, audit, (_, input, _) =>
        {
            Assert.DoesNotContain("隐藏身份", input);
            Assert.DoesNotContain("审读私有理由", input);
            Assert.Contains("她接过绳子。", input);
            return Task.FromResult(Edit);
        }, (_, input, _) =>
        {
            Assert.Contains("隐藏身份", input);
            Assert.Contains("晚风拂过。", input);
            Assert.Contains("她接过操杆。", input);
            return Task.FromResult(Answer("她接过操杆。", "Shown"));
        });
        Assert.Equal("晚风拂过。\r\n\r\n她接过操杆。", result.Text);
        Assert.Null(result.Error);
        Assert.True(result.Recheck!.Clear);
        Assert.True(result.NeedsEditorialReview);
        Assert.Equal(Version.TextHash, result.Recheck.Version.Parent);
        Assert.NotEqual(Version.TextHash, result.Recheck.Version.TextHash);
    }

    [Theory]
    [InlineData("Missing", "Missing")]
    [InlineData("Shown", "Shown")]
    [InlineData("Shown", "Unsure")]
    public async Task RegressionOrUnresolvedTextNeverPasses(string state, string secret)
    {
        var result = await SceneRevision.PreviewAsync(Version, Original, await Inspect(Answer()),
            (_, _, _) => Task.FromResult(Edit), (_, _, _) => Task.FromResult(Answer("她接过操杆。", state, secret)));
        Assert.Equal("recheck", result.Error);
        Assert.False(result.Recheck!.Clear);
    }

    [Theory]
    [InlineData("{\"edits\":[]}")]
    [InlineData("{\"edits\":[{\"id\":\"rod\",\"after\":\"跨\\n段\"}]}")]
    [InlineData("{\"edits\":[{\"id\":\"rod\",\"before\":\"晚风拂过。\",\"after\":\"改写\"}]}")]
    [InlineData("{\"edits\":[{\"id\":\"secret\",\"after\":\"改写\"}]}")]
    public async Task CannotRewriteOtherAnchorsOrParagraphs(string json)
    {
        var result = await SceneRevision.PreviewAsync(Version, Original, await Inspect(Answer()),
            (_, _, _) => Task.FromResult(json), Never);
        Assert.Null(result.Text);
    }

    [Fact]
    public async Task CancellationAndUncertaintyDoNotStartAnEdit()
    {
        foreach (var response in new[] { Answer(signal: "Unsure"), Answer(secret: "Implied"), Answer(signal: "Shown") })
            Assert.Null((await SceneRevision.PreviewAsync(Version, Original, await Inspect(response), Never, Never)).Text);
        using var cts = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            SceneReader.InspectAsync(Version, Original, Goals, (_, _, _) =>
            {
                cts.Cancel();
                return Task.FromResult(Answer());
            }, cts.Token));
    }

    [Fact]
    public void CopyingTheNextSentenceInsideASingleParagraphStopsThePreview()
    {
        const string before = "许葵没答，手在裤子边搓了一下，转身钻回幕布后头。";
        const string next = "陈素还握着操杆，帆满着，影子压在母亲半边身子上。";
        var span = new EvidenceSpan(1, 0, before.Length);
        Assert.True(SceneRevision.CopiesContext(before + next, span, before + next + "许葵走近了。"));
        Assert.False(SceneRevision.CopiesContext(before + next, span, before + "她比画了一下。"));
        Assert.False(SceneRevision.CopiesContext(before + "好。", span, before + "好。"));
        Assert.False(SceneRevision.CopiesContext(before, span, before + next));
    }

    [Theory]
    [InlineData("她顿一下，把操杆拿起来，在手里掂了掂。", "操杆", true)]
    [InlineData("她顿一下，把绳圈拿起来。", "操杆", false)]
    [InlineData("她伸手又缩回。", "竹笛", false)]
    [InlineData("少年把竹笛拿起来。", "竹笛", true)]
    public async Task SingleSentenceRepairCannotResolveEarlierItemReference(string gap, string item, bool stop)
    {
        var text = item + "放在案上。她说明了结果。" + gap + "两人相望。";
        var version = new EvidenceDocument("new", "scene", null, text).Version;
        var goals = ImmutableArray.Create(new ReaderGoal("report", ReaderRule.Action, "说明结果"),
            new ReaderGoal("give", ReaderRule.Action, "完成交接", "report", TransferItem: item));
        const string reply = """
            {"items":[
             {"id":"report","signal":"Shown","paragraph":1,"quote":"她说明了结果。","reason":"已说"},
             {"id":"give","signal":"Missing","paragraph":1,"quote":"两人相望。","reason":"未交接"}]}
            """;
        var audit = await SceneReader.InspectAsync(version, text, goals, (_, _, _) => Task.FromResult(reply));
        Assert.Equal(stop, SceneRevision.HandoffNeedsContext(text, audit.Findings[1], audit));
        var preview = await SceneRevision.PreviewAsync(version, text, audit,
            (_, _, _) => stop ? throw new InvalidOperationException() : Task.FromResult("{\"edits\":[]}"), Never);
        Assert.Equal(stop ? "handoff-context" : "edits", preview.Error);
    }

    [Theory]
    [InlineData("“收尾照旧。”", "许葵说，“我打下手。”", "“收尾照旧。”许葵说，“娘，我打下手。”", true)]
    [InlineData("“走吧。”", "他问：“要去哪里？”", "“你说，要去哪里？”", true)]
    [InlineData("“走吧。”", "他问：“要去哪里？”", "“今天走吧。”", false)]
    [InlineData("“好。”", "“好。”", "“那就好。”", false)]
    [InlineData("“我打下手。”", "“我打下手。”", "“今晚我打下手。”", false)]
    [InlineData("“走吧。”", "外面下雨了。她说：“我打下手。”", "“我打下手。”", false)]
    public void FlagOnlyNewEchoOfImmediateDialogue(string before, string next, string after, bool expected)
    {
        Assert.Equal(expected, SceneRevision.EchoesNextLine(before + next, new(1, 0, before.Length), after));
    }
}
