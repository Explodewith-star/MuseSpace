using System.Text.Json;
using Microsoft.Extensions.Logging;
using MuseSpace.Application.Abstractions.Repositories;
using MuseSpace.Application.Drafting.Pipeline;
using MuseSpace.Domain.Entities;
using MuseSpace.Domain.Enums;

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
        var chapter = await _chapterRepo.GetByIdAsync(contract.ProjectId, contract.ChapterId, ct);
        if (chapter is null)
        {
            context.ShouldAbort = true;
            context.AbortReason = "Chapter not found during commit";
            context.State = DraftState.Failed;
            return false;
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

        if (context.UsesApprovedWriterInputs &&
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

        await _chapterRepo.SaveAsync(contract.ProjectId, chapter, ct);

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
