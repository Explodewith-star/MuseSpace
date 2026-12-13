using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MuseSpace.Infrastructure.Drafting;

// Isolated experiment. Only the caller supplies the approved brief and action wording.
internal sealed record SceneInstruction(string Text, string? Verb = null, string? Target = null);
internal sealed record SceneTrialSource(string TaskId, string ChapterId, string? Parent, string Brief,
    SceneOutlineContract Contract, IReadOnlyDictionary<string, SceneInstruction> Instructions, int TargetCharacters);
internal sealed record SceneMotive(string Actor, string Want, string Risk);
internal sealed record WritingStep(string Actor, string Instruction, int? Point, PlannedAction Proposal);
internal sealed record WritingBeat(int TargetCharacters, ImmutableArray<WritingStep> Steps);
internal sealed record SceneWritingInput(string Brief, ImmutableArray<SceneMotive> Motives,
    ImmutableArray<WritingBeat> Beats, ImmutableArray<string> FinalCast);
internal enum PlanFinding { Pending, Rejected, Supported }
internal sealed record ScenePlanReview(PlanFinding Observation, PlanFinding Outcome, PlanFinding Cost, string Reason);
internal sealed record SceneTrialResult(ImmutableArray<string> Errors, SceneDraft? Draft, ScenePlanReview? Review = null);
internal sealed record ActionToReview(string Id, string Actor, string? Verb, string? Target);
internal sealed record SceneDraft(string Text, EvidenceDocument Evidence, ImmutableArray<string> Actors,
    ImmutableArray<ActionToReview> Pending)
{
    // Report the evidence for each action separately. No plan-only action is cleared.
    public ImmutableDictionary<string, ActionEvidence> CheckActions(IReadOnlyDictionary<string, Citation> citations)
    {
        var readings = ImmutableDictionary.CreateBuilder<string, ActionEvidence>(StringComparer.Ordinal);
        var used = new Dictionary<EvidenceSpan, string>();
        foreach (var action in Pending)
        {
            var status = ActionEvidence.Unverified;
            if (action.Verb is not null && action.Target is not null &&
                citations.TryGetValue(action.Id, out var citation) && Evidence.TryBind(citation, out var span))
            {
                status = Evidence.Check(citation, action.Actor, action.Verb, action.Target, Actors);
                if (status == ActionEvidence.Supported && !used.TryAdd(span, action.Id))
                {
                    readings[used[span]] = ActionEvidence.Ambiguous;
                    status = ActionEvidence.Ambiguous;
                }
            }
            readings.Add(action.Id, status);
        }
        return readings.ToImmutable();
    }
}

internal static class SceneTrial
{
    private sealed record Proposal(SceneMotive[] Motives, PlannedBeat[] Beats, string[] FinalCast);

    private static readonly JsonSerializerOptions Format = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        AllowDuplicateProperties = false
    };

    // The bound route has no free-form model result, decision or cost to override the design.
    public static Task<SceneTrialResult> RunBoundAsync(SceneTrialSource source, SceneDesign design,
        IEnumerable<SceneCondition> conditions,
        Func<SceneWritingInput, CancellationToken, Task<ScenePlanReview?>> reviewContent,
        Func<SceneWritingInput, CancellationToken, Task<string>> write, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        var contract = source.Contract;
        var (branch, error) = SceneChoice.Resolve(source, design, conditions);
        if (branch is null) return Task.FromResult(new SceneTrialResult([error!], null));

        PlannedAction Bind(string id)
        {
            if (id == contract.Observation) return new(id, Result: branch.Observation);
            if (id == contract.Decision)
                return new(id, BasedOn: contract.Observation, Decision: branch.Decision,
                    Cost: $"{branch.CostBearer} · {branch.Cost}");
            return new(id);
        }
        var beats = design.Beats.Select(b => new PlannedBeat([.. b.Actions.Select(Bind)], b.CompletedPoints)).ToArray();
        var proposal = new Proposal(design.Motives, beats, contract.FinallyPresent);
        return RunPreparedAsync(source, proposal, reviewContent, write, cancellation);
    }

    public static async Task<SceneTrialResult> RunAsync(SceneTrialSource source, string json,
        Func<SceneWritingInput, CancellationToken, Task<ScenePlanReview?>> reviewContent,
        Func<SceneWritingInput, CancellationToken, Task<string>> write, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(json)) return new(["format"], null);
        Proposal? plan;
        try { plan = JsonSerializer.Deserialize<Proposal>(json, Format); }
        catch (JsonException) { return new(["format"], null); }

        return await RunPreparedAsync(source, plan, reviewContent, write, cancellation);
    }

    private static async Task<SceneTrialResult> RunPreparedAsync(SceneTrialSource source, Proposal? plan,
        Func<SceneWritingInput, CancellationToken, Task<ScenePlanReview?>> reviewContent,
        Func<SceneWritingInput, CancellationToken, Task<string>> write, CancellationToken cancellation)
    {
        var contract = source.Contract;
        if (string.IsNullOrWhiteSpace(source.TaskId) || string.IsNullOrWhiteSpace(source.ChapterId) ||
            string.IsNullOrWhiteSpace(source.Brief) || contract.Actions.Any(a =>
                !source.Instructions.TryGetValue(a.Id, out var text) || string.IsNullOrWhiteSpace(text.Text)))
            return new(["source"], null);

        // Nullability enforcement does not extend to individual collection elements.
        if (plan is null || plan.Beats.Length == 0 || source.TargetCharacters < plan.Beats.Length ||
            plan.Beats.Any(b => b is null || b.Steps.Any(s => s is null)) ||
            plan.FinalCast.Any(string.IsNullOrWhiteSpace))
            return new(["format"], null);
        if (plan.Motives.Length != contract.Actors.Length ||
            plan.Motives.Any(m => m is null || string.IsNullOrWhiteSpace(m.Want) || string.IsNullOrWhiteSpace(m.Risk)) ||
            !contract.Actors.ToHashSet(StringComparer.Ordinal).SetEquals(plan.Motives.Select(m => m.Actor)))
            return new(["motives"], null);

        var review = SceneOutlineCheck.ReviewPlan(contract, plan.Beats, plan.FinalCast);
        if (!review.Errors.IsEmpty) return new(review.Errors, null);
        foreach (var step in plan.Beats.SelectMany(b => b.Steps))
        {
            if (step.Id != contract.Observation && step.Result is not null ||
                step.Id != contract.Decision && (step.BasedOn is not null || step.Decision is not null || step.Cost is not null))
                return new(["unexpected-detail"], null);
        }

        var definitions = contract.Actions.ToDictionary(a => a.Id, StringComparer.Ordinal);
        WritingStep Bind(PlannedAction step)
        {
            var action = definitions[step.Id];
            return new(action.Actor, source.Instructions[action.Id].Text, action.Point, step);
        }
        int perBeat = Math.DivRem(source.TargetCharacters, plan.Beats.Length, out var remainder);
        var beats = plan.Beats.Select((b, i) => new WritingBeat(perBeat + (i < remainder ? 1 : 0),
            [.. b.Steps.Select(Bind)])).ToImmutableArray();
        var input = new SceneWritingInput(source.Brief, [.. plan.Motives], beats, review.FinalCast);
        var pending = beats.SelectMany(b => b.Steps).Select(s =>
        {
            var id = s.Proposal.Id;
            var instruction = source.Instructions[id];
            return new ActionToReview(id, s.Actor, instruction.Verb, instruction.Target);
        }).ToImmutableArray();
        cancellation.ThrowIfCancellationRequested();
        // The planner cannot certify its own additions in the JSON response.
        // Require a separate assessment of this exact immutable input before writing.
        var assessment = await reviewContent(input, cancellation);
        cancellation.ThrowIfCancellationRequested();
        if (assessment is null || string.IsNullOrWhiteSpace(assessment.Reason))
            return new(["review-pending"], null, assessment);
        var errors = ImmutableArray.CreateBuilder<string>();
        if (assessment.Observation != PlanFinding.Supported) errors.Add("review:observation");
        if (assessment.Outcome != PlanFinding.Supported) errors.Add("review:outcome");
        if (assessment.Cost != PlanFinding.Supported) errors.Add("review:cost");
        if (errors.Count > 0) return new(errors.ToImmutable(), null, assessment);

        var draft = await write(input, cancellation);
        cancellation.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(draft)) return new(["empty-draft"], null, assessment);

        // No proposed action is an observation. Post-write checks must bind to the draft alone.
        var evidence = new EvidenceDocument(source.TaskId, source.ChapterId, source.Parent, draft);
        return new([], new SceneDraft(draft, evidence, [.. input.Motives.Select(m => m.Actor)], pending), assessment);
    }
}
