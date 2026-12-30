namespace MuseSpace.Contracts.Chapters;

/// <summary>四操作请求：乐观锁版本 + 幂等键（可选，服务端按章节+尝试+输入指纹生成）。</summary>
public sealed class TaskRecoveryRequest
{
    public int? ExpectedRowVersion { get; init; }
    public string? IdempotencyKey { get; init; }
    /// <summary>确认失败后重生成必须为 true（二次确认，防双写定稿）。</summary>
    public bool Confirm { get; init; }
}

public sealed class TaskRecoveryResponse
{
    public Guid TaskId { get; init; }
    public Guid? NewTaskId { get; init; }
    public string State { get; init; } = string.Empty;
    public string StateLabel { get; init; } = string.Empty;
    public int AttemptNumber { get; init; }
    public int RowVersion { get; init; }
    public string? IdempotencyKey { get; init; }
    public bool HasSavedResult { get; init; }
    public bool CanRecheck { get; init; } = true;
    public bool CanSafeRetry { get; init; }
    public bool CanRestoreSaved { get; init; }
    public bool CanConfirmFailedRegenerate { get; init; }
    public string Message { get; init; } = string.Empty;
    public string? TraceJson { get; init; }
}
