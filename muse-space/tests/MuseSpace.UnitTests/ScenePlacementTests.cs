using System.Collections.Immutable;
using System.Text.Json;
using MuseSpace.Infrastructure.Drafting;

namespace MuseSpace.UnitTests;

public sealed class ScenePlacementTests
{
    private const string First = "她贴好了字。";
    private const string Return = "她回到门里。";
    private const string Keep = "她收起布样。";
    private const string Text = First + "她走到街口，辨不出字。" + Return + Keep;
    private const string Title = "周五补衣";
    private static EvidenceVersion Version(string text) => new EvidenceDocument("task", "scene", null, text).Version;
    private static string Replies(bool changed = false, bool pass = true)
    {
        var items = new List<object>();
        void Add(string id, string quote, string signal) => items.Add(new { id, signal, paragraph = 1, quote, reason = "依据" });
        if (!changed) Add("text", First, "Missing");
        Add("tell", changed ? Return : Keep, changed && pass ? "Shown" : "Missing");
        Add("keep", Keep, "Shown");
        return JsonSerializer.Serialize(new { items });
    }
    private static Task<ReaderAudit> Read(string text) => SceneReader.InspectAsync(Version(text), text,
        [new("text", ReaderRule.Convey, "让读者看到周五补衣"), new("tell", ReaderRule.Action, "说出实际观察"),
         new("keep", ReaderRule.Action, "收起布样")], (_, _, _) => Task.FromResult(Replies()));
    private static ScenePlacement Plan(string text) => new("text", Title,
        ImmutableDictionary<string, ApprovedSite>.Empty
            .Add("text", new(new(Version(text), 1, First), true))
            .Add("tell", new(new(Version(text), 1, Return), true)));
    private static string Edits(string wording = "上面写着周五补衣。") =>
        JsonSerializer.Serialize(new { edits = new[] { new { id = "text", after = wording },
            new { id = "tell", after = "她说：“看不清。”" } } });
    private static Task<string> Denied(string s, string u, CancellationToken ct) => throw new InvalidOperationException();

    [Fact]
    public async Task InsertInformationAtTheApprovedTimeWithoutChangingTheObservation()
    {
        var audit = await Read(Text);
        var result = await SceneRevision.PreviewPlacedAsync(audit.Version, Text, audit, Plan(Text),
            (_, _, _) => Task.FromResult(Edits()), (_, _, _) => Task.FromResult(Replies(true)));
        Assert.Equal(First + "上面写着周五补衣。她走到街口，辨不出字。" + Return + "她说：“看不清。”" + Keep, result.Text);
        Assert.Null(result.Error);
        Assert.True(result.Recheck!.Clear);
        Assert.Equal(2, result.Recheck.Findings.Length);
        Assert.True(result.NeedsEditorialReview);
        Assert.Equal("unmet", audit.Findings[0].Issue);
    }

    [Fact]
    public async Task DoNotModifyProtectedActionsOrUseOldPermissions()
    {
        var audit = await Read(Text);
        var plan = Plan(Text);
        foreach (var invalid in new[]
        {
            Plan(Text + "变了。"),
            plan with { Sites = plan.Sites.Remove("tell") },
            plan with { Sites = plan.Sites.SetItem("tell", new(new(audit.Version, 1, Keep), true)) },
            plan with { Sites = plan.Sites.SetItem("tell", new(new(audit.Version, 1, Return), false)) },
            plan with { Sites = plan.Sites.SetItem("text", new(new(audit.Version, 1, First), false)) }
        })
        {
            var result = await SceneRevision.PreviewPlacedAsync(audit.Version, Text, audit, invalid, Denied, Denied);
            Assert.Null(result.Text);
            Assert.Equal("placement-scope", result.Error);
        }
    }

    [Theory]
    [InlineData("五个字。", "wording")]
    [InlineData("她贴好了字。周五补衣。", "copied-anchor")]
    public async Task VerifyInsertionBeforeRequestingReview(string wording, string error)
    {
        var audit = await Read(Text);
        var result = await SceneRevision.PreviewPlacedAsync(audit.Version, Text, audit, Plan(Text),
            (_, _, _) => Task.FromResult(Edits(wording)), Denied);
        Assert.Equal(error, result.Error);
        Assert.Null(result.Text);
    }

    [Fact]
    public async Task RejectedActionsDiscardBothChanges()
    {
        var audit = await Read(Text);
        var result = await SceneRevision.PreviewPlacedAsync(audit.Version, Text, audit, Plan(Text),
            (_, _, _) => Task.FromResult(Edits()), (_, _, _) => Task.FromResult(Replies(true, false)));
        Assert.Equal("recheck", result.Error);
        Assert.Null(result.Text);
    }

    [Fact]
    public async Task LiteralAlreadyPresentPreventsRedundantEditingEvenIfReaderMissedIt()
    {
        var text = "招牌上写着周五补衣。" + Text;
        var audit = await Read(text);
        var plan = Plan(text);
        var extra = await SceneRevision.PreviewPlacedAsync(audit.Version, text, audit, plan, Denied, Denied);
        Assert.Equal("placement-scope", extra.Error);
        var result = await SceneRevision.PreviewPlacedAsync(audit.Version, text, audit,
            plan with { Sites = plan.Sites.Remove("text") }, (_, _, _) => Task.FromResult(
                """{"edits":[{"id":"tell","after":"她说：“看不清。”"}]}"""),
            (_, _, _) => Task.FromResult(Replies(true)));
        Assert.Equal(text.Replace(Return, Return + "她说：“看不清。”"), result.Text);
    }
}
