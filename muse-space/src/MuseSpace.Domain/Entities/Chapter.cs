using MuseSpace.Domain.Enums;

namespace MuseSpace.Domain.Entities;

public class Chapter
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid StoryProjectId { get; set; }
    public Guid StoryOutlineId { get; set; }
    public int Number { get; set; }
    public string? Title { get; set; }
    public string? Goal { get; set; }
    public string? IdentityPolicyJson { get; set; }
    public bool IdentityPolicyStale { get; set; }
    public ChapterStatus Status { get; set; } = ChapterStatus.Planned;
    public ChapterRevealLevel? AllowedRevealLevel { get; set; }
    public string? Summary { get; set; }
    public string? DraftText { get; set; }
    public string? FinalText { get; set; }
    public uint Version { get; set; }
    public Guid? LastDraftTaskId { get; set; }

    /// <summary>核心冲突</summary>
    public string? Conflict { get; set; }

    /// <summary>情感曲线（如 平静→紧张→爆发→余韵）</summary>
    public string? EmotionCurve { get; set; }

    /// <summary>关键出场角色 Id 列表</summary>
    public List<Guid> KeyCharacterIds { get; set; } = new();

    /// <summary>本章必须命中的要点</summary>
    public List<string> MustIncludePoints { get; set; } = new();
    /// <summary>章纲事件标签（逗号分隔：死亡/高潮/清算/真相/试错/入局等），供节奏预警。</summary>
    public string? PlanEventTags { get; set; }
    /// <summary>事件机制（如死亡方式「顶梁压身」），供同构机制查重。</summary>
    public string? EventMechanism { get; set; }
    /// <summary>目标字数区间（章计划，可校验；null=不强制）。</summary>
    public int? TargetWordCountMin { get; set; }
    public int? TargetWordCountMax { get; set; }

    /// <summary>
    /// 草稿生成后由 LLM 自动填写的"实际内容摘要"（一句话）。
    /// 与 <see cref="Summary"/>（规划意图摘要）区分：本字段反映实际写了什么，
    /// 供后续章节 StoryContextBuilder 构建 recentSummaries 时优先使用。
    /// </summary>
    public string? DraftSummary { get; set; }

    /// <summary>
    /// RE S1: 生成时的 ChapterContract JSON 快照，用于事后审计与回溯。
    /// </summary>
    public string? ContractSnapshot { get; set; }

    /// <summary>
    /// 导入来源的大纲建议 ID（由 OutlineSuggestionApplier 设置）。
    /// 用于在撤回/删除大纲时级联删除此章节。
    /// </summary>
    public Guid? SourceSuggestionId { get; set; }
}
