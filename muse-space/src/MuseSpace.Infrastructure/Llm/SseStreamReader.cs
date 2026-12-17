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
    public static Task<SseReadResult> ReadAsync(HttpResponseMessage response, CancellationToken cancellationToken)
        => ReadCoreAsync(response, cancellationToken, requireTerminalEvidence: false);

    internal static Task<SseReadResult> ReadApprovedBlankAsync(HttpResponseMessage response, CancellationToken cancellationToken)
        => ReadCoreAsync(response, cancellationToken, requireTerminalEvidence: true);

    private static async Task<SseReadResult> ReadCoreAsync(HttpResponseMessage response, CancellationToken cancellationToken,
        bool requireTerminalEvidence)
    {
        var sb = new StringBuilder();
        ChatCompletionUsage? usage = null;
        bool done = false, strictUsage = false;
        int strictInput = 0, strictOutput = 0;

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(stream, requireTerminalEvidence ? new UTF8Encoding(false, true) : Encoding.UTF8);

        while (!cancellationToken.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(cancellationToken);
            if (line is null) break;

            if (requireTerminalEvidence && done)
            {
                if (string.IsNullOrWhiteSpace(line) || line.StartsWith(':')) continue;
                throw new ProtectedBlankPhysicalHoldException();
            }
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;

            var json = line["data:".Length..].Trim();
            if (json == "[DONE]") { done = true; if (requireTerminalEvidence) continue; break; }
            if (string.IsNullOrEmpty(json)) continue;

            if (requireTerminalEvidence)
            {
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object || !Unique(root) || root.TryGetProperty("error", out _))
                    throw new ProtectedBlankPhysicalHoldException();
                if (root.TryGetProperty("usage", out var wire) && wire.ValueKind != JsonValueKind.Null)
                {
                    if (wire.ValueKind != JsonValueKind.Object || !Unique(wire))
                        throw new ProtectedBlankPhysicalHoldException();
                    if (!TryReadCount(wire, "prompt_tokens", out var input) || input <= 0)
                        throw new ProtectedBlankPhysicalHoldException();
                    if (!TryReadCount(wire, "completion_tokens", out var output))
                        throw new ProtectedBlankPhysicalHoldException();
                    if (strictUsage && (input != strictInput || output != strictOutput))
                        throw new ProtectedBlankPhysicalHoldException();
                    strictUsage = true; strictInput = input; strictOutput = output;
                }
            }

            ChatCompletionStreamChunk? chunk;
            try
            {
                chunk = JsonSerializer.Deserialize<ChatCompletionStreamChunk>(json, _jsonOptions);
            }
            catch (JsonException)
            {
                if (requireTerminalEvidence) throw;
                continue;
            }

            var content = chunk?.Choices?.FirstOrDefault()?.Delta?.Content;
            if (!string.IsNullOrEmpty(content))
                sb.Append(content);

            if (chunk?.Usage is not null)
                usage = chunk.Usage;
        }

        if (requireTerminalEvidence && (!done || !strictUsage || cancellationToken.IsCancellationRequested))
            throw new ProtectedBlankPhysicalHoldException();
        return new SseReadResult
        {
            Content = sb.ToString(),
            PromptTokens = requireTerminalEvidence ? strictInput : usage?.PromptTokens ?? 0,
            CompletionTokens = requireTerminalEvidence ? strictOutput : usage?.CompletionTokens ?? 0
        };
    }

    private static bool Unique(JsonElement value)
    {
        // Match the existing case-insensitive DTO deserializer.
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in value.EnumerateObject())
            if (!names.Add(property.Name)) return false;
        return true;
    }

    private static bool TryReadCount(JsonElement value, string name, out int count)
    {
        count = 0;
        return value.TryGetProperty(name, out var property) &&
            property.ValueKind == JsonValueKind.Number &&
            property.TryGetInt32(out count) && count >= 0;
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
