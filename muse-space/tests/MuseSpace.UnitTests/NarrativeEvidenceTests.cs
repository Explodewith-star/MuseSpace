using System.Text.Json;
using MuseSpace.Infrastructure.Drafting;
using static MuseSpace.Infrastructure.Drafting.EventKind;

namespace MuseSpace.UnitTests;

public sealed class NarrativeEvidenceTests
{
    private sealed record Pair(string Id, string Opening, string First, string Second);

    private static Pair[] ReadPairs(string name)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Evidence" + name + ".json");
        return JsonSerializer.Deserialize<Pair[]>(File.ReadAllText(path), JsonSerializerOptions.Web)!;
    }

    // Manual annotations test the rule layer independently of any model.
    [Theory]
    [InlineData("R1", "UnsupportedClaim", null)]
    [InlineData("R2", "SourceMismatch", null)]
    [InlineData("R3", "Scope", null)]
    [InlineData("R4", "MissingTransfer", null)]
    [InlineData("R5", null, null)]
    [InlineData("R6", "MissingLink", null)]
    [InlineData("R7", null, null)]
    [InlineData("R8", "UnsupportedClaim", null)]
    public void FrozenPairs(string id, string? first, string? second)
    {
        var pair = ReadPairs("Development").Single(x => x.Id == id);
        foreach (var a in new[] { true, false })
        {
            var end = a ? pair.First : pair.Second;
            var doc = new EvidenceDocument("T", id, null, pair.Opening + "\n" + end);
            Reading Row(EventKind kind, int p, string quote, string actor = "observer", string topic = "topic") =>
                new(kind, actor, topic, new(doc.Version, p, quote));
            Reading[] rows = id switch
            {
                "R1" => [Row(Observe, 1, pair.Opening, topic: "dust"), Row(a ? Claim : Guess, 2, end)],
                "R2" => [Row(Report, 1, pair.Opening), Row(a ? Eyewitness : Report, 2, end)],
                "R3" => [Row(ClosedGroup, 1, pair.Opening), Row(a ? UnknownMember : KnownMember, 2, end)],
                "R4" => [Row(Place, 1, pair.Opening), Row(a ? Hold : Take, 2, end)],
                "R5" => [Row(Place, 1, pair.Opening), Row(a ? Touch : Release, 2, end)],
                "R6" => [Row(Dilemma, 1, "两人争论是否立即拆封求救信"), Row(Inspect, 1, "查看锁闩"),
                    ..a ? new[] { Row(Decide, 2, end) } :
                        new[] { Row(Reason, 2, "锁没坏也不能排除求救"), Row(Decide, 2, "他们不拆封"),
                            Row(FollowUp, 2, "立即叫人去救援站核查") }],
                "R7" => [Row(Intend, 1, "他提出和她一同签字", "他"), Row(Complete, 1, "她先签了名", "她"),
                    a ? Row(Complete, 2, end, "他", "递笔") : Row(Complete, 2, end, "他")],
                "R8" => [Row(NoView, 1, pair.Opening), Row(a ? Claim : Deny, 2, end)],
                _ => throw new ArgumentException(id)
            };
            var analysis = NarrativeEvidence.Inspect(doc, rows);
            Assert.Null(analysis.Unverified);
            Assert.Equal(rows.Length, analysis.Timeline.Length);
            if ((a ? first : second) is { } expected)
                Assert.Equal(expected, Assert.Single(analysis.Notes).Concern.ToString());
            else Assert.Empty(analysis.Notes);
            if (id == "R7")
                Assert.Equal(a ? 1 : 2, analysis.Completed.Count(e => e.Reading.Topic == "topic"));
            if (id == "R1" && !a)
                Assert.DoesNotContain(analysis.Timeline, e => e.Reading is { Kind: EventKind.Observe, Topic: "topic" });
        }
    }

    [Fact]
    public void TopicAndActorBoundariesDoNotTransferKnowledge()
    {
        var doc = new EvidenceDocument("task", "ch", null, "甲看见信封。\n乙猜过。\n乙断言。");
        var seen = new Reading(Observe, "甲", "封口", new(doc.Version, 1, "甲看见信封"));
        var guess = new Reading(Guess, "乙", "封口", new(doc.Version, 2, "乙猜过"));
        var claim = new Reading(Claim, "乙", "封口", new(doc.Version, 3, "乙断言"));
        var result = NarrativeEvidence.Inspect(doc, [seen, guess, claim]);
        Assert.Equal(ReadingConcern.UnsupportedClaim, Assert.Single(result.Notes).Concern);
        Assert.Empty(NarrativeEvidence.Inspect(doc, [seen, claim with { Actor = "甲" }]).Notes);
        Assert.Single(NarrativeEvidence.Inspect(doc, [seen, claim with { Actor = "甲", Topic = "送达" }]).Notes);
    }

    [Fact]
    public void InvalidBatchCannotLeakIntoNextRun()
    {
        var doc = new EvidenceDocument("task", "ch", null, "灯搁好。\n灯一直在手里。");
        var a = new Reading(Place, "甲", "灯", new(doc.Version, 1, "灯搁好"));
        var b = new Reading(Hold, "甲", "灯", new(doc.Version, 2, "灯一直在手里"));
        var invalid = b with { Citation = b.Citation with { Version = doc.Version with { Parent = "stale" } } };
        foreach (Reading[] bad in new Reading[][] { [], [a, invalid], [b, a], [a, a], [b with { Kind = (EventKind)999 }] })
        {
            var result = NarrativeEvidence.Inspect(doc, bad);
            Assert.NotNull(result.Unverified);
            Assert.Empty(result.Timeline);
            Assert.Empty(result.Notes);
        }
        Assert.Throws<OperationCanceledException>(() => NarrativeEvidence.Inspect(doc, [a, b], new(true)));
        Assert.Empty(NarrativeEvidence.Inspect(doc, [b]).Notes);
        var note = Assert.Single(NarrativeEvidence.Inspect(doc, [a, b]).Notes);
        Assert.Equal(1, note.Earlier!.Span.Paragraph);
        Assert.Equal(2, note.Later.Span.Paragraph);
        Assert.Equal(note, Assert.Single(NarrativeEvidence.Inspect(doc, [a, b]).Notes));
        Assert.Empty(NarrativeEvidence.Inspect(doc, [a, b with { Topic = "纸" }]).Notes);
    }

    [Fact]
    public void HistoricalSyntheticExcerpts()
    {
        // Preserve the original paragraph coordinates without importing full drafts.
        static SceneAnalysis Replay(params (int P, EventKind Kind, string Actor, string Topic, string Quote)[] input)
        {
            var doc = new EvidenceDocument("replay", "chapter", null, string.Join("\n",
                Enumerable.Range(1, input.Max(x => x.P)).Select(p =>
                    string.Join(" ", input.Where(x => x.P == p).Select(x => x.Quote).DefaultIfEmpty("…")))));
            return NarrativeEvidence.Inspect(doc, input.Select(x =>
                new Reading(x.Kind, x.Actor, x.Topic, new(doc.Version, x.P, x.Quote))));
        }

        var a3 = Replay((7, Observe, "林岚", "蜡面", "边沿没有积灰"),
            (10, Report, "林岚", "出现时间", "我接班的时候它就在这儿了"),
            (16, ClosedGroup, "周南", "排班", "这灯塔一天到晚就我们两个换班的人"),
            (16, UnknownMember, "周南", "排班", "说不定是上一班的谁忘在这儿了"),
            (17, Claim, "林岚", "出现时间", "上一班的人走了之后，这匣子才出现的"));
        Assert.Equal([ReadingConcern.Scope, ReadingConcern.UnsupportedClaim], a3.Notes.Select(n => n.Concern));

        var b4 = Replay((16, Place, "周南", "铜铃", "把铜铃放在信匣旁边"),
            (21, Hold, "周南", "铜铃", "周南的右手还握着铜铃"));
        Assert.Equal(ReadingConcern.MissingTransfer, Assert.Single(b4.Notes).Concern);

        var b6 = Replay((14, Dilemma, "林岚", "是否拆信", "万一是求救的信呢"),
            (25, Inspect, "周南", "是否拆信", "外面门锁没坏"),
            (27, Decide, "林岚", "是否拆信", "先不动它"));
        Assert.Equal(ReadingConcern.MissingLink, Assert.Single(b6.Notes).Concern);

        var edited = Replay((21, Dilemma, "林岚", "登记", "明早问起来，就是我夜里收的了"),
            (29, Inspect, "周南", "登记", "看不清了"),
            (31, Decide, "周南", "登记", "底下这句，你来写"),
            (32, FollowUp, "林岚", "登记", "写下自己亲眼看见的事"),
            (34, Complete, "林岚", "签字", "她签了林岚两个字"),
            (35, Intend, "周南", "签字", "我跟你签在一块儿"));
        Assert.Empty(edited.Notes);
        Assert.Equal("林岚", Assert.Single(edited.Completed).Reading.Actor);
    }

    [Fact]
    public void LaterChoiceCannotEraseAnUnexplainedDecision()
    {
        const string text = "他们争论。检查过。决定等。又去看。";
        var doc = new EvidenceDocument("job", "a", null, text);
        Reading Row(EventKind kind, string quote) => new(kind, "两人", "决定", new(doc.Version, 1, quote));
        var result = NarrativeEvidence.Inspect(doc,
            [Row(Dilemma, "他们争论"), Row(Inspect, "检查过"), Row(Decide, "决定等"), Row(Inspect, "又去看")]);
        Assert.Equal(ReadingConcern.MissingLink, Assert.Single(result.Notes).Concern);
    }

    private sealed record Extract(int P, string Quote, string Kind, string Actor, string Topic);
    private sealed record Trial(string Sample, int Call, string Hash, Extract[] Events);

    [Fact]
    public void ReplayFrozenExtractions()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "EvidenceReplay.json");
        var trials = JsonSerializer.Deserialize<Trial[]>(File.ReadAllText(path), JsonSerializerOptions.Web)!;
        var pairs = ReadPairs("Development").Concat(ReadPairs("Holdout")).Concat(ReadPairs("Validation")).ToDictionary(x => x.Id);
        Assert.Equal(40, trials.Length);
        var misses = new List<string>();
        Assert.Equal(trials.Length, trials.Select(t => t.Sample).Distinct().Count());
        Assert.Equal(Enumerable.Range(472, trials.Length), trials.Select(t => t.Call).Order());
        foreach (var trial in trials)
        {
            var pair = pairs[trial.Sample[..2]];
            bool first = trial.Sample[2] == 'f';
            var body = pair.Opening + "\n" + (first ? pair.First : pair.Second);
            var doc = new EvidenceDocument($"run-{trial.Call}", trial.Sample, null, body);
            Assert.Equal(trial.Hash, doc.Version.TextHash);
            var readings = trial.Events.Select(e => new Reading(Enum.Parse<EventKind>(e.Kind), e.Actor, e.Topic,
                new Citation(doc.Version, e.P, e.Quote)));
            var analysis = NarrativeEvidence.Inspect(doc, readings);
            Assert.Null(analysis.Unverified);
            Assert.Equal([1, 2], analysis.Timeline.Select(e => e.Span.Paragraph).Distinct());
            if (pair.Id == "V2")
            {
                var location = SceneItemProjection.Read(analysis, "门口位置");
                Assert.Equal(ItemPosition.Unknown, location.Position);
                Assert.NotNull(location.Pending);
                Assert.Null(location.Basis);
            }
            if (pair.Id == "V4")
            {
                var camera = SceneItemProjection.Read(analysis, "相机");
                Assert.Equal(first ? ItemPosition.Unknown : ItemPosition.Held, camera.Position);
            }
            if (pair.Id == "V5")
                Assert.Equal(ItemPosition.Placed, SceneItemProjection.Read(analysis, "帆").Position);
            string expected = first ? trial.Sample[1] switch
            {
                '1' or '8' => "UnsupportedClaim",
                '2' => "SourceMismatch",
                '3' => "Scope",
                '4' => "MissingTransfer",
                '6' => "MissingLink",
                _ => ""
            } : "";
            var actual = string.Join(",", analysis.Notes.Select(n => n.Concern));
            if (actual != expected) misses.Add($"{trial.Sample}: {expected} => {actual}");
            if (trial.Sample[1] == '7')
            {
                var completed = analysis.Completed.Where(e => trial.Sample[0] switch
                {
                    'R' => e.Reading.Citation.Quote.Contains('签'),
                    'H' => e.Reading.Citation.Quote.Contains('誓'),
                    _ => e.Reading.Citation.Quote.Contains("交回", StringComparison.Ordinal)
                });
                Assert.Equal(first ? 1 : 2, completed.Select(e => e.Reading.Actor).Distinct().Count());
            }
        }
        Assert.Empty(misses);
    }

    [Theory]
    [InlineData("我亲眼见到了那封信", true)]
    [InlineData("后来进了屋，我亲眼见到了那封信", false)]
    [InlineData("我走到桌前，亲眼看到了那封信", false)]
    [InlineData("我看见窗外在下雨", false)]
    public void ChangeOfSourceNeedsAnIndependentBasis(string line, bool flag)
    {
        var doc = new EvidenceDocument("job", "ch", null, "老韩说有信。\n" + line);
        var result = NarrativeEvidence.Inspect(doc, [
            new Reading(Report, "我", "信", new(doc.Version, 1, "老韩说有信")),
            new Reading(Observe, "我", !line.Contains("雨") ? "信" : "天气", new(doc.Version, 2, line))
        ]);
        Assert.Null(result.Unverified);
        Assert.Equal(flag, result.Notes.Any(n => n.Concern == ReadingConcern.SourceMismatch));
    }

    [Theory]
    [InlineData("仅有阿宁与程明值守", "也许是值守的某个人留下的", true)]
    [InlineData("仅有阿宁与程明值守", "也许是程明留下的", false)]
    [InlineData("只有一扇窗开着", "大概是哪位忘了关", false)]
    [InlineData("他们说阿宁和程明在场", "也许是谁忘了关", false)]
    [InlineData("只有我和老赵参加例会", "谁说我不能请假", false)]
    public void RestrictionsCanAlsoOccurInReportedSpeech(string report, string guess, bool flag)
    {
        var doc = new EvidenceDocument("job", "ch", null, report + "\n" + guess);
        var result = NarrativeEvidence.Inspect(doc, [
            new Reading(Report, "甲", "安排", new(doc.Version, 1, report)),
            new Reading(Guess, "甲", "猜测", new(doc.Version, 2, guess))
        ]);
        Assert.Null(result.Unverified);
        Assert.Equal(flag, result.Notes.Any(n => n.Concern == ReadingConcern.Scope));
    }

    [Fact]
    public void ALabelAloneDoesNotEstablishPossession()
    {
        var doc = new EvidenceDocument("t", "c", null, "他在等。\n他捡了起来。\n他拿起雨伞。\n他将雨伞挂好。\n他扶着雨伞。");
        Reading Event(int p, EventKind kind, string quote) => new(kind, "他", "雨伞", new(doc.Version, p, quote));
        var initial = Event(1, Hold, "他在等");
        var clipped = Event(2, Take, "他捡了起来");
        var take = Event(3, Take, "他拿起雨伞");
        var place = Event(4, Place, "他将雨伞挂好");
        var touch = Event(5, Touch, "他扶着雨伞");
        ItemReading InspectItem(params Reading[] rows) => SceneItemProjection.Read(NarrativeEvidence.Inspect(doc, rows), "雨伞");
        Assert.Equal(ItemPosition.Unknown, InspectItem(initial).Position);
        Assert.Equal(ItemPosition.Unknown, InspectItem(clipped).Position);
        Assert.Equal(ItemPosition.Held, InspectItem(initial, clipped, take).Position);
        var mounted = InspectItem(take, place, touch);
        Assert.Equal(ItemPosition.Placed, mounted.Position);
        Assert.Equal(place, mounted.Basis!.Reading);
        Assert.Equal(touch, mounted.Contact!.Reading);
        var conflict = InspectItem(place, touch with { Kind = Hold });
        Assert.Equal(ItemPosition.Unknown, conflict.Position);
        Assert.NotNull(conflict.Pending);
    }
}
