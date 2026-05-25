namespace MuseSpace.Application.Drafting.Pipeline;

/// <summary>
/// RE S1-4: Pipeline 步骤执行状态。
/// </summary>
public enum DraftState
{
    /// <summary>尚未开始</summary>
    Created,

    /// <summary>正在构建上下文</summary>
    BuildingContext,

    /// <summary>正在生成草稿</summary>
    Generating,

    /// <summary>正在验证草稿</summary>
    Validating,

    /// <summary>正在修复草稿</summary>
    Repairing,

    /// <summary>正在生成摘要</summary>
    Summarizing,

    /// <summary>正在执行后处理</summary>
    PostProcessing,

    /// <summary>已完成</summary>
    Completed,

    /// <summary>已失败</summary>
    Failed
}
