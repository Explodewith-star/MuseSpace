using Microsoft.Extensions.Logging;
using MuseSpace.Application.Abstractions.Repositories;
using MuseSpace.Application.Drafting.Pipeline;

namespace MuseSpace.Infrastructure.Drafting.Steps;

/// <summary>
/// RE S2-2 (Order=10): 从数据库加载实体，构建 ChapterContract 并挂载到 Context。
/// </summary>
public sealed class ContractBuildStep : IDraftPipelineStep
{
    public string Name => "ContractBuild";
    public int Order => 10;

    private readonly IChapterRepository _chapterRepo;
    private readonly IStoryOutlineRepository _outlineRepo;
    private readonly IStoryProjectRepository _projectRepo;
    private readonly ILogger<ContractBuildStep> _logger;

    public ContractBuildStep(
        IChapterRepository chapterRepo,
        IStoryOutlineRepository outlineRepo,
        IStoryProjectRepository projectRepo,
        ILogger<ContractBuildStep> logger)
    {
        _chapterRepo = chapterRepo;
        _outlineRepo = outlineRepo;
        _projectRepo = projectRepo;
        _logger = logger;
    }

    public async Task<bool> ExecuteAsync(DraftPipelineContext context, CancellationToken ct)
    {
        var chapter = await _chapterRepo.GetByIdAsync(context.ProjectId, context.ChapterId, ct);
        if (chapter is null)
        {
            context.ShouldAbort = true;
            context.AbortReason = $"Chapter {context.ChapterId} not found";
            context.State = DraftState.Failed;
            return false;
        }

        var outline = await _outlineRepo.GetByIdAsync(context.ProjectId, context.OutlineId, ct);
        if (outline is null)
        {
            context.ShouldAbort = true;
            context.AbortReason = $"Outline {context.OutlineId} not found";
            context.State = DraftState.Failed;
            return false;
        }

        var project = await _projectRepo.GetByIdAsync(context.ProjectId, ct);
        var outlineChapters = await _chapterRepo.GetByOutlineAsync(context.ProjectId, context.OutlineId, ct);

        var contract = ContractBuilder.Build(
            context.ProjectId, chapter, outline, outlineChapters, context.Options, project?.Genre,
            context.ContinuitySourcePolicy);

        context.Contract = contract;
        var sourcePolicyIssue = ContractBuilder.ValidateContinuitySourcePolicy(contract, context.Options);
        if (sourcePolicyIssue is null && contract.ContinuitySourcePolicy is not null && chapter.StoryOutlineId != outline.Id)
            sourcePolicyIssue = "空白首章必须绑定明确且匹配的当前大纲。";
        if (sourcePolicyIssue is not null)
        {
            context.Trace?.MaterialNotes.Add(sourcePolicyIssue);
            context.ShouldAbort = true;
            context.FailureCode = "CONTINUITY_SOURCE_POLICY_INVALID";
            context.AbortReason = sourcePolicyIssue;
            context.State = DraftState.Failed;
            return false;
        }
        var issues = ContractBuilder.Validate(contract);
        if (issues.Count > 0)
        {
            _logger.LogWarning("Contract 校验失败: {Issues}", string.Join(", ", issues));
            context.ShouldAbort = true;
            context.FailureCode = "MISSING_PLAN";
            context.AbortReason = $"Contract 校验失败: {string.Join(", ", issues)}";
            context.State = DraftState.Failed;
            return false;
        }

        _logger.LogInformation("Contract 构建完成 | 章节 {Number} ({ChapterId}), Beats={Beats}",
            contract.ChapterNumber, contract.ChapterId, contract.MustIncludePoints.Count);
        return true;
    }
}
