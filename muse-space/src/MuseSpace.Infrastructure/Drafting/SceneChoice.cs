using System.Security.Cryptography;
using System.Text.Json;

namespace MuseSpace.Infrastructure.Drafting;

// Approved design input for a single decision. Neither branch is evidence of written events.
internal sealed record SceneQuestion(string Action, string Observer, string Subject);
internal enum DesignStatus { Unknown, Hypothesis, Confirmed }
internal sealed record SceneCondition(string Revision, SceneQuestion Question, string Value, DesignStatus Status);
internal sealed record SceneAlternative(string Value, string Observation, string Decision, string CostBearer, string Cost);
internal sealed record SceneFork(SceneQuestion Question, SceneAlternative First, SceneAlternative Second);
internal sealed record SceneBeatLayout(string[] Actions, int[] CompletedPoints);
internal sealed record SceneDesign(SceneMotive[] Motives, SceneBeatLayout[] Beats, SceneFork Fork);

internal static class SceneChoice
{
    // A conservative fingerprint of the caller-approved inputs for this run, not a canon ID.
    public static string Revision(SceneTrialSource source, SceneDesign design) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { source, design })));

    // Binary only. An unresolved question never implies the other answer.
    internal static (SceneAlternative? Branch, string? Error) Resolve(SceneTrialSource source,
        SceneDesign design, IEnumerable<SceneCondition> conditions)
    {
        var contract = source.Contract;
        var fork = design.Fork;
        var question = fork.Question;
        if (string.IsNullOrWhiteSpace(question.Subject) || contract.Observation != question.Action ||
            !contract.Actions.Any(a => a.Id == question.Action && a.Actor == question.Observer))
            return (null, "question");

        // Until evidence transfer is represented, another character cannot act on this observation.
        if (!contract.Actions.Any(a => a.Id == contract.Decision && a.Actor == question.Observer))
            return (null, "decision-knowledge");

        foreach (var option in new[] { fork.First, fork.Second })
        {
            if (string.IsNullOrWhiteSpace(option.Value) || string.IsNullOrWhiteSpace(option.Observation) ||
                string.IsNullOrWhiteSpace(option.Decision) || string.IsNullOrWhiteSpace(option.Cost) ||
                !contract.Actors.Contains(option.CostBearer))
                return (null, "incomplete-choice");
        }
        if (fork.First.Value.Trim() == fork.Second.Value.Trim() ||
            fork.First.Observation.Trim() == fork.Second.Observation.Trim() ||
            fork.First.Decision.Trim() == fork.Second.Decision.Trim())
            return (null, "unchanged-choice");

        var revision = Revision(source, design);
        SceneAlternative? selected = null;
        foreach (var fact in conditions)
        {
            if (fact.Revision != revision || fact.Question != question || fact.Status != DesignStatus.Confirmed) continue;
            var option = fact.Value == fork.First.Value ? fork.First :
                fact.Value == fork.Second.Value ? fork.Second : null;
            if (option is null) return (null, "unsupported-value");
            if (selected is not null && selected != option) return (null, "conflicting-results");
            selected = option;
        }
        return selected is null ? (null, "unconfirmed") : (selected, null);
    }
}
