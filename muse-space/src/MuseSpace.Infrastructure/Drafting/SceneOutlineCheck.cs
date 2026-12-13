using System.Collections.Immutable;

namespace MuseSpace.Infrastructure.Drafting;

// Offline only. A trusted outline defines atomic actions, not free-form model text.
// One author point can require multiple actions (e.g. leave and return).
internal enum SceneMove { Inside, Outside, Enter, Exit }
internal sealed record SceneAction(string Id, string Actor, int? Point, SceneMove Move, string[] After);
internal sealed record SceneOutlineContract(string[] Actors, string[] InitiallyPresent, string[] FinallyPresent,
    int[] RequiredPoints, SceneAction[] Actions, string Observation, string Decision);
internal sealed record PlannedAction(string Id, string? Result = null, string? BasedOn = null,
    string? Decision = null, string? Cost = null);
internal sealed record PlannedBeat(PlannedAction[] Steps, int[] CompletedPoints);
internal sealed record OutlineReview(ImmutableArray<string> Errors, ImmutableArray<string> FinalCast,
    ImmutableArray<int> OrderedPoints);

internal static class SceneOutlineCheck
{
    // Each author point is credited in the beat completing its last action.
    // A separate final claim must agree with the simulated cast.
    public static OutlineReview ReviewPlan(SceneOutlineContract contract, PlannedBeat[] beats, string[] finalClaim)
    {
        var review = Evaluate(contract, beats.SelectMany(b => b.Steps));
        if (!review.Errors.IsEmpty) return review;
        var errors = review.Errors.ToBuilder();
        var beatById = beats.SelectMany((beat, i) => beat.Steps.Select(step => (step.Id, Index: i)))
            .ToDictionary(x => x.Id, x => x.Index, StringComparer.Ordinal);
        var completed = contract.Actions.Where(a => a.Point.HasValue)
            .GroupBy(a => a.Point!.Value).ToLookup(g => g.Max(a => beatById[a.Id]), g => g.Key);
        for (int i = 0; i < beats.Length; i++)
        {
            if (beats[i].Steps.Length == 0 || !beats[i].CompletedPoints.Order().SequenceEqual(completed[i].Order()))
                errors.Add($"beat:{i + 1}");
        }
        if (!finalClaim.Order(StringComparer.Ordinal).SequenceEqual(review.FinalCast)) errors.Add("ending");
        return review with { Errors = errors.ToImmutable() };
    }

    // Validate one decision and its supporting observation, not literary quality.
    public static OutlineReview Evaluate(SceneOutlineContract contract, IEnumerable<PlannedAction> order)
    {
        var actors = contract.Actors.ToHashSet(StringComparer.Ordinal);
        var ids = contract.Actions.Select(a => a.Id).ToHashSet(StringComparer.Ordinal);
        var required = contract.RequiredPoints.ToHashSet();
        if (actors.Count != contract.Actors.Length || actors.Any(string.IsNullOrWhiteSpace) ||
            contract.InitiallyPresent.Distinct().Count() != contract.InitiallyPresent.Length ||
            contract.FinallyPresent.Distinct().Count() != contract.FinallyPresent.Length ||
            !actors.IsSupersetOf(contract.InitiallyPresent) || !actors.IsSupersetOf(contract.FinallyPresent) ||
            ids.Count != contract.Actions.Length || ids.Any(string.IsNullOrWhiteSpace) ||
            contract.Observation == contract.Decision || !ids.Contains(contract.Observation) ||
            !ids.Contains(contract.Decision) || required.Count != contract.RequiredPoints.Length ||
            required.Any(n => n <= 0) ||
            !required.SetEquals(contract.Actions.Where(a => a.Point.HasValue).Select(a => a.Point!.Value)) ||
            contract.Actions.Any(a => !actors.Contains(a.Actor) || !Enum.IsDefined(a.Move) ||
                !ids.IsSupersetOf(a.After) || a.After.Contains(a.Id)))
            return new(["contract"], [], []);

        var definitions = contract.Actions.ToDictionary(a => a.Id, StringComparer.Ordinal);
        var present = contract.InitiallyPresent.ToHashSet(StringComparer.Ordinal);
        var errors = ImmutableArray.CreateBuilder<string>();
        var points = ImmutableArray.CreateBuilder<int>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var valid = new HashSet<string>(StringComparer.Ordinal);
        bool hasObservation = false;
        foreach (var step in order)
        {
            if (string.IsNullOrWhiteSpace(step.Id) || !definitions.TryGetValue(step.Id, out var action))
            {
                errors.Add($"unknown:{step.Id}");
                continue;
            }
            if (!seen.Add(step.Id))
            {
                errors.Add($"duplicate:{step.Id}");
                continue;
            }
            int before = errors.Count;
            if (action.Point is { } number) points.Add(number);
            if (!valid.IsSupersetOf(action.After)) errors.Add($"order:{step.Id}");
            var needsPresence = action.Move is SceneMove.Inside or SceneMove.Exit;
            if (present.Contains(action.Actor) != needsPresence) errors.Add($"location:{step.Id}");
            if (step.Id == contract.Decision)
            {
                if (step.BasedOn != contract.Observation || !hasObservation) errors.Add("decision-source");
                if (string.IsNullOrWhiteSpace(step.Decision) || string.IsNullOrWhiteSpace(step.Cost))
                    errors.Add("missing-stakes");
            }
            if (errors.Count != before) continue;
            valid.Add(step.Id);
            if (action.Move == SceneMove.Enter) present.Add(action.Actor);
            if (action.Move == SceneMove.Exit) present.Remove(action.Actor);
            if (step.Id == contract.Observation) hasObservation = !string.IsNullOrWhiteSpace(step.Result);
        }
        foreach (var action in contract.Actions)
            if (!seen.Contains(action.Id)) errors.Add($"missing:{action.Id}");
        if (!present.SetEquals(contract.FinallyPresent)) errors.Add("final-cast");
        return new(errors.ToImmutable(), [.. present.Order(StringComparer.Ordinal)], points.ToImmutable());
    }
}
