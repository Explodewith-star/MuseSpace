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

    public static bool RequiresBalance(IReadOnlyList<string> points, int index) =>
        RemainingAlive().IsMatch(points[index]) && points.Take(index).Any(p => InitialCount().IsMatch(p));

    public static bool RequiresLocalScope(string point) => LocalScope().IsMatch(point);

    // A discrepancy may come from the plan, the text or a mistaken extraction.
    // Request verification, never trigger a rewrite on this evidence alone.
    public static string? CheckBalance(JsonElement point, string text, bool localRequired,
        out List<string> anchors, out string? calculation)
    {
        calculation = null;
        const string invalid = "人数变化缺少唯一、按序的计数或事件原文，请核对统计对象。";
        anchors = [];
        if (!point.TryGetProperty("balance", out var balance) || balance.ValueKind != JsonValueKind.Object
            || Field(balance, "scope") is not ("alive" or "alive_here")
            || !balance.TryGetProperty("events", out var events) || events.ValueKind != JsonValueKind.Array
            || events.GetArrayLength() is < 1 or > 64)
            return invalid;

        var local = Field(balance, "scope") == "alive_here";
        if (localRequired && !local) return "要求核对场内活人，不能用全组幸存人数替代。";
        var offset = 0;
        var quotes = anchors;
        static string? Field(JsonElement item, string key) =>
            item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var field)
            && field.ValueKind == JsonValueKind.String ? field.GetString()?.Trim() : null;

        bool Locate(string? quote)
        {
            if (quote is not { Length: >= 2 and <= 200 }) return false;
            var pos = text.IndexOf(quote, StringComparison.Ordinal);
            if (pos < offset || pos != text.LastIndexOf(quote, StringComparison.Ordinal)) return false;
            offset = pos + quote.Length;
            quotes.Add(quote);
            return true;
        }

        int? Count(string key)
        {
            var quote = Field(balance, key);
            if (!Locate(quote)) return null;
            var numbers = Numbers().Matches(quote!.Replace("一共", "共", StringComparison.Ordinal));
            return numbers.Count == 1 ? Value(numbers[0].Value) : null;
        }

        if (Count("start") is not int start) return invalid;
        long remaining = start;
        int deaths = 0, exits = 0, entries = 0;
        foreach (var change in events.EnumerateArray())
        {
            if (!Locate(Field(change, "quote"))) return invalid;
            switch (Field(change, "kind"))
            {
                case "death": deaths++; remaining--; break;
                case "exit": exits++; if (local) remaining--; break;
                case "enter": entries++; if (local) remaining++; break;
                default: return invalid;
            }
            if (remaining < 0) return invalid;
        }
        if (Count("end") is not int end) return invalid;
        var group = local ? "场内存活" : "全组存活";
        calculation = $"起始 {start} 人，死亡 {deaths}，离场 {exits}，进入 {entries}，{group} {remaining} 人。";
        if (remaining == end) return null;
        return $"{calculation}按所引事件推算，{group}应为 {remaining} 人，结尾写为 {end} 人。请核对成员、出入和统计时点。";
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
