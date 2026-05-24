namespace MuseSpace.Domain.Entities;

/// <summary>
/// 批次内单章运行项。每个批次提交时按章节数量同步创建，
/// 提供章节级检查点，支持恢复时跳过已完成章节。
/// </summary>
public class ChapterBatchDraftRunItem
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>所属批次。</summary>
    public Guid RunId { get; set; }

    /// <summary>对应章节。</summary>
    public Guid ChapterId { get; set; }

    /// <summary>章节编号（便于排序和前端展示）。</summary>
    public int ChapterNumber { get; set; }

    public ChapterBatchItemStatus Status { get; set; } = ChapterBatchItemStatus.Pending;

    public DateTime? StartedAt { get; set; }
    public DateTime? FinishedAt { get; set; }

    /// <summary>失败原因（仅 Status=Failed 时填充）。</summary>
    public string? ErrorMessage { get; set; }

    // Navigation
    public ChapterBatchDraftRun? Run { get; set; }
}

public enum ChapterBatchItemStatus
{
    Pending        = 0,
    Planning       = 1,
    Drafting       = 2,
    PostProcessing = 3,
    Completed      = 4,
    Failed         = 5,
    Skipped        = 6,
}
