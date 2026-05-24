using System.Text.Json;
using System.Text.RegularExpressions;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using MuseSpace.Application.Abstractions.Agents;
using MuseSpace.Application.Abstractions.Llm;
using MuseSpace.Application.Abstractions.Notifications;
using MuseSpace.Application.Abstractions.Repositories;
using MuseSpace.Application.Services.Agents;
using MuseSpace.Application.Services.Suggestions;
using MuseSpace.Contracts.Suggestions;
using MuseSpace.Domain.Enums;
using MuseSpace.Infrastructure.Persistence;

namespace MuseSpace.Infrastructure.Jobs;

/// <summary>
/// Hangfire Job：根据项目设定和用户目标生成章节大纲。
/// 支持全新规划（mode=new）和续写扩展（mode=continue）两种模式。
/// 结果以一条 AgentSuggestion（category=Outline）写入建议表。
/// </summary>
public sealed class OutlinePlanJob
{
    private readonly IAgentRunner _agentRunner;
    private readonly IChapterRepository _chapterRepo;
    private readonly IStoryOutlineRepository _outlineRepo;
    private readonly ICharacterRepository _characterRepo;
    private readonly IWorldRuleRepository _worldRuleRepo;
    private readonly AgentSuggestionAppService _suggestionService;
    private readonly IAgentProgressNotifier _progressNotifier;
    private readonly ITaskProgressService _taskProgress;
    private readonly LlmProviderSelector _selector;
    private readonly MuseSpaceDbContext _db;
    private readonly ILogger<OutlinePlanJob> _logger;

    public OutlinePlanJob(
        IAgentRunner agentRunner,
        IChapterRepository chapterRepo,
        IStoryOutlineRepository outlineRepo,
        ICharacterRepository characterRepo,
        IWorldRuleRepository worldRuleRepo,
        AgentSuggestionAppService suggestionService,
        IAgentProgressNotifier progressNotifier,
        ITaskProgressService taskProgress,
        LlmProviderSelector selector,
        MuseSpaceDbContext db,
        ILogger<OutlinePlanJob> logger)
    {
        _agentRunner = agentRunner;
        _chapterRepo = chapterRepo;
        _outlineRepo = outlineRepo;
        _characterRepo = characterRepo;
        _worldRuleRepo = worldRuleRepo;
        _suggestionService = suggestionService;
        _progressNotifier = progressNotifier;
        _taskProgress = taskProgress;
        _selector = selector;
        _db = db;
        _logger = logger;
    }

    /// <summary>
    /// 执行大纲规划。
    /// </summary>
    /// <param name="projectId">项目 ID。</param>
    /// <param name="goal">用户描述的故事目标。</param>
    /// <param name="chapterCount">期望生成的章节数量。</param>
    /// <param name="mode">"new" = 全新规划，"continue" = 续写扩展。</param>
    /// <param name="userId">触发用户 ID。</param>
    public async Task ExecuteAsync(
        Guid projectId,
        string goal,
        int chapterCount,
        string mode,
        Guid? userId,
        Guid? storyOutlineId = null)
    {
        const string taskType = "outline";

        _logger.LogInformation("[OutlinePlan] Start for project {ProjectId}, mode={Mode}, chapterCount={Count}",
            projectId, mode, chapterCount);

        // 加载用户 LLM 偏好（Hangfire 无 HTTP 上下文，需手动应用）
        await ApplyUserLlmPreferenceAsync(userId);

        var modeLabel = mode switch
        {
            "continue" => "续写",
            "extra" => "番外",
            _ => "全新",
        };
        var bgTaskId = await _taskProgress.StartAsync(
            userId, projectId, BackgroundTaskType.OutlinePlanning,
            $"AI 大纲规划（{modeLabel}）");

        await _progressNotifier.NotifyStartedAsync(projectId, taskType);

        try
        {
            // 1. 收集项目上下文
            var outline = storyOutlineId.HasValue
                ? await _outlineRepo.GetByIdAsync(projectId, storyOutlineId.Value)
                : null;
            outline ??= await _outlineRepo.GetOrCreateDefaultAsync(projectId);
            var effectiveMode = OutlineModeToPlanMode(outline.Mode, mode);

            outline.TargetChapterCount = chapterCount;
            outline.OutlineSummary = ExtractStoryIntentLine(goal);
            outline.CreativeSessionSummary = goal; // 保存完整的创作引导结构化摘要
            outline.UpdatedAt = DateTime.UtcNow;
            await _outlineRepo.SaveAsync(projectId, outline);

            var characters = await _characterRepo.GetByOutlineAsync(outline.Id);
            var worldRules = await _worldRuleRepo.GetByProjectAsync(projectId);
            var existingChapters = await _chapterRepo.GetByOutlineAsync(projectId, outline.Id);
            var orderedChapters = existingChapters.OrderBy(c => c.Number).ToList();

            // 沿 PreviousOutlineId 链读取前驱批次的章节摘要（最多追溯 5 层），为续写提供上下文
            // 全新规划（new）不读取前驱摘要，避免把其他大纲的角色/情节污染到独立故事中
            var priorBatchSummaries = new List<string>();
            if (effectiveMode != "new" && outline.PreviousOutlineId.HasValue)
            {
                var prevId = outline.PreviousOutlineId;
                var depth = 0;
                while (prevId.HasValue && depth < 5)
                {
                    var prevOutline = await _outlineRepo.GetByIdAsync(projectId, prevId.Value);
                    if (prevOutline is null) break;
                    var prevChapters = await _chapterRepo.GetByOutlineAsync(projectId, prevOutline.Id);
                    if (prevChapters.Count > 0)
                    {
                        var summaryLines = prevChapters
                            .OrderBy(c => c.Number)
                            .Where(c => !string.IsNullOrWhiteSpace(c.Summary))
                            .TakeLast(10) // 每批次最多取最后10章摘要
                            .Select(c => $"- 第{c.Number}章 {c.Title ?? "无标题"}: {c.Summary}");
                        priorBatchSummaries.Insert(0,
                            $"### 前驱批次《{prevOutline.Name}》（共 {prevChapters.Count} 章）\n\n{string.Join("\n", summaryLines)}");
                    }
                    prevId = prevOutline.PreviousOutlineId;
                    depth++;
                }
            }

            // 2. 组装上下文文本
            var contextParts = new List<string>();

            if (characters.Count > 0)
            {
                var charText = string.Join("\n", characters.Select(c =>
                    $"- {c.Name}（{c.Role ?? "未定义角色"}）: {c.PersonalitySummary ?? "无描述"}"));
                contextParts.Add($"## 已有角色（{characters.Count} 位）\n\n{charText}");
            }

            if (worldRules.Count > 0)
            {
                var rulesText = string.Join("\n", worldRules.Select(r =>
                    $"- {r.Title}: {r.Description ?? "无描述"}" +
                    (r.IsHardConstraint ? " [硬约束]" : "")));
                contextParts.Add($"## 世界观规则（{worldRules.Count} 条）\n\n{rulesText}");
            }

            // 续写模式：将已有章节作为上下文
            int startNumber = 1;
            if ((effectiveMode == "continue" || effectiveMode == "extra") && orderedChapters.Count > 0)
            {
                startNumber = orderedChapters.Max(c => c.Number) + 1;
                var chaptersText = string.Join("\n", orderedChapters.Select(c =>
                    $"- 第{c.Number}章 {c.Title ?? "无标题"}: {c.Summary ?? c.Goal ?? "无摘要"}"));
                contextParts.Add($"## 已有章节（{orderedChapters.Count} 章）\n\n{chaptersText}");
            }

            // 前驱批次上下文（跨批次续写连贯性）
            if (priorBatchSummaries.Count > 0)
            {
                contextParts.Add($"## 前驱批次故事摘要\n\n{string.Join("\n\n", priorBatchSummaries)}");
            }

            var contextBlock = contextParts.Count > 0
                ? string.Join("\n\n", contextParts) + "\n\n"
                : "";

            // 3. 构造 prompt
            var modeDescription = mode switch
            {
                "continue" => $"请接续已有的 {orderedChapters.Count} 章内容，从第 {startNumber} 章开始续写规划。",
                "extra" => $"请基于已有项目设定，规划一段【番外】支线，从第 {startNumber} 章开始；可独立成卷，主题应区别于主线。",
                _ => "请从第 1 章开始进行全新规划。",
            };
            modeDescription = effectiveMode switch
            {
                "continue" => $"请在大纲《{outline.Name}》内接续已有的 {orderedChapters.Count} 章内容，从第 {startNumber} 章开始续写规划。",
                "extra" => $"请在大纲《{outline.Name}》内规划一段【番外/支线】，从第 {startNumber} 章开始；主题应围绕该大纲，不要混入其它大纲章节。",
                _ => $"请在大纲《{outline.Name}》内从第 1 章开始进行全新规划。",
            };

            var userPrompt = $"""
                {contextBlock}## 规划要求

                {modeDescription}

                故事目标：{goal}
                需要生成的章节数量：{chapterCount}

                请根据以上信息生成结构化的章节大纲。
                """;

            // 4. 调用 Agent
            await _progressNotifier.NotifyGeneratingAsync(projectId, taskType);
            await _taskProgress.ReportProgressAsync(bgTaskId, 30, "正在调用 AI 生成大纲…");

            var agentContext = new AgentRunContext
            {
                UserId = userId,
                ProjectId = projectId,
            };

            var result = await _agentRunner.RunAsync(
                OutlinePlanAgentDefinition.AgentName,
                userPrompt,
                agentContext);

            if (!result.Success)
            {
                _logger.LogWarning("[OutlinePlan] Agent failed for project {ProjectId}: {Error}",
                    projectId, result.ErrorMessage);
                var err = result.ErrorMessage ?? "Agent 执行失败";
                await _progressNotifier.NotifyFailedAsync(projectId, taskType, err);
                await _taskProgress.FailAsync(bgTaskId, err);
                return;
            }

            // 5. 解析分卷 JSON（LLM 有时在数组中输出占位字符串或注释，用 JsonDocument 容错解析）
            var json = result.Output.Trim();
            if (json.StartsWith("```"))
                json = Regex.Replace(json, @"```\w*\n?", "").Trim('`').Trim();

            // 若 JSON 前后有说明文字，尝试提取第一个完整 {...} 块
            if (!json.StartsWith("{"))
            {
                var m = Regex.Match(json, @"\{[\s\S]+\}", RegexOptions.Singleline);
                if (m.Success) json = m.Value;
            }

            List<OutlineVolumeItem> volumes;
            try
            {
                volumes = ParseVolumesTolerant(json);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[OutlinePlan] Failed to parse Agent output for project {ProjectId}", projectId);
                await _progressNotifier.NotifyFailedAsync(projectId, taskType, "大纲 JSON 解析失败");
                await _taskProgress.FailAsync(bgTaskId, "大纲 JSON 解析失败");
                return;
            }
            if (volumes.Count == 0 || volumes.All(v => v.Chapters.Count == 0))
            {
                _logger.LogWarning("[OutlinePlan] Agent returned empty outline for project {ProjectId}", projectId);
                await _progressNotifier.NotifyFailedAsync(projectId, taskType, "Agent 返回了空大纲");
                await _taskProgress.FailAsync(bgTaskId, "Agent 返回了空大纲");
                return;
            }

            // 6. 修正章节编号（跨卷连续递增；续写/番外模式从 startNumber 开始）
            var nextNumber = (effectiveMode == "continue" || effectiveMode == "extra") ? startNumber : 1;
            var totalChapters = 0;
            for (var vi = 0; vi < volumes.Count; vi++)
            {
                var vol = volumes[vi];
                if (vol.Number == 0) vol.Number = vi + 1;
                foreach (var ch in vol.Chapters)
                {
                    ch.Number = nextNumber++;
                    totalChapters++;
                }
            }

            // 7. 序列化并写入 Outline 类型建议
            var contentJson = JsonSerializer.Serialize(new { volumes }, new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                WriteIndented = false,
            });

            var timestamp = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm");
            var modeLabelDisplay = mode switch
            {
                "continue" => "续写",
                "extra" => "番外",
                _ => "全新",
            };
            modeLabelDisplay = effectiveMode switch
            {
                "continue" => "续写",
                "extra" => "番外",
                _ => "全新",
            };

            await _suggestionService.CreateAsync(
                agentRunId: agentContext.RunId,
                storyProjectId: projectId,
                category: SuggestionCategories.Outline,
                title: $"大纲草案（{outline.Name}·{modeLabelDisplay}·{totalChapters}章·{timestamp}）",
                contentJson: contentJson,
                targetEntityId: outline.Id);

            _logger.LogInformation("[OutlinePlan] Saved outline with {Count} chapters for project {ProjectId}",
                totalChapters, projectId);

            await _taskProgress.ReportProgressAsync(bgTaskId, 85, $"已生成 {totalChapters} 章大纲，正在预检…");

            // 8. 链式触发大纲一致性预检（仅当项目存在世界观规则时）
            // 将所有章节 title+goal+summary 拼接为伪草稿，复用现有 ConsistencyCheckJob。
            // 结果写入 OutlineConsistency 类目，标题前缀为"大纲世界观冲突"。
            if (worldRules.Count > 0)
            {
                var outlineDraftText = string.Join("\n\n", volumes.SelectMany(v =>
                    v.Chapters.Select(c =>
                        $"第{c.Number}章 {c.Title}\n目标：{c.Goal}\n摘要：{c.Summary}")));
                BackgroundJob.Enqueue<ConsistencyCheckJob>(j =>
                    j.ExecuteAsync(projectId, outlineDraftText, userId, "大纲世界观", SuggestionCategories.OutlineConsistency));
                _logger.LogInformation("[OutlinePlan] Enqueued outline consistency precheck for project {ProjectId}", projectId);
            }

            await _progressNotifier.NotifyDoneAsync(projectId, taskType,
                $"大纲已生成，共 {totalChapters} 章");
            await _taskProgress.CompleteAsync(bgTaskId, $"大纲已生成，共 {totalChapters} 章");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[OutlinePlan] Unexpected error for project {ProjectId}", projectId);
            await _progressNotifier.NotifyFailedAsync(projectId, taskType, "生成过程发生意外错误");
            await _taskProgress.FailAsync(bgTaskId, ex.Message);
        }
    }

    private sealed class OutlinePayload
    {
        public List<OutlineVolumeItem> Volumes { get; set; } = [];
    }

    private static string OutlineModeToPlanMode(GenerationMode outlineMode, string fallback)
        => outlineMode switch
        {
            GenerationMode.ContinueFromOriginal => "continue",
            GenerationMode.SideStoryFromOriginal => "extra",
            GenerationMode.ExpandOrRewrite => "continue",
            _ => fallback is "continue" or "extra" ? fallback : "new",
        };

    /// <summary>
    /// 从用户目标文本中提取用于 OutlineSummary 的简洁描述。
    /// 当目标文本来自创作引导会话时，LLM 返回的确认消息（如"收到。以下为最终确认版——..."）
    /// 包含聊天式前缀，直接保存到 OutlineSummary 会导致草稿生成 Prompt 注入后 AI 混乱。
    /// 此方法跳过聊天前缀行，从有效内容行开始，取前 200 字作为摘要。
    /// </summary>
    private static string ExtractCleanOutlineSummary(string goal)
    {
        if (string.IsNullOrWhiteSpace(goal)) return goal.Trim();

        var lines = goal.Split('\n');
        var cleanLines = new List<string>();
        bool seenContent = false;

        foreach (var line in lines)
        {
            var trimmed = line.Trim();

            if (!seenContent)
            {
                // 跳过空行、markdown 分隔符、聊天式确认开头行
                if (string.IsNullOrWhiteSpace(trimmed)) continue;
                if (trimmed == "---" || trimmed == "***") continue;
                if (trimmed.StartsWith("收到", StringComparison.Ordinal) ||
                    trimmed.StartsWith("好的", StringComparison.Ordinal) ||
                    trimmed.StartsWith("了解", StringComparison.Ordinal) ||
                    trimmed.Contains("最终确认版", StringComparison.Ordinal) ||
                    trimmed.Contains("结构化摘要", StringComparison.Ordinal))
                    continue;
            }

            seenContent = true;
            cleanLines.Add(line);
        }

        var clean = string.Join("\n", cleanLines).Trim();
        // 若清理后为空（全是聊天前缀），回退保存原始内容的前 200 字
        if (string.IsNullOrWhiteSpace(clean))
        {
            var raw = goal.Trim();
            return raw.Length > 200 ? raw[..200] + "…" : raw;
        }

        return clean.Length > 200 ? clean[..200] + "…" : clean;
    }

    /// <summary>
    /// 从创作引导摘要中提取"故事立意"一句话存入 OutlineSummary。
    /// 查找"故事立意："标记后的内容，回退到 ExtractCleanOutlineSummary 逻辑。
    /// </summary>
    private static string ExtractStoryIntentLine(string goal)
    {
        if (string.IsNullOrWhiteSpace(goal)) return string.Empty;

        // 尝试匹配 "故事立意：" 或 "故事立意：" 标记
        var lines = goal.Split('\n');
        foreach (var line in lines)
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith("故事立意", StringComparison.Ordinal))
            {
                var colonIdx = trimmed.IndexOfAny(['\uff1a', ':']);
                if (colonIdx >= 0)
                {
                    var intent = trimmed[(colonIdx + 1)..].Trim();
                    if (!string.IsNullOrWhiteSpace(intent))
                        return intent.Length > 200 ? intent[..200] + "…" : intent;
                }
            }
        }

        // 未找到标记，回退到原 ExtractCleanOutlineSummary 逻辑
        return ExtractCleanOutlineSummary(goal);
    }

    private sealed class OutlineVolumeItem
    {
        public int Number { get; set; }
        public string Title { get; set; } = string.Empty;
        public string Theme { get; set; } = string.Empty;
        public List<OutlineChapterItem> Chapters { get; set; } = [];
    }

    private sealed class OutlineChapterItem
    {
        public int Number { get; set; }
        public string Title { get; set; } = string.Empty;
        public string Goal { get; set; } = string.Empty;
        public string Summary { get; set; } = string.Empty;
        public string Conflict { get; set; } = string.Empty;
        public string EmotionCurve { get; set; } = string.Empty;
        public List<string> MustIncludePoints { get; set; } = [];
    }

    /// <summary>
    /// 容错解析 volumes JSON。
    /// LLM 有时在 volumes 数组中夹杂字符串占位符（如 "..."）、null 或注释，
    /// 使用 JsonDocument 逐元素解析，自动跳过非对象项。
    /// </summary>
    private static List<OutlineVolumeItem> ParseVolumesTolerant(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        // 允许顶层直接是 volumes 数组，也允许包裹在 { volumes: [...] } 中
        JsonElement volumesEl;
        if (root.ValueKind == JsonValueKind.Array)
        {
            volumesEl = root;
        }
        else if (root.ValueKind == JsonValueKind.Object
                 && root.TryGetProperty("volumes", out var ve))
        {
            volumesEl = ve;
        }
        else
        {
            return [];
        }

        if (volumesEl.ValueKind != JsonValueKind.Array) return [];

        var volumes = new List<OutlineVolumeItem>();
        var volIdx = 0;
        foreach (var volEl in volumesEl.EnumerateArray())
        {
            volIdx++;
            if (volEl.ValueKind != JsonValueKind.Object) continue; // 跳过 "..." 等非对象

            var vol = new OutlineVolumeItem
            {
                Number = volEl.TryGetProperty("number", out var n) && n.TryGetInt32(out var ni) ? ni : volIdx,
                Title = volEl.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString()! : string.Empty,
                Theme = volEl.TryGetProperty("theme", out var th) && th.ValueKind == JsonValueKind.String ? th.GetString()! : string.Empty,
            };

            if (volEl.TryGetProperty("chapters", out var chapEl) && chapEl.ValueKind == JsonValueKind.Array)
            {
                var chIdx = 0;
                foreach (var chEl in chapEl.EnumerateArray())
                {
                    chIdx++;
                    if (chEl.ValueKind != JsonValueKind.Object) continue;

                    // 解析可选的 mustIncludePoints 数组
                    var mustIncludePoints = new List<string>();
                    if (chEl.TryGetProperty("mustIncludePoints", out var mip) && mip.ValueKind == JsonValueKind.Array)
                        foreach (var pt in mip.EnumerateArray())
                            if (pt.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(pt.GetString()))
                                mustIncludePoints.Add(pt.GetString()!);

                    vol.Chapters.Add(new OutlineChapterItem
                    {
                        Number = chEl.TryGetProperty("number", out var cn) && cn.TryGetInt32(out var cni) ? cni : chIdx,
                        Title = chEl.TryGetProperty("title", out var ct) && ct.ValueKind == JsonValueKind.String ? ct.GetString()! : string.Empty,
                        Goal = chEl.TryGetProperty("goal", out var cg) && cg.ValueKind == JsonValueKind.String ? cg.GetString()! : string.Empty,
                        Summary = chEl.TryGetProperty("summary", out var cs) && cs.ValueKind == JsonValueKind.String ? cs.GetString()! : string.Empty,
                        Conflict = chEl.TryGetProperty("conflict", out var cc) && cc.ValueKind == JsonValueKind.String ? cc.GetString()! : string.Empty,
                        EmotionCurve = chEl.TryGetProperty("emotionCurve", out var ec) && ec.ValueKind == JsonValueKind.String ? ec.GetString()! : string.Empty,
                        MustIncludePoints = mustIncludePoints,
                    });
                }
            }

            volumes.Add(vol);
        }

        return volumes;
    }

    /// <summary>
    /// 在后台 Job 中根据 userId 加载用户 LLM 偏好并应用到 selector。
    /// </summary>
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
