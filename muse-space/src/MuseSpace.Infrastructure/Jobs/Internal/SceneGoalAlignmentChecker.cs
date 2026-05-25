using Microsoft.Extensions.Logging;
using MuseSpace.Application.Abstractions.Llm;

namespace MuseSpace.Infrastructure.Jobs.Internal;

/// <summary>
/// 第2层防御：AI 驱动的语义对齐验证。
/// RE S2-10: 已被 Pipeline 的 SemanticJudge + SemanticJudgeStep 取代。
/// </summary>
[Obsolete("RE S2-10: 使用 SemanticJudge + SemanticJudgeStep 替代")]
public sealed class SceneGoalAlignmentChecker
{
    private readonly ILlmClient _llmClient;
    private readonly ILogger<SceneGoalAlignmentChecker> _logger;

    private const string SystemPrompt = """
        你是一个草稿质量验收员。你的任务是判断一段小说草稿是否与给定的"场景目标"描述基本一致。

        判断标准（宽松模式，有明显偏差才判 FAIL）：
        1. 草稿主要发生地点与场景目标描述的地点大体吻合（轻微移动/过渡场景可以接受）
        2. 草稿中的主要事件类型与场景目标不存在根本性冲突（细节差异不算偏离）
        3. 主角的核心状态与场景目标描述一致（非核心状态细节不必完全吻合）

        注意：草稿是创意写作，允许补充细节、增加配角、延展对话，只要没有明显跑题即为 PASS。

        只输出 JSON，格式：
        {"pass": true/false, "reason": "一句话说明偏离原因（pass时为空字符串）"}
        不要输出任何其他内容。
        """;

    public SceneGoalAlignmentChecker(ILlmClient llmClient, ILogger<SceneGoalAlignmentChecker> logger)
    {
        _llmClient = llmClient;
        _logger = logger;
    }

    /// <summary>
    /// 检查草稿是否与 SceneGoal 语义对齐。
    /// </summary>
    /// <returns>对齐结果：pass=true 表示草稿与目标一致。</returns>
    public async Task<AlignmentResult> CheckAsync(
        string sceneGoal,
        string draftText,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(sceneGoal) || string.IsNullOrWhiteSpace(draftText))
            return AlignmentResult.Passed;

        // 截取草稿前500字进行检测（节省 token，前部通常足以判断场景/地点偏离）
        var draftPreview = draftText.Length > 500 ? draftText[..500] : draftText;

        var userPrompt = $"""
            ## 场景目标
            {sceneGoal}
            
            ## 草稿（前500字）
            {draftPreview}
            """;

        try
        {
            var result = await _llmClient.ChatAsync(SystemPrompt, userPrompt, ct);
            var content = result.Content.Trim();

            // 解析 JSON 响应
            if (content.Contains("\"pass\"") || content.Contains("\"pass\":"))
            {
                var passMatch = content.Contains("true", StringComparison.OrdinalIgnoreCase);
                var reason = ExtractReason(content);

                if (!passMatch)
                {
                    _logger.LogWarning(
                        "[AlignmentCheck] FAIL: {Reason}",
                        reason);
                    return new AlignmentResult(false, reason);
                }

                return AlignmentResult.Passed;
            }

            // 无法解析时，默认通过（避免误杀）
            _logger.LogWarning("[AlignmentCheck] Unparseable response: {Response}", content[..Math.Min(200, content.Length)]);
            return AlignmentResult.Passed;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[AlignmentCheck] LLM call failed, defaulting to pass");
            return AlignmentResult.Passed;
        }
    }

    private static string ExtractReason(string json)
    {
        // 简单提取 "reason": "..." 的值
        var reasonIdx = json.IndexOf("\"reason\"", StringComparison.Ordinal);
        if (reasonIdx < 0) return "语义偏离";

        var colonIdx = json.IndexOf(':', reasonIdx + 8);
        if (colonIdx < 0) return "语义偏离";

        var quoteStart = json.IndexOf('"', colonIdx + 1);
        if (quoteStart < 0) return "语义偏离";

        var quoteEnd = json.IndexOf('"', quoteStart + 1);
        if (quoteEnd < 0) return "语义偏离";

        var reason = json[(quoteStart + 1)..quoteEnd];
        return string.IsNullOrWhiteSpace(reason) ? "语义偏离" : reason;
    }
}

public sealed record AlignmentResult(bool Pass, string Reason)
{
    public static AlignmentResult Passed => new(true, string.Empty);
}
