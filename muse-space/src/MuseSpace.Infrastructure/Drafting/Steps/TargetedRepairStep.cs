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
        context.RepairRounds++;
        _logger.LogInformation("定向修复 Round {Round}/{Max}", context.RepairRounds, context.MaxRepairRounds);

        var repairInstruction = context.ValidationIssues.LastOrDefault() ?? "修复验证不通过的部分";

        var systemPrompt =
            """
            你是一个小说章节修复助手。根据修复指令，只修改有问题的段落，保留其他段落不变。
            输出完整的修复后正文（不要输出 JSON，直接输出纯文本正文）。
            """;

        var userPrompt = $"""
            ## 修复指令
            {repairInstruction}

            ## 章节目标
            {context.Contract?.SceneGoal}

            ## 当前草稿
            {context.DraftText}
            """;

        var result = await _llmClient.ChatAsync(systemPrompt, userPrompt, ct);
        if (string.IsNullOrWhiteSpace(result.Content))
        {
            _logger.LogWarning("修复 LLM 返回空内容");
            context.State = DraftState.Failed;
            context.ShouldAbort = true;
            context.AbortReason = "修复 LLM 返回空内容";
            return false;
        }

        context.DraftText = result.Content;

        // 修复后重新验证
        var verdict = await _judge.JudgeAsync(context.Contract!, context.DraftText, ct);
        _logger.LogInformation("修复后 Judge 评分: {Score:F2}, passed={Passed}",
            verdict.OverallScore, verdict.Passed);

        if (verdict.Passed)
        {
            context.State = DraftState.Validating;
            return true;
        }

        if (context.RepairRounds >= context.MaxRepairRounds)
        {
            // 修复用尽 → 拒绝
            context.ShouldAbort = true;
            context.AbortReason = $"修复 {context.MaxRepairRounds} 次后仍不通过 ({verdict.OverallScore:F2})";
            context.State = DraftState.Failed;
            _logger.LogWarning("修复耗尽，草稿被拒绝: {Reason}", context.AbortReason);
            return false;
        }

        // 还有修复机会，保持 Repairing 状态（但当前 Pipeline 是线性的，不会回到此 Step）
        // 在未来版本中可以考虑循环执行
        context.State = DraftState.Validating;
        return true;
    }
}
