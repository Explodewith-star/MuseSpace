using MuseSpace.Infrastructure.Drafting;

namespace MuseSpace.UnitTests;

/// <summary>2026-12-30 三项优化：规则预埋校验 / 解释对白检测 / 神秘压迫感清单。
/// 全部建议级确定性检测，不阻断、不改正文。</summary>
public sealed class Iteration20261230Tests
{
    // ① 规则预埋
    [Fact]
    public void RuleRevealWithoutPlantingIsFlagged()
    {
        var rule = new RulePreembeddingDetector.RuleInput(
            "引魂烛代价", "物象：引魂烛。点燃引魂烛替亡者传话，代价是体温下降。", null);
        var corpus = new List<(int, string)>
        {
            (1, "沈默走进祠堂，雨下个不停。他把伞靠在门边。"),
            (2, "老人说，记住，点引魂烛必须以体温为代价，一旦点燃就不能停。"),
        };
        var eval = Assert.Single(RulePreembeddingDetector.Evaluate([rule], corpus));
        Assert.False(eval.Planted);
        Assert.Equal(2, eval.RevealChapter);
        Assert.Contains("无物象埋点", eval.Detail);
    }

    [Fact]
    public void RuleRevealWithPriorObjectPlantingPasses()
    {
        var rule = new RulePreembeddingDetector.RuleInput(
            "引魂烛代价", "物象：引魂烛。点燃引魂烛替亡者传话。", null);
        var corpus = new List<(int, string)>
        {
            (1, "供桌角落立着一支引魂烛，烛芯黑得发亮，沈默多看了一眼，没碰。"),
            (3, "老人说，记住，点引魂烛必须以体温为代价，一旦点燃就不能停。"),
        };
        var eval = Assert.Single(RulePreembeddingDetector.Evaluate([rule], corpus));
        Assert.True(eval.Planted);
        Assert.Equal(1, eval.PlantedChapter);
    }

    [Fact]
    public void UnrevealedRuleIsNotReportedAndQuotedAnchorsWork()
    {
        var rule = new RulePreembeddingDetector.RuleInput(
            "交接本规矩", "「交接本」上写下名字的人，夜里会被点名。", null);
        var corpus = new List<(int, string)> { (1, "交接本摊在桌上，纸页发黄。") };
        Assert.Empty(RulePreembeddingDetector.Evaluate([rule], corpus));
        Assert.Contains("交接本", RulePreembeddingDetector.AnchorsOf(rule));
    }

    // ② 解释对白
    [Fact]
    public void ExpositoryDialogueFlagsLongRuleRestatementAndThemeLine()
    {
        var text = "沈默问：“这是什么意思？”老人说：“记住，这里的规则是这样的，只有在天亮之前把名字写回交接本，一旦写错就不能再改，否则点名的人就会找上你，这意味着你必须在子时之前做完，条件就是这些，代价你也清楚。”" +
                   "他叹了口气：“说到底，活着的人放不下，死去的人走不了，这世上从来都是如此。”" +
                   "沈默说：“好。”";
        var report = ExpositoryDialogueDetector.AnalyzeChapter(5, text);
        Assert.True(report.FlaggedCount >= 2);
        Assert.Contains(report.Flags, f => f.Reasons.Any(r => r.Contains("规则复述")));
        Assert.Contains(report.Flags, f => f.Reasons.Any(r => r.Contains("主题句")));
        Assert.True(ExpositoryDialogueDetector.NeedsAttention(report));
        Assert.True(report.Density > 0.5);
    }

    [Fact]
    public void ShortNaturalDialogueIsNotFlagged()
    {
        var report = ExpositoryDialogueDetector.AnalyzeChapter(1,
            "“走。”沈默说。“去哪？”“祠堂。”她把伞递过去。");
        Assert.Equal(0, report.FlaggedCount);
        Assert.False(ExpositoryDialogueDetector.NeedsAttention(report));
    }

    // ③ 神秘压迫感清单
    [Fact]
    public void MysteryPressureChecklistScoresHorrorScene()
    {
        var text = "走廊漆黑，寒意顺着门缝爬进来，滴水声一下一下。黑影站在楼梯口，没有动。" +
                   "沈默知道不能回头，必须在天亮前把名字写完。他怀疑身后的人在撒谎，盯着他的手。" +
                   "防火门锁死了，手机没信号。他的体温一点点降下去，手指发抖。";
        var report = MysteryPressureChecklist.Evaluate(text);
        Assert.True(report.Applicable);
        Assert.True(report.PassedCount >= 6, $"passed={report.PassedCount}");
        Assert.All(report.Items, i => Assert.False(string.IsNullOrWhiteSpace(i.Evidence)));
    }

    [Fact]
    public void MysteryPressureFlagsMissingCountdownAndRetreat()
    {
        var text = "屋里漆黑阴冷，哭声从墙后传来，亡魂的影子贴在窗上。沈默站在原地听。";
        var report = MysteryPressureChecklist.Evaluate(text);
        Assert.True(report.Applicable);
        Assert.Contains(report.Failed, i => i.Key == "countdown");
        Assert.Contains(report.Failed, i => i.Key == "retreat_sealed");
        Assert.Contains(report.Items, i => i.Key == "ghost_mystery" && i.Passed);
    }

    [Fact]
    public void DailySceneIsNotApplicable()
    {
        var report = MysteryPressureChecklist.Evaluate("阳光很好，他们在食堂吃面，聊起周末的球赛。");
        Assert.False(report.Applicable);
    }
}
