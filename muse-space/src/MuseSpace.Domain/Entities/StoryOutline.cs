using MuseSpace.Domain.Enums;

namespace MuseSpace.Domain.Entities;

public class StoryOutline
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid StoryProjectId { get; set; }
    public string Name { get; set; } = string.Empty;
    public GenerationMode Mode { get; set; } = GenerationMode.Original;

    /// <summary>所属故事链（null = 未归链，兼容旧数据）</summary>
    public Guid? ChainId { get; set; }

    /// <summary>链内排序序号（1,2,3...）</summary>
    public int ChainIndex { get; set; }

    /// <summary>直接前驱批次 ID（续写时用于上下文衔接）</summary>
    public Guid? PreviousOutlineId { get; set; }

    public Guid? SourceNovelId { get; set; }
    public int? SourceRangeStart { get; set; }
    public int? SourceRangeEnd { get; set; }
    public string? BranchTopic { get; set; }
    public string? ContinuationAnchor { get; set; }
    public DivergencePolicy DivergencePolicy { get; set; } = DivergencePolicy.SoftCanon;
    public int? TargetChapterCount { get; set; }
    public string? OutlineSummary { get; set; }
    /// <summary>大纲概要是否注入写手。默认仅供评审，作者显式标记后才注入：
    /// 概要是背景资料而非本章许可，可能含后文真相，未标记不得泄漏进写手/修复提示词。</summary>
    public bool WriterVisible { get; set; }

    /// <summary>创作引导会话产出的完整结构化摘要（故事立意/欲望障碍/核心转折/章节方向）。</summary>
    public string? CreativeSessionSummary { get; set; }

    /// <summary>卷结构 JSON（[{number,title,theme,chapterStart,chapterEnd}]），大纲导入/生成时落库，旧数据为空。</summary>
    public string? VolumesJson { get; set; }

    public bool IsDefault { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
