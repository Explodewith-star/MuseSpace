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
using MuseSpace.Infrastructure.Jobs.Internal;
using MuseSpace.Infrastructure.Persistence;

namespace MuseSpace.Infrastructure.Jobs;

/// <summary>
/// Hangfire Job：基于章节计划生成本章节草稿。
/// 复用现有 SceneDraftSkill（TaskType = "scene-draft"），将章节计划字段拼接进 SceneGoal/Conflict/EmotionCurve。
/// 完成后写回 Chapter.DraftText，Status 升为 Drafting。
/// </summary>
public sealed class ChapterDraftJob
{
    private const string TaskType = "chapter-draft";

    private readonly ISkillOrchestrator _orchestrator;
    private readonly IChapterRepository _chapterRepo;
    private readonly IStoryOutlineRepository _outlineRepo;
    private readonly IAgentProgressNotifier _progressNotifier;
    private readonly ITaskProgressService _taskProgress;
    private readonly IGenerationRecordRepository _generationRepo;
    private readonly IChapterEventRepository _eventRepo;
    private readonly LlmProviderSelector _selector;
    private readonly MuseSpaceDbContext _db;
    private readonly ILogger<ChapterDraftJob> _logger;

    public ChapterDraftJob(
        ISkillOrchestrator orchestrator,
        IChapterRepository chapterRepo,
        IStoryOutlineRepository outlineRepo,
        IAgentProgressNotifier progressNotifier,
        ITaskProgressService taskProgress,
        IGenerationRecordRepository generationRepo,
        IChapterEventRepository eventRepo,
        LlmProviderSelector selector,
        MuseSpaceDbContext db,
        ILogger<ChapterDraftJob> logger)
    {
        _orchestrator = orchestrator;
        _chapterRepo = chapterRepo;
        _outlineRepo = outlineRepo;
        _progressNotifier = progressNotifier;
        _taskProgress = taskProgress;
        _generationRepo = generationRepo;
        _eventRepo = eventRepo;
        _selector = selector;
        _db = db;
        _logger = logger;
    }

    public async Task ExecuteAsync(
        Guid projectId,
        Guid chapterId,
        Guid? userId,
        GenerateChapterDraftRequest? options = null)
    {
        _logger.LogInformation("[ChapterDraft] Start chapter={ChapterId}", chapterId);

        await ApplyUserLlmPreferenceAsync(userId);
        await _progressNotifier.NotifyStartedAsync(projectId, TaskType);

        var bgTaskId = await _taskProgress.StartAsync(
            userId, projectId,
            Domain.Enums.BackgroundTaskType.ChapterDraftGeneration,
            $"生成章节草稿");

        try
        {
            var chapter = await _chapterRepo.GetByIdAsync(projectId, chapterId);
            if (chapter is null)
            {
                await _progressNotifier.NotifyFailedAsync(projectId, TaskType, "章节不存在");
                await _taskProgress.FailAsync(bgTaskId, "章节不存在");
                return;
            }

            // SceneGoal 综合：章节标题 + 目标 + 摘要 + 必中要点
            var sceneGoalParts = new List<string>();
            if (!string.IsNullOrWhiteSpace(chapter.Title))
                sceneGoalParts.Add($"【第{chapter.Number}章 {chapter.Title}】");
            if (!string.IsNullOrWhiteSpace(chapter.Goal))
                sceneGoalParts.Add($"章节目标：{chapter.Goal}");
            if (!string.IsNullOrWhiteSpace(chapter.Summary))
                sceneGoalParts.Add($"章节摘要：{chapter.Summary}");
            if (chapter.MustIncludePoints.Count > 0)
                sceneGoalParts.Add("必须命中要点：\n" +
                    string.Join("\n", chapter.MustIncludePoints.Select(p => $"- {p}")));

            var sceneGoal = string.Join("\n", sceneGoalParts);
            var outline = await _outlineRepo.GetByIdAsync(projectId, chapter.StoryOutlineId)
                ?? await _outlineRepo.GetOrCreateDefaultAsync(projectId);
            if (chapter.StoryOutlineId == Guid.Empty || chapter.StoryOutlineId != outline.Id)
            {
                chapter.StoryOutlineId = outline.Id;
                await _chapterRepo.SaveAsync(projectId, chapter);
            }

            var outlineChapters = await _chapterRepo.GetByOutlineAsync(projectId, outline.Id);

            // Problem 1 fix：检查上一章节事件是否已提取完成
            if (chapter.Number > 1)
            {
                var prevChapter = outlineChapters.FirstOrDefault(c => c.Number == chapter.Number - 1);
                if (prevChapter is not null && !string.IsNullOrWhiteSpace(prevChapter.DraftText))
                {
                    var prevEvents = await _eventRepo.GetByChapterAsync(projectId, prevChapter.Id);
                    if (prevEvents.Count == 0)
                    {
                        _logger.LogWarning("[ChapterDraft] Prev chapter {PrevId} has no events yet, continuity may be incomplete", prevChapter.Id);
                        await _taskProgress.ReportProgressAsync(bgTaskId, 20,
                            $"⚠ 第 {prevChapter.Number} 章事件尚未提取完成，连贯性上下文可能不完整，建议等事件提取后再生成");
                    }
                }
            }

            // Problem 3 fix：加载项目体裁，传入 ScopeBuilder
            var projectGenre = await _db.StoryProjects
                .AsNoTracking()
                .Where(p => p.Id == projectId)
                .Select(p => p.Genre)
                .FirstOrDefaultAsync();

            var scope = ChapterDraftScopeBuilder.Build(projectId, chapter, outline, outlineChapters, options, projectGenre);
            var includeNovelContext = ShouldIncludeNovelContext(scope, options);

            await _progressNotifier.NotifyGeneratingAsync(projectId, TaskType);
            await _taskProgress.ReportProgressAsync(bgTaskId, 30, "正在调用 AI 生成...");

            var result = await GenerateDraftAsync(
                projectId, chapterId, chapter, scope, sceneGoal, scope.BoundaryInstruction,
                includeNovelContext, options);

            if (!result.Success)
            {
                await _progressNotifier.NotifyFailedAsync(projectId, TaskType,
                    result.ErrorMessage ?? "草稿生成失败");
                await _taskProgress.FailAsync(bgTaskId, result.ErrorMessage ?? "草稿生成失败");
                return;
            }

            var verification = DraftVerifier.Verify(scope, result.Output);
            if (!verification.IsPassed)
            {
                _logger.LogWarning(
                    "[ChapterDraft] Verification failed chapter={ChapterId}: {Reason}",
                    chapterId, verification.RevisionInstruction);
                await _taskProgress.ReportProgressAsync(bgTaskId, 65, "草稿越过章节计划，正在自动重试...");

                result = await GenerateDraftAsync(
                    projectId, chapterId, chapter, scope, sceneGoal,
                    scope.BoundaryInstruction + "\n\n自动重试原因：\n" + verification.RevisionInstructionForPrompt,
                    includeNovelContext, options);

                if (!result.Success)
                {
                    await _progressNotifier.NotifyFailedAsync(projectId, TaskType,
                        result.ErrorMessage ?? "草稿重试失败");
                    await _taskProgress.FailAsync(bgTaskId, result.ErrorMessage ?? "草稿重试失败");
                    return;
                }

                verification = DraftVerifier.Verify(scope, result.Output);
                if (!verification.IsPassed)
                {
                    await _progressNotifier.NotifyFailedAsync(projectId, TaskType,
                        SummarizeVerificationFailure(verification));
                    await _taskProgress.FailAsync(bgTaskId,
                        SummarizeVerificationFailure(verification));
                    return;
                }
            }

            chapter.DraftText = result.Output;
            if (chapter.Status == ChapterStatus.Planned)
                chapter.Status = ChapterStatus.Drafting;
            await _chapterRepo.SaveAsync(projectId, chapter);

            // 记录生成日志（含 Token 用量）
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
                InputPreview = !string.IsNullOrEmpty(result.RenderedPrompt)
                    ? BuildInputPreview(scope, result.RenderedPrompt!)
                    : (sceneGoal.Length > 200 ? sceneGoal[..200] + "..." : sceneGoal),
                OutputPreview = result.Output.Length > 500 ? result.Output[..500] + "..." : result.Output,
                InputTokens = result.InputTokens,
                OutputTokens = result.OutputTokens,
                TotalTokens = result.InputTokens + result.OutputTokens
            });

            _logger.LogInformation("[ChapterDraft] Saved draft for chapter {ChapterId}, len={Len}",
                chapterId, result.Output.Length);
            await _progressNotifier.NotifyDoneAsync(projectId, TaskType,
                $"第 {chapter.Number} 章 草稿已生成");
            await _taskProgress.CompleteAsync(bgTaskId, $"第 {chapter.Number} 章 草稿已生成");

            // 链式触发：文风一致性 + 角色一致性 + 伏笔追踪 + Module D 事件/事实抽取
            BackgroundJob.Enqueue<StyleConsistencyCheckJob>(
                j => j.ExecuteAsync(projectId, chapterId, result.Output, userId));
            BackgroundJob.Enqueue<CharacterConsistencyCheckJob>(
                j => j.ExecuteAsync(projectId, result.Output, userId));
            BackgroundJob.Enqueue<PlotThreadTrackingJob>(
                j => j.ExecuteAsync(projectId, chapterId, userId));
            BackgroundJob.Enqueue<ChapterEventExtractionJob>(
                j => j.ExecuteAsync(projectId, chapterId, userId));
            BackgroundJob.Enqueue<CanonFactExtractionJob>(
                j => j.ExecuteAsync(projectId, chapterId, userId));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[ChapterDraft] Unexpected error");
            await _progressNotifier.NotifyFailedAsync(projectId, TaskType, "草稿生成发生意外错误");
            await _taskProgress.FailAsync(bgTaskId, "草稿生成发生意外错误");
        }
    }

    private Task<SkillResult> GenerateDraftAsync(
        Guid projectId,
        Guid chapterId,
        Chapter chapter,
        ChapterDraftScope scope,
        string sceneGoal,
        string boundaryInstruction,
        bool includeNovelContext,
        GenerateChapterDraftRequest? options)
    {
        var request = new SkillRequest
        {
            TaskType = "scene-draft",
            StoryProjectId = projectId,
            Parameters = new Dictionary<string, string>
            {
                ["SceneGoal"] = sceneGoal,
                ["Conflict"] = chapter.Conflict ?? string.Empty,
                ["EmotionCurve"] = chapter.EmotionCurve ?? string.Empty,
                ["ChapterBoundary"] = boundaryInstruction,
                ["ReservedFutureBeats"] = BuildReservedFutureBeatText(scope),
                ["ChapterId"] = chapterId.ToString(),
                ["OutlineId"] = scope.OutlineId.ToString(),
                ["InvolvedCharacterIds"] = chapter.KeyCharacterIds is { Count: > 0 }
                    ? string.Join(',', chapter.KeyCharacterIds)
                    : string.Empty,
                ["IncludeNovelContext"] = includeNovelContext.ToString(),
                ["ReferenceText"] = options?.ReferenceText?.Trim() ?? string.Empty,
                ["ReferenceFocus"] = options?.ReferenceFocus?.Trim() ?? string.Empty,
                ["ReferenceStrength"] = options?.ReferenceStrength?.Trim() ?? string.Empty,
                // Module E
                ["GenerationMode"] = scope.GenerationMode.ToString(),
                ["SourceNovelId"] = scope.SourceNovelId?.ToString() ?? string.Empty,
                ["ContinuationStartChapterNumber"] = options?.ContinuationStartChapterNumber?.ToString() ?? string.Empty,
                ["OriginalRangeStart"] = scope.SourceRangeStart?.ToString() ?? string.Empty,
                ["OriginalRangeEnd"] = scope.SourceRangeEnd?.ToString() ?? string.Empty,
                ["BranchTopic"] = scope.BranchTopic?.Trim() ?? string.Empty,
                ["DivergencePolicy"] = scope.DivergencePolicy.ToString(),
            },
        };

        return _orchestrator.ExecuteAsync(request);
    }

    private static string BuildReservedFutureBeatText(ChapterDraftScope scope)
    {
        if (scope.FutureChapterSignatures.Count == 0)
            return string.Empty;

        return string.Join("\n", scope.FutureChapterSignatures.Select(signature =>
            $"- 第 {signature.ChapterNumber} 章《{signature.Title}》保留项：{string.Join(" / ", signature.Signals.Take(4))}"));
    }

    private static bool ShouldIncludeNovelContext(
        ChapterDraftScope scope,
        GenerateChapterDraftRequest? options)
        => scope.GenerationMode != GenerationMode.Original || (options?.IncludeNovelContext ?? false);

    private static string SummarizeVerificationFailure(DraftVerificationResult verification)
    {
        var blockers = verification.Violations
            .Where(v => v.Severity == DraftViolationSeverity.Blocker)
            .Take(3)
            .Select(v => $"{v.Type}: {v.Evidence}")
            .ToList();
        return blockers.Count > 0
            ? "草稿未通过章节边界验收：" + string.Join("；", blockers)
            : "草稿未通过章节边界验收";
    }

    private static string BuildInputPreview(ChapterDraftScope scope, string renderedPrompt)
    {
        var prefix =
            "===== CHAPTER DRAFT SCOPE =====\n" +
            scope.ToLogSummary() +
            "\n\n===== RENDERED PROMPT =====\n";
        var budget = Math.Max(0, 8000 - prefix.Length);
        return prefix + (renderedPrompt.Length > budget
            ? renderedPrompt[..budget] + "\n...[truncated]"
            : renderedPrompt);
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
