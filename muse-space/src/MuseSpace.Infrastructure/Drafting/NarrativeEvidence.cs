using System.Collections.Immutable;
using System.Text.RegularExpressions;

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
    public const string RuleVersion = "scene-evidence-v2";
    public IEnumerable<LocatedReading> Completed => Timeline.Where(e => e.Reading.Kind == EventKind.Complete);
}

internal static partial class NarrativeEvidence
{
    // A quotation can support more than one dimension. These cues only raise
    // review questions, never create a member, an observed fact or an action.
    [GeneratedRegex(@"(?:只有|仅有|唯有|仅限)[\p{IsCJKUnifiedIdeographs}]{1,6}(?:和|与|及|、)[\p{IsCJKUnifiedIdeographs}]{1,6}", RegexOptions.NonBacktracking)]
    private static partial Regex LimitedList();

    [GeneratedRegex(@"(?:可能|兴许|也许|大概|或许|没准|说不定|估计|怕是).{0,24}(?:谁|哪位|哪个人|某个人|某位)", RegexOptions.NonBacktracking)]
    private static partial Regex UnspecifiedPerson();

    [GeneratedRegex(@"^(?:我|他|她|本人)?(?:是)?(?:亲眼|亲耳|亲身|亲自)", RegexOptions.NonBacktracking)]
    private static partial Regex PersonalAttestation();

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
        var reportedLimits = new Dictionary<string, LocatedReading>();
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
                    if (knowledge.TryGetValue(key, out var prior) &&
                        prior.Reading.Kind is EventKind.Report or EventKind.NoView &&
                        item.Span.Paragraph - prior.Span.Paragraph <= 1 &&
                        PersonalAttestation().IsMatch(item.Reading.Citation.Quote))
                    {
                        notes.Add(new(ReadingConcern.SourceMismatch, prior, item));
                        break; // Do not promote a change of source just because the model chose Observe.
                    }
                    knowledge[key] = item;
                    break;
                case EventKind.Report:
                    if (LimitedList().IsMatch(item.Reading.Citation.Quote))
                        reportedLimits[actor] = item;
                    knowledge[key] = item;
                    break;
                case EventKind.Guess:
                    if (reportedLimits.TryGetValue(actor, out var restriction) &&
                        item.Span.Paragraph - restriction.Span.Paragraph <= 1 &&
                        UnspecifiedPerson().IsMatch(item.Reading.Citation.Quote))
                        notes.Add(new(ReadingConcern.Scope, restriction, item));
                    break;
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
