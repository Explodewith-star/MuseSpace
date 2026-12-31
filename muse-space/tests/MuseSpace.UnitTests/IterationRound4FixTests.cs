using MuseSpace.Domain.Entities;
using MuseSpace.Infrastructure.Drafting;

namespace MuseSpace.UnitTests;

/// <summary>round4 修补单测：元话语硬拦截/章内复读/台账增量去重。真阳真阴对照
/// 旧版《月底》8.5（爽点0次、体温单章≤3、段落J≤0.33）与 round3 新版反降样本。</summary>
public sealed class IterationRound4FixTests
{
    // ① 元话语：创作术语/账目分数硬命中
    [Fact]
    public void MetaDiscourseBlocksCraftTermsAndLedgerFraction()
    {
        var hits = MetaDiscourseDetector.Detect(
            "爽点到了，压迫三源齐了。他看了一眼，灯亮2/12，体温账本又记了一笔。");
        Assert.Contains(hits, h => h.Kind == "meta_term");
        Assert.Contains(hits, h => h.Kind == "meta_ledger_fraction");
    }

    // ① 真阴：故事内体温/灯数合理提及（对白+叙述≤3次）不误伤
    [Fact]
    public void MetaDiscourseAllowsStoryFactsInDialogueAndSparseNarration()
    {
        var hits = MetaDiscourseDetector.Detect(
            "他摸了摸额头，三十四度八，比昨夜又低了些。\n“三十四度八？”唐果把温度计举到灯下，“再测一次。”\n两盏灯还亮着，火苗被风压得偏向一侧。");
        Assert.Empty(hits);
    }

    // ① 注入回声：同一体温数值叙述复述>3次硬命中（新版单章最高19次）
    [Fact]
    public void MetaDiscourseBlocksTemperatureEcho()
    {
        var text = string.Join("\n", Enumerable.Repeat("他站在门口，三十四度八，手指僵得握不住烛台。", 5));
        var hits = MetaDiscourseDetector.Detect(text);
        Assert.Contains(hits, h => h.Kind == "fact_echo");
    }

    // ① 逐字要求豁免：作者明确要求的原句含术语不拦截
    [Fact]
    public void MetaDiscourseExemptsVerbatimRequirement()
    {
        var hits = MetaDiscourseDetector.Detect("他低声说，爽点到了。",
            new List<string> { "【逐字】他低声说，爽点到了" });
        Assert.Empty(hits);
    }

    // ② 章内复读真阳：同义复述段命中且冗余字数>0
    [Fact]
    public void IntraRepeatDetectsParaphrasedParagraph()
    {
        var text = "沈默推开茶水间的门，屋里没有开灯，只有饮水机红灯一闪一闪，他站在门口听了很久，没有听见任何人的呼吸声。\n" +
                   "唐果把工牌攥在手心，金属边硌得掌心发疼，她盯着排期表上消失的名字，一遍遍确认那不是自己看错了。\n" +
                   "沈默推开茶水间的门，屋里没开灯，只有饮水机的红灯一闪一闪，他站在门口听了很久，始终没有听见任何人的呼吸声。";
        var report = IntraChapterRepeatDetector.Detect(text);
        Assert.NotEmpty(report.Findings);
        Assert.True(report.RedundantChars > 0);
    }

    // ② 真阴：不同段落/短对白复沓不误伤
    [Fact]
    public void IntraRepeatAllowsDistinctParagraphsAndShortDialogue()
    {
        var text = "沈默推开茶水间的门，屋里没有开灯，只有饮水机红灯一闪一闪，他站在门口听了很久，没有听见任何人的呼吸声。\n" +
                   "“走吧。”\n“走吧。”\n" +
                   "天亮时雨停了，楼下早餐摊支起棚子，蒸汽混着豆浆味飘上三楼，唐果买了两份煎饼，递给他一份。";
        Assert.Empty(IntraChapterRepeatDetector.Detect(text).Findings);
    }

    private static KnowledgeEntry Entry(string key, string fact, int from, string? keywords = null,
        bool writerVisible = true, string status = "Confirmed") => new()
    {
        CharacterName = "沈默", FactKey = key, Fact = fact, ValidFromChapter = from,
        Status = status, Keywords = keywords, WriterVisible = writerVisible
    };

    // ③ 台账增量：本章新生效必注入；旧条目仅显式关键词命中计划；人名不再触发全量
    [Fact]
    public void LedgerInjectsIncrementAndKeywordHitsOnly()
    {
        var entries = new[]
        {
            Entry("新事实", "本章刚得知茶水间规则", from: 5),
            Entry("旧事实", "早已知道的体温代价", from: 1, keywords: "引魂烛"),
            Entry("无关旧事实", "与本章无关", from: 1, keywords: "月亮"),
            Entry("真相", "亡魂真相", from: 5, writerVisible: false),
            Entry("待确认", "未确认", from: 5, status: "Pending"),
        };
        // 计划文本含人名沈默但不含引魂烛：旧事实不应因人名注入
        var hits = IterationRound2Logic.TriggeredKnowledge(entries, 5, "沈默走进茶水间");
        Assert.Single(hits);
        Assert.True(hits[0].IsIncrement);
        var hits2 = IterationRound2Logic.TriggeredKnowledge(entries, 5, "沈默点燃引魂烛");
        Assert.Equal(2, hits2.Count);
        var text = IterationRound2Logic.FormatKnowledgeLedger(hits2);
        Assert.Contains("禁止把条目原文", text);
        Assert.DoesNotContain("亡魂真相", text);
        Assert.True(text.Length <= 1200);
    }

    // ③ 同 FactKey 演变只注入最新版，不全量复述历史版本
    [Fact]
    public void LedgerDedupesSupersededVersions()
    {
        var entries = new[]
        {
            Entry("体温", "三十五度八", from: 1, keywords: "体温"),
            Entry("体温", "三十四度八", from: 4, keywords: "体温"),
        };
        var hits = IterationRound2Logic.TriggeredKnowledge(entries, 6, "体温又降了");
        Assert.Single(hits);
        Assert.Contains("三十四度八", hits[0].Entry.Fact);
    }
}
