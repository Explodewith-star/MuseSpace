namespace MuseSpace.Infrastructure.Drafting;

// A suggestion contains evidence only. It is not a HandoffPair or an editing grant.
internal sealed record HandoffSuggestion(Citation Pickup, Citation Later);
internal sealed record HandoffAssessment(CustodyCheck? Evidence, HandoffSuggestion? Suggestion, string? Stop);

internal static class HandoffLocator
{
    internal static async Task<HandoffAssessment> InspectAsync(string text, ReaderAudit observed, ReaderGoal goal,
        Func<string, string, CancellationToken, Task<string>> ask, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        var version = observed.Version;
        var doc = new EvidenceDocument(version.Task, version.Chapter, version.Parent, text);
        if (doc.Version != version || !observed.Clear || goal.Handoff is not { ApprovedEdit: null } spec ||
            !SceneCustody.Valid(goal, readOnly: true) || goal.Probe is not null ||
            observed.Findings.Any(f => f.Goal.Id == goal.Id || !doc.TryBind(f.Anchor, out var s) || s != f.Span))
            return new(null, null, "source");
        var prior = observed.Findings.FirstOrDefault(f => f.Goal.Id == goal.After);
        if (prior is not { Signal: ReaderSignal.Shown }) return new(null, null, "prerequisite");

        var proof = await SceneCustody.InspectActualAsync(doc, text, goal, prior, ask, cancellation);
        if (proof.Problem != "handoff-unproven") return new(proof, null, proof.Problem);
        HandoffAssessment Stop(string reason) => new(proof, null, reason);
        if (proof.Events.Any(e => e.Kind is CustodyKind.Offer or CustodyKind.Accept or CustodyKind.Withdraw))
            return Stop("prior-attempt");

        EvidenceSpan? pickup = null;
        int until = text.Length;
        foreach (var e in proof.Events)
        {
            if (!doc.TryBind(e.Evidence, out var span)) return Stop("citation");
            if (span.Start < prior.Span.Start + prior.Span.Length) continue;
            if (e.Kind == CustodyKind.Take && e.Actor == spec.To)
            {
                if (pickup is not null) return Stop("multiple-pickups");
                pickup = span;
            }
            else if (pickup is not null && e.Kind is not (CustodyKind.Mention or CustodyKind.Touch))
                until = Math.Min(until, span.Start);
        }
        if (pickup is not { } taken) return Stop("no-pickup");

        Citation? first = null, second = null;
        foreach (var sentence in SceneProbe.Sentences(text))
        {
            var quote = sentence.Text;
            if (!quote.StartsWith(spec.From, StringComparison.Ordinal) &&
                !quote.StartsWith(spec.To, StringComparison.Ordinal)) continue;
            var citation = new Citation(version, sentence.Paragraph, quote);
            if (!doc.TryBind(citation, out var span)) return Stop("ambiguous");
            var end = span.Start + span.Length;
            if (end <= taken.Start || span.Start >= until) continue;
            bool containsTake = span.Start <= taken.Start && taken.Start + taken.Length <= end;
            if (!containsTake && !quote.StartsWith(spec.From, StringComparison.Ordinal)) continue;
            // Sentence splitting leaves a dialogue attribution after the closing quote.
            // Exclude the attribution without discarding a later independent action.
            if (!containsTake && span.Start > 0 && text[span.Start - 1] is '”' or '」' or '"' &&
                quote[spec.From.Length..] is "问。" or "说。" or "答。" or "说道。" or "问道。") continue;
            if (quote.Length is < 2 or > 120 || end > until || !quote.EndsWith('。') ||
                quote.IndexOfAny(['“', '”', '「', '」', '"', '：', '？', '！']) >= 0 ||
                text.IndexOf(quote, StringComparison.Ordinal) != text.LastIndexOf(quote, StringComparison.Ordinal) ||
                observed.Findings.Any(f => f.Span.Start < end && span.Start < f.Span.Start + f.Span.Length))
                return Stop("protected");
            if (containsTake)
            {
                if (!quote.StartsWith(spec.To, StringComparison.Ordinal) ||
                    !quote.Contains(goal.TransferItem!, StringComparison.Ordinal)) return Stop("pickup-actor");
                first = citation;
                continue;
            }
            if (second is not null) return Stop("multiple-sites");
            if (proof.Events.Any(e => doc.TryBind(e.Evidence, out var s) &&
                s.Start < end && span.Start < s.Start + s.Length)) return Stop("occupied");
            second = citation;
        }
        if (first is null || second is null) return Stop("no-site");
        return new(proof, new(first, second), null);
    }
}
