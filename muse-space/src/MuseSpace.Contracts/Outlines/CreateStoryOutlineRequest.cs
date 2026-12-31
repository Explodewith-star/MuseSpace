namespace MuseSpace.Contracts.Outlines;

public sealed class CreateStoryOutlineRequest
{
    public string Name { get; init; } = string.Empty;
    public string Mode { get; init; } = "Original";
    public Guid? ChainId { get; init; }
    public Guid? PreviousOutlineId { get; init; }
    public Guid? SourceNovelId { get; init; }
    public int? SourceRangeStart { get; init; }
    public int? SourceRangeEnd { get; init; }
    public string? BranchTopic { get; init; }
    public string? ContinuationAnchor { get; init; }
    public string? DivergencePolicy { get; init; }
    public int? TargetChapterCount { get; init; }
    public string? OutlineSummary { get; init; }
    // 默认仅供评审；作者显式传 true 才把大纲概要注入写手（背景≠本章许可）。
    public bool WriterVisible { get; init; }
    public List<OutlineVolumeDto>? Volumes { get; init; }
}
