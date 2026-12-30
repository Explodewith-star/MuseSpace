using MuseSpace.Domain.Entities;
using MuseSpace.Domain.Enums;
using MuseSpace.Infrastructure.Drafting;

namespace MuseSpace.UnitTests;

/// <summary>正式生产前迭代：规则锁表/跨章复用/人物状态机/伏笔生命周期确定性检测。</summary>
public sealed class ProductionReadinessTests
{
    [Fact]
    public void LockedRuleForbiddenPhraseIsDetectedWithRuleName()
    {
        var rules = new[]
        {
            new WorldRule { Title = "村民不知已死", IsLocked = true, ForbiddenPhrases = "我早就死了" }
        };
        var hits = RuleViolationDetector.Detect(rules, "余陈氏说：我早就死了，你们走吧。");
        Assert.Single(hits);
        Assert.Equal("村民不知已死", hits[0].RuleTitle);
        Assert.Empty(RuleViolationDetector.Detect(rules, "余陈氏问：船到了没有？"));
    }

    [Fact]
    public void RepetitionDetectsHighFrequencyAndSkipsNames()
    {
        var chapters = Enumerable.Range(1, 8)
            .Select(i => (i, $"沈默呼出一口气，没有白雾。第{i}夜的雾很浓，他站在渡口。")).ToList();
        var hits = RepetitionDetector.Detect(chapters, ["沈默"]);
        Assert.Contains(hits, h => h.Phrase.Contains("白雾"));
        Assert.All(hits, h => Assert.DoesNotContain("沈默", h.Phrase));
    }

    [Fact]
    public void LowTemperatureWarmth描写IsConflict()
    {
        var shen = new Character { Name = "沈默", BodyTemperature = "持续下降，手凉无白雾" };
        Assert.NotEmpty(CharacterStateDetector.Detect([shen], "沈默哈出的气凝成白雾。"));
        Assert.Empty(CharacterStateDetector.Detect([shen], "沈默呼出一口气，没有白雾。"));
        Assert.Contains("体温:持续下降", CharacterStateDetector.SnapshotLine(shen));
    }

    [Fact]
    public void ForeshadowingDueAndOverdue()
    {
        var thread = new PlotThread
        {
            Title = "木牌裂纹", Status = ForeshadowingStatus.Active,
            PlantedChapterNumber = 2, ExpectedResolveByChapterNumber = 10
        };
        Assert.Contains("本章应回收", ForeshadowingLifecycle.Annotation(thread, 10));
        Assert.Contains("伏笔逾期", ForeshadowingLifecycle.Annotation(thread, 11));
        thread.Status = ForeshadowingStatus.PaidOff;
        Assert.Null(ForeshadowingLifecycle.Annotation(thread, 11));
    }
}
