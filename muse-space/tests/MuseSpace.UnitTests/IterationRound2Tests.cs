using MuseSpace.Domain.Entities;
using MuseSpace.Domain.Enums;
using MuseSpace.Infrastructure.Drafting;

namespace MuseSpace.UnitTests;

/// <summary>round2 八件确定性逻辑单测。</summary>
public sealed class IterationRound2Tests
{
    private static KnowledgeEntry Entry(string factKey, string fact, int from,
        string status = "Confirmed", string? keywords = null, int? to = null) => new()
    {
        CharacterName = "沈默", FactKey = factKey, Fact = fact, ValidFromChapter = from,
        ValidToChapter = to, Status = status, Keywords = keywords, WriterVisible = true
    };

    [Fact] // ① 触发注入：命中/未确认/过期/未命中
    public void TriggeredKnowledgeRespectsKeywordStatusAndRange()
    {
        var entries = new[]
        {
            Entry("体温代价", "点烛降体温", 3, keywords: "引魂烛,体温"),
            Entry("王姐身份", "王姐是规则化身", 1, status: "Pending", keywords: "王姐"),
            Entry("旧设定", "已失效", 1, keywords: "引魂烛", to: 2),
            Entry("无关", "无关事实", 1, keywords: "月亮"),
        };
        var hits = IterationRound2Logic.TriggeredKnowledge(entries, 5, "沈默点燃引魂烛，王姐站在门外");
        var hit = Assert.Single(hits);
        Assert.Equal("体温代价", hit.Entry.FactKey);
        Assert.Equal("引魂烛", hit.MatchedKeyword);
    }

    [Fact] // ① 演变时间线同键排序
    public void EvolutionTimelineGroupsByFactKey()
    {
        var timeline = IterationRound2Logic.EvolutionTimeline(new[]
        {
            Entry("体温", "35.8", 10), Entry("体温", "36.5", 1), Entry("灯", "1/12", 24)
        });
        Assert.Equal(2, timeline.Count);
        Assert.Equal("36.5", timeline[0].Versions[0].Fact);
        Assert.Equal("35.8", timeline[0].Versions[1].Fact);
    }

    [Fact] // ② 因果断链：高重要度无起因/悬空/倒置/正常
    public void CausalityWarningsDetectBrokenChains()
    {
        var ch1 = Guid.NewGuid(); var ch5 = Guid.NewGuid();
        var nums = new Dictionary<Guid, int> { [ch1] = 1, [ch5] = 5 };
        var cause = new ChapterEvent { ChapterId = ch5, EventText = "后发生", Importance = "Low", CauseText = "有说明" };
        var events = new List<ChapterEvent>
        {
            new() { ChapterId = ch1, EventText = "主角死亡", Importance = "High" },
            new() { ChapterId = ch1, EventText = "悬空", CauseEventId = Guid.NewGuid() },
            new() { ChapterId = ch1, EventText = "倒置", CauseEventId = cause.Id },
            cause,
            new() { ChapterId = ch5, EventText = "普通小事", Importance = "Low" },
        };
        var warnings = IterationRound2Logic.CausalityWarnings(events, nums);
        Assert.Equal(3, warnings.Count);
        Assert.Contains(warnings, w => w.Reason.Contains("未登记起因"));
        Assert.Contains(warnings, w => w.Reason.Contains("悬空"));
        Assert.Contains(warnings, w => w.Reason.Contains("倒置"));
        // 降噪分级：存量未登记与结构错误分开，UI 分组展示
        Assert.Equal("unregistered", warnings.Single(w => w.Reason.Contains("未登记起因")).Level);
        Assert.All(warnings.Where(w => !w.Reason.Contains("未登记起因")),
            w => Assert.Equal("structural", w.Level));
    }

    [Theory] // ③ 重写采纳门槛
    [InlineData(8.5, 8.4, false)] [InlineData(8.5, 8.6, false)]
    [InlineData(8.5, 8.8, true)] [InlineData(8.9, 9.0, true)]
    public void RewriteGate(double oldScore, double newScore, bool adopt) =>
        Assert.Equal(adopt, IterationRound2Logic.EvaluateRewrite(oldScore, newScore).Adopt);

    [Fact] // ④ 伏笔临期/逾期/久埋
    public void ForeshadowWarningsLevels()
    {
        var threads = new[]
        {
            new PlotThread { Title = "逾期", Status = ForeshadowingStatus.Active, ExpectedResolveByChapterNumber = 10 },
            new PlotThread { Title = "临期", Status = ForeshadowingStatus.Active, ExpectedResolveByChapterNumber = 22 },
            new PlotThread { Title = "久埋", Status = ForeshadowingStatus.Introduced, PlantedChapterNumber = 1 },
            new PlotThread { Title = "已收", Status = ForeshadowingStatus.PaidOff, ExpectedResolveByChapterNumber = 5 },
        };
        var warnings = IterationRound2Logic.ForeshadowWarnings(threads, latestFinalChapter: 20);
        Assert.Equal(3, warnings.Count);
        Assert.Equal("overdue", warnings[0].Level);
        Assert.Contains(warnings, w => w.Level == "dueSoon");
        Assert.Contains(warnings, w => w.Level == "stale");
    }

    [Fact] // ④ 定稿回写抽取
    public void WritebackExtractsAppearanceAndStateCandidates()
    {
        var (appeared, candidates) = IterationRound2Logic.ExtractWriteback(
            "沈默掌心烫伤，体温又降了。唐果站在门外没说话。雨下个不停。",
            ["沈默", "唐果", "方亦舟"], 7);
        Assert.Equal(["沈默", "唐果"], appeared);
        Assert.Contains(candidates, c => c.CharacterName == "沈默" && c.Confidence < 1);
    }

    [Fact] // ⑤ 脑暴解析
    public void BrainstormParseExtractsSeeds()
    {
        var draft = IterationRound2Logic.ParseBrainstorm(
            "《末班车》主角是沈默，冬至夜坐上末班公交，车上有鬼。规则是报站必须应答，一旦应错就下不了车。站站少人。");
        Assert.Equal("末班车", draft.Title);
        Assert.Equal("灵异", draft.Genre);
        Assert.Equal("沈默", draft.Protagonist);
        Assert.Contains("规则", draft.CoreRule);
        Assert.True(draft.ChapterSeeds.Count >= 2);
    }

    [Fact] // ⑦ 段落 diff
    public void ParagraphDiffIsExact()
    {
        var lines = IterationRound2Logic.DiffParagraphs(
            "第一段。\n\n第二段旧。\n\n第三段。", "第一段。\n\n第二段新。\n\n第三段。\n\n第四段。");
        Assert.Equal(3, lines.Count(l => l.Kind == "same") - 1); // 第一/三段相同
        Assert.Contains(lines, l => l.Kind == "removed" && l.Text.Contains("旧"));
        Assert.Contains(lines, l => l.Kind == "added" && l.Text.Contains("第四段"));
    }
}
