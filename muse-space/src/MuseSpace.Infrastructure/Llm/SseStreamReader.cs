using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using MuseSpace.Application.Abstractions.Llm;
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

    // Ordinary chapter prose requires a single identified choice, its terminal stop, usage
    // and [DONE] from the same HTTP stream. A parseable prose fragment is never a receipt.
    internal static async Task<LlmChatResult> ReadChapterWriterAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var body = new StringBuilder();
        string? responseId = null;
        (int Input, int Output)? usage = null;
        var stopped = false;
        var naturalStop = false;
        var done = false;
        var valid = string.Equals(response.Content.Headers.ContentType?.MediaType, "text/event-stream",
            StringComparison.OrdinalIgnoreCase);
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var reader = new StreamReader(stream, new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: false);
            while (valid && await reader.ReadLineAsync(ct) is { } line)
            {
                if (line.Length == 0 || line.StartsWith(':')) continue;
                if (done || !line.StartsWith("data:", StringComparison.Ordinal)) { valid = false; break; }
                var data = line["data:".Length..].Trim();
                if (data == "[DONE]") { done = true; continue; }

                using var frame = JsonDocument.Parse(data);
                var root = frame.RootElement;
                if (root.ValueKind != JsonValueKind.Object || !Unique(root) || root.TryGetProperty("error", out _) ||
                    !root.TryGetProperty("id", out var idToken) || idToken.ValueKind != JsonValueKind.String ||
                    idToken.GetString() is not { Length: > 0 and <= 256 } id || string.IsNullOrWhiteSpace(id) ||
                    (responseId is not null && id != responseId) ||
                    !root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array ||
                    choices.GetArrayLength() > 1)
                { valid = false; break; }
                responseId = id;

                if (choices.GetArrayLength() == 1)
                {
                    var choice = choices[0];
                    if (choice.ValueKind != JsonValueKind.Object || !Unique(choice) ||
                        !TryReadCount(choice, "index", out var index) || index != 0 ||
                        !choice.TryGetProperty("delta", out var delta) || delta.ValueKind != JsonValueKind.Object || !Unique(delta) ||
                        delta.TryGetProperty("tool_calls", out _) || delta.TryGetProperty("function_call", out _))
                    { valid = false; break; }
                    // Some compatible providers attach an empty choice to the final usage frame.
                    if (stopped && (delta.EnumerateObject().Any() ||
                        choice.TryGetProperty("finish_reason", out var repeated) && repeated.ValueKind != JsonValueKind.Null ||
                        !root.TryGetProperty("usage", out var tail) || tail.ValueKind != JsonValueKind.Object))
                    { valid = false; break; }
                    if (delta.TryGetProperty("content", out var content) && content.ValueKind != JsonValueKind.Null)
                    {
                        if (content.ValueKind != JsonValueKind.String) { valid = false; break; }
                        body.Append(content.GetString());
                    }
                    if (choice.TryGetProperty("finish_reason", out var finish) && finish.ValueKind != JsonValueKind.Null)
                    {
                        if (finish.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(finish.GetString())) { valid = false; break; }
                        stopped = true;
                        naturalStop = finish.GetString() == "stop";
                    }
                }
                if (root.TryGetProperty("usage", out var reported) && reported.ValueKind != JsonValueKind.Null)
                {
                    if (!stopped || reported.ValueKind != JsonValueKind.Object || !Unique(reported) ||
                        !TryReadCount(reported, "prompt_tokens", out var input) || input == 0 ||
                        !TryReadCount(reported, "completion_tokens", out var output) ||
                        (usage is { } prior && prior != (input, output)))
                    { valid = false; usage = null; break; }
                    usage = (input, output);
                }
                else if (choices.GetArrayLength() == 0) { valid = false; break; }
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or DecoderFallbackException)
        {
            valid = false;
        }
        var complete = valid && naturalStop && done && usage.HasValue;
        return new LlmChatResult
        {
            Content = complete ? body.ToString() : string.Empty,
            InputTokens = usage?.Input ?? 0,
            OutputTokens = usage?.Output ?? 0,
            WriterStreamReceipt = new(responseId, DateTimeOffset.UtcNow, complete, usage.HasValue)
        };
    }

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
