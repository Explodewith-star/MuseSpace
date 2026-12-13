using MuseSpace.Infrastructure.Drafting;

namespace MuseSpace.UnitTests;

public sealed class SceneOutlineTests
{
    // Synthetic, manually mapped actions. The model proposes order and causal
    // links; actor, movement and author requirement are not model-controlled.
    private static readonly SceneOutlineContract Contract = new(
        ["night", "day"], ["day"], ["night", "day"], [1, 2, 3, 4, 5],
        [
            new("open", "night", 2, SceneMove.Enter, []),
            new("alias", "night", 1, SceneMove.Inside, ["open"]),
            new("miss", "day", 3, SceneMove.Inside, ["open"]),
            new("catch", "day", 3, SceneMove.Inside, ["miss"]),
            new("notice", "night", 5, SceneMove.Inside, ["catch"]),
            new("leave", "day", 4, SceneMove.Exit, ["notice"]),
            new("check", "day", null, SceneMove.Outside, ["leave"]),
            new("return", "day", 4, SceneMove.Enter, ["check"]),
            new("choose", "day", null, SceneMove.Inside, ["return"])
        ], "check", "choose");

    private static PlannedAction[] Valid() =>
    [
        new("open"), new("alias"), new("miss"), new("catch"), new("notice"), new("leave"),
        new("check", Result: "隔门听不清屋内的话"), new("return"),
        new("choose", BasedOn: "check", Decision: "留在屋内一起记录封口现状", Cost: "白班推迟离开")
    ];

    [Fact]
    public void PlanPreservesAuthorNumbersAndResolvesEarlierResult()
    {
        var result = SceneOutlineCheck.Evaluate(Contract, Valid());
        Assert.Empty(result.Errors);
        Assert.Equal(["day", "night"], result.FinalCast.ToArray());
        Assert.Equal([2, 1, 3, 3, 5, 4, 4], result.OrderedPoints.ToArray());
    }

    [Fact]
    public void AllNumbersPresentDoesNotMeanAllActionsOccur()
    {
        var steps = Valid().Where(x => x.Id != "miss").ToArray();
        var result = SceneOutlineCheck.Evaluate(Contract, steps);
        Assert.Contains("missing:miss", result.Errors);
        Assert.Contains("order:catch", result.Errors);
    }

    [Fact]
    public void LateEntryAndUnreturnedDepartureAreSeparateFailures()
    {
        var late = Valid();
        (late[0], late[4]) = (late[4], late[0]);
        var result = SceneOutlineCheck.Evaluate(Contract, late);
        Assert.Contains("order:notice", result.Errors);
        Assert.Contains("location:notice", result.Errors);
        var absent = SceneOutlineCheck.Evaluate(Contract, Valid().Where(x => x.Id != "return"));
        Assert.Contains("final-cast", absent.Errors);
        Assert.Contains("location:choose", absent.Errors);
    }

    [Theory]
    [InlineData("unknown", "unknown:unknown")]
    [InlineData("return", "duplicate:return")]
    public void CannotInventOrRepeatActions(string step, string expected)
    {
        var result = SceneOutlineCheck.Evaluate(Contract, Valid().Append(new(step)));
        Assert.Contains(expected, result.Errors);
    }

    [Fact]
    public void DecisionCannotUseAnUnrelatedOrFutureCheck()
    {
        var steps = Valid();
        steps[^1] = steps[^1] with { BasedOn = "alias", Cost = "" };
        var result = SceneOutlineCheck.Evaluate(Contract, steps);
        Assert.Contains("decision-source", result.Errors);
        Assert.Contains("missing-stakes", result.Errors);
        steps = Valid();
        (steps[6], steps[8]) = (steps[8], steps[6]);
        Assert.Contains("decision-source", SceneOutlineCheck.Evaluate(Contract, steps).Errors);
        steps = Valid();
        steps[6] = new("check");
        Assert.Contains("decision-source", SceneOutlineCheck.Evaluate(Contract, steps).Errors);
    }

    [Fact]
    public void InvalidContractCannotProduceAnApprovedOutline()
    {
        var broken = Contract with { Actors = ["night"] };
        Assert.Contains("contract", SceneOutlineCheck.Evaluate(broken, Valid()).Errors);
        var missing = Contract with { RequiredPoints = [1, 2, 3, 4, 5, 6] };
        Assert.Contains("contract", SceneOutlineCheck.Evaluate(missing, Valid()).Errors);
    }

    [Fact]
    public void CompleteListCannotHideWrongBeatOrContradictoryEnding()
    {
        var steps = Valid();
        PlannedBeat[] beats = [new(steps[..4], [1, 3]), new(steps[4..8], [4, 5]), new(steps[8..], [2])];
        var wrong = SceneOutlineCheck.ReviewPlan(Contract, beats, ["night"]);
        Assert.Equal(new[] { "beat:1", "beat:3", "ending" }, wrong.Errors.ToArray());
        beats[0] = beats[0] with { CompletedPoints = [1, 2, 3] };
        beats[2] = beats[2] with { CompletedPoints = [] };
        Assert.Empty(SceneOutlineCheck.ReviewPlan(Contract, beats, ["night", "day"]).Errors);
    }

    [Fact]
    public void DifferentActorsCanCompleteAPointAcrossBeats()
    {
        var contract = new SceneOutlineContract(["reader", "clerk"], ["reader", "clerk"],
            ["reader", "clerk"], [17], [new("read", "reader", 17, SceneMove.Inside, []),
            new("wait", "clerk", 17, SceneMove.Inside, ["read"])], "read", "wait");
        PlannedBeat[] beats = [new([new("read", Result: "读到缺页处")], []),
            new([new("wait", BasedOn: "read", Decision: "暂停装订", Cost: "不能按时交付")], [17])];
        Assert.Empty(SceneOutlineCheck.ReviewPlan(contract, beats, ["clerk", "reader"]).Errors);
        var broken = contract with { InitiallyPresent = ["clerk", "reader", "reader"] };
        Assert.Contains("contract", SceneOutlineCheck.ReviewPlan(broken, beats, ["reader", "clerk"]).Errors);
    }
}
