using System.Text.Json;
using MuseSpace.Infrastructure.Drafting;

namespace MuseSpace.UnitTests;

public sealed class HandoffPairTests
{
    private const string Begin = "姜平把木鱼搁在桌上。";
    private const string Report = "姚星报完数。";
    private const string Take = "姚星拿起了木鱼。";
    private const string Wait = "姚星缩回了碰到木鱼的手。";
    private const string Middle = "“今天换我来。”";
    private const string End = "姜平点点头。";
    private const string Done = "姜平点点头。姜平拿起木鱼。姜平递出木鱼。姚星接过了木鱼。";
    private const string Tail = "姚星放下木鱼。";
    private const string Original = Begin + Report + Take + Middle + End + Tail;
    private const string Updated = Begin + Report + Wait + Middle + Done + Tail;
    private static EvidenceVersion Version(string text) => new EvidenceDocument("t", "chapter", null, text).Version;
    private static HandoffPair Pair(string text) => new(new(Version(text), 1, Take), new(Version(text), 1, End));

    private static string Evidence(params (int Line, string Kind, string Actor)[] values) =>
        JsonSerializer.Serialize(new { events = values.Select(v => new { line = v.Line, kind = v.Kind, actor = v.Actor }) });
    private static string Patch(params (string Id, string After)[] values) =>
        JsonSerializer.Serialize(new { edits = values.Select(v => new { id = v.Id, after = v.After }) });
    private static string Correct => Patch(("handoff", Done), ("earlier", Wait));
    private static string Initial => Evidence((1, "Put", "姜平"), (3, "Take", "姚星"), (6, "Put", "姚星"));
    private static string Repaired => Evidence((1, "Put", "姜平"), (3, "Touch", "姚星"), (6, "Take", "姜平"),
        (7, "Offer", "姜平"), (8, "Accept", "姚星"), (9, "Put", "姚星"));
    private const string Prior = """
        {"items":[{"id":"prior","signal":"Shown","paragraph":1,"quote":"姚星报完数。","reason":"独立依据"}]}
        """;

    private static Task<ReaderAudit> Read(string text = Original, string? events = null) =>
        SceneReader.InspectAsync(Version(text), text, [
            new("prior", ReaderRule.Action, "报数"),
            new("transfer", ReaderRule.Action, "递交木鱼", "prior", TransferItem: "木鱼",
                Handoff: new(["姜平", "姚星"], "姜平", "姜平", "姚星", Pair(text).Handoff))
        ], (s, _, _) => Task.FromResult(s == SceneReader.Prompt ? Prior : events ?? Initial));

    private static Task<string> Denied(string s, string u, CancellationToken ct) =>
        throw new InvalidOperationException("Unexpected model call");

    [Fact]
    public async Task OnlyBothApprovedEditsProduceAReviewedPreview()
    {
        var audit = await Read();
        Assert.Equal("handoff-before", audit.Findings[^1].Issue);
        var legacy = await SceneRevision.PreviewAsync(audit.Version, Original, audit, Denied, Denied);
        Assert.Equal("manual-review", legacy.Error);
        int edits = 0, reads = 0;
        var preview = await SceneRevision.PreviewPairAsync(audit.Version, Original, audit, Pair(Original),
            (_, u, _) =>
            {
                edits++;
                Assert.Contains(Original, u);
                Assert.DoesNotContain("独立依据", u);
                Assert.DoesNotContain("handoff-before", u);
                return Task.FromResult(Correct);
            },
            (s, u, _) =>
            {
                reads++;
                Assert.DoesNotContain(Take, u);
                Assert.Contains(Middle, u);
                Assert.Contains(Tail, u);
                return Task.FromResult(s == SceneReader.Prompt ? Prior : Repaired);
            });
        Assert.Equal(1, edits);
        Assert.Equal(2, reads);
        Assert.Null(preview.Error);
        Assert.True(preview.NeedsEditorialReview);
        Assert.Equal(Updated, preview.Text);
        Assert.True(preview.Recheck!.Clear);
        Assert.Equal(audit.Version.TextHash, preview.Recheck.Version.Parent);
        Assert.Equal(Version(Updated).TextHash, preview.Recheck.Version.TextHash);
    }

    [Fact]
    public async Task NoImplicitScopeOrStaleGrant()
    {
        var audit = await Read();
        var pair = Pair(Original);
        foreach (var bad in new[]
        {
            pair with { EarlierTake = new(audit.Version, 1, "拿起了木鱼。") },
            pair with { EarlierTake = new(audit.Version, 1, Report) },
            pair with { EarlierTake = new(audit.Version, 1, Tail) },
            pair with { EarlierTake = pair.Handoff },
            pair with { EarlierTake = new(Version(Updated), 1, Take) },
            pair with { Handoff = new(audit.Version, 1, Middle) },
            pair with { Handoff = new(Version(Updated), 1, End) }
        })
        {
            var result = await SceneRevision.PreviewPairAsync(audit.Version, Original, audit, bad, Denied, Denied);
            Assert.Equal("pair-scope", result.Error);
        }
        var changed = await SceneRevision.PreviewPairAsync(audit.Version, Original + "变了。", audit, pair, Denied, Denied);
        Assert.Equal("ineligible", changed.Error);
    }

    [Fact]
    public async Task InterveningStateChangeCannotBeSilentlyRemoved()
    {
        const string text = Begin + Report + Take + Tail + End;
        var audit = await Read(text, Evidence((1, "Put", "姜平"), (3, "Take", "姚星"), (4, "Put", "姚星")));
        Assert.Equal("handoff-before", audit.Findings[^1].Issue);
        var result = await SceneRevision.PreviewPairAsync(audit.Version, text, audit, Pair(text), Denied, Denied);
        Assert.Equal("pair-scope", result.Error);
    }

    [Fact]
    public async Task IncompleteDuplicateExtraOrUnchangedEditsStopBeforeReview()
    {
        var audit = await Read();
        foreach (var response in new[]
        {
            "{}", "null", Patch(), Patch(("earlier", Wait)), Patch(("handoff", Done)),
            Patch(("earlier", Wait), ("earlier", Done)),
            Patch(("earlier", Wait), ("extra", Done)),
            Patch(("earlier", Wait), ("handoff", Done), ("extra", Wait)),
            Patch(("earlier", Take), ("handoff", Done)), Patch(("earlier", Wait), ("handoff", End)),
            Patch(("earlier", Wait + "\n"), ("handoff", Done))
        })
        {
            var result = await SceneRevision.PreviewPairAsync(audit.Version, Original, audit, Pair(Original),
                (_, _, _) => Task.FromResult(response), Denied);
            Assert.Null(result.Text);
            Assert.Null(result.Recheck);
            Assert.NotNull(result.Error);
        }
    }

    [Fact]
    public async Task ContradictionOrMissingProofDiscardsBothEdits()
    {
        var audit = await Read();
        foreach (var response in new[]
        {
            "{}", Repaired.Replace("Accept", "Mention"),
            Evidence((1, "Put", "姜平"), (3, "Take", "姚星"), (6, "Take", "姜平"),
                (7, "Offer", "姜平"), (8, "Accept", "姚星"), (9, "Put", "姚星")),
            Evidence((1, "Put", "姜平"), (3, "Touch", "姚星"), (6, "Take", "姜平"),
                (7, "Offer", "姜平"), (8, "Accept", "姚星"), (9, "Put", "姜平"))
        })
        {
            var result = await SceneRevision.PreviewPairAsync(audit.Version, Original, audit, Pair(Original),
                (_, _, _) => Task.FromResult(Correct),
                (s, _, _) => Task.FromResult(s == SceneReader.Prompt ? Prior : response));
            Assert.Null(result.Text);
            Assert.False(result.NeedsEditorialReview);
            Assert.Equal("recheck", result.Error);
        }
    }

    [Fact]
    public async Task RealHandoffInWrongSlotIsNotARepair()
    {
        var audit = await Read();
        var swapped = Patch(("earlier", Done), ("handoff", Wait));
        var events = Evidence((1, "Put", "姜平"), (4, "Take", "姜平"), (5, "Offer", "姜平"),
            (6, "Accept", "姚星"), (8, "Touch", "姚星"), (9, "Put", "姚星"));
        var result = await SceneRevision.PreviewPairAsync(audit.Version, Original, audit, Pair(Original),
            (_, _, _) => Task.FromResult(swapped),
            (s, _, _) => Task.FromResult(s == SceneReader.Prompt ? Prior : events));
        Assert.True(result.Recheck!.Clear);
        Assert.Equal("pair-evidence", result.Error);
        Assert.Null(result.Text);
    }

    [Fact]
    public async Task DroppingAnExternalStateChangeInRecheckInvalidatesThePair()
    {
        var audit = await Read();
        var events = Evidence((1, "Put", "姜平"), (3, "Touch", "姚星"), (6, "Take", "姜平"),
            (7, "Offer", "姜平"), (8, "Accept", "姚星"), (9, "Mention", ""));
        var result = await SceneRevision.PreviewPairAsync(audit.Version, Original, audit, Pair(Original),
            (_, _, _) => Task.FromResult(Correct),
            (s, _, _) => Task.FromResult(s == SceneReader.Prompt ? Prior : events));
        Assert.True(result.Recheck!.Clear);
        Assert.Equal("pair-evidence", result.Error);
        Assert.Null(result.Text);
    }

    [Fact]
    public async Task CancellationDoesNotStartTheSecondReading()
    {
        var audit = await Read();
        using var stop = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            SceneRevision.PreviewPairAsync(audit.Version, Original, audit, Pair(Original),
                (_, _, _) =>
                {
                    stop.Cancel();
                    return Task.FromResult(Correct);
                }, Denied, stop.Token));
    }

    [Fact]
    public async Task SameQuoteInAnotherParagraphStopsBeforeEditing()
    {
        const string text = Original + "\n" + End;
        var audit = await Read(text);
        var result = await SceneRevision.PreviewPairAsync(audit.Version, text, audit, Pair(text), Denied, Denied);
        Assert.Equal("anchor", result.Error);
    }

    [Fact]
    public async Task FrozenDraftsHaveTwoUniqueBoundSentences()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "EvidencePairedEdits.json");
        using var cases = JsonDocument.Parse(await File.ReadAllTextAsync(path));
        Assert.Equal(3, cases.RootElement.GetArrayLength());
        foreach (var sample in cases.RootElement.EnumerateArray())
        {
            var text = sample.GetProperty("text").GetString()!;
            var doc = new EvidenceDocument("test", "trial", null, text);
            int end = 0;
            foreach (var slot in new[] { "earlier", "later" })
            {
                var quote = sample.GetProperty(slot).GetString()!;
                int paragraph = sample.GetProperty(slot + "P").GetInt32();
                Assert.True(doc.TryBind(new(doc.Version, paragraph, quote), out var span));
                Assert.Contains(new SceneProbe.Sentence(paragraph, quote), SceneProbe.Sentences(text));
                Assert.Equal(text.IndexOf(quote, StringComparison.Ordinal), text.LastIndexOf(quote, StringComparison.Ordinal));
                Assert.True(span.Start > end);
                end = span.Start + span.Length;
            }
        }
    }

    private const string Chain = "姜平点点头，拿起木鱼递给姚星。姚星接住了。";

    private static async Task<ScenePreview> CheckSegments(string events, string handoff = Chain)
    {
        var audit = await Read();
        var patch = Patch(("earlier", Wait), ("handoff", handoff));
        return await SceneRevision.PreviewPairAsync(audit.Version, Original, audit, Pair(Original),
            (_, _, _) => Task.FromResult(patch), (s, u, _) =>
            {
                if (s == SceneReader.Prompt) return Task.FromResult(Prior);
                Assert.Equal(SceneCustody.ActionPrompt, s);
                var parts = u.Split('\n').Skip(1).Select(l => l[(l.IndexOf(' ') + 1)..]);
                Assert.Equal(Begin + Report + Wait + Middle + handoff + Tail, string.Concat(parts));
                return Task.FromResult(events);
            });
    }

    [Theory]
    [InlineData(Chain)]
    [InlineData("姜平点点头，拿起木鱼，递给姚星。姚星接住了。")]
    [InlineData("姜平拿起木鱼交给姚星。姚星接住了。")]
    [InlineData("姜平拿起木鱼转交姚星。姚星接住了。")]
    [InlineData("姜平拿起木鱼；一转身递了出去。姚星接住了。")]
    public async Task ActionSegmentsKeepTheirPositionsAndExactText(string changed)
    {
        var result = await CheckSegments(Evidence((1, "Put", "姜平"), (3, "Touch", "姚星"),
            (5, "Take", "姜平"), (6, "Offer", "姜平"), (7, "Accept", "姚星"), (8, "Put", "姚星")), changed);
        Assert.Null(result.Error);
        var audit = result.Recheck!;
        var doc = new EvidenceDocument("t", "chapter", audit.Version.Parent, result.Text!);
        var actions = audit.Findings[^1].Custody!.Events;
        Assert.True(doc.TryBind(actions[2].Evidence, out var take));
        Assert.True(doc.TryBind(actions[3].Evidence, out var offer));
        Assert.Equal(take.Start + take.Length, offer.Start);
        Assert.Equal(changed, actions[2].Evidence.Quote + actions[3].Evidence.Quote + actions[4].Evidence.Quote);
    }

    [Theory]
    [InlineData(5, 5)]
    [InlineData(6, 5)]
    [InlineData(5, 99)]
    [InlineData(5, 7)]
    [InlineData(0, 6)]
    public async Task RejectInventedRepeatedOrOutOfOrderLocations(int take, int offer)
    {
        var result = await CheckSegments(Evidence((1, "Put", "姜平"), (3, "Touch", "姚星"),
            (take, "Take", "姜平"), (offer, "Offer", "姜平"), (7, "Accept", "姚星"), (8, "Put", "姚星")));
        Assert.Null(result.Text);
        Assert.Equal("handoff-event", result.Recheck!.Error);
    }

    [Fact]
    public async Task TouchAndWithdrawalOfTheHandDoNotMoveTheItem()
    {
        const string earlier = "姚星摸了摸木鱼，又把手缩了回去。";
        var audit = await Read();
        var result = await SceneRevision.PreviewPairAsync(audit.Version, Original, audit, Pair(Original),
            (_, _, _) => Task.FromResult(Patch(("earlier", earlier), ("handoff", Done))),
            (s, u, _) =>
            {
                if (s == SceneReader.Prompt) return Task.FromResult(Prior);
                Assert.Contains("L3 姚星摸了摸木鱼，\nL4 又把手缩了回去。", u);
                return Task.FromResult(Evidence((1, "Put", "姜平"), (3, "Touch", "姚星"),
                    (4, "Mention", "姚星"), (7, "Take", "姜平"), (8, "Offer", "姜平"),
                    (9, "Accept", "姚星"), (10, "Put", "姚星")));
            });
        Assert.Equal(Begin + Report + earlier + Middle + Done + Tail, result.Text);
    }

    [Fact]
    public async Task NewBoundaryIsNotProofOfAnOffer()
    {
        var result = await CheckSegments(Evidence((1, "Put", "姜平"), (3, "Touch", "姚星"),
            (5, "Take", "姜平"), (6, "Mention", "姜平"), (7, "Mention", "姚星"), (8, "Put", "姚星")),
            "姜平拿起木鱼，没有递给姚星。姚星等着。");
        Assert.Null(result.Text);
        Assert.Equal("handoff-state", result.Recheck!.Error);
    }

    [Theory]
    [InlineData(1, "114793bdfda8")]
    [InlineData(2, "31daabe37f27")]
    public async Task ReplayRecordedEditsOnTheSameSyntheticDraft(int number, string expectedHash)
    {
        using var drafts = JsonDocument.Parse(await File.ReadAllTextAsync(
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "EvidencePairedEdits.json")));
        var sample = drafts.RootElement[number - 1];
        string Field(string key) => sample.GetProperty(key).GetString()!;
        var text = Field("text");
        var version = Version(text);
        var from = Field("from");
        var to = Field("to");
        Citation Slot(string key) => new(version, sample.GetProperty(key + "P").GetInt32(), Field(key));
        var pair = new HandoffPair(Slot("earlier"), Slot("later"));
        var prior = JsonSerializer.Serialize(new { items = new[] {
            new { id = "prior", signal = "Shown", paragraph = 2,
                quote = number == 1 ? "陆秋核过末班车的座位表。" : "孙微念完了欠条上的数目。", reason = "已核" } } });
        var initial = number == 1
            ? Evidence((1, "Put", from), (6, "Take", to), (13, "Put", to))
            : Evidence((1, "Put", from), (5, "Take", to), (11, "Put", to), (12, "Mention", ""));
        var audit = await SceneReader.InspectAsync(version, text, [
            new("prior", ReaderRule.Action, Field("prior")),
            new("transfer", ReaderRule.Action, Field("description"), "prior", TransferItem: Field("item"),
                Handoff: new([from, to], from, from, to, pair.Handoff))
        ], (s, _, _) => Task.FromResult(s == SceneReader.Prompt ? prior : initial));
        Assert.Equal("handoff-before", audit.Findings[^1].Issue);
        var patch = number == 1
            ? Patch(("earlier", "陆秋看着票夹，走到半开的窗边。"),
                ("handoff", "贺敏把窗口的木牌翻到了背面，从窗台拿起票夹递出，陆秋接住。"))
            : Patch(("earlier", "孙微只把案头的印泥盒看了一眼，抬手碰了碰盒盖，没拿。"),
                ("handoff", "裘禾扶正了鼻梁上的眼镜，伸手从案头拿起印泥盒，递到孙微面前。孙微抬手接住。"));
        var recorded = number == 1
            ? Evidence((1, "Put", from), (6, "Mention", to), (12, "Take", from), (13, "Offer", from),
                (14, "Accept", to), (16, "Put", to))
            : Evidence((1, "Put", from), (5, "Mention", to), (6, "Touch", to), (11, "Take", from),
                (12, "Offer", from), (13, "Accept", to), (14, "Put", to));
        var preview = await SceneRevision.PreviewPairAsync(version, text, audit, pair,
            (_, _, _) => Task.FromResult(patch),
            (s, _, _) => Task.FromResult(s == SceneReader.Prompt ? prior : recorded));
        Assert.Null(preview.Error);
        Assert.NotNull(preview.Text);
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(preview.Text));
        Assert.Equal(expectedHash, Convert.ToHexStringLower(hash)[..12]);
    }

    [Theory]
    [InlineData(1, "handoff-not-offered")]
    [InlineData(2, "handoff-pending")]
    public async Task RecordedNegativeCasesNeverEstablishReceipt(int number, string error)
    {
        using var drafts = JsonDocument.Parse(await File.ReadAllTextAsync(
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "EvidenceActionParts.json")));
        var sample = drafts.RootElement[number - 1];
        string Field(string key) => sample.GetProperty(key).GetString()!;
        string from = Field("from"), to = Field("to"), text = Field("text");
        var prior = JsonSerializer.Serialize(new { items = new[] {
            new { id = "prior", signal = "Shown", paragraph = 1, quote = Field("prior"), reason = "已核" } } });
        // 597 incorrectly assigned NoReceipt to the giver. Do not let invalid evidence pass.
        var events = number == 1
            ? Evidence((1, "Put", from), (3, "Mention", to), (4, "Take", from), (5, "NoReceipt", from))
            : Evidence((1, "Put", from), (3, "Touch", to), (4, "Take", from), (5, "Offer", from), (6, "NoReceipt", to));
        var result = await SceneReader.InspectAsync(Version(text), text, [
            new("prior", ReaderRule.Action, "报告"),
            new("transfer", ReaderRule.Action, "交接", "prior", TransferItem: Field("item"),
                Handoff: new([from, to], from, from, to, new(Version(Original), 1, End), ActionParts: true))
        ], (s, _, _) => Task.FromResult(s == SceneReader.Prompt ? prior : events));
        Assert.False(result.Clear);
        Assert.Equal(error, result.Error);
    }
}
