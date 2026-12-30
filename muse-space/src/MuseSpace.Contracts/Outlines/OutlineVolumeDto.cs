namespace MuseSpace.Contracts.Outlines;

/// <summary>大纲卷信息（卷序/标题/theme/起止章），导入落库后可读回。</summary>
public sealed class OutlineVolumeDto
{
    public int Number { get; init; }
    public string Title { get; init; } = string.Empty;
    public string Theme { get; init; } = string.Empty;
    public int? ChapterStart { get; init; }
    public int? ChapterEnd { get; init; }
}
