namespace MuseSpace.Contracts.CanonFacts;

public sealed class CanonFactResponse
{
    public Guid Id { get; set; }
    public Guid StoryProjectId { get; set; }
    public Guid StoryOutlineId { get; set; }
    public string FactType { get; set; } = string.Empty;
    public Guid? SubjectId { get; set; }
    public Guid? ObjectId { get; set; }
    public string FactKey { get; set; } = string.Empty;
    public string FactValue { get; set; } = string.Empty;
    public Guid? SourceChapterId { get; set; }
    public double Confidence { get; set; }
    public bool IsLocked { get; set; }
    public bool WriterVisible { get; set; }
    public Guid? InvalidatedByChapterId { get; set; }
    public string? Notes { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

public sealed class UpsertCanonFactRequest
{
    public Guid? StoryOutlineId { get; set; }
    public string FactType { get; set; } = string.Empty;
    public Guid? SubjectId { get; set; }
    public Guid? ObjectId { get; set; }
    public string FactKey { get; set; } = string.Empty;
    public string FactValue { get; set; } = string.Empty;
    public Guid? SourceChapterId { get; set; }
    public double? Confidence { get; set; }
    public bool? IsLocked { get; set; }
    /// <summary>写手可见（默认 false，Canon 可能含真相）。</summary>
    public bool? WriterVisible { get; set; }
    public Guid? InvalidatedByChapterId { get; set; }
    public string? Notes { get; set; }
}

/// <summary>从定稿章回填抽取建议：可选限定大纲，空则遍历项目全部定稿章。</summary>
public sealed class BackfillCanonFactsRequest
{
    public Guid? StoryOutlineId { get; set; }
}

/// <summary>回填结果：只生成待确认建议（ManualFinalExtraction），不直接落 Canon 表。</summary>
public sealed class BackfillCanonFactsResponse
{
    public int ScannedChapters { get; set; }
    public int CreatedSuggestions { get; set; }
    public int SkippedChapters { get; set; }
    public int EventCandidates { get; set; }
    public int FactCandidates { get; set; }
    public int ThreadCandidates { get; set; }
    public string Message { get; set; } = string.Empty;
}

/// <summary>PATCH 用：仅更新指定字段（锁定 / 解锁 / 修正取值）。</summary>
public sealed class PatchCanonFactRequest
{
    public string? FactValue { get; set; }
    public bool? IsLocked { get; set; }
    public bool? WriterVisible { get; set; }
    public Guid? InvalidatedByChapterId { get; set; }
    public string? Notes { get; set; }
}
