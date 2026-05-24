namespace MuseSpace.Domain.Entities;

/// <summary>
/// 章节批量草稿生成任务的运行记录。每次"批量生成 N 章"创建一行。
/// 顺序执行，单章 15 分钟超时；可中止；失败容忍（单章失败不中断后续）。
/// 通过 ExecutionJobId + LeaseOwner + LastHeartbeatAt 与执行器保持关联，
/// 由 BatchDraftRecoveryService 定期扫描心跳，自动收敛孤儿批次。
/// </summary>
public class ChapterBatchDraftRun
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid StoryProjectId { get; set; }
    public Guid StoryOutlineId { get; set; }
    public Guid? UserId { get; set; }

    /// <summary>起始章节号（含）。</summary>
    public int FromNumber { get; set; }

    /// <summary>结束章节号（含）。</summary>
    public int ToNumber { get; set; }

    /// <summary>是否跳过已有草稿的章节。</summary>
    public bool SkipChaptersWithDraft { get; set; }

    /// <summary>是否在生成草稿前自动调用 ChapterAutoPlanJob 填充写作计划。默认 true。</summary>
    public bool AutoFillPlan { get; set; } = true;

    /// <summary>批次包含的章节总数。</summary>
    public int TotalCount { get; set; }

    public int CompletedCount { get; set; }
    public int FailedCount { get; set; }
    public int SkippedCount { get; set; }

    /// <summary>失败章节 ID 列表（uuid[]）。</summary>
    public List<Guid> FailedChapterIds { get; set; } = new();

    /// <summary>当前正在处理的章节 ID（运行中可见）。</summary>
    public Guid? CurrentChapterId { get; set; }

    public ChapterBatchDraftStatus Status { get; set; } = ChapterBatchDraftStatus.Pending;

    /// <summary>用户请求中止；运行中的章节完成后会停止后续。</summary>
    public bool CancelRequested { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? StartedAt { get; set; }
    public DateTime? FinishedAt { get; set; }

    /// <summary>整体错误信息（仅在 Status=Failed 时填充）。</summary>
    public string? ErrorMessage { get; set; }

    // ── 执行关联与心跳（用于孤儿批次检测） ─────────────────────────────────

    /// <summary>绑定的 Hangfire Job Id，由提交方在入队后回填。</summary>
    public string? ExecutionJobId { get; set; }

    /// <summary>执行器最近一次心跳时间。超时说明执行器可能已失联。</summary>
    public DateTime? LastHeartbeatAt { get; set; }

    /// <summary>最近一次进度推进时间（与 LastHeartbeatAt 配合判断"慢"与"死"）。</summary>
    public DateTime? LastProgressAt { get; set; }

    /// <summary>当前执行阶段（见 BatchDraftStage 常量）。前端展示用，也用于区分慢任务与失联任务。</summary>
    public string? CurrentStage { get; set; }

    /// <summary>持有租约的执行实例标识（机器名+进程ID）。</summary>
    public string? LeaseOwner { get; set; }

    /// <summary>租约过期时间。恢复器据此判断执行器是否掉线。</summary>
    public DateTime? LeaseExpiresAt { get; set; }

    /// <summary>已自动恢复次数。超过上限后直接标记 Failed。</summary>
    public int RecoveryCount { get; set; }

    /// <summary>EF 乐观并发控制版本号，防止恢复器与执行器同时写导致覆盖。</summary>
    public uint RowVersion { get; set; }
}

public enum ChapterBatchDraftStatus
{
    Pending = 0,
    Running = 1,
    Completed = 2,
    PartiallyFailed = 3,
    Cancelled = 4,
    Failed = 5,
    /// <summary>执行器失联后由恢复器触发，正在重新入队。</summary>
    Recovering = 6,
}

/// <summary>批次执行阶段常量，由 BatchChapterDraftJob 写入 CurrentStage，前端直接显示。</summary>
public static class BatchDraftStage
{
    public const string Queued           = "Queued";
    public const string Preparing        = "Preparing";
    public const string AutoPlanning     = "AutoPlanning";
    public const string Drafting         = "Drafting";
    public const string EventExtraction  = "EventExtraction";
    public const string FactExtraction   = "FactExtraction";
    public const string PlotTracking     = "PlotTracking";
    public const string CharacterCheck   = "CharacterCheck";
    public const string StyleCheck       = "StyleCheck";
    public const string Finishing        = "Finishing";
}
