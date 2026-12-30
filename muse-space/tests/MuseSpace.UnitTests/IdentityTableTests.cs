using MuseSpace.Domain.Entities;
using MuseSpace.Infrastructure.Jobs;

namespace MuseSpace.UnitTests;

/// <summary>人物身份表：身份翻转/已死复活检出、正常不误报、减员待确认与幸存计数。</summary>
public sealed class IdentityTableTests
{
    private static Character Wu() => new()
    {
        Name = "吴秀兰", IdentityType = "村民", LifeStatus = "Alive", IdentityLocked = true,
    };

    [Fact]
    public void VillagerWrittenAsEntrantIsDetected()
    {
        var findings = IdentityConflictDetector.Detect([Wu()],
            "吴秀兰穿着超市工服，她是刚入梦的活人，缩在唐果身后。");
        Assert.Contains(findings, f => f.ConflictType == "身份冲突" && !f.IsStateChange);
    }

    [Fact]
    public void ConsistentChapterHasNoFindings()
    {
        var findings = IdentityConflictDetector.Detect([Wu()],
            "吴秀兰是村里人，坐在祠堂门口等儿子的信。她把布鞋抱在怀里。");
        Assert.Empty(findings);
    }

    [Fact]
    public void CoOccurrenceInSameParagraphOrSentenceIsNotFlip()
    {
        // 回归验证 2026-12-29：入梦者姓名与「村民」同段/同句共现曾被误判整章拒绝
        var tang = new Character { Name = "唐果", IdentityType = "入梦者", LifeStatus = "Alive" };
        var shen = new Character { Name = "沈默", IdentityType = "入梦者", LifeStatus = "Alive" };
        var findings = IdentityConflictDetector.Detect([tang, shen],
            "唐果在本子上记：村民对尸体无反应，余陈氏数人少一不问。沈默望着灵位排，心里记下：村民等船，等信，等人。\n\n唐果抱着笔记本，村民的日常太整齐了。沈默站在门口，看着村民过日子。");
        Assert.Empty(findings);
        // 真归属表述仍检出
        var flip = IdentityConflictDetector.Detect([tang], "唐果是村民，坐在祠堂门口纳鞋。");
        Assert.Contains(flip, f => f.ConflictType == "身份冲突");
    }

    [Fact]
    public void DeathIsPendingConfirmationAndCountsFromTable()
    {
        var wu = Wu();
        var chen = new Character { Name = "陈阿炳", IdentityType = "入梦者", LifeStatus = "Alive" };
        var findings = IdentityConflictDetector.Detect([wu, chen],
            "陈阿炳冲进火里，当场死亡。吴秀兰抱着布鞋站在门外。");
        Assert.Contains(findings, f => f.CharacterName == "陈阿炳" && f.IsStateChange);
        // 确认前计数不变；作者确认写表后计数更新
        Assert.Equal((2, 0, 0), IdentityConflictDetector.SurvivorCounts([wu, chen]));
        chen.LifeStatus = "Dead";
        Assert.Equal((1, 1, 0), IdentityConflictDetector.SurvivorCounts([wu, chen]));
        var revive = IdentityConflictDetector.Detect([chen], "陈阿炳忽然复活，站了起来。");
        Assert.Contains(revive, f => f.ConflictType == "已死复活");
    }
}
