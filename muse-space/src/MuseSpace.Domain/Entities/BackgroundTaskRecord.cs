using MuseSpace.Domain.Enums;

namespace MuseSpace.Domain.Entities;

/// <summary>后台任务跟踪记录</summary>
public class BackgroundTaskRecord
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid? UserId { get; set; }
    public Guid? StoryProjectId { get; set; }
    public Guid? ChapterId { get; set; }
    public Guid? RequestId { get; set; }
    public long? ChapterVersion { get; set; }
    public string? HangfireJobId { get; set; }
    public DateTime? StartedAt { get; set; }
    public DateTime? FinishedAt { get; set; }
    public string? Stage { get; set; }
    public string? FailureCode { get; set; }
    public string? CandidateText { get; set; }
    public string? ValidationDetails { get; set; }
    public string? Provider { get; set; }
    public string? Model { get; set; }
    public string? PostProcessingWarning { get; set; }
    public string? TraceWarning { get; set; }
    public bool PostProcessingPending { get; set; }
    /// <summary>作者已放弃此失败任务：记录保留，但不再拦截本章新生成。</summary>
    public bool AbandonedByAuthor { get; set; }
    /// <summary>恢复状态机当前状态（GenerationTaskState 名），null=旧任务按 Status 推导。</summary>
    public string? RecoveryState { get; set; }
    /// <summary>幂等键：章节+尝试序号+输入指纹，唯一索引防重复点击双写。</summary>
    public string? IdempotencyKey { get; set; }
    public int AttemptNumber { get; set; } = 1;
    /// <summary>乐观锁版本号，四操作转移时校验并递增。</summary>
    public int RecoveryRowVersion { get; set; }
    /// <summary>审计 trace JSON 数组：操作者/时间/操作/前后状态。</summary>
    public string? RecoveryTraceJson { get; set; }
    public BackgroundTaskType TaskType { get; set; }
    public BackgroundTaskStatus Status { get; set; } = BackgroundTaskStatus.Pending;

    /// <summary>进度百分比 0-100</summary>
    public int Progress { get; set; }

    /// <summary>当前步骤描述，如"正在分析角色关系..."</summary>
    public string? StatusMessage { get; set; }

    /// <summary>任务显示标题，如"导入《xxx》"</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>失败时的错误信息</summary>
    public string? ErrorMessage { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
