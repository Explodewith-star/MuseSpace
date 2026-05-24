using MuseSpace.Domain.Entities;
using MuseSpace.Domain.Enums;

namespace MuseSpace.Infrastructure.Jobs.Internal;

public sealed class FutureChapterSignature
{
    public int ChapterNumber { get; init; }
    public string Title { get; init; } = string.Empty;
    public List<string> Signals { get; init; } = [];
}

public sealed class ChapterDraftScope
{
    public Guid ProjectId { get; init; }
    public Guid ChapterId { get; init; }
    public Guid OutlineId { get; init; }
    public int ChapterNumber { get; init; }
    public string CurrentPlanText { get; init; } = string.Empty;
    public List<string> AllowedCharacters { get; init; } = [];
    public List<string> AllowedLocations { get; init; } = [];
    /// <summary>
    /// 在后续章节计划中出现、但当前章节计划中未出现的地点标记。
    /// 用于 DraftVerifier 的位置越界检测：草稿出现此列表中的地点，则认为提前写入了后续章节内容。
    /// </summary>
    public List<string> ForbiddenLocations { get; init; } = [];
    public List<string> RequiredBeats { get; init; } = [];
    public ChapterRevealLevel AllowedRevealLevel { get; init; }
    public GenerationMode GenerationMode { get; init; } = GenerationMode.Original;
    public DivergencePolicy DivergencePolicy { get; init; } = DivergencePolicy.SoftCanon;
    public Guid? SourceNovelId { get; init; }
    public int? SourceRangeStart { get; init; }
    public int? SourceRangeEnd { get; init; }
    public string? BranchTopic { get; init; }
    public string? ContinuationAnchor { get; init; }
    public List<string> ReservedFutureBeats { get; init; } = [];
    public List<Chapter> FutureChapters { get; init; } = [];
    public List<FutureChapterSignature> FutureChapterSignatures { get; init; } = [];
    public string BoundaryInstruction { get; init; } = string.Empty;
    /// <summary>项目体裁，用于决定是否启用特定体裁的关键词守卫（如恐怖灵异）。</summary>
    public string? ProjectGenre { get; init; }
    /// <summary>创作引导会话的完整摘要（故事立意/核心冲突/章节方向），用于丰富 SceneGoal 上下文。</summary>
    public string? CreativeContext { get; init; }

    public string ToLogSummary()
        => $"outline={OutlineId}, chapter={ChapterNumber}, mode={GenerationMode}, reveal={AllowedRevealLevel}, " +
           $"sourceNovel={(SourceNovelId.HasValue ? SourceNovelId.Value : "none")}, " +
           $"requiredBeats={RequiredBeats.Count}, futureBeats={ReservedFutureBeats.Count}";
}
