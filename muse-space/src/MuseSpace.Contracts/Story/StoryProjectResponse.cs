namespace MuseSpace.Contracts.Story;

public sealed class StoryProjectResponse
{
    public bool FirstCaseNativeDraft { get; set; }
    public Guid Id { get; init; }
    public string Name { get; init; } = string.Empty;
    public string? Description { get; init; }
    public string? Genre { get; init; }
    public string? NarrativePerspective { get; init; }
    /// <summary>项目大类：原创主线 / 原著续写 / 支线番外 / 扩写改写。</summary>
    public string? OutlineType { get; init => field = value == "直线番外" ? "支线番外" : value; }
    public Guid? UserId { get; init; }
    public DateTime CreatedAt { get; init; }
}
