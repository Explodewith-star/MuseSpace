using Microsoft.Extensions.Logging;
using MuseSpace.Application.Abstractions.Prompt;
using MuseSpace.Application.Abstractions.Repositories;
using MuseSpace.Application.Drafting.Pipeline;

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
    private readonly ILogger<PromptCompileStep> _logger;

    public PromptCompileStep(
        IPromptTemplateProvider templateProvider,
        IPromptTemplateRenderer renderer,
        IStyleProfileRepository styleProfileRepo,
        ILogger<PromptCompileStep> logger)
    {
        _templateProvider = templateProvider;
        _renderer = renderer;
        _styleProfileRepo = styleProfileRepo;
        _logger = logger;
    }

    public async Task<bool> ExecuteAsync(DraftPipelineContext context, CancellationToken ct)
    {
        var contract = context.Contract!;
        var vars = context.PromptVariables;

        // ── 从 Contract 填充场景级变量 ──
        vars.TryAdd("scene_goal", contract.SceneGoal ?? string.Empty);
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
        var styleProfile = await _styleProfileRepo.GetByProjectAsync(contract.ProjectId, ct);
        if (styleProfile is not null)
            vars.TryAdd("style_requirement", FormatStyleRequirement(styleProfile));

        // ── 确保所有变量键都有默认值（防止模板中 {{var}} 未替换） ──
        EnsureDefaults(vars);

        // ── 加载模板 + 渲染 ──
        var template = await _templateProvider.GetTemplateAsync("drafting", "scene-v1", ct);
        context.RenderedSystemPrompt = _renderer.RenderSystemPrompt(template, vars);
        context.RenderedUserPrompt = _renderer.RenderUserPrompt(template, vars);
        context.State = DraftState.Generating;

        _logger.LogDebug("Prompt 渲染完成 | vars={VarCount}, sysLen={SysLen}, userLen={UserLen}",
            vars.Count, context.RenderedSystemPrompt.Length, context.RenderedUserPrompt.Length);
        return true;
    }

    private static void EnsureDefaults(Dictionary<string, string> vars)
    {
        string[] allKeys =
        [
            "project_summary", "outline_summary", "recent_summaries",
            "character_cards", "world_rules", "style_requirement",
            "scene_goal", "conflict", "emotion_curve", "chapter_boundary",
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
