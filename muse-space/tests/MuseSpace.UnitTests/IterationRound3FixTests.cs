using MuseSpace.Domain.Entities;
using MuseSpace.Domain.Enums;
using MuseSpace.Infrastructure.Drafting;

namespace MuseSpace.UnitTests;

/// <summary>round3 修复单测：台账注入格式化/计数身份硬校验/摘要泄漏/字数兜底。</summary>
public sealed class IterationRound3FixTests
{
    private static KnowledgeEntry Entry(string key, string fact, bool writerVisible = true,
        string status = "Confirmed", string? keywords = null) => new()
    {
        CharacterName = "沈默", FactKey = key, Fact = fact, ValidFromChapter = 1,
        Status = status, Keywords = keywords, WriterVisible = writerVisible
    };

    [Fact] // ① 台账注入：仅Confirmed+WriterVisible+触发命中进提示词段，真相永不注入
    public void KnowledgeLedgerInjectionFiltersTruthAndPending()
    {
        var entries = new[]
        {
            Entry("体温代价", "点引魂烛降体温", keywords: "引魂烛"),
            Entry("真相", "罗小琴是亡魂", writerVisible: false, keywords: "引魂烛"),
            Entry("待确认", "未确认事实", status: "Pending", keywords: "引魂烛"),
            Entry("无关", "月亮事实", keywords: "月亮"),
        };
        var hits = IterationRound2Logic.TriggeredKnowledge(entries, 3, "沈默点燃引魂烛");
        var text = IterationRound2Logic.FormatKnowledgeLedger(hits);
        Assert.Contains("体温代价", text);
        Assert.DoesNotContain("罗小琴是亡魂", text);
        Assert.DoesNotContain("未确认事实", text);
        Assert.DoesNotContain("月亮事实", text);
    }

    [Fact] // ③ 已死写成生还硬命中；否定语境不报
    public void CountIdentityDetectsDeadAsSurvivor()
    {
        var rows = new List<(string, string?, string?)>
        {
            ("沈默", "入梦者", "Alive"), ("罗小琴", "村民", "Dead")
        };
        var hit = CountIdentityDetector.Detect(rows, "天亮时，罗小琴作为生还者走出了村子。");
        Assert.Single(hit);
        var guarded = CountIdentityDetector.Detect(rows, "罗小琴不是生还者，她的名字不在名单上。");
        Assert.Empty(guarded);
    }

    [Fact] // ③ 枚举人数>明示总数硬命中；总数>枚举（未具名者在场）不误杀
    public void CountIdentityEnumerationMismatch()
    {
        var rows = new List<(string, string?, string?)>
        {
            ("沈默", "入梦者", "Alive"), ("唐果", "入梦者", "Alive"), ("方亦舟", "入梦者", "Alive")
        };
        var hit = CountIdentityDetector.Detect(rows, "沈默、唐果、方亦舟站在门口，共两人。");
        Assert.Single(hit);
        var ok = CountIdentityDetector.Detect(rows, "沈默、唐果站在门口，共三人。");
        Assert.Empty(ok);
    }

    [Fact] // ④ 章计划原句抄进正文硬命中；逐字要求豁免
    public void SummaryLeakDetectsPlanSentenceCopied()
    {
        var plan = "沈默在祠堂发现族谱被烧毁，决定当夜守在停尸房等待亡魂开口说话。";
        var draft = "夜里风大。沈默在祠堂发现族谱被烧毁，决定当夜守在停尸房等待亡魂开口说话。他攥紧了烛台。";
        var hits = SummaryLeakDetector.Detect(draft, new string?[] { plan });
        Assert.Contains(hits, h => h.Hard && h.Kind == "plan_sentence_copied");
        var exempt = SummaryLeakDetector.Detect(draft, new string?[] { plan },
            new List<string> { "沈默在祠堂发现族谱被烧毁，决定当夜守在停尸房等待亡魂开口说话" });
        Assert.DoesNotContain(exempt, h => h.Kind == "plan_sentence_copied");
    }

    [Fact] // ④ 大纲腔多处硬命中，单处仅提示
    public void SummaryLeakOutlinePhrases()
    {
        var many = SummaryLeakDetector.Detect(
            "他不知道的是，命运的齿轮已经开始转动。从此以后，他再也回不到从前了。",
            new string?[] { "无关计划文本内容足够长无关计划文本" });
        Assert.Contains(many, h => h.Hard);
        var single = SummaryLeakDetector.Detect(
            "他推开门，殊不知门后站着一个人影，呼吸声很轻很轻。",
            new string?[] { "无关计划文本内容足够长无关计划文本" });
        Assert.All(single, h => Assert.False(h.Hard));
    }

    [Fact] // ② 字数区间契约兜底：存量章节未设区间也有下限触发续写
    public void ContractBuilderDefaultsWordCountRange()
    {
        var chapter = new Chapter
        {
            Id = Guid.NewGuid(), Number = 1, Title = "守夜人", Goal = "入梦",
            MustIncludePoints = [], KeyCharacterIds = []
        };
        var outline = new StoryOutline { Id = Guid.NewGuid(), Mode = GenerationMode.Original };
        var contract = ContractBuilder.Build(Guid.NewGuid(), chapter, outline, [chapter], null);
        Assert.Equal(2000, contract.TargetWordCountMin);
        Assert.Equal(3000, contract.TargetWordCountMax);
        Assert.Contains("目标字数 2000-3000", contract.SceneGoal);
    }
}
