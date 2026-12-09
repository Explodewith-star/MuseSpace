using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using MuseSpace.Application.Abstractions.Llm;
using MuseSpace.Infrastructure.Persistence;

namespace MuseSpace.Api.Middleware;

[AttributeUsage(AttributeTargets.Method)]
public sealed class SkipLlmPreferenceAttribute : Attribute { }

/// <summary>
/// 在每个请求开始时根据 JWT 用户加载其 LLM 偏好到 Scoped 的 <see cref="LlmProviderSelector"/>。
/// 游客请求（无 JWT 或非法 userId）保留默认值。
/// Venice 渠道仅 Admin 可用：非 Admin 用户持有 Venice 偏好时忽略（回落默认 DeepSeek）。
/// </summary>
public sealed class LlmPreferenceMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ILogger<LlmPreferenceMiddleware> _logger;

    public LlmPreferenceMiddleware(RequestDelegate next, ILogger<LlmPreferenceMiddleware> logger)
    {
        _next = next;
        _logger = logger;
    }

    public async Task InvokeAsync(
        HttpContext context,
        LlmProviderSelector selector,
        MuseSpaceDbContext db)
    {
        if (context.GetEndpoint()?.Metadata.GetMetadata<SkipLlmPreferenceAttribute>() is not null)
        {
            await _next(context);
            return;
        }

        var userIdStr = context.User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (Guid.TryParse(userIdStr, out var userId))
        {
            try
            {
                // 使用独立的短超时 token，避免连接池紧张或客户端取消导致查询异常
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
                cts.CancelAfter(TimeSpan.FromSeconds(5));

                var pref = await db.UserLlmPreferences
                    .AsNoTracking()
                    .FirstOrDefaultAsync(p => p.UserId == userId, cts.Token);

                if (pref is not null
                    && Enum.TryParse<LlmProviderType>(pref.Provider, ignoreCase: true, out var provider))
                {
                    // Venice 偏好只对管理员生效，其他角色忽略并回落默认
                    if (provider == LlmProviderType.Venice && !context.User.IsInRole("Admin"))
                        goto next;

                    selector.Active = provider;
                    selector.ActiveModel = pref.ModelId;
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException or TimeoutException)
            {
                // 加载用户 LLM 偏好失败（连接超时、连接池耗尽或请求取消），回落默认渠道，不阻断请求
                _logger.LogWarning(ex, "加载用户 {UserId} 的 LLM 偏好失败，已回落默认渠道", userId);
            }
        }

        next:
        await _next(context);
    }
}

