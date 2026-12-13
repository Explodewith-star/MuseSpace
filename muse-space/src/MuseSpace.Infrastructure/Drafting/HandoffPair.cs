namespace MuseSpace.Infrastructure.Drafting;

// Additional explicit authority from the caller, never inferred from the model's reply.
internal sealed record HandoffPair(Citation EarlierTake, Citation Handoff)
{
    internal bool TryLocate(EvidenceDocument document, string text, ReaderAudit audit, out EvidenceSpan earlier)
    {
        earlier = default;
        var last = audit.Findings[^1];
        if (last is not { Issue: "handoff-before", Custody.Problem: "handoff-before" } ||
            last.Goal.Handoff is not { } spec || !SceneCustody.Valid(last.Goal) ||
            last.Anchor != Handoff || spec.ApprovedEdit != Handoff ||
            !document.TryBind(Handoff, out var later) || last.Span != later ||
            !document.TryBind(EarlierTake, out earlier) || earlier.Start + earlier.Length > later.Start ||
            EarlierTake.Quote.Length is < 2 or > 120 || Handoff.Quote.Length is < 2 or > 120) return false;

        var sentences = SceneProbe.Sentences(text).ToArray();
        if (!sentences.Any(s => s.Paragraph == EarlierTake.Paragraph && s.Text == EarlierTake.Quote) ||
            !sentences.Any(s => s.Paragraph == later.Paragraph && s.Text == Handoff.Quote)) return false;

        var prior = audit.Findings.FirstOrDefault(f => f.Goal.Id == last.Goal.After);
        if (prior is null || prior.Signal != ReaderSignal.Shown || prior.Span.Start + prior.Span.Length > earlier.Start)
            return false;
        foreach (var finding in audit.Findings[..^1])
        {
            if (finding.Issue is not null || !document.TryBind(finding.Anchor, out var bound) ||
                bound != finding.Span || Overlaps(bound, earlier) || Overlaps(bound, later)) return false;
        }

        // Reconfirm an internally consistent original. Moving the pickup is safe
        // only if the recipient held it continuously up to the second location.
        var events = last.Custody.Events;
        if (events.IsDefaultOrEmpty || SceneCustody.Replay(document, prior, last, events).Problem != "handoff-unproven")
            return false;
        bool found = false;
        foreach (var e in events)
        {
            if (!document.TryBind(e.Evidence, out var span) ||
                e.Kind is CustodyKind.Offer or CustodyKind.Accept or CustodyKind.Withdraw) return false;
            if (span == earlier)
            {
                if (e.Kind != CustodyKind.Take || e.Actor != spec.To) return false;
                found = true;
            }
            else if (Overlaps(span, earlier) || Overlaps(span, later) ||
                (span.Start >= earlier.Start && span.Start < later.Start &&
                    e.Kind is not (CustodyKind.Mention or CustodyKind.Touch))) return false;
        }
        return found;
    }

    private static bool Overlaps(EvidenceSpan a, EvidenceSpan b) =>
        a.Start < b.Start + b.Length && b.Start < a.Start + a.Length;

    // Check where the new proof occurred, not just whether a handoff exists
    // somewhere in the scene. Compare external state changes at mapped offsets.
    internal bool Confirm(EvidenceDocument source, ReaderAudit before, string updated, ReaderAudit after,
        int firstLength, int secondLength)
    {
        if (!after.Clear || after.Findings[^1].Custody is not { Problem: null } proof ||
            !source.TryBind(EarlierTake, out var first) || !source.TryBind(Handoff, out var second)) return false;
        var spec = before.Findings[^1].Goal.Handoff!;
        var version = after.Version;
        var next = new EvidenceDocument(version.Task, version.Chapter, version.Parent, updated);
        var shift = firstLength - first.Length;
        var newFirst = first with { Length = firstLength };
        var newSecond = second with { Start = second.Start + shift, Length = secondLength };
        int Map(int start) => start < first.Start ? start :
            start < second.Start ? start + shift : start + shift + secondLength - second.Length;

        var priorId = before.Findings[^1].Goal.After;
        var prior = before.Findings.First(f => f.Goal.Id == priorId);
        var reread = after.Findings.First(f => f.Goal.Id == priorId);
        if (prior.Span != reread.Span || prior.Anchor.Quote != reread.Anchor.Quote) return false;

        var outside = new Queue<(int, CustodyKind, string)>();
        foreach (var e in before.Findings[^1].Custody!.Events)
        {
            if (!source.TryBind(e.Evidence, out var span)) return false;
            if (span != first && e.Kind is not (CustodyKind.Mention or CustodyKind.Touch))
                outside.Enqueue((Map(span.Start), e.Kind, e.Actor));
        }
        var actions = new List<(CustodyKind, string)>();
        bool firstObserved = false;
        foreach (var e in proof.Events)
        {
            if (!next.TryBind(e.Evidence, out var span)) return false;
            var passive = e.Kind is CustodyKind.Mention or CustodyKind.Touch;
            if (Overlaps(span, newFirst))
            {
                if (!Inside(span, newFirst) || !passive) return false;
                firstObserved = true;
            }
            else if (Overlaps(span, newSecond))
            {
                if (!Inside(span, newSecond)) return false;
                if (!passive) actions.Add((e.Kind, e.Actor));
            }
            else if (!passive && (!outside.TryDequeue(out var expected) || expected != (span.Start, e.Kind, e.Actor)))
                return false;
        }
        return firstObserved && outside.Count == 0 && actions.SequenceEqual([
            (CustodyKind.Take, spec.From), (CustodyKind.Offer, spec.From), (CustodyKind.Accept, spec.To)]);

        static bool Inside(EvidenceSpan span, EvidenceSpan region) =>
            span.Start >= region.Start && span.Start + span.Length <= region.Start + region.Length;
    }
}
