namespace MuseSpace.Domain.Enums;

/// <summary>创作引导会话类型（预留后续扩展，当前仅支持大纲规划）。</summary>
public enum CreativeSessionType
{
    /// <summary>大纲规划引导。</summary>
    OutlinePlanning = 0,
}

/// <summary>会话消息用途，用于前端渲染差异化样式。</summary>
public enum MessagePurpose
{
    /// <summary>普通对话消息。</summary>
    Chat = 0,

    /// <summary>Agent 给出的确认摘要（含 [[READY_TO_CONFIRM]] 标记）。</summary>
    ConfirmationRequest = 1,
}
