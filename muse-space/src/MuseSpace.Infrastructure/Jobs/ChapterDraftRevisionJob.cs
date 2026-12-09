using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Hangfire;
using MuseSpace.Application.Abstractions.Llm;
using MuseSpace.Application.Abstractions.Notifications;
using MuseSpace.Application.Abstractions.Repositories;
using MuseSpace.Application.Abstractions.Skills;
using MuseSpace.Contracts.Chapters;
using MuseSpace.Domain.Entities;
using MuseSpace.Domain.Enums;
using MuseSpace.Infrastructure.Persistence;

namespace MuseSpace.Infrastructure.Jobs;

/// <summary>
/// Hangfire Job：基于用户修改指令对已生成草稿进行修改重写。
/// 完成后覆盖 Chapter.DraftText，并异步触发下游事件/事实提取任务。
/// </summary>
public sealed class ChapterDraftRevisionJob
{
    private const string TaskType = "draft-revision";

    private readonly ISkillOrchestrator _orchestrator;
    private readonly IChapterRepository _chapterRepo;
    private readonly IStoryOutlineRepository _outlineRepo;
    private readonly IAgentProgressNotifier _progressNotifier;
    private readonly ITaskProgressService _taskProgress;
    private readonly IGenerationRecordRepository _generationRepo;
    private readonly LlmProviderSelector _selector;
    private readonly MuseSpaceDbContext _db;
    private readonly ILogger<ChapterDraftRevisionJob> _logger;

    public ChapterDraftRevisionJob(
        ISkillOrchestrator orchestrator,
        IChapterRepository chapterRepo,
        IStoryOutlineRepository outlineRepo,
        IAgentProgressNotifier progressNotifier,
        ITaskProgressService taskProgress,
        IGenerationRecordRepository generationRepo,
        LlmProviderSelector selector,
        MuseSpaceDbContext db,
        ILogger<ChapterDraftRevisionJob> logger)
    {
        _orchestrator = orchestrator;
        _chapterRepo = chapterRepo;
        _outlineRepo = outlineRepo;
        _progressNotifier = progressNotifier;
        _taskProgress = taskProgress;
        _generationRepo = generationRepo;
        _selector = selector;
        _db = db;
        _logger = logger;
    }

    public async Task ExecuteAsync(
        Guid projectId,
        Guid chapterId,
        Guid? userId,
        ReviseDraftRequest request)
    {
        _logger.LogInformation("[DraftRevision] Start chapter={ChapterId}", chapterId);

        await ApplyUserLlmPreferenceAsync(userId);
        await _progressNotifier.NotifyStartedAsync(projectId, TaskType);

        var bgTaskId = await _taskProgress.StartAsync(
            userId, projectId,
            BackgroundTaskType.DraftRevision,
            "修改章节草稿");

        try
        {
            var chapter = await _chapterRepo.GetByIdAsync(projectId, chapterId);
            if (chapter is null)
            {
                await _progressNotifier.NotifyFailedAsync(projectId, TaskType, "章节不存在");
                await _taskProgress.FailAsync(bgTaskId, "章节不存在");
                return;
            }

            if (string.IsNullOrWhiteSpace(chapter.DraftText))
            {
                await _progressNotifier.NotifyFailedAsync(projectId, TaskType, "当前章节尚无草稿，无法修改");
                await _taskProgress.FailAsync(bgTaskId, "当前章节尚无草稿，无法修改");
                return;
            }

            var outline = await _outlineRepo.GetByIdAsync(projectId, chapter.StoryOutlineId)
                ?? await _outlineRepo.GetOrCreateDefaultAsync(projectId);

            // 构建 SceneGoal（复用章节计划字段）
            var sceneGoalParts = new List<string>();
            if (!string.IsNullOrWhiteSpace(chapter.Title))
                sceneGoalParts.Add($"【第{chapter.Number}章 {chapter.Title}】");
            if (!string.IsNullOrWhiteSpace(chapter.Goal))
                sceneGoalParts.Add($"章节目标：{chapter.Goal}");
            var sceneGoal = string.Join("\n", sceneGoalParts);

            await _progressNotifier.NotifyGeneratingAsync(projectId, TaskType);
            await _taskProgress.ReportProgressAsync(bgTaskId, 30, "正在调用 AI 修改草稿...");

            var skillRequest = new SkillRequest
            {
                TaskType = "draft-revision",
                StoryProjectId = projectId,
                Parameters = new Dictionary<string, string>
                {
                    ["ChapterId"] = chapterId.ToString(),
                    ["OutlineId"] = outline.Id.ToString(),
                    ["InvolvedCharacterIds"] = chapter.KeyCharacterIds is { Count: > 0 }
                        ? string.Join(',', chapter.KeyCharacterIds)
                        : string.Empty,
                    ["SceneGoal"] = sceneGoal,
                    ["Conflict"] = chapter.Conflict ?? string.Empty,
                    ["EmotionCurve"] = chapter.EmotionCurve ?? string.Empty,
                    ["OriginalDraft"] = chapter.DraftText,
                    ["RevisionInstruction"] = request.Instruction,
                    ["SelectedPassage"] = request.SelectedPassage?.Trim() ?? string.Empty,
                },
            };

            var result = await _orchestrator.ExecuteAsync(skillRequest);

            if (!result.Success || string.IsNullOrWhiteSpace(result.Output))
            {
                await _progressNotifier.NotifyFailedAsync(projectId, TaskType,
                    result.ErrorMessage ?? "草稿修改失败");
                await _taskProgress.FailAsync(bgTaskId, result.ErrorMessage ?? "草稿修改失败");
                return;
            }

            if (chapter.DraftText != result.Output)
            {
                chapter.DraftText = result.Output;
                chapter.DraftSummary = null;
                chapter.ContractSnapshot = null;
                chapter.LastDraftTaskId = null;
            }
            await _chapterRepo.SaveAsync(projectId, chapter);

            // 记录生成日志
            await _generationRepo.AddAsync(new GenerationRecord
            {
                RequestId = Guid.NewGuid().ToString("N")[..12],
                StoryProjectId = projectId,
                TaskType = TaskType,
                SkillName = result.SkillName,
                PromptVersion = result.PromptVersion,
                ModelName = _selector.ActiveModel ?? "default",
                DurationMs = result.DurationMs,
                Success = result.Success,
                ErrorMessage = result.ErrorMessage,
                InputPreview = request.Instruction.Length > 200
                    ? request.Instruction[..200] + "..."
                    : request.Instruction,
                OutputPreview = result.Output.Length > 500
                    ? result.Output[..500] + "..."
                    : result.Output,
                InputTokens = result.InputTokens,
                OutputTokens = result.OutputTokens,
                TotalTokens = result.InputTokens + result.OutputTokens
            });

            _logger.LogInformation("[DraftRevision] Saved revised draft for chapter {ChapterId}, len={Len}",
                chapterId, result.Output.Length);

            await _progressNotifier.NotifyDoneAsync(projectId, TaskType,
                $"第 {chapter.Number} 章 草稿已修改");
            await _taskProgress.CompleteAsync(bgTaskId, $"第 {chapter.Number} 章 草稿已修改");

            // 异步触发下游后处理（草稿内容变化，需重新提取事件/事实/伏笔）
            BackgroundJob.Enqueue<ChapterEventExtractionJob>(
                j => j.ExecuteAsync(projectId, chapterId, userId));
            BackgroundJob.Enqueue<CanonFactExtractionJob>(
                j => j.ExecuteAsync(projectId, chapterId, userId));
            BackgroundJob.Enqueue<PlotThreadTrackingJob>(
                j => j.ExecuteAsync(projectId, chapterId, userId));
            BackgroundJob.Enqueue<CharacterConsistencyCheckJob>(
                j => j.ExecuteAsync(projectId, result.Output, userId));
            BackgroundJob.Enqueue<StyleConsistencyCheckJob>(
                j => j.ExecuteAsync(projectId, chapterId, result.Output, userId));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[DraftRevision] Unexpected error");
            await _progressNotifier.NotifyFailedAsync(projectId, TaskType, "草稿修改发生意外错误");
            await _taskProgress.FailAsync(bgTaskId, "草稿修改发生意外错误");
        }
    }

    private async Task ApplyUserLlmPreferenceAsync(Guid? userId)
    {
        if (userId is null) return;
        var pref = await _db.UserLlmPreferences.AsNoTracking()
            .FirstOrDefaultAsync(p => p.UserId == userId.Value);
        if (pref is null) return;
        if (Enum.TryParse<LlmProviderType>(pref.Provider, ignoreCase: true, out var provider))
            _selector.Active = provider;
        if (!string.IsNullOrWhiteSpace(pref.ModelId))
            _selector.ActiveModel = pref.ModelId;
    }
}
