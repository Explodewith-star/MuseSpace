using MuseSpace.Contracts.Chapters;

namespace MuseSpace.Application.Drafting.Pipeline;

/// <summary>
/// RE S3-1: SemanticJudge 多维度验证结果。
/// </summary>
public sealed class ValidationVerdict
{
    /// <summary>各维度评分</summary>
    public IReadOnlyList<DimensionScore> Scores { get; init; } = [];
    public IReadOnlyList<string> BlockingDimensions { get; init; } = [];
    public IReadOnlyList<ChapterDraftPointTrace> MustIncludeChecks { get; init; } = [];
    public string? EndBoundaryFailureCode { get; init; }
    public bool ReviewUnavailable => Scores.Count == 0 ||
        MustIncludeChecks.Any(point => point.Met is null || (point.Met == true && !point.EvidenceFound));

    // Never send reviewer prose to the isolated writer. An unresolved check blocks any edit.
    public int[] RepairIndexes() => ReviewUnavailable || EndBoundaryFailureCode is not null ? [] : MustIncludeChecks
        .Where(p => p.Met == false || p.LiteralMatched == false).Select(p => p.Index).ToArray();

    /// <summary>整体加权平均分 (0-1)</summary>
    public double OverallScore { get; init; }

    /// <summary>是否通过（所有 Blocker 维度均达标 + overall ≥ 0.7）</summary>
    public bool Passed { get; init; }

    /// <summary>修复指令（当 0.4 ≤ overall < 0.7 时由 Judge 生成）</summary>
    public string? RepairInstruction { get; init; }

    /// <summary>违规证据摘要</summary>
    public string? ModelEvidence { get; init; }
    public IReadOnlyList<string> ProgramChecks { get; init; } = [];
    public string? ViolationEvidence { get; init; }
}

/// <summary>单个维度的评分结果</summary>
public sealed record DimensionScore(
    string DimensionName,
    double Score,
    bool IsBlocker,
    string? Evidence);
