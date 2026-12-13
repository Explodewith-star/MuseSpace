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

    [GeneratedRegex(@"(?:拾|捡|拣)(?:了)?(?:起|回)|(?:重新|再次|再|又)[^。！？\n]{0,12}(?:抛|扔|投出)")]
    private static partial Regex Relaunch();

    [GeneratedRegex(@"(?<!没)(?<!没有)(?<!不)(?<!未)(?<!没能)(?:停住不动|停稳了|静止不动|落地不动)")]
    private static partial Regex AtRest();

    // Recover only an unbroken clause chain with a named speaker. Never search across sentences.
    [GeneratedRegex(@"(?:^|[。！？\n])(?<who>[\p{IsCJKUnifiedIdeographs}]{2,4}?)说了?句?“[^“”\n]{1,20}”，(?:转过身|转身|回头|起身|伸手)，$")]
    private static partial Regex SpeakerAction();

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

    internal static string? Check(string point, string draft, IReadOnlyList<string> quotes, DraftNames names, string? actor)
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

        if (AuthorRequirement.RetryVerb(point) is { } verb)
        {
            if (quotes.Count != 2 || !SemanticJudge.LocateExcerpts(draft, quotes))
                return "请按先后分别引用第一次未遂与第二次成功的动作。";
            // A new launch after retrieval breaks a continuous catch, even when both quotes look valid.
            if (verb == "接住")
            {
                var from = draft.IndexOf(quotes[0], StringComparison.Ordinal);
                var to = draft.IndexOf(quotes[1], from + quotes[0].Length, StringComparison.Ordinal);
                var eventText = draft[from..(to + quotes[1].Length)];
                if (Relaunch().IsMatch(eventText) || AtRest().IsMatch(eventText[..(to - from)]))
                    return "两次尝试之间有停稳、拾取或重新抛出，请核对是否仍在同一运动过程中。";
            }
            var last = WithLead(draft, quotes[^1]);
            var action = last.LastIndexOf(verb, StringComparison.Ordinal);
            if (action >= 0 && NotCompleted().IsMatch(last[..action]))
                return "末段引文仍是未遂动作，请核对第二次是否成功。";
        }

        var group = WholeGroup().Match(point);
        if (group.Success && !PartialGroup().IsMatch(point) && quotes.SelectMany(q => WithLead(draft, q).Split('，', '。', '；', '！', '\n')).Any(q =>
            q.Contains(group.Groups["move"].Value, StringComparison.Ordinal) && PartialGroup().IsMatch(q)))
            return "计划要求全组行动，引文有部分成员行动的限定，请核对范围。";

        var plan = SimpleAction().Match(point);
        return plan.Success ? CheckSimple(plan, draft, quotes, names) : null;
    }

    [GeneratedRegex(@"(?:^|[。！？；，\n])(?<who>[\p{IsCJKUnifiedIdeographs}]{2,4}?)(?:(?:把|将)钥匙插(?:入|进)锁(?:孔|眼)|伸手|伸出手|转身|上前|抬手|弯腰|点头|停下|起身|走近|回头)[，,]$")]
    private static partial Regex PreviousSubject();

    // A bare 把/将 may share the actor of the immediately preceding movement.
    // Require a complete independent clause to exclude directives and embedded names.
    [GeneratedRegex(@"(?:^|[。！？；\n])(?<who>[\p{IsCJKUnifiedIdeographs}]{2,4}?)(?:走到|来到|走近)(?:门口|门边|窗边|门前|窗前)[，,]$")]
    private static partial Regex Approach();

    [GeneratedRegex(@"^(?:这|那|这一切|那一切)(?:都)?(?:只是|不过是)(?:[他她我]的)?(?:想象|幻觉|梦境|错觉|一场梦)(?:[。！\n]|$)")]
    private static partial Regex Imagined();

    [GeneratedRegex(@"^(?:其实|实际上|事实上|不对|不|看错了|更正)[，,：:]?")]
    private static partial Regex Correction();

    private static string? CheckCorrection(string draft, int end, string who, string subject, string verb, string target)
    {
        // Examine just the next sentence, never a later scene or another draft.
        var next = draft.Substring(end, Math.Min(80, draft.Length - end)).TrimStart('。', '！', '，', '\r', '\n', ' ');
        if (Imagined().IsMatch(next))
            return "紧邻引文的叙述将动作描述为想象或幻觉，请核对实际发生的动作。";
        var cue = Correction().Match(next);
        if (!cue.Success) return null;
        var correction = next[cue.Length..].Split(['。', '！', '？', '\r', '\n'], 2)[0];
        var at = correction.IndexOf(verb, StringComparison.Ordinal);
        if (at < 0 || !correction[(at + verb.Length)..].TrimStart('了').StartsWith(target, StringComparison.Ordinal))
            return null;
        var before = correction[..at];
        if ((before.Contains(who, StringComparison.Ordinal)
            || (subject.Length > 0 && before.Contains(subject, StringComparison.Ordinal))) && NotCompleted().IsMatch(before))
            return "下一句更正了引文中的动作，需核对同一人物是否完成。";
        var after = correction[(at + verb.Length)..].TrimStart('了')[target.Length..];
        if (after.StartsWith("的是", StringComparison.Ordinal) && !after[2..].StartsWith(who, StringComparison.Ordinal)
            && (subject.Length == 0 || !after[2..].StartsWith(subject, StringComparison.Ordinal)))
            return "下一句更正了动作的执行者，请引用更正后的原文。";
        return null;
    }

    [GeneratedRegex(@"(?:重新|真的|轻轻|缓缓|悄悄|慢慢|用力|突然|终于|随即|再次|已经|已|又|才|就|便|也|正)$")]
    private static partial Regex Adverb();

    [GeneratedRegex(@"^(?<actor>[\p{IsCJKUnifiedIdeographs}]{2,4}?)(?:替|帮|代替)[\p{IsCJKUnifiedIdeographs}]{2,4}$")]
    private static partial Regex OnBehalfOf();

    [GeneratedRegex(@"(?:打开|推开|拉开|拽开|掀开|开启|关上|合上|推上|拉上|闭上|关好|关闭)")]
    private static partial Regex OpeningOrClosing();

    private static string? CheckSimple(Match plan, string draft, IReadOnlyList<string> quotes, DraftNames names)
    {
        var who = plan.Groups["who"].Value;
        var requiredVerb = plan.Groups["verb"].Value;
        var target = plan.Groups["target"].Value;
        if (target.Length > 1 && target[0] == '了') target = target[1..];
        if (NotCompleted().IsMatch(who)) return null;
        var opening = requiredVerb == "打开" && target[^1] is '门' or '窗' or '盖' or '箱' or '盒';
        var bound = false;
        var opposite = requiredVerb[1] switch
        {
            '进' or '入' => "出", '出' => "进入", '上' => "下", '下' => "上", _ => ""
        };
        foreach (var quote in quotes)
        {
            var start = draft.IndexOf(quote, StringComparison.Ordinal);
            var unique = start >= 0 && start == draft.LastIndexOf(quote, StringComparison.Ordinal);
            var verb = requiredVerb;
            var span = WithLead(draft, quote);
            if (opening)
            {
                // Bind the equivalent verb to the same object before checking actor and polarity.
                var action = OpeningOrClosing().Matches(span).LastOrDefault(m =>
                {
                    var tail = span.AsSpan(m.Index + m.Length);
                    var end = tail.IndexOfAny("，,。！；\n");
                    return (end < 0 ? tail : tail[..end]).Contains(target, StringComparison.Ordinal);
                });
                if (action?.Value is "关上" or "合上" or "推上" or "拉上" or "闭上" or "关好" or "关闭")
                    return "引文是关闭动作，请引用实际打开目标的原文。";
                if (action is null && span.Contains(target, StringComparison.Ordinal)
                    && (span.Contains('推') || span.Contains('拉')) && !span.Contains('开'))
                    return "只有施力方向，未确认实际打开及执行者，请补充引文。";
                if (action is not null) verb = action.Value;
            }
            if (!unique && quote.Contains(verb, StringComparison.Ordinal) && !quote.Contains(who, StringComparison.Ordinal))
                return "动作引文重复且未指明执行者，请补充可唯一定位的原文。";
            var spanStart = start + quote.Length - span.Length;
            // A verb alone can hide a negation just before it. Restore nearby
            // context for conflict detection only, never as a model quotation.
            if (unique && quote.EndsWith(verb, StringComparison.Ordinal))
            {
                var right = start + quote.Length;
                var limit = Math.Min(draft.Length, right + 16);
                while (right < limit && char.IsLetterOrDigit(draft[right])) right++;
                span = draft[spanStart..right];
            }
            // A second attempt can succeed after an earlier failure. Bind the
            // subject and the negation to the clause containing the action.
            var clauses = span.Split('，', ',', '。', '！', '；', '\n');
            var clause = clauses.LastOrDefault(c =>
            {
                var index = c.IndexOf(verb, StringComparison.Ordinal);
                return index >= 0 && c[(index + verb.Length)..].Contains(target, StringComparison.Ordinal);
            });
            if (opening && clause is null)
            {
                // For object-first phrases, require an explicit 把/将/被 subject in the same clause.
                // An inanimate subject and another person's latch action don't prove who moved the door.
                foreach (var part in clauses.Where(c => c.Contains(target, StringComparison.Ordinal)))
                {
                    var index = part.IndexOf(target, StringComparison.Ordinal);
                    var rest = part[(index + target.Length)..];
                    var move = OpeningOrClosing().Match(rest);
                    if (!move.Success) continue;
                    var leadIn = part[..index];
                    var middle = rest[..move.Index];
                    var performer = leadIn.EndsWith('把') || leadIn.EndsWith('将') ? leadIn[..^1]
                        : middle.StartsWith('被') ? middle[1..] : "";
                    var offset = spanStart + span.LastIndexOf(part, StringComparison.Ordinal);
                    if (unique && (leadIn is "把" or "将") && middle.Length == 0 && offset > 0)
                    {
                        var from = Math.Max(0, offset - 32);
                        var approach = Approach().Match(draft[from..offset]);
                        if (approach.Success) performer = approach.Groups["who"].Value;
                    }
                    if (move.Value is not ("打开" or "推开" or "拉开" or "拽开" or "掀开" or "开启")
                        || NotCompleted().IsMatch(middle) || names.Resolve(Adverb().Replace(performer, ""), offset) != names.Resolve(who, offset))
                        return "物件在动作之前，未确认指定执行者实际打开，请补充主体和动作依据。";
                    if (CheckCorrection(draft, offset + part.Length, who, performer, move.Value, target) is { } correction)
                        return correction;
                    bound = true;
                }
            }
            if (clause is null)
            {
                if (opposite.Length > 0 && span.Contains(who, StringComparison.Ordinal)
                    && opposite.Any(c => span.Contains($"{verb[0]}{c}{target}", StringComparison.Ordinal)
                        || span.Contains($"{verb[0]}{c}了{target}", StringComparison.Ordinal)))
                    return "引文对同一目标的动作方向相反，请核对方向与时点。";
                continue;
            }

            bound = true;
            var at = spanStart + span.LastIndexOf(clause, StringComparison.Ordinal);
            var lead = clause[..clause.IndexOf(verb, StringComparison.Ordinal)];
            var subject = Adverb().Replace(lead, "");
            if (clause.StartsWith(verb + target + "的是", StringComparison.Ordinal))
            {
                subject = clause[(verb.Length + target.Length + 2)..];
                if (names.Resolve(subject, at) != names.Resolve(who, at))
                    return "引文为该动作指定了另一执行者，请核对主体。";
            }
            if (NotCompleted().IsMatch(lead) || NotCompleted().IsMatch(subject))
                return "动作前有否定、意向或未遂表述，请引用已实际完成的动作。";
            if (unique && subject.Length == 0)
            {
                var before = draft[..at];
                var previous = PreviousSubject().Match(before, Math.Max(0, at - 24));
                if (previous.Success) subject = previous.Groups["who"].Value;
                else if (opening && SpeakerAction().Match(draft[Math.Max(0, at - 48)..at]) is { Success: true } speaker)
                    subject = speaker.Groups["who"].Value;
            }
            if (OnBehalfOf().Match(subject) is { Success: true } delegation)
                subject = delegation.Groups["actor"].Value;
            var same = names.Resolve(who, at) == names.Resolve(subject, at);
            // A suffix match alone would accept "小唐让小姚" as proof that 小姚 acted.
            if (opening && !same && subject.Length > 2 && subject[..2] is "后来" or "随后" or "接着" or "这时")
                same = names.Resolve(who, at) == names.Resolve(subject[2..], at);
            if (opening && !same)
                return "开启动作缺少指定主体的明确依据，请补引姓名或已确认的别名。";
            if (!same && (subject.StartsWith(who + "的", StringComparison.Ordinal)
                || (subject.Length is >= 2 and <= 6 && who.Length >= 2 && !subject.Contains(who, StringComparison.Ordinal)
                    && !who.Contains(subject, StringComparison.Ordinal) && SimpleAction().IsMatch(subject + verb + target))))
                return "同一动作的主语与计划不同，请核对执行者和别名依据。";
            if (unique && CheckCorrection(draft, at + clause.Length, who, subject, verb, target) is { } reason)
                return reason;
        }
        return opening && !bound ? "未在同一动作找到指定物件的完整特征，请复核材质和动作对象。" : null;
    }
}
