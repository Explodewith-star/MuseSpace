using MuseSpace.Domain.Entities;

namespace MuseSpace.Application.Abstractions.Features;

/// <summary>
/// 创作引导会话服务接口。
/// 驱动作者与 AI 的多轮对话，最终将确认的创作方向提交为大纲规划任务。
/// </summary>
public interface ICreativeSessionService
{
    /// <summary>
    /// 开始一个新的创作引导会话。
    /// 在此阶段构建并缓存项目上下文快照（角色/世界观/已有章节/原著片段），
    /// 写入初始问候消息（assistant 角色），并返回会话实体。
    /// </summary>
    Task<CreativeSession> StartSessionAsync(
        Guid projectId,
        Guid? storyOutlineId,
        Guid? userId,
        CancellationToken ct = default);

    /// <summary>
    /// 获取会话（含全部消息历史）。
    /// 若会话不存在或不属于指定项目则返回 null。
    /// </summary>
    Task<CreativeSession?> GetSessionAsync(
        Guid sessionId,
        Guid projectId,
        CancellationToken ct = default);

    /// <summary>
    /// 发送用户消息，通过流式 LLM 调用获取 assistant 回复。
    /// 流结束后自动将完整回复持久化到 DB。
    /// </summary>
    /// <returns>
    /// 异步 token 序列，调用方应在 await foreach 内逐字写入 SSE 响应；
    /// 流结束后通过 <paramref name="onDone"/> 回调获取完整消息 ID 及 ready 标记。
    /// </returns>
    IAsyncEnumerable<string> SendMessageStreamAsync(
        Guid sessionId,
        string userContent,
        Action<Guid, bool>? onDone = null,
        CancellationToken ct = default);

    /// <summary>
    /// 确认创作方向并触发大纲规划 Hangfire Job。
    /// 提取会话中最后一条含 [[READY_TO_CONFIRM]] 的摘要，或向 LLM 发起二次总结，
    /// 然后调用 triggerOutlinePlan，结果写入 AgentSuggestion，会话状态改为 Confirmed。
    /// </summary>
    /// <returns>新建大纲 AgentSuggestion 的 ID（前端可跳转到该建议详情）。</returns>
    Task<Guid> ConfirmAndGenerateOutlineAsync(
        Guid sessionId,
        Guid projectId,
        Guid? userId,
        CancellationToken ct = default);

    /// <summary>取消会话（状态改为 Cancelled），不删除历史记录。</summary>
    Task CancelSessionAsync(Guid sessionId, Guid projectId, CancellationToken ct = default);
}
