using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using MuseSpace.Application.Abstractions.Llm;
using MuseSpace.Application.Drafting.Pipeline;

namespace MuseSpace.Infrastructure.Drafting.Steps;

/// <summary>
/// RE S2-6 (Order=50): 调用 LLM 生成草稿，解析 JSON 输出。
/// </summary>
public sealed partial class LlmGenerateStep : IDraftPipelineStep
{
    public string Name => "LlmGenerate";
    public int Order => 50;

    private readonly ILlmClient _llmClient;
    private readonly ILogger<LlmGenerateStep> _logger;

    public LlmGenerateStep(ILlmClient llmClient, ILogger<LlmGenerateStep> logger)
    {
        _llmClient = llmClient;
        _logger = logger;
    }

    public async Task<bool> ExecuteAsync(DraftPipelineContext context, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(context.RenderedSystemPrompt) ||
            string.IsNullOrWhiteSpace(context.RenderedUserPrompt))
        {
            context.ShouldAbort = true;
            context.FailureCode = "PROMPT_NOT_RENDERED";
            context.AbortReason = "Prompt 未渲染";
            context.State = DraftState.Failed;
            return false;
        }

        if (context.Trace is { } trace)
        {
            trace.WriterRequested = true;
            try
            {
                if (context.SaveTraceAsync is not null)
                    await context.SaveTraceAsync(ct);
            }
            catch
            {
                trace.WriterRequested = false;
                throw;
            }
        }
        var result = await _llmClient.ChatAsync(
            context.RenderedSystemPrompt, context.RenderedUserPrompt, ct);
        if (result.InputTokens > 0) context.WriterInputTokens = result.InputTokens;
        context.WriterOutputTokens = result.OutputTokens;
        if (context.Trace is { } responseTrace)
        {
            responseTrace.WriterResponded = true;
            responseTrace.WriterInputTokens = result.InputTokens;
            responseTrace.WriterOutputTokens = result.OutputTokens;
        }

        if (string.IsNullOrWhiteSpace(result.Content))
        {
            context.ShouldAbort = true;
            context.FailureCode = "MODEL_EMPTY";
            context.AbortReason = "LLM 返回空内容";
            context.State = DraftState.Failed;
            return false;
        }

        var (sceneText, summary) = TryExtractDraftOutput(result.Content);
        context.DraftText = sceneText;
        if (context.Trace is { } draftTrace)
            draftTrace.OriginalDraft = sceneText;
        context.DraftSummary = summary;
        context.State = DraftState.Validating;

        _logger.LogInformation("LLM 生成完成 | 正文长度={TextLen}, 有摘要={HasSummary}",
            sceneText.Length, summary is not null);
        return true;
    }

    /// <summary>
    /// 宽松 JSON 解析：提取 scene_text 和 summary。
    /// 与 SceneDraftSkill.TryExtractDraftOutput 保持一致。
    /// </summary>
    private static (string SceneText, string? Summary) TryExtractDraftOutput(string rawOutput)
    {
        try
        {
            var json = StripMarkdownCodeFence(rawOutput);
            using var doc = JsonDocument.Parse(json);

            string? sceneText = null;
            string? summary = null;

            if (doc.RootElement.TryGetProperty("scene_text", out var el))
                sceneText = el.GetString();
            if (doc.RootElement.TryGetProperty("summary", out var sumEl))
                summary = sumEl.GetString();

            if (!string.IsNullOrWhiteSpace(sceneText))
                return (sceneText, string.IsNullOrWhiteSpace(summary) ? null : summary.Trim());
        }
        catch (JsonException)
        {
            // 降级使用原始文本
        }
        return (rawOutput, null);
    }

    private static string StripMarkdownCodeFence(string text)
    {
        var trimmed = text.Trim();
        var match = CodeFenceRegex().Match(trimmed);
        return match.Success ? match.Groups[1].Value.Trim() : trimmed;
    }

    [GeneratedRegex(@"^```(?:json)?\s*\n([\s\S]*?)\n\s*```$", RegexOptions.Multiline)]
    private static partial Regex CodeFenceRegex();
}
