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
        核对小说草稿摘要是否准确反映当前正文。没有待核对摘要时，根据正文写一句话，填入 corrected。

        判断标准：
        1. 摘要提到的主要事件必须在草稿中实际发生过
        2. 摘要不能包含草稿中未出现的人物、地点或事件
        3. 区分人物看到的异常与实际完成的行动。不能把猜测、伏笔或计划写成已发生的事件

        4. 以最后一次移动之后的状态为准。离开后又返回时，摘要若停在离开或返回之前，修正最终位置、在场范围和人数。不能用早先的状态覆盖结尾。

        只输出 JSON，格式：
        {"accurate": true/false, "corrected": "如果不准确，输出修正后的一句话摘要；如果准确，留空字符串"}
        不要输出任何其他内容。
        """;

    private const int SampleHeadChars = 6000;
    private const int SampleTailChars = 2000;

    public DraftSummaryGrounder(ILlmClient llmClient, ILogger<DraftSummaryGrounder> logger)
    {
        _llmClient = llmClient;
        _logger = logger;
    }

    /// <summary>
    /// 根据最终草稿核对或创建摘要，无法验证时返回空值。
    /// </summary>
    public async Task<string?> GroundAsync(
        string draftText,
        string? llmSummary,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(draftText)) return null;

        var sample = BuildSample(draftText);

        var userPrompt = $"""
            ## 当前草稿正文
            {sample}

            ## 待核对摘要
            {llmSummary ?? "（无，请根据正文创建摘要）"}
            """;

        try
        {
            var result = await _llmClient.ChatAsync(SystemPrompt, userPrompt, ct);
            var content = result.Content.Trim();

            // 尝试解析 JSON
            var stripped = StripMarkdownCodeBlock(content);
            using var doc = JsonDocument.Parse(stripped);
            var root = doc.RootElement;

            if (root.TryGetProperty("accurate", out var accProp) && accProp.ValueKind == JsonValueKind.True
                && !string.IsNullOrWhiteSpace(llmSummary))
            {
                _logger.LogDebug("[SummaryGrounder] Summary is accurate");
                return llmSummary;
            }

            var corrected = root.TryGetProperty("corrected", out var corrProp) && corrProp.ValueKind == JsonValueKind.String
                ? corrProp.GetString()
                : null;

            if (!string.IsNullOrWhiteSpace(corrected))
            {
                _logger.LogDebug("[SummaryGrounder] Summary updated from the current draft");
                return corrected.Trim();
            }

            return null;
        }
        catch (Llm.ProtectedBlankPhysicalHoldException)
        {
            // No summary fallback: it would let Commit run on an unconfirmed metered task.
            throw;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[SummaryGrounder] Could not verify a summary for the current draft");
            return null;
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
