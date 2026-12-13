using MuseSpace.Application.Abstractions.Llm;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace MuseSpace.Infrastructure.Llm;

/// <summary>
/// 运行时路由 LLM 客户端：根据 <see cref="LlmProviderSelector.Active"/> 委托到
/// OpenRouter、DeepSeek 或 Venice 实现。
/// </summary>
public sealed class RoutingLlmClient : ILlmClient
{
    private readonly OpenRouterLlmClient _openRouter;
    private readonly DeepSeekLlmClient _deepSeek;
    private readonly VeniceLlmClient _venice;
    private readonly LlmProviderSelector _selector;

    internal string RequestModel => _selector.Active switch
    {
        LlmProviderType.DeepSeek => _deepSeek.RequestModel,
        LlmProviderType.Venice => _venice.RequestModel,
        _ => _openRouter.RequestModel,
    };

    public RoutingLlmClient(
        OpenRouterLlmClient openRouter,
        DeepSeekLlmClient deepSeek,
        VeniceLlmClient venice,
        LlmProviderSelector selector)
    {
        _openRouter = openRouter;
        _deepSeek = deepSeek;
        _venice = venice;
        _selector = selector;
    }

    public Task<LlmChatResult> ChatAsync(
        string systemPrompt,
        string userPrompt,
        CancellationToken cancellationToken = default)
        => _selector.Active switch
        {
            LlmProviderType.DeepSeek => _deepSeek.ChatAsync(systemPrompt, userPrompt, cancellationToken),
            LlmProviderType.Venice => _venice.ChatAsync(systemPrompt, userPrompt, cancellationToken),
            _ => _openRouter.ChatAsync(systemPrompt, userPrompt, cancellationToken),
        };

    public Task<LlmChatResult> WriteDraftAsync(string systemPrompt, string userPrompt,
        CancellationToken cancellationToken = default)
        => _selector.Active == LlmProviderType.DeepSeek
            ? _deepSeek.WriteDraftAsync(systemPrompt, userPrompt, cancellationToken)
            : ChatAsync(systemPrompt, userPrompt, cancellationToken);

    public IAsyncEnumerable<string> ChatWithHistoryStreamAsync(
        string systemPrompt,
        IReadOnlyList<LlmHistoryMessage> history,
        string userMessage,
        CancellationToken cancellationToken = default)
        => _selector.Active switch
        {
            LlmProviderType.DeepSeek => _deepSeek.ChatWithHistoryStreamAsync(systemPrompt, history, userMessage, cancellationToken),
            // Venice 不支持流式历史对话，回退到 OpenRouter
            _ => _openRouter.ChatWithHistoryStreamAsync(systemPrompt, history, userMessage, cancellationToken),
        };
}

