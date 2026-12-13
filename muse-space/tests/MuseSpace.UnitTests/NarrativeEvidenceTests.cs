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
}
