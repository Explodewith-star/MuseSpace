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

/// <summary>2026-12-30 优化①规则预埋校验：规则显形（正文首次把规则说破）之前，
/// 须先有物象埋点——规则锚点物象先以具体描写出现、且当时不解释。
/// 锚点来源（可靠优先）：规则描述/边界中作者登记的「物象：X、Y」＞引号内术语＞标题分段。
/// 显形句 = 含锚点且含解释标记（规则是/所谓/这意味着/必须/不能/一旦…）的句子，或标题原文出现。
/// 埋点句 = 显形之前含锚点但不含解释标记的句子。全部建议级，不阻断。</summary>
public static class RulePreembeddingDetector
{
    public sealed record RuleInput(string Title, string? Description, string? Boundary);
    public sealed record Evaluation(string RuleTitle, IReadOnlyList<string> Anchors, int RevealChapter,
        string RevealSentence, bool Planted, int? PlantedChapter, string? PlantedSentence, string Detail);

    private static readonly string[] ExpositionMarkers =
        ["规则是", "所谓", "这意味着", "也就是说", "换句话说", "原来", "记住", "必须", "不能", "不许",
         "只有", "一旦", "否则", "才会", "就会", "只能", "代价是", "条件是", "说白了", "其实是"];
    private static readonly HashSet<string> GenericAnchors = new(
        ["规则", "世界", "设定", "代价", "条件", "限制", "边界", "例外", "机制", "系统", "能力", "力量"]);

    public static IReadOnlyList<string> AnchorsOf(RuleInput rule)
    {
        var anchors = new List<string>();
        void Add(string raw)
        {
            var term = raw.Trim().Trim('「', '」', '『', '』', '《', '》', '“', '”', '"', '\'', ' ');
            if (term.Length is >= 2 and <= 8 && !GenericAnchors.Contains(term) && !anchors.Contains(term))
                anchors.Add(term);
        }
        // 作者显式登记：物象：引魂烛、交接本 / 锚点:木牌
        foreach (var text in new[] { rule.Description, rule.Boundary })
        {
            if (string.IsNullOrWhiteSpace(text)) continue;
            foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(
                         text, @"(?:物象|锚点)\s*[:：]\s*([^\n。；;]+)"))
                foreach (var part in m.Groups[1].Value.Split([',', '，', '、', '/', ' '],
                             StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    Add(part);
            // 引号内术语
            foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(
                         text, @"[「『《“]([^」』》”]{2,8})[」』》”]"))
                Add(m.Groups[1].Value);
        }
        if (anchors.Count == 0)
        {
            // 标题分段 + 子词锚点：如「安全区限时」→安全区/限时，「排期即生死簿」→排期/生死簿，
            // 正文多以子词物象出现而非标题原文；作者登记物象/引号术语时不走此路（更可靠）。
            foreach (var part in rule.Title.Split(
                         ['：', ':', '，', ',', '、', '与', '和', '的', '即', '·', '-', '—', ' ', '（', '）', '(', ')'],
                         StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                Add(part);
                var seg = part.TrimStart('被', '借');
                if (seg.Length >= 4) { Add(seg[..3]); Add(seg[..2]); Add(seg[^2..]); }
                else if (seg.Length == 3) { Add(seg[..2]); Add(seg[^2..]); }
            }
        }
        return anchors.Take(8).ToList();
    }

    private static bool IsExposition(string sentence) =>
        ExpositionMarkers.Any(m => sentence.Contains(m, StringComparison.Ordinal));

    /// <summary>对每条规则在有序语料（前章定稿+本章草稿，或全案定稿）中找首次显形并核埋点。
    /// 未显形的规则不报（尚未说破，无需预埋结论）。</summary>
    public static IReadOnlyList<Evaluation> Evaluate(IEnumerable<RuleInput> rules,
        IReadOnlyList<(int Chapter, string Text)> corpus)
    {
        var ordered = corpus.OrderBy(c => c.Chapter).ToList();
        var sentences = ordered
            .SelectMany(c => RuleViolationDetector.SplitSentences(c.Text)
                .Select(s => (c.Chapter, Sentence: s.Trim())))
            .Where(x => x.Sentence.Length > 0).ToList();
        var result = new List<Evaluation>();
        foreach (var rule in rules)
        {
            var anchors = AnchorsOf(rule);
            if (anchors.Count == 0) continue;
            var revealIndex = sentences.FindIndex(x =>
                (anchors.Any(a => x.Sentence.Contains(a, StringComparison.Ordinal)) && IsExposition(x.Sentence))
                || (rule.Title.Length >= 4 && x.Sentence.Contains(rule.Title, StringComparison.Ordinal)));
            if (revealIndex < 0) continue;
            var reveal = sentences[revealIndex];
            var planted = sentences.Take(revealIndex).FirstOrDefault(x =>
                anchors.Any(a => x.Sentence.Contains(a, StringComparison.Ordinal)) && !IsExposition(x.Sentence));
            var hasPlant = planted.Sentence is not null;
            result.Add(new Evaluation(rule.Title, anchors, reveal.Chapter, Truncate(reveal.Sentence),
                hasPlant, hasPlant ? planted.Chapter : null,
                hasPlant ? Truncate(planted.Sentence!) : null,
                hasPlant
                    ? $"规则「{rule.Title}」第{reveal.Chapter}章显形，物象「{string.Join("、", anchors)}」已于第{planted.Chapter}章埋点"
                    : $"规则「{rule.Title}」在第{reveal.Chapter}章显形，但显形前无物象埋点（锚点：{string.Join("、", anchors)}）；建议在显形前至少一章先让锚点物象以具体描写出现、不解释，显形时读者才有「原来如此」的回扣"));
        }
        return result;
    }

    internal static string Truncate(string s, int max = 90) =>
        s.Length <= max ? s : s[..max] + "…";
}

/// <summary>2026-12-30 优化②解释对白检测：说明书式对白标记。
/// 长对白（≥80字）/规则复述（对白内规则标记密集）/主题句（格言式总结）三类，附密度。
/// 建议级：标记供作者改成动作/物象/冲突承载信息，不阻断。</summary>
public static class ExpositoryDialogueDetector
{
    public sealed record Flag(int Chapter, string Snippet, int Length, IReadOnlyList<string> Reasons);
    public sealed record ChapterReport(int Chapter, int DialogueCount, int DialogueChars,
        int FlaggedCount, int FlaggedChars, double Density, IReadOnlyList<Flag> Flags);

    public const int LongDialogueChars = 80;
    private static readonly string[] RuleMarkers =
        ["规则", "必须", "不能", "不许", "只有", "一旦", "否则", "这意味着", "也就是说", "所谓",
         "记住", "条件", "代价", "因为", "所以", "换句话说", "说白了"];
    private static readonly string[] ThemeMarkers =
        ["说到底", "归根结底", "这世上", "人这一辈子", "从来都是", "终究", "不过是",
         "活着的人", "死去的人", "放不下", "走不了", "人啊", "其实都"];

    public static IReadOnlyList<string> DialoguesOf(string text)
    {
        var result = new List<string>();
        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(
                     text, "“([^”]{2,})”|「([^」]{2,})」"))
        {
            var body = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
            result.Add(body.Trim());
        }
        return result;
    }

    public static ChapterReport AnalyzeChapter(int chapter, string text)
    {
        var dialogues = DialoguesOf(text ?? "");
        var flags = new List<Flag>();
        foreach (var d in dialogues)
        {
            var reasons = new List<string>();
            if (d.Length >= LongDialogueChars) reasons.Add($"长对白{d.Length}字");
            var ruleHits = RuleMarkers.Count(m => d.Contains(m, StringComparison.Ordinal));
            if (d.Length >= 40 && ruleHits >= 2) reasons.Add($"规则复述（标记{ruleHits}处）");
            var themeHits = ThemeMarkers.Where(m => d.Contains(m, StringComparison.Ordinal)).ToList();
            if (d.Length >= 25 && themeHits.Count > 0) reasons.Add($"主题句（{string.Join("、", themeHits)}）");
            if (reasons.Count > 0)
                flags.Add(new Flag(chapter, RulePreembeddingDetector.Truncate(d, 110), d.Length, reasons));
        }
        var totalChars = dialogues.Sum(d => d.Length);
        var flaggedChars = flags.Sum(f => f.Length);
        return new ChapterReport(chapter, dialogues.Count, totalChars, flags.Count, flaggedChars,
            totalChars == 0 ? 0 : Math.Round((double)flaggedChars / totalChars, 3), flags);
    }

    /// <summary>章节是否值得提示：标记≥2条，或解释对白占对白字数&gt;35%。</summary>
    public static bool NeedsAttention(ChapterReport report) =>
        report.FlaggedCount >= 2 || report.Density > 0.35;
}

/// <summary>2026-12-30 优化③神秘压迫感检查清单（进评审，建议级）：
/// 鬼神秘留白 / 压迫三源（环境·规则·人心）/ 退路封死 / 倒计时 / 代价可见。
/// 确定性标记词核查并给出证据计数；恐怖场景才启用（有鬼物在场或压迫标记密集），
/// 日常章不噪音。清单同时写入评审提示词供模型复核（不单独降分）。</summary>
public static class MysteryPressureChecklist
{
    public sealed record Item(string Key, string Label, bool Passed, string Evidence, string Advice);
    public sealed record Report(IReadOnlyList<Item> Items, int PassedCount, bool Applicable)
    {
        public int TotalCount => Items.Count;
        public IReadOnlyList<Item> Failed => Items.Where(i => !i.Passed).ToList();
    }

    private static readonly string[] PresenceMarkers =
        ["鬼", "亡魂", "魂", "影子", "脚步声", "哭声", "敲门声", "它站在", "它在", "那东西", "黑影"];
    private static readonly string[] ExplanationMarkers =
        ["原来是", "真相是", "其实它就是", "说白了就是", "谜底是", "解释得通"];
    private static readonly string[] EnvironmentMarkers =
        ["黑暗", "漆黑", "寒意", "冰冷", "雾", "死寂", "安静得", "滴水", "钟声", "霉味", "阴冷", "凉气", "熄灯", "灯灭", "停电", "冷气", "发冷"];
    private static readonly string[] RulePressureMarkers =
        ["不能", "必须", "不许", "一旦", "否则", "只剩", "规矩", "禁忌", "千万别"];
    private static readonly string[] HumanPressureMarkers =
        ["怀疑", "瞒着", "撒谎", "不信", "盯着", "质问", "防备", "试探", "心虚", "不敢说"];
    private static readonly string[] RetreatSealedMarkers =
        ["打不开", "出不去", "退路", "封死", "没信号", "信号全无", "回不去", "走不了", "电梯停",
         "门锁死", "锁死了", "无路可退", "困在"];
    private static readonly string[] CostMarkers =
        ["体温", "流血", "代价", "折寿", "发抖", "脸色发白", "站不稳", "疼得"];

    private static int DistinctHits(string text, string[] markers) =>
        markers.Count(m => text.Contains(m, StringComparison.Ordinal));
    private static string HitsText(string text, string[] markers)
    {
        var hits = markers.Where(m => text.Contains(m, StringComparison.Ordinal)).ToList();
        return hits.Count == 0 ? "无标记" : string.Join("、", hits.Take(5));
    }

    public static Report Evaluate(string text)
    {
        text ??= "";
        var presence = DistinctHits(text, PresenceMarkers);
        var explanation = DistinctHits(text, ExplanationMarkers);
        var environment = DistinctHits(text, EnvironmentMarkers);
        var rulePressure = DistinctHits(text, RulePressureMarkers);
        var humanPressure = DistinctHits(text, HumanPressureMarkers);
        var countdown = System.Text.RegularExpressions.Regex.IsMatch(text,
            @"还剩[^，。]{0,6}(分钟|小时|天)|天亮前|子时|倒计时|来不及|只剩[^，。]{0,6}(分钟|小时|天|时辰)|时辰一到|天一亮|截止|到期|限时|月底前");
        var items = new List<Item>
        {
            new("ghost_mystery", "鬼神秘留白", presence >= 1 && explanation == 0,
                $"鬼物在场标记{presence}类（{HitsText(text, PresenceMarkers)}），解释揭底标记{explanation}类",
                "让鬼物只以物象/声响/后果在场，本章不解释其来历与全貌，留白到后续章"),
            new("pressure_environment", "压迫源·环境", environment >= 2,
                $"环境标记{environment}类（{HitsText(text, EnvironmentMarkers)}）",
                "补至少两类环境压迫（光/温/声/味），且随场景推进加重而非一次铺满"),
            new("pressure_rule", "压迫源·规则", rulePressure >= 1,
                $"规则约束标记{rulePressure}类（{HitsText(text, RulePressureMarkers)}）",
                "给本章一条可感知的约束（不能/必须/一旦…），让人物每个动作都有代价预期"),
            new("pressure_human", "压迫源·人心", humanPressure >= 1,
                $"人心标记{humanPressure}类（{HitsText(text, HumanPressureMarkers)}）",
                "补一处人与人之间的不信任/隐瞒/试探，压迫不只来自鬼"),
            new("retreat_sealed", "退路封死", DistinctHits(text, RetreatSealedMarkers) >= 1,
                $"退路标记（{HitsText(text, RetreatSealedMarkers)}）",
                "明确封死一条退路（门/信号/路/时间），人物只能向前处理"),
            new("countdown", "倒计时", countdown,
                countdown ? "有明确时限标记" : "无时限标记",
                "给一个可计量的时限（天亮前/还剩X分钟/时辰），并在章内至少推进一次"),
            new("cost_visible", "代价可见", DistinctHits(text, CostMarkers) >= 1,
                $"代价标记（{HitsText(text, CostMarkers)}）",
                "让代价落到身体/物件上可见（体温/伤/物件损耗），不只停留在口头警告"),
        };
        var applicable = presence >= 1 || environment + rulePressure >= 3;
        return new Report(items, items.Count(i => i.Passed), applicable);
    }
}

/// <summary>2026-12-30 round3 修复③计数/身份硬校验（确定性，阻断级）：
/// 枚举人数与明示总数不符、已死者被写成生还者。否定/梦境语境不报，防误伤。</summary>
public static class CountIdentityDetector
{
public sealed record Finding(string Kind, string Detail, string Sentence);

private static readonly string[] SurvivorWords =
["生还者", "幸存者", "活了下来", "活下来了", "活着回来", "活着走出", "生还"];
private static readonly string[] GuardWords =
["不是", "并非", "没有", "没能", "未能", "梦里", "梦中", "幻觉", "以为", "好像", "假装", "冒充"];

private static readonly System.Collections.Generic.Dictionary<char, int> CnNum = new()
{
['零'] = 0, ['一'] = 1, ['二'] = 2, ['两'] = 2, ['三'] = 3, ['四'] = 4,
['五'] = 5, ['六'] = 6, ['七'] = 7, ['八'] = 8, ['九'] = 9, ['十'] = 10
};

private static int? ParseCount(string raw)
{
if (int.TryParse(raw, out var n)) return n;
if (raw.Length == 1 && CnNum.TryGetValue(raw[0], out var v)) return v;
if (raw.Length == 2 && raw[0] == '十' && CnNum.TryGetValue(raw[1], out var ones)) return 10 + ones;
if (raw.Length == 2 && raw[1] == '十' && CnNum.TryGetValue(raw[0], out var tens)) return tens * 10;
if (raw.Length == 3 && raw[1] == '十'
&& CnNum.TryGetValue(raw[0], out var t) && CnNum.TryGetValue(raw[2], out var o)) return t * 10 + o;
return null;
}

public static List<Finding> Detect(
IReadOnlyList<(string Name, string? IdentityType, string? LifeStatus)> identityRows,
string draftText)
{
var findings = new List<Finding>();
if (string.IsNullOrWhiteSpace(draftText) || identityRows.Count == 0) return findings;
var names = identityRows.Select(r => r.Name)
.Where(n =>!string.IsNullOrWhiteSpace(n) && n.Length >= 2).Distinct().ToList();
var deadNames = identityRows
.Where(r => string.Equals(r.LifeStatus, "Dead", StringComparison.OrdinalIgnoreCase))
.Select(r => r.Name).Where(n => n.Length >= 2).Distinct().ToList();
var sentences = draftText.Split(['。', '！', '？', '\n'], StringSplitOptions.RemoveEmptyEntries);
foreach (var raw in sentences)
{
var s = raw.Trim();
if (s.Length == 0) continue;
var snippet = s.Length > 100? s[..100]: s;
// 已死者被写成生还者（身份漂移硬伤）
foreach (var dead in deadNames)
{
if (!s.Contains(dead, StringComparison.Ordinal)) continue;
var hit = SurvivorWords.FirstOrDefault(w => s.Contains(w, StringComparison.Ordinal));
if (hit is not null &&!GuardWords.Any(g => s.Contains(g, StringComparison.Ordinal)))
findings.Add(new("dead_as_survivor",
$"身份表标记{dead}已死亡，正文却称其「{hit}」，生死计数漂移", snippet));
}
// 枚举人数与明示总数不符：同句列出≥2名已知人物并明示「共/一共/总共N人」
var present = names.Where(n => s.Contains(n, StringComparison.Ordinal)).ToList();
if (present.Count >= 2)
{
var m = System.Text.RegularExpressions.Regex.Match(s,
@"(?:共|一共|总共|合计)\s*([0-9]+|[零一二两三四五六七八九十]{1,3})\s*(?:个)?人");
if (m.Success && ParseCount(m.Groups[1].Value) is int stated && stated < present.Count)
findings.Add(new("enumeration_count_mismatch",
$"同句枚举{present.Count}人（{string.Join("、", present)}）却明示共{stated}人，计数不符",
snippet));
}
}
return findings.GroupBy(f => (f.Kind, f.Detail)).Select(g => g.First()).ToList();
}
}

/// <summary>2026-12-30 round3 修复④大纲摘要句进正文检测（确定性）：
/// 章计划/概要原句整句抄进正文=硬命中；大纲腔套话多处出现=硬命中，单处仅提示。</summary>
public static class SummaryLeakDetector
{
public sealed record Finding(string Kind, string Detail, string Sentence, bool Hard);

private static readonly string[] OutlinePhrases =
[
"本章讲述", "这一章讲述", "本章主要", "故事讲的是", "他不知道的是", "她不知道的是",
"命运的齿轮", "从此以后", "多年以后", "这意味着", "这标志着", "埋下伏笔",
"更大的阴谋", "更大的危机", "正在悄然逼近", "一场风暴即将", "殊不知",
"谁也没有想到", "接下来发生的事", "将彻底改变"
];

private static string Normalize(string text) =>
System.Text.RegularExpressions.Regex.Replace(text?? "", @"[\s，。！？；：、,.!?;:""“”‘’《》（）()\-—…]", "");

public static List<Finding> Detect(string draftText, IReadOnlyList<string?> planTexts, IReadOnlyList<string>? exemptTexts = null)
{
var findings = new List<Finding>();
if (string.IsNullOrWhiteSpace(draftText)) return findings;
var planNormalized = planTexts.Where(p =>!string.IsNullOrWhiteSpace(p))
.Select(p => Normalize(p!)).Where(p => p.Length >= 12).ToList();
var exemptNormalized = (exemptTexts ?? []).Where(p => !string.IsNullOrWhiteSpace(p)).Select(Normalize).Where(p => p.Length >= 8).ToList();
var sentences = draftText.Split(['。', '！', '？', '\n'], StringSplitOptions.RemoveEmptyEntries);
var phraseHits = new List<Finding>();
foreach (var raw in sentences)
{
var s = raw.Trim();
if (s.Length < 8) continue;
var snippet = s.Length > 100? s[..100]: s;
var normalized = Normalize(s);
// 章计划原句整句进正文（去标点后整句被计划文本包含）
if (normalized.Length >= 12 && !exemptNormalized.Any(p => p.Contains(normalized, StringComparison.Ordinal) || normalized.Contains(p, StringComparison.Ordinal)) && planNormalized.Any(p => p.Contains(normalized, StringComparison.Ordinal)))
findings.Add(new("plan_sentence_copied",
"章计划/概要原句整句抄进正文，属大纲摘要泄漏，须改写为场景动作与对白", snippet, true));
var phrase = OutlinePhrases.FirstOrDefault(p => s.Contains(p, StringComparison.Ordinal));
if (phrase is not null)
phraseHits.Add(new("outline_phrase",
$"大纲腔摘要句式「{phrase}」，剧透/上帝视角，须改写为当下场景呈现", snippet, false));
}
// 大纲腔多处出现升级为硬命中；单处保留提示级
if (phraseHits.Count >= 2)
findings.AddRange(phraseHits.Select(f => f with { Hard = true}));
else
findings.AddRange(phraseHits);
return findings.GroupBy(f => (f.Kind, f.Sentence)).Select(g => g.First()).ToList();
}
}

/// <summary>round3 盲读反馈修复：章首整段复读前章结尾检测（确定性，硬命中）。
/// 新章开头与前章定稿结尾大段重合=注水复读，须改写为新动作承接。</summary>
public static class OpeningRepeatDetector
{
    public sealed record Finding(string Detail, string Sentence);
    public static List<Finding> Detect(string draftText, IReadOnlyList<(int Number, string Text)> priorFinals)
    {
        var findings = new List<Finding>();
        if (string.IsNullOrWhiteSpace(draftText) || priorFinals.Count == 0) return findings;
        var prior = priorFinals.OrderBy(p => p.Number).Last();
        static string Norm(string t) => System.Text.RegularExpressions.Regex.Replace(t ?? "", @"[\s，。！？；：、,.!?;:""“”‘’]", "");
        var priorNorm = Norm(prior.Text);
        var opening = draftText.Length > 600 ? draftText[..600] : draftText;
        foreach (var raw in opening.Split(['。','！','？','\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var s = raw.Trim(); var n = Norm(s);
            if (n.Length >= 20 && priorNorm.Contains(n, StringComparison.Ordinal))
                findings.Add(new($"章首复读第{prior.Number}章结尾原句，须改为新动作承接而非整段重复", s.Length > 100 ? s[..100] : s));
        }
        return findings.GroupBy(f => f.Sentence).Select(g => g.First()).ToList();
    }
}

/// <summary>round3 根因修复：人物专属记忆串户硬检测。
/// 台账中A的专属事实独特片段（≥8字）出现在只提B、不提A的句子里=记忆串户，阻断。</summary>
public static class MemoryMisattributionDetector
{
    public sealed record Finding(string Detail, string Sentence);
    public static List<Finding> Detect(
        IReadOnlyList<(string CharacterName, string Fact)> ledgerFacts,
        IReadOnlyList<string> characterNames, string draftText)
    {
        var findings = new List<Finding>();
        if (string.IsNullOrWhiteSpace(draftText) || ledgerFacts.Count == 0) return findings;
        static string Norm(string t) => System.Text.RegularExpressions.Regex.Replace(t ?? "", @"[\s，。！？；：、,.!?;:""“”‘’]", "");
        var sentences = draftText.Split(['。','！','？','\n'], StringSplitOptions.RemoveEmptyEntries);
        foreach (var raw in sentences)
        {
            var s = raw.Trim(); var ns = Norm(s);
            if (ns.Length < 10) continue;
            var mentioned = characterNames.Where(n => n.Length >= 2 && s.Contains(n, StringComparison.Ordinal)).ToList();
            if (mentioned.Count == 0) continue;
            foreach (var (owner, fact) in ledgerFacts)
            {
                if (owner.Length < 2 || mentioned.Contains(owner)) continue;
                var nf = Norm(fact);
                // 取事实的独特片段：滑动8字窗口命中且该片段不含他人名
                var hit = false;
                for (var i = 0; i + 8 <= nf.Length && !hit; i += 4)
                {
                    var frag = nf.Substring(i, 8);
                    if (characterNames.Any(n => frag.Contains(n, StringComparison.Ordinal))) continue;
                    if (ns.Contains(frag, StringComparison.Ordinal)) hit = true;
                }
                if (hit)
                    findings.Add(new($"记忆串户：{owner}的专属台账事实出现在{string.Join("、", mentioned)}的句子里",
                        s.Length > 100 ? s[..100] : s));
            }
        }
        return findings.GroupBy(f => (f.Detail, f.Sentence)).Select(g => g.First()).ToList();
    }
}

/// <summary>2026-12-31 round4 修复①元话语/剧透旁白硬拦截（确定性，阻断级）。
/// 创作术语（爽点/压迫三源/体温账本/灯亮X/12分数格式/本章/台账等幕后词）进正文即硬命中；
/// 体温数值、灯数等故事内事实不一刀切：仅同一数值在叙述中复述&gt;3次（对白内提及不计）
/// 判注入回声。逐字要求原句先剔除再扫描，作者明确要求不拦截。
/// 校准：旧版《月底》8.5二十章爽点0次、三十四度八单章最高3次；round3新版单章最高7/19次。
/// 对照 Sudowrite Story Bible / Novelcrafter Codex：设定进上下文，不进正文。</summary>
public static class MetaDiscourseDetector
{
    public sealed record Finding(string Kind, string Detail, string Sentence);

    private static readonly string[] CraftTerms =
    [
        "爽点", "压迫三源", "压迫感三源", "体温账本", "解释改动作", "必中要点",
        "目标字数", "字数下限", "知识台账", "提示词", "本章讲述", "这一章",
        "埋下伏笔", "伏笔回收", "让读者", "读者会", "追读", "付费意愿",
        "盲读", "大纲腔", "注入上下文", "信息差规则反转"
    ];

    private static readonly System.Text.RegularExpressions.Regex FractionLedger =
        new(@"灯亮\s*[0-9一二三四五六七八九十]+\s*/\s*[0-9]+|[0-9]+\s*/\s*12\s*盏",
            System.Text.RegularExpressions.RegexOptions.Compiled);
    private static readonly System.Text.RegularExpressions.Regex TemperatureLiteral =
        new(@"[零一二三四五六七八九十]{2,4}度[零一二三四五六七八九]|[0-9]{2}\.[0-9]\s*(?:℃|度)",
            System.Text.RegularExpressions.RegexOptions.Compiled);
    private static readonly System.Text.RegularExpressions.Regex DialogueSpan =
        new(@"[“「『][^”」』]*[”」』]", System.Text.RegularExpressions.RegexOptions.Compiled);

    public static List<Finding> Detect(string draftText, IReadOnlyList<string>? mustIncludePoints = null)
    {
        var findings = new List<Finding>();
        if (string.IsNullOrWhiteSpace(draftText)) return findings;
        var text = draftText;
        // 逐字要求豁免：作者明确要求的原句不拦截
        foreach (var point in mustIncludePoints ?? [])
            if (AuthorRequirement.Parse(point) is { Phrase.Length: > 0 } req)
                text = text.Replace(req.Phrase, "", StringComparison.Ordinal);

        var sentences = text.Split(['。', '！', '？', '\n'], StringSplitOptions.RemoveEmptyEntries);
        foreach (var raw in sentences)
        {
            var s = raw.Trim();
            if (s.Length == 0) continue;
            var snippet = s.Length > 100 ? s[..100] : s;
            // 各类命中相互独立：同句既有创作术语又有账目分数时两条都要报，
            // 互斥 else-if 会吞掉后者，修复指令便漏掉分数格式。
            var term = CraftTerms.FirstOrDefault(t => s.Contains(t, StringComparison.Ordinal));
            if (term is not null)
                findings.Add(new("meta_term",
                    $"创作元话语「{term}」进入正文，须删除并改写为场景动作/对白/物象呈现", snippet));
            if (FractionLedger.IsMatch(s))
                findings.Add(new("meta_ledger_fraction",
                    "灯数账目分数格式（灯亮X/12）进入正文，须改写为具体灯火物象，不报账", snippet));
            if (s.Contains("本章", StringComparison.Ordinal) &&
                term?.Contains("本章", StringComparison.Ordinal) != true)
                findings.Add(new("meta_chapter_ref",
                    "叙述中出现「本章」章节自指，须删除或改写为故事内时间表述", snippet));
        }

        // 故事内事实回声：同一体温数值在叙述中复述>3次（对白内合理提及不计）
        var narration = DialogueSpan.Replace(text, "");
        foreach (var group in TemperatureLiteral.Matches(narration)
                     .Select(m => m.Value.Replace(" ", "")).GroupBy(v => v))
        {
            var count = group.Count();
            if (count > 3)
                findings.Add(new("fact_echo",
                    $"体温数值「{group.Key}」在叙述中复述{count}次（上限3次），属台账注入回声，" +
                    "只保留剧情转折处一次，其余改写为身体感受/动作，不报数", group.Key));
        }
        return findings.GroupBy(f => (f.Kind, f.Detail)).Select(g => g.First()).Take(8).ToList();
    }
}

/// <summary>2026-12-31 round4 修复②章内段落级同义/近重复检测（确定性，阻断级）。
/// 归一化（去标点空白）后字符2-gram Jaccard+包含率双阈值：J≥0.40且包含率≥0.65。
/// 校准依据：旧版《月底》8.5二十章最大J=0.33、命中0对（真阴）；
/// round3新版后段章节大量命中J 0.45–1.0（真阳）。段长&lt;30不查（短对白/口头禅不误伤），
/// 纯对白段（引号占比&gt;70%）不查（复沓对白可为有意修辞）。
/// 命中触发删重修复优先于续写凑字；冗余字数供字数下限协调（有效字数=总长-冗余）。</summary>
public static class IntraChapterRepeatDetector
{
    public sealed record Finding(int FirstParagraph, int SecondParagraph, double Jaccard,
        double Containment, int RedundantChars, string Detail, string Sentence);
    public sealed record Report(IReadOnlyList<Finding> Findings, int RedundantChars);

    public const double JaccardThreshold = 0.40;
    public const double ContainmentThreshold = 0.65;
    public const int MinParagraphChars = 30;

    private static string Normalize(string text) =>
        System.Text.RegularExpressions.Regex.Replace(text ?? "",
            @"[\s，。！？；：、,.!?;:""“”‘’《》（）()\-—…·]", "");

    private static HashSet<string> Bigrams(string normalized)
    {
        var set = new HashSet<string>();
        for (var i = 0; i + 1 < normalized.Length; i++) set.Add(normalized.Substring(i, 2));
        return set;
    }

    public static Report Detect(string draftText)
    {
        var findings = new List<Finding>();
        if (string.IsNullOrWhiteSpace(draftText)) return new(findings, 0);
        var paragraphs = System.Text.RegularExpressions.Regex
            .Split(draftText, @"\n\s*\n|\n").Select(p => p.Trim()).Where(p => p.Length > 0).ToList();
        var candidates = new List<(int Index, string Raw, string Norm, HashSet<string> Grams)>();
        for (var i = 0; i < paragraphs.Count; i++)
        {
            var norm = Normalize(paragraphs[i]);
            if (norm.Length < MinParagraphChars) continue;
            var quoted = System.Text.RegularExpressions.Regex
                .Matches(paragraphs[i], @"[“「『][^”」』]*[”」』]")
                .Sum(m => m.Value.Length);
            if (quoted > paragraphs[i].Length * 0.7) continue; // 纯对白段不查
            candidates.Add((i + 1, paragraphs[i], norm, Bigrams(norm)));
        }
        var redundantParagraphs = new HashSet<int>();
        var redundantChars = 0;
        for (var a = 0; a < candidates.Count; a++)
        for (var b = a + 1; b < candidates.Count; b++)
        {
            var (ia, _, na, ga) = candidates[a];
            var (ib, rawB, nb, gb) = candidates[b];
            if (ga.Count == 0 || gb.Count == 0) continue;
            var inter = ga.Count(g => gb.Contains(g));
            var jaccard = (double)inter / (ga.Count + gb.Count - inter);
            var containment = (double)inter / Math.Min(ga.Count, gb.Count);
            if (jaccard < JaccardThreshold || containment < ContainmentThreshold) continue;
            var redundant = Math.Min(na.Length, nb.Length);
            if (redundantParagraphs.Add(ib)) redundantChars += redundant;
            findings.Add(new(ia, ib, Math.Round(jaccard, 2), Math.Round(containment, 2), redundant,
                $"第{ib}段与第{ia}段同义复述（Jaccard {jaccard:0.00}、包含率 {containment:0.00}），" +
                "须删除后段复述或改写为新动作/新信息，不得靠复读凑字",
                rawB.Length > 100 ? rawB[..100] : rawB));
        }
        // 每段只保留最强一对，避免同一冗余段多条 finding 放大修复指令
        var deduped = findings.GroupBy(f => f.SecondParagraph)
            .Select(g => g.OrderByDescending(f => f.Jaccard).First())
            .OrderBy(f => f.SecondParagraph).Take(8).ToList();
        return new(deduped, redundantChars);
    }
}
