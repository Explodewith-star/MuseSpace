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
    // RoutingLlmClient is scoped. Only the dedicated job installs a guard on its own scope.
    private Func<CancellationToken, Task<bool>>? _projectionGuard;

    internal string RequestModel => _selector.Active switch
    {
        LlmProviderType.DotCloud => "DotCloud (local, unmetered)",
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

    internal IDisposable GuardApprovedProjection(Func<CancellationToken, Task<bool>> verify)
    {
        if (_projectionGuard is not null) throw new InvalidOperationException("Draft call guard already installed.");
        _projectionGuard = verify;
        return new GuardLease(this);
    }

    private sealed class GuardLease(RoutingLlmClient owner) : IDisposable
    {
        public void Dispose() => owner._projectionGuard = null;
    }

    public Task<LlmChatResult> ChatAsync(string systemPrompt, string userPrompt, CancellationToken cancellationToken = default)
        => Guarded(() => DispatchChat(systemPrompt, userPrompt, cancellationToken), cancellationToken);

    private Task<LlmChatResult> DispatchChat(string system, string user, CancellationToken ct)
        => LocalDotPhases.Enabled || _selector.Active == LlmProviderType.DotCloud
            ? LocalDotPhases.AskAsync(system, user, ct) : _selector.Active switch
        {
            LlmProviderType.DeepSeek => _deepSeek.ChatAsync(system, user, ct),
            LlmProviderType.Venice => _venice.ChatAsync(system, user, ct),
            _ => _openRouter.ChatAsync(system, user, ct),
        };

    public Task<LlmChatResult> WriteDraftAsync(string systemPrompt, string userPrompt,
        CancellationToken cancellationToken = default)
        => Guarded(() => DispatchWriter(systemPrompt, userPrompt, cancellationToken), cancellationToken);

    private Task<LlmChatResult> DispatchWriter(string system, string user, CancellationToken ct)
    {
        if (LocalDotPhases.Enabled || _selector.Active == LlmProviderType.DotCloud)
            return LocalDotPhases.AskAsync(system, user, ct);
        var verifyWriterStream = _projectionGuard is null;
        return _selector.Active switch
        {
            LlmProviderType.DeepSeek => _deepSeek.WriteDraftAsync(system, user, ct, verifyWriterStream),
            LlmProviderType.Venice => _venice.CompleteAsync(system, user, ct, verifyWriterStream),
            _ => _openRouter.CompleteAsync(system, user, ct, verifyWriterStream),
        };
    }

    private Task<LlmChatResult> Guarded(Func<Task<LlmChatResult>> delegateCall, CancellationToken ct)
        => _projectionGuard is { } verify ? CheckBeforeAsync(verify, delegateCall, ct) : delegateCall();

    private static async Task<LlmChatResult> CheckBeforeAsync(Func<CancellationToken, Task<bool>> verify,
        Func<Task<LlmChatResult>> delegateCall, CancellationToken ct)
    {
        if (!await verify(ct)) throw new ApprovedProjectionRevokedException();
        return await delegateCall();
    }

    public IAsyncEnumerable<string> ChatWithHistoryStreamAsync(
        string systemPrompt, IReadOnlyList<LlmHistoryMessage> history,
        string userMessage, CancellationToken cancellationToken = default)
        // No approved first-case route uses a history stream. Prevent an unreviewed future step
        // reusing this scoped client from bringing in history or deferring authority past the guard.
        => _projectionGuard is not null || LocalDotPhases.Enabled || _selector.Active == LlmProviderType.DotCloud ? throw new ApprovedProjectionRevokedException()
            : _selector.Active switch
            {
                LlmProviderType.DeepSeek => _deepSeek.ChatWithHistoryStreamAsync(systemPrompt, history, userMessage, cancellationToken),
                // Venice 不支持流式历史对话，回退到 OpenRouter
                _ => _openRouter.ChatWithHistoryStreamAsync(systemPrompt, history, userMessage, cancellationToken),
            };
}

internal sealed class ApprovedProjectionRevokedException()
    : Exception("空白首章的任务授权或实际目标已失效，未调用模型。");
