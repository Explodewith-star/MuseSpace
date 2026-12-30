using Microsoft.Extensions.Logging;
using MuseSpace.Application.Drafting.Pipeline;

namespace MuseSpace.Infrastructure.Drafting.Steps;

/// <summary>
/// RE S3-2 (Order=60): 零 LLM 成本的基础结构校验。
/// 通过后才进入昂贵的 SemanticJudge。
/// </summary>
public sealed class StructuralValidateStep : IDraftPipelineStep
{
    public string Name => "StructuralValidate";
    public int Order => 60;

    private const int MinDraftLength = 1500;

    private readonly ILogger<StructuralValidateStep> _logger;

    public StructuralValidateStep(ILogger<StructuralValidateStep> logger)
    {
        _logger = logger;
    }

    public bool ShouldExecute(DraftPipelineContext context)
        => !string.IsNullOrWhiteSpace(context.DraftText);

    public Task<bool> ExecuteAsync(DraftPipelineContext context, CancellationToken ct)
    {
        var draft = context.DraftText!;
        var contract = context.Contract!;
        var issues = new List<string>();

        if(contract.IdentityPolicy is { } identity)
        {
            var identityIssues=MuseSpace.Contracts.Chapters.ChapterIdentityPolicy.ValidateBody(identity,draft);
            if(identityIssues.Count>0)
            {
                context.Trace?.StructuralIssues.AddRange(identityIssues);
                context.ValidationIssues.AddRange(identityIssues);
                context.ShouldAbort=true;context.FailureCode="IDENTITY_POLICY_HOLD";
                context.AbortReason=string.Join("；",identityIssues);context.State=DraftState.Failed;
                return Task.FromResult(false);
            }
        }
        // 1. 最小字数：章计划目标区间下限优先（语义评审篇幅维度据此拦截并触发续写修复）
        var minLength = contract.TargetWordCountMin ?? MinDraftLength;
        if (draft.Length < minLength)
            issues.Add($"草稿长度不足: {draft.Length} < {minLength}（目标区间 {contract.TargetWordCountMin}-{contract.TargetWordCountMax}）");
        if (contract.TargetWordCountMax is { } maxLength && draft.Length > maxLength)
            issues.Add($"草稿长度超上限: {draft.Length} > {maxLength}");

        // 2. scene_text 非空（已由 LlmGenerateStep 保证，双重保险）
        if (string.IsNullOrWhiteSpace(draft))
            issues.Add("草稿内容为空");

        // 3. 后续章节信号词检测
        foreach (var sig in contract.FutureChapterSignatures)
        {
            if (draft.Contains(sig, StringComparison.Ordinal))
                issues.Add($"检测到后续章节信号词: \"{sig}\"");
        }

        if (issues.Count > 0)
        {
            context.ValidationIssues.AddRange(issues);
            context.Trace?.StructuralIssues.AddRange(issues);
            _logger.LogWarning("结构校验发现 {Count} 个问题: {Issues}",
                issues.Count, string.Join("; ", issues));
        }

        // 结构校验不阻断 Pipeline（由 SemanticJudge 做最终裁决）
        return Task.FromResult(true);
    }
}
