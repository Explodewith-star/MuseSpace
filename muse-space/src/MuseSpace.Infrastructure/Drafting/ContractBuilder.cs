using MuseSpace.Application.Drafting.Pipeline;
using MuseSpace.Contracts.Chapters;
using MuseSpace.Domain.Entities;
using MuseSpace.Domain.Enums;
using MuseSpace.Infrastructure.Jobs.Internal;

namespace MuseSpace.Infrastructure.Drafting;

/// <summary>
/// RE S1-5: 从领域实体构建 ChapterContract。
/// 替代旧的 ChapterDraftScopeBuilder，输出不可变的契约对象。
/// </summary>
public static class ContractBuilder
{
    public static ChapterContract Build(
        Guid projectId,
        Chapter chapter,
        StoryOutline outline,
        IReadOnlyList<Chapter> outlineChapters,
        GenerateChapterDraftRequest? options,
        string? projectGenre = null,
        string? continuitySourcePolicy = null)
    {
        var planText = BuildPlanText(chapter);
        var futureChapters = outlineChapters
            .Where(c => c.Number > chapter.Number)
            .OrderBy(c => c.Number)
            .Take(5)
            .ToList();

        var futureSignatures = futureChapters
            .Select(f => BuildFutureSignatureText(f, planText))
            .Where(s => s is not null)
            .Cast<string>()
            .ToList();

        var revealLevel = chapter.AllowedRevealLevel
            ?? ChapterDraftScopeBuilder.InferRevealLevel(chapter);

        var allowedLocations = ExtractLocations(planText);
        var forbiddenLocations = ExtractForbiddenLocations(futureChapters, allowedLocations);
        var boundaryInstruction = BuildBoundaryInstruction(chapter, outline, revealLevel, futureChapters.Count);

        return new ChapterContract
        {
            ProjectId = projectId,
            OutlineId = outline.Id,
            ChapterId = chapter.Id,
            ChapterNumber = chapter.Number,
            ChapterTitle = chapter.Title,

            SceneGoal = $"{chapter.Goal}（目标字数 {chapter.TargetWordCountMin ?? 2000}-{chapter.TargetWordCountMax ?? 3000} 字，写满区间下限，不要满足要点即收尾）",
            Conflict = chapter.Conflict,
            EmotionCurve = chapter.EmotionCurve,
            IdentityPolicy = ChapterIdentityPolicy.Read(chapter.IdentityPolicyJson),
            MustIncludePoints = (chapter.MustIncludePoints?.Where(p => !string.IsNullOrWhiteSpace(p)) ?? Enumerable.Empty<string>()).Concat(ChapterIdentityPolicy.Read(chapter.IdentityPolicyJson)?.RequiredActions ?? []).Concat(ChapterIdentityPolicy.Read(chapter.IdentityPolicyJson)?.RequiredIdentityChecks() ?? []).Concat(ChapterIdentityPolicy.Read(chapter.IdentityPolicyJson)?.RequiredRoleActionChecks() ?? []).ToList(),
            PlanSummary = chapter.Summary,
            // round3: 存量章节未设区间时契约兜底默认区间，保证下限续写修复能触发
            TargetWordCountMin = chapter.TargetWordCountMin ?? 2000,
            TargetWordCountMax = chapter.TargetWordCountMax ?? 3000,

            RequiredCharacterIds = chapter.KeyCharacterIds ?? [],

            Disclosures = options?.Disclosures?.ToArray(),
            AllowedRevealLevel = revealLevel,
            ContinuitySourcePolicy = continuitySourcePolicy,
            AllowedLocations = allowedLocations,
            ForbiddenLocations = forbiddenLocations,
            BoundaryInstruction = boundaryInstruction,

            GenerationMode = outline.Mode,
            DivergencePolicy = outline.DivergencePolicy,

            SourceNovelId = outline.SourceNovelId ?? options?.SourceNovelId,
            SourceRangeStart = outline.SourceRangeStart ?? options?.OriginalRangeStart,
            SourceRangeEnd = outline.SourceRangeEnd ?? options?.OriginalRangeEnd,
            BranchTopic = !string.IsNullOrWhiteSpace(outline.BranchTopic)
                ? outline.BranchTopic
                : options?.BranchTopic,
            ContinuationAnchor = outline.ContinuationAnchor,

            FutureChapterSignatures = futureSignatures,

            ReferenceText = options?.ReferenceText,
            ReferenceFocus = options?.ReferenceFocus,
            ReferenceStrength = options?.ReferenceStrength,

            CreativeContext = !string.IsNullOrWhiteSpace(outline.CreativeSessionSummary)
                ? outline.CreativeSessionSummary
                : outline.OutlineSummary,
            ProjectGenre = projectGenre,
        };
    }

    internal static string? ValidateContinuitySourcePolicy(
        ChapterContract contract, GenerateChapterDraftRequest? options)
    {
        if (contract.ContinuitySourcePolicy is null) return null;
        if (contract.ContinuitySourcePolicy != ChapterContract.BlankFirstChapter)
            return "不支持的承接来源策略。";
        if (contract.ChapterNumber != 1 || contract.GenerationMode != GenerationMode.Original)
            return "空白首章承接策略仅适用于原创大纲的第 1 章。";
        if (contract.SourceNovelId.HasValue || contract.SourceRangeStart.HasValue ||
            contract.SourceRangeEnd.HasValue || !string.IsNullOrWhiteSpace(contract.ContinuationAnchor) ||
            !string.IsNullOrWhiteSpace(contract.BranchTopic) || !string.IsNullOrWhiteSpace(contract.ReferenceText) ||
            options is { IncludeNovelContext: true } || options?.ContinuationStartChapterNumber is not null ||
            (options?.GenerationMode is { } requestedMode && requestedMode != "Original" && requestedMode != "0"))
            return "空白首章承接策略不能与已有来源、承接锚点、原著检索、参考文本或其他创作模式并用。";
        return null;
    }

    /// <summary>
    /// 契约完整性校验：返回缺失的关键字段名列表。
    /// 空列表表示契约完整，可以安全进入 Pipeline。
    /// </summary>
    public static IReadOnlyList<string> Validate(ChapterContract contract)
    {
        var issues = new List<string>();

        if (contract.ProjectId == Guid.Empty) issues.Add("ProjectId");
        if (contract.ChapterId == Guid.Empty) issues.Add("ChapterId");
        if (contract.OutlineId == Guid.Empty) issues.Add("OutlineId");
        if (contract.ChapterNumber <= 0) issues.Add("ChapterNumber");
        if (string.IsNullOrWhiteSpace(contract.SceneGoal)) issues.Add("SceneGoal");

        if (contract.Disclosures is { } ruleset)
        {
            if (contract.GenerationMode != GenerationMode.Original)
                issues.Add("本章信息边界目前仅支持原创大纲");
            if (ruleset.Count is < 1 or > 12 || ruleset.Any(r => r is null ||
                string.IsNullOrWhiteSpace(r.Actor) || r.Actor.Length > 80 ||
                new[] { r.Knowledge, r.Expression, r.ReaderLimit }.Any(x => string.IsNullOrWhiteSpace(x) || x.Length > 600)))
                issues.Add("请核对本章信息边界，填写 1 至 12 条完整的角色、知情情况、允许表现和读者上限");
        }

        var rules = contract.MustIncludePoints.Select(AuthorRequirement.Parse).OfType<AuthorRequirement>().ToList();
        if (rules.Any(rule => rule.Phrase.Length == 0)) issues.Add("逐字要求不能为空");
        if (rules.Count(rule => rule.AtEnd) > 1) issues.Add("仅可设置一条章末逐字要求");
        return issues;
    }

    // ── 私有辅助方法 ──

    private static string BuildPlanText(Chapter chapter)
        => ChapterDraftScopeBuilder.BuildPlanText(chapter);

    private static string? BuildFutureSignatureText(Chapter future, string currentPlanText)
    {
        var parts = new List<string>();
        foreach (var source in new[] { future.Title, future.Goal, future.Summary, future.Conflict })
        {
            if (string.IsNullOrWhiteSpace(source)) continue;
            // 提取信号词：在后续章节出现但不在当前章节出现的关键词
            var normalized = source
                .Replace("：", "，").Replace("；", "，").Replace("。", "，")
                .Replace("、", "，").Replace("\n", "，");
            foreach (var raw in normalized.Split('，', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var signal = raw.Trim(' ', '-', '《', '》', '【', '】', '"', '"', '"');
                if (signal.Length is >= 3 and <= 24
                    && !currentPlanText.Contains(signal, StringComparison.Ordinal))
                {
                    parts.Add(signal);
                }
            }
        }

        return parts.Count == 0
            ? null
            : $"第{future.Number}章: {string.Join(", ", parts.Take(8))}";
    }

    private static readonly string[] LocationMarkers =
    [
        "宿舍", "教室", "走廊", "操场", "校园", "学校", "办公室", "地下室", "地窖",
        "工厂", "实验室", "医院", "村", "城市", "门后", "鬼域", "异空间", "房间"
    ];

    private static List<string> ExtractLocations(string planText)
        => LocationMarkers
            .Where(m => planText.Contains(m, StringComparison.Ordinal))
            .Distinct()
            .ToList();

    private static List<string> ExtractForbiddenLocations(
        IReadOnlyList<Chapter> futureChapters,
        IReadOnlyList<string> allowedLocations)
    {
        var allowed = new HashSet<string>(allowedLocations, StringComparer.Ordinal);
        var forbidden = new HashSet<string>(StringComparer.Ordinal);
        foreach (var future in futureChapters)
        {
            var planText = ChapterDraftScopeBuilder.BuildPlanText(future);
            foreach (var m in LocationMarkers.Where(m =>
                !allowed.Contains(m) && planText.Contains(m, StringComparison.Ordinal)))
                forbidden.Add(m);
        }
        return [.. forbidden];
    }

    private static string BuildBoundaryInstruction(
        Chapter chapter,
        StoryOutline outline,
        ChapterRevealLevel revealLevel,
        int futureChapterCount)
    {
        var lines = new List<string>
        {
            $"大纲模式：{outline.Mode}；本章揭示等级：{revealLevel}。",
            "只写当前章节计划中的事件、地点、人物行动和信息量；未在当前章节计划出现的未来事件只能保留，不得当作本章剧情展开。",
        };

        lines.Add(revealLevel switch
        {
            ChapterRevealLevel.DailyOnly =>
                "本章只允许日常生活与普通人物关系建立；不得有任何主要冲突爆发、关键情节推进或核心秘密揭示；不得写异常、死亡、战斗或规则解释。",
            ChapterRevealLevel.ForeshadowOnly =>
                "本章只允许建立环境、人物关系和轻度矛盾铺垫；不得提前推进到本章计划范围外的情节高潮、核心揭示或主要对抗激化。",
            ChapterRevealLevel.DirectAnomaly =>
                "本章允许直接异常或短暂接触，但不得升级到未规划的死亡、战斗、完整规则解释或终局揭示。",
            ChapterRevealLevel.Confrontation =>
                "本章允许正面冲突，但不得越过当前计划写终局真相、其他大纲分支或后续章节收束。",
            _ =>
                "本章允许阶段性揭示或收束，但仍不得写当前大纲和当前章节计划外的内容。",
        });

        lines.Add(outline.Mode switch
        {
            GenerationMode.Original =>
                "原创大纲：原著内容不得作为剧情来源；只有用户明确提供的局部参考可作为风格/节奏/情绪参考。",
            GenerationMode.ContinueFromOriginal =>
                "原著续写大纲：只在原著结局之后自然接续，不重复原著已有桥段。",
            GenerationMode.SideStoryFromOriginal =>
                "支线番外大纲：原著范围只作为设定/关系依据，新增情节围绕番外主题展开。",
            GenerationMode.ExpandOrRewrite =>
                "扩写/改写大纲：只有用户指定原著范围可作为剧情来源。",
            _ => string.Empty
        });

        if (futureChapterCount > 0)
            lines.Add($"后续章节保留项共有 {futureChapterCount} 个；它们只用于验证，不作为本章创作素材。生成时不要猜测、展开或提前揭示任何后续章节内容。");

        return string.Join("\n", lines.Where(l => l.Length > 0));
    }
}
