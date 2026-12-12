using System.Text.RegularExpressions;

namespace MuseSpace.Infrastructure.Drafting;

/// <summary>Flag conflicting evidence for a retry. Never infer a missing action or authorize a rewrite.</summary>
internal static partial class DraftActionCheck
{
    [GeneratedRegex(@"^(?<who>[\p{IsCJKUnifiedIdeographs}]{1,6}?)(?<verb>合上|关上|打开|推开|拉开|接住|抓住|拿到|取出|放下|拾起|举起|交给|递给|带走|[走跑冲跨迈逃驶搬飞爬跳][进出入上下])(?<target>[\p{IsCJKUnifiedIdeographs}]{1,10})[。！]?$")]
    private static partial Regex SimpleAction();

    [GeneratedRegex(@"(?:没|没有|未|未能|不|尚未|没能|无法|不曾|差点|险些|试图|正要|打算|准备|不敢|不肯|别)$")]
    private static partial Regex NotCompleted();

    [GeneratedRegex(@"^(?:[两二三四五六七八九十\d]+[位个名]?[\p{IsCJKUnifiedIdeographs}]{1,6}?|所有人|全员|众人|大家)(?:全部|全都|都|一同|一起|同时|悉数)?(?<move>离开|离去|退出|撤离|离场|离队|走出|出门|返回|进入|进门)[。！]?$")]
    private static partial Regex WholeGroup();

    [GeneratedRegex(@"(?:只有|仅有|仅|只|唯有)(?:其中)?(?:一[人位名个]|部分|少数|[1-9][人位名个])")]
    private static partial Regex PartialGroup();

    [GeneratedRegex(@"(?:回到|返回|折返|回屋|回来|回去|重返|回了|再度进入|重新进入|又进)")]
    private static partial Regex Return();

    [GeneratedRegex(@"(?:修理|维修|修补|修缮|修复|修[车船桥门窗]|擦拭|清洗|检查|收起|放下)")]
    private static partial Regex Maintenance();

    // Recover a clipped subject or negation only at a unique quote location.
    private static string WithLead(string draft, string quote)
    {
        var start = draft.IndexOf(quote, StringComparison.Ordinal);
        if (start <= 0 || start != draft.LastIndexOf(quote, StringComparison.Ordinal)) return quote;
        var left = start;
        while (left > 0 && start - left < 16 && char.IsLetterOrDigit(draft[left - 1])) left--;
        return draft[left..(start + quote.Length)];
    }

    internal static string? Check(string point, string draft, IReadOnlyList<string> quotes, string? actor)
    {
        point = point.Trim();
        if (AuthorRequirement.SequencePrefix(point) is { } prefix)
        {
            var first = WithLead(draft, quotes[0]).TrimEnd('。', '，');
            if (actor is { Length: > 1 } && !first.Contains(actor, StringComparison.Ordinal)
                && quotes.Skip(1).Any(q => q.Contains(actor, StringComparison.Ordinal)))
                return "计划中的执行者仅在后续引文出现，请核实起始动作由谁完成。";
            var action = prefix[(actor?.Length ?? 0)..];
            if (Maintenance().IsMatch(first) && !Maintenance().IsMatch(prefix)
                && !first.Contains(action[..Math.Min(2, action.Length)], StringComparison.Ordinal)
                && !first.Contains('，') && !first.Contains('。'))
                return "首段引文涉及维护或收拾，请另引实际执行计划手段的原文。";
            var tail = point[prefix.Length..];
            if (Return().Match(tail) is { Success: true, Index: <= 4 })
            {
                var rest = string.Join("，", quotes.Skip(1).Select(q => WithLead(draft, q)));
                var back = Return().Match(rest);
                if (!back.Success || NotCompleted().IsMatch(rest[..back.Index]))
                    return "后续引文未能确认返场，请按顺序引用实际返回的动作。";
            }
            return null;
        }

        var group = WholeGroup().Match(point);
        if (group.Success && !PartialGroup().IsMatch(point) && quotes.SelectMany(q => WithLead(draft, q).Split('，', '。', '；', '！', '\n')).Any(q =>
            q.Contains(group.Groups["move"].Value, StringComparison.Ordinal) && PartialGroup().IsMatch(q)))
            return "计划要求全组行动，引文有部分成员行动的限定，请核对范围。";

        var plan = SimpleAction().Match(point);
        if (!plan.Success) return null;
        var who = plan.Groups["who"].Value;
        var verb = plan.Groups["verb"].Value;
        var target = plan.Groups["target"].Value;
        if (NotCompleted().IsMatch(who)) return null;
        var opposite = verb[1] switch
        {
            '进' or '入' => "出", '出' => "进入", '上' => "下", '下' => "上", _ => ""
        };
        foreach (var quote in quotes)
        {
            if (quote.Contains(verb, StringComparison.Ordinal) && !quote.Contains(who, StringComparison.Ordinal)
                && draft.IndexOf(quote, StringComparison.Ordinal) != draft.LastIndexOf(quote, StringComparison.Ordinal))
                return "动作引文重复且未指明执行者，请补充可唯一定位的原文。";
            var clause = WithLead(draft, quote).TrimEnd('。', '！', '，');
            var at = clause.IndexOf(verb, StringComparison.Ordinal);
            if (at >= 0 && clause[at..].Contains(target, StringComparison.Ordinal))
            {
                var lead = clause[..at];
                if (NotCompleted().IsMatch(lead))
                    return "动作前有否定、意向或未遂表述，请引用已实际完成的动作。";
                if (lead.Length is >= 2 and <= 6 && who.Length >= 2 && !lead.Contains(who, StringComparison.Ordinal)
                    && !who.Contains(lead, StringComparison.Ordinal) && SimpleAction().IsMatch(clause))
                    return "同一动作的主语与计划不同，请核对执行者。";
            }
            if (at < 0 && opposite.Length > 0 && clause.Contains(who, StringComparison.Ordinal)
                && opposite.Any(c => clause.Contains($"{verb[0]}{c}{target}", StringComparison.Ordinal)
                    || clause.Contains($"{verb[0]}{c}了{target}", StringComparison.Ordinal)))
                return "引文对同一目标的动作方向相反，请核对方向与时点。";
        }
        return null;
    }
}
