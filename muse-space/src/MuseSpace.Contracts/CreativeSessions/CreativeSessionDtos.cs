namespace MuseSpace.Contracts.CreativeSessions;

/// <summary>开始新创作引导会话的请求。</summary>
public sealed class StartCreativeSessionRequest
{
    /// <summary>目标大纲 ID（可选，null 则为新建大纲）。</summary>
    public Guid? StoryOutlineId { get; init; }
}

/// <summary>发送消息的请求。</summary>
public sealed class SendCreativeMessageRequest
{
    /// <summary>用户消息正文，不能为空。</summary>
    public string Content { get; init; } = string.Empty;
}

/// <summary>会话及消息历史的响应体。</summary>
public sealed class CreativeSessionResponse
{
    public Guid Id { get; init; }
    public Guid StoryProjectId { get; init; }
    public Guid? StoryOutlineId { get; init; }

    /// <summary>"Active" | "Confirmed" | "Cancelled"</summary>
    public string Status { get; init; } = string.Empty;
    public string Type { get; init; } = string.Empty;
    public Guid? ResultSuggestionId { get; init; }
    public DateTime CreatedAt { get; init; }
    public DateTime? UpdatedAt { get; init; }
    public List<CreativeMessageResponse> Messages { get; init; } = [];
}

/// <summary>单条会话消息响应体。</summary>
public sealed class CreativeMessageResponse
{
    public Guid Id { get; init; }

    /// <summary>"user" | "assistant"</summary>
    public string Role { get; init; } = string.Empty;
    public string Content { get; init; } = string.Empty;

    /// <summary>"Chat" | "ConfirmationRequest"</summary>
    public string Purpose { get; init; } = string.Empty;
    public DateTime CreatedAt { get; init; }
}

/// <summary>确认生成大纲的响应体。</summary>
public sealed class ConfirmCreativeSessionResponse
{
    /// <summary>任务已提交，前端应监听 SignalR AgentDone(taskType="outline") 感知完成。</summary>
    public bool JobEnqueued { get; init; }
    public string Message { get; init; } = string.Empty;
}
