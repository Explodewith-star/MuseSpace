using System.Collections.Immutable;

namespace MuseSpace.Infrastructure.Drafting;

// These are candidate readings, not changes to story memory. Topics identify the
// same proposition, object or open decision within one supplied scene.
internal enum EventKind
{
    Observe, Report, Guess, NoView, Claim, Eyewitness, Deny,
    ClosedGroup, UnknownMember, KnownMember,
    Place, Hold, Touch, Take, Release,
    Intend, Complete,
    Dilemma, Inspect, Reason, Decide, FollowUp
}

internal enum ReadingConcern { UnsupportedClaim, SourceMismatch, Scope, MissingTransfer, MissingLink }

internal sealed record Reading(EventKind Kind, string Actor, string Topic, Citation Citation);
internal sealed record LocatedReading(Reading Reading, EvidenceSpan Span);
internal sealed record ReadingNote(ReadingConcern Concern, LocatedReading? Earlier, LocatedReading Later);
internal sealed record SceneAnalysis(
    EvidenceVersion Version, ImmutableArray<LocatedReading> Timeline, ImmutableArray<ReadingNote> Notes,
    string? Unverified)
{
    public const string RuleVersion = "scene-evidence-v1";
    public IEnumerable<LocatedReading> Completed => Timeline.Where(e => e.Reading.Kind == EventKind.Complete);
}

internal static class NarrativeEvidence
{
    // The caller groups normalized topics. Evidence must be bound to the same
    // immutable version before comparing any states, even when only one row is bad.
    public static SceneAnalysis Inspect(EvidenceDocument document, IEnumerable<Reading> candidates,
        CancellationToken cancellation = default)
    {
        SceneAnalysis Invalid(string reason) => new(document.Version, [], [], reason);
        cancellation.ThrowIfCancellationRequested();
        var timeline = ImmutableArray.CreateBuilder<LocatedReading>();
        var seen = new HashSet<Reading>();
        int last = -1;
        foreach (var row in candidates)
        {
            cancellation.ThrowIfCancellationRequested();
            if (row is null || !Enum.IsDefined(row.Kind) || string.IsNullOrWhiteSpace(row.Actor)
                || string.IsNullOrWhiteSpace(row.Topic) || !document.TryBind(row.Citation, out var span))
                return Invalid("invalid evidence");
            if (span.Start < last || !seen.Add(row)) return Invalid("unordered or duplicate evidence");
            last = span.Start;
            timeline.Add(new(row, span));
        }
        if (timeline.Count == 0) return Invalid("empty extraction");

        var notes = ImmutableArray.CreateBuilder<ReadingNote>();
        var knowledge = new Dictionary<(string Actor, string Topic), LocatedReading>();
        var groups = new Dictionary<string, LocatedReading>();
        var objects = new Dictionary<string, LocatedReading>();
        var decisions = new Dictionary<string, Choice>();

        void FinishChoice(string topic)
        {
            if (decisions.TryGetValue(topic, out var choice) &&
                choice is { Inspection: { } check, Decision: { } action, Explained: false } &&
                check.Span.Start < action.Span.Start)
                notes.Add(new(ReadingConcern.MissingLink, check, action));
        }

        foreach (var item in timeline)
        {
            cancellation.ThrowIfCancellationRequested();
            var (kind, actor, topic, _) = item.Reading;
            var key = (actor, topic);
            switch (kind)
            {
                case EventKind.Observe:
                case EventKind.Report:
                case EventKind.NoView:
                    knowledge[key] = item;
                    break;
                case EventKind.Claim:
                case EventKind.Eyewitness:
                    if (knowledge.TryGetValue(key, out var source) && source.Reading.Kind != EventKind.Observe)
                        notes.Add(new(kind == EventKind.Eyewitness ? ReadingConcern.SourceMismatch :
                            ReadingConcern.UnsupportedClaim, source, item));
                    else if (source is null)
                        notes.Add(new(ReadingConcern.UnsupportedClaim, null, item));
                    break;
                case EventKind.ClosedGroup:
                    groups[topic] = item;
                    break;
                case EventKind.UnknownMember:
                    if (groups.TryGetValue(topic, out var limit))
                        notes.Add(new(ReadingConcern.Scope, limit, item));
                    break;
                case EventKind.Place:
                case EventKind.Take:
                case EventKind.Release:
                    objects[topic] = item;
                    break;
                case EventKind.Hold:
                    if (objects.TryGetValue(topic, out var previous) &&
                        (previous.Reading.Kind is EventKind.Place or EventKind.Release || previous.Reading.Actor != actor))
                        notes.Add(new(ReadingConcern.MissingTransfer, previous, item));
                    break;
                case EventKind.Dilemma:
                    FinishChoice(topic);
                    decisions[topic] = new Choice();
                    break;
                case EventKind.Inspect:
                    if (decisions.TryGetValue(topic, out var question))
                    {
                        FinishChoice(topic);
                        question.Decision = null;
                        question.Inspection = item;
                        question.Explained = false;
                    }
                    break;
                case EventKind.Reason:
                case EventKind.FollowUp:
                    if (decisions.TryGetValue(topic, out var resolved))
                        resolved.Explained = true;
                    break;
                case EventKind.Decide:
                    if (decisions.TryGetValue(topic, out var choice) && choice.Decision is null)
                        choice.Decision = item;
                    break;
                // Guesses, intentions and contact are retained in the timeline,
                // never promoted into observations, completed acts or transfers.
            }
        }
        foreach (var topic in decisions.Keys) FinishChoice(topic);
        return new(document.Version, timeline.ToImmutable(), notes.ToImmutable(), null);
    }

    private sealed class Choice
    {
        public LocatedReading? Inspection;
        public LocatedReading? Decision;
        public bool Explained;
    }
}
