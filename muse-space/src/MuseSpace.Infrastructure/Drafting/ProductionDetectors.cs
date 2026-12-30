using MuseSpace.Domain.Entities;

namespace MuseSpace.Infrastructure.Drafting;

/// <summary>正式生产前迭代的确定性检测器集合（规则硬违规/跨章复用/人物状态矛盾/伏笔生命周期）。
/// 全部纯函数、无模型调用，可独立验收。</summary>
public static class RuleViolationDetector
{
    public sealed record Violation(string RuleTitle, string Phrase, string Sentence);

    /// <summary>锁定规则的 ForbiddenPhrases 命中正文即违规，返回规则名+命中句（原文证据）。</summary>
    public static IReadOnlyList<Violation> Detect(IEnumerable<WorldRule> rules, string draftText)
    {
        var result = new List<Violation>();
        if (string.IsNullOrWhiteSpace(draftText)) return result;
        var sentences = SplitSentences(draftText);
        foreach (var rule in rules.Where(r => r.IsLocked && !string.IsNullOrWhiteSpace(r.ForbiddenPhrases)))
        {
            foreach (var phrase in rule.ForbiddenPhrases!.Split([',', '，', ';', '；'],
                         StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var hit = sentences.FirstOrDefault(s => s.Contains(phrase, StringComparison.Ordinal));
                if (hit is not null) result.Add(new Violation(rule.Title, phrase, hit.Trim()));
            }
        }
        return result;
    }

    internal static string[] SplitSentences(string text) =>
        text.Split(['。', '！', '？', '\n'], StringSplitOptions.RemoveEmptyEntries);
}

public static class RepetitionDetector
{
    public sealed record Repetition(string Phrase, int Count, IReadOnlyList<int> Chapters);

    private static readonly HashSet<char> Punctuation = new("，。！？、；：「」『』“”‘’（）《》…—·,.!?;:\"'()[] \t\r\n");

    // 3 字片段的功能词过滤：含功能词的短语多为语法搭配而非标志物/动作，不报（降误报）。
    private static readonly HashSet<char> FunctionChars = new("的了是在有和就都而及与着或没我你他她它这那之也把被让给对从到为以于个里上中下前后时不么");

    /// <summary>跨章 n-gram(3-8) 复用统计。4-8 字阈值 max(4,章数×0.5)；3 字标志物/动作短语
    /// 阈值更高 max(10,章数×0.75) 且含功能词不报。均须跨≥3 章。
    /// 白名单（人名/地名）及其参与/被包含的片段不报；子串去重只保留最长片段。建议级，不阻断。</summary>
    public static IReadOnlyList<Repetition> Detect(IReadOnlyList<(int Chapter, string Text)> chapters,
        IEnumerable<string>? whitelist = null)
    {
        var white = (whitelist ?? []).Where(w => w.Length >= 2).ToList();
        var counts = new Dictionary<string, (int Count, HashSet<int> Chapters)>();
        foreach (var (chapter, text) in chapters)
        {
            foreach (var sentence in RuleViolationDetector.SplitSentences(text))
            {
                var clean = new string(sentence.Where(c => !Punctuation.Contains(c)).ToArray());
                for (var n = 3; n <= 8; n++)
                for (var i = 0; i + n <= clean.Length; i++)
                {
                    var gram = clean.Substring(i, n);
                    if (n == 3 && gram.Any(FunctionChars.Contains)) continue;
                    if (white.Any(w => gram.Contains(w, StringComparison.Ordinal)
                        || w.Contains(gram, StringComparison.Ordinal))) continue;
                    if (!counts.TryGetValue(gram, out var entry)) entry = (0, []);
                    entry.Count++; entry.Chapters.Add(chapter);
                    counts[gram] = entry;
                }
            }
        }
        var threshold = Math.Max(4, (int)Math.Ceiling(chapters.Count * 0.5));
        var shortThreshold = Math.Max(10, (int)Math.Ceiling(chapters.Count * 0.75));
        var hits = counts.Where(kv => kv.Value.Chapters.Count >= 3 &&
                kv.Value.Count >= (kv.Key.Length == 3 ? shortThreshold : threshold))
            .Select(kv => new Repetition(kv.Key, kv.Value.Count, kv.Value.Chapters.Order().ToList()))
            .OrderByDescending(r => r.Phrase.Length).ThenByDescending(r => r.Count).ToList();
        // 子串去重：短片段被已保留的长片段包含且次数相同则丢弃
        var kept = new List<Repetition>();
        foreach (var hit in hits)
        {
            if (kept.Any(k => k.Phrase.Contains(hit.Phrase, StringComparison.Ordinal) && k.Count == hit.Count))
                continue;
            kept.Add(hit);
        }
        return kept.OrderByDescending(r => r.Count).Take(30).ToList();
    }
}

public static class CharacterStateDetector
{
    public sealed record Conflict(string CharacterName, string Detail, string Sentence);

    private static readonly string[] WarmthPhrases = ["哈出的气凝成白雾", "呼出的气凝成白雾", "气息凝成白雾", "手心暖和", "体温恢复正常"];
    private static readonly string[] VigorPhrases = ["健步如飞", "一跃而起", "生龙活虎", "行动自如"];

    /// <summary>状态矛盾：体温已低/无白雾设定却写回暖；重伤却行动自如。按句内人名归属。</summary>
    public static IReadOnlyList<Conflict> Detect(IEnumerable<Character> characters, string draftText)
    {
        var result = new List<Conflict>();
        if (string.IsNullOrWhiteSpace(draftText)) return result;
        var sentences = RuleViolationDetector.SplitSentences(draftText);
        foreach (var c in characters.Where(c => !string.IsNullOrWhiteSpace(c.Name)))
        {
            var lowTemp = c.BodyTemperature is { } t &&
                (t.Contains("低") || t.Contains("凉") || t.Contains("无白雾") || t.Contains("下降"));
            var grave = c.InjuryState is { } inj && (inj.Contains("重伤") || inj.Contains("卧床") || inj.Contains("昏迷"));
            foreach (var s in sentences.Where(s => s.Contains(c.Name, StringComparison.Ordinal)))
            {
                if (lowTemp && WarmthPhrases.Any(p => s.Contains(p, StringComparison.Ordinal)
                        && !s.Contains("没有", StringComparison.Ordinal)
                        && !s.Contains("并未", StringComparison.Ordinal)))
                    result.Add(new Conflict(c.Name, $"体温状态「{c.BodyTemperature}」与回暖描写矛盾", s.Trim()));
                if (grave && VigorPhrases.Any(p => s.Contains(p, StringComparison.Ordinal)
                        && !s.Contains("无法", StringComparison.Ordinal)
                        && !s.Contains("不能", StringComparison.Ordinal)))
                    result.Add(new Conflict(c.Name, $"伤势状态「{c.InjuryState}」与行动自如描写矛盾", s.Trim()));
            }
        }
        return result;
    }

    /// <summary>本章出场人物状态快照行（注入写手）。</summary>
    public static string? SnapshotLine(Character c)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(c.Relationships)) parts.Add($"关系:{c.Relationships}");
        if (!string.IsNullOrWhiteSpace(c.InjuryState)) parts.Add($"伤势:{c.InjuryState}");
        if (!string.IsNullOrWhiteSpace(c.BodyTemperature)) parts.Add($"体温:{c.BodyTemperature}");
        if (!string.IsNullOrWhiteSpace(c.Stance)) parts.Add($"立场:{c.Stance}");
        if (!string.IsNullOrWhiteSpace(c.ArcStage)) parts.Add($"弧光:{c.ArcStage}");
        if (!string.IsNullOrWhiteSpace(c.ValuesAnchor)) parts.Add($"价值观:{c.ValuesAnchor}");
        if (!string.IsNullOrWhiteSpace(c.SignatureActions)) parts.Add($"标志动作:{c.SignatureActions}（每人至多两次高光，勿反复使用）");
        return parts.Count == 0 ? null : $"【{c.Name}状态】" + string.Join("；", parts);
    }
}

public static class ForeshadowingLifecycle
{
    public enum DueState { NotDue, DueThisChapter, Overdue, Resolved }

    public static DueState StateOf(PlotThread thread, int currentChapter)
    {
        if (thread.Status == Domain.Enums.ForeshadowingStatus.PaidOff ||
            thread.Status == Domain.Enums.ForeshadowingStatus.Abandoned)
            return DueState.Resolved;
        if (thread.ExpectedResolveByChapterNumber is not { } due) return DueState.NotDue;
        if (currentChapter > due) return DueState.Overdue;
        if (currentChapter == due) return DueState.DueThisChapter;
        return DueState.NotDue;
    }

    public static string? Annotation(PlotThread thread, int currentChapter) => StateOf(thread, currentChapter) switch
    {
        DueState.DueThisChapter => $"【本章应回收】{thread.Title}（预计第{thread.ExpectedResolveByChapterNumber}章回收）",
        DueState.Overdue => $"【伏笔逾期】{thread.Title}（预计第{thread.ExpectedResolveByChapterNumber}章回收，已逾期至第{currentChapter}章）",
        _ => null
    };
}


/// <summary>P0-1 标志动作/标志物频次：作者在人物卡登记 SignatureActions，
/// 全案出现超过两次高光预算即建议级提示替换；同句含人名计为该人物归属。</summary>
public static class SignatureActionDetector
{
    public sealed record Overuse(string CharacterName, string Phrase, int Count, int AttributedCount,
        IReadOnlyList<int> Chapters);

    public const int HighlightBudget = 2;

    public static IReadOnlyList<Overuse> Detect(IEnumerable<Character> characters,
        IReadOnlyList<(int Chapter, string Text)> chapters)
    {
        var result = new List<Overuse>();
        foreach (var c in characters.Where(c => !string.IsNullOrWhiteSpace(c.SignatureActions)))
        {
            foreach (var phrase in c.SignatureActions!.Split([',', '，', ';', '；'],
                         StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var count = 0; var attributed = 0; var hitChapters = new SortedSet<int>();
                foreach (var (chapter, text) in chapters)
                {
                    foreach (var sentence in RuleViolationDetector.SplitSentences(text))
                    {
                        var occurrences = CountOccurrences(sentence, phrase);
                        if (occurrences == 0) continue;
                        count += occurrences; hitChapters.Add(chapter);
                        if (!string.IsNullOrWhiteSpace(c.Name) &&
                            sentence.Contains(c.Name, StringComparison.Ordinal))
                            attributed += occurrences;
                    }
                }
                if (count > HighlightBudget)
                    result.Add(new Overuse(c.Name, phrase, count, attributed, hitChapters.ToList()));
            }
        }
        return result.OrderByDescending(o => o.Count).ToList();
    }

    internal static int CountOccurrences(string text, string phrase)
    {
        var count = 0; var index = 0;
        while ((index = text.IndexOf(phrase, index, StringComparison.Ordinal)) >= 0)
        { count++; index += phrase.Length; }
        return count;
    }
}

/// <summary>P0-2 牺牲/高潮节奏预警：章纲事件标签同类间隔&lt;3 章、6 章内死亡≥3、
/// 死亡机制同构（机制文本共享关键词）均建议级预警，不阻断。
/// 标签缺失时从章纲文本（目标/冲突/要点）关键词推断，作者标注优先。</summary>
public static class RhythmDetector
{
    public sealed record PlanChapter(int Number, string? Tags, string? Mechanism, string? PlanText);
    public sealed record Warning(string Kind, string Detail, IReadOnlyList<int> Chapters);

    private static readonly (string Tag, string[] Keywords)[] TagKeywords =
    [
        ("死亡", ["死亡", "身亡", "牺牲", "死去", "被杀", "溺亡", "丧生"]),
        ("高潮", ["高潮", "决战", "爆发", "拆信", "揭晓", "真相大白"]),
        ("清算", ["清算", "对账", "认账", "退赔", "当众揭穿"]),
    ];

    private static readonly string[] MechanismKeywords =
        ["梁", "火", "水", "雾", "绳", "刀", "坠", "压", "烧", "淹", "毒", "车", "桥", "门", "石板", "门板"];

    public static IReadOnlyList<string> TagsOf(PlanChapter chapter)
    {
        var tags = (chapter.Tags ?? "").Split([',', '，', ';', '；', ' '],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        if (tags.Count == 0 && !string.IsNullOrWhiteSpace(chapter.PlanText))
            foreach (var (tag, keywords) in TagKeywords)
                if (keywords.Any(k => chapter.PlanText.Contains(k, StringComparison.Ordinal)))
                    tags.Add(tag);
        return tags;
    }

    public static IReadOnlyList<Warning> Detect(IReadOnlyList<PlanChapter> plan)
    {
        var warnings = new List<Warning>();
        var ordered = plan.OrderBy(c => c.Number).ToList();
        var tagged = ordered.Select(c => (Chapter: c, Tags: TagsOf(c))).ToList();

        foreach (var tag in new[] { "死亡", "高潮", "清算" })
        {
            var numbers = tagged.Where(t => t.Tags.Contains(tag)).Select(t => t.Chapter.Number).ToList();
            for (var i = 1; i < numbers.Count; i++)
                if (numbers[i] - numbers[i - 1] < 3)
                    warnings.Add(new Warning("节奏过密",
                        $"「{tag}」事件第{numbers[i - 1]}章与第{numbers[i]}章间隔不足3章，读者情感未回落",
                        [numbers[i - 1], numbers[i]]));
        }

        var deaths = tagged.Where(t => t.Tags.Contains("死亡")).Select(t => t.Chapter.Number).ToList();
        for (var i = 0; i + 2 < deaths.Count; i++)
            if (deaths[i + 2] - deaths[i] <= 5)
                warnings.Add(new Warning("死亡过密",
                    $"6章内三次死亡（第{deaths[i]}、{deaths[i + 1]}、{deaths[i + 2]}章），牺牲重量互相稀释",
                    [deaths[i], deaths[i + 1], deaths[i + 2]]));

        var deathChapters = tagged.Where(t => t.Tags.Contains("死亡")).Select(t => t.Chapter).ToList();
        for (var i = 0; i < deathChapters.Count; i++)
        for (var j = i + 1; j < deathChapters.Count; j++)
        {
            var a = deathChapters[i]; var b = deathChapters[j];
            var textA = a.Mechanism ?? a.PlanText ?? ""; var textB = b.Mechanism ?? b.PlanText ?? "";
            var shared = MechanismKeywords.Where(k =>
                textA.Contains(k, StringComparison.Ordinal) && textB.Contains(k, StringComparison.Ordinal)).ToList();
            if (shared.Count > 0)
                warnings.Add(new Warning("机制同构",
                    $"第{a.Number}章与第{b.Number}章死亡机制共享「{string.Join("、", shared)}」，同构牺牲易显套路，建议拉开空间/主题",
                    [a.Number, b.Number]));
        }
        return warnings;
    }
}

/// <summary>P0-3 反派持续性检查：对手人物价值观锚点未立、或连续多章无有效行动
/// （以最后出场章计）时建议级提示，不阻断。</summary>
public static class AntagonistDetector
{
    public sealed record Warning(string CharacterName, string Detail);

    public const int AbsenceThreshold = 4;

    public static bool IsAntagonist(Character c) =>
        (c.Role?.Contains("反派", StringComparison.Ordinal) ?? false) ||
        (c.Role?.Contains("对手", StringComparison.Ordinal) ?? false) ||
        (c.Stance?.Contains("对立", StringComparison.Ordinal) ?? false) ||
        (c.Stance?.Contains("敌对", StringComparison.Ordinal) ?? false);

    public static IReadOnlyList<Warning> Detect(IEnumerable<Character> characters, int currentChapter)
    {
        var warnings = new List<Warning>();
        foreach (var c in characters.Where(IsAntagonist))
        {
            if (string.IsNullOrWhiteSpace(c.ValuesAnchor))
                warnings.Add(new Warning(c.Name,
                    $"对手「{c.Name}」价值观锚点未立（第{currentChapter}章前仍为空），后段易弱化为功能反派，请在人物卡补价值观并在本章给其一次价值观驱动的行动"));
            if (c.LastAppearanceChapter is { } last && currentChapter - last >= AbsenceThreshold)
                warnings.Add(new Warning(c.Name,
                    $"对手「{c.Name}」已连续{currentChapter - last}章未出场（最后出场第{last}章），戏份密度不足，压迫感会断档"));
        }
        return warnings;
    }
}
