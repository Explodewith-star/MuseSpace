using System.Collections.Immutable;
using System.Text.Json;
using MuseSpace.Infrastructure.Drafting;

namespace MuseSpace.UnitTests;

// The observations below are frozen editorial readings of each added sentence.
// No model, provider, business database or product entry point is involved.
public sealed class InfillControlFlowTests
{
    private static string Fixture(string file, string property)
    {
        using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", file)));
        if (property == "third")
            return json.RootElement.GetProperty("Calls").EnumerateArray()
                .Single(c => c.GetProperty("Kind").GetString() == "third").GetProperty("Reply").GetString()!;
        return json.RootElement.GetProperty(property).GetString()!;
    }

    private sealed record Scene(string Text, string Anchor, string Goal, ImmutableArray<AdditionFact> Facts);
    private static AdditionFact Fact(string role, string detail, string question, params string[] choices) =>
        new(role, detail, new(question, [.. choices], choices[0]));

    private static Scene Sample(string scene, bool relation)
    {
        if (scene == "校刊" && relation)
            return new(Fixture("EvidenceEditionReplay.json", "Prose"),
                "他侧过身时，胳膊肘差点碰到陈墨搁在桌上的铅笔盒，又往回收了半寸。", "宋遥和陈墨是同桌。",
                [Fact("关系", "同桌", "两人的座位关系是什么？", "同桌", "仅见相邻")]);
        if (scene == "校刊")
            return new(Fixture("EvidenceEditionAssisted.json", "third"),
                "陈墨把封样端端正正地放到送印单上方，纸页一角对齐，像是怕多出一点。", "陈墨把封样夹在送印单上。",
                [Fact("执行者", "陈墨", "最后是谁动手处理纸张？", "陈墨", "宋遥"),
                 Fact("对象", "封样", "处理的是哪份材料？", "封样", "便条"),
                 Fact("结果", "夹在送印单上", "松手后两份纸是什么状态？", "夹在一起", "只按压")]);

        const string text = "值夜的林岚和周淳回到展厅，登记簿还摊在入口那张桌上。周淳收起桌上的手套，站到林岚身旁。" +
            "展柜的门已经合上，钥匙还插在锁孔里。走廊上的钟响过一遍，林岚把值班簿翻到了今天这一页。";
        if (relation)
            return new(text, "周淳收起桌上的手套，站到林岚身旁。", "林岚和周淳是师徒。",
                [Fact("关系", "师徒", "文中交代了哪种关系？", "师徒", "仅见同班值夜")]);
        return new(text, "展柜的门已经合上，钥匙还插在锁孔里。", "林岚把展柜锁好。",
            [Fact("执行者", "林岚", "谁碰了柜门或钥匙？", "林岚", "周淳"),
             Fact("对象", "展柜", "处理的是哪件物品？", "展柜", "抽屉"),
             Fact("结果", "锁好", "柜门最后是什么状态？", "已锁", "仅合上")]);
    }

    [Theory]
    [InlineData("校刊", true, "陈墨往旁边挪了挪铅笔盒，没抬头。", "仅见相邻", "关系")]
    [InlineData("校刊", true, "跟陈墨做同桌做惯了，换张桌子，他也知道那条看不见的线在哪儿。", "同桌", "")]
    [InlineData("校刊", false, "指尖在纸角又压了压，才慢慢收回来。", "陈墨/封样/只按压", "结果")]
    [InlineData("校刊", false, "陈墨把封样和送印单夹在了一起。", "陈墨/封样/夹在一起", "")]
    [InlineData("校刊", false, "宋遥把封样和送印单夹在了一起。", "宋遥/封样/夹在一起", "执行者")]
    [InlineData("校刊", false, "陈墨把便条和送印单夹在了一起。", "陈墨/便条/夹在一起", "对象")]
    [InlineData("展厅", true, "两人今晚排在同一班。", "仅见同班值夜", "关系")]
    [InlineData("展厅", true, "周淳像每次交班那样叫了林岚一声师父。", "师徒", "")]
    [InlineData("展厅", false, "林岚把展柜门又往里按了按。", "林岚/展柜/仅合上", "结果")]
    [InlineData("展厅", false, "林岚拧动钥匙，直到展柜锁舌扣紧。", "林岚/展柜/已锁", "")]
    [InlineData("展厅", false, "周淳拧动钥匙，直到展柜锁舌扣紧。", "周淳/展柜/已锁", "执行者")]
    public async Task FromApprovedOmissionToPreview(string scene, bool relation, string sentence,
        string readings, string failedRole)
    {
        var sample = Sample(scene, relation);
        var version = new EvidenceDocument("offline", scene, null, sample.Text).Version;
        var goal = new ReaderGoal("need", relation ? ReaderRule.Convey : ReaderRule.Action, sample.Goal,
            Probe: new("本项是否已交代？", ["已交代", "有缺口"], "已交代"));
        var original = SceneProbe.Sentences(sample.Text).ToArray();
        var at = Array.FindIndex(original, s => s.Text == sample.Anchor);
        Assert.True(at >= 0);
        var baseline = await SceneReader.InspectAsync(version, sample.Text, [goal], (_, _, _) =>
            Task.FromResult(JsonSerializer.Serialize(new { items = new[] {
                new { id = goal.Id, answer = "有缺口", line = at + 1, reason = "原句定位" } } })));
        var finding = Assert.Single(baseline.Findings);
        Assert.Equal("unmet", finding.Issue);
        var answers = readings.Split('/');
        Assert.Equal(sample.Facts.Length, answers.Length);
        var expectedText = sample.Text.Insert(finding.Span.Start + finding.Span.Length, sentence);
        var result = await SceneInfill.PreviewAsync(sample.Text, baseline,
            [new(goal.Id, finding.Anchor, false, sample.Facts)],
            (_, request, _) =>
            {
                foreach (var fact in sample.Facts)
                {
                    Assert.Contains(fact.Detail, request);
                    Assert.DoesNotContain(fact.Probe.Question, request);
                }
                return Task.FromResult(JsonSerializer.Serialize(new { additions = new[] { new { id = "need", text = sentence } } }));
            }, (_, request, _) =>
            {
                var line = at + 2;
                Assert.Contains($"\nL{line} {sentence}", request);
                Assert.DoesNotContain("expected", request);
                // An optimistic coarse judgement must not override a contrary observation.
                var items = new[] { new { id = "need", answer = "已交代", line, reason = "整体观察" } }.ToList();
                foreach (var (fact, answer) in sample.Facts.Zip(answers))
                {
                    Assert.Contains(fact.Probe.Question, request);
                    items.Add(new { id = "need." + fact.Role, answer, line, reason = "固定逐项读数" });
                }
                return Task.FromResult(JsonSerializer.Serialize(new { items }));
            });
        Assert.NotNull(result.Recheck);
        Assert.Equal(version.TextHash, result.Recheck.Version.Parent);
        Assert.All(result.Recheck.Findings, f => Assert.Equal(sentence, f.Anchor.Quote));
        if (failedRole.Length == 0)
        {
            Assert.Null(result.Error);
            Assert.True(result.Recheck.Clear);
            Assert.Equal(expectedText, result.Text);
        }
        else
        {
            Assert.Equal("recheck", result.Error);
            Assert.Null(result.Text);
            Assert.Equal("need." + failedRole, Assert.Single(result.Recheck.Findings, f => f.Issue == "unmet").Goal.Id);
        }
    }
}
