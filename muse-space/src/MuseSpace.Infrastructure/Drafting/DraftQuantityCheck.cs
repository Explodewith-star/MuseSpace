using System.Text.Json;
using System.Text.RegularExpressions;

namespace MuseSpace.Infrastructure.Drafting;

/// <summary>Check only explicit disjoint, additive enumerations. Never infer a population from a scene.</summary>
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
