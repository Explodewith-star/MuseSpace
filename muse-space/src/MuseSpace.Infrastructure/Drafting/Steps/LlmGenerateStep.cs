using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using MuseSpace.Application.Abstractions.Llm;
using MuseSpace.Application.Drafting.Pipeline;
using MuseSpace.Contracts.Chapters;
using MuseSpace.Infrastructure.Llm;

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

        var rolePolicy=context.Contract?.IdentityPolicy is {Version:2} policy?policy:null;
        if(rolePolicy is not null && (!LocalIdentityPolicyPin.RoleWriterAllowed(context.Contract!.ProjectId,context.Contract.OutlineId,context.Contract.ChapterId,context.Contract.ChapterNumber,context.Contract.ContinuitySourcePolicy)||context.OpeningScene is not null||context.UsesApprovedWriterInputs||
            context.RecoveryWriterInstruction is not null||context.Trace is null||context.SaveTraceAsync is null))
        {
            context.ShouldAbort=true;context.FailureCode="ROLE_PROTOCOL_SCOPE_HOLD";context.State=DraftState.Failed;return false;
        }
        if (context.Trace is { } trace)
        {
            if(rolePolicy is not null)trace.OriginalWriterProtocol=ChapterRoleTokenProtocol.Version;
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
        using var phase = MuseSpace.Infrastructure.Llm.LocalDotPhases.Stage("LlmGenerate");
        // Native one-shot response becomes durable before the transport marks its receipt consumed or cleans the mailbox.
        using var beforeConsume = LocalDotPhases.BeforeWriterConsume(async (raw, token) =>
        {
            if(context.Trace is not { } replyTrace||context.SaveTraceAsync is null)throw new LocalDotHoldException();
            replyTrace.WriterResponded=true;
            replyTrace.OriginalWriterReply=raw;
            replyTrace.OriginalWriterReplySha256=ChapterIdentityPolicy.SHA(raw);
            await context.SaveTraceAsync(token);
        });
        var result = await _llmClient.WriteDraftAsync(
            context.RenderedSystemPrompt, context.RenderedUserPrompt, ct);
        if (result.InputTokens > 0) context.WriterInputTokens = result.InputTokens;
        context.WriterOutputTokens = result.OutputTokens;
        if (context.Trace is { } responseTrace)
        {
            responseTrace.WriterResponded = true;
            responseTrace.OriginalWriterReply = result.Content ?? "";
            responseTrace.OriginalWriterReplySha256 = MuseSpace.Contracts.Chapters.ChapterIdentityPolicy.SHA(responseTrace.OriginalWriterReply);
            if(context.SaveTraceAsync is not null) await context.SaveTraceAsync(ct);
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

        string? sceneText,summary;
        if(rolePolicy is not null)
        {
            var parsed=ChapterRoleTokenProtocol.Render(result.Content,rolePolicy);
            // The complete writer reply is already durable. Preserve any unambiguous exact JSON
            // scene slice even if the new protocol rejects it. Do not render partially or rewrite prose.
            if(parsed.StructuredBody is { } structured)
            {
                context.Trace!.OriginalStructuredBody=structured;
                context.Trace.OriginalStructuredBodySha256=ChapterIdentityPolicy.SHA(structured);
                await context.SaveTraceAsync!(ct);
            }
            if(!parsed.Valid)
            {
                context.ShouldAbort=true;context.FailureCode="ROLE_PROTOCOL_HOLD";
                context.AbortReason=parsed.Error;context.Trace!.StructuralIssues.Add(parsed.Error??"ROLE_ENVELOPE_INVALID");
                context.State=DraftState.Failed;return false;
            }
            (sceneText,summary)=(parsed.SceneText,parsed.Summary);
        }
        else (sceneText,summary)=TryExtractDraftOutput(result.Content, context.OpeningScene is not null);
        if (context.OpeningScene is { } first && sceneText is not null)
        {
            var second = sceneText.Trim();
            sceneText = second.Contains(first, StringComparison.Ordinal) || first.EndsWith(second, StringComparison.Ordinal)
                ? null : first + "\n\n" + second;
        }
        if (sceneText is null)
        {
            context.ShouldAbort = true;
            context.FailureCode = "MODEL_FORMAT";
            context.AbortReason = "模型返回的正文格式损坏或缺少正文，未进入评审，当前草稿未变。请重试生成。";
            context.State = DraftState.Failed;
            return false;
        }
        context.DraftText = sceneText;
        if (context.Trace is { } draftTrace)
            {
            draftTrace.OriginalDraft = sceneText;
            draftTrace.OriginalDraftSha256 = MuseSpace.Contracts.Chapters.ChapterIdentityPolicy.SHA(sceneText);
            if(rolePolicy is not null)
            {
                draftTrace.OriginalRenderedDraftSha256=draftTrace.OriginalDraftSha256;
                draftTrace.OriginalRenderedSummary=summary;
                draftTrace.OriginalRenderedSummarySha256=ChapterIdentityPolicy.SHA(summary!);
            }
            if(context.SaveTraceAsync is not null) await context.SaveTraceAsync(ct);
        }
        context.DraftSummary = summary;
        context.State = DraftState.Validating;

        _logger.LogInformation("LLM 生成完成 | 正文长度={TextLen}, 有摘要={HasSummary}",
            sceneText.Length, summary is not null);
        return true;
    }

    // Accept bare prose from legacy writers. Never treat a broken envelope (including
    // summary and character metadata) as a chapter or feed it into review and repair.
    private static (string? SceneText, string? Summary) TryExtractDraftOutput(string rawOutput, bool requireJson)
    {
        var json = StripMarkdownCodeFence(rawOutput);
        var fenced = rawOutput.TrimStart().StartsWith("```json", StringComparison.OrdinalIgnoreCase)
            || rawOutput.TrimStart().StartsWith("~~~json", StringComparison.OrdinalIgnoreCase);
        if (!requireJson && !fenced && !json.StartsWith('{') && !json.StartsWith("[{", StringComparison.Ordinal)
            && !json.Contains("\"scene_text\"", StringComparison.Ordinal))
            return (rawOutput, null);

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("scene_text", out var scene) || scene.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(scene.GetString()))
                return (null, null);

            var summary = root.TryGetProperty("summary", out var item) && item.ValueKind == JsonValueKind.String
                ? item.GetString()?.Trim() : null;
            return (scene.GetString(), string.IsNullOrEmpty(summary) ? null : summary);
        }
        catch (JsonException)
        {
            return (null, null);
        }
    }

    private static string StripMarkdownCodeFence(string text)
    {
        var trimmed = text.Trim();
        var match = CodeFenceRegex().Match(trimmed);
        return match.Success ? match.Groups[1].Value.Trim() : trimmed;
    }

    [GeneratedRegex(@"^```(?:json)?\s*\n([\s\S]*?)\n\s*```$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CodeFenceRegex();
}
