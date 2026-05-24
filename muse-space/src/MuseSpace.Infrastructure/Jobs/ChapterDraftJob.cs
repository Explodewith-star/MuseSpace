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
    private readonly SceneGoalAlignmentChecker _alignmentChecker;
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
        SceneGoalAlignmentChecker alignmentChecker,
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
        _alignmentChecker = alignmentChecker;
        _selector = selector;
        _db = db;
        _logger = logger;
    }

    public async Task ExecuteAsync(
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
            if (!string.IsNullOrWhiteSpace(chapter.Conflict))
                sceneGoalParts.Add($"冲突设计：{chapter.Conflict}");
            if (!string.IsNullOrWhiteSpace(chapter.EmotionCurve))
                sceneGoalParts.Add($"情感曲线：{chapter.EmotionCurve}");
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
                await _taskProgress.ReportProgressAsync(bgTaskId, 55, "草稿越过章节计划，正在自动重试...");

                // ── 第3层防御：逐级降级重试 ──────────────────
                // 第1次重试：附加修订指令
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
                    // 第2次重试：剥离未来节拍 + 关闭原著上下文（极简上下文降级）
                    _logger.LogWarning("[ChapterDraft] 2nd retry with stripped context chapter={ChapterId}", chapterId);
                    await _taskProgress.ReportProgressAsync(bgTaskId, 70, "第二次重试：降级为极简上下文...");

                    result = await GenerateStrippedDraftAsync(
                        projectId, chapterId, chapter, scope, sceneGoal,
                        scope.BoundaryInstruction + "\n\n【极简模式】仅依据场景目标写作，忽略所有其他上下文。\n" +
                        verification.RevisionInstructionForPrompt,
                        options);

                    if (!result.Success)
                    {
                        await _progressNotifier.NotifyFailedAsync(projectId, TaskType,
                            result.ErrorMessage ?? "极简重试失败");
                        await _taskProgress.FailAsync(bgTaskId, result.ErrorMessage ?? "极简重试失败");
                        return;
                    }

                    verification = DraftVerifier.Verify(scope, result.Output);
                    if (!verification.IsPassed)
                    {
                        // 最终验证仍失败 → 保存草稿 + 警告（修正型重试），不直接失败任务
                        _logger.LogWarning(
                            "[ChapterDraft] All retries failed verification chapter={ChapterId}, saving draft with warning: {Reason}",
                            chapterId, SummarizeVerificationFailure(verification));
                        await _taskProgress.ReportProgressAsync(bgTaskId, 85,
                            $"⚠ 草稿已保存，但内容可能超越章节边界：{SummarizeVerificationFailure(verification)}，建议手动审查");
                    }
                }
            }

            // ── 第2层防御：AI 语义对齐验证 ──────────────────
            // 通过 DraftVerifier 关键词检查后，进行 LLM-based 语义校验
            var alignment = await _alignmentChecker.CheckAsync(sceneGoal, result.Output);
            if (!alignment.Pass)
            {
                _logger.LogWarning(
                    "[ChapterDraft] Alignment check failed chapter={ChapterId}: {Reason}",
                    chapterId, alignment.Reason);
                await _taskProgress.ReportProgressAsync(bgTaskId, 80,
                    $"语义对齐失败({alignment.Reason})，降级重试...");

                // 语义对齐失败 → 极简上下文 + 明确纠正指令
                result = await GenerateStrippedDraftAsync(
                    projectId, chapterId, chapter, scope, sceneGoal,
                    scope.BoundaryInstruction + $"\n\n【语义纠正】上次生成偏离了目标：{alignment.Reason}。" +
                    "请只按照场景目标和必中要点写作，不要参考其他任何上下文。",
                    options);

                if (!result.Success)
                {
                    await _progressNotifier.NotifyFailedAsync(projectId, TaskType,
                        result.ErrorMessage ?? "语义纠正重试失败");
                    await _taskProgress.FailAsync(bgTaskId, result.ErrorMessage ?? "语义纠正重试失败");
                    return;
                }

                // 最终语义检查，不再重试
                var finalAlignment = await _alignmentChecker.CheckAsync(sceneGoal, result.Output);
                if (!finalAlignment.Pass)
                {
                    _logger.LogWarning("[ChapterDraft] Final alignment still fails: {Reason}", finalAlignment.Reason);
                    // 不阻塞，记录警告但仍保存草稿（用户可手动审查）
                    await _taskProgress.ReportProgressAsync(bgTaskId, 85,
                        $"⚠ 草稿已保存但语义对齐仍有偏差：{finalAlignment.Reason}");
                }
            }

            chapter.DraftText = result.Output;
            // 将 LLM 输出的 summary 字段写入 DraftSummary，供后续章节 StoryContextBuilder
            // 构建 recentSummaries 时优先使用（实际写了什么，而非规划意图）
            if (!string.IsNullOrWhiteSpace(result.DraftSummary))
                chapter.DraftSummary = result.DraftSummary;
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
            // 批量模式下跳过入队（BatchChapterDraftJob 会直接同步调用后处理，避免重复执行）
            if (!skipEnqueue)
            {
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

    /// <summary>
    /// 极简上下文降级重试：剥离 ReservedFutureBeats、关闭原著上下文。
    /// 目的是物理移除可能导致 AI 偏航的"终点引力"信息。
    /// </summary>
    private Task<SkillResult> GenerateStrippedDraftAsync(
        Guid projectId,
        Guid chapterId,
        Chapter chapter,
        ChapterDraftScope scope,
        string sceneGoal,
        string boundaryInstruction,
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
                ["ReservedFutureBeats"] = string.Empty, // 物理剥离
                ["ChapterId"] = chapterId.ToString(),
                ["OutlineId"] = scope.OutlineId.ToString(),
                ["InvolvedCharacterIds"] = chapter.KeyCharacterIds is { Count: > 0 }
                    ? string.Join(',', chapter.KeyCharacterIds)
                    : string.Empty,
                ["IncludeNovelContext"] = "false", // 关闭原著
                ["ReferenceText"] = string.Empty, // 不参考
                ["ReferenceFocus"] = string.Empty,
                ["ReferenceStrength"] = string.Empty,
                ["GenerationMode"] = scope.GenerationMode.ToString(),
                ["SourceNovelId"] = string.Empty,
                ["ContinuationStartChapterNumber"] = string.Empty,
                ["OriginalRangeStart"] = string.Empty,
                ["OriginalRangeEnd"] = string.Empty,
                ["BranchTopic"] = string.Empty,
                ["DivergencePolicy"] = scope.DivergencePolicy.ToString(),
            },
        };

        return _orchestrator.ExecuteAsync(request);
    }

    private static string BuildReservedFutureBeatText(ChapterDraftScope scope)
    {
        // 只暴露章节号和标题，不暴露关键词信号。
        // 关键词信号由 DraftVerifier 内部使用（通过 scope.FutureChapterSignatures）；
        // 把信号注入生成 Prompt 会产生"终点引力"——AI 会将这些信号当作写作目标而非禁区。
        if (scope.FutureChapters.Count == 0)
            return string.Empty;

        return string.Join(", ", scope.FutureChapters
            .Take(5)
            .Select(c => $"第 {c.Number} 章《{c.Title ?? "未命名"}》"));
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
