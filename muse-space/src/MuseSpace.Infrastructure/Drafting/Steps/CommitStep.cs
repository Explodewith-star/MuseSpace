using System.Text.Json;
using Microsoft.Extensions.Logging;
using MuseSpace.Application.Abstractions.Repositories;
using MuseSpace.Application.Drafting.Pipeline;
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

    public bool ShouldExecute(DraftPipelineContext context)
    {
        // 仅当有草稿且未被中止时执行
        return !string.IsNullOrWhiteSpace(context.DraftText) && !context.ShouldAbort;
    }

    public async Task<bool> ExecuteAsync(DraftPipelineContext context, CancellationToken ct)
    {
        var contract = context.Contract!;
        var chapter = await _chapterRepo.GetByIdAsync(contract.ProjectId, contract.ChapterId, ct);
        if (chapter is null)
        {
            context.ShouldAbort = true;
            context.AbortReason = "Chapter not found during commit";
            context.State = DraftState.Failed;
            return false;
        }

        chapter.DraftText = context.DraftText;

        // RE S1: 持久化 Contract JSON 快照
        if (context.Contract is not null)
        {
            chapter.ContractSnapshot = JsonSerializer.Serialize(context.Contract,
                new JsonSerializerOptions { WriteIndented = false, PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        }

        // DraftSummary 已由 SummaryGroundStep(Order=80) 完成事实性校验，直接写入
        if (!string.IsNullOrWhiteSpace(context.DraftSummary))
        {
            chapter.DraftSummary = context.DraftSummary;
        }

        if (chapter.Status == ChapterStatus.Planned)
            chapter.Status = ChapterStatus.Drafting;

        await _chapterRepo.SaveAsync(contract.ProjectId, chapter, ct);

        context.State = DraftState.PostProcessing;
        _logger.LogInformation("Commit 完成 | 章节 {Number}, Status={Status}",
            chapter.Number, chapter.Status);
        return true;
    }
}
