using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using MuseSpace.Infrastructure.Llm.Models;

namespace MuseSpace.Infrastructure.Llm;

/// <summary>
/// SSE 流读取结果，包含拼接内容和 Token 用量。
/// </summary>
internal sealed class SseReadResult
{
    public string Content { get; init; } = string.Empty;
    public int PromptTokens { get; init; }
    public int CompletionTokens { get; init; }
}

/// <summary>
/// 读取 OpenAI 兼容 SSE 流。
/// - <see cref="ReadAsync"/>：将所有 delta.content 拼接为完整字符串后返回（现有逻辑，用于 AgentRunner）。
/// - <see cref="StreamTokensAsync"/>：逐 token yield，用于创作引导 Agent 的实时打字效果（SSE 透传）。
/// </summary>
internal static class SseStreamReader
{
    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    /// <summary>读取完整流并返回拼接结果（现有逻辑，不修改）。</summary>
    public static async Task<SseReadResult> ReadAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        var sb = new StringBuilder();
        ChatCompletionUsage? usage = null;

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        while (!cancellationToken.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(cancellationToken);
            if (line is null) break;

            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;

            var json = line["data:".Length..].Trim();
            if (json == "[DONE]") break;
            if (string.IsNullOrEmpty(json)) continue;

            ChatCompletionStreamChunk? chunk;
            try
            {
                chunk = JsonSerializer.Deserialize<ChatCompletionStreamChunk>(json, _jsonOptions);
            }
            catch (JsonException)
            {
                continue;
            }

            var content = chunk?.Choices?.FirstOrDefault()?.Delta?.Content;
            if (!string.IsNullOrEmpty(content))
                sb.Append(content);

            if (chunk?.Usage is not null)
                usage = chunk.Usage;
        }

        return new SseReadResult
        {
            Content = sb.ToString(),
            PromptTokens = usage?.PromptTokens ?? 0,
            CompletionTokens = usage?.CompletionTokens ?? 0
        };
    }

    /// <summary>
    /// 逐 token yield SSE 流内容。
    /// 调用方通过 <c>await foreach</c> 实时消费每个 token，从而实现透传给前端的打字效果。
    /// </summary>
    public static async IAsyncEnumerable<string> StreamTokensAsync(
        HttpResponseMessage response,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        while (!cancellationToken.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(cancellationToken);
            if (line is null) break;

            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;

            var json = line["data:".Length..].Trim();
            if (json == "[DONE]") break;
            if (string.IsNullOrEmpty(json)) continue;

            ChatCompletionStreamChunk? chunk;
            try
            {
                chunk = JsonSerializer.Deserialize<ChatCompletionStreamChunk>(json, _jsonOptions);
            }
            catch (JsonException)
            {
                continue;
            }

            var content = chunk?.Choices?.FirstOrDefault()?.Delta?.Content;
            if (!string.IsNullOrEmpty(content))
                yield return content;
        }
    }
}
