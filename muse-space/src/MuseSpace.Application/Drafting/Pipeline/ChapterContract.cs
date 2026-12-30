using MuseSpace.Domain.Enums;
using MuseSpace.Contracts.Chapters;

namespace MuseSpace.Application.Drafting.Pipeline;

/// <summary>
/// RE S1-2: 章节生成契约 —— 在 Pipeline 开始前从领域实体构建，
/// 不可变地传递给每个 Step，确保"该写什么、不该写什么"全程可审计。
/// 持久化为 JSON 快照存储在 Chapter.ContractSnapshot。
/// </summary>
public sealed record ChapterContract
{
    // ── 定位 ──
    public Guid ProjectId { get; init; }
    public Guid OutlineId { get; init; }
    public Guid ChapterId { get; init; }
    public int ChapterNumber { get; init; }
    public string? ChapterTitle { get; init; }

    // ── 必须完成的内容 ──
    public string? SceneGoal { get; init; }
    public ChapterIdentityPolicy? IdentityPolicy { get; init; }
    public string? Conflict { get; init; }
    public string? EmotionCurve { get; init; }
    public IReadOnlyList<string> MustIncludePoints { get; init; } = [];
    public string? PlanSummary { get; init; }
    public int? TargetWordCountMin { get; init; }
    public int? TargetWordCountMax { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string[]? ApprovedStyleRules { get; init; }

    // ── 角色约束 ──
    public IReadOnlyList<Guid> RequiredCharacterIds { get; init; } = [];

    // ── 边界约束 ──
    public IReadOnlyList<ChapterDisclosure>? Disclosures { get; init; }
    public ChapterRevealLevel? AllowedRevealLevel { get; init; }
    public IReadOnlyList<string> AllowedLocations { get; init; } = [];
    public IReadOnlyList<string> ForbiddenLocations { get; init; } = [];
    public string? BoundaryInstruction { get; init; }

    // ── 生成模式 ──
    public GenerationMode GenerationMode { get; init; }
    public DivergencePolicy DivergencePolicy { get; init; }

    // ── 原著关联 ──
    public Guid? SourceNovelId { get; init; }
    public int? SourceRangeStart { get; init; }
    public int? SourceRangeEnd { get; init; }
    public string? BranchTopic { get; init; }
    public string? ContinuationAnchor { get; init; }

    // ── 后续章节信息（仅验证用，不暴露给 Prompt） ──
    public IReadOnlyList<string> FutureChapterSignatures { get; init; } = [];

    // ── 参考文本（用户提供） ──
    public string? ReferenceText { get; init; }
    public string? ReferenceFocus { get; init; }
    public string? ReferenceStrength { get; init; }

    // ── 创作引导摘要 ──
    public string? CreativeContext { get; init; }
    public string? ProjectGenre { get; init; }

    public const string BlankFirstChapter = "BlankFirstChapter";
    public const string ApprovedCh2Predecessor = "ApprovedCh2Predecessor";
    public string? ContinuitySourcePolicy { get; init; }
    public ChapterContinuationSource? ContinuationSource { get; init; }
    // Null for legacy generation. An explicit empty array is the verified no-predecessor case.
    public SelectedPredecessorPin[]? SelectedPredecessors { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public AdoptedCollaborationPin? CollaborationPredecessor { get; init; }
}

public sealed record ChapterContinuationSource(
    Guid ChapterId, Guid OutlineId, int Number, string? Title, bool IsFinal, string TextHash);

public sealed record SelectedPredecessorPin(Guid ChapterId, Guid OutlineId, int Number, Guid TaskId,
    uint Version, string FinalSha256, string SummarySha256);

public sealed record AdoptedCollaborationPin(Guid ChapterId, Guid OutlineId, Guid SelectionId, Guid VersionId,
    Guid ReviewId, uint ChapterVersion, string Origin, string ContentSha256, string BasisSha256);
