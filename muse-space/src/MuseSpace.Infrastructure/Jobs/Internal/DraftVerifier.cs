using MuseSpace.Domain.Enums;

namespace MuseSpace.Infrastructure.Jobs.Internal;

public enum DraftViolationSeverity
{
    Warning = 0,
    Blocker = 1,
}

public enum DraftViolationType
{
    FutureBeatLeak,
    RevealLevelExceeded,
    SourcePolicyViolation,
    MissingRequiredBeat,
}

public sealed record DraftViolation(
    DraftViolationType Type,
    DraftViolationSeverity Severity,
    string Evidence,
    string Expected);

public sealed class DraftVerificationResult
{
    public bool IsPassed => Violations.All(v => v.Severity != DraftViolationSeverity.Blocker);
    public List<DraftViolation> Violations { get; init; } = [];

    public string RevisionInstruction
    {
        get
        {
            if (Violations.Count == 0) return string.Empty;
            var lines = new List<string>
            {
                "保存前验收未通过，请完全重写当前章节，并严格遵守以下边界："
            };
            lines.AddRange(Violations
                .Where(v => v.Severity == DraftViolationSeverity.Blocker)
                .Select(v => $"- [{v.Type}] 草稿证据：{v.Evidence}；期望：{v.Expected}"));
            return string.Join("\n", lines);
        }
    }

    public string RevisionInstructionForPrompt
    {
        get
        {
            var blockers = Violations.Where(v => v.Severity == DraftViolationSeverity.Blocker).ToList();
            if (blockers.Count == 0) return string.Empty;

            var lines = new List<string>
            {
                "上一版草稿未通过保存前验收。请完全重写当前章节，只写当前章节计划允许的内容。",
                "不要复用上一版草稿中的地点、事件、实体、战斗、死亡、规则解释或后续章节信息。",
            };

            if (blockers.Any(v => v.Type == DraftViolationType.FutureBeatLeak))
                lines.Add("- 发现提前使用后续章节保留内容；本次重写只能保留为模糊前兆，不得展开后续桥段。");
            if (blockers.Any(v => v.Type == DraftViolationType.RevealLevelExceeded))
                lines.Add("- 发现揭示等级超限；本次重写只能写本章计划允许的信息量，不得推进到超出本章范围的情节高潮或核心揭示。");
            if (blockers.Any(v => v.Type == DraftViolationType.SourcePolicyViolation))
                lines.Add("- 发现来源策略违规；本次重写不得把原著或参考文本当作剧情来源。");

            return string.Join("\n", lines);
        }
    }
}

/// <summary>
/// RE S2-10: 已被 Pipeline 的 StructuralValidateStep + SemanticJudgeStep 取代。
/// </summary>
[Obsolete("RE S2-10: 使用 StructuralValidateStep + SemanticJudgeStep 替代")]
public static class DraftVerifier
{
    private static readonly string[] CommonStopTerms =
    [
        "一个", "一种", "自己", "他们", "我们", "已经", "开始", "突然", "声音",
        "时候", "地方", "事情", "感觉", "没有", "不是", "出现", "发现"
    ];

    private static readonly string[] ConcreteFutureTerms =
    [
        "实体鬼", "真正的鬼", "鬼域", "异空间", "门后世界", "地下室", "地窖",
        "祭坛", "尸体", "遗体", "密室", "实验室"
    ];

    private static readonly string[] GenericFutureTerms =
    [
        "鬼", "灵异", "异常", "诡异", "怪异", "怪物", "实体", "规则", "规律", "真相",
        "前兆", "预兆", "征兆", "线索", "秘密", "危险", "恐惧", "广播", "杂音", "信号"
    ];

    public static DraftVerificationResult Verify(ChapterDraftScope scope, string draftText)
    {
        var violations = new List<DraftViolation>();
        if (string.IsNullOrWhiteSpace(draftText))
        {
            violations.Add(new DraftViolation(
                DraftViolationType.MissingRequiredBeat,
                DraftViolationSeverity.Blocker,
                "草稿为空",
                "必须生成当前章节正文"));
            return new DraftVerificationResult { Violations = violations };
        }

        AddNextChapterBeatSaturation(scope, draftText, violations);
        AddFutureBeatViolations(scope, draftText, violations);
        AddForbiddenLocationViolations(scope, draftText, violations);
        AddSourcePolicyViolations(scope, draftText, violations);
        AddMissingBeatWarnings(scope, draftText, violations);

        return new DraftVerificationResult
        {
            Violations = violations
                .DistinctBy(v => new { v.Type, v.Evidence })
                .Take(12)
                .ToList(),
        };
    }

    /// <summary>
    /// 通用下一章必中要点饱和度检查：如果当前章揭示等级较低，
    /// 且草稿中已包含下一章 ≥ 2 个必中要点关键词，则认为粗略讲完了后章内容。
    /// 该检查不依赖体裁关键词，适用于任意体裁。
    /// </summary>
    private static void AddNextChapterBeatSaturation(
        ChapterDraftScope scope,
        string draftText,
        List<DraftViolation> violations)
    {
        // 只对低揭示等级（纯日常 / 铺垫）开启；高揭示等级允许写得更展开
        if (scope.AllowedRevealLevel > ChapterRevealLevel.ForeshadowOnly) return;

        var nextChapter = scope.FutureChapters.FirstOrDefault();
        if (nextChapter is null) return;

        // 提取下一章必中要点 + 标题 + 目标中的关键词
        var nextBeatSources = new List<string>(nextChapter.MustIncludePoints);
        if (!string.IsNullOrWhiteSpace(nextChapter.Title)) nextBeatSources.Add(nextChapter.Title);
        if (!string.IsNullOrWhiteSpace(nextChapter.Goal)) nextBeatSources.Add(nextChapter.Goal);

        var nextKeyTerms = nextBeatSources
            .SelectMany(s => ExtractReservedTerms(s, scope.CurrentPlanText, includeConcreteFutureTerms: false))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (nextKeyTerms.Count == 0) return;

        var hits = nextKeyTerms
            .Where(term => draftText.Contains(term, StringComparison.Ordinal))
            .Distinct()
            .Take(6)
            .ToList();

        // 命中≥ 2 个下一章关键词 → Blocker：过早写完了后章内容
        if (hits.Count >= 2)
        {
            violations.Add(new DraftViolation(
                DraftViolationType.FutureBeatLeak,
                DraftViolationSeverity.Blocker,
                string.Join("、", hits),
                $"本章揭示等级为 {scope.AllowedRevealLevel}，不应提前展开第 {nextChapter.Number} 章的内容"));
        }
    }

    private static void AddFutureBeatViolations(
        ChapterDraftScope scope,
        string draftText,
        List<DraftViolation> violations)
    {
        var leakedFutureChapters = scope.FutureChapterSignatures
            .Select(signature => new
            {
                Signature = signature,
                Hits = signature.Signals
                    .Where(signal => draftText.Contains(signal, StringComparison.Ordinal)
                        && !scope.CurrentPlanText.Contains(signal, StringComparison.Ordinal))
                    .Distinct()
                    .Take(4)
                    .ToList(),
            })
            .Where(item => item.Hits.Count >= 2
                || (!string.IsNullOrWhiteSpace(item.Signature.Title)
                    && draftText.Contains(item.Signature.Title, StringComparison.Ordinal)))
            .Take(3)
            .ToList();

        if (leakedFutureChapters.Count > 0)
        {
            violations.Add(new DraftViolation(
                DraftViolationType.FutureBeatLeak,
                DraftViolationSeverity.Blocker,
                string.Join("；", leakedFutureChapters.Select(item =>
                    $"第{item.Signature.ChapterNumber}章命中 {string.Join("、", item.Hits.Take(3))}")),
                "草稿只能完成当前章节计划，后续章节保留项不得提前展开"));
            return;
        }

        var futureText = string.Join("\n", scope.ReservedFutureBeats);
        if (string.IsNullOrWhiteSpace(futureText)) return;

        var futureTerms = ExtractReservedTerms(futureText, scope.CurrentPlanText, includeConcreteFutureTerms: true)
            .Where(term => draftText.Contains(term, StringComparison.Ordinal))
            .Take(8)
            .ToList();

        if (futureTerms.Count == 0) return;

        violations.Add(new DraftViolation(
            DraftViolationType.FutureBeatLeak,
            DraftViolationSeverity.Blocker,
            string.Join("、", futureTerms),
            "这些内容属于后续章节保留项，本章只能推进当前章节计划"));
    }

    /// <summary>
    /// 位置越界检测：如果草稿出现了"仅在后续章节计划中存在"的地点（ForbiddenLocations），
    /// 且当前章节揭示等级较低（不超过 DirectAnomaly），则标记为 Blocker。
    /// 这能有效拦截"第1章写医院"之类的跳跃写作，即使关键词信号检测未命中。
    /// </summary>
    private static void AddForbiddenLocationViolations(
        ChapterDraftScope scope,
        string draftText,
        List<DraftViolation> violations)
    {
        if (scope.ForbiddenLocations.Count == 0) return;
        // 高揭示等级（结局/收束章）允许出现任意地点
        if (scope.AllowedRevealLevel >= ChapterRevealLevel.ResolutionOrReveal) return;

        var hits = scope.ForbiddenLocations
            .Where(loc => draftText.Contains(loc, StringComparison.Ordinal))
            .ToList();

        if (hits.Count == 0) return;

        violations.Add(new DraftViolation(
            DraftViolationType.FutureBeatLeak,
            DraftViolationSeverity.Blocker,
            string.Join("、", hits),
            $"草稿出现了后续章节计划才有的地点；本章（揭示等级 {scope.AllowedRevealLevel}）只允许当前计划内的地点"));
    }

    private static void AddSourcePolicyViolations(
        ChapterDraftScope scope,
        string draftText,
        List<DraftViolation> violations)
    {
        if (scope.GenerationMode != GenerationMode.Original)
            return;

        var sourceSignals = new[] { "原著中", "原文里", "按照原著", "照着原著", "复述原著" };
        var hits = sourceSignals
            .Where(term => draftText.Contains(term, StringComparison.Ordinal))
            .ToList();
        if (hits.Count == 0) return;

        violations.Add(new DraftViolation(
            DraftViolationType.SourcePolicyViolation,
            DraftViolationSeverity.Blocker,
            string.Join("、", hits),
            "原创大纲不能把原著作为剧情来源"));
    }

    private static void AddMissingBeatWarnings(
        ChapterDraftScope scope,
        string draftText,
        List<DraftViolation> violations)
    {
        foreach (var beat in scope.RequiredBeats.Take(8))
        {
            var keyTerms = ExtractReservedTerms(beat, string.Empty, includeConcreteFutureTerms: false).Take(3).ToList();
            if (keyTerms.Count == 0) continue;
            if (keyTerms.Any(term => draftText.Contains(term, StringComparison.Ordinal))) continue;

            violations.Add(new DraftViolation(
                DraftViolationType.MissingRequiredBeat,
                DraftViolationSeverity.Warning,
                beat,
                "必中要点应尽量在草稿中体现"));
        }
    }

    private static IEnumerable<string> ExtractReservedTerms(
        string text,
        string currentPlanText,
        bool includeConcreteFutureTerms)
    {
        var normalized = text
            .Replace("：", "，")
            .Replace("；", "，")
            .Replace("。", "，")
            .Replace("、", "，")
            .Replace("\n", "，");

        foreach (var raw in normalized.Split('，', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var term = raw.Trim(' ', '-', '《', '》', '【', '】');
            if (term.Length is >= 3 and <= 24
                && !CommonStopTerms.Any(stop => term.Contains(stop, StringComparison.Ordinal))
                && (!includeConcreteFutureTerms || !IsLowSignalFutureTerm(term))
                && !currentPlanText.Contains(term, StringComparison.Ordinal))
            {
                yield return term;
            }
        }

        if (!includeConcreteFutureTerms) yield break;

        foreach (var term in ConcreteFutureTerms.Distinct())
        {
            if (text.Contains(term, StringComparison.Ordinal)
                && !currentPlanText.Contains(term, StringComparison.Ordinal))
                yield return term;
        }
    }

    private static bool IsLowSignalFutureTerm(string term)
    {
        if (GenericFutureTerms.Contains(term, StringComparer.Ordinal))
            return true;

        return term.Length <= 4
            && GenericFutureTerms.Any(generic => term.Contains(generic, StringComparison.Ordinal));
    }
}
