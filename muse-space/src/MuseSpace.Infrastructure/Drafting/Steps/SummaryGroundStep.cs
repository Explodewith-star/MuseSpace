using Microsoft.Extensions.Logging;
using MuseSpace.Application.Drafting.Pipeline;
using MuseSpace.Infrastructure.Jobs.Internal;
using MuseSpace.Contracts.Chapters;
using MuseSpace.Infrastructure.Llm;

namespace MuseSpace.Infrastructure.Drafting.Steps;

/// <summary>
/// RE S3-5 (Order=80): DraftSummary 事实性校验。
/// 在 CommitStep 之前确保摘要与实际草稿内容一致。
/// </summary>
public sealed class SummaryGroundStep : IDraftPipelineStep
{
    public string Name => "SummaryGround";
    public int Order => 80;

    private readonly DraftSummaryGrounder _grounder;
    private readonly ILogger<SummaryGroundStep> _logger;

    public SummaryGroundStep(DraftSummaryGrounder grounder, ILogger<SummaryGroundStep> logger)
    {
        _grounder = grounder;
        _logger = logger;
    }

    public bool ShouldExecute(DraftPipelineContext context)
        => !string.IsNullOrWhiteSpace(context.DraftText)
           && context.DraftValidated
           && !context.ShouldAbort;

    public async Task<bool> ExecuteAsync(DraftPipelineContext context, CancellationToken ct)
    {
        context.State = DraftState.Summarizing;

        // Only the explicitly scoped role lifecycle uses the new evidence protocol.
        // Historical role-token prototype and legacy writer audits keep their original meaning.
        if(context.Contract is {IdentityPolicy:{Version:2} rolePolicy} c&&
           (context.Trace?.RequiredSummaryEvidenceProtocol is not null||
            LocalIdentityPolicyPin.RoleLifecycleExecution(c.ProjectId,c.OutlineId,c.ChapterId,c.ChapterNumber)))
        {
            bool Hold()
            {
                context.ShouldAbort=true;context.RequiresReview=true;
                context.FailureCode="ROLE_PROTOCOL_SUMMARY_HOLD";
                context.AbortReason="摘要无法以本次原正文完整证明，保留首次原稿，未保存候选。";
                context.State=DraftState.Failed;return false;
            }
            if(!LocalIdentityPolicyPin.RoleLifecycleExecution(c.ProjectId,c.OutlineId,c.ChapterId,c.ChapterNumber)||
               context.Trace is not {OriginalWriterReply:{ } raw,OriginalDraft:{ } body,
               OriginalRenderedSummary:{ } summary,SummaryEvidence:null,
               RequiredSummaryEvidenceProtocol:ChapterSummaryEvidence.Protocol} trace||
               context.SaveTraceAsync is null||body!=context.DraftText||summary!=context.DraftSummary)
                return Hold();
            var render=ChapterRoleTokenProtocol.Render(raw,rolePolicy);
            if(render is not {Valid:true,BodySpans:not null,SummarySpans:not null}||
                render.SceneText!=body||render.Summary!=summary||render.StructuredBody!=trace.OriginalStructuredBody)
                return Hold();
            trace.SummaryEvidence=await _grounder.GroundWithEvidenceAsync(body,summary,render.BodySpans,render.SummarySpans,ct);
            await context.SaveTraceAsync(ct);
            return ChapterSummaryEvidence.ValidateTrace(trace,rolePolicy)||Hold();
        }

        var grounded = await _grounder.GroundAsync(
            context.DraftText!, context.DraftSummary, ct);

        if(context.Contract?.IdentityPolicy?.Version==2 &&
            (context.Trace?.OriginalRenderedSummary is not { } first || grounded!=first || context.DraftSummary!=first))
        {
            // A freely corrected summary would lose token provenance. No second summary/repair request.
            context.ShouldAbort=true;context.RequiresReview=true;context.FailureCode="ROLE_PROTOCOL_SUMMARY_HOLD";
            context.AbortReason="角色ID原型摘要未能按原渲染文本确认，保留原稿，未保存候选。";
            context.State=DraftState.Failed;return false;
        }
        if (grounded != context.DraftSummary)
        {
            _logger.LogInformation("DraftSummary 被校正");
            context.DraftSummary = grounded;
        }

        return true;
    }
}
