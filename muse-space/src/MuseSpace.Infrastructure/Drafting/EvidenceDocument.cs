using MuseSpace.Domain.Entities;

namespace MuseSpace.Infrastructure.Drafting;

// Read-only experiment. No verdict here may authorize a repair, a save or a canon update.
internal sealed record EvidenceVersion(string Task, string Chapter, string? Parent, string TextHash);
internal sealed record Citation(EvidenceVersion Version, int Paragraph, string Quote);
internal readonly record struct EvidenceSpan(int Paragraph, int Start, int Length);
internal enum ActionEvidence { Unverified, Ambiguous, NeedsAntecedent, NotProven, Supported }

internal sealed class EvidenceDocument
{
    private readonly string _text;
    private readonly List<Range> _lines = [];
    public EvidenceVersion Version { get; }

    public EvidenceDocument(string task, string chapter, string? parent, string text)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(task);
        ArgumentException.ThrowIfNullOrWhiteSpace(chapter);
        ArgumentNullException.ThrowIfNull(text);
        _text = text;
        Version = new(task, chapter, parent, ChapterStoryText.Fingerprint(text));
        // Match ParagraphReviewStep numbering without losing the offsets of CRLF or blank lines.
        for (int i = 0; i < text.Length;)
        {
            if (char.IsWhiteSpace(text[i])) { i++; continue; }
            var start = i;
            while (i < text.Length && text[i] is not ('\r' or '\n')) i++;
            var end = i;
            while (end > start && char.IsWhiteSpace(text[end - 1])) end--;
            _lines.Add(start..end);
        }
    }

    public bool TryBind(Citation? citation, out EvidenceSpan span)
    {
        span = default;
        if (citation is null || citation.Version != Version || citation.Paragraph <= 0 ||
            citation.Paragraph > _lines.Count || string.IsNullOrWhiteSpace(citation.Quote)) return false;
        var quote = citation.Quote;
        if (char.IsLowSurrogate(quote[0]) || char.IsHighSurrogate(quote[^1])) return false;
        var range = _lines[citation.Paragraph - 1];
        var line = _text.AsSpan(range);
        var at = line.IndexOf(quote.AsSpan(), StringComparison.Ordinal);
        if (at < 0 || at != line.LastIndexOf(quote.AsSpan(), StringComparison.Ordinal)) return false;
        span = new(citation.Paragraph, range.Start.Value + at, quote.Length);
        return true;
    }

    // Only a closed, affirmative clause is sufficient. Unrecognized constructions remain unproven.
    public ActionEvidence Check(Citation citation, string actor, string verb, string target,
        IReadOnlyList<string> roster)
    {
        if (!TryBind(citation, out var span)) return ActionEvidence.Unverified;
        if (string.IsNullOrWhiteSpace(actor) || string.IsNullOrWhiteSpace(verb) ||
            string.IsNullOrWhiteSpace(target) || !roster.Contains(actor)) return ActionEvidence.NotProven;
        var range = _lines[span.Paragraph - 1];
        if (range.Start.Value != span.Start || range.End.Value != span.Start + span.Length)
            return ActionEvidence.Unverified;

        var line = citation.Quote.TrimEnd('。', '！');
        var sentenceStart = line.LastIndexOfAny(['。', '！', '？']) + 1;
        var sentence = line[sentenceStart..];
        var action = verb + target;
        if (!sentence.EndsWith(action, StringComparison.Ordinal)) return ActionEvidence.NotProven;
        var lead = sentence[..^action.Length];
        var split = lead.LastIndexOfAny(['，', ',']);
        var subject = lead[(split + 1)..];
        foreach (var motion in new[] { "伸出手", "伸手", "抬手", "用力", "轻轻", "缓缓" })
        {
            if (!subject.EndsWith(motion, StringComparison.Ordinal)) continue;
            subject = subject[..^motion.Length];
            break;
        }
        if (subject is "他" or "她" || (subject.Length == 0 && split > 0 && lead[0] is '他' or '她'))
        {
            var mentions = roster.Where(name => !string.IsNullOrWhiteSpace(name) &&
                line[..(sentenceStart + split + 1)].Contains(name, StringComparison.Ordinal)).Distinct().ToArray();
            return mentions.Length == 1 && mentions[0] == actor
                ? ActionEvidence.NeedsAntecedent : ActionEvidence.Ambiguous;
        }
        if (sentenceStart != 0) return ActionEvidence.NotProven;
        if (split < 0) return subject == actor ? ActionEvidence.Supported : ActionEvidence.NotProven;
        if (subject.Length == 0 && lead.StartsWith(actor, StringComparison.Ordinal) &&
            split > actor.Length && lead[actor.Length..split] is "走近" or "转身" or "伸手" or "抬手" or "上前")
            return ActionEvidence.Supported;
        return ActionEvidence.NotProven;
    }
}
