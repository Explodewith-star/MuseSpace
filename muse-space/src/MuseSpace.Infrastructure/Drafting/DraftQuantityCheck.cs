using System.Text.Json;
using System.Text.RegularExpressions;

namespace MuseSpace.Infrastructure.Drafting;

/// <summary>Check quoted sums and changes of population. Evidence quality remains a semantic judgement.</summary>
internal static partial class DraftQuantityCheck
{
    // An unrelated number, estimate, or ambiguous partition is outside this check.
    [GeneratedRegex(@"[0-9]+|[零一二两三四五六七八九十百千万亿]+")]
    private static partial Regex Numbers();

    [GeneratedRegex(@"(?:加上|另加|再加|算上|连同)(?:了)?(?:他|她|我)?自己")]
    private static partial Regex AddedSelf();

    private static int? Value(string numeric)
    {
        if (int.TryParse(numeric, out var n)) return n;
        if (numeric.Length is < 1 or > 3) return null;
        var normalized = numeric.Replace('两', '二');
        static int Digit(char c) => "零一二三四五六七八九".IndexOf(c);
        if (normalized.Length == 1 && Digit(normalized[0]) >= 0) return Digit(normalized[0]);
        var ten = normalized.IndexOf('十');
        if (ten is < 0 or > 1 || normalized.Length > ten + 2) return null;
        var tens = ten == 0 ? 1 : Digit(normalized[0]);
        var units = ten + 1 == normalized.Length ? 0 : Digit(normalized[^1]);
        return tens > 0 && units >= 0 ? tens * 10 + units : null;
    }

    // Select a review obligation, never derive an actual headcount from keywords.
    // Require an initial count and an explicit final count of living people.
    [GeneratedRegex(@"(?:(?:^|[，。、；：\s])(?:数人|清点人数|数了数人)(?:$|[，。、；：\s])|(?:一共|共计|总共|合计)[零一二两三四五六七八九十百\d]+(?:个人|名活人|位活人|人|个(?=$|[，。、；：\s])))")]
    private static partial Regex InitialCount();

    [GeneratedRegex(@"(?:还剩|只剩|剩下|余下|仅余|仅剩)(?:了)?[零一二两三四五六七八九十百\d]+(?:个|名|位)?(?:活人|幸存者)")]
    private static partial Regex RemainingAlive();

    [GeneratedRegex(@"(?:里|内|场上|在场|现场|此处)[，, ]{0,2}(?:还剩|只剩|剩下|余下|仅余|仅剩)")]
    private static partial Regex LocalScope();

    // Only bind a requested total when the same point specifies movement and a final local count.
    [GeneratedRegex(@"(?:走出|离开|出门|离场|出去)[^。！？]{0,24}(?:回到|回来|回屋|返回|折返|重返)[^。！？]{0,12}(?:最后|最终|章末|结尾)[^。！？]{0,12}(?:里|内|在场|现场|场上)[^。！？\d零一二两三四五六七八九十百]{0,32}(?<n>[零一二两三四五六七八九十百\d]+)(?:个|名|位)?人[。！]?$")]
    private static partial Regex RoundTrip();

    public static int? ExpectedAfterReturn(string point) =>
        AuthorRequirement.Parse(point) is null && RoundTrip().Match(point.Trim()) is { Success: true } match
            ? Value(match.Groups["n"].Value) : null;

    [GeneratedRegex(@"(?:里|内|在场|现场|场上)(?:还|仍|还是|仍然)?(?:只有|只剩|仅有|仅剩)(?:了)?(?:他|她|我)?(?<n>[零一二两三四五六七八九十百\d]+)(?:个|名|位)?人[。！]?$")]
    private static partial Regex ExclusiveCount();

    public static bool HasCounterexample(string text, IReadOnlyList<string> quotes, int expected) =>
        quotes.Count > 0 && quotes[^1].Length <= 200 && ExclusiveCount().Match(quotes[^1]) is { Success: true } count
        && Value(count.Groups["n"].Value) is int n && n != expected
        && text.IndexOf(quotes[^1], StringComparison.Ordinal) == text.LastIndexOf(quotes[^1], StringComparison.Ordinal)
        && text.TrimEnd().TrimEnd('。', '！').EndsWith(quotes[^1].TrimEnd('。', '！'), StringComparison.Ordinal);

    public static bool RequiresBalance(IReadOnlyList<string> points, int index) =>
        ExpectedAfterReturn(points[index]) is not null || RemainingAlive().IsMatch(points[index]) && points.Take(index).Any(p => InitialCount().IsMatch(p));

    public static bool RequiresLocalScope(string point) => ExpectedAfterReturn(point) is not null || LocalScope().IsMatch(point);

    // Track only explicit, short participant events. Never resolve pronouns by guessing.
    [GeneratedRegex(@"^(?<who>[\p{IsCJKUnifiedIdeographs}]{1,4}?)(?:又|再次|已经|已)?(?:(?<death>死亡|死去|死了|身亡|丧生)|(?<exit>离开|离场|出门|走出|出屋|退场)|(?<enter>进门|进屋|回屋|返回|回来|折返|入场))(?:了)?[。！]?$")]
    private static partial Regex ParticipantEvent();

    [GeneratedRegex(@"(?:^|[。！；，\n])[\t ]*(?<clause>[\p{IsCJKUnifiedIdeographs}]{2,12})(?=[。！；，\n]|$)")]
    private static partial Regex BetweenQuotes();

    private static string? CheckParticipant(string quote, string? change, Dictionary<string, string> states,
        DraftNames names, int position)
    {
        var match = ParticipantEvent().Match(quote);
        if (!match.Success) return null;
        var who = match.Groups["who"].Value;
        if (who.EndsWith('没') || who.EndsWith('未') || who.EndsWith("没有", StringComparison.Ordinal))
            return "人数变化引文带有否定，请核对事件是否发生。";
        var actual = match.Groups["death"].Success ? "death" : match.Groups["exit"].Success ? "exit" : "enter";
        if (actual != change) return "人数变化类型与引文的进出或死亡动作不符。";
        if (who is "他" or "她" or "它" or "有人" or "一人" or "另一人" or "其中一人") return null;
        who = names.Resolve(who, position);
        if (states.TryGetValue(who, out var previous) && (previous == "death" || previous == actual))
            return $"「{who}」的状态变化重复或与死亡记录冲突，请核对是否遗漏中间事件。";
        states[who] = actual;
        return null;
    }

    [GeneratedRegex(@"(?:里|内|现场|在场)(?:仍|还|就)?(?:只有|只剩|仅有)(?:你我|我俩|咱俩|我们俩|他们俩|她们俩)[。！]?$")]
    private static partial Regex ExclusivePair();

    [GeneratedRegex(@"[零一二两三四五六七八九十百\d]+(?:个|名|位)?(?:活人|人|幸存者)")]
    private static partial Regex PeopleCount();

    // Search hints only. The reviewer still has to return one complete ordered ledger.
    internal static IEnumerable<string> LocalCountHints(string text)
    {
        return text.Split(['，', '。', '！', '；', '：', '\r', '\n'], StringSplitOptions.TrimEntries)
            .Where(s => s.Length is >= 3 and <= 70 && (PeopleCount().IsMatch(s) || ExclusivePair().IsMatch(s)))
            .Where(s => s.IndexOfAny(['里', '内', '场', '处']) >= 0 &&
                        text.IndexOf(s, StringComparison.Ordinal) == text.LastIndexOf(s, StringComparison.Ordinal))
            .Take(12);
    }

    // A balance at the first return is not necessarily the requested closing state.
    // Flag an explicit location change even if the narrator switched to a pronoun.
    // Do not guess the actor or authorize edits from this signal.
    [GeneratedRegex(@"(?:^|[。！？；，\n])[\t ]*(?:他|她|我|两人|二人|他们|她们|(?<name>[\p{IsCJKUnifiedIdeographs}]{2,4}?))??(?:然后|随即|便|又|转身|已经|接着)?(?:跨过了?门槛|(?:跨|迈|走|退|踏|跑)(?:出|进|入)了?(?:屋外|门外|门内|屋内|房间|房门|大门|屋子|船舱|舱门|[\p{IsCJKUnifiedIdeographs}]{1,5}室|屋|门|去|来)|出门|出屋|进门|进屋|回屋|离场)(?=[。；！，\n]|$)")]
    private static partial Regex LaterCrossing();

    [GeneratedRegex(@"(?:^|[。！？；，\n])[\t ]*(?:屋里|屋内|室内|房间里|舱内|舱里|场内|在场|现场|[\p{IsCJKUnifiedIdeographs}]{1,6}室里)(?:只剩|仅剩|仅有|只有)(?:了)?(?:他|她|我|[\p{IsCJKUnifiedIdeographs}]{2,4}?)??(?<n>[零一二两三四五六七八九十百\d]+)(?:个|名|位)?人(?=[。；！，\n]|$)")]
    private static partial Regex LaterCount();

    // A time clause can also report a completed exit, e.g. 他出门时把门带严。
    [GeneratedRegex(@"(?:^|[。！？；，\n])[\t ]*(?<who>[\p{IsCJKUnifiedIdeographs}]{2,4}?)(?:又|再次|随后|随即|转身|已经)?(?:出门|出屋|离场|走出|离开|进门|进屋|回屋|返回|入场|折返)(?:了)?(?:时(?=把|将|顺手|带上)|(?=[，。；！\n]|$)|(?:房间|屋子|房门|大门|舱门|门口|房门口|房|门|去|来)(?=[，。；！\n]|$))")]
    private static partial Regex LaterMovement();

    private static bool LaterParticipantEvent(string text, int after, string point, string last, int expected)
    {
        var tail = text[after..];
        bool Named(string name) => point.Contains(name, StringComparison.Ordinal) || last.Contains(name, StringComparison.Ordinal);
        bool Narration(int i) => text.LastIndexOf('“', after + i) <= text.LastIndexOf('”', after + i)
            && text.LastIndexOf('「', after + i) <= text.LastIndexOf('」', after + i);

        foreach (Match m in LaterMovement().Matches(tail))
            if (Named(m.Groups["who"].Value) && Narration(m.Index)) return true;
        foreach (Match m in LaterCrossing().Matches(tail))
            if ((!m.Groups["name"].Success || Named(m.Groups["name"].Value)) && Narration(m.Index)) return true;
        foreach (Match m in LaterCount().Matches(tail))
            if (Value(m.Groups["n"].Value) is int count && count != expected && Narration(m.Index)) return true;
        return false;
    }

    // Only compare a narrated local headcount against the running total between
    // two cited events. A discrepancy requests a second reading, never an edit.
    [GeneratedRegex(@"(?:^|[。！；\n])[\t ]*(?<place>屋里|屋内|室内|房间里|舱内|舱里|场内|在场|现场|[\p{IsCJKUnifiedIdeographs}]{1,6}室里)(?:仍然|仍|还|还是|依然)?(?:只剩|仅剩|仅有|只有)(?:了)?(?:他们|她们|我们|他|她|我|[\p{IsCJKUnifiedIdeographs}]{1,4}和[\p{IsCJKUnifiedIdeographs}]{1,4}|[\p{IsCJKUnifiedIdeographs}]{2,4})??(?<n>[零一二两三四五六七八九十百\d]+)(?:个|名|位)?人(?=[。；！\n]|$)")]
    private static partial Regex InterimCount();

    private static bool InconsistentCount(string text, int from, int until, long remaining, string requirement)
    {
        if (from >= until) return false;
        foreach (Match match in InterimCount().Matches(text[from..until]))
        {
            var place = match.Groups["place"].Value;
            var at = from + match.Groups["place"].Index;
            if (text.LastIndexOf('“', at) > text.LastIndexOf('”', at) ||
                text.LastIndexOf('「', at) > text.LastIndexOf('」', at)) continue;
            var location = place switch
            {
                "舱内" or "舱里" => "舱",
                _ when place.EndsWith("室里", StringComparison.Ordinal) => place[..^1],
                _ => place
            };
            if (!requirement.Contains(location, StringComparison.Ordinal)) continue;
            if (Value(match.Groups["n"].Value) is int n && n != remaining) return true;
        }
        return false;
    }

    // A discrepancy may come from the plan, the text or a mistaken extraction.
    // Request verification, never trigger a rewrite on this evidence alone.
    public static string? CheckBalance(JsonElement point, string text, DraftNames names, bool localRequired, int? expectedAfterReturn,
        IReadOnlyList<string> evidence, out string? calculation, string requirement)
    {
        calculation = null;
        if (!point.TryGetProperty("scope", out var scope) || scope.ValueKind != JsonValueKind.String
            || scope.GetString() is not ("alive" or "alive_here"))
            return "人数核对缺少明确范围，请区分全组存活与场内存活。";
        var local = scope.GetString() == "alive_here";
        if (localRequired && !local) return "要求核对场内活人，不能用全组幸存人数替代。";
        if (!point.TryGetProperty("changes", out var events) || events.ValueKind != JsonValueKind.Array
            || events.GetArrayLength() is < 1 or > 64 || evidence.Count != events.GetArrayLength() + 2)
            return "人数核对需要起始、每次变化和最后人数各一段原文，事件数与引文数量不符。";

        // One ordered set of quotes is shared by the trace and the calculation.
        var positions = new int[evidence.Count];
        var offset = 0;
        for (var i = 0; i < evidence.Count; i++)
        {
            var quote = evidence[i];
            if (quote.Length is < 2 or > 200) return $"人数引文 {i + 1} 长度不在 2 至 200 字符之间。";
            var pos = text.IndexOf(quote, StringComparison.Ordinal);
            if (pos < 0) return $"人数引文 {i + 1} 无法在原文定位。";
            if (pos != text.LastIndexOf(quote, StringComparison.Ordinal)) return $"人数引文 {i + 1} 重复，请补充相邻文字。";
            if (pos < offset) return $"人数引文 {i + 1} 与前一段重叠或顺序颠倒。";
            positions[i] = pos;
            offset = pos + quote.Length;
        }

        int? Count(string quote)
        {
            if (expectedAfterReturn is not null)
            {
                if (ExclusivePair().IsMatch(quote) && !Numbers().IsMatch(quote)) return 2;
                if (!PeopleCount().IsMatch(quote)) return null;
            }
            var numbers = Numbers().Matches(quote.Replace("一共", "共", StringComparison.Ordinal));
            return numbers.Count == 1 ? Value(numbers[0].Value) : null;
        }

        if (Count(evidence[0]) is not int start) return "起始人数引文应只包含一个明确的总数。";
        if (Count(evidence[^1]) is not int end) return "末尾人数引文应只包含一个明确的总数。";
        long remaining = start;
        int deaths = 0, exits = 0, entries = 0;
        var states = new Dictionary<string, string>(StringComparer.Ordinal);
        var eventIndex = 0;
        var returnedAfterExit = false;
        foreach (var change in events.EnumerateArray())
        {
            var type = change.ValueKind == JsonValueKind.String ? change.GetString() : null;
            eventIndex++;
            if (CheckParticipant(evidence[eventIndex], type, states, names, positions[eventIndex]) is { } conflict)
                return conflict;
            switch (type)
            {
                case "death": deaths++; remaining--; break;
                case "exit": exits++; if (local) remaining--; break;
                case "enter": returnedAfterExit |= exits > 0; entries++; if (local) remaining++; break;
                default: return $"第 {deaths + exits + entries + 1} 个人数变化未标明死亡、离场或进入。";
            }
            if (remaining < 0) return "按所引事件计算人数已小于零，请检查人员是否重复统计。";
            if (expectedAfterReturn is not null && eventIndex < events.GetArrayLength() &&
                InconsistentCount(text, positions[eventIndex] + evidence[eventIndex].Length,
                    positions[eventIndex + 1], remaining, requirement))
                return $"第 {eventIndex} 次出入后场内应有 {remaining} 人，中间叙述人数不一致，请复核事件与时点。";
        }
        // A correct sum may hide a skipped event. Check only complete clauses
        // between these exact excerpts and only people named in the ledger.
        for (var i = 1; i < positions.Length && states.Count > 0; i++)
        {
            var gapStart = positions[i - 1] + evidence[i - 1].Length;
            if (gapStart >= positions[i]) continue;
            var gap = text[gapStart..positions[i]];
            foreach (Match clause in BetweenQuotes().Matches(gap))
            {
                var action = ParticipantEvent().Match(clause.Groups["clause"].Value);
                if (!action.Success || (!local && !action.Groups["death"].Success)) continue;
                var person = names.Resolve(action.Groups["who"].Value, gapStart + clause.Index);
                if (states.ContainsKey(person))
                    return $"人数引文 {i} 与 {i + 1} 之间另有「{clause.Groups["clause"].Value}」，请复核有无遗漏事件。";
            }
        }
        if (expectedAfterReturn is int expected)
        {
            // The closing count cannot establish a return if the reviewer skipped another
            // crossing between the last event and the claimed final state.
            var lastChangeEnd = positions[^2] + evidence[^2].Length;
            if (lastChangeEnd < positions[^1] &&
                LaterParticipantEvent(text[..positions[^1]], lastChangeEnd, requirement, evidence[^1], expected))
                return "最后一次变化与结尾人数之间还有出入或不同人数，请按发生顺序补齐引文。";
            if (LaterParticipantEvent(text, offset, requirement, evidence[^1], expected))
                return "末次人数引文之后还有出入或不同人数，请核对真正结尾的在场者和全部变化。";
            if (!returnedAfterExit) return "未按计划顺序列出离开和返回，请核对出入事件。";
            if (end != expected) return $"计划要求返回后场内 {expected} 人，末尾引文为 {end} 人，请核对最后时点。";
        }
        var group = local ? "场内存活" : "全组存活";
        calculation = $"起始 {start} 人，死亡 {deaths}，离场 {exits}，进入 {entries}，{group}应为 {remaining} 人。";
        return remaining == end ? null : $"{calculation}结尾写为 {end} 人。请核对成员、出入和统计时点。";
    }

    public static IEnumerable<string> Conflicts(JsonElement review, string text)
    {
        if (!review.TryGetProperty("counts", out var items) || items.ValueKind != JsonValueKind.Array) yield break;
        foreach (var item in items.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object
                || !item.TryGetProperty("disjoint", out var disjoint) || disjoint.ValueKind != JsonValueKind.True
                || !item.TryGetProperty("quote", out var q) || q.ValueKind != JsonValueKind.String
                || q.GetString() is not { Length: > 0 and <= 200 } quote
                || !text.Contains(quote, StringComparison.Ordinal)
                || !item.TryGetProperty("total", out var t) || t.ValueKind != JsonValueKind.Number || !t.TryGetInt32(out var total)
                || !item.TryGetProperty("parts", out var p) || p.ValueKind != JsonValueKind.Array
                || p.GetArrayLength() is < 2 or > 20) continue;

            var parts = p.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.Number && x.TryGetInt32(out var v) ? v : -1).ToArray();
            if (parts.Any(n => n < 0)) continue;
            var numeric = AddedSelf().Replace(quote, "加上1人");
            var values = Numbers().Matches(numeric).Select(m => Value(m.Value)).ToArray();
            if (!values.SequenceEqual(parts.Append(total).Cast<int?>())) continue;
            var sum = parts.Sum(x => (long)x);
            if (sum != total)
                yield return $"原文「{quote}」的分项合计为 {sum}，与原文总数 {total} 不一致。请保留计划要求的总数，修正分项。";
        }
    }
}
