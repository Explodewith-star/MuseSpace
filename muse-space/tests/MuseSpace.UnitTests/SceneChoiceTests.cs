using System.Text.Json;
using System.Text.Json.Serialization;
using MuseSpace.Infrastructure.Drafting;

namespace MuseSpace.UnitTests;

public sealed class SceneChoiceTests
{
    internal sealed record Story(SceneTrialSource Source, SceneDesign Design);
    internal static Story ReadStory()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "EvidenceShadow.json");
        return JsonSerializer.Deserialize<Story>(File.ReadAllText(path), new JsonSerializerOptions
        {
            Converters = { new JsonStringEnumConverter() },
            RespectRequiredConstructorParameters = true,
            RespectNullableAnnotations = true,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
        })!;
    }

    private readonly Story story = ReadStory();

    private string Revision => SceneChoice.Revision(story.Source, story.Design);

    private static Task<SceneTrialResult> MustStop(Story sample, params SceneCondition[] conditions) =>
        SceneTrial.RunBoundAsync(sample.Source, sample.Design, conditions,
            (_, _) => throw new InvalidOperationException("Unexpected review"),
            (_, _) => throw new InvalidOperationException("Unexpected writer"));

    [Fact]
    public async Task ReversingObservationChangesChoiceAndWhoPaysWithoutLeakingAlternatives()
    {
        var fork = story.Design.Fork;
        foreach (var (current, other) in new[] { (fork.First, fork.Second), (fork.Second, fork.First) })
        {
            SceneWritingInput? reviewed = null;
            var result = await SceneTrial.RunBoundAsync(story.Source, story.Design,
                [new(Revision, fork.Question, other.Value, DesignStatus.Hypothesis),
                 new(Revision, fork.Question, current.Value, DesignStatus.Confirmed)],
                (input, _) =>
                {
                    reviewed = input;
                    return Task.FromResult<ScenePlanReview?>(new(PlanFinding.Supported, PlanFinding.Supported,
                        PlanFinding.Supported, "模拟外部复核"));
                }, (input, _) =>
                {
                    Assert.Same(reviewed, input);
                    var decision = input.Beats[^1].Steps[^1].Proposal;
                    Assert.Equal(current.Decision, decision.Decision);
                    Assert.Equal(fork.Question.Action, decision.BasedOn);
                    Assert.Contains(current.CostBearer, decision.Cost);
                    foreach (var grouped in new[] { false, true })
                    {
                        var text = SceneBrief.Render(input, grouped);
                        Assert.Contains(current.Observation, text);
                        Assert.Contains(current.Cost, text);
                        Assert.DoesNotContain(other.Observation, text);
                        Assert.DoesNotContain(other.Decision, text);
                        Assert.DoesNotContain(other.Cost, text);
                    }
                    return Task.FromResult("灯亮了。");
                });
            Assert.Empty(result.Errors);
            Assert.Equal(6, result.Draft!.Pending.Length);
        }
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("hypothesis")]
    [InlineData("unknown")]
    [InlineData("subject")]
    [InlineData("observer")]
    [InlineData("action")]
    public async Task MissingOrUnrelatedEvidenceIsNotANegativeObservation(string issue)
    {
        var fork = story.Design.Fork;
        var source = fork.Question;
        var question = issue switch
        {
            "subject" => source with { Subject = "帆是谁做的" },
            "observer" => source with { Observer = "陈素" },
            "action" => source with { Action = "raise" },
            _ => source
        };
        DesignStatus status = issue switch
        {
            "hypothesis" => DesignStatus.Hypothesis,
            "unknown" => DesignStatus.Unknown,
            _ => DesignStatus.Confirmed
        };
        var result = await MustStop(story, issue == "missing" ? [] : [new(Revision, question, fork.First.Value, status)]);
        Assert.Contains("unconfirmed", result.Errors);
    }

    [Fact]
    public async Task AConflictDoesNotDependOnInputOrder()
    {
        var fork = story.Design.Fork;
        var a = new SceneCondition(Revision, fork.Question, fork.First.Value, DesignStatus.Confirmed);
        var b = a with { Value = fork.Second.Value };
        Assert.Contains("conflicting-results", (await MustStop(story, a, b)).Errors);
        Assert.Contains("conflicting-results", (await MustStop(story, b, a)).Errors);
    }

    [Theory]
    [InlineData("same-answer", "unchanged-choice")]
    [InlineData("same-decision", "unchanged-choice")]
    [InlineData("same-observation", "unchanged-choice")]
    [InlineData("no-cost", "incomplete-choice")]
    [InlineData("unknown-payer", "incomplete-choice")]
    [InlineData("wrong-actor", "question")]
    public async Task CounterfactualRequiresDistinctResultsAndDecisions(string issue, string reason)
    {
        var fork = story.Design.Fork;
        var second = issue switch
        {
            "same-answer" => fork.Second with { Value = fork.First.Value },
            "same-decision" => fork.Second with { Decision = fork.First.Decision + " " },
            "same-observation" => fork.Second with { Observation = fork.First.Observation },
            "no-cost" => fork.Second with { Cost = "" },
            "unknown-payer" => fork.Second with { CostBearer = "观众" },
            _ => fork.Second
        };
        var question = issue == "wrong-actor" ? fork.Question with { Observer = "陈素" } : fork.Question;
        var design = story.Design with { Fork = fork with { Question = question, Second = second } };
        var result = await MustStop(story with { Design = design },
            new SceneCondition(Revision, question, fork.First.Value, DesignStatus.Confirmed));
        Assert.Contains(reason, result.Errors);
    }

    [Theory]
    [InlineData("指印属第三人")]
    [InlineData("值班簿压痕")]
    public void CannotSubstituteAnIdentityOrRewriteTheObject(string invented)
    {
        var question = new SceneQuestion("inspect", "周南", "封蜡是否仍然完整");
        var fork = new SceneFork(question,
            new("intact", "封蜡未破", "原样交接", "周南", "留在屋内一起登记"),
            new("broken", "封蜡裂开", "暂停交接", "林岚", "推迟接班"));
        var contract = new SceneOutlineContract(["周南", "林岚"], ["周南"], ["周南"], [1],
            [new("inspect", "周南", 1, SceneMove.Inside, []),
             new("log", "周南", null, SceneMove.Inside, ["inspect"])], "inspect", "log");
        var source = story.Source with { Contract = contract };
        var design = story.Design with { Fork = fork };
        var result = SceneChoice.Resolve(source, design,
            [new(SceneChoice.Revision(source, design), question, invented, DesignStatus.Confirmed)]);
        Assert.Null(result.Branch);
        Assert.Equal("unsupported-value", result.Error);
    }

    [Theory]
    [InlineData("task")]
    [InlineData("chapter")]
    [InlineData("parent")]
    [InlineData("instruction")]
    [InlineData("decision")]
    public async Task StaleDesignCannotSupplyEvidence(string change)
    {
        var question = story.Design.Fork.Question;
        var stale = new SceneCondition(Revision, question, story.Design.Fork.First.Value, DesignStatus.Confirmed);
        var source = story.Source;
        var design = story.Design;
        switch (change)
        {
            case "task": source = source with { TaskId = "next" }; break;
            case "chapter": source = source with { ChapterId = "next" }; break;
            case "parent": source = source with { Parent = "revised" }; break;
            case "instruction": source = source with { Brief = "变更后的设定" }; break;
            case "decision":
                design = design with { Fork = design.Fork with
                    { First = design.Fork.First with { Decision = "取消试演" } } };
                break;
        }
        Assert.Contains("unconfirmed", (await MustStop(new Story(source, design), stale)).Errors);
    }

    [Fact]
    public async Task DecisionMakerCannotKnowAnotherPersonsUnsharedObservation()
    {
        var contract = story.Source.Contract;
        var revised = contract with { Actions = contract.Actions.Select(a => a.Id == contract.Decision
            ? a with { Actor = "陈素" } : a).ToArray() };
        var source = story.Source with { Contract = revised };
        var fact = new SceneCondition(SceneChoice.Revision(source, story.Design), story.Design.Fork.Question,
            story.Design.Fork.First.Value, DesignStatus.Confirmed);
        Assert.Contains("decision-knowledge", (await MustStop(story with { Source = source }, fact)).Errors);
    }

    [Fact]
    public async Task EvenABoundChoiceNeedsIndependentReview()
    {
        var fork = story.Design.Fork;
        var result = await SceneTrial.RunBoundAsync(story.Source, story.Design,
            [new(Revision, fork.Question, fork.First.Value, DesignStatus.Confirmed)],
            (_, _) => Task.FromResult<ScenePlanReview?>(null),
            (_, _) => throw new InvalidOperationException("Unexpected writer"));
        Assert.Contains("review-pending", result.Errors);
    }
}
