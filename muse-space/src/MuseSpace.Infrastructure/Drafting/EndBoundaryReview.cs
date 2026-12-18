using System.Text.Json;
using MuseSpace.Contracts.Chapters;

namespace MuseSpace.Infrastructure.Drafting;

/// <summary>Semantic verdict with exact local evidence. No inference from words in the author goal.</summary>
internal static class EndBoundaryReview
{
    internal const string Violation = "END_BOUNDARY";
    internal const string Unverified = "END_BOUNDARY_UNVERIFIED";
    internal const string Label = "章末动作";

    internal static bool Explicit(IReadOnlyList<string> points)
        => points.Any(p => AuthorRequirement.EndingAction(p) is not null);

    internal static bool AmbiguousPointShape(JsonElement result)
    {
        if (result.ValueKind != JsonValueKind.Object) return true;
        var lists = result.EnumerateObject().Where(p => p.NameEquals("must_include_checks")).Take(2).ToArray();
        return lists.Length > 1 ||
            (lists.Length == 1 && lists[0].Value.ValueKind == JsonValueKind.Array &&
                lists[0].Value.EnumerateArray().Any(check => check.ValueKind == JsonValueKind.Object &&
                    check.EnumerateObject().Where(p => p.NameEquals("index")).Take(2).Count() > 1));
    }

    internal static ChapterDraftPointTrace Read(JsonElement check, int index, string draft)
    {
        var reason = Field("reason")?.Trim();
        var finding = Field("finding");
        var endingQuote = Field("ending_quote")?.Trim();
        var eventQuote = Field("event_quote")?.Trim();
        string? Field(string key)
        {
            // Duplicate keys must not turn conflicting judgments into a pass.
            var values = check.EnumerateObject().Where(p => p.NameEquals(key)).Take(2).ToArray();
            return values.Length == 1 && values[0].Value.ValueKind == JsonValueKind.String
                ? values[0].Value.GetString() : null;
        }
        ChapterDraftPointTrace Hold(string detail) => new(index, null, false, null, Requirement: Label,
            Finding: "uncertain", Reason: detail);

        if (Field("basis") != "end_boundary" || reason is not { Length: > 0 and <= 300 } ||
            endingQuote is not { Length: >= 2 and <= 160 })
            return Hold("末次动作的评审依据或引文未核验。");
        var start = draft.IndexOf(endingQuote, StringComparison.Ordinal);
        // The anchor is a short action, not a passage that can swallow a whole later scene.
        var sentence = endingQuote.TrimEnd('。', '！', '？', '!', '?', '.',
            '”', '’', '」', '』', '\"', '\'');
        if (start < 0 || start != draft.LastIndexOf(endingQuote, StringComparison.Ordinal) ||
            sentence.Length < 2 || sentence.IndexOfAny(['。', '！', '？', '!', '?', '.', '\r', '\n', '\u2028', '\u2029']) >= 0)
            return Hold("无法唯一定位末次动作的连续短引文。");
        var tail = draft[(start + endingQuote.Length)..].Trim();

        if (finding == "next_event" && eventQuote is { Length: >= 2 and <= 160 } &&
            tail.IndexOf(eventQuote, StringComparison.Ordinal) is var eventAt && eventAt >= 0 &&
            eventAt == tail.LastIndexOf(eventQuote, StringComparison.Ordinal))
            return new(index, false, true, $"{endingQuote}\n{eventQuote}", [endingQuote, eventQuote],
                Requirement: Label, Finding: "contradicted", Reason: $"末次动作之后仍发生新事件：{reason}");

        if (finding != "ends" || eventQuote != "" || Field("tail") is not { Length: <= 600 } citedTail ||
            !tail.Equals(citedTail.Trim(), StringComparison.Ordinal))
            return Hold("结尾性质不明，或评审未逐字对照完整尾部；保留候选供人工核验。");
        IReadOnlyList<string> excerpts = tail.Length == 0 ? [endingQuote] : [endingQuote, tail];
        return new(index, true, true, string.Join("\n", excerpts), excerpts,
            Requirement: Label, Finding: "supported", Reason: reason);
    }
}
