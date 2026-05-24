using MuseSpace.Domain.Enums;

namespace MuseSpace.Domain.Entities;

/// <summary>
/// 创作引导会话。
/// 记录作者与引导 Agent 的完整对话历史，以及最终确认后生成的大纲建议 ID。
/// </summary>
public class CreativeSession
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>所属故事项目。删除项目时级联删除会话。</summary>
    public Guid StoryProjectId { get; set; }

    /// <summary>
    /// 目标大纲（可选）。
    /// 删除大纲时置 null（SetNull），会话历史本身保留，因为对话内容仍有参考价值。
    /// </summary>
    public Guid? StoryOutlineId { get; set; }

    /// <summary>会话状态。</summary>
    public CreativeSessionStatus Status { get; set; } = CreativeSessionStatus.Active;

    /// <summary>会话类型。</summary>
    public CreativeSessionType Type { get; set; } = CreativeSessionType.OutlinePlanning;

    /// <summary>
    /// 启动时构建的系统提示快照（含注入的项目上下文）。
    /// 快照一次存储，避免每轮对话重复查询项目数据。
    /// </summary>
    public string SystemPrompt { get; set; } = string.Empty;

    /// <summary>
    /// 确认后生成的大纲建议 ID。
    /// 删除建议时置 null（SetNull），不影响会话历史。
    /// </summary>
    public Guid? ResultSuggestionId { get; set; }

    public Guid? UserId { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public DateTime? UpdatedAt { get; set; }

    /// <summary>会话消息列表（导航属性，按需加载）。</summary>
    public List<CreativeSessionMessage> Messages { get; set; } = [];
}
