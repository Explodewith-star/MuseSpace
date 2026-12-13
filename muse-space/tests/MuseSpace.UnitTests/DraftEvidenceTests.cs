using MuseSpace.Infrastructure.Drafting;

namespace MuseSpace.UnitTests;

public sealed class DraftEvidenceTests
{
    [Theory]
    [InlineData("林岚推开木门。", true, "Supported")]
    [InlineData("林岚伸手推开木门。", false, "Supported")]
    [InlineData("林岚走近，推开木门。", true, "Supported")]
    [InlineData("林岚走近，伸手推开木门。", false, "Supported")]
    [InlineData("林岚走近，周南推开木门。", false, "NotProven")]
    [InlineData("林岚走近，周南没有推开木门。", false, "NotProven")]
    [InlineData("林岚走近，她推开木门。", false, "NeedsAntecedent")]
    [InlineData("林岚让周南推开木门。", false, "NotProven")]
    [InlineData("林岚走到门边，挥手让周南推开木门。", false, "NotProven")]
    [InlineData("林岚走近，没推开木门。", false, "NotProven")]
    [InlineData("林岚走近，想推开木门。", false, "NotProven")]
    [InlineData("林岚伸手，推开木门。", true, "Supported")]
    [InlineData("林岚走近，伸手却没推开木门。", false, "NotProven")]
    [InlineData("林岚走上石阶。她推开木门。", false, "NeedsAntecedent")]
    [InlineData("林岚和沈青走上石阶。她推开木门。", false, "Ambiguous")]
    [InlineData("林岚走上石阶。她到了值班室外，伸手推开木门。", false, "NeedsAntecedent")]
    [InlineData("林岚抬手推开木门。", false, "Supported")]
    [InlineData("林岚用力推开木门。", true, "Supported")]
    public void ActionBaseline(string text, bool previouslyUnchallenged, string expected)
    {
        var objection = DraftActionCheck.Check("林岚打开木门", text, [text], new DraftNames(text), null);
        Assert.Equal(previouslyUnchallenged, objection is null);
        var doc = new EvidenceDocument("job", "chapter", null, text);
        var verdict = doc.Check(new(doc.Version, 1, text), "林岚", "推开", "木门", ["林岚", "周南", "沈青"]);
        Assert.Equal(expected, verdict.ToString());
    }
}
