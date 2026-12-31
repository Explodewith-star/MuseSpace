namespace MuseSpace.Contracts.Outlines;

/// <summary>大纲卷信息（卷序/标题/theme/起止章/案列表），导入落库后可读回。
/// 层级：卷 → 案 → 章。案为卷内叙事单元（如单元案小说每案一段章节区间），
/// 旧数据无 Cases 时为空列表，向后兼容。</summary>
public sealed class OutlineVolumeDto
{
    public int Number { get; init; }
    public string Title { get; init; } = string.Empty;
    public string Theme { get; init; } = string.Empty;
    public int? ChapterStart { get; init; }
    public int? ChapterEnd { get; init; }
    public List<OutlineCaseDto> Cases { get; init; } = [];
}

/// <summary>卷内案信息（案序/标题/theme/起止章）。</summary>
public sealed class OutlineCaseDto
{
    public int Number { get; init; }
    public string Title { get; init; } = string.Empty;
    public string Theme { get; init; } = string.Empty;
    public int? ChapterStart { get; init; }
    public int? ChapterEnd { get; init; }
}
