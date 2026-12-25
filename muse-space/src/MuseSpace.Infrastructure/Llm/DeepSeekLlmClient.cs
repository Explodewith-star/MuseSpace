using System.Net.Http.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MuseSpace.Application.Abstractions.Llm;
using MuseSpace.Infrastructure.Llm.Models;

namespace MuseSpace.Infrastructure.Llm;

/// <summary>
/// 通过 DeepSeek 官方 API 调用 LLM（OpenAI 兼容接口）。
/// </summary>
public sealed class DeepSeekLlmClient
{
    private const int MaxAttempts = 3;

    private readonly HttpClient _httpClient;
    private readonly DeepSeekOptions _options;
    internal string RequestModel => _options.ModelName;
    private static string? ValidateEffort(string? setting) => setting switch
    {
        null or "" or "none" => null,
        "low" or "high" or "max" => setting,
        _ => throw new InvalidOperationException("DeepSeek 推理强度配置无效，请留空或选用 none、low、high、max。")
    };

    private readonly ILogger<DeepSeekLlmClient> _logger;

    public DeepSeekLlmClient(
        HttpClient httpClient,
        IOptions<DeepSeekOptions> options,
        ILogger<DeepSeekLlmClient> logger)
    {
        _httpClient = httpClient;
        _options = options.Value;
        _logger = logger;
    }

    public Task<LlmChatResult> ChatAsync(string systemPrompt, string userPrompt,
        CancellationToken cancellationToken = default)
        => CompleteAsync(_options.ReasoningEffort, systemPrompt, userPrompt, cancellationToken);

    internal Task<LlmChatResult> WriteDraftAsync(string systemPrompt, string userPrompt,
        CancellationToken cancellationToken, bool verifyWriterStream)
        => CompleteAsync(string.IsNullOrEmpty(_options.DraftWriterReasoningEffort)
            ? _options.ReasoningEffort : _options.DraftWriterReasoningEffort,
            systemPrompt, userPrompt, cancellationToken, attempts: 1, verifyWriterStream: verifyWriterStream);

    private async Task<LlmChatResult> CompleteAsync(string? effort,
        string systemPrompt,
        string userPrompt,
        CancellationToken cancellationToken = default, int attempts = MaxAttempts, bool verifyWriterStream = false)
    {
        var request = new ChatCompletionRequest
        {
            Model = _options.ModelName,
            ReasoningEffort = ValidateEffort(effort),
            Thinking = effort == "none" ? new ThinkingMode("disabled") : null,
            Messages =
            [
                new ChatMessage { Role = "system", Content = systemPrompt },
                new ChatMessage { Role = "user", Content = userPrompt }
            ]
        };

        _logger.LogInformation("Calling DeepSeek model {Model}...", _options.ModelName);

        HttpResponseMessage response;
        try
        {
            response = await SendWithRetryAsync(request, attempts, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "HTTP request to DeepSeek failed");
            throw new InvalidOperationException("Failed to call DeepSeek API.", ex);
        }

        using var completed = response;
        if (!response.IsSuccessStatusCode)
        {
            if (response.StatusCode == System.Net.HttpStatusCode.PaymentRequired)
                throw new DeepSeekBalanceException();
            var errorBody = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogError("DeepSeek returned {StatusCode}: {Body}",
                (int)response.StatusCode, errorBody);
            throw new InvalidOperationException(
                $"DeepSeek API returned HTTP {(int)response.StatusCode}: {errorBody}");
        }

        if (verifyWriterStream) return await SseStreamReader.ReadChapterWriterAsync(response, cancellationToken);
        var result = await SseStreamReader.ReadAsync(response, cancellationToken);

        if (string.IsNullOrWhiteSpace(result.Content))
        {
            _logger.LogWarning("DeepSeek returned empty content");
            return new LlmChatResult();
        }

        _logger.LogInformation("DeepSeek returned {Length} chars, tokens in={In} out={Out}",
            result.Content.Length, result.PromptTokens, result.CompletionTokens);
        return new LlmChatResult
        {
            Content = result.Content,
            InputTokens = result.PromptTokens,
            OutputTokens = result.CompletionTokens
        };
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<string> ChatWithHistoryStreamAsync(
        string systemPrompt,
        IReadOnlyList<LlmHistoryMessage> history,
        string userMessage,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var messages = new List<ChatMessage>
        {
            new() { Role = "system", Content = systemPrompt }
        };
        foreach (var h in history)
            messages.Add(new ChatMessage { Role = h.Role, Content = h.Content });
        messages.Add(new ChatMessage { Role = "user", Content = userMessage });

        var request = new ChatCompletionRequest
        {
            Model = _options.ModelName,
            ReasoningEffort = ValidateEffort(_options.ReasoningEffort),
            Thinking = _options.ReasoningEffort == "none" ? new ThinkingMode("disabled") : null,
            Messages = messages,
        };

        _logger.LogInformation("Calling DeepSeek (stream) model {Model}, history={Count} turns",
            _options.ModelName, history.Count);

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, "chat/completions")
        {
            Content = JsonContent.Create(request)
        };
        using var response = await _httpClient.SendAsync(
            httpRequest, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            if (response.StatusCode == System.Net.HttpStatusCode.PaymentRequired)
                throw new DeepSeekBalanceException();
            var errorBody = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogError("DeepSeek stream returned {StatusCode}: {Body}",
                (int)response.StatusCode, errorBody);
            throw new InvalidOperationException(
                $"DeepSeek API returned HTTP {(int)response.StatusCode}: {errorBody}");
        }

        await foreach (var token in SseStreamReader.StreamTokensAsync(response, cancellationToken))
            yield return token;
    }

    private async Task<HttpResponseMessage> SendWithRetryAsync(
        ChatCompletionRequest request,
        int attempts,
        CancellationToken cancellationToken)
    {
        Exception? lastException = null;

        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            try
            {
                using var httpRequest = new HttpRequestMessage(HttpMethod.Post, "chat/completions")
                {
                    Content = JsonContent.Create(request)
                };

                return await _httpClient.SendAsync(
                    httpRequest,
                    HttpCompletionOption.ResponseHeadersRead,
                    cancellationToken);
            }
            catch (Exception ex) when (IsTransient(ex, cancellationToken) && attempt < attempts)
            {
                lastException = ex;
                _logger.LogWarning(ex,
                    "DeepSeek request failed on attempt {Attempt}/{MaxAttempts}, retrying...",
                    attempt,
                    attempts);
                await Task.Delay(TimeSpan.FromMilliseconds(500 * attempt), cancellationToken);
            }
            catch (Exception ex)
            {
                lastException = ex;
                break;
            }
        }

        throw lastException ?? new InvalidOperationException("DeepSeek request failed unexpectedly.");
    }

    private static bool IsTransient(Exception ex, CancellationToken cancellationToken)
    {
        if (ex is HttpRequestException)
        {
            return true;
        }

        if (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return true;
        }

        return false;
    }
}

internal sealed class DeepSeekBalanceException()
    : InvalidOperationException("DeepSeek 账户余额不足，请联系管理员确认余额，恢复后再试。");
