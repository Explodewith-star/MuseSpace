using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using MuseSpace.Application.Drafting.Pipeline;
using MuseSpace.Contracts.Chapters;
using MuseSpace.Infrastructure.Drafting.Steps;
using MuseSpace.Domain.Entities;

namespace MuseSpace.Infrastructure.Drafting;

/// <summary>
/// RE S2-1: Pipeline 执行器。
/// 按 Order 排序执行所有注册的 IDraftPipelineStep，
/// 任何步骤返回 false 或 ShouldAbort=true 则中止。
/// </summary>
public sealed class DraftPipeline
{
    private static readonly JsonSerializerOptions ContractJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly IEnumerable<IDraftPipelineStep> _steps;
    private readonly ILogger<DraftPipeline> _logger;

    public DraftPipeline(IEnumerable<IDraftPipelineStep> steps, ILogger<DraftPipeline> logger)
    {
        _steps = steps.OrderBy(s => s.Order);
        _logger = logger;
    }

    /// <summary>执行完整 Pipeline</summary>
    public async Task<DraftPipelineContext> RunAsync(DraftPipelineContext context, CancellationToken ct)
    {
        _logger.LogInformation("Pipeline 启动 | 章节 {ChapterId}", context.ChapterId);

        var approvedCh2 = context.Contract?.ContinuitySourcePolicy == ChapterContract.ApprovedCh2Predecessor;
        var formalNative = context.Contract?.ContinuitySourcePolicy == Llm.NativeFirstCaseApproval.Policy;
        var approvedLane = context.UsesApprovedWriterInputs;
        var ready = context.Contract;
        if (approvedLane &&
            (ready is null || (approvedCh2 ? !ValidApprovedCh2(context, ready)
                : ready is not { ContinuitySourcePolicy: ChapterContract.BlankFirstChapter, ChapterNumber: 1 }) ||
             ContractBuilder.Validate(ready).Count > 0 || context.Options is not null ||
             context.PromptVariables.Count != 0 || context.OriginalEvidence.Count != 0 ||
             context.ReviewOnlyConstraints.Count != 0 || context.RepairContext is not null ||
             context.ReviewContext is not null || context.ParagraphReview is not null ||
             context.DraftText is not null || context.DraftSummary is not null || context.OpeningScene is not null ||
             context.RenderedSystemPrompt is not null || context.RenderedUserPrompt is not null))
        {
            context.ShouldAbort = true;
            context.State = DraftState.Failed;
            context.FailureCode = "APPROVED_PROJECTION_REQUIRED";
            return context;
        }

        if (formalNative && (!Llm.LocalDotPhases.HasSession || context.Options is not null || ready is null || !Llm.NativeFirstCaseApproval.IsConfigured)) throw new Llm.LocalDotHoldException();

        if (approvedCh2)
            context.PromptVariables.Add("previous_chapter_tail", context.ApprovedCh2PredecessorText!);

        if (approvedLane && context.Trace is { } approvedTrace)
            approvedTrace.Contract = JsonSerializer.SerializeToElement(context.Contract, ContractJson);

        foreach (var step in _steps)
        {
            // Keep ordinary contexts unchanged. For this lane no current or future source step may
            // hydrate unrestricted project/chapter data, even for model-based review.
            if (approvedLane && !IsApprovedProjectionStep(step)) continue;
            if(context.Contract?.IdentityPolicy is {Version:2} && step is not (TokenBudgetStep or ContinuityContextStep or PromptCompileStep or
                LlmGenerateStep or StructuralValidateStep or SemanticJudgeStep or SummaryGroundStep or SelectedSourceEvidenceStep or CommitStep))
                continue; // one role-protocol first-draft lane; no planners, hidden context, or automatic revisions
            if (formalNative && step is not (TokenBudgetStep or ContinuityContextStep or PromptCompileStep or
                LlmGenerateStep or StructuralValidateStep or SemanticJudgeStep or SummaryGroundStep or
                SelectedSourceEvidenceStep or CommitStep)) continue;
            // Alternate scene planners can reconstruct writer prompts; their Ch2 paths are not
            // part of the literal selected-predecessor contract.
            if (approvedCh2 && step is ScenePlanStep) continue;
            ct.ThrowIfCancellationRequested();

            if (context.ShouldAbort)
            {
                _logger.LogWarning("Pipeline 中止(ShouldAbort) | Reason={Reason}", context.AbortReason);
                break;
            }

            if (!step.ShouldExecute(context))
            {
                _logger.LogDebug("Step [{Order}] {Name} 跳过", step.Order, step.Name);
                continue;
            }

            _logger.LogDebug("Step [{Order}] {Name} 开始", step.Order, step.Name);
            var sw = Stopwatch.StartNew();
            var trace = context.Trace;
            trace?.Steps.Add(new(step.Name, "Running", null));

            bool continueNext;
            try
            {
                if (context.ReportStageAsync is not null)
                    await context.ReportStageAsync(step.Name, ct);
                if (trace is not null && step.Name == "Commit" && context.SaveTraceAsync is not null)
                    await context.SaveTraceAsync(ct);
                continueNext = await step.ExecuteAsync(context, ct);
            }
            catch (Llm.LocalDotHoldException) { throw; }
            catch (Llm.ProtectedBlankPhysicalHoldException) when (context.UsesApprovedFirstChapterProjection)
            {
                sw.Stop();
                context.StepTimings[step.Name] = sw.ElapsedMilliseconds;
                CompleteTraceStep(context, step.Name, "Interrupted", sw.ElapsedMilliseconds);
                context.ShouldAbort = true;
                context.DraftValidated = false;
                context.State = DraftState.Failed;
                context.FailureCode = ChapterDraftTracker.ProtectedPhysicalHoldCode;
                context.AbortReason = ChapterDraftTracker.ProtectedPhysicalHoldMessage;
                return context;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                context.State = DraftState.Failed;
                CompleteTraceStep(context, step.Name, "Interrupted", sw.ElapsedMilliseconds);
                _logger.LogWarning("Pipeline 被取消 | Step={Name}", step.Name);
                throw;
            }
            catch (Exception ex)
            {
                sw.Stop();
                context.StepTimings[step.Name] = sw.ElapsedMilliseconds;
                CompleteTraceStep(context, step.Name, "Failed", sw.ElapsedMilliseconds);
                context.State = DraftState.Failed;
                if (ct.IsCancellationRequested)
                    ct.ThrowIfCancellationRequested();
                (context.FailureCode, context.AbortReason) = ex switch
                {
                    Llm.DeepSeekBalanceException balance => ("MODEL_BALANCE", balance.Message),
                    Llm.ApprovedProjectionRevokedException revoked => ("APPROVED_PROJECTION_REVOKED", revoked.Message),
                    Microsoft.EntityFrameworkCore.DbUpdateConcurrencyException =>
                        ("CHAPTER_CHANGED", "生成期间章节已修改，请在当前版本上重试。"),
                    ChapterDraftTraceWriteException =>
                        ("TRACE_SAVE_FAILED", "诊断快照未能保存，本次生成已停止。"),
                    _ when step.Name == "Commit" =>
                        ("SAVE_FAILED", "草稿未能保存，请稍后重试。"),
                    _ when ex.GetBaseException() is OperationCanceledException or TimeoutException =>
                        ("MODEL_TIMEOUT", "模型响应超时，请重试。"),
                    _ when step.Name is "ScenePlan" or "LlmGenerate" or "ParagraphReview" or "TargetedRepair" =>
                        ("MODEL_ERROR", "模型调用失败，请检查模型渠道后重试。"),
                    _ => ("PIPELINE_ERROR", "草稿生成步骤执行失败，请稍后重试。")
                };
                _logger.LogError(ex, "Step [{Order}] {Name} 异常", step.Order, step.Name);
                return context;
            }

            sw.Stop();
            context.StepTimings[step.Name] = sw.ElapsedMilliseconds;
            CompleteTraceStep(context, step.Name, continueNext && !context.ShouldAbort ? "Completed" : "Failed",
                sw.ElapsedMilliseconds);
            _logger.LogDebug("Step [{Order}] {Name} 完成 ({Ms}ms) → continue={Continue}",
                step.Order, step.Name, sw.ElapsedMilliseconds, continueNext);

            if (!continueNext)
            {
                _logger.LogWarning("Pipeline 中止 | Step={Name}, State={State}",
                    step.Name, context.State);
                return context;
            }
        }

        if (context.State != DraftState.Failed)
            context.State = DraftState.Completed;

        _logger.LogInformation("Pipeline 完成 | ChapterId={ChapterId}, State={State}, Timings={Timings}",
            context.ChapterId, context.State,
            string.Join(", ", context.StepTimings.Select(kv => $"{kv.Key}={kv.Value}ms")));

        return context;
    }

    private static bool ValidApprovedCh2(DraftPipelineContext ctx, ChapterContract contract) =>
        contract is { ChapterNumber: 2, ContinuationSource: { Number: 1, IsFinal: false } predecessor }
        && predecessor.OutlineId == contract.OutlineId && contract.ProjectId == ctx.ProjectId
        && contract.OutlineId == ctx.OutlineId && contract.ChapterId == ctx.ChapterId
        && !ctx.UsesApprovedFirstChapterProjection && ctx.CheckApprovedFirstChapterTargetAsync is not null
        && ctx.ApprovedCh2PredecessorText is { Length: > 0 } text
        && string.Equals(ChapterStoryText.Fingerprint(text), predecessor.TextHash, StringComparison.OrdinalIgnoreCase);

    private static bool IsApprovedProjectionStep(IDraftPipelineStep step) => step is
        TokenBudgetStep or PromptCompileStep or ScenePlanStep or LlmGenerateStep or
        StructuralValidateStep or ParagraphReviewStep or SemanticJudgeStep or TargetedRepairStep or SummaryGroundStep or CommitStep;

    private static void CompleteTraceStep(DraftPipelineContext context, string name, string status, long elapsed)
    {
        if (context.Trace is not { } trace) return;
        trace.Steps[^1] = new ChapterDraftStepTrace(name, status, elapsed);
        if (name is "ContractBuild" or "ContinuityContext" && context.Contract is not null)
            trace.Contract = JsonSerializer.SerializeToElement(context.Contract, ContractJson);
    }
}
