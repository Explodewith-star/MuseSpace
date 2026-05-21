using System.Diagnostics;
using System.Text.Json;
using MuseSpace.Application.Abstractions.Llm;
using MuseSpace.Application.Abstractions.Prompt;
using MuseSpace.Application.Abstractions.Skills;
using MuseSpace.Application.Abstractions.Story;

namespace MuseSpace.Application.Services.Drafting;

/// <summary>
/// 草稿修改 Skill，TaskType = "draft-revision"。
/// 在现有草稿基础上，依据用户修改指令和可选焦点段落重写，输出完整修改后草稿。
/// </summary>
public sealed class DraftRevisionSkill : ISkill
{
    private readonly ILlmClient _llmClient;
    private readonly IPromptTemplateProvider _promptProvider;
    private readonly IPromptTemplateRenderer _promptRenderer;
    private readonly IStoryContextBuilder _contextBuilder;

    public string Name => "DraftRevision";
    public string TaskType => "draft-revision";

    public DraftRevisionSkill(
        ILlmClient llmClient,
        IPromptTemplateProvider promptProvider,
        IPromptTemplateRenderer promptRenderer,
        IStoryContextBuilder contextBuilder)
    {
        _llmClient = llmClient;
        _promptProvider = promptProvider;
        _promptRenderer = promptRenderer;
        _contextBuilder = contextBuilder;
    }

    public async Task<SkillResult> ExecuteAsync(SkillRequest request, CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();

        try
        {
            // 1. Build story context (characters, world rules, facts etc.)
            var contextRequest = new StoryContextRequest
            {
                StoryProjectId = request.StoryProjectId,
                ChapterId = TryParseGuid(request.Parameters.GetValueOrDefault("ChapterId")),
                OutlineId = TryParseGuid(request.Parameters.GetValueOrDefault("OutlineId")),
                InvolvedCharacterIds = ParseGuidList(request.Parameters.GetValueOrDefault("InvolvedCharacterIds")),
                SceneGoal = request.Parameters.GetValueOrDefault("SceneGoal", string.Empty),
                Conflict = request.Parameters.GetValueOrDefault("Conflict"),
                EmotionCurve = request.Parameters.GetValueOrDefault("EmotionCurve"),
                IncludeNovelContext = false,
            };
            var storyContext = await _contextBuilder.BuildAsync(contextRequest, cancellationToken);

            // 2. Load revision prompt template
            var template = await _promptProvider.GetTemplateAsync("drafting", "revision-v1", cancellationToken);

            // 3. Build variables
            var originalDraft = request.Parameters.GetValueOrDefault("OriginalDraft", string.Empty);
            var revisionInstruction = request.Parameters.GetValueOrDefault("RevisionInstruction", string.Empty);
            var selectedPassage = request.Parameters.GetValueOrDefault("SelectedPassage", string.Empty);

            var selectedPassageSection = string.IsNullOrWhiteSpace(selectedPassage)
                ? string.Empty
                : $"**焦点段落（需要重点修改的原文段落）：**\n\n{selectedPassage}";

            var variables = new Dictionary<string, string>
            {
                ["project_summary"] = storyContext.ProjectSummary ?? string.Empty,
                ["outline_summary"] = storyContext.OutlineSummary ?? string.Empty,
                ["character_cards"] = string.Join("\n", storyContext.InvolvedCharacterCards),
                ["world_rules"] = string.Join("\n", storyContext.WorldRules),
                ["character_states"] = storyContext.CharacterStateFacts.Count > 0
                    ? string.Join("\n", storyContext.CharacterStateFacts)
                    : string.Empty,
                ["recent_soft_states"] = storyContext.RecentSoftStateFacts.Count > 0
                    ? string.Join("\n", storyContext.RecentSoftStateFacts)
                    : string.Empty,
                ["immutable_facts"] = storyContext.ImmutableFacts.Count > 0
                    ? string.Join("\n", storyContext.ImmutableFacts)
                    : string.Empty,
                ["style_requirement"] = storyContext.StyleRequirement ?? string.Empty,
                ["scene_goal"] = storyContext.SceneGoal,
                ["conflict"] = storyContext.Conflict ?? string.Empty,
                ["emotion_curve"] = storyContext.EmotionCurve ?? string.Empty,
                ["original_draft"] = originalDraft,
                ["revision_instruction"] = revisionInstruction,
                ["selected_passage_section"] = selectedPassageSection,
            };

            // 4. Render prompts
            var systemPrompt = _promptRenderer.RenderSystemPrompt(template, variables);
            var userPrompt = _promptRenderer.RenderUserPrompt(template, variables);

            // 5. Call LLM
            var llmResult = await _llmClient.ChatAsync(systemPrompt, userPrompt, cancellationToken);

            // 6. Parse output (same JSON format as SceneDraftSkill)
            var parsedOutput = TryExtractSceneText(llmResult.Content);

            stopwatch.Stop();

            var renderedPrompt =
                "===== SYSTEM =====\n" + systemPrompt +
                "\n\n===== USER =====\n" + userPrompt;

            return new SkillResult
            {
                Success = true,
                Output = parsedOutput,
                SkillName = Name,
                PromptVersion = template.Version,
                DurationMs = stopwatch.ElapsedMilliseconds,
                InputTokens = llmResult.InputTokens,
                OutputTokens = llmResult.OutputTokens,
                RenderedPrompt = renderedPrompt,
            };
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            return new SkillResult
            {
                Success = false,
                Output = string.Empty,
                ErrorMessage = ex.Message,
                SkillName = Name,
                DurationMs = stopwatch.ElapsedMilliseconds
            };
        }
    }

    private static string TryExtractSceneText(string rawOutput)
    {
        try
        {
            var json = StripMarkdownCodeFence(rawOutput);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("scene_text", out var sceneText))
            {
                var text = sceneText.GetString();
                if (!string.IsNullOrWhiteSpace(text))
                    return text;
            }
        }
        catch (JsonException) { }

        return rawOutput;
    }

    private static string StripMarkdownCodeFence(string raw)
    {
        var trimmed = raw.Trim();
        if (trimmed.StartsWith("```"))
        {
            var firstNewline = trimmed.IndexOf('\n');
            if (firstNewline > 0)
                trimmed = trimmed[(firstNewline + 1)..];
            if (trimmed.EndsWith("```"))
                trimmed = trimmed[..^3].TrimEnd();
        }
        return trimmed;
    }

    private static Guid? TryParseGuid(string? raw)
        => Guid.TryParse(raw, out var g) ? g : null;

    private static List<Guid>? ParseGuidList(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var ids = raw
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(item => Guid.TryParse(item, out var id) ? id : Guid.Empty)
            .Where(id => id != Guid.Empty)
            .Distinct()
            .ToList();
        return ids.Count > 0 ? ids : null;
    }
}
