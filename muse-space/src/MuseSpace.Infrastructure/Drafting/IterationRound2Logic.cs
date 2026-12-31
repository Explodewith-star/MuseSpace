using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using MuseSpace.Domain.Entities;

namespace MuseSpace.Infrastructure.Drafting;

/// <summary>
/// round2 确定性纯逻辑（无 LLM、无副作用）：知识台账触发注入 / 因果断链 / 重写采纳门槛 /
/// 伏笔临期 / 脑暴解析 / 定稿回写抽取 / 段落 diff。全部建议级，写操作由作者显式触发。
/// 借鉴：NovelAI Lorebook 触发注入、Novelcrafter Codex 演变、墨灵重写门槛与伏笔预警、
/// Sudowrite 脑暴启动。
/// </summary>
public static class IterationRound2Logic
{
    public static string Hash(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text ?? ""))).ToLowerInvariant();

    // ── ① 知识台账：增量去重触发注入（round4）─────────────────────
    /// <param name="IsIncrement">本章新生效条目（ValidFromChapter==本章），属本章增量必注入；
    /// 旧条目仅显式关键词命中本章计划才注入，不再因人名/FactKey 每章全量复述。</param>
    public sealed record TriggerHit(KnowledgeEntry Entry, string MatchedKeyword, bool IsIncrement = false);

    /// <summary>仅 Confirmed + WriterVisible + 章号在有效区间内注入（真相永不注入）。
    /// round4 增量去重：同 FactKey 只保留最新生效版（旧版被演变覆盖，不重复注入）；
    /// 本章新生效=增量必注入；旧条目须显式 Keywords 命中本章计划文本才注入
    /// （调用方只传计划文本，不传人物卡等全量上下文，避免人名触发全量回声）。
    /// 对照 NovelAI Lorebook 触发注入 / Novelcrafter Codex 演变只给当前态。</summary>
    public static List<TriggerHit> TriggeredKnowledge(
        IEnumerable<KnowledgeEntry> entries, int chapterNumber, string contextText)
    {
        var eligible = entries
            .Where(e => e.Status == "Confirmed" && e.WriterVisible
                        && chapterNumber >= e.ValidFromChapter
                        && (e.ValidToChapter is not int to || chapterNumber <= to))
            .GroupBy(e => e.FactKey)
            .Select(g => g.OrderByDescending(e => e.ValidFromChapter)
                          .ThenByDescending(e => e.CreatedAt).First())
            .ToList();
        var hits = new List<TriggerHit>();
        foreach (var e in eligible)
        {
            if (e.ValidFromChapter == chapterNumber)
            {
                hits.Add(new TriggerHit(e, "本章增量", IsIncrement: true));
                continue;
            }
            var keywords = (e.Keywords ?? "")
                .Split([',', '，', '、', ';', '；'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(k => k.Length >= 2).Distinct();
            var matched = keywords.FirstOrDefault(k =>
                contextText.Contains(k, StringComparison.Ordinal));
            if (matched is not null) hits.Add(new TriggerHit(e, matched));
        }
        return hits.OrderByDescending(h => h.IsIncrement)
            .ThenByDescending(h => h.Entry.ValidFromChapter).ToList();
    }

    /// <summary>台账格式化为写手提示词段落（round4：增量优先、预算收紧、禁止复述）。
    /// 只含 TriggeredKnowledge 已过滤的 Confirmed+WriterVisible 条目；WriterVisible=false（真相）永不进入。
    /// 预算默认 8 条/1200 字、单条事实截断 120 字；头部明确幕后约束禁止复述进正文
    /// （Sudowrite Story Bible：设定进上下文不进正文），防注入回声。</summary>
    public static string FormatKnowledgeLedger(IReadOnlyList<TriggerHit> hits, int budgetChars = 1200)
    {
        if (hits.Count == 0) return "";
        var lines = hits.Take(8).Select(h =>
        {
            var fact = h.Entry.Fact.Length > 120 ? h.Entry.Fact[..120] + "…" : h.Entry.Fact;
            var tag = h.IsIncrement ? "本章新增" : $"触发词「{h.MatchedKeyword}」";
            return $"- 【{h.Entry.CharacterName}·{h.Entry.FactKey}】{fact}（第{h.Entry.ValidFromChapter}章起，{tag}）";
        }).ToList();
        var text = "以下为幕后知识台账（谁在何时知道了什么），只用于保持一致，禁止把条目原文、术语或数字账目复述进正文；"
            + "体温、灯数等只在剧情转折时以身体感受/物象呈现，不要报数。角色只能使用其已知信息，未列出的真相不得自行补全。\n"
            + string.Join("\n", lines);
        return text.Length > budgetChars ? text[..budgetChars] : text;
    }

    /// <summary>设定演变时间线：同 FactKey 按生效章排序。</summary>
    public static List<(string FactKey, List<KnowledgeEntry> Versions)> EvolutionTimeline(
        IEnumerable<KnowledgeEntry> entries) =>
        entries.GroupBy(e => e.FactKey)
            .Select(g => (g.Key, g.OrderBy(e => e.ValidFromChapter).ThenBy(e => e.CreatedAt).ToList()))
            .OrderBy(x => x.Item2[0].ValidFromChapter).ToList();

    // ── ② 事件因果断链预警 ─────────────────────────────────────
    /// <summary>Level: structural=悬空/倒置等结构错误；unregistered=存量事件尚未登记起因（降噪分组展示）。</summary>
    public sealed record CausalityWarning(Guid EventId, int ChapterNumber, string EventText, string Reason,
        string Level = "structural");

    public static List<CausalityWarning> CausalityWarnings(
        IReadOnlyList<ChapterEvent> events, IReadOnlyDictionary<Guid, int> chapterNumberById)
    {
        var byId = events.ToDictionary(e => e.Id);
        var warnings = new List<CausalityWarning>();
        foreach (var e in events)
        {
            var num = chapterNumberById.GetValueOrDefault(e.ChapterId, 0);
            if (e.CauseEventId is Guid causeId)
            {
                if (!byId.TryGetValue(causeId, out var cause))
                    warnings.Add(new(e.Id, num, e.EventText, "起因事件不存在（悬空引用）"));
                else if (chapterNumberById.GetValueOrDefault(cause.ChapterId, 0) > num)
                    warnings.Add(new(e.Id, num, e.EventText, "起因事件章号晚于本事件（因果倒置）"));
            }
            else if (string.IsNullOrWhiteSpace(e.CauseText)
                     && (e.Importance == "High" || e.IsIrreversible))
            {
                warnings.Add(new(e.Id, num, e.EventText,
                    e.IsIrreversible ? "不可逆事件未登记起因" : "高重要度事件未登记起因",
                    "unregistered"));
            }
        }
        return warnings.OrderBy(w => w.ChapterNumber).ToList();
    }

    // ── ③ 重写采纳门槛（墨灵：提升够多才采纳，防越改越差/无意义 churn）──
    public sealed record RewriteGate(bool Adopt, string Reason);

    /// <param name="minImprovement">最小提升分（10 分制，默认 0.3；墨灵为百分制 10 分）。</param>
    public static RewriteGate EvaluateRewrite(double oldScore, double newScore,
        double threshold = 9.0, double minImprovement = 0.3)
    {
        if (newScore <= oldScore)
            return new(false, $"新稿 {newScore:0.0} 未高于旧稿 {oldScore:0.0}，不采纳");
        if (newScore >= threshold)
            return new(true, $"新稿 {newScore:0.0} 已达门槛 {threshold:0.0}，采纳");
        if (newScore - oldScore >= minImprovement)
            return new(true, $"提升 {newScore - oldScore:0.00} ≥ {minImprovement:0.0}，采纳");
        return new(false, $"提升仅 {newScore - oldScore:0.00} < {minImprovement:0.0} 且未达门槛，不采纳（防无意义改动）");
    }

    // ── ④ 伏笔临期预警 ─────────────────────────────────────────
    public sealed record ForeshadowWarning(Guid ThreadId, string Title, string Level, string Detail);

    public static List<ForeshadowWarning> ForeshadowWarnings(
        IEnumerable<PlotThread> threads, int latestFinalChapter, int dueSoonWindow = 3)
    {
        var warnings = new List<ForeshadowWarning>();
        foreach (var t in threads)
        {
            if (t.Status.ToString() is "PaidOff" or "Abandoned") continue;
            if (t.ExpectedResolveByChapterNumber is int due)
            {
                if (latestFinalChapter > due)
                    warnings.Add(new(t.Id, t.Title, "overdue",
                        $"预期第{due}章回收，已定稿至第{latestFinalChapter}章仍未回收"));
                else if (due - latestFinalChapter <= dueSoonWindow)
                    warnings.Add(new(t.Id, t.Title, "dueSoon",
                        $"预期第{due}章回收，距定稿进度仅剩 {due - latestFinalChapter} 章"));
            }
            else if (t.PlantedChapterNumber is int planted && latestFinalChapter - planted >= 15)
            {
                warnings.Add(new(t.Id, t.Title, "stale",
                    $"第{planted}章埋设、未设回收章，已跨 {latestFinalChapter - planted} 章"));
            }
        }
        return warnings.OrderBy(w => w.Level == "overdue" ? 0 : w.Level == "dueSoon" ? 1 : 2).ToList();
    }

    // ── ④ 定稿回写抽取（确定性：角色出场 + 状态句 → 待确认台账）──
    public sealed record WritebackCandidate(string CharacterName, string FactKey, string Fact,
        string Keywords, double Confidence);

    private static readonly string[] StateMarkers =
        ["受伤", "烫伤", "流血", "昏迷", "体温", "发冷", "失踪", "被抓", "站队", "决裂", "和好", "得知", "发现", "知道了"];

    public static (List<string> Appeared, List<WritebackCandidate> Candidates) ExtractWriteback(
        string finalText, IReadOnlyList<string> characterNames, int chapterNumber)
    {
        var appeared = characterNames.Where(n => n.Length >= 2 && finalText.Contains(n)).ToList();
        var candidates = new List<WritebackCandidate>();
        var sentences = Regex.Split(finalText, @"(?<=[。！？\n])")
            .Select(s => s.Trim()).Where(s => s.Length is >= 6 and <= 120);
        foreach (var sentence in sentences)
        {
            var marker = StateMarkers.FirstOrDefault(m => sentence.Contains(m));
            if (marker is null) continue;
            var who = appeared.FirstOrDefault(n => sentence.Contains(n));
            if (who is null) continue;
            candidates.Add(new(who, $"{who}·{marker}",
                $"第{chapterNumber}章：{sentence}", $"{who},{marker}", 0.6));
            if (candidates.Count >= 20) break;
        }
        return (appeared, candidates
            .GroupBy(c => c.Fact).Select(g => g.First()).ToList());
    }

    // ── ⑤ 脑暴解析（Sudowrite 式一段话启动，确定性抽取，作者可改）──
    public sealed record BrainstormDraft(string Title, string Genre, string Protagonist,
        string CoreRule, string Synopsis, List<string> ChapterSeeds);

    private static readonly (string Keyword, string Genre)[] GenreHints =
        [("鬼", "灵异"), ("亡魂", "灵异"), ("修仙", "仙侠"), ("灵气", "仙侠"), ("末世", "末世"),
         ("丧尸", "末世"), ("星际", "科幻"), ("机甲", "科幻"), ("重生", "都市重生"), ("系统", "系统流"),
         ("朝堂", "历史"), ("江湖", "武侠"), ("侦探", "悬疑"), ("案件", "悬疑")];

    public static BrainstormDraft ParseBrainstorm(string braindump)
    {
        var text = (braindump ?? "").Trim();
        var title = Regex.Match(text, @"《([^》]{1,30})》").Groups[1].Value;
        if (title.Length == 0)
            title = text.Split(['。', '\n', '，'])[0].Trim() is { Length: > 0 } first
                ? (first.Length > 16 ? first[..16] : first) : "未命名新书";
        var genre = GenreHints.FirstOrDefault(g => text.Contains(g.Keyword)).Genre ?? "未分类";
        var protagonist = Regex.Match(text, @"主角(?:是|叫|名叫)?\s*([一-龥]{2,4})").Groups[1].Value;
        var ruleMatch = Regex.Match(text, @"[^。\n]*(?:规则|代价|不能|必须|一旦)[^。\n]*。?");
        var coreRule = ruleMatch.Success ? ruleMatch.Value.Trim() : "";
        var seeds = Regex.Split(text, @"[。\n]")
            .Select(s => s.Trim()).Where(s => s.Length >= 8).Take(5)
            .Select((s, i) => $"第{i + 1}章种子：{s}").ToList();
        if (seeds.Count == 0 && text.Length > 0) seeds.Add($"第1章种子：{text}");
        return new(title, genre, protagonist, coreRule,
            text.Length > 300 ? text[..300] : text, seeds);
    }

    // ── ⑦ 段落 diff（LCS 按段，精确到段落）─────────────────────
    public sealed record ParagraphDiffLine(string Kind, int? OldIndex, int? NewIndex, string Text);

    public static List<string> Paragraphs(string text) =>
        Regex.Split(text ?? "", @"\n\s*\n|\n").Select(p => p.Trim())
            .Where(p => p.Length > 0).ToList();

    public static List<ParagraphDiffLine> DiffParagraphs(string oldText, string newText)
    {
        var a = Paragraphs(oldText); var b = Paragraphs(newText);
        var dp = new int[a.Count + 1, b.Count + 1];
        for (var i = a.Count - 1; i >= 0; i--)
            for (var j = b.Count - 1; j >= 0; j--)
                dp[i, j] = a[i] == b[j] ? dp[i + 1, j + 1] + 1
                    : Math.Max(dp[i + 1, j], dp[i, j + 1]);
        var lines = new List<ParagraphDiffLine>();
        int x = 0, y = 0;
        while (x < a.Count && y < b.Count)
        {
            if (a[x] == b[y]) { lines.Add(new("same", x, y, a[x])); x++; y++; }
            else if (dp[x + 1, y] >= dp[x, y + 1]) { lines.Add(new("removed", x, null, a[x])); x++; }
            else { lines.Add(new("added", null, y, b[y])); y++; }
        }
        while (x < a.Count) { lines.Add(new("removed", x, null, a[x])); x++; }
        while (y < b.Count) { lines.Add(new("added", null, y, b[y])); y++; }
        return lines;
    }
}
