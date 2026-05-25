namespace MuseSpace.Application.Drafting.Pipeline;

/// <summary>
/// RE S3-1: SemanticJudge 的单个评分维度定义。
/// </summary>
public sealed record JudgeDimension(
    string Name,
    string Description,
    double Threshold,
    bool IsBlocker);
