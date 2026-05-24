using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using MuseSpace.Application.Abstractions.Llm;
using MuseSpace.Application.Abstractions.Notifications;
using MuseSpace.Application.Abstractions.Repositories;
using MuseSpace.Application.Services.Agents;
using MuseSpace.Domain.Entities;
using MuseSpace.Infrastructure.Persistence;

namespace MuseSpace.Infrastructure.Jobs;

/// <summary>
/// Hangfire Job：批量为章节填充缺失的 Conflict / EmotionCurve / MustIncludePoints。
/// 适用于大纲已应用但计划字段为空的历史章节，以及需要单独补充的章节。
/// </summary>
public sealed class ChapterPlanEnrichJob
{
    private const string TaskType = "chapter-plan-enrich";

    private readonly ILlmClient _llmClient;
    private readonly IChapterRepository _chapterRepo;
    private readonly IStoryOutlineRepository _outlineRepo;
    private readonly IAgentProgressNotifier _progressNotifier;
    private readonly ITaskProgressService _taskProgress;
    private readonly LlmProviderSelector _selector;
    private readonly MuseSpaceDbContext _db;
    private readonly ILogger<ChapterPlanEnrichJob> _logger;

    public ChapterPlanEnrichJob(
        ILlmClient llmClient,
        IChapterRepository chapterRepo,
        IStoryOutlineRepository outlineRepo,
        IAgentProgressNotifier progressNotifier,
        ITaskProgressService taskProgress,
        LlmProviderSelector selector,
        MuseSpaceDbContext db,
        ILogger<ChapterPlanEnrichJob> logger)
    {
        _llmClient = llmClient;
        _chapterRepo = chapterRepo;
        _outlineRepo = outlineRepo;
        _progressNotifier = progressNotifier;
        _taskProgress = taskProgress;
        _selector = selector;
        _db = db;
        _logger = logger;
    }

    /// <summary>
    /// 对大纲下所有缺失计划字段的章节进行批量补充。
    /// </summary>
    public async Task ExecuteByOutlineAsync(Guid projectId, Guid outlineId, Guid? userId)
    {
        await ApplyUserLlmPreferenceAsync(userId);
        await _progressNotifier.NotifyStartedAsync(projectId, TaskType);

        var bgTaskId = await _taskProgress.StartAsync(
            userId, projectId,
            Domain.Enums.BackgroundTaskType.ChapterDraftGeneration,
            "批量补充章节计划");

        try
        {
            var outline = await _outlineRepo.GetByIdAsync(projectId, outlineId);
            if (outline is null)
            {
                await _taskProgress.FailAsync(bgTaskId, "大纲不存在");
                await _progressNotifier.NotifyFailedAsync(projectId, TaskType, "大纲不存在");
                return;
            }

            var chapters = await _chapterRepo.GetByOutlineAsync(projectId, outlineId);
            // 只处理缺少至少一个计划字段的章节
            var toEnrich = chapters
                .OrderBy(c => c.Number)
                .Where(c => string.IsNullOrWhiteSpace(c.Conflict)
                         || string.IsNullOrWhiteSpace(c.EmotionCurve)
                         || c.MustIncludePoints.Count == 0)
                .ToList();

            if (toEnrich.Count == 0)
            {
                await _taskProgress.CompleteAsync(bgTaskId, "所有章节计划字段均已完整，无需补充");
                await _progressNotifier.NotifyDoneAsync(projectId, TaskType, "所有章节计划字段均已完整");
                return;
            }

            _logger.LogInformation("[ChapterPlanEnrich] Enriching {Count} chapters for outline {OutlineId}",
                toEnrich.Count, outlineId);
            await _taskProgress.ReportProgressAsync(bgTaskId, 10, $"需补充 {toEnrich.Count} 章计划…");

            var creativeContext = string.IsNullOrWhiteSpace(outline.CreativeSessionSummary)
                ? outline.OutlineSummary ?? string.Empty
                : outline.CreativeSessionSummary;

            int done = 0;
            foreach (var chapter in toEnrich)
            {
                await EnrichChapterAsync(chapter, projectId, creativeContext);
                done++;
                var pct = 10 + (int)(done * 80.0 / toEnrich.Count);
                await _taskProgress.ReportProgressAsync(bgTaskId, pct,
                    $"已补充 {done}/{toEnrich.Count} 章…");
            }

            await _taskProgress.CompleteAsync(bgTaskId, $"已为 {toEnrich.Count} 章补充计划");
            await _progressNotifier.NotifyDoneAsync(projectId, TaskType, $"批量补充完成，共 {toEnrich.Count} 章");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[ChapterPlanEnrich] Unexpected error for outline {OutlineId}", outlineId);
            await _taskProgress.FailAsync(bgTaskId, ex.Message);
            await _progressNotifier.NotifyFailedAsync(projectId, TaskType, "计划补充发生意外错误");
        }
    }

    /// <summary>
    /// 对单个章节补充缺失的计划字段。
    /// </summary>
    public async Task ExecuteByChapterAsync(Guid projectId, Guid chapterId, Guid? userId)
    {
        await ApplyUserLlmPreferenceAsync(userId);
        await _progressNotifier.NotifyStartedAsync(projectId, TaskType);

        var bgTaskId = await _taskProgress.StartAsync(
            userId, projectId,
            Domain.Enums.BackgroundTaskType.ChapterDraftGeneration,
            "补充章节计划");

        try
        {
            var chapter = await _chapterRepo.GetByIdAsync(projectId, chapterId);
            if (chapter is null)
            {
                await _taskProgress.FailAsync(bgTaskId, "章节不存在");
                await _progressNotifier.NotifyFailedAsync(projectId, TaskType, "章节不存在");
                return;
            }

            var outline = await _outlineRepo.GetByIdAsync(projectId, chapter.StoryOutlineId);
            var creativeContext = outline is null ? string.Empty
                : (!string.IsNullOrWhiteSpace(outline.CreativeSessionSummary)
                    ? outline.CreativeSessionSummary
                    : outline.OutlineSummary ?? string.Empty);

            await _taskProgress.ReportProgressAsync(bgTaskId, 30, "正在调用 AI 生成章节计划…");
            await EnrichChapterAsync(chapter, projectId, creativeContext);

            await _taskProgress.CompleteAsync(bgTaskId, $"第 {chapter.Number} 章计划已补充");
            await _progressNotifier.NotifyDoneAsync(projectId, TaskType, $"第 {chapter.Number} 章计划已补充");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[ChapterPlanEnrich] Error for chapter {ChapterId}", chapterId);
            await _taskProgress.FailAsync(bgTaskId, ex.Message);
            await _progressNotifier.NotifyFailedAsync(projectId, TaskType, "计划补充发生意外错误");
        }
    }

    // ──────────────────────────────────────────────────────────────────────
    // 私有方法
    // ──────────────────────────────────────────────────────────────────────

    private async Task EnrichChapterAsync(Chapter chapter, Guid projectId, string creativeContext)
    {
        const string systemPrompt = """
            你是专业的小说章节计划设计师。根据提供的创作背景和章节基本信息，为该章节补充以下三个关键计划字段：

            1. conflict（冲突设计，20-60字）：本章的主要冲突或内在张力。描述人物之间或人物内心的核心矛盾。
            2. emotionCurve（情感曲线，10-30字）：本章的情感弧线，格式如"平静→紧张→克制→余韵"。
            3. mustIncludePoints（必中要点，2-4条）：本章必须出现的关键情节点，字符串数组。

            必须以纯 JSON 格式返回，不要任何 markdown 或解释文字：
            {
              "conflict": "...",
              "emotionCurve": "...",
              "mustIncludePoints": ["要点1", "要点2", "要点3"]
            }

            如果某字段已有值（非空），保留原值不要修改。
            """;

        var existingConflict = string.IsNullOrWhiteSpace(chapter.Conflict) ? "（待补充）" : chapter.Conflict;
        var existingEmotionCurve = string.IsNullOrWhiteSpace(chapter.EmotionCurve) ? "（待补充）" : chapter.EmotionCurve;
        var existingMustInclude = chapter.MustIncludePoints.Count > 0
            ? string.Join("、", chapter.MustIncludePoints)
            : "（待补充）";

        var userPrompt = $"""
            ## 创作背景
            {(string.IsNullOrWhiteSpace(creativeContext) ? "（无创作背景）" : creativeContext)}

            ## 章节信息
            章节：第 {chapter.Number} 章《{chapter.Title ?? "无标题"}》
            章节目标：{chapter.Goal ?? "无"}
            章节摘要：{chapter.Summary ?? "无"}

            ## 当前字段状态（待补充的为"（待补充）"）
            conflict：{existingConflict}
            emotionCurve：{existingEmotionCurve}
            mustIncludePoints：{existingMustInclude}

            请基于创作背景和章节信息，为所有"（待补充）"字段生成合适内容，已有值保持不变。
            """;

        try
        {
            var result = await _llmClient.ChatAsync(systemPrompt, userPrompt);
            var content = result.Content.Trim();

            // 去除 markdown 代码块
            if (content.StartsWith("```"))
                content = Regex.Replace(content, @"```\w*\n?", "").Trim('`').Trim();
            if (!content.StartsWith("{"))
            {
                var m = Regex.Match(content, @"\{[\s\S]+\}", RegexOptions.Singleline);
                if (m.Success) content = m.Value;
            }

            using var doc = JsonDocument.Parse(content);
            var root = doc.RootElement;

            // 只更新空字段
            if (string.IsNullOrWhiteSpace(chapter.Conflict)
                && root.TryGetProperty("conflict", out var conflictEl)
                && conflictEl.ValueKind == JsonValueKind.String)
            {
                var v = conflictEl.GetString();
                if (!string.IsNullOrWhiteSpace(v)) chapter.Conflict = v;
            }

            if (string.IsNullOrWhiteSpace(chapter.EmotionCurve)
                && root.TryGetProperty("emotionCurve", out var curveEl)
                && curveEl.ValueKind == JsonValueKind.String)
            {
                var v = curveEl.GetString();
                if (!string.IsNullOrWhiteSpace(v)) chapter.EmotionCurve = v;
            }

            if (chapter.MustIncludePoints.Count == 0
                && root.TryGetProperty("mustIncludePoints", out var mipEl)
                && mipEl.ValueKind == JsonValueKind.Array)
            {
                var points = new List<string>();
                foreach (var pt in mipEl.EnumerateArray())
                    if (pt.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(pt.GetString()))
                        points.Add(pt.GetString()!);
                if (points.Count > 0) chapter.MustIncludePoints = points;
            }

            await _chapterRepo.SaveAsync(projectId, chapter);

            _logger.LogInformation(
                "[ChapterPlanEnrich] Enriched chapter {Number} (conflict={HasConflict}, emotionCurve={HasCurve}, mustInclude={PointCount})",
                chapter.Number,
                !string.IsNullOrWhiteSpace(chapter.Conflict),
                !string.IsNullOrWhiteSpace(chapter.EmotionCurve),
                chapter.MustIncludePoints.Count);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[ChapterPlanEnrich] Failed to enrich chapter {Number}, skipping", chapter.Number);
        }
    }

    private async Task ApplyUserLlmPreferenceAsync(Guid? userId)
    {
        if (userId is null) return;
        var pref = await _db.UserLlmPreferences
            .AsNoTracking()
            .FirstOrDefaultAsync(p => p.UserId == userId.Value);
        if (pref is null) return;
        if (Enum.TryParse<LlmProviderType>(pref.Provider, ignoreCase: true, out var provider))
            _selector.Active = provider;
        if (!string.IsNullOrWhiteSpace(pref.ModelId))
            _selector.ActiveModel = pref.ModelId;
    }
}
