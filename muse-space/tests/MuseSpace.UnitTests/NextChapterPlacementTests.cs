using System.Text.Json;
using MuseSpace.Domain.Entities;
using MuseSpace.Infrastructure.Jobs;
using Xunit;

namespace MuseSpace.UnitTests;

[CollectionDefinition("Placement environment", DisableParallelization = true)]
public sealed class PlacementEnvironmentCollection { }

[Collection("Placement environment")]
public sealed class NextChapterPlacementTests
{
    private const string Title = "Synthetic beacon";
    private const string Goal = "Follow the synthetic light.";
    private const string Summary = "Only the keeper opens the gate.";
    private static NextChapterPlacement.Scope Pin() => new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
        Guid.NewGuid(), 2, 71, new string('A', 64), ChapterStoryText.Fingerprint(Title),
        ChapterStoryText.Fingerprint(Goal), ChapterStoryText.Fingerprint(Summary), "test_placement", "test_db",
        DateTimeOffset.UtcNow.AddMinutes(2));

    [Fact]
    public void OrdinaryWireMustContainExactlyFiveApprovedValues()
    {
        var p = Pin();
        var body = $$"""{"number":2,"storyOutlineId":"{{p.Outline}}","title":"{{Title}}","goal":"{{Goal}}","summary":"{{Summary}}"}""";
        bool Accept(string wire)
        {
            using var d = JsonDocument.Parse(wire);
            return NextChapterPlacement.AcceptsWire(d.RootElement, p);
        }
        Assert.True(Accept(body));
        Assert.False(Accept(body.Replace("\"number\":2", "\"number\":3")));
        Assert.False(Accept(body.Replace("\"number\":2", "\"number\":\"2\"")));
        Assert.False(Accept(body.Replace("\"number\":2", "\"number\":2,\"number\":2")));
        Assert.False(Accept(body.Replace("\"number\":2", "\"number\":2,\"draftText\":null")));
        Assert.False(Accept(body.Replace("\"number\":2", "\"number\":2,\"conflict\":null")));
        Assert.False(Accept(body.Replace(Goal, Goal + " ")));
        Assert.False(Accept(body.Replace($"\"goal\":\"{Goal}\",", "")));
        Assert.False(Accept(body.Replace(p.Outline.ToString(), Guid.NewGuid().ToString())));
    }

    [Fact]
    public void ExplicitScopeFailsClosedForTimeRangeAndUnsafeIdentity()
    {
        var now = DateTimeOffset.UtcNow;
        var p = Pin();
        var values = new Dictionary<string,string>
        {
            ["Owner"]=p.Owner.ToString(), ["Project"]=p.Project.ToString(), ["Outline"]=p.Outline.ToString(),
            ["PreviousChapter"]=p.PreviousChapter.ToString(), ["PreviousTask"]=p.PreviousTask.ToString(),
            ["Number"]="2", ["PreviousVersion"]="71", ["PreviousFinalSha256"]=p.PreviousFinalSha,
            ["TitleSha256"]=p.TitleSha, ["GoalSha256"]=p.GoalSha, ["SummarySha256"]=p.SummarySha,
            ["DatabaseRole"]=p.DatabaseRole, ["DatabaseName"]=p.DatabaseName,
            ["ExpiresUtc"]=now.AddMinutes(2).UtcDateTime.ToString("O"),
        };
        string? Get(string n) => values.GetValueOrDefault(n);
        Assert.Null(NextChapterPlacement.ReadScope(false, _ => throw new Exception(), now));
        Assert.Equal(p.PreviousTask, NextChapterPlacement.ReadScope(true, Get, now)!.PreviousTask);
        values["ExpiresUtc"]=now.AddMinutes(-1).UtcDateTime.ToString("O");
        Assert.Throws<InvalidOperationException>(() => NextChapterPlacement.ReadScope(true, Get, now));
        values["ExpiresUtc"]=now.AddMinutes(11).UtcDateTime.ToString("O");
        Assert.Throws<InvalidOperationException>(() => NextChapterPlacement.ReadScope(true, Get, now));
        values["ExpiresUtc"]=now.AddMinutes(1).UtcDateTime.ToString("O");
        values["DatabaseRole"]="bad role";
        Assert.Throws<InvalidOperationException>(() => NextChapterPlacement.ReadScope(true, Get, now));
    }

    [Fact]
    public void PermanentMarkerCannotBeReusedWithARefreshedExpiryOnLinux()
    {
        if (!OperatingSystem.IsLinux()) return;
        var area = Directory.CreateTempSubdirectory("muse-placement-tests-");
        const string m = "MUSESPACE_LOCAL_DOT_PLACEMENT_MARKS";
        const string a = "MUSESPACE_LOCAL_DOT_PUBLICATION_PROOFS";
        var oldM = Environment.GetEnvironmentVariable(m); var oldA = Environment.GetEnvironmentVariable(a);
        try
        {
            var mark = Path.Combine(area.FullName, "mark"); var proof = Path.Combine(area.FullName, "proof");
            var mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            Directory.CreateDirectory(mark, mode); Directory.CreateDirectory(proof, mode);
            Environment.SetEnvironmentVariable(m, mark); Environment.SetEnvironmentVariable(a, proof);
            var p = Pin();
            NextChapterPlacement.ReservePlacement(p);
            var path = Assert.Single(Directory.GetFiles(mark));
            var raw = File.ReadAllText(path);
            Assert.DoesNotContain(Title, raw);
            Assert.ThrowsAny<IOException>(() => NextChapterPlacement.ReservePlacement(p with { ExpiresUtc = p.ExpiresUtc.AddMinutes(1) }));
            Assert.Equal(raw, File.ReadAllText(path));
        }
        finally
        {
            Environment.SetEnvironmentVariable(m, oldM); Environment.SetEnvironmentVariable(a, oldA);
            area.Delete(recursive: true);
        }
    }
}
