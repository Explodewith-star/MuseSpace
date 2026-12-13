using System.Text.Json;
using System.Text.Json.Serialization;
using MuseSpace.Infrastructure.Drafting;

namespace MuseSpace.UnitTests;

public sealed class SceneDisclosureTests
{
    private static readonly SceneChoiceTests.Story Story = JsonSerializer.Deserialize<SceneChoiceTests.Story>(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "EvidenceSoundcheck.json")),
        new JsonSerializerOptions { Converters = { new JsonStringEnumConverter() } })!;

    private static async Task<SceneWritingInput> Prepare(SceneAlternative branch)
    {
        var revision = SceneChoice.Revision(Story.Source, Story.Design);
        SceneWritingInput? reviewed = null;
        var result = await SceneTrial.RunBoundAsync(Story.Source, Story.Design,
            [new(revision, Story.Design.Fork.Question, branch.Value, DesignStatus.Confirmed)],
            (input, _) =>
            {
                reviewed = input;
                return Task.FromResult<ScenePlanReview?>(new(PlanFinding.Supported, PlanFinding.Supported,
                    PlanFinding.Supported, "模拟输入检查"));
            }, (input, _) =>
            {
                Assert.Same(reviewed, input);
                return Task.FromResult("尚未记录。");
            });
        Assert.Empty(result.Errors);
        Assert.All(result.Draft!.CheckActions(new Dictionary<string, Citation>()),
            pair => Assert.Equal(ActionEvidence.Unverified, pair.Value));
        return reviewed!;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MoveOnceInSourceOrderWithoutChangingOtherInputs(bool first)
    {
        var fork = Story.Design.Fork;
        var chosen = first ? fork.First : fork.Second;
        var other = first ? fork.Second : fork.First;
        var input = await Prepare(chosen);
        var original = SceneBrief.Render(input, true);
        var lines = input.Brief.Split('\n');
        var version = SceneDisclosureLayout.Revision(input);
        SceneDisclosure[] approvals = [new(lines[2], "front"), new(lines[0], "raise"),
            new(lines[1], "front"), new(lines[3], "test")];
        var arranged = SceneBrief.RenderForReader(input, version, approvals);
        Assert.NotNull(arranged);
        Assert.Equal(arranged, SceneBrief.RenderForReader(input, version, approvals.Reverse()));
        Assert.Contains(chosen.Observation, arranged);
        Assert.DoesNotContain(other.Observation, arranged);
        Assert.DoesNotContain(other.Decision, arranged);
        foreach (var item in approvals)
        {
            Assert.Equal(2, arranged.Split(item.Line).Length);
            var step = Story.Source.Instructions[item.BeforeAction].Text;
            Assert.True(arranged.IndexOf(item.Line, StringComparison.Ordinal) <
                arranged.IndexOf(step, StringComparison.Ordinal));
        }
        Assert.True(arranged.IndexOf(lines[1], StringComparison.Ordinal) >
            arranged.IndexOf(Story.Source.Instructions["raise"].Text, StringComparison.Ordinal));
        Assert.Equal(original.Split('\n').Skip(4),
            arranged.Split('\n').Where(line => !line.StartsWith("到这个动作时", StringComparison.Ordinal)));
        Assert.Equal(original, SceneBrief.Render(input, true));
    }

    [Fact]
    public async Task ApprovalDoesNotSurviveBranchOrBackgroundChange()
    {
        var input = await Prepare(Story.Design.Fork.First);
        var version = SceneDisclosureLayout.Revision(input);
        SceneDisclosure[] approved = [new(input.Brief.Split('\n')[0], "raise")];
        Assert.Null(SceneBrief.RenderForReader(await Prepare(Story.Design.Fork.Second), version, approved));
        Assert.Null(SceneBrief.RenderForReader(input with { Brief = input.Brief + "。" }, version, approved));
    }

    [Fact]
    public async Task RejectWholeRequestOnInvalidOrAmbiguousSite()
    {
        var input = await Prepare(Story.Design.Fork.Second);
        var line = input.Brief.Split('\n')[0];
        var version = SceneDisclosureLayout.Revision(input);
        SceneDisclosure valid = new(line, "raise");
        Assert.Null(SceneBrief.RenderForReader(input, version, []));
        Assert.Null(SceneBrief.RenderForReader(input, version, [valid, new(line, "front")]));
        Assert.Null(SceneBrief.RenderForReader(input, version, [valid, new(line[..5], "front")]));
        Assert.Null(SceneBrief.RenderForReader(input, version, [new(line, "unknown")]));
        Assert.Null(SceneBrief.RenderForReader(input, version, [new(input.Brief, "raise")]));
        Assert.Null(SceneBrief.RenderForReader(input, version, [valid, new("未批准的故事事实。", "front")]));
        var duplicate = input with { Brief = input.Brief + "\n" + line };
        Assert.Null(SceneBrief.RenderForReader(duplicate, SceneDisclosureLayout.Revision(duplicate), [valid]));
        var repeated = input with { Beats = input.Beats.Add(input.Beats[0]) };
        Assert.Null(SceneBrief.RenderForReader(repeated, SceneDisclosureLayout.Revision(repeated), [valid]));
    }
}
