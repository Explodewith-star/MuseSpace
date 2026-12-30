using MuseSpace.Domain.Entities;
using MuseSpace.Infrastructure.Drafting;

namespace MuseSpace.UnitTests;

/// <summary>迭代清单 P0：复用检测升级/节奏预警/反派持续性。回放测试在
/// MUSESPACE_REPLAY_DIR 指向首案润色前稿目录时实跑验收。</summary>
public sealed class IterationP0Tests
{
    [Fact]
    public void TrigramSignatureObjectDetectedAndNamesSkipped()
    {
        var chapters = Enumerable.Range(1, 12)
            .Select(i => (i, $"沈默翻开笔记本记下。唐果在祠堂等他，笔记本摊在桌上。第{i}夜。")).ToList();
        var hits = RepetitionDetector.Detect(chapters, ["沈默", "唐果", "祠堂"]);
        Assert.Contains(hits, h => h.Phrase == "笔记本" && h.Count >= 20);
        Assert.All(hits, h => Assert.DoesNotContain("沈默", h.Phrase));
        Assert.All(hits, h => Assert.DoesNotContain("唐果", h.Phrase));
        Assert.All(hits, h => Assert.DoesNotContain("祠堂", h.Phrase));
    }

    [Fact]
    public void SignatureActionOverBudgetReported()
    {
        var shen = new Character { Name = "沈默", SignatureActions = "贴着地面,笔记本" };
        var chapters = Enumerable.Range(1, 6)
            .Select(i => (i, "沈默贴着地面听了听，又翻开笔记本。")).ToList();
        var over = SignatureActionDetector.Detect([shen], chapters);
        Assert.Equal(2, over.Count);
        Assert.All(over, o => Assert.Equal(6, o.Count));
        Assert.All(over, o => Assert.Equal(6, o.AttributedCount));
        var few = SignatureActionDetector.Detect([shen], [(1, "沈默贴着地面听了听。")]);
        Assert.Empty(few);
    }

    [Fact]
    public void RhythmFlagsDenseIsomorphicDeaths()
    {
        // 首案原章纲回放形态：18/20/22 三死、机制共享「梁」
        var plan = new List<RhythmDetector.PlanChapter>
        {
            new(18, "死亡", "火帘封门洞", null),
            new(19, null, null, "余韵与拆信前夜"),
            new(20, "死亡,高潮", "断梁压身", null),
            new(21, "清算", null, null),
            new(22, "死亡", "顶梁压身", null),
        };
        var warnings = RhythmDetector.Detect(plan);
        Assert.Contains(warnings, w => w.Kind == "死亡过密" && w.Chapters.SequenceEqual(new[] { 18, 20, 22 }));
        Assert.Contains(warnings, w => w.Kind == "机制同构" && w.Chapters.Contains(20) && w.Chapters.Contains(22));
        Assert.Contains(warnings, w => w.Kind == "节奏过密");
    }

    [Fact]
    public void RhythmInfersTagsFromPlanText()
    {
        var plan = new List<RhythmDetector.PlanChapter>
        {
            new(1, null, null, "马小川牺牲，火帘封门"),
            new(2, null, null, "陈阿炳身亡"),
        };
        Assert.Contains(RhythmDetector.Detect(plan), w => w.Kind == "节奏过密");
    }

    [Fact]
    public void AntagonistWithoutValuesAnchorWarnedBeforeChapter14()
    {
        var qian = new Character { Name = "钱万贯", Role = "反派", LastAppearanceChapter = 13 };
        var warnings = AntagonistDetector.Detect([qian], currentChapter: 13);
        Assert.Contains(warnings, w => w.Detail.Contains("价值观锚点未立"));
        qian.ValuesAnchor = "账平村安，真相不如盼头";
        Assert.Empty(AntagonistDetector.Detect([qian], currentChapter: 13));
        // 久未出场
        Assert.Contains(AntagonistDetector.Detect([qian], currentChapter: 18),
            w => w.Detail.Contains("未出场"));
        // 非对手不报
        Assert.Empty(AntagonistDetector.Detect(
            [new Character { Name = "唐果", Role = "配角" }], currentChapter: 13));
    }

    [Fact]
    public void ReplayPrePolishDraftDetectsKnownHighFrequency()
    {
        var dir = Environment.GetEnvironmentVariable("MUSESPACE_REPLAY_DIR");
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return; // 无回放语料时跳过
        var chapters = Enumerable.Range(1, 24)
            .Select(i => (i, File.ReadAllText(Path.Combine(dir, $"chapter-{i}.md")))).ToList();
        var names = new[] { "沈默", "唐果", "周老八", "钱万贯", "方亦舟", "何静姝", "马小川",
            "陈阿炳", "刘建军", "吴秀兰", "罗小琴", "余陈氏", "孙福海", "许文博", "刘满仓", "祠堂" };
        var hits = RepetitionDetector.Detect(chapters, names);
        Assert.Contains(hits, h => h.Phrase.Contains("笔记本"));
        Assert.Contains(hits, h => h.Phrase.Contains("贴着地面"));
        Assert.All(hits, h => Assert.DoesNotContain("沈默", h.Phrase));
        Assert.All(hits, h => Assert.DoesNotContain("唐果", h.Phrase));
        var shen = new Character { Name = "沈默", SignatureActions = "贴着地面,笔记本,在本子上" };
        var over = SignatureActionDetector.Detect([shen], chapters);
        Assert.Contains(over, o => o.Phrase == "笔记本" && o.Count >= 40);
        Assert.Contains(over, o => o.Phrase == "贴着地面" && o.Count >= 10);
    }
}
