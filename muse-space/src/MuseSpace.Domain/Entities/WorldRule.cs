namespace MuseSpace.Domain.Entities;

public class WorldRule
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid StoryProjectId { get; set; }

    /// <summary>从哪部原著提取（null = 用户原创规则）</summary>
    public Guid? SourceNovelId { get; set; }

    public string? Category { get; set; }
    public string Title { get; set; } = string.Empty;
    public string? Description { get; set; }
    public int Priority { get; set; }
    public bool IsHardConstraint { get; set; }
    /// <summary>作者标记写手可见：生成时注入写手提示词；未标记仅供评审（防真相泄露）。
    /// 默认不可见，须作者显式标记——背景规则不等于本章许可（与 DB 默认 false 一致）。</summary>
    public bool WriterVisible { get; set; }
    /// <summary>规则类型：World=世界规则（可写手可见）/ Truth=真相规则（仅供评审，强制不可见）。</summary>
    public string? RuleKind { get; set; }
    /// <summary>规则边界：适用范围与不可逾越的界限。</summary>
    public string? Boundary { get; set; }
    /// <summary>例外情形（作者确认的合法例外）。</summary>
    public string? Exceptions { get; set; }
    /// <summary>作者锁定：锁定规则每章优先注入写手、评审逐条核对。</summary>
    public bool IsLocked { get; set; }
    /// <summary>确定性硬违规短语（逗号分隔）：正文命中即评审 blocker，如「我早就死了」。</summary>
    public string? ForbiddenPhrases { get; set; }
}
