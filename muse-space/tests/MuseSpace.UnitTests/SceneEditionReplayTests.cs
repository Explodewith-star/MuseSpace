using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using MuseSpace.Infrastructure.Drafting;

namespace MuseSpace.UnitTests;

// Frozen synthetic input and raw replies, without a provider or business database.
public sealed class SceneEditionReplayTests
{
    private sealed record Edition(SceneTrialSource Source, SceneDesign Design, SectionQuestion[] Questions);
    private sealed record Replay(string WriterHash, string ReaderHash, string Prose, string Answer);

    private static T Fixture<T>(string name) => JsonSerializer.Deserialize<T>(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name)),
        new JsonSerializerOptions { Converters = { new JsonStringEnumConverter() },
            RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true })!;

    private static string Digest(string system, string user) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            system.ReplaceLineEndings("\n") + "\0" + user.ReplaceLineEndings("\n"))));

    [Fact]
    public async Task IncompleteOpeningCannotReachSecondSectionEvenAtExactTargetLength()
    {
        var story = Fixture<Edition>("EvidenceEdition.json");
        var replay = Fixture<Replay>("EvidenceEditionReplay.json");
        var revision = SceneChoice.Revision(story.Source, story.Design);
        int writes = 0, reads = 0;
        var draft = await SceneTrial.RunBoundAsync(story.Source, story.Design,
            [new(revision, story.Design.Fork.Question, "drawing", DesignStatus.Confirmed)],
            (_, _) => Task.FromResult<ScenePlanReview?>(new ScenePlanReview(PlanFinding.Supported,
                PlanFinding.Supported, PlanFinding.Supported, "回放已复核的试验分支")),
            async (input, ct) =>
            {
                Assert.Equal(input.Beats[0].TargetCharacters, replay.Prose.Count(c => c is >= '一' and <= '鿿'));
                var lines = input.Brief.Split('\n');
                var run = await SceneSections.WriteAsync(input, SceneDisclosureLayout.Revision(input),
                    [new(lines[0], "raise"), new(lines[1], "raise"), new(lines[2], "raise"),
                     new(lines[3], "raise"), new(lines[4], "front")], 700, 1000,
                    (system, user, _) =>
                    {
                        Assert.Equal(1, ++writes);
                        Assert.Equal(replay.WriterHash, Digest(system, user));
                        return Task.FromResult(replay.Prose);
                    },
                    (system, user, _) =>
                    {
                        Assert.Equal(1, ++reads);
                        Assert.Equal(replay.ReaderHash, Digest(system, user));
                        return Task.FromResult(replay.Answer);
                    }, ct, choice: new("settle", "校刊封面", "照片版", "速写版"),
                    questions: new("raise", [..story.Questions]));
                Assert.Equal("unmet", run.Stop);
                var audit = Assert.Single(run.Attempts).Review!;
                Assert.Null(audit.Error);
                // Verify actual omissions. The model's separate false alarm about the deadline
                // is documented in the evaluation and must not be required for rejection.
                Assert.Contains(audit.Findings, f => f.Goal.Id == "g0" && f.Issue == "unmet");
                Assert.Contains(audit.Findings, f => f.Goal.Id == "g4" && f.Issue == "unmet");
                Assert.Contains(audit.Findings, f => f.Goal.Id == "selection" && f.Issue is null);
                Assert.Null(run.Text);
                return run.Text ?? "";
            });
        Assert.Null(draft.Draft);
        Assert.Equal(1, writes);
        Assert.Equal(1, reads);
    }
}
