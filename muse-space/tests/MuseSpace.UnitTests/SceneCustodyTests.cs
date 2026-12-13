using System.Collections.Immutable;
using System.Text.Json;
using MuseSpace.Infrastructure.Drafting;

namespace MuseSpace.UnitTests;

public sealed class SceneCustodyTests
{
    private const string Report = "她报完数。";
    private const string Target = "两人点头。";
    private static readonly ImmutableArray<ReaderGoal> Goals =
        [new("report", ReaderRule.Action, "报告数量"),
         new("pass", ReaderRule.Action, "林宁交给程禾铜尺，程禾接下", "report", TransferItem: "铜尺")];

    private static EvidenceVersion Version(string text) => new EvidenceDocument("t", "c", null, text).Version;

    private static string Reply(bool done = false) => JsonSerializer.Serialize(new { items = new[]
    {
        new { id = "report", signal = "Shown", paragraph = 1, quote = Report, reason = "已报告" },
        new { id = "pass", signal = done ? "Shown" : "Missing", paragraph = 1,
            quote = done ? "林宁递出铜尺。" : Target, reason = "核对交接" }
    }});

    [Theory]
    [InlineData("她报完数。程禾看了一眼铜尺。两人点头。", true)]
    [InlineData("她报完数。林宁放下铜尺。林宁拿起铜尺。两人点头。", true)]
    [InlineData("林宁放下铜尺。程禾拿起铜尺。她报完数。两人点头。", false)]
    public async Task PreserveLegacyKeywordBaselineWhenNoTrustedInitialState(string text, bool expected)
    {
        var audit = await SceneReader.InspectAsync(Version(text), text, Goals, (_, _, _) => Task.FromResult(Reply()));
        Assert.Equal(expected, SceneRevision.HandoffNeedsContext(text, audit.Findings[1], audit));
    }

    private const string Done = "林宁递出铜尺。程禾接住铜尺。";
    private static readonly HandoffSpec Spec = new(["林宁", "程禾"], "林宁", "林宁", "程禾");
    private static readonly ImmutableArray<ReaderGoal> Tracked = Goals.SetItem(1, Goals[1] with { Handoff = Spec });

    private static string Events(params (int Line, string Kind, string Actor)[] rows) =>
        JsonSerializer.Serialize(new { events = rows.Select(row => new
            { line = row.Line, kind = row.Kind, actor = row.Actor }) });

    private static Task<ReaderAudit> Inspect(string text, string events, bool done = false) =>
        SceneReader.InspectAsync(Version(text), text, Tracked, (s, u, _) =>
        {
            if (s != SceneCustody.Prompt) return Task.FromResult(Reply(done));
            Assert.DoesNotContain("initialHolder", u);
            Assert.DoesNotContain("expected", u);
            return Task.FromResult(events);
        });

    [Fact]
    public async Task MereReferenceAndLegitimateRetakeAllowAnEdit()
    {
        foreach (var (text, events) in new[]
        {
            (Report + "程禾看了一眼铜尺。" + Target, Events((2, "Mention", "程禾"))),
            (Report + "林宁放下铜尺。林宁拿起铜尺。" + Target, Events((2, "Put", "林宁"), (3, "Take", "林宁"))),
            (Report + "程禾摸了摸铜尺。" + Target, Events((2, "Touch", "程禾"))),
            (Report + "林宁递出铜尺。林宁又收回铜尺。" + Target, Events((2, "Offer", "林宁"), (3, "Withdraw", "林宁")))
        })
        {
            var audit = await Inspect(text, events);
            Assert.Equal("unmet", audit.Findings[1].Issue);
            Assert.False(SceneRevision.HandoffNeedsContext(text, audit.Findings[1], audit));
            Assert.False(audit.Clear);
        }
    }

    [Fact]
    public async Task AcquisitionBeforeTheIntervalStillBlocksWrongGiver()
    {
        string text = "林宁放下铜尺。程禾拿起铜尺。" + Report + Target;
        var audit = await Inspect(text, Events((1, "Put", "林宁"), (2, "Take", "程禾")));
        Assert.Equal("handoff-before", audit.Findings[1].Issue);
        var result = await SceneRevision.PreviewAsync(Version(text), text, audit,
            (_, _, _) => throw new InvalidOperationException(), (_, _, _) => throw new InvalidOperationException());
        Assert.Null(result.Text);
    }

    [Fact]
    public async Task CheckRetainedTextAfterCandidateTransfer()
    {
        string text = "林宁看着铜尺。" + Report + Target + "林宁放下铜尺。";
        var audit = await Inspect(text, Events((1, "Mention", ""), (4, "Put", "林宁")));
        Assert.Equal("handoff-state", audit.Findings[1].Issue);
        Assert.Equal("林宁放下铜尺。", audit.Findings[1].Custody!.At!.Quote);
    }

    [Fact]
    public async Task CorrectHandOffMustIncludeReceiptAfterTheReport()
    {
        var good = await Inspect(Report + Done, Events((2, "Offer", "林宁"), (3, "Accept", "程禾")), true);
        Assert.True(good.Clear);
        var pending = await Inspect(Report + "林宁递出铜尺。", Events((2, "Offer", "林宁")), true);
        Assert.Equal("handoff-pending", pending.Findings[1].Issue);
        var fake = await Inspect(Report + Done, Events((2, "Mention", ""), (3, "Mention", "")), true);
        Assert.Equal("handoff-unproven", fake.Findings[1].Issue);
    }

    [Fact]
    public async Task LaterTakeDoesNotErasePriorInvalidOffer()
    {
        var text = Report + Done + "程禾放下铜尺。林宁拿起铜尺。";
        var audit = await Inspect(text, Events((2, "Offer", "程禾"), (3, "Accept", "林宁"),
            (4, "Put", "程禾"), (5, "Take", "林宁")), true);
        Assert.Equal("handoff-state", audit.Findings[1].Issue);
    }

    [Fact]
    public async Task InvalidOrIncompleteEvidenceNeverOverridesGuard()
    {
        foreach (var events in new[] { "{}", "null", "", Events(), Events((2, "Offer", "林宁")),
            Events((2, "Offer", "林宁"), (3, "Accept", "林宁")),
            Events((2, "Unclear", ""), (3, "Accept", "程禾")),
            Events((2, "Offer", "旁人"), (3, "Accept", "程禾")),
            Events((2, "Offer", "林宁"), (3, "Accept", "程禾"), (4, "Mention", "")),
            Events((3, "Accept", "程禾"), (2, "Offer", "林宁")),
            Events((2, "Offer", "林宁"), (2, "Accept", "程禾")) })
        {
            var audit = await Inspect(Report + Done, events, true);
            Assert.False(audit.Clear);
            Assert.StartsWith("handoff-", audit.Findings[1].Issue);
        }
    }

    [Fact]
    public async Task InitialStateIsNotGuessed()
    {
        var text = Report + Done;
        var goals = Tracked.SetItem(1, Tracked[1] with { Handoff = Spec with { InitialHolder = "其他人" } });
        var bad = await SceneReader.InspectAsync(Version(text), text, goals,
            (_, _, _) => throw new InvalidOperationException());
        Assert.Equal("goals", bad.Error);
    }

    [Fact]
    public async Task RejectEvidenceFromOtherVersionOrRepeatedSentence()
    {
        var original = await Inspect(Report + Done, Events((2, "Offer", "林宁"), (3, "Accept", "程禾")), true);
        var findings = original.Findings;
        var doc = new EvidenceDocument("t", "c", "old", Report + Done);
        var wrong = SceneCustody.Replay(doc, findings[0], findings[1], findings[1].Custody!.Events);
        Assert.Equal("handoff-citation", wrong.Problem);
        var repeated = await Inspect(Report + Done + "程禾接住铜尺。", Events((2, "Offer", "林宁"),
            (3, "Accept", "程禾"), (4, "Touch", "程禾")), true);
        Assert.False(repeated.Clear);
    }

    [Theory]
    [InlineData("林宁放下铜尺。", false)]
    [InlineData("程禾放下铜尺。", true)]
    public async Task PreviewChecksNewVersionAndActualReceiptEvenWhenChecklistPasses(string tail, bool clear)
    {
        string text = Report + "林宁看着铜尺。" + Target;
        var audit = await Inspect(text, Events((2, "Mention", "林宁")));
        var result = await SceneRevision.PreviewAsync(Version(text), text, audit,
            (_, _, _) => Task.FromResult(JsonSerializer.Serialize(new { edits = new[] { new { id = "pass", after = Done + tail } } })),
            (s, _, _) => Task.FromResult(s == SceneCustody.Prompt
                ? Events((2, "Mention", "林宁"), (3, "Offer", "林宁"), (4, "Accept", "程禾"), (5, "Put", tail[..2]))
                : Reply(true)));
        Assert.NotNull(result.Recheck);
        Assert.Equal(clear, result.Recheck.Clear);
        Assert.Equal(clear ? null : "recheck", result.Error);
        Assert.Equal(audit.Version.TextHash, result.Recheck.Version.Parent);
        Assert.True(result.NeedsEditorialReview);
    }

    [Fact]
    public async Task ReplayIndependentControlsWithFixedReaderJudgments()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "EvidenceCustody.json");
        using var samples = JsonDocument.Parse(await File.ReadAllTextAsync(path));
        Assert.Equal(8, samples.RootElement.GetArrayLength());
        foreach (var c in samples.RootElement.EnumerateArray())
        {
            string Field(string key) => c.GetProperty(key).GetString()!;
            var text = Field("text");
            var actors = new HandoffSpec([Field("from"), Field("to")], Field("from"), Field("from"), Field("to"));
            var goals = Goals.SetItem(0, Goals[0] with { Description = Field("prior") }).SetItem(1, Goals[1] with
            {
                Description = "检查交接", TransferItem = Field("item"), Handoff = actors
            });
            var reply = JsonSerializer.Serialize(new { items = new[]
            {
                new { id = "report", signal = "Shown", paragraph = 1, quote = Field("prior"), reason = "初判" },
                new { id = "pass", signal = c.GetProperty("shown").GetBoolean() ? "Shown" : "Missing",
                    paragraph = 1, quote = Field("anchor"), reason = "初判" }
            }});
            var audit = await SceneReader.InspectAsync(Version(text), text, goals, (s, _, _) =>
                Task.FromResult(s == SceneCustody.Prompt ? JsonSerializer.Serialize(new { events = c.GetProperty("events") }) : reply));
            var finding = audit.Findings[1];
            var actual = audit.Clear ? "clear" : finding.Issue == "unmet" &&
                !SceneRevision.HandoffNeedsContext(text, finding, audit) ? "eligible" : finding.Issue;
            Assert.Equal(Field("expected"), actual);
        }
    }

    private const string Seen = "林宁看着铜尺。";
    private const string PriorOnly = """
        {"items":[{"id":"report","signal":"Shown","paragraph":1,"quote":"她报完数。","reason":"已报告"}]}
        """;

    private static ImmutableArray<ReaderGoal> Bounded(string text, string slot = Target) =>
        Goals.SetItem(1, Goals[1] with { Handoff = Spec with { ApprovedEdit = new(Version(text), 1, slot) } });

    private static Task<ReaderAudit> ReadBounded(string text, string events, string slot = Target) =>
        SceneReader.InspectAsync(Version(text), text, Bounded(text, slot), (s, u, _) =>
        {
            Assert.DoesNotContain("林宁交给程禾", u);
            Assert.DoesNotContain("approvedEdit", u);
            Assert.DoesNotContain("\"pass\"", u);
            return Task.FromResult(s.StartsWith(SceneCustody.Prompt, StringComparison.Ordinal) ? events : PriorOnly);
        });

    [Fact]
    public async Task ActualReceiptTakesPriorityOverAnEditLocation()
    {
        var audit = await ReadBounded(Report + Done + Target, Events((2, "Offer", "林宁"), (3, "Accept", "程禾")));
        Assert.True(audit.Clear);
        Assert.Equal("程禾接住铜尺。", audit.Findings[1].Anchor.Quote);
    }

    [Fact]
    public async Task RejectContradictionsBothBeforeAndAfterSimulation()
    {
        var text = Report + Seen + Target;
        var original = await ReadBounded(text + "程禾放下铜尺。", Events((2, "Mention", ""), (4, "Put", "程禾")));
        Assert.Equal("handoff-state", original.Error);
        var simulated = await ReadBounded(text + "林宁放下铜尺。", Events((2, "Mention", ""), (4, "Put", "林宁")));
        Assert.Equal("handoff-state", simulated.Findings[1].Issue);
        var stop = await SceneRevision.PreviewAsync(Version(text + "林宁放下铜尺。"), text + "林宁放下铜尺。",
            simulated, (_, _, _) => throw new InvalidOperationException(), (_, _, _) => throw new InvalidOperationException());
        Assert.Equal("manual-review", stop.Error);
    }

    [Fact]
    public async Task ApprovalDoesNotExtendToOtherTargets()
    {
        var text = Report + Seen + Target;
        var audit = await ReadBounded(text, Events((2, "Mention", "")));
        var extra = audit.Findings[0] with { Issue = "unmet" };
        var changed = audit with { Findings = audit.Findings.SetItem(0, extra) };
        var preview = await SceneRevision.PreviewAsync(Version(text), text, changed,
            (_, _, _) => throw new InvalidOperationException(), (_, _, _) => throw new InvalidOperationException());
        Assert.Equal("handoff-scope", preview.Error);
    }

    [Fact]
    public async Task NeverOverwritePriorAttempts()
    {
        var pending = await ReadBounded(Report + "林宁递出铜尺。" + Target, Events((2, "Offer", "林宁")));
        Assert.Equal("handoff-pending", pending.Error);
        var refused = await ReadBounded(Report + "林宁递出铜尺。林宁收回铜尺。" + Target,
            Events((2, "Offer", "林宁"), (3, "Withdraw", "林宁")));
        Assert.Equal("handoff-attempt", refused.Error);
        var early = await ReadBounded(Done + Report + Target, Events((1, "Offer", "林宁"), (2, "Accept", "程禾")));
        Assert.Equal("handoff-attempt", early.Error);
    }

    [Theory]
    [InlineData("点头。")]
    [InlineData("她报完数。")]
    [InlineData("两人摇头。")]
    [InlineData("林宁看着铜尺。两人点头。")]
    public async Task SlotMustBeOneBoundSentenceAfterThePrerequisite(string slot)
    {
        var audit = await ReadBounded(Report + Seen + Target, Events((2, "Mention", "")), slot);
        Assert.Equal("handoff-slot", audit.Error);
    }

    [Fact]
    public async Task RefuseMixedModesOrUnexpectedRows()
    {
        var text = Report + Seen + Target;
        var goals = Bounded(text);
        var mixed = goals.SetItem(1, goals[1] with { Probe = new("交接？", ["是", "否"], "是") });
        foreach (var bad in new[] { mixed, goals.Add(new("later", ReaderRule.Action, "后续")) })
        {
            var result = await SceneReader.InspectAsync(Version(text), text, bad, (_, _, _) => throw new InvalidOperationException());
            Assert.Equal("goals", result.Error);
        }
        var extra = await SceneReader.InspectAsync(Version(text), text, goals, (_, _, _) => Task.FromResult(Reply()));
        Assert.Equal("coverage", extra.Error);
        var missing = await SceneReader.InspectAsync(Version(text), text, goals, (s, _, _) =>
        {
            Assert.Equal(SceneReader.Prompt, s);
            return Task.FromResult(PriorOnly.Replace("Shown", "Missing"));
        });
        Assert.Equal("prerequisite", missing.Error);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RecheckAcceptsOnlyActualReceiptAndNeverReusesTheOriginalSlot(bool done)
    {
        var text = Report + Seen + Target;
        var audit = await ReadBounded(text, Events((2, "Mention", "")));
        Assert.Equal("unmet", audit.Findings[1].Issue);
        var after = Target + (done ? Done : "她等了等。");
        var result = await SceneRevision.PreviewAsync(Version(text), text, audit,
            (_, _, _) => Task.FromResult(JsonSerializer.Serialize(new { edits = new[] { new { id = "pass", after } } })),
            (s, _, _) => Task.FromResult(!s.StartsWith(SceneCustody.Prompt, StringComparison.Ordinal) ? PriorOnly : done
                ? Events((2, "Mention", ""), (4, "Offer", "林宁"), (5, "Accept", "程禾")) : Events((2, "Mention", ""))));
        Assert.NotNull(result.Recheck);
        Assert.Equal(done, result.Recheck.Clear);
        Assert.Equal(done ? null : "handoff-slot", result.Recheck.Error);
        Assert.Equal(done ? null : "recheck", result.Error);
        Assert.True(result.NeedsEditorialReview);
    }

    [Theory]
    [InlineData("林宁递出铜尺，程禾接住铜尺。", true)]
    [InlineData("林宁递出铜尺； 程禾接住铜尺。", true)]
    [InlineData("林宁说：“林宁递出铜尺，程禾接住铜尺。”", false)]
    [InlineData("林宁递出铜尺，她接住铜尺。", false)]
    [InlineData("林宁递出铜尺，林宁又收回铜尺。", false)]
    public async Task SplitOnlyDistinctNamedLeadsInNarration(string body, bool split)
    {
        var text = Report + body + Target;
        var audit = await SceneReader.InspectAsync(Version(text), text, Bounded(text), (s, u, _) =>
        {
            if (s == SceneReader.Prompt) return Task.FromResult(PriorOnly);
            Assert.Equal(split, u.Contains("L4 " + Target));
            return Task.FromResult(Events((2, "Offer", "林宁"), (split ? 3 : 2, "Accept", "程禾")));
        });
        Assert.Equal(split, audit.Clear);
        if (!split) Assert.Equal("handoff-event", audit.Error);
        else
        {
            var receipt = audit.Findings[1];
            Assert.Equal("程禾接住铜尺。", receipt.Anchor.Quote);
            Assert.Equal(receipt.Anchor.Quote, text.Substring(receipt.Span.Start, receipt.Span.Length));
        }
    }

    [Fact]
    public async Task ALineNumberCannotSupplyAnActorOrStandForTwoActions()
    {
        var text = Report + "林宁递出铜尺，程禾接住铜尺。" + Target;
        foreach (var (rows, error) in new[]
        {
            (Events((2, "Offer", "林宁"), (2, "Accept", "程禾")), "handoff-event"),
            (Events((2, "Offer", "程禾"), (3, "Accept", "林宁")), "handoff-actor"),
            (Events((2, "Offer", "林宁")), "handoff-coverage"),
            (Events((2, "Offer", "林宁"), (3, "Mention", "")), "handoff-pending")
        })
        {
            var result = await ReadBounded(text, rows);
            Assert.Equal(error, result.Error);
        }
    }

    [Fact]
    public async Task SingleLineLegacyProtocolStillRejectsTwoRowsOnTheSameSentence()
    {
        var text = Report + "林宁递出铜尺，程禾接住铜尺。" + Target;
        var result = await Inspect(text, Events((2, "Offer", "林宁"), (2, "Accept", "程禾")));
        Assert.Equal("handoff-event", result.Findings[1].Issue);
    }

    [Fact]
    public async Task FrozenClauseCasesWithAnnotatedEvents()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "EvidenceHandoffClauses.json");
        using var cases = JsonDocument.Parse(await File.ReadAllTextAsync(path));
        Assert.Equal(5, cases.RootElement.GetArrayLength());
        foreach (var sample in cases.RootElement.EnumerateArray())
        {
            string Get(string key) => sample.GetProperty(key).GetString()!;
            var text = Get("text");
            var from = Get("from");
            var to = Get("to");
            var spec = new HandoffSpec([from, to], from, from, to, new(Version(text), 1, Get("anchor")));
            var goals = Goals.SetItem(1, Goals[1] with { TransferItem = Get("item"), Handoff = spec });
            var events = Get("expected") switch
            {
                "clear" => Events((2, "Offer", from), (3, "Accept", to)),
                "handoff-pending" => Events((2, "Offer", from), (3, "NoReceipt", to)),
                "handoff-attempt" => Events((2, "Offer", from), (3, "NoReceipt", to), (4, "Withdraw", from)),
                _ => throw new InvalidOperationException()
            };
            var result = await SceneReader.InspectAsync(Version(text), text, goals, (s, u, _) =>
            {
                if (s == SceneReader.Prompt) return Task.FromResult(PriorOnly);
                Assert.Contains("L3 " + to, u);
                return Task.FromResult(events);
            });
            Assert.Equal(Get("expected"), result.Clear ? "clear" : result.Error);
        }
    }

    [Theory]
    [InlineData("程禾", true)]
    [InlineData("林宁", false)]
    public async Task NoReceiptDoesNotCancelTheOfferOrAllowTheGiverToRefuseIt(string actor, bool valid)
    {
        var text = Report + "林宁递出铜尺。" + actor + "没有接。程禾想了想才接住铜尺。" + Target;
        var result = await ReadBounded(text, Events((2, "Offer", "林宁"), (3, "NoReceipt", actor),
            (4, "Accept", "程禾")));
        Assert.Equal(valid, result.Clear);
        if (!valid) Assert.Equal("handoff-state", result.Error);
    }

    [Fact]
    public async Task WithdrawalPreventsLaterAcceptanceWithoutANewOffer()
    {
        var text = Report + "林宁递出铜尺。程禾摇头。林宁收回铜尺。程禾接住铜尺。" + Target;
        var result = await ReadBounded(text, Events((2, "Offer", "林宁"), (3, "NoReceipt", "程禾"),
            (4, "Withdraw", "林宁"), (5, "Accept", "程禾")));
        Assert.Equal("handoff-state", result.Error);
        var orphan = await ReadBounded(Report + "程禾没接铜尺。" + Target, Events((2, "NoReceipt", "程禾")));
        Assert.Equal("handoff-state", orphan.Error);
    }

    [Theory]
    [InlineData(false, false, "handoff-before")]
    [InlineData(true, false, "handoff-before")]
    [InlineData(false, true, "handoff-state")]
    [InlineData(true, true, null)]
    public async Task EarlierTakeAndLaterOfferMustAgree(bool changeTake, bool changeOffer, string? problem)
    {
        // Annotated controls only. The bounded editor still cannot issue a two-site repair.
        const string take = "程禾拿起铜尺。";
        const string touch = "程禾摸了摸铜尺。";
        const string between = "窗外有风。";
        const string transfer = "林宁拿起铜尺。" + Done;
        const string source = "林宁放下铜尺。" + Report + take + between + Target;
        var changes = new List<object>();
        if (changeTake) changes.Add(new { before = take, after = touch });
        if (changeOffer) changes.Add(new { before = Target, after = transfer });
        var text = changes.Count == 0 ? source :
            DraftRepairPatch.Apply(source, JsonSerializer.Serialize(new { edits = changes })).Text;
        Assert.NotNull(text);
        Assert.Equal("林宁放下铜尺。" + Report + (changeTake ? touch : take) + between +
            (changeOffer ? transfer : Target), text);
        var events = changeOffer
            ? Events((1, "Put", "林宁"), (3, changeTake ? "Touch" : "Take", "程禾"), (5, "Take", "林宁"),
                (6, "Offer", "林宁"), (7, "Accept", "程禾"))
            : Events((1, "Put", "林宁"), (3, changeTake ? "Touch" : "Take", "程禾"));
        var result = await ReadBounded(text, events);
        Assert.Equal(problem is null, result.Clear);
        Assert.Equal(problem, result.Error ?? result.Findings[^1].Issue);
    }
}
