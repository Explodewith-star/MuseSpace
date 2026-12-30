using System.Text.Json;
using Microsoft.Extensions.Logging;
using MuseSpace.Application.Abstractions.Repositories;
using MuseSpace.Application.Drafting.Pipeline;
using MuseSpace.Domain.Entities;
using MuseSpace.Domain.Enums;
using MuseSpace.Infrastructure.Llm;
using MuseSpace.Infrastructure.Persistence.Repositories;

namespace MuseSpace.Infrastructure.Drafting.Steps;

/// <summary>
/// RE S2-7 (Order=90): 将生成结果写入 Chapter 实体。
/// DraftSummary 已由 SummaryGroundStep(Order=80) 完成事实性校验，此处直接使用。
/// </summary>
public sealed class CommitStep : IDraftPipelineStep
{
    public string Name => "Commit";
    public int Order => 90;

    private readonly IChapterRepository _chapterRepo;
    private readonly ILogger<CommitStep> _logger;

    public CommitStep(
        IChapterRepository chapterRepo,
        ILogger<CommitStep> logger)
    {
        _chapterRepo = chapterRepo;
        _logger = logger;
    }

    public bool ShouldExecute(DraftPipelineContext context) => !context.ShouldAbort;

    public async Task<bool> ExecuteAsync(DraftPipelineContext context, CancellationToken ct)
    {
        if (!context.DraftValidated || string.IsNullOrWhiteSpace(context.DraftText))
        {
            context.ShouldAbort = true;
            context.RequiresReview = true;
            context.AbortReason = "草稿尚未通过章节计划校验";
            context.State = DraftState.Failed;
            return false;
        }

        var contract = context.Contract!;
        if(contract.IdentityPolicy is {Version:2} confirmedRoles)
        {
            var rendered = context.Trace?.OriginalWriterReply is { } firstReply
                ? MuseSpace.Contracts.Chapters.ChapterRoleTokenProtocol.Render(firstReply,confirmedRoles) : null;
            if(rendered is not { Valid:true }||rendered.SceneText!=context.DraftText||
                rendered.Summary!=context.DraftSummary||rendered.StructuredBody!=context.Trace?.OriginalStructuredBody)
            {
                context.ShouldAbort=true;context.RequiresReview=true;context.FailureCode="ROLE_PROTOCOL_RENDER_MISMATCH";
                context.State=DraftState.Failed;return false;
            }
        }
        if(contract.IdentityPolicy is {Version:2} evidencePolicy&&
           (context.Trace?.RequiredSummaryEvidenceProtocol is not null||
            LocalIdentityPolicyPin.RoleLifecycleExecution(contract.ProjectId,contract.OutlineId,contract.ChapterId,contract.ChapterNumber))&&
           (!LocalIdentityPolicyPin.RoleLifecycleExecution(contract.ProjectId,contract.OutlineId,contract.ChapterId,contract.ChapterNumber)||
            !MuseSpace.Contracts.Chapters.ChapterSummaryEvidence.ValidateTrace(context.Trace,evidencePolicy)))
        {
            context.ShouldAbort=true;context.RequiresReview=true;context.FailureCode="ROLE_PROTOCOL_SUMMARY_HOLD";
            context.AbortReason="缺少已验证的原正文摘要证据，未保存候选。";
            context.State=DraftState.Failed;return false;
        }
        if(contract.IdentityPolicy is {Version:2} && (context.Trace?.OriginalWriterProtocol!=MuseSpace.Contracts.Chapters.ChapterRoleTokenProtocol.Version||
             context.Trace.OriginalRenderedDraftSha256!=MuseSpace.Contracts.Chapters.ChapterIdentityPolicy.SHA(context.DraftText!)||
             context.Trace.OriginalDraft!=context.DraftText||context.Trace.OriginalStructuredBody is null||
             context.DraftSummary is null||context.Trace.OriginalRenderedSummary!=context.DraftSummary||
             context.Trace.OriginalRenderedSummarySha256!=MuseSpace.Contracts.Chapters.ChapterIdentityPolicy.SHA(context.DraftSummary)||
             !LocalIdentityPolicyPin.RoleWriterAllowed(contract.ProjectId,contract.OutlineId,contract.ChapterId,contract.ChapterNumber,contract.ContinuitySourcePolicy)))
        {
            context.ShouldAbort=true;context.RequiresReview=true;context.FailureCode="ROLE_PROTOCOL_PROVENANCE_HOLD";
            context.State=DraftState.Failed;return false;
        }
        if(contract.IdentityPolicy is { } identity && MuseSpace.Contracts.Chapters.ChapterIdentityPolicy.ValidateBody(identity,context.DraftText!) is {Count:>0} violations)
        {
            context.Trace?.StructuralIssues.AddRange(violations);
            context.ValidationIssues.AddRange(violations);
            context.ShouldAbort=true;context.FailureCode="IDENTITY_POLICY_HOLD";
            context.AbortReason=string.Join("；",violations);context.State=DraftState.Failed;
            return false;
        }
        var chapter = await _chapterRepo.GetByIdAsync(contract.ProjectId, contract.ChapterId, ct);
        if (chapter is null)
        {
            context.ShouldAbort = true;
            context.AbortReason = "Chapter not found during commit";
            context.State = DraftState.Failed;
            return false;
        }

        if(contract.IdentityPolicy is {Version:2} rolePolicy &&
            (!LocalIdentityPolicyPin.Matches(chapter)||chapter.IdentityPolicyJson!=MuseSpace.Contracts.Chapters.ChapterIdentityPolicy.Serialize(rolePolicy)))
        {
            context.ShouldAbort=true;context.RequiresReview=true;context.FailureCode="ROLE_PROTOCOL_REVOKED";
            context.State=DraftState.Failed;return false;
        }
        if (context.ExpectedChapterVersion is { } version && chapter.Version != version)
        {
            context.ShouldAbort = true;
            context.FailureCode = "CHAPTER_CHANGED";
            context.AbortReason = "生成期间章节已修改，请在当前版本上重试。";
            context.State = DraftState.Failed;
            return false;
        }

        if (contract.ContinuitySourcePolicy != ChapterContract.ApprovedCh2Predecessor && contract.ContinuationSource is { } source)
        {
            var previous = await _chapterRepo.GetSnapshotAsync(contract.ProjectId, source.ChapterId, ct);
            if (previous is null || previous.Number != source.Number || previous.StoryOutlineId != source.OutlineId
                || !ChapterStoryText.Matches(previous, source.TextHash))
            {
                context.ShouldAbort = true;
                context.RequiresReview = true;
                context.FailureCode = "CHAPTER_CHANGED";
                context.AbortReason = "生成期间续写依据已更新，请按前章当前正文重新生成。";
                context.State = DraftState.Failed;
                return false;
            }
        }

        if (LocalDotPhases.HasSession)
        {
            if (contract.SelectedPredecessors is not { } pinned) throw new LocalDotHoldException();
            foreach (var p in pinned)
            {
                var prior = await _chapterRepo.GetSnapshotAsync(contract.ProjectId, p.ChapterId, ct);
                if (prior is null || prior.StoryOutlineId != p.OutlineId || prior.Number != p.Number
                    || prior.Status != ChapterStatus.Finalized || prior.LastDraftTaskId != p.TaskId
                    || prior.Version != p.Version || prior.FinalText is null || prior.DraftSummary is null
                    || ChapterStoryText.Fingerprint(prior.FinalText) != p.FinalSha256
                    || ChapterStoryText.Fingerprint(prior.DraftSummary) != p.SummarySha256)
                    throw new LocalDotHoldException();
            }
        }

        if ((context.UsesApprovedWriterInputs || context.Contract?.ContinuitySourcePolicy == NativeFirstCaseApproval.Policy) &&
            (context.CheckApprovedFirstChapterTargetAsync is not { } stillApproved || !await stillApproved(ct)))
        {
            context.ShouldAbort = true;
            context.State = DraftState.Failed;
            context.FailureCode = "APPROVED_PROJECTION_REVOKED";
            context.AbortReason = "受保护任务的授权、来源或目标已失效，未保存。";
            return false;
        }

        chapter.DraftText = context.DraftText;
        chapter.StoryOutlineId = contract.OutlineId;
        chapter.LastDraftTaskId = context.TaskId;

        // RE S1: 持久化 Contract JSON 快照
        if (context.Contract is not null)
        {
            chapter.ContractSnapshot = JsonSerializer.Serialize(context.Contract,
                new JsonSerializerOptions { WriteIndented = false, PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        }

        chapter.DraftSummary = context.DraftSummary;

        if (chapter.Status is ChapterStatus.Planned or ChapterStatus.AwaitingReview)
            chapter.Status = ChapterStatus.Drafting;

        if (LocalDotPhases.HasSession)
        {
            var scope = LocalDotPhases.ReadScope() ?? throw new LocalDotHoldException();
            if (_chapterRepo is not EfChapterRepository local || context.ExpectedChapterVersion is not uint expected
                || context.TaskId is not Guid task || task == Guid.Empty || string.IsNullOrWhiteSpace(chapter.DraftSummary)
                || contract.SelectedPredecessors is not { } sourcePins || !await local.SavePrivateDraftAsync(
                    contract.ProjectId, contract.OutlineId, chapter, expected, task, scope.Owner, sourcePins,
                    context.Trace?.SelectedSourceEvidence, scope, context.Trace?.RecoveryAttempt,
                    NativeFirstCaseApproval.SyntheticRetryConfigured, ct))
                throw new LocalDotHoldException();
            if (NativeFirstCaseApproval.SyntheticRetryConfigured && context.Trace is { } syntheticTrace)
                syntheticTrace.SyntheticRetrySavedVersion = chapter.Version;
        }
        else if (_chapterRepo is EfChapterRepository tracked && context.TaskId is Guid trackedTask &&
            context.ExpectedChapterVersion is uint trackedVersion && !context.UsesApprovedWriterInputs &&
            contract.ContinuitySourcePolicy != ChapterContract.ApprovedCh2Predecessor)
        {
            if (!await tracked.SaveTrackedDraftAsync(chapter, trackedVersion, trackedTask, contract.ContinuationSource, ct))
            {
                context.ShouldAbort = true;
                context.RequiresReview = true;
                context.FailureCode = "CHAPTER_CHANGED";
                context.AbortReason = "任务时限、章节版本或权限已变化。草稿未写入，请核查原任务。";
                context.State = DraftState.Failed;
                return false;
            }
        }
        else await _chapterRepo.SaveAsync(contract.ProjectId, chapter, ct);

        if (context.Trace is { } trace)
        {
            trace.SavedTextHash = ChapterStoryText.Fingerprint(context.DraftText);
            trace.SavedSummary = context.DraftSummary;
        }
        context.State = DraftState.PostProcessing;
        _logger.LogInformation("Commit 完成 | 章节 {Number}, Status={Status}",
            chapter.Number, chapter.Status);
        return true;
    }
}
