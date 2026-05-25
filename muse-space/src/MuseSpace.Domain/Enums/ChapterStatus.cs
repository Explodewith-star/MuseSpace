namespace MuseSpace.Domain.Enums;

public enum ChapterStatus
{
    Planned,
    Drafting,
    Revising,
    Finalized,

    /// <summary>
    /// RE S0-2: 草稿验证未通过且修复失败，等待用户手动审查/重新生成。
    /// 该状态下 DraftText 为 null，不会污染后续章节上下文。
    /// </summary>
    AwaitingReview,

    /// <summary>
    /// RE S2-9: 草稿已生成并通过验证，但后处理（事件/事实提取等）部分失败。
    /// DraftText 有效，允许手动触发重跑后处理。
    /// </summary>
    PartiallyProcessed,
}
