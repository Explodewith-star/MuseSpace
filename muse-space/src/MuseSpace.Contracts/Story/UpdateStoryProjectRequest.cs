namespace MuseSpace.Contracts.Story;

/// <summary>项目元数据更新（改名/归档标记/描述修正）。null 字段不修改。</summary>
public sealed class UpdateStoryProjectRequest
{
    public string? Name { get; init; }
    public string? Description { get; init; }
    public string? Genre { get; init; }
    public string? NarrativePerspective { get; init; }
    public string? OutlineType { get; init; }
}
