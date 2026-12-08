using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Hangfire;
using MuseSpace.Application.Abstractions.Llm;
using MuseSpace.Application.Abstractions.Notifications;
using MuseSpace.Application.Abstractions.Repositories;
using MuseSpace.Application.Drafting.Pipeline;
using MuseSpace.Contracts.Chapters;
using MuseSpace.Domain.Entities;
using MuseSpace.Domain.Enums;
using MuseSpace.Infrastructure.Drafting;
using MuseSpace.Infrastructure.Persistence;

namespace MuseSpace.Infrastructure.Jobs;

/// <summary>
/// RE S2-8: Hangfire Job — 通过 DraftPipeline 生成章节草稿。
/// 保持原有 ExecuteAsync 签名以兼容所有调用方。
/// </summary>
public sealed class ChapterDraftJob
{
    private const string TaskType = "chapter-draft";

    private readonly DraftPipeline _pipeline;
    private readonly IChapterRepository _chapterRepo;
    private readonly IStoryOutlineRepository _outlineRepo;
    private readonly IAgentProgressNotifier _progressNotifier;
    private readonly ITaskProgressService _taskProgress;
    private readonly IGenerationRecordRepository _generationRepo;
    private readonly LlmProviderSelector _selector;
    private readonly MuseSpaceDbContext _db;
    private readonly ILogger<ChapterDraftJob> _logger;

    public ChapterDraftJob(
        DraftPipeline pipeline,
        IChapterRepository chapterRepo,
        IStoryOutlineRepository outlineRepo,
        IAgentProgressNotifier progressNotifier,
        ITaskProgressService taskProgress,
        IGenerationRecordRepository generationRepo,
        LlmProviderSelector selector,
        MuseSpaceDbContext db,
        ILogger<ChapterDraftJob> logger)
    {
        _pipeline = pipeline;
        _chapterRepo = chapterRepo;
        _outlineRepo = outlineRepo;
        _progressNotifier = progressNotifier;
        _taskProgress = taskProgress;
        _generationRepo = generationRepo;
        _selector = selector;
        _db = db;
        _logger = logger;
    }

    public async Task<bool> ExecuteAsync(
        Guid projectId,
        Guid chapterId,
        Guid? userId,
        GenerateChapterDraftRequest? options = null,
        bool skipEnqueue = false)
    {
        _logger.LogInformation("[ChapterDraft] Start chapter={ChapterId}", chapterId);

        await ApplyUserLlmPreferenceAsync(userId);
        await _progressNotifier.NotifyStartedAsync(projectId, TaskType);

        var bgTaskId = await _taskProgress.StartAsync(
            userId, projectId,
            BackgroundTaskType.ChapterDraftGeneration,
            $"生成章节草稿");

        try
        {
            // ── 确定 OutlineId ──
            var chapter = await _chapterRepo.GetByIdAsync(projectId, chapterId);
            if (chapter is null)
            {
                await _progressNotifier.NotifyFailedAsync(projectId, TaskType, "章节不存在");
                await _taskProgress.FailAsync(bgTaskId, "章节不存在");
                return false;
            }

            var outline = await _outlineRepo.GetByIdAsync(projectId, chapter.StoryOutlineId)
                ?? await _outlineRepo.GetOrCreateDefaultAsync(projectId);
            if (chapter.StoryOutlineId == Guid.Empty || chapter.StoryOutlineId != outline.Id)
            {
                chapter.StoryOutlineId = outline.Id;
                await _chapterRepo.SaveAsync(projectId, chapter);
            }

            // ── 构造 Pipeline 上下文 & 执行 ──
            await _progressNotifier.NotifyGeneratingAsync(projectId, TaskType);
            await _taskProgress.ReportProgressAsync(bgTaskId, 20, "Pipeline 准备中...");

            var context = new DraftPipelineContext
            {
                ProjectId = projectId,
                ChapterId = chapterId,
                OutlineId = outline.Id,
                Options = options,
            };

            await _taskProgress.ReportProgressAsync(bgTaskId, 30, "正在调用 AI 生成...");
            var result = await _pipeline.RunAsync(context, CancellationToken.None);

            // ── 处理结果 ──
            if (result.State == DraftState.Failed || result.ShouldAbort)
            {
                var reason = result.AbortReason ?? "Pipeline 执行失败";

                if (result.RequiresReview)
                {
                    chapter = await _chapterRepo.GetByIdAsync(projectId, chapterId);
                    if (chapter is not null && string.IsNullOrWhiteSpace(chapter.DraftText)
                        && chapter.Status != ChapterStatus.Finalized)
                    {
                        chapter.Status = ChapterStatus.AwaitingReview;
                        await _chapterRepo.SaveAsync(projectId, chapter);
                    }
                    reason = $"本次草稿未通过校验：{reason}";
                }

                await _progressNotifier.NotifyFailedAsync(projectId, TaskType, reason);
                await _taskProgress.FailAsync(bgTaskId, reason);
                return false;
            }

            // ── 记录生成日志 ──
            var totalMs = result.StepTimings.Values.Sum();
            await _generationRepo.AddAsync(new GenerationRecord
            {
                RequestId = Guid.NewGuid().ToString("N")[..12],
                StoryProjectId = projectId,
                TaskType = TaskType,
                SkillName = "DraftPipeline",
                PromptVersion = "RE-v1",
                ModelName = _selector.ActiveModel ?? "default",
                DurationMs = totalMs,
                Success = true,
                InputPreview = result.RenderedUserPrompt?.Length > 2000
                    ? result.RenderedUserPrompt[..2000] + "...[truncated]"
                    : result.RenderedUserPrompt ?? string.Empty,
                OutputPreview = result.DraftText?.Length > 500
                    ? result.DraftText[..500] + "..."
                    : result.DraftText ?? string.Empty,
            });

            // ── 通知完成 ──
            var ch = await _chapterRepo.GetByIdAsync(projectId, chapterId);
            var chapterNum = ch?.Number ?? 0;
            _logger.LogInformation("[ChapterDraft] Pipeline completed chapter={ChapterId}, len={Len}, timings={Timings}",
                chapterId, result.DraftText?.Length ?? 0,
                string.Join(", ", result.StepTimings.Select(kv => $"{kv.Key}={kv.Value}ms")));
            await _progressNotifier.NotifyDoneAsync(projectId, TaskType,
                $"第 {chapterNum} 章 草稿已生成");
            await _taskProgress.CompleteAsync(bgTaskId, $"第 {chapterNum} 章 草稿已生成");

            // ── 链式触发后处理 Jobs ──
            if (!skipEnqueue && !string.IsNullOrWhiteSpace(result.DraftText))
            {
                BackgroundJob.Enqueue<StyleConsistencyCheckJob>(
                    j => j.ExecuteAsync(projectId, chapterId, result.DraftText, userId));
                BackgroundJob.Enqueue<CharacterConsistencyCheckJob>(
                    j => j.ExecuteAsync(projectId, result.DraftText, userId));
                BackgroundJob.Enqueue<PlotThreadTrackingJob>(
                    j => j.ExecuteAsync(projectId, chapterId, userId));
                BackgroundJob.Enqueue<ChapterEventExtractionJob>(
                    j => j.ExecuteAsync(projectId, chapterId, userId));
                BackgroundJob.Enqueue<CanonFactExtractionJob>(
                    j => j.ExecuteAsync(projectId, chapterId, userId));
            }
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[ChapterDraft] Unexpected error");
            await _progressNotifier.NotifyFailedAsync(projectId, TaskType, "草稿生成发生意外错误");
            await _taskProgress.FailAsync(bgTaskId, "草稿生成发生意外错误");
            return false;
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
