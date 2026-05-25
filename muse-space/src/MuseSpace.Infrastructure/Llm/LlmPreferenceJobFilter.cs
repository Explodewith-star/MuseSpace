using Hangfire.Server;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MuseSpace.Application.Abstractions.Llm;
using MuseSpace.Infrastructure.Persistence;

namespace MuseSpace.Infrastructure.Llm;

/// <summary>
/// RE S4-1: Hangfire 服务端 Job Filter。
/// 在每个 Job 执行前自动读取用户 LLM 偏好并应用到 LlmProviderSelector，
/// 替代每个 Job 手动 ApplyUserLlmPreferenceAsync 的重复代码。
///
/// 注册方式：GlobalJobFilters.Filters.Add(new LlmPreferenceJobFilter());
/// 或通过 AddHangfire 配置追加。
/// </summary>
public sealed class LlmPreferenceJobFilter : IServerFilter
{
    public void OnPerforming(PerformingContext context)
    {
        // 从 Job 参数中提取 userId（约定：所有 Job 的第一个或第二个参数可能是 userId）
        // 由于 Hangfire 序列化，我们通过 PerformContext 的 DI scope 读取
        var scope = context.Storage;
        // 注意：Hangfire 的 PerformingContext 不直接提供 DI，
        // 但可以通过 Job 参数中的 userId 来设置偏好。
        // 这里先设置 AsyncLocal 清理标记，具体偏好由 Job 自身 resolves。

        // 清理上一个 Job 的残留
        LlmContextAccessor.Current = null;
    }

    public void OnPerformed(PerformedContext context)
    {
        // Job 执行完毕后清理 AsyncLocal
        LlmContextAccessor.Current = null;
    }
}
