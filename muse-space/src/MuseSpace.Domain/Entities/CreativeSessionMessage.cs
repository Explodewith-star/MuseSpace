using MuseSpace.Domain.Enums;

namespace MuseSpace.Domain.Entities;

/// <summary>
/// 创作引导会话的单条消息。
/// 删除会话时级联删除所有消息。
/// </summary>
public class CreativeSessionMessage
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>所属会话。删除会话时级联删除消息。</summary>
    public Guid SessionId { get; set; }

    /// <summary>消息角色："user" 或 "assistant"。</summary>
    public string Role { get; set; } = string.Empty;

    /// <summary>消息正文。</summary>
    public string Content { get; set; } = string.Empty;

    /// <summary>消息用途，用于前端渲染差异化样式。</summary>
    public MessagePurpose Purpose { get; set; } = MessagePurpose.Chat;

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
