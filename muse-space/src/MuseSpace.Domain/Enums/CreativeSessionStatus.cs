namespace MuseSpace.Domain.Enums;

/// <summary>创作引导会话状态。</summary>
public enum CreativeSessionStatus
{
    /// <summary>对话进行中。</summary>
    Active = 0,

    /// <summary>已确认并提交大纲生成。</summary>
    Confirmed = 1,

    /// <summary>已取消。</summary>
    Cancelled = 2,
}
