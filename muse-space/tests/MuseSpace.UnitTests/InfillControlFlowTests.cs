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

        // New synthetic stories: the completion cue is different in each setting.
        if (scene == "流动图书点")
        {
            const string anchor = "吴乔把编号卡和湿箱便条放在记录板边。";
            const string story = "闭馆前只剩一箱书还没清点。陆衡把隔水垫拖到桌边。" + anchor
                + "交接簿摊开，末栏还空着。窗边的值班铃响了一遍。外头的天已经暗下来，桌上的灯把几道细小的划痕照得很清楚。";
            if (relation)
                return new(story, anchor, "吴乔和陆衡是兄妹。",
                    [Fact("关系", "兄妹", "句子明确交代哪种关系？", "兄妹", "只是在同处工作", "仅有称呼")]);
            return new(story, anchor, "吴乔把编号卡固定在记录板上，松手后仍留在板上。",
                [Fact("执行者", "吴乔", "谁执行了固定动作？", "吴乔", "陆衡"),
                 Fact("对象", "编号卡", "处理的是哪件物品？", "编号卡", "湿箱便条"),
                 Fact("结果", "松手后仍留在板上", "松手后是什么状态？", "仍被卡扣固定", "只是压平")]);
        }
        if (scene == "种子交换站")
        {
            const string anchor = "唐汐把两只种子袋摆到秤旁。";
            return new("外头排着领种子的户主。周允把干布铺在桌上。" + anchor
                + "窗口还没有喊下一位。记录上只留了一行给待交接批次。檐下雨水断断续续滴进空桶，墙上的钟慢了几分钟。", anchor, "唐汐封严甲号种子袋，扣合后无开口。",
                [Fact("执行者", "唐汐", "谁处理了袋口？", "唐汐", "周允"),
                 Fact("对象", "甲号种子袋", "证据指向哪袋？", "甲号袋", "乙号袋"),
                 Fact("结果", "扣合后无开口", "袋口在这句末了是什么状态？", "封住", "还留着开口")]);
        }
        if (scene == "社区放映室")
        {
            const string anchor = "邵禾把主幕的拉绳引到侧墙。";
            return new("座位还没开放，值班表挂在推门旁。方翎从幕布边退开半步。" + anchor
                + "侧墙上有几道旧粉笔印。门厅的广播尚未开始。天花板两排小灯亮着，台阶旁还堆着上一场没搬走的空椅子。", anchor, "邵禾把主幕拉绳固定在墙钩上，墙钩最终仍承担拉力。",
                [Fact("执行者", "邵禾", "末了由谁处理绳子？", "邵禾", "方翎"),
                 Fact("对象", "主幕拉绳", "处理的是哪根绳？", "主幕拉绳", "旁幕拉绳"),
                 Fact("结果", "墙钩最终仍承担拉力", "最终拉力在何处？", "墙钩承担", "仍在手中或已经解开")]);
        }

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
    [InlineData("流动图书点", false, "吴乔将编号卡滑进卡扣，手一离开，卡片还挂在板上。", "吴乔/编号卡/仍被卡扣固定", "")]
    [InlineData("流动图书点", false, "吴乔按平编号卡的翘角，碰了碰卡扣便松开手。", "吴乔/编号卡/只是压平", "结果")]
    [InlineData("流动图书点", false, "陆衡将编号卡滑进卡扣，手一离开，卡片还挂在板上。", "陆衡/编号卡/仍被卡扣固定", "执行者")]
    [InlineData("流动图书点", false, "吴乔将湿箱便条滑进卡扣，手一离开，便条还挂在板上。", "吴乔/湿箱便条/仍被卡扣固定", "对象")]
    [InlineData("种子交换站", false, "唐汐捏合甲号袋的两道扣槽，从左到右再寻不着一丝缝。", "唐汐/甲号袋/封住", "")]
    [InlineData("种子交换站", false, "唐汐捏住甲号袋的两道扣槽，右侧仍张着一道口。", "唐汐/甲号袋/还留着开口", "结果")]
    [InlineData("种子交换站", false, "周允捏合甲号袋的两道扣槽，从左到右再寻不着一丝缝。", "周允/甲号袋/封住", "执行者")]
    [InlineData("种子交换站", false, "唐汐捏合乙号袋的两道扣槽，从左到右再寻不着一丝缝。", "唐汐/乙号袋/封住", "对象")]
    [InlineData("社区放映室", false, "邵禾把主幕拉绳绕过墙钩两圈，撑住整幅幕布的已不是她的手。", "邵禾/主幕拉绳/墙钩承担", "")]
    [InlineData("社区放映室", false, "邵禾把主幕拉绳搭到墙钩旁，掌心仍吃着幕布的分量。", "邵禾/主幕拉绳/仍在手中或已经解开", "结果")]
    [InlineData("社区放映室", false, "方翎把主幕拉绳绕过墙钩两圈，撑住整幅幕布的已不是他的手。", "方翎/主幕拉绳/墙钩承担", "执行者")]
    [InlineData("社区放映室", false, "邵禾把主幕拉绳绕上墙钩又解开，末了仍由她攥着。", "邵禾/主幕拉绳/仍在手中或已经解开", "结果")]
    [InlineData("流动图书点", true, "吴乔接过哥哥陆衡递来的交接簿。", "兄妹", "")]
    [InlineData("流动图书点", true, "陆衡像在家里那样叫了吴乔一声妹妹。", "仅有称呼", "关系")]
    [InlineData("流动图书点", true, "陆衡站在吴乔旁边，和她一起等开门。", "只是在同处工作", "关系")]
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
