using Microsoft.Extensions.Logging;
using MuseSpace.Application.Drafting.Pipeline;
using MuseSpace.Domain.Enums;

namespace MuseSpace.Infrastructure.Drafting.Steps;

/// <summary>
/// RE S3-3 (Order=70): 调用 SemanticJudge 做多维度语义验证。
/// 根据评分决定通过/修复/拒绝。
/// </summary>
public sealed class SemanticJudgeStep : IDraftPipelineStep
{
    public string Name => "SemanticJudge";
    public int Order => 70;

    private readonly SemanticJudge _judge;
    private readonly ILogger<SemanticJudgeStep> _logger;

    public SemanticJudgeStep(SemanticJudge judge, ILogger<SemanticJudgeStep> logger)
    {
        _judge = judge;
        _logger = logger;
    }

    public bool ShouldExecute(DraftPipelineContext context)
        => !string.IsNullOrWhiteSpace(context.DraftText) && context.Contract is not null;

    public async Task<bool> ExecuteAsync(DraftPipelineContext context, CancellationToken ct)
    {
        var verdict = await _judge.JudgeAsync(context.Contract!, context.DraftText!, ct, context.ReviewContext, context);
        context.ValidationScores = verdict.Scores;

        _logger.LogInformation(
            "SemanticJudge 结果: overall={Score:F2}, passed={Passed}, scores=[{Scores}]",
            verdict.OverallScore,
            verdict.Passed,
            string.Join(", ", verdict.Scores.Select(s => $"{s.DimensionName}={s.Score:F2}")));

        if (verdict.Passed)
        {
            context.DraftValidated = true;
            return true;
        }

        if (!verdict.ReviewUnavailable && verdict.OverallScore >= 0.4 && context.RepairRounds < context.MaxRepairRounds)
        {
            // 可修复范围 → 交给 TargetedRepairStep 处理
            context.RepairDimensions = verdict.BlockingDimensions;
            context.RepairPointIndexes = verdict.RepairIndexes();
            context.ValidationIssues.Add($"{verdict.ViolationEvidence}\n{verdict.RepairInstruction}".Trim());
            context.State = DraftState.Repairing;
            context.RequiresReview = true;
            // 不中止，让 TargetedRepairStep 接手
            return true;
        }

        // 严重违规 → 拒绝
        context.ShouldAbort = true;
        context.RequiresReview = true;
        context.FailureCode = verdict.ReviewUnavailable ? "VALIDATION_UNAVAILABLE" : "VALIDATION_REJECTED";
        context.AbortReason = verdict.ViolationEvidence ?? "草稿与章节计划不一致";
        context.State = DraftState.Failed;
        _logger.LogWarning("草稿被拒绝: {Reason}", context.AbortReason);
        return false;
    }
}
