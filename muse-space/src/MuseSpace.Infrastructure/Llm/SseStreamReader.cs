using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using MuseSpace.Infrastructure.Llm.Models;

namespace MuseSpace.Infrastructure.Llm;

internal enum WriterFinish { Missing, Stop, Length, Invalid, Inconsistent }

/// <summary>完整流的正文与用量。只有受保护的单次请求校验结束证据。</summary>

internal sealed class SseReadResult
{
    internal WriterFinish Finish { get; init; }
    internal bool Done { get; init; }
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
        var finish = WriterFinish.Missing;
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
                var priorUsage = strictUsage;
                var hasUsage = root.TryGetProperty("usage", out var wire) && wire.ValueKind != JsonValueKind.Null;
                if (hasUsage)
                {
                    if (wire.ValueKind != JsonValueKind.Object || !Unique(wire))
                        throw new ProtectedBlankPhysicalHoldException();
                    if (!TryReadCount(wire, "prompt_tokens", out var input) || input <= 0)
                        throw new ProtectedBlankPhysicalHoldException();
                    if (!TryReadCount(wire, "completion_tokens", out var output))
                        throw new ProtectedBlankPhysicalHoldException();
                    if (wire.TryGetProperty("total_tokens", out _) &&
                        (!TryReadCount(wire, "total_tokens", out var total) || total != (long)input + output))
                        throw new ProtectedBlankPhysicalHoldException();
                    if (strictUsage && (input != strictInput || output != strictOutput))
                        throw new ProtectedBlankPhysicalHoldException();
                    strictUsage = true; strictInput = input; strictOutput = output;
                }
                finish = ReadWriterChoice(root, hasUsage, priorUsage, finish, sb);
                continue;
            }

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

        if (requireTerminalEvidence && (!strictUsage || cancellationToken.IsCancellationRequested))
            throw new ProtectedBlankPhysicalHoldException();
        return new SseReadResult
        {
            Finish = finish, Done = done,
            Content = sb.ToString(),
            PromptTokens = requireTerminalEvidence ? strictInput : usage?.PromptTokens ?? 0,
            CompletionTokens = requireTerminalEvidence ? strictOutput : usage?.CompletionTokens ?? 0
        };
    }

    // The provider may send usage with the last choice or in a separate choices:[] frame.
    // Keep reading through [DONE] after a non-stop finish: its charge may still be verifiable.
    private static WriterFinish ReadWriterChoice(JsonElement root, bool hasUsage, bool priorUsage,
        WriterFinish prior, StringBuilder text)
    {
        if (root.TryGetProperty("finish_reason", out _)) return WriterFinish.Invalid;
        if (!root.TryGetProperty("choices", out var choices))
            return hasUsage ? prior : WriterFinish.Invalid;
        if (choices.ValueKind != JsonValueKind.Array) return WriterFinish.Invalid;
        if (choices.GetArrayLength() == 0) return hasUsage ? prior : WriterFinish.Invalid;
        if (choices.GetArrayLength() != 1) return WriterFinish.Invalid;
        var choice = choices[0];
        if (choice.ValueKind != JsonValueKind.Object) return WriterFinish.Invalid;

        if (choice.TryGetProperty("delta", out var delta))
        {
            if (delta.ValueKind != JsonValueKind.Object || !Unique(delta)) return WriterFinish.Invalid;
            if (delta.TryGetProperty("content", out var content) && content.ValueKind != JsonValueKind.Null)
            {
                if (content.ValueKind != JsonValueKind.String) return WriterFinish.Invalid;
                text.Append(content.GetString());
            }
        }

        // Never let a later stop repair an invalid choice, a second terminal or data after a terminal.
        if (priorUsage || prior != WriterFinish.Missing) return WriterFinish.Inconsistent;
        if (!Unique(choice) || choice.EnumerateObject().Any(p =>
                p.Name.Equals("finish_reason", StringComparison.OrdinalIgnoreCase) && p.Name != "finish_reason") ||
            (choice.TryGetProperty("index", out _) &&
            (!TryReadCount(choice, "index", out var index) || index != 0)))
            return WriterFinish.Invalid;
        if (!choice.TryGetProperty("finish_reason", out var reason) || reason.ValueKind == JsonValueKind.Null)
            return WriterFinish.Missing;
        if (reason.ValueKind != JsonValueKind.String) return WriterFinish.Invalid;
        return reason.GetString() switch
        {
            "stop" => WriterFinish.Stop,
            "length" => WriterFinish.Length,
            _ => WriterFinish.Invalid,
        };
    }

    private static bool Unique(JsonElement value)
    {
        // Reject ambiguous keys even when they differ only in casing.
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
