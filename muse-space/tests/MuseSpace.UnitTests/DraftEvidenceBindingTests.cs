using MuseSpace.Domain.Entities;
using MuseSpace.Infrastructure.Drafting;

namespace MuseSpace.UnitTests;

public sealed class DraftEvidenceBindingTests
{
    [Fact]
    public void BindUsesOriginalUtf16CoordinatesAndVersion()
    {
        const string text = "  灯亮了。\r\n \t\n 💡她站在门外。\r她走了。";
        var doc = new EvidenceDocument("task", "chapter", "parent", text);
        Assert.Equal(ChapterStoryText.Fingerprint(text), doc.Version.TextHash);
        var quote = new Citation(doc.Version, 2, "她站在门外");
        Assert.True(doc.TryBind(quote, out var span));
        Assert.Equal(text.IndexOf(quote.Quote, StringComparison.Ordinal), span.Start);
        Assert.Equal(quote.Quote, text.Substring(span.Start, span.Length));
        Assert.True(doc.TryBind(new(doc.Version, 3, "她走了"), out _));
        Assert.False(doc.TryBind(quote with { Paragraph = 1 }, out _));
        Assert.False(doc.TryBind(quote with { Paragraph = 0 }, out _));
        Assert.False(doc.TryBind(quote with { Paragraph = int.MaxValue }, out _));
        Assert.False(doc.TryBind(quote with { Quote = " " }, out _));
        Assert.False(doc.TryBind(quote with { Quote = "门外。\r她" }, out _));
        Assert.False(doc.TryBind(quote with { Quote = "\uDCA1" }, out _));
        foreach (var stale in new[] { doc.Version with { Parent = "other" }, doc.Version with { Task = "later" },
                     doc.Version with { Chapter = "other" }, doc.Version with { TextHash = "" } })
            Assert.False(doc.TryBind(quote with { Version = stale }, out _));
        Assert.False(new EvidenceDocument("task", "chapter", "parent", text + "！").TryBind(quote, out _));
    }

    [Fact]
    public void RepeatedAndOverlappingQuotesStayUnverified()
    {
        var doc = new EvidenceDocument("job", "a", null, "等等等。\n他点头，他点头。");
        Assert.False(doc.TryBind(new(doc.Version, 1, "等等"), out _));
        Assert.False(doc.TryBind(new(doc.Version, 2, "他点头"), out _));
    }

    [Theory]
    [InlineData("沈遥抬手拉开窗扇。", true)]
    [InlineData("沈遥走近，伸手拉开窗扇。", true)]
    [InlineData("沈遥转身，抬手拾起画卷。", true, "拾起", "画卷")]
    [InlineData("沈遥让陆北拉开窗扇。", false)]
    [InlineData("沈遥抬手想拉开窗扇。", false)]
    [InlineData("沈遥伸手拉开窗扇似乎不难。", false)]
    [InlineData("沈遥拉开窗扇了吗？", false)]
    [InlineData("沈遥走近，陆北拉开窗扇。", false)]
    [InlineData("沈遥准备拉开窗扇。", false)]
    [InlineData("沈遥没有拉开窗扇。", false)]
    [InlineData("她说沈遥拉开窗扇。", false)]
    public void ActionDoesNotDependOnKnownSamples(string text, bool ok, string verb = "拉开", string target = "窗扇")
    {
        var doc = new EvidenceDocument("job", "a", null, text);
        var verdict = doc.Check(new(doc.Version, 1, text), "沈遥", verb, target, ["沈遥", "陆北"]);
        Assert.Equal(ok, verdict == ActionEvidence.Supported);
    }

    [Fact]
    public void ClippingCannotOmitDelegationOrCancellation()
    {
        foreach (var text in new[] { "他请沈遥拉开窗扇。", "沈遥拉开窗扇只是他的设想。" })
        {
            var doc = new EvidenceDocument("job", "a", null, text);
            var cite = new Citation(doc.Version, 1, "沈遥拉开窗扇");
            Assert.NotEqual(ActionEvidence.Supported, doc.Check(cite, "沈遥", "拉开", "窗扇", ["沈遥"]));
        }
    }
}
