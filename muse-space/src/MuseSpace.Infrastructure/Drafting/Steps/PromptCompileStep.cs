using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using MuseSpace.Application.Abstractions.Llm;
using MuseSpace.Application.Abstractions.Prompt;
using MuseSpace.Application.Abstractions.Repositories;
using MuseSpace.Application.Drafting.Pipeline;
using MuseSpace.Contracts.Chapters;
using MuseSpace.Domain.Enums;

namespace MuseSpace.Infrastructure.Drafting.Steps;

/// <summary>
/// RE S2-5 (Order=40): 将 Contract 中的场景信息写入变量 → 加载 Prompt 模板 → 渲染最终 Prompt。
/// </summary>
public sealed class PromptCompileStep : IDraftPipelineStep
{
    public string Name => "PromptCompile";
    public int Order => 40;

    private readonly IPromptTemplateProvider _templateProvider;
    private readonly IPromptTemplateRenderer _renderer;
    private readonly IStyleProfileRepository _styleProfileRepo;
    private readonly ITokenCounter _tokenCounter;
    private readonly ILogger<PromptCompileStep> _logger;

    public PromptCompileStep(
        IPromptTemplateProvider templateProvider,
        IPromptTemplateRenderer renderer,
        IStyleProfileRepository styleProfileRepo,
        ITokenCounter tokenCounter,
        ILogger<PromptCompileStep> logger)
    {
        _templateProvider = templateProvider;
        _renderer = renderer;
        _styleProfileRepo = styleProfileRepo;
        _tokenCounter = tokenCounter;
        _logger = logger;
    }

    public async Task<bool> ExecuteAsync(DraftPipelineContext context, CancellationToken ct)
    {
        var contract = context.Contract!;
        var vars = context.PromptVariables;
        if (contract.ContinuitySourcePolicy == ChapterContract.BlankFirstChapter)
        {
            // Fail closed if another step ever seeds continuity evidence despite the boundary.
            string[] disallowed = ["previous_chapter_tail", "recent_summaries", "novel_context"];
            if (contract.ContinuationSource is not null ||
                disallowed.Any(key => HasValue(vars, key) || HasValue(context.OriginalEvidence, key)))
            {
                const string reason = "检测到空白首章不允许的旧承接来源，未生成写手输入。";
                context.Trace?.MaterialNotes.Add(reason);
                context.ShouldAbort = true;
                context.FailureCode = "CONTINUITY_SOURCE_POLICY_VIOLATION";
                context.AbortReason = reason;
                context.State = DraftState.Failed;
                return false;
            }
        }

        // ── 从 Contract 填充场景级变量 ──
        vars.TryAdd("scene_goal", contract.SceneGoal ?? string.Empty);
        vars.TryAdd("plan_summary", contract.PlanSummary ?? string.Empty);
        vars.TryAdd("must_include_points", string.Join("\n", contract.MustIncludePoints.Select((point, i) => $"{i + 1}. {AuthorRequirement.ForWriter(point)}")));
        vars.TryAdd("conflict", contract.Conflict ?? string.Empty);
        vars.TryAdd("emotion_curve", contract.EmotionCurve ?? string.Empty);
        vars.TryAdd("chapter_boundary", contract.BoundaryInstruction ?? string.Empty);
        vars.TryAdd("reserved_future_beats", string.Empty); // RE S0-1: 已移除

        // ── 参考文本 ──
        vars.TryAdd("reference_text", contract.ReferenceText ?? string.Empty);
        vars.TryAdd("reference_focus", BuildReferenceFocusText(contract.ReferenceFocus));
        vars.TryAdd("reference_strength", BuildReferenceStrengthText(contract.ReferenceStrength));

        // ── 创作引导上下文 ──
        if (!string.IsNullOrWhiteSpace(contract.CreativeContext))
            vars.TryAdd("creative_context", contract.CreativeContext);

        // ── 文风 ──
        var styleProfile = context.UsesApprovedWriterInputs ? null
            : await _styleProfileRepo.GetByProjectAsync(contract.ProjectId, ct);
        if (styleProfile is not null)
            vars.TryAdd("style_requirement", FormatStyleRequirement(styleProfile));

        // ── 确保所有变量键都有默认值（防止模板中 {{var}} 未替换） ──
        EnsureDefaults(vars);
        BuildViews(context, vars);

        // ── 加载模板 + 渲染 ──
        var template = await _templateProvider.GetTemplateAsync("drafting", "scene-v1", ct);
        if (contract.ContinuitySourcePolicy == ChapterContract.ApprovedCh2Predecessor)
        {
            // Insert the already verified text as a literal after template replacement, not as
            // a value on which later replacements could rewrite literal {{...}} in the draft.
            var marker = "APPROVED_PREDECESSOR_" + Guid.NewGuid().ToString("N");
            var literal = new Dictionary<string, string>(vars, StringComparer.OrdinalIgnoreCase)
                { ["previous_chapter_tail"] = marker };
            var system = _renderer.RenderSystemPrompt(template, literal);
            var user = _renderer.RenderUserPrompt(template, literal);
            var index = user.IndexOf(marker, StringComparison.Ordinal);
            if (context.ApprovedCh2PredecessorText is not { Length: > 0 } source ||
                source.Contains(marker, StringComparison.Ordinal) || index < 0 ||
                user.LastIndexOf(marker, StringComparison.Ordinal) != index ||
                system.Contains(marker, StringComparison.Ordinal))
            {
                context.ShouldAbort = true;
                context.State = DraftState.Failed;
                context.FailureCode = "SELECTED_PREDECESSOR_TEMPLATE_MISMATCH";
                return false;
            }
            context.RenderedSystemPrompt = system;
            context.RenderedUserPrompt = user[..index] + source + user[(index + marker.Length)..];
        }
        else
        {
            context.RenderedSystemPrompt = _renderer.RenderSystemPrompt(template, vars);
            context.RenderedUserPrompt = _renderer.RenderUserPrompt(template, vars);
        }
        context.WriterInputTokens = _tokenCounter.CountTokens(context.RenderedSystemPrompt)
            + _tokenCounter.CountTokens(context.RenderedUserPrompt);
        if (context.Trace is { } trace)
        {
            string[] templateSections = [template.System, template.Instruction, template.Context, template.OutputFormat];
            var templateText = string.Join("\n", templateSections);
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(templateText)));
            var fields = vars.Select(variable => new ChapterDraftPromptField(
                variable.Key, !string.IsNullOrWhiteSpace(variable.Value),
                templateText.Contains($"{{{{{variable.Key}}}}}", StringComparison.Ordinal))).ToList();
            trace.WriterInput = new(template.Name, template.Version, hash, context.RenderedSystemPrompt,
                context.RenderedUserPrompt, fields, context.WriterInputTokens, context.Budget?.AvailableForPrompt);
        }
        if (context.Budget is { } budget && context.WriterInputTokens > budget.AvailableForPrompt)
        {
            context.ShouldAbort = true;
            context.FailureCode = "INPUT_TOO_LARGE";
            context.AbortReason = "本章资料超出生成预算，请缩小引用材料或拆分本章后重试。";
            context.State = DraftState.Failed;
            return false;
        }

        context.State = DraftState.Generating;

        _logger.LogDebug("Prompt 渲染完成 | vars={VarCount}, sysLen={SysLen}, userLen={UserLen}",
            vars.Count, context.RenderedSystemPrompt.Length, context.RenderedUserPrompt.Length);
        return true;
    }

    private static bool HasValue(Dictionary<string, string> vars, string key) =>
        vars.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value);

    private static void EnsureDefaults(Dictionary<string, string> vars)
    {
        string[] allKeys =
        [
            "project_summary", "outline_summary", "recent_summaries",
            "character_cards", "world_rules", "style_requirement",
            "scene_goal", "plan_summary", "must_include_points", "narrative_perspective",
            "conflict", "emotion_curve", "chapter_boundary",
            "reserved_future_beats", "novel_context", "reference_text",
            "reference_focus", "reference_strength", "timeline_events",
            "character_states", "recent_soft_states", "immutable_facts",
            "generation_mode_header", "novel_ending", "novel_character_end_states",
            "novel_style_summary", "branch_context", "divergence_policy",
            "active_plot_threads", "previous_chapter_tail"
        ];
        foreach (var key in allKeys)
            vars.TryAdd(key, string.Empty);
    }

    private static void BuildViews(DraftPipelineContext context, Dictionary<string, string> variables)
    {
        var contract = context.Contract!;
        var background = BuildReviewContext(variables);
        var constraints = string.Join("\n", context.ReviewOnlyConstraints);
        if (contract.GenerationMode != GenerationMode.Original && contract.Disclosures is null)
        {
            context.RepairContext = background;
            context.ReviewContext = string.IsNullOrEmpty(constraints) ? background
                : $"{background}\n\n### 角色行为限制（仅评审核对）\n{constraints}";
            return;
        }

        var timeline = variables["timeline_events"];
        // Start with a closed set. New prompt variables must be reviewed before entering either writing path.
        string[] permitted = ["previous_chapter_tail", "narrative_perspective", "style_requirement",
            "scene_goal", "plan_summary", "must_include_points", "conflict", "emotion_curve",
            "chapter_boundary", "generation_mode_header"];
        foreach (var key in variables.Keys.ToArray())
            if (!permitted.Contains(key, StringComparer.OrdinalIgnoreCase))
                variables[key] = string.Empty;

        if (contract.Disclosures is not { } limits)
        {
            foreach (var (field, value) in context.OriginalEvidence)
                variables[field] = value;
            variables["timeline_events"] = timeline;
            variables["reference_text"] = contract.ReferenceText ?? string.Empty;
            variables["reference_focus"] = BuildReferenceFocusText(contract.ReferenceFocus);
            variables["reference_strength"] = BuildReferenceStrengthText(contract.ReferenceStrength);
            variables["chapter_boundary"] += "\n服从本章明确要求与例外。不得由在场推断相识、由现象断定原因，或自行补全规则解法。";
            context.RepairContext = BuildReviewContext(variables);
            context.ReviewContext = $"""
                ## 原创章节核对资料（disclosure-v2）
                以本章明确计划和已发生的正文为准。背景设定、旧卡、强制规则和待回收伏笔用于检查矛盾，
                不表示角色知情、允许说出、读者已知或必须在本章解释。未验证摘要不可推翻正文。
                {background}
                {constraints}

                ## 写作侧采用的前文引文
                正文中的否定、推测和说话人必须保留。若原文与设定冲突，指出冲突，不得要求写手按未揭示设定补写答案。
                {variables["recent_summaries"]}
                {variables["character_states"]}
                {variables["immutable_facts"]}
                """;
            RecordVisibility(context, "原创章节自动隔离已启用。全书简介、大纲、旧卡、世界规则和伏笔仅供评审。请核对章计划中的必要限制。");
            return;
        }

        var expressions = string.Join("\n", limits.Select((r, index) =>
            $"{index + 1}. 【{r.Actor}】允许的言行及限制：{r.Expression}；读者最多可知：{r.ReaderLimit}"));
        variables["character_cards"] = $"第 {contract.ChapterNumber} 章作者确认的边界，未授权的因果和身份不得补全。\n{expressions}";
        var knowledge = string.Join("\n", limits.Select((r, index) =>
            $"{index + 1}. 【{r.Actor}】知情情况：{r.Knowledge}"));
        context.RepairContext = BuildReviewContext(variables);
        context.ReviewContext = $"""
            ## 仅供比对的资料（disclosure-v1）
            下列背景可能包含未来答案、混合设定和未确认推测。不得据此认定角色已经知情、可以说出或本章必须揭示。
            {background}
            {constraints}

            ## 作者本章明确边界
            {expressions}
            {knowledge}
            知道不等于能说。逐项核对说话人、行为、发生时点和读者能得出的结论，以作者本章明确例外为准。
            """;
        RecordVisibility(context, "本章信息边界 v1 已启用。角色旧卡、强制规则、简介、大纲、摘要和伏笔仅供评审。请核对本章允许的表现。");
    }

    private static void RecordVisibility(DraftPipelineContext context, string note)
    {
        if (context.Trace is not { } trace) return;
        trace.MaterialNotes.Add(note);
        for (var i = 0; i < trace.Materials.Count; i++)
        {
            var material = trace.Materials[i];
            if (material.PromptField is not { } field || context.OriginalFactIds.Contains(material.Id)) continue;
            trace.Materials[i] = material with { PromptField = null, Reason = field == "recent_soft_states"
                ? "待确认状态未采用" : "仅供评审核对，未发给写手或局部修复" };
        }
    }

    private static string BuildReviewContext(Dictionary<string, string> variables)
    {
        (string Key, string Heading)[] sections =
        [
            ("previous_chapter_tail", "上一章正文证据"),
            ("project_summary", "项目设定与简介"),
            ("outline_summary", "当前大纲方向"),
            ("recent_summaries", "近期已写情节"),
            ("timeline_events", "已发生事件"),
            ("character_states", "已锁定的人物与世界状态"),
            ("immutable_facts", "不可改写的事实"),
            ("character_cards", "角色"),
            ("world_rules", "世界规则"),
            ("active_plot_threads", "伏笔及回收边界"),
            ("narrative_perspective", "叙述视角"),
            ("style_requirement", "文风要求"),
            ("novel_ending", "原著承接依据"),
            ("novel_character_end_states", "原著人物状态"),
            ("divergence_policy", "原著偏离策略"),
        ];
        return string.Join("\n\n", sections
            .Where(section => !string.IsNullOrWhiteSpace(variables[section.Key]))
            .Select(section => $"### {section.Heading}\n{variables[section.Key]}"));
    }

    private static string FormatStyleRequirement(Domain.Entities.StyleProfile? profile)
    {
        if (profile is null) return string.Empty;
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(profile.Tone)) parts.Add($"语调：{profile.Tone}");
        if (!string.IsNullOrWhiteSpace(profile.SentenceLengthPreference)) parts.Add($"句式：{profile.SentenceLengthPreference}");
        if (!string.IsNullOrWhiteSpace(profile.DialogueRatio)) parts.Add($"对话比例：{profile.DialogueRatio}");
        if (!string.IsNullOrWhiteSpace(profile.DescriptionDensity)) parts.Add($"描写密度：{profile.DescriptionDensity}");
        if (!string.IsNullOrWhiteSpace(profile.ForbiddenExpressions)) parts.Add($"禁用表达：{profile.ForbiddenExpressions}");
        return parts.Count > 0 ? string.Join("；", parts) : string.Empty;
    }

    private static string BuildReferenceFocusText(string? value) => value switch
    {
        "Emotion" => "主要参考情绪氛围，例如紧张、暧昧、压抑、悲伤或释然的推进方式。",
        "Dialogue" => "主要参考对话方式，例如句子长短、停顿、含蓄程度、攻防节奏和人物回应方式。",
        "NarrativeRhythm" => "主要参考叙事节奏，例如铺垫、转场、悬念释放和段落推进速度。",
        "StyleTexture" => "主要参考文风质感，例如描写密度、句式倾向、画面感和语言颗粒度。",
        "SceneStructure" => "主要参考场景结构，例如开场、推进、转折、收束的组织方式。",
        "InteractionTension" => "主要参考人物互动张力，例如关系拉扯、潜台词、试探与情绪变化。",
        _ => string.Empty
    };

    private static string BuildReferenceStrengthText(string? value) => value switch
    {
        "Low" => "轻度参考：只吸收大方向，优先遵循本章大纲与项目事实。",
        "High" => "强参考：明显吸收所选参考维度，但仍不得复述、改写或照搬片段内容。",
        "Medium" => "中度参考：在所选维度上适当靠近参考片段，同时保持本项目原有设定和剧情。",
        _ => string.Empty
    };
}
