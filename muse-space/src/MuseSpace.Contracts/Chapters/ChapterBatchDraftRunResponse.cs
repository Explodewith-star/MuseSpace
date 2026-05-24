namespace MuseSpace.Contracts.Chapters;

/// <summary>批量生成草稿任务的状态视图（前端轮询/SignalR 推送统一使用）。</summary>
public sealed class ChapterBatchDraftRunResponse
{
    public Guid Id { get; set; }
    public Guid StoryProjectId { get; set; }
    public Guid StoryOutlineId { get; set; }
    public int FromNumber { get; set; }
    public int ToNumber { get; set; }
    public int TotalCount { get; set; }
    public int CompletedCount { get; set; }
    public int FailedCount { get; set; }
    public int SkippedCount { get; set; }
    public List<Guid> FailedChapterIds { get; set; } = new();
    public Guid? CurrentChapterId { get; set; }
    public string Status { get; set; } = "Pending";
    public bool CancelRequested { get; set; }
    public bool AutoFillPlan { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? StartedAt { get; set; }
    public DateTime? FinishedAt { get; set; }
    public string? ErrorMessage { get; set; }

    // ── 执行关联与可观测性字段 ─────────────────────────────────────

    /// <summary>当前执行阶段（预定义常量见 BatchDraftStage），如 Drafting / EventExtraction。</summary>
    public string? CurrentStage { get; set; }

    /// <summary>最近一次心跳时间。</summary>
    public DateTime? LastHeartbeatAt { get; set; }

    /// <summary>心跳是否已过期（超过 3 分钟未心跳）。</summary>
    public bool IsHeartbeatStale { get; set; }

    /// <summary>已自动恢复次数。</summary>
    public int RecoveryCount { get; set; }

    /// <summary>章节级运行项摘要。</summary>
    public List<ChapterBatchDraftRunItemResponse> Items { get; set; } = new();
}

/// <summary>批次内单章运行项状态。</summary>
public sealed class ChapterBatchDraftRunItemResponse
{
    public Guid Id { get; set; }
    public Guid ChapterId { get; set; }
    public int ChapterNumber { get; set; }
    public string Status { get; set; } = "Pending";
    public DateTime? StartedAt { get; set; }
    public DateTime? FinishedAt { get; set; }
    public string? ErrorMessage { get; set; }
}
