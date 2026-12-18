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

    // A missing event has no replacement span. Even for a contradiction, a shared
    // noun or a repeated action is not evidence that both readers meant the same line.
    private static bool SameSpan(string paragraph, string evidence, string text, string point)
    {
        static string WithoutStop(string value) => value.Trim().TrimEnd('。', '！', '？', '，', '；', '.', '!', '?', ',', ';');
        var span = WithoutStop(paragraph);
        if (span.Length < 2 || !span.Equals(WithoutStop(evidence), StringComparison.Ordinal)) return false;
        if (AuthorRequirement.RequiredAlias(point) is { } alias && !span.Contains(alias, StringComparison.Ordinal))
            return false;
        var start = text.IndexOf(span, StringComparison.Ordinal);
        return start >= 0 && start == text.LastIndexOf(span, StringComparison.Ordinal);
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

        if (verdict.EndBoundaryFailureCode is { } boundaryCode)
        {
            context.ShouldAbort = context.RequiresReview = true;
            context.DraftValidated = false;
            context.State = DraftState.Failed;
            context.FailureCode = boundaryCode;
            context.AbortReason = verdict.Scores.FirstOrDefault(s => s.DimensionName == EndBoundaryReview.Violation)?.Evidence
                ?? verdict.ViolationEvidence;
            return false;
        }

        if (context.ParagraphReview is { } audit &&
            (audit.TextHash != Domain.Entities.ChapterStoryText.Fingerprint(context.DraftText!) ||
             audit.Issues.Any(i => i.Kind == "conflict" && !verdict.RepairIndexes().Contains(i.Point))))
        {
            context.ShouldAbort = context.RequiresReview = true;
            context.FailureCode = "VALIDATION_UNAVAILABLE";
            context.AbortReason = "分段与整章审核依据不一致，已停止修改，请核对两份结果。";
            context.State = DraftState.Failed;
            return false;
        }

        if (verdict.Passed)
        {
            context.DraftValidated = true;
            return true;
        }

        if (!verdict.ReviewUnavailable && verdict.OverallScore >= 0.4 && context.RepairRounds < context.MaxRepairRounds)
        {
            // 可修复范围 → 交给 TargetedRepairStep 处理
            if (context.ParagraphReview is { } review)
            {
                // The original whole-chapter reviewer and paragraph reader must cite the same action.
                var located = review.Issues.Where(i => i.Kind == "conflict" && verdict.MustIncludeChecks.Any(p =>
                    p.Index == i.Point && p.Met == false && p.Finding == "contradicted" && p.EvidenceFound &&
                    p.EvidenceExcerpts?.Any(q => SameSpan(i.Quote, q, context.DraftText!,
                        context.Contract!.MustIncludePoints[i.Point - 1])) == true)).ToArray();
                if (located.Length == 0 || !verdict.RepairIndexes().ToHashSet().SetEquals(located.Select(i => i.Point)))
                {
                    context.ShouldAbort = context.RequiresReview = true;
                    context.State = DraftState.Failed;
                    context.FailureCode = "VALIDATION_REJECTED";
                    context.AbortReason = "未能定位所有缺陷的共同原文，保留初稿供人工复核。";
                    return false;
                }
                context.ParagraphReview = review with { Issues = located };
            }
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
