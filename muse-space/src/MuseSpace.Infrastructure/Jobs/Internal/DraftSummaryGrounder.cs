using System.Text.Json;
using Microsoft.Extensions.Logging;
using MuseSpace.Application.Abstractions.Llm;

namespace MuseSpace.Infrastructure.Jobs.Internal;

/// <summary>
/// RE S0-3: 对 LLM 自我总结的 DraftSummary 做事实性校验。
/// 防止 LLM 幻觉摘要污染后续章节的 RecentChapterSummaries 上下文。
/// </summary>
public sealed class DraftSummaryGrounder
{
    private readonly ILlmClient _llmClient;
    private readonly ILogger<DraftSummaryGrounder> _logger;

    private const string SystemPrompt = """
        你是一个摘要质量审查员。你的任务是判断一段小说草稿的"一句话摘要"是否准确反映了草稿的实际内容。

        判断标准：
        1. 摘要提到的主要事件必须在草稿中实际发生过
        2. 摘要不能包含草稿中未出现的人物、地点或事件
        3. 摘要不能遗漏草稿中最核心的事件

        只输出 JSON，格式：
        {"accurate": true/false, "corrected": "如果不准确，输出修正后的一句话摘要；如果准确，留空字符串"}
        不要输出任何其他内容。
        """;

    /// <summary>草稿采样长度（取前后各 750 字，覆盖核心内容同时节省 Token）</summary>
    private const int SampleHeadChars = 750;
    private const int SampleTailChars = 750;

    public DraftSummaryGrounder(ILlmClient llmClient, ILogger<DraftSummaryGrounder> logger)
    {
        _llmClient = llmClient;
        _logger = logger;
    }

    /// <summary>
    /// 校验 DraftSummary 是否与 DraftText 内容一致。不一致时返回修正后的摘要。
    /// </summary>
    public async Task<string> GroundAsync(
        string draftText,
        string llmSummary,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(draftText) || string.IsNullOrWhiteSpace(llmSummary))
            return llmSummary;

        var sample = BuildSample(draftText);

        var userPrompt = $"""
            ## 草稿内容（节选）
            {sample}

            ## LLM 生成的摘要
            {llmSummary}
            """;

        try
        {
            var result = await _llmClient.ChatAsync(SystemPrompt, userPrompt, ct);
            var content = result.Content.Trim();

            // 尝试解析 JSON
            var stripped = StripMarkdownCodeBlock(content);
            using var doc = JsonDocument.Parse(stripped);
            var root = doc.RootElement;

            var accurate = root.TryGetProperty("accurate", out var accProp) && accProp.GetBoolean();
            if (accurate)
            {
                _logger.LogDebug("[SummaryGrounder] Summary is accurate");
                return llmSummary;
            }

            var corrected = root.TryGetProperty("corrected", out var corrProp)
                ? corrProp.GetString()
                : null;

            if (!string.IsNullOrWhiteSpace(corrected))
            {
                _logger.LogInformation("[SummaryGrounder] Summary corrected: {Old} → {New}",
                    llmSummary[..Math.Min(80, llmSummary.Length)],
                    corrected[..Math.Min(80, corrected.Length)]);
                return corrected;
            }

            return llmSummary;
        }
        catch (JsonException)
        {
            _logger.LogWarning("[SummaryGrounder] Failed to parse JSON response, keeping original summary");
            return llmSummary;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[SummaryGrounder] Grounding failed, keeping original summary");
            return llmSummary;
        }
    }

    private static string BuildSample(string draftText)
    {
        if (draftText.Length <= SampleHeadChars + SampleTailChars)
            return draftText;

        var head = draftText[..SampleHeadChars];
        var tail = draftText[^SampleTailChars..];
        return head + "\n\n…（中间省略）…\n\n" + tail;
    }

    private static string StripMarkdownCodeBlock(string text)
    {
        text = text.Trim();
        if (text.StartsWith("```"))
        {
            var firstNewline = text.IndexOf('\n');
            if (firstNewline > 0)
                text = text[(firstNewline + 1)..];
        }
        if (text.EndsWith("```"))
            text = text[..^3];
        return text.Trim();
    }
}
