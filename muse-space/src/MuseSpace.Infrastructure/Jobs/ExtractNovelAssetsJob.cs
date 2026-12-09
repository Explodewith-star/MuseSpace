using System.Text.Json;
using System.Text.RegularExpressions;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using MuseSpace.Application.Abstractions.Agents;
using MuseSpace.Application.Abstractions.Features;
using MuseSpace.Application.Abstractions.Llm;
using MuseSpace.Application.Abstractions.Notifications;
using MuseSpace.Application.Abstractions.Repositories;
using MuseSpace.Application.Services.Agents;
using MuseSpace.Application.Services.Suggestions;
using MuseSpace.Contracts.Suggestions;
using MuseSpace.Infrastructure.Persistence;

namespace MuseSpace.Infrastructure.Jobs;

/// <summary>
/// Hangfire Job：在原著导入完成（Indexed）后自动提取候选资产。
/// 串行调用角色提取、世界观提取、文风提取三个 Agent，
/// 结果写入 AgentSuggestion 建议表，等待用户审核。
/// </summary>
public sealed class ExtractNovelAssetsJob
{
    private const int SampleChunkCount = 20;

    private readonly IAgentRunner _agentRunner;
    private readonly INovelRepository _novelRepo;
    private readonly INovelChunkRepository _chunkRepo;
    private readonly AgentSuggestionAppService _suggestionService;
    private readonly IAgentProgressNotifier _progressNotifier;
    private readonly ITaskProgressService _taskProgress;
    private readonly LlmProviderSelector _selector;
    private readonly MuseSpaceDbContext _db;
    private readonly IFeatureFlagService _featureFlags;
    private readonly ILogger<ExtractNovelAssetsJob> _logger;

    public ExtractNovelAssetsJob(
        IAgentRunner agentRunner,
        INovelRepository novelRepo,
        INovelChunkRepository chunkRepo,
        AgentSuggestionAppService suggestionService,
        IAgentProgressNotifier progressNotifier,
        ITaskProgressService taskProgress,
        LlmProviderSelector selector,
        MuseSpaceDbContext db,
        IFeatureFlagService featureFlags,
        ILogger<ExtractNovelAssetsJob> logger)
    {
        _agentRunner = agentRunner;
        _novelRepo = novelRepo;
        _chunkRepo = chunkRepo;
        _suggestionService = suggestionService;
        _progressNotifier = progressNotifier;
        _taskProgress = taskProgress;
        _selector = selector;
        _db = db;
        _featureFlags = featureFlags;
        _logger = logger;
    }

    public async Task ExecuteAsync(Guid novelId, Guid? userId)
    {
        const string taskType = "asset-extract";

        if (!await _featureFlags.IsEnabledAsync(FeatureFlagKeys.AutoExtractNovelAssets, defaultValue: true))
        {
            _logger.LogInformation("[AssetExtract] Skipped by feature flag for novel {NovelId}", novelId);
            return;
        }

        _logger.LogInformation("[AssetExtract] Start for novel {NovelId}", novelId);

        var novel = await _novelRepo.GetByIdAsync(novelId);
        if (novel is null)
        {
            _logger.LogWarning("[AssetExtract] Novel {NovelId} not found, skip", novelId);
            return;
        }

        // 加载用户 LLM 偏好：优先用传入的 userId，否则从所属项目中获取
        var effectiveUserId = userId;
        if (effectiveUserId is null)
        {
            effectiveUserId = await _db.StoryProjects
                .AsNoTracking()
                .Where(p => p.Id == novel.StoryProjectId)
                .Select(p => p.UserId)
                .FirstOrDefaultAsync();
        }
        await ApplyUserLlmPreferenceAsync(effectiveUserId);

        await _progressNotifier.NotifyStartedAsync(
            novel.StoryProjectId,
            taskType,
            BuildProgressDetails(novelId));

        var bgTaskId = await _taskProgress.StartAsync(
            effectiveUserId, novel.StoryProjectId,
            Domain.Enums.BackgroundTaskType.AssetExtraction,
            $"资产提取《{novel.Title}》");

        try
        {
            // 1. 采样切片（均匀覆盖首、中、尾）
            var allChunks = await _chunkRepo.GetByNovelAsync(novelId);
            var sampled = SampleChunks(allChunks.Select(c => c.Content).ToList(), SampleChunkCount);
            var sampledText = string.Join("\n\n---\n\n", sampled);

            _logger.LogInformation("[AssetExtract] Sampled {Count} chunks, total chars {Length}",
                sampled.Count, sampledText.Length);

            var results = new List<AssetExtractStepResult>(capacity: 3);

            // 2. 角色提取（每次独立 RunId，避免 EF Core tracking 冲突）
            await _progressNotifier.NotifyGeneratingAsync(
                novel.StoryProjectId,
                taskType,
                BuildProgressDetails(novelId));
            await _taskProgress.ReportProgressAsync(bgTaskId, 20, "正在提取角色...");
            results.Add(await ExtractCharactersAsync(sampledText, novel.StoryProjectId, novelId,
                new AgentRunContext { UserId = userId, ProjectId = novel.StoryProjectId }));

            // 3. 世界观提取
            await _progressNotifier.NotifyGeneratingAsync(
                novel.StoryProjectId,
                taskType,
                BuildProgressDetails(novelId, [.. results]));
            await _taskProgress.ReportProgressAsync(bgTaskId, 50, "正在提取世界观...");
            results.Add(await ExtractWorldRulesAsync(sampledText, novel.StoryProjectId, novelId,
                new AgentRunContext { UserId = userId, ProjectId = novel.StoryProjectId }));

            // 4. 文风提取
            await _progressNotifier.NotifyGeneratingAsync(
                novel.StoryProjectId,
                taskType,
                BuildProgressDetails(novelId, [.. results]));
            await _taskProgress.ReportProgressAsync(bgTaskId, 80, "正在提取文风...");
            results.Add(await ExtractStyleProfileAsync(sampledText, novel.StoryProjectId, novelId,
                new AgentRunContext { UserId = userId, ProjectId = novel.StoryProjectId }));

            var summary = BuildAssetExtractSummary(results);
            var details = BuildProgressDetails(novelId, [.. results]);
            if (results.All(r => r.Success))
            {
                await _progressNotifier.NotifyDoneAsync(novel.StoryProjectId, taskType, summary, details);
                await _taskProgress.CompleteAsync(bgTaskId, summary);
            }
            else
            {
                await _progressNotifier.NotifyFailedAsync(novel.StoryProjectId, taskType, summary, details);
                await _taskProgress.FailAsync(bgTaskId, summary);
            }

            _logger.LogInformation(
                "[AssetExtract] Completed for novel {NovelId}, success={SuccessCount}/{TotalCount}",
                novelId,
                results.Count(r => r.Success),
                results.Count);

            // 链式触发：结局摘要 + 角色末态快照生成（Module E+）
            BackgroundJob.Enqueue<NovelEndingSummaryJob>(j => j.ExecuteAsync(novelId, userId, null));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[AssetExtract] Failed for novel {NovelId}", novelId);
            await _progressNotifier.NotifyFailedAsync(
                novel.StoryProjectId,
                taskType,
                "资产提取失败：" + ex.Message,
                BuildProgressDetails(novelId));
            await _taskProgress.FailAsync(bgTaskId, "资产提取失败：" + ex.Message);
        }
    }

    // ◣◣ 菜单 Agent 统一入口（D3-2）◣◣
    // 以下公开方法供 AgentTasksController 重新触发单个提取。
    // 均允许传入 userInput 作为补充约束追加到 Prompt 末尾。
    // 若 novelId 为 null，默认选项目中最近完成索引的原著。

    public async Task ExecuteSingleAsync(Guid projectId, string agentType, Guid? novelId, string? userInput, Guid? userId)
    {
        const string taskType = "asset-extract";
        _logger.LogInformation("[MenuAgent] Single agent {AgentType} for project {ProjectId}", agentType, projectId);

        var effectiveUserId = await ResolveUserIdAsync(projectId, userId);
        var novel = await ResolveNovelAsync(projectId, novelId);
        if (novel is null)
        {
            await _progressNotifier.NotifyFailedAsync(projectId, taskType, "项目下未找到已完成索引的原著，请先在《原著导入》上传原作");
            return;
        }

        var backgroundTask = await _taskProgress.StartAsync(
            effectiveUserId, projectId, Domain.Enums.BackgroundTaskType.AssetExtraction, $"资产提取《{novel.Title}》");
        try
        {
            await ApplyUserLlmPreferenceAsync(effectiveUserId);
            await _progressNotifier.NotifyStartedAsync(projectId, taskType, BuildProgressDetails(novel.Id));
            var sampledText = await BuildSampledTextAsync(novel.Id);
            var ctx = new AgentRunContext { UserId = effectiveUserId, ProjectId = projectId };
            var results = new List<AssetExtractStepResult>(capacity: agentType == "extract-all" ? 3 : 1);

            await _progressNotifier.NotifyGeneratingAsync(projectId, taskType, BuildProgressDetails(novel.Id));

            switch (agentType)
            {
                case "character-extract":
                    results.Add(await ExtractCharactersAsync(sampledText, projectId, novel.Id, ctx, userInput));
                    break;
                case "worldrule-extract":
                    results.Add(await ExtractWorldRulesAsync(sampledText, projectId, novel.Id, ctx, userInput));
                    break;
                case "styleprofile-extract":
                    results.Add(await ExtractStyleProfileAsync(sampledText, projectId, novel.Id, ctx, userInput));
                    break;
                case "extract-all":
                    results.Add(await ExtractCharactersAsync(sampledText, projectId, novel.Id, ctx, userInput));
                    results.Add(await ExtractWorldRulesAsync(sampledText, projectId, novel.Id, ctx, userInput));
                    results.Add(await ExtractStyleProfileAsync(sampledText, projectId, novel.Id, ctx, userInput));
                    break;
                default:
                    throw new InvalidOperationException($"unsupported agentType: {agentType}");
            }

            var summary = BuildAssetExtractSummary(results);
            var details = BuildProgressDetails(novel.Id, [.. results]);
            if (results.All(r => r.Success))
            {
                await _taskProgress.CompleteAsync(backgroundTask, summary);
                await _progressNotifier.NotifyDoneAsync(projectId, taskType, summary, details);
            }
            else
            {
                await _taskProgress.FailAsync(backgroundTask, summary);
                await _progressNotifier.NotifyFailedAsync(projectId, taskType, summary, details);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[MenuAgent] Single agent {AgentType} failed", agentType);
            const string reason = "资产提取遇到执行错误，请重试当前步骤。";
            await _taskProgress.FailAsync(backgroundTask, reason);
            await _progressNotifier.NotifyFailedAsync(projectId, taskType, reason, BuildProgressDetails(novel.Id));
        }
    }

    private async Task<Guid?> ResolveUserIdAsync(Guid projectId, Guid? userId)
    {
        if (userId is not null) return userId;
        return await _db.StoryProjects
            .AsNoTracking()
            .Where(p => p.Id == projectId)
            .Select(p => (Guid?)p.UserId)
            .FirstOrDefaultAsync();
    }

    private async Task<Domain.Entities.Novel?> ResolveNovelAsync(Guid projectId, Guid? novelId)
    {
        if (novelId is not null)
        {
            var n = await _novelRepo.GetByIdAsync(novelId.Value);
            return n?.StoryProjectId == projectId ? n : null;
        }
        var all = await _novelRepo.GetByProjectAsync(projectId);
        return all
            .Where(n => n.Status == Domain.Enums.NovelStatus.Indexed)
            .OrderByDescending(n => n.FinishedAt ?? n.UpdatedAt)
            .FirstOrDefault();
    }

    private async Task<string> BuildSampledTextAsync(Guid novelId)
    {
        var allChunks = await _chunkRepo.GetByNovelAsync(novelId);
        var sampled = SampleChunks(allChunks.Select(c => c.Content).ToList(), SampleChunkCount);
        return string.Join("\n\n---\n\n", sampled);
    }

    // ◣◣ 原有提取逻辑◣◣

    // ── 角色提取 ────────────────────────────────────────────

    private async Task<AssetExtractStepResult> ExtractCharactersAsync(string sampledText, Guid projectId, Guid novelId, AgentRunContext ctx, string? userInput = null)
    {
        var extra = string.IsNullOrWhiteSpace(userInput) ? "" : $"\n\n## 补充约束\n\n{userInput!.Trim()}";
        var userPrompt = $"""
            ## 原著片段

            {sampledText}

            请从以上原著片段中识别并提取所有主要角色的信息。{extra}
            """;

        var result = await _agentRunner.RunAsync(CharacterExtractAgentDefinition.AgentName, userPrompt, ctx);
        if (!result.Success)
        {
            _logger.LogWarning("[AssetExtract] Character extraction failed: {Error}", result.ErrorMessage);
            return AssetStepFailed("character", "角色", "character-extract", result.ErrorMessage ?? "角色提取失败");
        }

        var json = CleanJson(result.Output);
        var opts = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            Converters = { new NullableIntFromStringConverter() },
        };

        List<CharacterPayload> items;
        try
        {
            items = JsonSerializer.Deserialize<List<CharacterPayload>>(json, opts) ?? [];
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[AssetExtract] Failed to parse character JSON");
            return AssetStepFailed("character", "角色", "character-extract", "角色提取结果解析失败");
        }

        // 同一本原著的并发提取及重试共用历史候选。内容变化的候选仍供人工比较。
        await using var transaction = await _db.Database.BeginTransactionAsync();
        var lockKey = $"musespace.character-candidates:{novelId}";
        await _db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtext({lockKey}))");
        var existing = (await _db.AgentSuggestions.AsNoTracking()
            .Where(s => s.StoryProjectId == projectId && s.SourceNovelId == novelId && s.Category == SuggestionCategories.Character)
            .Select(s => s.ContentJson).ToListAsync()).ToHashSet(StringComparer.Ordinal);
        var created = 0;
        var reused = 0;
        foreach (var item in items.Where(i => !string.IsNullOrWhiteSpace(i.Name)))
        {
            item.Name = item.Name!.Trim();
            var contentJson = JsonSerializer.Serialize(item, new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                WriteIndented = false,
            });

            if (!existing.Add(contentJson))
            {
                reused++;
                continue;
            }

            await _suggestionService.CreateAsync(
                agentRunId: ctx.RunId,
                storyProjectId: projectId,
                category: SuggestionCategories.Character,
                title: $"候选角色：{item.Name}",
                contentJson: contentJson,
                sourceNovelId: novelId);
            created++;
        }

        await transaction.CommitAsync();
        _logger.LogInformation("[AssetExtract] Created {Created} and reused {Reused} character candidates for project {ProjectId}",
            created, reused, projectId);
        return AssetStepSucceeded("character", "角色", "character-extract", $"新增 {created} 条候选，复用 {reused} 条");
    }

    // ── 世界观提取 ────────────────────────────────────────────────────────

    private async Task<AssetExtractStepResult> ExtractWorldRulesAsync(string sampledText, Guid projectId, Guid novelId, AgentRunContext ctx, string? userInput = null)
    {
        var extra = string.IsNullOrWhiteSpace(userInput) ? "" : $"\n\n## 补充约束\n\n{userInput!.Trim()}";
        var userPrompt = $"""
            ## 原著片段

            {sampledText}

            请从以上原著片段中提取对创作有约束性的世界观规则。{extra}
            """;

        var result = await _agentRunner.RunAsync(WorldRuleExtractionAgentDefinition.AgentName, userPrompt, ctx);
        if (!result.Success)
        {
            _logger.LogWarning("[AssetExtract] WorldRule extraction failed: {Error}", result.ErrorMessage);
            return AssetStepFailed("worldrule", "世界观规则", "worldrule-extract", result.ErrorMessage ?? "世界观规则提取失败");
        }

        var json = CleanJson(result.Output);
        var opts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };

        List<WorldRulePayload> items;
        try
        {
            items = JsonSerializer.Deserialize<List<WorldRulePayload>>(json, opts) ?? [];
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[AssetExtract] Failed to parse world rule JSON");
            return AssetStepFailed("worldrule", "世界观规则", "worldrule-extract", "世界观规则提取结果解析失败");
        }

        foreach (var item in items.Where(i => !string.IsNullOrWhiteSpace(i.Title)))
        {
            var contentJson = JsonSerializer.Serialize(item, new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                WriteIndented = false,
            });

            await _suggestionService.CreateAsync(
                agentRunId: ctx.RunId,
                storyProjectId: projectId,
                category: SuggestionCategories.WorldRule,
                title: $"候选规则：{item.Title}",
                contentJson: contentJson,
                sourceNovelId: novelId);
        }

        _logger.LogInformation("[AssetExtract] Extracted {Count} world rules for project {ProjectId}",
            items.Count, projectId);
    return AssetStepSucceeded("worldrule", "世界观规则", "worldrule-extract", $"已生成 {items.Count} 条候选世界观规则");
    }

    // ── 文风提取 ──────────────────────────────────────────────────────────

    private async Task<AssetExtractStepResult> ExtractStyleProfileAsync(string sampledText, Guid projectId, Guid novelId, AgentRunContext ctx, string? userInput = null)
    {
        var extra = string.IsNullOrWhiteSpace(userInput) ? "" : $"\n\n## 补充约束\n\n{userInput!.Trim()}";
        var userPrompt = $"""
            ## 原著片段

            {sampledText}

            请从以上原著片段中归纳该作品的整体文风特征。{extra}
            """;

        var result = await _agentRunner.RunAsync(StyleProfileExtractionAgentDefinition.AgentName, userPrompt, ctx);
        if (!result.Success)
        {
            _logger.LogWarning("[AssetExtract] StyleProfile extraction failed: {Error}", result.ErrorMessage);
            return AssetStepFailed("styleprofile", "文风画像", "styleprofile-extract", result.ErrorMessage ?? "文风画像提取失败");
        }

        var json = CleanJson(result.Output);
        var contentJson = json; // 直接存储整个 JSON 对象

        await _suggestionService.CreateAsync(
            agentRunId: ctx.RunId,
            storyProjectId: projectId,
            category: SuggestionCategories.StyleProfile,
            title: "候选文风画像",
            contentJson: contentJson,
            sourceNovelId: novelId);

        _logger.LogInformation("[AssetExtract] Extracted style profile for project {ProjectId}", projectId);
        return AssetStepSucceeded("styleprofile", "文风画像", "styleprofile-extract", "已生成 1 条候选文风画像");
    }

    // ── 工具方法 ──────────────────────────────────────────────────────────

    /// <summary>
    /// 从 chunks 中加权采样：前 1/3 取 40%、中 1/3 取 35%、后 1/3 取 25%。
    /// 前段主角出场密集，权重最高。
    /// </summary>
    private static List<string> SampleChunks(List<string> chunks, int targetCount)
    {
        if (chunks.Count <= targetCount) return chunks;

        int total = chunks.Count;
        int frontEnd = total / 3;
        int midEnd = total * 2 / 3;

        int frontCount = (int)Math.Round(targetCount * 0.40);
        int midCount = (int)Math.Round(targetCount * 0.35);
        int tailCount = targetCount - frontCount - midCount;

        static List<string> SampleSegment(List<string> seg, int count)
        {
            if (seg.Count <= count) return seg;
            var res = new List<string>();
            var step = (double)(seg.Count - 1) / (count - 1);
            for (int i = 0; i < count; i++)
                res.Add(seg[(int)Math.Round(i * step)]);
            return res;
        }

        var front = SampleSegment(chunks[..frontEnd], frontCount);
        var mid = SampleSegment(chunks[frontEnd..midEnd], midCount);
        var tail = SampleSegment(chunks[midEnd..], tailCount);

        return [.. front, .. mid, .. tail];
    }

    private static string CleanJson(string raw)
    {
        var json = raw.Trim();
        if (json.StartsWith("```"))
            json = Regex.Replace(json, @"```\w*\n?", "").Trim('`').Trim();
        return json;
    }

    private static AgentProgressDetails BuildProgressDetails(Guid novelId, params AssetExtractStepResult[] results)
    {
        return new AgentProgressDetails
        {
            NovelId = novelId,
            Assets = results.Length == 0
                ? null
                : results.Select(result => new AgentProgressAssetResult
                {
                    AssetType = result.AssetType,
                    Label = result.Label,
                    Status = result.Success ? "succeeded" : "failed",
                    Message = result.Message,
                    RetryAgentType = result.RetryAgentType,
                }).ToList(),
        };
    }

    private static string BuildAssetExtractSummary(IReadOnlyCollection<AssetExtractStepResult> results)
    {
        var failed = results.Where(r => !r.Success).ToList();
        if (failed.Count == 0)
        {
            return "角色、世界观规则、文风画像提取完成，请前往建议中心查看";
        }

        var succeeded = results.Where(r => r.Success).ToList();
        var failedText = string.Join('、', failed.Select(r => r.Label)) + "提取失败";
        if (succeeded.Count == 0)
        {
            return failedText + "，可稍后重试对应失败项";
        }

        var succeededText = string.Join('、', succeeded.Select(r => r.Label)) + "已完成";
        return failedText + "；" + succeededText + "，可直接重试失败项";
    }

    private static AssetExtractStepResult AssetStepSucceeded(string assetType, string label, string retryAgentType, string message)
    {
        return new AssetExtractStepResult
        {
            AssetType = assetType,
            Label = label,
            RetryAgentType = retryAgentType,
            Success = true,
            Message = message,
        };
    }

    private static AssetExtractStepResult AssetStepFailed(string assetType, string label, string retryAgentType, string message)
    {
        return new AssetExtractStepResult
        {
            AssetType = assetType,
            Label = label,
            RetryAgentType = retryAgentType,
            Success = false,
            Message = message,
        };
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

    // ── 内部解析模型 ──────────────────────────────────────────────────────

    /// <summary>
    /// LLM 有时把数字字段输出为字符串（如 "20"），此 Converter 兼容两种格式。
    /// </summary>
    private sealed class NullableIntFromStringConverter : System.Text.Json.Serialization.JsonConverter<int?>
    {
        public override int? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.Null) return null;
            if (reader.TokenType == JsonTokenType.Number) return reader.GetInt32();
            if (reader.TokenType == JsonTokenType.String)
            {
                var s = reader.GetString();
                return int.TryParse(s, out var v) ? v : null;
            }
            return null;
        }
        public override void Write(Utf8JsonWriter writer, int? value, JsonSerializerOptions options)
        {
            if (value is null) writer.WriteNullValue();
            else writer.WriteNumberValue(value.Value);
        }
    }

    private sealed class CharacterPayload
    {
        public string? Name { get; set; }
        public int? Age { get; set; }
        public string? Role { get; set; }
        public string? PersonalitySummary { get; set; }
        public string? Motivation { get; set; }
        public string? SpeakingStyle { get; set; }
        public string? ForbiddenBehaviors { get; set; }
        public string? CurrentState { get; set; }
        public string? DialogueExamples { get; set; }
    }

    private sealed class WorldRulePayload
    {
        public string? Title { get; set; }
        public string? Category { get; set; }
        public string? Description { get; set; }
        public int Priority { get; set; } = 3;
        public bool IsHardConstraint { get; set; }
    }

    private sealed class AssetExtractStepResult
    {
        public required string AssetType { get; init; }

        public required string Label { get; init; }

        public required string RetryAgentType { get; init; }

        public required bool Success { get; init; }

        public required string Message { get; init; }
    }
}
