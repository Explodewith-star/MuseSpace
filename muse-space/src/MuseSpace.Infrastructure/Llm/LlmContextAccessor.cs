using MuseSpace.Application.Abstractions.Llm;

namespace MuseSpace.Infrastructure.Llm;

/// <summary>
/// RE S4-1: AsyncLocal 存储 LLM Provider 偏好。
/// Hangfire Job 通过 LlmPreferenceJobFilter 在执行前填充，
/// 替代每个 Job 手动调用 ApplyUserLlmPreferenceAsync。
/// </summary>
public sealed class LlmContextAccessor
{
    private static readonly AsyncLocal<LlmContext?> _current = new();

    public static LlmContext? Current
    {
        get => _current.Value;
        set => _current.Value = value;
    }

    /// <summary>
    /// 将 AsyncLocal 中的偏好应用到 Scoped 的 LlmProviderSelector。
    /// 在 Job 入口调用一次即可。
    /// </summary>
    public static void ApplyTo(LlmProviderSelector selector)
    {
        var ctx = Current;
        if (ctx is null) return;
        selector.Active = ctx.Provider;
        if (!string.IsNullOrWhiteSpace(ctx.ModelId))
            selector.ActiveModel = ctx.ModelId;
    }
}

public sealed record LlmContext(LlmProviderType Provider, string? ModelId);
