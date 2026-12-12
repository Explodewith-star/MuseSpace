using Microsoft.Extensions.Logging;
using MuseSpace.Application.Abstractions.Llm;
using MuseSpace.Application.Drafting.Pipeline;

namespace MuseSpace.Infrastructure.Drafting.Steps;

/// <summary>
/// RE S3-4 (Order=75): 定向段落修复。
/// 仅在 SemanticJudge 评分 0.4-0.7 时触发，最多修复 MaxRepairRounds 次。
/// </summary>
public sealed class TargetedRepairStep : IDraftPipelineStep
{
    public string Name => "TargetedRepair";
    public int Order => 75;

    private readonly ILlmClient _llmClient;
    private readonly SemanticJudge _judge;
    private readonly ILogger<TargetedRepairStep> _logger;

    public TargetedRepairStep(ILlmClient llmClient, SemanticJudge judge, ILogger<TargetedRepairStep> logger)
    {
        _llmClient = llmClient;
        _judge = judge;
        _logger = logger;
    }

    public bool ShouldExecute(DraftPipelineContext context)
        => context.State == DraftState.Repairing
           && context.RepairRounds < context.MaxRepairRounds;

    public async Task<bool> ExecuteAsync(DraftPipelineContext context, CancellationToken ct)
    {
        const string systemPrompt = """
            你是小说章节修复助手。根据修复指令修改有问题的段落，保留其他段落。
            输出完整的修复后正文，不要输出 JSON。
            """;

        var contract = context.Contract!;
        var instruction = context.ValidationIssues.LastOrDefault();
        var failureReason = "草稿修复后仍未通过章节计划校验";
        var reviewUnavailable = false;

        while (context.RepairRounds < context.MaxRepairRounds)
        {
            context.RepairRounds++;
            var userPrompt = $"""
                ## 修复指令
                {instruction}

                ## 章节目标和章纲概要
                {contract.SceneGoal}
                {contract.PlanSummary}
                {string.Join("\n", contract.MustIncludePoints.Select(AuthorRequirement.ForWriter))}

                ## 本章边界
                {contract.BoundaryInstruction}

                ## 同一版本的约束与证据
                {context.ReviewContext}

                ## 当前草稿
                {context.DraftText}
                """;

            var repairs = context.Trace?.Repairs;
            if (repairs is not null)
            {
                repairs.Add(new(context.RepairRounds, instruction, null, systemPrompt, userPrompt));
                if (context.SaveTraceAsync is not null)
                    await context.SaveTraceAsync(ct);
            }
            var result = await _llmClient.ChatAsync(systemPrompt, userPrompt, ct);
            if (string.IsNullOrWhiteSpace(result.Content))
            {
                failureReason = "未获得修复后的草稿正文。" + failureReason;
                break;
            }

            context.DraftText = result.Content;
            if (repairs is not null)
                repairs[^1] = repairs[^1] with { Output = result.Content };
            context.DraftSummary = null;
            var verdict = await _judge.JudgeAsync(contract, context.DraftText, ct, context.ReviewContext, context);
            context.ValidationScores = verdict.Scores;
            _logger.LogInformation("草稿第 {Round} 次修复后校验: passed={Passed}", context.RepairRounds, verdict.Passed);

            if (verdict.Passed)
            {
                context.DraftValidated = true;
                context.State = DraftState.Validating;
                return true;
            }

            failureReason = verdict.ViolationEvidence ?? failureReason;
            reviewUnavailable = verdict.ReviewUnavailable;
            if (reviewUnavailable) break;
            instruction = $"{verdict.ViolationEvidence}\n{verdict.RepairInstruction}".Trim();
        }

        context.RequiresReview = true;
        context.FailureCode = reviewUnavailable ? "VALIDATION_UNAVAILABLE" : "VALIDATION_REJECTED";
        context.ShouldAbort = true;
        context.AbortReason = failureReason;
        context.State = DraftState.Failed;
        return false;
    }
}
