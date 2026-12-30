namespace MuseSpace.Domain.Entities;

/// <summary>知识台账条目（round2-①）：谁在何时知道了什么。FactKey 相同者构成设定演变时间线。</summary>
public class KnowledgeEntry
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid StoryProjectId { get; set; }
    public Guid? CharacterId { get; set; }
    public string CharacterName { get; set; } = string.Empty;
    /// <summary>事实键，如「体温代价」「王姐身份」；同键多条按 ValidFromChapter 构成演变。</summary>
    public string FactKey { get; set; } = string.Empty;
    public string Fact { get; set; } = string.Empty;
    /// <summary>触发关键词（逗号分隔，Lorebook 式触发注入）。</summary>
    public string? Keywords { get; set; }
    public int ValidFromChapter { get; set; }
    public int? ValidToChapter { get; set; }
    public int? SourceChapterNumber { get; set; }
    public double Confidence { get; set; } = 1.0;
    /// <summary>Pending / Confirmed / Rejected。自动抽取为 Pending，作者确认才注入。</summary>
    public string Status { get; set; } = "Pending";
    public bool WriterVisible { get; set; } = true;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>盲读评审记录（round2-③）：逐章分数/问题分类/门槛，评审与生成角色隔离由录入方保证。</summary>
public class BlindReview
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid StoryProjectId { get; set; }
    public Guid ChapterId { get; set; }
    public int ChapterNumber { get; set; }
    public string Reviewer { get; set; } = string.Empty;
    public double Score { get; set; }
    public string? DimensionsJson { get; set; }
    public string? Issues { get; set; }
    public double Threshold { get; set; } = 9.0;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>章节文本版本快照（round2-⑦）：草稿/定稿任意时点快照，可 diff/回滚。</summary>
public class ChapterTextVersion
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid StoryProjectId { get; set; }
    public Guid ChapterId { get; set; }
    /// <summary>Draft / Final</summary>
    public string Source { get; set; } = "Draft";
    public string Label { get; set; } = string.Empty;
    public string Text { get; set; } = string.Empty;
    public string TextHash { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
