using MuseSpace.Application.Services.Story;
using MuseSpace.Domain.Entities;
using MuseSpace.Infrastructure.Drafting;
using MuseSpace.Infrastructure.Jobs;

namespace MuseSpace.UnitTests;

/// <summary>迭代清单 P1：手工定稿抽取/检测器误报调优与硬冲突守卫。</summary>
public sealed class IterationP1Tests
{
    [Fact]
    public void ManualFinalExtractionFindsEventFactThread()
    {
        var characters = new List<Character>
        {
            new() { Name = "沈默" }, new() { Name = "马小川" }, new() { Name = "唐果" },
        };
        var text = "马小川身亡，火帘封住了门洞。沈默答应唐果，月底一定回来。唐果还在等着那封信，还没拆开。";
        var result = ManualFinalExtractor.Extract(text, characters);
        Assert.Contains(result.Events, e => e.EventType == "Death" && e.IsIrreversible);
        Assert.Contains(result.Facts, f => f.FactKey == "LifeStatus:马小川" && f.FactValue == "Dead");
        Assert.NotEmpty(result.Threads);
        Assert.Empty(ManualFinalExtractor.Extract("今天天气不错。", characters).Facts);
    }

    [Fact]
    public void IdentityDetectorSkipsNegationAndDream()
    {
        var characters = new List<Character>
        {
            new() { Name = "吴秀兰", IdentityType = "村民", LifeStatus = "Alive" },
            new() { Name = "刘满仓", IdentityType = "村民", LifeStatus = "Dead" },
        };
        // 否定语境不报身份翻转；真翻转仍报
        Assert.Empty(IdentityConflictDetector.Detect(characters, "吴秀兰不是入梦者，她是村里人。"));
        Assert.NotEmpty(IdentityConflictDetector.Detect(characters, "吴秀兰作为入梦者走进了祠堂。"));
        // 梦境复活不报；真复活仍报
        Assert.Empty(IdentityConflictDetector.Detect(characters, "梦里刘满仓复活了，站在船头。"));
        Assert.NotEmpty(IdentityConflictDetector.Detect(characters, "刘满仓复活了，站在船头。"));
    }

    [Fact]
    public void StateDetectorSkipsNegation()
    {
        var shen = new Character { Name = "沈默", BodyTemperature = "持续下降，无白雾" };
        Assert.Empty(CharacterStateDetector.Detect([shen], "沈默哈出的气没有凝成白雾，手心暖和不起来。"));
        Assert.NotEmpty(CharacterStateDetector.Detect([shen], "沈默哈出的气凝成白雾。"));
    }
}
